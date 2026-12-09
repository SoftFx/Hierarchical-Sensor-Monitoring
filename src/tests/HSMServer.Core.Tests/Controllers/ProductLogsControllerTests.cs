using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using HSMServer.Attributes;
using HSMServer.Authentication;
using HSMServer.Controllers;
using HSMServer.Core.Journal;
using HSMServer.Core.Model;
using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;
using HSMServer.Core.TableOfChanges;
using HSMServer.Core.Tests.MonitoringCoreTests;
using HSMServer.Core.Tests.MonitoringCoreTests.Fixture;
using HSMServer.Core.Tests.ProductLogs;
using HSMServer.Folders;
using HSMServer.Model.Authentication;
using HSMServer.Model.Folders;
using HSMServer.Model.ManagementApi;
using HSMServer.Model.ManagementApi.ProductLogs;
using HSMServer.Model.ProductLogsPage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Moq;
using Xunit;

namespace HSMServer.Core.Tests.Controllers
{
    public sealed class ProductLogsPageFixture : DatabaseFixture
    {
        protected override string DatabaseFolder => nameof(ProductLogsControllerTests);
    }


    /// <summary>
    /// The product logs administration page (#2043): its actions are administrators only twice (the attribute and the
    /// service's cookie seam), every action that is not a GET checks the antiforgery token, the page answers the REST
    /// envelopes (the same 422 keys, the same 409), and the journal names the web user.
    /// </summary>
    public sealed class ProductLogsControllerTests : MonitoringCoreTestsBase<ProductLogsPageFixture>, IDisposable
    {
        private static readonly Guid TokenOwnerId = Guid.NewGuid();

        private readonly Guid _folderId = Guid.NewGuid();
        private readonly string _legacyName = $"legacy_{Guid.NewGuid():N}";
        private Guid _deletedProductId = Guid.NewGuid();
        private string _spareType = "none";
        private readonly Mock<IJournalService> _journal = new();
        private readonly ConcurrentQueue<JournalRecordModel> _records = new();
        private readonly Mock<IApiTokenAuthorizationService> _authorization = new();
        private readonly Mock<IUserManager> _users = new();
        private readonly Mock<IFolderManager> _folders = new();
        private readonly ProductLogsStoreNames _storeNames = new();
        private readonly ProductLogsService _model;
        private readonly HostLogConfigurationService _hosts;
        private readonly User _admin = new("web-admin") { Id = Guid.NewGuid(), IsAdmin = true };
        private readonly User _viewer = new("web-viewer") { Id = Guid.NewGuid(), IsAdmin = false };

        // A bundled store whose deletions are played back: task 5 runs in tenant 0:0.
        private readonly LogStoreDeletions _deletions = new(LogStore.LogStoreDeletionsTests.Bundled(), new LogStore.LogStoreDeletionsTests.Reader(),
            new LogStore.LogStoreDeletionsTests.Deleter { Tasks = [new LogStoreDeleteTask("5", [new LogTenant(0, 0)], "{product in (\"gone\")}", null)] });


        public ProductLogsControllerTests(ProductLogsPageFixture fixture, DatabaseRegisterFixture registerFixture)
            : base(fixture, registerFixture, addTestProduct: false)
        {
            _journal.Setup(j => j.AddRecord(It.IsAny<JournalRecordModel>())).Callback<JournalRecordModel>(_records.Enqueue);
            _model = new ProductLogsService(_databaseCoreManager.DatabaseCore, _valuesCache, _journal.Object, new UnconfiguredLogStore());
            _hosts = new HostLogConfigurationService(_model, _valuesCache, LogStoreOptions.Off, new MemorySecrets());

            _users.Setup(u => u[TokenOwnerId]).Returns(new User("token-admin") { Id = TokenOwnerId, IsAdmin = true });

            FolderModel folder = null;
            _folders.Setup(f => f.TryGetValue(_folderId, out folder)).Returns(true);

            // The token evaluator admits a token (the REST twin); the page never asks it.
            _authorization.Setup(a => a.AuthorizeServerSettingsRead(It.IsAny<ClaimsPrincipal>())).Returns(ApiTokenAuthorization.Allowed);
            _authorization.Setup(a => a.AuthorizeServerSettingsWrite(It.IsAny<ClaimsPrincipal>())).Returns(ApiTokenAuthorization.Allowed);
        }

        public void Dispose()
        {
            _hosts.Dispose();
            _model.Dispose();
        }


        // === Administrators only, twice ===

        [Fact]
        public void TheController_IsForAuthenticatedAdministratorsOnly()
        {
            var type = typeof(ProductLogsController);

            Assert.True(typeof(BaseController).IsAssignableFrom(type));
            Assert.NotNull(typeof(BaseController).GetCustomAttribute<AuthorizeAttribute>(inherit: false));
            Assert.NotNull(type.GetCustomAttribute<AuthorizeIsAdminAttribute>());
            Assert.Null(type.GetCustomAttribute<AllowAnonymousAttribute>());
            Assert.All(Actions(), action => Assert.Null(action.GetCustomAttribute<AllowAnonymousAttribute>()));
        }

        [Fact]
        public void TheAdminAttribute_RefusesAViewer_AndLetsAnAdministratorIn()
        {
            Assert.IsType<UnauthorizedResult>(Authorize(_viewer));
            Assert.Null(Authorize(_admin));
        }

        [Fact]
        public async Task AViewerPastTheAttribute_IsRefusedEveryActionByTheSeam_AndNothingChanges()
        {
            var (product, type) = await WorldAsync();
            var before = Snapshot(product.Id, type);

            foreach (var operation in Operations(product.Id, type))
            {
                var result = operation.Call(Controller(_viewer));

                Assert.True(StatusOf(result) == 403, $"{operation.Action}: {StatusOf(result)}");
                Assert.Equal(ManagementApiErrors.ForbiddenCode, ErrorOf(result).Error);
            }

            Assert.Empty(_records);
            Assert.Equal(before, Snapshot(product.Id, type));
            _authorization.Verify(a => a.AuthorizeServerSettingsRead(It.IsAny<ClaimsPrincipal>()), Times.Never);
            _authorization.Verify(a => a.AuthorizeServerSettingsWrite(It.IsAny<ClaimsPrincipal>()), Times.Never);
        }

