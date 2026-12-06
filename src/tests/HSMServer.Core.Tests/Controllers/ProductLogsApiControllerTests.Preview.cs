using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HSMServer.Controllers;
using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Preview;
using HSMServer.Core.TableOfChanges;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Model.ManagementApi;
using HSMServer.Model.ManagementApi.ProductLogs;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace HSMServer.Core.Tests.Controllers
{
    // The rules preview (#2043, step 8.5; D1 and D2): administrators only, never cached, bounded, and the lines it is given or
    // reads never leave it as they came: not in the answer, not in a log, not in the journal.
    public sealed partial class ProductLogsApiControllerTests
    {
        // A value no rule may let through: every test below looks for it where it must not be.
        private const string Secret = "hunter2-7c41d0e9";

        private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);


        private static PreviewLogProductTypeRulesRequestDto PastedPreview(params string[] messages) => new()
        {
            Lines = [.. (messages.Length == 0 ? ["a line"] : messages).Select(m => new LogPreviewLineRequestDto { Message = m, Application = "app", Log = "main" })],
        };

        private LogRulesPreviewDto Preview(string type, PreviewLogProductTypeRulesRequestDto request, ProductLogsApiController controller = null)
        {
            var result = (controller ?? Controller()).PreviewLogProductTypeRules(type, request, default).GetAwaiter().GetResult();

            Assert.True(StatusOf(result) == 200, $"{StatusOf(result)}: {JsonSerializer.Serialize(BodyOf(result), Wire)}");

            return Assert.IsType<LogRulesPreviewDto>(BodyOf(result));
        }

        private string TypeWithRules(LogTypeRules rules = null, IReadOnlyList<LogMaskingRule> global = null)
        {
            var type = UniqueType();

            Assert.True(_model.CreateType(type, null, InitiatorInfo.AsUser("setup")).Success);

            if (rules is not null)
                Assert.True(_model.SetTypeRules(type, rules, null, InitiatorInfo.AsUser("setup")).Success);

            if (global is not null)
                Assert.True(_model.SetGlobalMasking(global, InitiatorInfo.AsUser("setup")).Success);

            _records.Clear();

            return type;
        }

        private static LogMaskingRule PasswordMask(string id = "password") =>
            new() { Id = id, Kind = LogMaskingKind.Regex, Pattern = @"password=\S+", Replacement = "password=***" };

        private static LogParsingRule UserRule() => new()
        {
            Id = "user",
            Steps = [new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Regex, Pattern = @"user=(?P<user>\S+)" }],
        };


        // === Who may call it, and how it is answered ===

        [Fact]
        public void ThePreview_IsNeverCached_OnEitherController()
        {
            foreach (var controller in new[] { typeof(ProductLogsApiController), typeof(ProductLogsController) })
            {
                var cache = controller.GetCustomAttribute<ResponseCacheAttribute>();

                Assert.True(cache is { NoStore: true, Location: ResponseCacheLocation.None }, controller.Name);
            }

            // Nothing on the actions overrides it.
            Assert.Null(typeof(ProductLogsApiController).GetMethod(nameof(ProductLogsApiController.PreviewLogProductTypeRules))!.GetCustomAttribute<ResponseCacheAttribute>());
            Assert.Null(typeof(ProductLogsController).GetMethod(nameof(ProductLogsController.PreviewProductTypeRules))!.GetCustomAttribute<ResponseCacheAttribute>());
        }

        [Fact]
        public void ThePreview_IsForAdministratorsOnly_AndARefusalJournalsNothing()
        {
            var type = TypeWithRules();

            Admit(read: false, write: false);
            Assert.Equal(403, StatusOf(Controller().PreviewLogProductTypeRules(type, PastedPreview(Secret), default).GetAwaiter().GetResult()));

            var viewer = new HSMServer.Model.Authentication.User("cookie-viewer") { Id = Guid.NewGuid(), IsAdmin = false };
            var refused = Service().PreviewProductTypeRulesAsync(type, PastedPreview(Secret), viewer, default, new CookieAdminAccess(viewer)).GetAwaiter().GetResult();

            Assert.Equal(403, StatusOf(refused.ToActionResult()));

            // The MCP tool goes through the same gate with the token's caller.
            var tools = new HSMServer.Mcp.ProductLogsMcpTools(Service(), HttpOf(_caller));
            Assert.ThrowsAny<ModelContextProtocol.McpException>(() => tools.PreviewLogProductTypeRules(type,
                [new LogPreviewLineRequestDto { Message = Secret, Application = "app", Log = "main" }]).GetAwaiter().GetResult());

            Assert.Empty(_records);
        }

        [Fact]
        public void APreview_IsJournaledAsARead_WithoutItsLines()
        {
            var type = TypeWithRules();

            Preview(type, PastedPreview(Secret, "second"));

            var record = Assert.Single(_records);

            Assert.Equal(ProductLogsService.RulesPreviewJournalProperty, record.PropertyName);
            Assert.Equal("2 line(s) pasted", record.NewValue);
            Assert.Equal(InitiatorInfo.AsUser("admin").ToString(), record.Initiator);
            Assert.DoesNotContain(Secret, JsonSerializer.Serialize(record));
            Assert.Equal(_model.GetProductType(type).Value.Revision, _model.GetProductType(type).Value.Revision);
        }

        [Fact]
        public void AnUnknownType_Is404_AndAnInvalidDraft_IsTheErrorsOfASave()
        {
            Assert.Equal(404, StatusOf(Controller().PreviewLogProductTypeRules("no-such-type", PastedPreview(), default).GetAwaiter().GetResult()));

            var type = TypeWithRules();
            var bad = new SetLogProductTypeRulesRequestDto { MaskingRules = [new LogMaskingRuleDto { Kind = "no-such-kind" }] };
            var preview = Controller().PreviewLogProductTypeRules(type, new PreviewLogProductTypeRulesRequestDto { Rules = bad, Lines = PastedPreview().Lines }, default)
                .GetAwaiter().GetResult();
            var save = Controller().SetLogProductTypeRules(type, bad);

            Assert.Equal(400, StatusOf(preview));
            Assert.Equal(ErrorOf(save).Details.Keys.Order(StringComparer.Ordinal), ErrorOf(preview).Details.Keys.Order(StringComparer.Ordinal));
        }


        // === The limits ===

        [Fact]
        public void ThePreview_TakesAtMost50Lines_OfAtMost32KB_AndEitherLinesOrTheStore()
        {
            var type = TypeWithRules();
            var longest = new string('a', ProductLogsAdministrationService.MaxPreviewLineBytes - Secret.Length) + Secret;
            // One byte over in UTF-8 with as many characters: the limit counts bytes.
            var tooLong = "\u00e9" + longest[1..];

            Assert.Equal(ProductLogsAdministrationService.MaxPreviewLineBytes, Encoding.UTF8.GetByteCount(longest));
            Assert.Equal(ProductLogsAdministrationService.MaxPreviewLineBytes, tooLong.Length);
            Assert.Equal(ProductLogsAdministrationService.MaxPreviewLineBytes + 1, Encoding.UTF8.GetByteCount(tooLong));

            Assert.Equal(50, Preview(type, PastedPreview([.. Enumerable.Repeat("x", 50)])).Lines.Count);
            Assert.Single(Preview(type, PastedPreview(longest)).Lines);

            (PreviewLogProductTypeRulesRequestDto Request, string Key)[] refused =
            [
                (PastedPreview([.. Enumerable.Repeat(Secret, 51)]), "lines"),
                (PastedPreview(tooLong), "lines[0].message"),
                (new PreviewLogProductTypeRulesRequestDto { Lines = [new LogPreviewLineRequestDto { Message = Secret, Application = new string('a', 1025) }] }, "lines[0].application"),
                (new PreviewLogProductTypeRulesRequestDto { Lines = [new LogPreviewLineRequestDto()] }, "lines[0].message"),
                (new PreviewLogProductTypeRulesRequestDto { Lines = [null] }, "lines[0]"),
                (new PreviewLogProductTypeRulesRequestDto(), "lines"),
                (new PreviewLogProductTypeRulesRequestDto { Lines = PastedPreview(Secret).Lines, FromStore = true }, "lines"),
            ];

            foreach (var (request, key) in refused)
            {
                var result = Controller().PreviewLogProductTypeRules(type, request, default).GetAwaiter().GetResult();

                Assert.Equal(400, StatusOf(result));
                Assert.Contains(key, ErrorOf(result).Details.Keys);
                Assert.DoesNotContain(Secret, JsonSerializer.Serialize(BodyOf(result), Wire));
            }

            // A refused preview reads nothing and journals nothing.
            Assert.Equal(2, _records.Count);
        }


        // === Never the line as it came ===

        [Fact]
        public void TheBody_IsBoundedBeforeBinding_OnTheRestAndThePageActions()
        {
            foreach (var action in new[]
            {
                typeof(ProductLogsApiController).GetMethod(nameof(ProductLogsApiController.PreviewLogProductTypeRules))!,
                typeof(ProductLogsController).GetMethod(nameof(ProductLogsController.PreviewProductTypeRules))!,
            })
                Assert.Equal(ProductLogsAdministrationService.MaxPreviewBodyBytes, action.GetCustomAttribute<HSMServer.Filters.BoundedBodyAttribute>()?.MaxBytes);

            // The bound as documented: about 14 MiB, under Kestrel's 50 MiB.
            Assert.Equal(14_717_440, ProductLogsAdministrationService.MaxPreviewBodyBytes);
        }

        [Fact]
        public void TheLargestRequestTheLimitsAdmit_FitsTheBound_AndIsPreviewed()
        {
            var type = TypeWithRules();

            // Every byte a control character: JSON writes each as \u0001, six bytes, the most it writes for a byte.
            var line = new LogPreviewLineRequestDto
            {
                Message = new string('\u0001', ProductLogsAdministrationService.MaxPreviewLineBytes),
                Application = new string('\u0001', ProductLogsAdministrationService.MaxPreviewFieldChars),
                Log = new string('\u0001', ProductLogsAdministrationService.MaxPreviewFieldChars),
            };
            var request = new PreviewLogProductTypeRulesRequestDto { Lines = [.. Enumerable.Repeat(line, ProductLogsAdministrationService.MaxPreviewLines)] };

            var bytes = JsonSerializer.SerializeToUtf8Bytes(request, Wire).Length;
            Assert.InRange(bytes, 1, ProductLogsAdministrationService.MaxPreviewBodyBytes - ProductLogsAdministrationService.MaxPreviewDraftJsonBytes);
            Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(line, Wire).Length, 1, ProductLogsAdministrationService.MaxPreviewLineJsonBytes);

            Assert.Equal(ProductLogsAdministrationService.MaxPreviewLines, Preview(type, request).Lines.Count);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ABodyOverTheBound_Is413_AndTheActionNeverBindsIt(bool withLength)
        {
            var filter = new HSMServer.Filters.BoundedBodyAttribute(1000);

            var (over, overRan) = await RunFilterAsync(filter, new byte[1001], withLength);
            Assert.False(overRan);
            var refused = Assert.IsType<ObjectResult>(over.Result);
            Assert.Equal(413, refused.StatusCode);
            Assert.Equal(ManagementApiErrors.PayloadTooLargeCode, Assert.IsType<ManagementApiErrorDto>(refused.Value).Error);

            var body = Encoding.UTF8.GetBytes(new string('x', 1000));
            var (atLimit, atLimitRan) = await RunFilterAsync(filter, body, withLength);
            Assert.True(atLimitRan);
            Assert.Null(atLimit.Result);
            Assert.Equal(body, await ReadAllAsync(atLimit.HttpContext.Request.Body));
        }

        private static async Task<(Microsoft.AspNetCore.Mvc.Filters.ResourceExecutingContext Context, bool Ran)> RunFilterAsync(
            HSMServer.Filters.BoundedBodyAttribute filter, byte[] body, bool withLength)
        {
            var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            http.Request.Body = new System.IO.MemoryStream(body);
            http.Request.ContentLength = withLength ? body.Length : null;

            var action = new ActionContext(http, new Microsoft.AspNetCore.Routing.RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor());
            var context = new Microsoft.AspNetCore.Mvc.Filters.ResourceExecutingContext(action, [], []);
            var ran = false;

            await filter.OnResourceExecutionAsync(context, () =>
            {
                ran = true;
                return Task.FromResult(new Microsoft.AspNetCore.Mvc.Filters.ResourceExecutedContext(action, []));
            });

            return (context, ran);
        }

        private static async Task<byte[]> ReadAllAsync(System.IO.Stream stream)
        {
            using var copy = new System.IO.MemoryStream();
            await stream.CopyToAsync(copy);
            return copy.ToArray();
        }

        [Fact]
        public void TheAnswer_NeverHoldsTheLineAsSent_TheMaskingInForceRunsFirst_AndTheDraftOnlyAddsMasking()
        {
            var type = TypeWithRules(new LogTypeRules { MaskingRules = [PasswordMask("type-password")], ParsingRules = [UserRule()] });
            var line = $"user=bob password={Secret} token={Secret}x";

            // The draft drops the type's masking and adds its own: the saved one still runs, before the draft's.
            var draft = new SetLogProductTypeRulesRequestDto
            {
                MaskingRules = [new LogMaskingRuleDto { Id = "draft-token", Kind = "regex", Pattern = @"token=\S+", Replacement = "token=[draft]" }],
                ParsingRules = [new LogParsingRuleDto
                {
                    Id = "user",
                    Steps = [new LogRuleStepDto { Kind = "parse", Parser = "regex", Pattern = @"user=(?P<user>\S+) password=(?P<pw>\S+)" }],
                }],
            };

            var answer = Preview(type, new PreviewLogProductTypeRulesRequestDto { Rules = draft, Lines = PastedPreview(line).Lines });
            var result = Assert.Single(answer.Lines);

            Assert.Equal("user=bob password=*** token=[draft]", result.Message);
            Assert.Equal("bob", result.Fields["user"]!.GetValue<string>());
            Assert.Equal("***", result.Fields["pw"]!.GetValue<string>());
            Assert.Equal(["masking/type/type-password/1", "masking/draft/draft-token/1", "parsing/draft/user/1"],
                result.Rules.Select(r => $"{r.Kind}/{r.Scope}/{r.Id}/{r.Count}"));
            Assert.Equal(("dotnet", true, "lines"), (answer.Engine, answer.Approximate, answer.Source));
            Assert.DoesNotContain(Secret, JsonSerializer.Serialize(answer, Wire));
        }

        [Fact]
        public void LinesPastTheDeadline_AreCounted_AndTheAnswerSaysTheDeadlinePassed()
        {
            var type = TypeWithRules(new LogTypeRules { MaskingRules = [PasswordMask()], ParsingRules = [UserRule()] });

            var inTime = Preview(type, PastedPreview("user=a", "user=b"));
            Assert.Equal((2, 0, false), (inTime.Lines.Count, inTime.NotPreviewed, inTime.DeadlinePassed));

            // A deadline already spent: the engine's budget stops the first line, and every line is counted, not previewed.
            var late = Preview(type, PastedPreview("user=a", "user=b"), Controller(previewDeadline: TimeSpan.Zero));
            Assert.Equal((0, 2, true), (late.Lines.Count, late.NotPreviewed, late.DeadlinePassed));
            Assert.Contains("\"deadlinePassed\":true", JsonSerializer.Serialize(late, Wire));
        }

        [Fact]
        public void ACredentialNoRuleMasks_IsRedactedInTheAnswer_AndCounted()
        {
            var type = TypeWithRules(new LogTypeRules
            {
                ParsingRules = [new LogParsingRule { Id = "json", Steps = [new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Json }] }],
            });

            var result = Assert.Single(Preview(type, PastedPreview($$"""{"token":"{{Secret}}","level":"info"}""")).Lines);

            Assert.Equal(1, result.Redactions);
            Assert.Equal("***", result.Fields["token"]!.GetValue<string>());
            Assert.DoesNotContain(Secret, JsonSerializer.Serialize(result, Wire));
        }

        [Fact]
        public void APatternDotNetCannotRead_IsAnsweredPerRule_NotAsAFailure()
        {
            var type = TypeWithRules();
            var draft = new SetLogProductTypeRulesRequestDto
            {
                ParsingRules = [new LogParsingRuleDto
                {
                    Id = "verbose",
                    Steps = [new LogRuleStepDto { Kind = "parse", Parser = "regex", Pattern = @"(?x) (?P<n> \d+ )" }],
                }],
            };

            var answer = Preview(type, new PreviewLogProductTypeRulesRequestDto { Rules = draft, Lines = PastedPreview("n 42").Lines });
            var problem = Assert.Single(answer.RuleProblems);

            Assert.Equal(("parsing", "draft", "verbose"), (problem.Kind, problem.Scope, problem.Id));
            Assert.Equal("verbose", Assert.Single(answer.Lines).RuleFailed);
        }

        [Fact]
        public void TheWireShapes_NeverPrintALine()
        {
            var request = new PreviewLogProductTypeRulesRequestDto { Lines = [new LogPreviewLineRequestDto { Message = Secret, Application = "app", Log = "main" }] };
            var line = new LogPreviewLineDto { Message = Secret };

            // A framework writes an action's arguments with ToString (MVC at Trace): none of these prints a line.
            foreach (var value in new object[] { request, request.Lines[0], line, new LogRulesPreviewDto { Lines = [line] },
                                                 new LogPreviewInput { Message = Secret }, new LogPreviewLine { Message = Secret },
                                                 new LogPreviewStoreRead(LogPreviewStoreStatus.Ok, [new LogPreviewInput { Message = Secret }], 0, []) })
                Assert.DoesNotContain(Secret, value.ToString());
        }


        // === Nothing is logged ===

        [Fact]
        public void NoLineIsLogged_AtAnyLevel_WhateverTheRulesAndTheStoreDo()
        {
            using var capture = new WarnCapture(l => l.Contains(Secret), NLog.LogLevel.Trace, "*", "${message} ${exception:format=tostring}");

            // A masking rule the preview cannot evaluate fails every line closed.
            var failing = TypeWithRules(new LogTypeRules { MaskingRules = [new LogMaskingRule { Id = "never", Kind = LogMaskingKind.Regex, Pattern = @"(?x)a", Replacement = "b" }] });
            var closed = Preview(failing, PastedPreview($"user={Secret}"));

            Assert.True(Assert.Single(closed.Lines).MaskingFailed);
            Assert.Single(closed.RuleProblems);

            var type = TypeWithRules(new LogTypeRules
            {
                ParsingRules =
                [
                    UserRule(),
                    new LogParsingRule
                    {
                        Id = "time",
                        Steps =
                        [
                            new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Regex, Pattern = @"at=(?P<at>\S+)" },
                            new LogRuleStep { Kind = LogRuleStepKind.Timestamp, Source = "at", Format = "%Y-%m-%d" },
                        ],
                    },
                    new LogParsingRule { Id = "json", Steps = [new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Json }] },
                ],
            });

            // Pasted: a step that fails, a parser that fails.
            var failed = Preview(type, PastedPreview($"user={Secret} at={Secret}", $$"""{"x":"{{Secret}}"""));

            // The json rule runs on every line and fails last on both (the last failed rule is the one a line names).
            Assert.Equal(["json", "json"], failed.Lines.Select(l => l.RuleFailed));

            // From the store: one class answers lines, the other fails with a message quoting a line.
            var client = new Mock<ILogStoreClient>();
            client.Setup(c => c.QueryAsync(It.Is<LogStoreTarget>(t => t.ClassName == "short"), It.IsAny<string>(), It.IsAny<LogStoreScope>(), It.IsAny<int>(),
                                           It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(LogStoreResult<LogStoreRows>.Ok(new LogStoreRows([Row(DateTime.UtcNow, $$"""{"token":"{{Secret}}"}""")], false)));
            client.Setup(c => c.QueryAsync(It.Is<LogStoreTarget>(t => t.ClassName == "long"), It.IsAny<string>(), It.IsAny<LogStoreScope>(), It.IsAny<int>(),
                                           It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(LogStoreResult<LogStoreRows>.Fail(LogStoreCallStatus.InvalidResponse, $"not NDJSON near '{Secret}'"));

            var product = AddProductAsync().GetAwaiter().GetResult();
            Assert.True(_model.SetProductType(product.Id, type, InitiatorInfo.AsUser("setup")).Success);

            var reader = new LogPreviewStoreReader(BundledOptions(), client.Object);
            var answer = Preview(type, new PreviewLogProductTypeRulesRequestDto { FromStore = true }, Controller(previewReader: reader));

            Assert.Equal("partial", answer.Store.Status);
            Assert.Equal(["long (0:0): InvalidResponse"], answer.Store.Failures);
            Assert.Equal(1, Assert.Single(answer.Lines).Redactions);
            Assert.DoesNotContain(Secret, JsonSerializer.Serialize(answer, Wire));
            Assert.Empty(capture.Lines);
        }


        // === From the store ===

        [Fact]
        public void FromTheStore_ReadsAtMost50RecentLines_OfTheTypesProducts_WithEachClasssReadLogin()
        {
            var type = TypeWithRules(new LogTypeRules { MaskingRules = [PasswordMask()] });
            var product = AddProductAsync().GetAwaiter().GetResult();
            var other = AddProductAsync().GetAwaiter().GetResult();
            Assert.True(_model.SetProductType(product.Id, type, InitiatorInfo.AsUser("setup")).Success);
            _records.Clear();

            var now = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
            var options = BundledOptions();
            var calls = new ConcurrentQueue<(LogStoreTarget Target, string Query, LogStoreScope Scope, int MaxRows, TimeSpan Timeout)>();
            var client = new Mock<ILogStoreClient>();
            client.Setup(c => c.QueryAsync(It.IsAny<LogStoreTarget>(), It.IsAny<string>(), It.IsAny<LogStoreScope>(), It.IsAny<int>(),
                                           It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                  .Callback<LogStoreTarget, string, LogStoreScope, int, TimeSpan, CancellationToken>((t, q, s, m, timeout, _) => calls.Enqueue((t, q, s, m, timeout)))
                  .ReturnsAsync((LogStoreTarget t, string _, LogStoreScope _, int max, TimeSpan _, CancellationToken _) =>
                  {
                      // Each class answers as many rows as asked, one minute apart; "long" is a half minute newer.
                      var offset = t.ClassName == "long" ? TimeSpan.FromSeconds(30) : TimeSpan.Zero;
                      var rows = Enumerable.Range(0, max).Select(i => Row(now - TimeSpan.FromMinutes(i) + offset, $"{t.ClassName} {i} password={Secret}")).ToList();

                      rows.Add(Row(now, new string('x', LogPreviewStoreReader.MaxLineBytes + 1)));

                      return LogStoreResult<LogStoreRows>.Ok(new LogStoreRows(rows, true));
                  });

            var reader = new LogPreviewStoreReader(options, client.Object, () => now);
            var answer = Preview(type, new PreviewLogProductTypeRulesRequestDto { FromStore = true }, Controller(previewReader: reader));

            // One query per class of the product's tenant, each bounded in rows, time and wait.
            Assert.Equal(["long", "short"], calls.Select(c => c.Target.ClassName).Order(StringComparer.Ordinal));
            Assert.All(calls, call =>
            {
                Assert.Same(options.Targets.Single(t => t.ClassName == call.Target.ClassName), call.Target);
                Assert.Equal(LogPreviewStoreReader.MaxLines, call.MaxRows);
                Assert.Equal((now - TimeSpan.FromHours(24), now), (call.Scope.Start, call.Scope.End));
                Assert.Equal(LogPreviewStoreReader.QueryTimeout, call.Timeout);
                Assert.Contains("| limit 50 |", call.Query);
                Assert.Contains(product.DisplayName, call.Scope.ExtraFilters + call.Scope.ExtraStreamFilters);
                Assert.DoesNotContain(other.DisplayName, call.Scope.ExtraFilters + call.Scope.ExtraStreamFilters);
            });

            // The newest 50 of both, newest first, masked; the lines over 32 KB left out and counted.
            Assert.Equal(50, answer.Lines.Count);
            Assert.Equal(["long 0 password=***", "short 0 password=***", "long 1 password=***"], answer.Lines.Take(3).Select(l => l.Message));
            Assert.Equal(2, answer.Store.Skipped);
            Assert.Equal(("store", "ok", 24), (answer.Source, answer.Store.Status, answer.Store.WindowHours));
            Assert.DoesNotContain(Secret, JsonSerializer.Serialize(answer, Wire));

            var record = Assert.Single(_records);
            Assert.Equal("50 line(s) from the store", record.NewValue);
        }

        [Fact]
        public void FromTheStore_AStoreThatDoesNotAnswer_IsCutAtTheDeadline_AndATypeWithoutProductsReadsNothing()
        {
            var type = TypeWithRules();
            var client = new Mock<ILogStoreClient>();
            client.Setup(c => c.QueryAsync(It.IsAny<LogStoreTarget>(), It.IsAny<string>(), It.IsAny<LogStoreScope>(), It.IsAny<int>(),
                                           It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                  .Returns(async (LogStoreTarget _, string _, LogStoreScope _, int _, TimeSpan _, CancellationToken token) =>
                  {
                      await Task.Delay(Timeout.Infinite, token);
                      return LogStoreResult<LogStoreRows>.Ok(new LogStoreRows([], false));
                  });

            var reader = new LogPreviewStoreReader(BundledOptions(), client.Object, deadline: TimeSpan.FromMilliseconds(200));

            var none = Preview(type, new PreviewLogProductTypeRulesRequestDto { FromStore = true }, Controller(previewReader: reader));
            Assert.Equal("noNames", none.Store.Status);
            client.VerifyNoOtherCalls();

            var product = AddProductAsync().GetAwaiter().GetResult();
            Assert.True(_model.SetProductType(product.Id, type, InitiatorInfo.AsUser("setup")).Success);

            var started = DateTime.UtcNow;
            var cut = Preview(type, new PreviewLogProductTypeRulesRequestDto { FromStore = true }, Controller(previewReader: reader));

            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
            Assert.Equal("unavailable", cut.Store.Status);
            Assert.Equal(2, cut.Store.Failures.Count);
            Assert.All(cut.Store.Failures, f => Assert.Contains("deadline", f));
            Assert.Empty(cut.Lines);

            // Without a store the preview says so instead of failing.
            Assert.Equal("off", Preview(type, new PreviewLogProductTypeRulesRequestDto { FromStore = true }).Store.Status);
        }


        [Fact]
        public async Task FromTheStore_AtMost16QueriesAreSent_AndTheClassesLeftAreOneFailureWithTheirCount()
        {
            var client = new Mock<ILogStoreClient>();
            client.Setup(c => c.QueryAsync(It.IsAny<LogStoreTarget>(), It.IsAny<string>(), It.IsAny<LogStoreScope>(), It.IsAny<int>(),
                                           It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(LogStoreResult<LogStoreRows>.Ok(new LogStoreRows([], true)));

            // Names enough for far more than 16 name filters in each of the two classes.
            var names = Enumerable.Range(0, 2000).Select(i => $"product-{i:D4}-{new string('n', 200)}").ToList();
            var tenant = new LogTenant(0, 0);
            Assert.True(HSMServer.Core.LogSensors.LogSensorQueries.Scopes(BundledOptions().Targets[0], names, LogPreviewStoreReader.MaxScopeBytes).Count > LogPreviewStoreReader.MaxQueries);

            var read = await new LogPreviewStoreReader(BundledOptions(), client.Object)
                .ReadAsync(new Dictionary<LogTenant, IReadOnlyList<string>> { [tenant] = names }, CancellationToken.None);

            client.Verify(c => c.QueryAsync(It.IsAny<LogStoreTarget>(), It.IsAny<string>(), It.IsAny<LogStoreScope>(), It.IsAny<int>(),
                                            It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Exactly(LogPreviewStoreReader.MaxQueries));

            // The first class is cut after 16 of its filters and the second is not read: one entry counts both.
            Assert.Equal(LogPreviewStoreStatus.Partial, read.Status);
            var failure = Assert.Single(read.Failures);
            Assert.Equal("2 class(es) not read in full (at most 16 queries per preview)", failure);
        }


        private static IReadOnlyDictionary<string, string> Row(DateTime time, string message) => new Dictionary<string, string>
        {
            ["_time"] = time.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'"),
            ["_msg"] = message,
            ["application"] = "app",
            ["log"] = "main",
            ["host"] = "h1",
            ["product"] = "p",
        };
    }
}