        [Fact]
        public async Task AnAdministrator_CallsEveryAction_WithoutTheTokenEvaluator_AndTheJournalNamesTheWebUser()
        {
            var (product, type) = await WorldAsync();

            foreach (var operation in Operations(product.Id, type))
            {
                var status = StatusOf(operation.Call(Controller(_admin)));

                Assert.True(status is 200, $"{operation.Action}: {status}");
            }

            _authorization.Verify(a => a.AuthorizeServerSettingsRead(It.IsAny<ClaimsPrincipal>()), Times.Never);
            _authorization.Verify(a => a.AuthorizeServerSettingsWrite(It.IsAny<ClaimsPrincipal>()), Times.Never);

            Assert.NotEmpty(_records);
            Assert.All(_records, r => Assert.Equal(InitiatorInfo.AsUser("web-admin").ToString(), r.Initiator));
        }


        // === Antiforgery ===

        [Fact]
        public async Task EveryActionOfTheController_IsInTheOperationsTable()
        {
            var (product, type) = await WorldAsync();

            Assert.Equal(Actions().Select(a => a.Name).Order(StringComparer.Ordinal),
                Operations(product.Id, type).Select(o => o.Action).Order(StringComparer.Ordinal));
        }

        [Fact]
        public void EveryActionThatIsNotAGet_ValidatesTheAntiforgeryToken()
        {
            foreach (var action in Actions())
            {
                var verbs = action.GetCustomAttributes().OfType<IActionHttpMethodProvider>().SelectMany(p => p.HttpMethods).ToList();

                // An action without a verb answers every verb: it would be a POST without the check.
                Assert.True(verbs.Count > 0, $"{action.Name} declares no HTTP verb");

                if (verbs.Any(v => v != HttpMethods.Get))
                    Assert.True(action.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>() is not null,
                        $"{action.Name} ({string.Join(", ", verbs)}) does not validate the antiforgery token");
                else
                    Assert.True(verbs.All(v => v == HttpMethods.Get), action.Name);
            }

            // Nothing on the class turns the check off.
            Assert.Null(typeof(ProductLogsController).GetCustomAttribute<IgnoreAntiforgeryTokenAttribute>());
            Assert.All(Actions(), action => Assert.Null(action.GetCustomAttribute<IgnoreAntiforgeryTokenAttribute>()));
        }

        [Fact]
        public async Task EveryGet_ChangesNothing()
        {
            var (product, type) = await WorldAsync();
            var before = Snapshot(product.Id, type);
            var gets = Actions().Where(a => a.GetCustomAttribute<HttpGetAttribute>() is not null).Select(a => a.Name).ToHashSet();

            Assert.NotEmpty(gets);

            foreach (var operation in Operations(product.Id, type).Where(o => gets.Contains(o.Action)))
            {
                Assert.False(operation.IsWrite, operation.Action);
                Assert.Equal(200, StatusOf(operation.Call(Controller(_admin))));
            }

            Assert.Empty(_records);
            Assert.Equal(before, Snapshot(product.Id, type));
        }


        // === The REST envelopes ===

        [Fact]
        public async Task ARefusedWrite_AnswersThe422KeysOfRest()
        {
            var product = await AddProductAsync();
            var badSources = new SetProductLogSourcesRequestDto
            {
                Sources =
                [
                    new LogSourceDto { Kind = "folder", Module = "app", LogKind = "main" },
                    new LogSourceDto { Kind = "no-such-kind" },
                    new LogSourceDto { Kind = "journal", Module = "app", LogKind = "journal" },
                ],
            };

            (IActionResult Page, IActionResult Api)[] pairs =
            [
                (Controller(_admin).AddLogName(product.Id, new AddLogNameRequestDto { Name = "legacy", Tenant = "not a tenant" }),
                 Rest().AddLogName(product.Id, new AddLogNameRequestDto { Name = "legacy", Tenant = "not a tenant" })),
                (Controller(_admin).AddLogName(product.Id, new AddLogNameRequestDto { Name = " padded" }),
                 Rest().AddLogName(product.Id, new AddLogNameRequestDto { Name = " padded" })),
                (Controller(_admin).SetProductType(product.Id, new SetProductLogTypeRequestDto { ProductType = "no-such-type" }),
                 Rest().SetProductLogType(product.Id, new SetProductLogTypeRequestDto { ProductType = "no-such-type" })),
                (Controller(_admin).SetProductSources(product.Id, badSources), Rest().SetProductLogSources(product.Id, badSources)),
                (Controller(_admin).SetFolderTenant(_folderId, new SetFolderLogTenantRequestDto { Tenant = "3" }),
                 Rest().SetFolderLogTenant(_folderId, new SetFolderLogTenantRequestDto { Tenant = "3" })),
                (Controller(_admin).RemoveLogName(product.Id, new ProductLogNameRequest { Name = "x", Tenant = "bad" }),
                 Rest().RemoveLogName(product.Id, "x", "bad")),
            ];

            foreach (var (page, rest) in pairs.Select(p => (p.Page, p.Api)))
            {
                Assert.Equal(422, StatusOf(rest));
                Assert.Equal(StatusOf(rest), StatusOf(page));
                Assert.Equal(ErrorOf(rest).Error, ErrorOf(page).Error);
                Assert.Equal(ErrorOf(rest).Details.Keys.Order(StringComparer.Ordinal), ErrorOf(page).Details.Keys.Order(StringComparer.Ordinal));
            }

            Assert.Contains("sources[1].kind", ErrorOf(pairs[3].Page).Details.Keys);
        }

        // #2118: the page's Remove on a reported row answers what REST answers, the not-found naming the row included.
        [Fact]
        public async Task RemovingAReportedRow_AnswersAsRest_AndTheJournalNamesTheWebUser()
        {
            var (product, type) = await WorldAsync();
            Assert.True(_model.SetTypeModules(type, [new LogTypeModule { Name = "Api", Kinds = [new LogTypeKind { Name = "info", Mask = "*.log" }] }], [], null,
                InitiatorInfo.AsUser("setup")).Success);
            Assert.True(_model.SetProductType(product.Id, type, InitiatorInfo.AsUser("setup")).Success);
            Assert.Null(_model.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", InitiatorInfo.AsCollector("api-key", false)));
            var revision = _model.GetProduct(product.Id).Value.Model.Revision;

            var page = Controller(_admin).RemoveReportedModuleFolder(product.Id, new RemoveReportedModuleFolderRequestDto { Module = "Api", Host = "host-b" });
            var rest = Rest().RemoveReportedProductLogModule(product.Id, "Api", "host-b");
            Assert.Equal((404, 404), (StatusOf(page), StatusOf(rest)));
            Assert.Equal(ErrorOf(rest).Message, ErrorOf(page).Message);
            Assert.Contains("from host 'host-b'", ErrorOf(page).Message);

            Assert.Equal(409, StatusOf(Controller(_admin).RemoveReportedModuleFolder(product.Id,
                new RemoveReportedModuleFolderRequestDto { Module = "Api", Host = "host-a", ExpectedRevision = revision - 1 })));

            _records.Clear();
            var removed = Controller(_admin).RemoveReportedModuleFolder(product.Id,
                new RemoveReportedModuleFolderRequestDto { Module = "Api", Host = "host-a", ExpectedRevision = revision });
            Assert.Equal(200, StatusOf(removed));
            Assert.Empty(_model.GetProduct(product.Id).Value.Model.ModuleFolders);
            Assert.Equal(InitiatorInfo.AsUser("web-admin").ToString(), Assert.Single(_records).Initiator);
        }

        [Fact]
        public async Task AStaleSourcesDraft_IsThe409OfRest_AndChangesNothing()
        {
            var (product, type) = await WorldAsync();
            Assert.Equal(200, StatusOf(Controller(_admin).SetProductType(product.Id, new SetProductLogTypeRequestDto { ProductType = type })));

            var read = Assert.IsType<ProductLogsDto>(BodyOf(Controller(_admin).Product(product.Id)));
            var folder = new LogSourceDto { Kind = "folder", Module = "app", LogKind = "main", Path = "/var/log/app", Include = ["*.log"] };

            // Someone else saves first: the page's draft was read at the older revision.
            Assert.Equal(200, StatusOf(Rest().SetProductLogSources(product.Id, new SetProductLogSourcesRequestDto { Sources = [folder] })));
            var before = Snapshot(product.Id, type);
            _records.Clear();

            var stale = new SetProductLogSourcesRequestDto
            {
                Sources = [],
                ExpectedRevision = read.Revision,
                ExpectedTypeRevision = read.ProductTypeRevision,
            };

            var page = Controller(_admin).SetProductSources(product.Id, stale);
            var rest = Rest().SetProductLogSources(product.Id, stale);

            Assert.Equal(409, StatusOf(page));
            Assert.Equal(ErrorOf(rest), ErrorOf(page));
            Assert.Equal(ManagementApiErrors.ConflictCode, ErrorOf(page).Error);
            Assert.Contains("changed meanwhile", ErrorOf(page).Message);
            Assert.Empty(_records);
            Assert.Equal(before, Snapshot(product.Id, type));

            // The type changed since the page read it: its disabled ids are stale too.
            var current = Assert.IsType<ProductLogsDto>(BodyOf(Controller(_admin).Product(product.Id)));
            var typeSource = new LogSource { Kind = LogSourceKind.Folder, Module = "type", LogKind = "main", Path = "/var/log/type", Include = ["*.log"] };
            Assert.True(_model.SetTypeSources(type, [typeSource], InitiatorInfo.AsUser("someone"), current.ProductTypeRevision).Success);

            var staleType = Controller(_admin).SetProductSources(product.Id, new SetProductLogSourcesRequestDto
            {
                Sources = [folder],
                ExpectedRevision = current.Revision,
                ExpectedTypeRevision = current.ProductTypeRevision,
            });

            Assert.Equal(409, StatusOf(staleType));
            Assert.Contains("changed meanwhile", ErrorOf(staleType).Message);

            // Read again, the same draft saves.
            var fresh = Assert.IsType<ProductLogsDto>(BodyOf(Controller(_admin).Product(product.Id)));
            var saved = Controller(_admin).SetProductSources(product.Id, new SetProductLogSourcesRequestDto
            {
                Sources = [folder],
                ExpectedRevision = fresh.Revision,
                ExpectedTypeRevision = fresh.ProductTypeRevision,
            });

            Assert.Equal(200, StatusOf(saved));
            Assert.Equal(fresh.Revision + 1, Assert.IsType<ProductLogsDto>(BodyOf(saved)).Revision);
        }


        // === The Product types tab (step 8.4) ===

        [Fact]
        public async Task TheTypeTabWrites_AnswerThe422KeysOfRest()
        {
            var (_, type) = await WorldAsync();

            var badRules = new SetLogProductTypeRulesRequestDto
            {
                ParsingRules =
                [
                    new LogParsingRuleDto { Steps = [new LogRuleStepDto { Kind = "parse", Parser = "regex", Pattern = "no group here" }] },
                    new LogParsingRuleDto { Steps = [new LogRuleStepDto { Kind = "drop", Field = "message", Values = [] }] },
                ],
                MaskingRules = [new LogMaskingRuleDto { Kind = "regex", Pattern = "(", Replacement = "***" }],
                ClassRoutes = [new LogClassRouteDto { Module = "app", Kind = "*", Class = "Not A Class" }],
                DefaultClass = "Not A Class Either",
            };
            // An unknown step kind is refused before the checks of the model, alone.
            var badKind = new SetLogProductTypeRulesRequestDto
            {
                ParsingRules = [new LogParsingRuleDto { Steps = [new LogRuleStepDto { Kind = "parse", Parser = "regex", Pattern = "(?P<a>x)" }, new LogRuleStepDto { Kind = "no-such-step" }] }],
            };
            var badSources = new SetLogProductTypeSourcesRequestDto { Sources = [new LogSourceDto { Kind = "folder", Module = "app", LogKind = "main", Path = "/var/log/app" }] };
            var badMasking = new SetLogMaskingRulesRequestDto { Rules = [new LogMaskingRuleDto { Kind = "fixTags", Tags = [0] }, new LogMaskingRuleDto { Kind = "nope" }] };
            var badSensors = new SetLogProductTypeSensorsRequestDto
            {
                Sensors = [CountSensor("Errors") with { PeriodMinutes = 0 }, CountSensor("bad/name") with { Stat = "sum" }],
            };
            var badQueries = new SetLogProductTypeQueriesRequestDto { Queries = [SavedQuery("a/b"), SavedQuery("SecretQuery", "SECRET[x]")] };

            (string What, IActionResult Page, IActionResult Api)[] pairs =
            [
                ("rules", Controller(_admin).SetProductTypeRules(type, badRules), Rest().SetLogProductTypeRules(type, badRules)),
                ("step kind", Controller(_admin).SetProductTypeRules(type, badKind), Rest().SetLogProductTypeRules(type, badKind)),
                ("sources", Controller(_admin).SetProductTypeSources(type, badSources), Rest().SetLogProductTypeSources(type, badSources)),
                ("masking", Controller(_admin).SetMaskingRules(badMasking), Rest().SetLogMaskingRules(badMasking)),
                ("sensors", await Controller(_admin).SetProductTypeSensors(type, badSensors, CancellationToken.None),
                    await Rest().SetLogProductTypeSensors(type, badSensors, CancellationToken.None)),
                ("queries", await Controller(_admin).SetProductTypeQueries(type, badQueries, CancellationToken.None),
                    await Rest().SetLogProductTypeQueries(type, badQueries, CancellationToken.None)),
                ("create", Controller(_admin).CreateProductType(new CreateLogProductTypeRequestDto { Name = "Not A Name" }),
                    Rest().CreateLogProductType(new CreateLogProductTypeRequestDto { Name = "Not A Name" })),
            ];

            foreach (var (what, page, rest) in pairs)
            {
                Assert.True(StatusOf(rest) == 422, $"{what}: REST {StatusOf(rest)}");
                Assert.True(StatusOf(page) == 422, $"{what}: page {StatusOf(page)}");
                Assert.Equal(ErrorOf(rest).Error, ErrorOf(page).Error);
                Assert.Equal(ErrorOf(rest).Details.Keys.Order(StringComparer.Ordinal), ErrorOf(page).Details.Keys.Order(StringComparer.Ordinal));
            }

            // The keys the tab's fields carry (data-error-key): rules by rule and step, routes, the default class, the
            // masking of all types under "rules", the sensors and queries by item.
            var rules = ErrorOf(pairs[0].Page).Details.Keys;
            Assert.Contains("parsingRules[0].steps[0].pattern", rules);
            Assert.Contains("parsingRules[1].steps[0].values", rules);
            Assert.Contains("maskingRules[0].pattern", rules);
            Assert.Contains("classRoutes[0].class", rules);
            Assert.Contains("defaultClass", rules);
            Assert.Equal(["parsingRules[0].steps[1].kind"], ErrorOf(pairs[1].Page).Details.Keys);
            Assert.Contains("sources[0].include", ErrorOf(pairs[2].Page).Details.Keys);
            Assert.Contains("rules[1].kind", ErrorOf(pairs[3].Page).Details.Keys);
            Assert.Contains("sensors[0].periodMinutes", ErrorOf(pairs[4].Page).Details.Keys);
            Assert.Contains("sensors[1].name", ErrorOf(pairs[4].Page).Details.Keys);
            Assert.Contains("queries[0].name", ErrorOf(pairs[5].Page).Details.Keys);
            Assert.Contains("queries[1].query", ErrorOf(pairs[5].Page).Details.Keys);
            Assert.Empty(_records);
        }

        [Fact]
        public async Task AStoreRefusal_AndAChangeOfValueKind_AreThe422OfRest_OnTheirFields()
        {
            var (_, type) = await WorldAsync();
            var refused = DryRun(LogStoreCallStatus.Refused);
            var sensors = new SetLogProductTypeSensorsRequestDto { Sensors = [CountSensor("Errors", "level:=")] };
            var queries = new SetLogProductTypeQueriesRequestDto { Queries = [SavedQuery("Errors", "level:= | stats count()")] };

            var page = await Controller(_admin, refused).SetProductTypeSensors(type, sensors, CancellationToken.None);
            var rest = await Rest(refused).SetLogProductTypeSensors(type, sensors, CancellationToken.None);

            Assert.Equal(422, StatusOf(page));
            Assert.Equal(ErrorOf(rest).Error, ErrorOf(page).Error);
            Assert.Equal(ErrorOf(rest).Details.Keys, ErrorOf(page).Details.Keys);
            Assert.Equal(["sensors[0].filter"], ErrorOf(page).Details.Keys);
            Assert.Contains("The log store refused the query", Assert.Single(Assert.IsAssignableFrom<IEnumerable<string>>(ErrorOf(page).Details["sensors[0].filter"])));

            var pageQueries = await Controller(_admin, refused).SetProductTypeQueries(type, queries, CancellationToken.None);
            var restQueries = await Rest(refused).SetLogProductTypeQueries(type, queries, CancellationToken.None);

            Assert.Equal(422, StatusOf(pageQueries));
            Assert.Equal(ErrorOf(restQueries).Details.Keys, ErrorOf(pageQueries).Details.Keys);
            Assert.Equal(["queries[0].query"], ErrorOf(pageQueries).Details.Keys);
            Assert.Empty(_records);

            // A count saved, then the same name as an average: the server refuses the change of value kind under the stat.
            Assert.Equal(200, StatusOf(await Controller(_admin).SetProductTypeSensors(type, new SetLogProductTypeSensorsRequestDto { Sensors = [CountSensor("Latency")] },
                CancellationToken.None)));

            var average = new SetLogProductTypeSensorsRequestDto { Sensors = [CountSensor("Latency") with { Stat = "avg", Field = "duration" }] };
            var kindPage = await Controller(_admin).SetProductTypeSensors(type, average, CancellationToken.None);
            var kindRest = await Rest().SetLogProductTypeSensors(type, average, CancellationToken.None);

            Assert.Equal(422, StatusOf(kindPage));
            Assert.Equal(ErrorOf(kindRest).Details.Keys, ErrorOf(kindPage).Details.Keys);
            Assert.Contains("Rename it", Assert.Single(Assert.IsAssignableFrom<IEnumerable<string>>(ErrorOf(kindPage).Details["sensors[0].stat"])));
        }

        [Fact]
        public async Task WhatTheStoreCouldNotCheck_IsSavedAndNamedUnchecked()
        {
            var (_, type) = await WorldAsync();
            var away = DryRun(LogStoreCallStatus.Unreachable);

            var sensors = Assert.IsType<LogTypeSensorsDto>(BodyOf(await Controller(_admin, away).SetProductTypeSensors(type,
                new SetLogProductTypeSensorsRequestDto { Sensors = [CountSensor("Errors")] }, CancellationToken.None)));
            var queries = Assert.IsType<LogTypeQueriesDto>(BodyOf(await Controller(_admin, away).SetProductTypeQueries(type,
                new SetLogProductTypeQueriesRequestDto { Queries = [SavedQuery("Errors")] }, CancellationToken.None)));

            Assert.Equal(["Errors"], sensors.Unchecked);
            Assert.Equal(["Errors"], queries.Unchecked);
            Assert.Single(sensors.Sensors);
            Assert.Single(queries.Queries);
        }

        [Fact]
        public async Task AStaleWholeListOfTheTypeTab_IsThe409OfRest_AndChangesNothing()
        {
            var (product, type) = await WorldAsync();
            var read = Assert.IsType<LogProductTypeDto>(BodyOf(Controller(_admin).ProductType(type)));
            var masking = Assert.IsType<LogMaskingRulesDto>(BodyOf(Controller(_admin).MaskingRules()));
            var sensors = Assert.IsType<LogTypeSensorsDto>(BodyOf(Controller(_admin).ProductTypeSensors(type)));
            var queries = Assert.IsType<LogTypeQueriesDto>(BodyOf(Controller(_admin).ProductTypeQueries(type)));

            // Someone else saves each list after the page read it.
            var folder = new LogSourceDto { Kind = "folder", Module = "app", LogKind = "main", Path = "/var/log/app", Include = ["*.log"] };
            Assert.Equal(200, StatusOf(Rest().SetLogProductTypeSources(type, new SetLogProductTypeSourcesRequestDto { Sources = [folder] })));
            Assert.Equal(200, StatusOf(Rest().SetLogMaskingRules(new SetLogMaskingRulesRequestDto
            {
                Rules = [new LogMaskingRuleDto { Kind = "jsonKeys", Keys = ["password"] }],
                ExpectedRevision = masking.Revision,
            })));
            Assert.Equal(200, StatusOf(await Rest().SetLogProductTypeSensors(type, new SetLogProductTypeSensorsRequestDto { Sensors = [CountSensor("Other")] }, CancellationToken.None)));
            Assert.Equal(200, StatusOf(await Rest().SetLogProductTypeQueries(type, new SetLogProductTypeQueriesRequestDto { Queries = [SavedQuery("Other")] }, CancellationToken.None)));

            var before = Snapshot(product.Id, type);
            _records.Clear();

            var staleRules = new SetLogProductTypeRulesRequestDto { ExpectedRevision = read.Revision };
            var staleSources = new SetLogProductTypeSourcesRequestDto { Sources = [], ExpectedRevision = read.Revision };
            var staleMasking = new SetLogMaskingRulesRequestDto { Rules = [], ExpectedRevision = masking.Revision };
            var staleSensors = new SetLogProductTypeSensorsRequestDto { Sensors = [], ExpectedRevision = sensors.Revision };
            var staleQueries = new SetLogProductTypeQueriesRequestDto { Queries = [], ExpectedRevision = queries.Revision };

            (string What, IActionResult Page, IActionResult Api)[] pairs =
            [
                ("rules", Controller(_admin).SetProductTypeRules(type, staleRules), Rest().SetLogProductTypeRules(type, staleRules)),
                ("sources", Controller(_admin).SetProductTypeSources(type, staleSources), Rest().SetLogProductTypeSources(type, staleSources)),
                ("masking", Controller(_admin).SetMaskingRules(staleMasking), Rest().SetLogMaskingRules(staleMasking)),
                ("sensors", await Controller(_admin).SetProductTypeSensors(type, staleSensors, CancellationToken.None),
                    await Rest().SetLogProductTypeSensors(type, staleSensors, CancellationToken.None)),
                ("queries", await Controller(_admin).SetProductTypeQueries(type, staleQueries, CancellationToken.None),
                    await Rest().SetLogProductTypeQueries(type, staleQueries, CancellationToken.None)),
            ];

            foreach (var (what, page, rest) in pairs)
            {
                Assert.True(StatusOf(page) == 409, $"{what}: page {StatusOf(page)}");
                Assert.Equal(ErrorOf(rest), ErrorOf(page));
                Assert.Equal(ManagementApiErrors.ConflictCode, ErrorOf(page).Error);
                Assert.Contains("changed meanwhile", ErrorOf(page).Message);
            }

            Assert.Empty(_records);
            Assert.Equal(before, Snapshot(product.Id, type));

            // Read again, the same drafts save.
            var fresh = Assert.IsType<LogProductTypeDto>(BodyOf(Controller(_admin).ProductType(type)));
            var saved = Controller(_admin).SetProductTypeRules(type, new SetLogProductTypeRulesRequestDto { DefaultClass = "long", ExpectedRevision = fresh.Revision });

            Assert.Equal(200, StatusOf(saved));
            Assert.Equal(fresh.Revision + 1, Assert.IsType<LogProductTypeDto>(BodyOf(saved)).Revision);

            var freshMasking = Assert.IsType<LogMaskingRulesDto>(BodyOf(Controller(_admin).MaskingRules()));
            Assert.Equal(200, StatusOf(Controller(_admin).SetMaskingRules(new SetLogMaskingRulesRequestDto { Rules = [], ExpectedRevision = freshMasking.Revision })));
        }

        [Fact]
        public async Task QueryLinks_GiveEachStoresQueryLimitedToTheProduct_AndVmuiAsAPathOnHsmsOrigin()
        {
            var (product, type) = await WorldAsync();
            var options = BundledOptions();
            var addresses = new LogGateQueryAddresses(options);

            // Without a type a product has no saved queries.
            var none = Assert.IsType<ProductQueryLinksDto>(BodyOf(Controller(_admin, storeOptions: options, addresses: addresses).ProductQueryLinks(product.Id)));
            Assert.Null(none.ProductType);
            Assert.Empty(none.Queries);

            Assert.Equal(200, StatusOf(Controller(_admin).SetProductType(product.Id, new SetProductLogTypeRequestDto { ProductType = type })));
            Assert.Equal(200, StatusOf(await Controller(_admin).SetProductTypeQueries(type, new SetLogProductTypeQueriesRequestDto
            {
                Queries = [SavedQuery("<b>Errors", "level:error | stats count()"), SavedQuery("Joined", "level:error | union (level:warn)")],
            }, CancellationToken.None)));

            var links = Assert.IsType<ProductQueryLinksDto>(BodyOf(Controller(_admin, storeOptions: options, addresses: addresses).ProductQueryLinks(product.Id)));

            Assert.Equal(type, links.ProductType);
            Assert.Equal(["<b>Errors", "Joined"], links.Queries.Select(q => q.Name));
            Assert.Equal(["query-1", "query-2"], links.Queries.Select(q => q.Id));

            var errors = links.Queries[0];
            Assert.Equal(["short", "long"], errors.Links.Select(l => l.Class));
            Assert.All(errors.Links, link =>
            {
                Assert.Equal("product", link.Scope);
                Assert.Equal("0:0", link.Tenant);
                Assert.Contains("(level:error)", link.Query);
                Assert.StartsWith($"/logs/{link.Class}/select/vmui/#/?query=", link.Path);
                Assert.Contains(Uri.EscapeDataString(link.Query), link.Path);
                Assert.DoesNotContain("hsm.example.com", link.Path);
            });

            // A query that cannot be limited is given as written: scope type.
            Assert.All(links.Queries[1].Links, link => Assert.Equal("type", link.Scope));

            // Another store than the bundled one: no vmui path.
            var existing = Assert.IsType<ProductQueryLinksDto>(BodyOf(Controller(_admin).ProductQueryLinks(product.Id)));
            Assert.All(existing.Queries, q => Assert.Empty(q.Links));
        }

        [Fact]
        public async Task ThePage_OpensTheTypeAndSectionOfTheLink()
        {
            var (_, type) = await WorldAsync();

            var linked = Assert.IsType<ProductLogsPageViewModel>(Assert.IsType<ViewResult>(Controller(_admin).Index("types", null, type, "SENSORS")).Model);
            Assert.Equal("types", linked.Tab);
            Assert.Equal(type, linked.TypeName);
            Assert.Equal("sensors", linked.Section);

            using (var json = System.Text.Json.JsonDocument.Parse(linked.InitialJson))
            {
                Assert.Equal(type, json.RootElement.GetProperty("typeName").GetString());
                Assert.Equal("sensors", json.RootElement.GetProperty("section").GetString());
            }

            // An unknown type selects nothing (names are compared exactly); an unknown section opens the rules.
            var unknown = Assert.IsType<ProductLogsPageViewModel>(Assert.IsType<ViewResult>(Controller(_admin).Index("types", null, type.ToUpperInvariant(), "</script>")).Model);
            Assert.Null(unknown.TypeName);
            Assert.Equal("rules", unknown.Section);
        }


        // === The page ===

        [Fact]
        public async Task ThePage_ListsTheRootProducts_WithTheirTypeAndWhetherTheirLogsAreInUse()
        {
            var (product, type) = await WorldAsync();
            var idle = await AddProductAsync();
            Assert.Equal(200, StatusOf(Controller(_admin).SetProductType(product.Id, new SetProductLogTypeRequestDto { ProductType = type })));

            var listed = Assert.IsAssignableFrom<IReadOnlyList<ProductLogsListItemDto>>(BodyOf(Controller(_admin).Products()));

            var typed = Assert.Single(listed, p => p.ProductId == product.Id);
            Assert.Equal(type, typed.ProductType);
            Assert.True(typed.LogsInUse);

            var plain = Assert.Single(listed, p => p.ProductId == idle.Id);
            Assert.Null(plain.ProductType);
            Assert.False(plain.LogsInUse);
            Assert.False(plain.Unreadable);
        }

        [Fact]
        public async Task ThePage_OpensTheTabAndProductOfTheLink_AndCarriesItsDataAsEscapedJson()
        {
            var product = await _valuesCache.AddProductAsync($"<img src=x onerror=alert(1)>{Guid.NewGuid():N}"[..40], Guid.Empty);

            var view = Assert.IsType<ViewResult>(Controller(_admin).Index("products", product.Id));
            var model = Assert.IsType<ProductLogsPageViewModel>(view.Model);

            Assert.Equal("products", model.Tab);
            Assert.Equal(product.Id, model.ProductId);
            Assert.DoesNotContain("<", model.InitialJson);
            Assert.DoesNotContain(">", model.InitialJson);
            Assert.Contains("\\u003Cimg src=x onerror=alert(1)\\u003E", model.InitialJson);

            using var json = System.Text.Json.JsonDocument.Parse(model.InitialJson);
            Assert.Contains(json.RootElement.GetProperty("products").EnumerateArray(), p => p.GetProperty("productName").GetString() == product.DisplayName);

            Assert.Equal("names", Assert.IsType<ProductLogsPageViewModel>(Assert.IsType<ViewResult>(Controller(_admin).Index("NAMES")).Model).Tab);

            // No tab, or an unknown tab or product, opens the "Logs of a product" tab (#2118) with nothing selected.
            Assert.Equal("modules", Assert.IsType<ProductLogsPageViewModel>(Assert.IsType<ViewResult>(Controller(_admin).Index()).Model).Tab);

            var unknown = Assert.IsType<ProductLogsPageViewModel>(Assert.IsType<ViewResult>(Controller(_admin).Index("</script>", Guid.NewGuid())).Model);
            Assert.Equal("modules", unknown.Tab);
            Assert.Null(unknown.ProductId);
        }

        [Fact]
        public async Task ThePage_OpensTheHostsTabWithTheFiltersOfTheLink_AndDropsAFilterItDoesNotKnow()
        {
            var product = await AddProductAsync();

            var model = Assert.IsType<ProductLogsPageViewModel>(Assert.IsType<ViewResult>(
                Controller(_admin).Index("hosts", product.Id, platform: "windows", state: "notApplied")).Model);

            Assert.Equal(("hosts", product.Id, "windows", "notApplied"), (model.Tab, model.ProductId, model.HostPlatform, model.HostState));

            using var json = System.Text.Json.JsonDocument.Parse(model.InitialJson);
            Assert.Equal("windows", json.RootElement.GetProperty("hostPlatform").GetString());
            Assert.Equal("notApplied", json.RootElement.GetProperty("hostState").GetString());

            var unknown = Assert.IsType<ProductLogsPageViewModel>(Assert.IsType<ViewResult>(
                Controller(_admin).Index("hosts", null, platform: "<b>macos</b>", state: "NOTAPPLIED")).Model);
            Assert.Equal(((string)null, (string)null), (unknown.HostPlatform, unknown.HostState));
        }

        // The store and hosts tabs (#2043, step 8.6) answer what REST answers: the same validation keys.
        [Fact]
        public async Task TheStoreAndHostsTabReads_AnswerThe400KeysOfRest()
        {
            var volumes = await Controller(_admin).Volumes("2h");
            var hosts = Controller(_admin).AllHosts(null, "macos", null, null, 501);

            Assert.Equal((400, "window"), (StatusOf(volumes), string.Join(",", ErrorOf(volumes).Details.Keys)));
            Assert.Equal((400, "limit,platform"), (StatusOf(hosts), string.Join(",", ErrorOf(hosts).Details.Keys.Order(StringComparer.Ordinal))));
            Assert.Equal(StatusOf(await Rest().GetLogVolumes("2h")), StatusOf(volumes));
        }

        [Fact]
        public async Task AStoreNameAttachedFromTheNamesTab_IsALogNameOfTheProduct()
        {
            var product = await AddProductAsync();
            var name = $"legacy-{Guid.NewGuid():N}"[..20];

            var attached = Controller(_admin).AddLogName(product.Id, new AddLogNameRequestDto { Name = name, Tenant = "0:0" });

            Assert.Equal(200, StatusOf(attached));
            Assert.Contains(Assert.IsType<ProductLogsDto>(BodyOf(attached)).Names, n => n.Name == name);

            var names = Assert.IsAssignableFrom<IReadOnlyList<LogNameListItemDto>>(BodyOf(Controller(_admin).Names()));
            Assert.Contains(names, n => n.Name == name && n.ProductId == product.Id);

            var removed = Controller(_admin).RemoveLogName(product.Id, new ProductLogNameRequest { Name = name, Tenant = "0:0" });

            Assert.Equal(200, StatusOf(removed));
            Assert.DoesNotContain(Assert.IsType<ProductLogsDto>(BodyOf(removed)).Names, n => n.Name == name);
        }


        // === The world ===

        private sealed record Operation(string Action, bool IsWrite, Func<ProductLogsController, IActionResult> Call);

        // Every action, with arguments a call that is let in succeeds on (the product and the type exist).
        private IEnumerable<Operation> Operations(Guid product, string type) =>
        [
            new(nameof(ProductLogsController.Index), false, c => c.Index("products", product)),
            new(nameof(ProductLogsController.Products), false, c => c.Products()),
            new(nameof(ProductLogsController.Product), false, c => c.Product(product)),
            new(nameof(ProductLogsController.Hosts), false, c => c.Hosts(product)),
            new(nameof(ProductLogsController.ProductTypes), false, c => c.ProductTypes()),
            new(nameof(ProductLogsController.ProductType), false, c => c.ProductType(type)),
            new(nameof(ProductLogsController.FolderTenant), false, c => c.FolderTenant(_folderId)),
            new(nameof(ProductLogsController.Names), false, c => c.Names()),
            new(nameof(ProductLogsController.StoreNames), false, c => c.StoreNames()),
            new(nameof(ProductLogsController.Store), false, c => c.Store(hits: true).GetAwaiter().GetResult()),
            new(nameof(ProductLogsController.Volumes), false, c => c.Volumes("24h").GetAwaiter().GetResult()),
            new(nameof(ProductLogsController.AllHosts), false, c => c.AllHosts(product, "windows", "notApplied", 0, 50)),
            new(nameof(ProductLogsController.MaskingRules), false, c => c.MaskingRules()),
            new(nameof(ProductLogsController.ProductTypeSensors), false, c => c.ProductTypeSensors(type)),
            new(nameof(ProductLogsController.ProductTypeQueries), false, c => c.ProductTypeQueries(type)),
            new(nameof(ProductLogsController.ProductQueryLinks), false, c => c.ProductQueryLinks(product)),
            new(nameof(ProductLogsController.ProductModules), false, c => c.ProductModules(product)),
            new(nameof(ProductLogsController.SetProductModules), true, c => c.SetProductModules(product, new SetProductLogModulesRequestDto { Modules = [] })),
            new(nameof(ProductLogsController.RemoveReportedModuleFolder), true, c => c.RemoveReportedModuleFolder(product, new RemoveReportedModuleFolderRequestDto { Module = "Api", Host = "host-a" })),
            new(nameof(ProductLogsController.SetProductTypeModules), true, c => c.SetProductTypeModules(type, new SetLogProductTypeModulesRequestDto { Modules = [], Parsings = [] })),
            new(nameof(ProductLogsController.HostRules), false, c => c.HostRules(product)),
            new(nameof(ProductLogsController.Deletions), false, c => c.Deletions(CancellationToken.None).GetAwaiter().GetResult()),

            new(nameof(ProductLogsController.SetProductType), true, c => c.SetProductType(product, new SetProductLogTypeRequestDto { ProductType = type })),
            new(nameof(ProductLogsController.AddLogName), true, c => c.AddLogName(product, new AddLogNameRequestDto { Name = _legacyName })),
            new(nameof(ProductLogsController.RemoveLogName), true, c => c.RemoveLogName(product, new ProductLogNameRequest { Name = _legacyName })),
            new(nameof(ProductLogsController.SetProductSources), true, c => c.SetProductSources(product, new SetProductLogSourcesRequestDto())),
            new(nameof(ProductLogsController.SetFolderTenant), true, c => c.SetFolderTenant(_folderId, new SetFolderLogTenantRequestDto { Tenant = "3:7" })),
            new(nameof(ProductLogsController.ReleaseOrphanedNames), true, c => c.ReleaseOrphanedNames(_deletedProductId)),

            new(nameof(ProductLogsController.CreateProductType), true, c => c.CreateProductType(new CreateLogProductTypeRequestDto { Name = UniqueType() })),
            new(nameof(ProductLogsController.UpdateProductType), true, c => c.UpdateProductType(type, new UpdateLogProductTypeRequestDto { Description = "changed" })),
            new(nameof(ProductLogsController.SetProductTypeSources), true, c => c.SetProductTypeSources(type, new SetLogProductTypeSourcesRequestDto { Sources = [] })),
            new(nameof(ProductLogsController.SetProductTypeRules), true, c => c.SetProductTypeRules(type, new SetLogProductTypeRulesRequestDto())),
            new(nameof(ProductLogsController.PreviewProductTypeRules), false, c => c.PreviewProductTypeRules(type,
                new PreviewLogProductTypeRulesRequestDto { Lines = [new LogPreviewLineRequestDto { Message = "a line" }] }, CancellationToken.None).GetAwaiter().GetResult()),
            new(nameof(ProductLogsController.SetMaskingRules), true, c => c.SetMaskingRules(new SetLogMaskingRulesRequestDto { Rules = [] })),
            new(nameof(ProductLogsController.SetProductTypeSensors), true, c => c.SetProductTypeSensors(type,
                new SetLogProductTypeSensorsRequestDto { Sensors = [CountSensor("Errors")] }, CancellationToken.None).GetAwaiter().GetResult()),
            new(nameof(ProductLogsController.SetProductTypeQueries), true, c => c.SetProductTypeQueries(type,
                new SetLogProductTypeQueriesRequestDto { Queries = [SavedQuery("Errors")] }, CancellationToken.None).GetAwaiter().GetResult()),
            new(nameof(ProductLogsController.PreviewDeletion), true, c => c.PreviewDeletion(Deletion(), CancellationToken.None).GetAwaiter().GetResult()),
            new(nameof(ProductLogsController.RunDeletion), true, c => c.RunDeletion(Confirmed(c), CancellationToken.None).GetAwaiter().GetResult()),
            new(nameof(ProductLogsController.StopDeletion), true, c => c.StopDeletion("short", "5", CancellationToken.None).GetAwaiter().GetResult()),
            // A type no product has: the other is set on the product above.
            new(nameof(ProductLogsController.DeleteProductType), true, c => c.DeleteProductType(_spareType)),
        ];

        private static LogDeletionRequestDto Deletion() => new() { Name = "gone", Tenant = "0:0", StorageClass = "short" };

        // The deletion the page's user previewed, with its token (none when the preview was refused).
        private static RunLogDeletionRequestDto Confirmed(ProductLogsController controller)
        {
            var preview = (controller.PreviewDeletion(Deletion(), CancellationToken.None).GetAwaiter().GetResult() as ObjectResult)?.Value as LogDeletionPreviewDto;

            return new() { Name = "gone", Tenant = "0:0", StorageClass = "short", From = preview?.From, To = preview?.To, ConfirmationToken = preview?.ConfirmationToken };
        }

        private static IEnumerable<MethodInfo> Actions() =>
            typeof(ProductLogsController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => !m.IsSpecialName && m.GetCustomAttribute<NonActionAttribute>() is null);

        private async Task<(ProductModel Product, string Type)> WorldAsync()
        {
            var product = await AddProductAsync();
            var type = $"type-{Guid.NewGuid():N}"[..20];

            Assert.True(_model.CreateType(type, null, InitiatorInfo.AsUser("setup")).Success);

            _spareType = UniqueType();
            Assert.True(_model.CreateType(_spareType, null, InitiatorInfo.AsUser("setup")).Success);

            // A deleted product whose names stay reserved until released.
            var deleted = await AddProductAsync();
            Assert.True(_model.AddLogName(deleted.Id, $"gone_{Guid.NewGuid():N}", null, InitiatorInfo.AsUser("setup")).Success);
            await _valuesCache.RemoveProductAsync(deleted.Id, InitiatorInfo.AsUser("setup"));
            _deletedProductId = deleted.Id;

            // A row the product's module reported from a host (#2118), for the page's Remove.
            Assert.Null(_model.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", InitiatorInfo.AsCollector("api-key", false)));

            _records.Clear();

            return (product, type);
        }

        // What any refused write could have changed.
        private string Snapshot(Guid product, string type) => string.Join("|",
            _model.GetProduct(product).Value.Model.Revision,
            _model.GetProductType(type) is { Success: true } found ? found.Value.Revision.ToString() : "none",
            _model.GetProductTypes().Count,
            _model.GetFolderTenant(_folderId)?.ToString() ?? "default",
            _model.GetLogNames(false).Count,
            _model.GetGlobalMasking().Revision,
            _model.GetTypeSensors(type) is { Success: true } sensors ? sensors.Value.Revision.ToString() : "none",
            _model.GetTypeQueries(type) is { Success: true } queries ? queries.Value.Revision.ToString() : "none");

        private ProductLogsAdministrationService Service(HSMServer.Core.LogSensors.LogSensorDryRun dryRun = null, LogStoreOptions storeOptions = null,
            ILogQueryAddresses addresses = null)
        {
            var store = new UnconfiguredLogStore();

            return new ProductLogsAdministrationService(_model, _storeNames, store, store, _folders.Object, _authorization.Object, _users.Object, _hosts,
                dryRun, null, storeOptions, addresses, deletions: _deletions);
        }

        private ProductLogsController Controller(User user, HSMServer.Core.LogSensors.LogSensorDryRun dryRun = null, LogStoreOptions storeOptions = null,
            ILogQueryAddresses addresses = null) =>
            new(_users.Object, Service(dryRun, storeOptions, addresses))
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } },
            };

        // The REST twin, called with an administrator's token.
        private ProductLogsApiController Rest(HSMServer.Core.LogSensors.LogSensorDryRun dryRun = null) =>
            new(Service(dryRun))
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(HsmApiTokenClaims.OwnerUserId, TokenOwnerId.ToString())],
                            HsmApiTokenDefaults.AuthenticationScheme)),
                    },
                },
            };

        private static IActionResult Authorize(User user)
        {
            var context = new AuthorizationFilterContext(
                new ActionContext(new DefaultHttpContext { User = user }, new RouteData(), new ActionDescriptor()), []);

            new AuthorizeIsAdminAttribute().OnAuthorization(context);

            return context.Result;
        }

        private Task<ProductModel> AddProductAsync() => _valuesCache.AddProductAsync($"product_{Guid.NewGuid():N}", Guid.Empty);

        private static string UniqueType() => $"type-{Guid.NewGuid():N}"[..20];

        private static LogSavedQueryDto SavedQuery(string name, string query = "level:error | stats count()") => new() { Name = name, Query = query };

        private static LogSensorDefinitionDto CountSensor(string name, string filter = "level:error") => new()
        {
            Name = name,
            Filter = filter,
            Stat = "count",
            PeriodMinutes = 5,
        };

        // A dry run over a store whose query endpoint answers every query with the given status.
        private static HSMServer.Core.LogSensors.LogSensorDryRun DryRun(LogStoreCallStatus status)
        {
            var client = new Mock<ILogStoreClient>();
            client.Setup(c => c.QueryAsync(It.IsAny<LogStoreTarget>(), It.IsAny<string>(), It.IsAny<LogStoreScope>(), It.IsAny<int>(),
                                           It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(status == LogStoreCallStatus.Ok
                      ? LogStoreResult<LogStoreRows>.Ok(new LogStoreRows([], false))
                      : LogStoreResult<LogStoreRows>.Fail(status, "cannot parse `query` arg: unexpected token"));

            return new HSMServer.Core.LogSensors.LogSensorDryRun(BundledOptions(), client.Object);
        }

        private static LogStoreOptions BundledOptions()
        {
            LogStoreTarget At(string name) => new()
            {
                ClassName = name,
                WriteUri = new Uri($"https://hsm.example.com/logs/{name}"),
                AccountId = 0,
                ProjectId = 0,
                StreamFields = LogStoreOptions.BundledStreamFields,
                NameField = LogStoreOptions.BundledNameField,
                ReadUri = new Uri($"http://logs-{name}:9428/logs/{name}"),
                IsBundled = true,
            };

            return new() { Mode = LogStoreMode.Bundled, Targets = [At("short"), At("long")] };
        }

        private static int StatusOf(IActionResult result) =>
            result switch
            {
                ViewResult => 200,
                ObjectResult objectResult => objectResult.StatusCode ?? 200,
                StatusCodeResult codeResult => codeResult.StatusCode,
                _ => throw new InvalidOperationException($"unexpected result type {result.GetType().Name}"),
            };

        private static object BodyOf(IActionResult result) => Assert.IsAssignableFrom<ObjectResult>(result).Value;

        private static ManagementApiErrorDto ErrorOf(IActionResult result) => Assert.IsType<ManagementApiErrorDto>(BodyOf(result));
    }
}
