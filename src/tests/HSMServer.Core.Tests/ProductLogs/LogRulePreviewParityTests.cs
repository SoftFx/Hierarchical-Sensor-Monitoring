using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Preview;
using HSMServer.Core.ProductLogs.Vrl;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    /// <summary>
    /// The rules preview (#2043, D2) against Vector itself: for every line of a corpus of rules and lines, what the .NET
    /// preview answers (the masked message, the fields the rules produced, the failure markers, the class, or that the line
    /// is dropped) is turned into the expectation of a <c>vector test</c> of the generated transforms, and Vector must produce
    /// exactly that. The corpus covers masking of every kind, parse steps of every kind, drop, class routes (an unknown class
    /// included), failure paths, a CRLF line, a multi-line message and the Rust regex dialect points the translation handles.
    /// Runs under HSM_VECTOR_TESTS=1, as <see cref="LogVrlGeneratorVectorTests"/>.
    /// </summary>
    [Collection(VectorAloneCollection.Name)]
    public sealed class LogRulePreviewParityTests
    {
        private static readonly string[] Classes = ["long", "short", "standard"];

        private static readonly LogVrlOptions Options = new() { DefaultClass = "standard" };


        public sealed record Case(string Name, string Type, string Application, string Log, string Message);


        // === The corpus ===

        internal static LogRuleSet TextRules() => new(
            [
                new LogMaskingRule { Id = "fix", Kind = LogMaskingKind.FixTags, Tags = [554, 925] },
                new LogMaskingRule { Id = "pw-json", Kind = LogMaskingKind.JsonKeys, Keys = ["password"] },
            ],
            [
                new LogProductType
                {
                    Name = "tts",
                    MaskingRules =
                    [
                        new LogMaskingRule { Id = "pw", Kind = LogMaskingKind.Regex, Pattern = @"pw=\S+", Replacement = "pw=***" },
                        new LogMaskingRule { Id = "api", Kind = LogMaskingKind.JsonKeys, Keys = ["apiKey"] },
                    ],
                    ParsingRules =
                    [
                        new LogParsingRule
                        {
                            Id = "text", Application = "svc",
                            Steps =
                            [
                                new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Regex, Pattern = @"^(?P<lvl>[a-z]+) (?P<rest>.*)$" },
                                new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Logfmt, Source = "rest" },
                                new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "who", Source = "user" },
                                new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "level_name", Source = "lvl", Table = new Dictionary<string, string> { ["info"] = "INFO", ["warn"] = "WARNING" }, Value = "OTHER" },
                                new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "origin", Value = "Fixed" },
                                new LogRuleStep { Kind = LogRuleStepKind.Rename, Source = "who", Field = "account" },
                                new LogRuleStep { Kind = LogRuleStepKind.Convert, Field = "n", To = "integer" },
                                new LogRuleStep { Kind = LogRuleStepKind.Convert, Field = "f", To = "float" },
                                new LogRuleStep { Kind = LogRuleStepKind.Convert, Field = "ok", To = "boolean" },
                                new LogRuleStep { Kind = LogRuleStepKind.Convert, Field = "lvl", To = "upper" },
                                new LogRuleStep { Kind = LogRuleStepKind.Convert, Field = "origin", To = "lower" },
                                new LogRuleStep { Kind = LogRuleStepKind.Timestamp, Source = "when", Format = "%Y-%m-%dT%H:%M:%S" },
                                new LogRuleStep { Kind = LogRuleStepKind.Drop, Field = "lvl", Values = ["TRACE"] },
                            ],
                        },
                        new LogParsingRule { Id = "json", Application = "jsapp", Steps = [new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Json }] },
                        new LogParsingRule
                        {
                            Id = "kv", Application = "kv*",
                            Steps =
                            [
                                new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.KeyValue },
                                new LogRuleStep { Kind = LogRuleStepKind.Convert, Field = "count", To = "integer" },
                            ],
                        },
                        new LogParsingRule
                        {
                            Id = "opt", Application = "opt",
                            Steps = [new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Regex, Pattern = @"^(?P<a>x)?(?P<b>y+)(?P<c>z*)" }],
                        },
                        new LogParsingRule
                        {
                            Id = "fails", Application = "bad", Log = "?ain",
                            Steps = [new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Regex, Pattern = @"^(?P<num>\d+)$" }],
                        },
                        new LogParsingRule
                        {
                            Id = "dialect", Application = "dialect",
                            Steps =
                            [
                                new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Regex, Pattern = @"(?-u)^(?P<word>\w+)\s(?P<digits>[[:digit:]]+)(?P<tail>(?u:\D*))" },
                                new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Regex, Source = "tail", Pattern = @"(?i)(?P<tag>TAG)\x{41}?" },
                            ],
                        },
                    ],
                    ClassRoutes = [new LogClassRoute("jsapp", "*", "short"), new LogClassRoute("svc", "audit*", "long"), new LogClassRoute("legacy", "*", "archive")],
                },
            ]);

        internal static Case[] TextCases() =>
        [
            new("every step of the text rule", "tts", "svc", "main", "info user=bob n=5 f=1.5 ok=true when=2026-01-02T03:04:05 pw=hunter2"),
            new("a conversion that fails marks the rule; a route picks the class", "tts", "svc", "audit.log", "warn user=al n=x f=2 ok=maybe"),
            new("the drop step drops the line", "tts", "svc", "main", "trace user=bob"),
            new("a CRLF line keeps its carriage return in the last field", "tts", "svc", "main", "info user=bob n=7\r"),
            new("a line break before the end: $ is the end of the text", "tts", "svc", "main", "info user=z\n"),
            new("a multi-line message fails the anchored rule", "tts", "svc", "main", "info first\nsecond"),
            new("unicode upper case and a quoted value", "tts", "svc", "main", "info user=\"Ünï cødé\" ok=YES f=1e3"),
            new("JSON keys of both scopes are masked; the JSON rule's fields and class", "tts", "jsapp", "main",
                """{"apiKey":"k-1","level":"info","nested":{"password":"p","n":[1,2.5,true,null]},"big":1e20,"small":0.00001}"""),
            new("JSON with escapes is masked in its canonical form", "tts", "jsapp", "main",
                """{"zeta":1,"inner":"{\"apiKey\":\"s-in\",\"n\":1}","x":"é\u0001","Alpha":[1.0,-0.0]}"""),
            new("text that is not JSON fails the JSON rule", "tts", "jsapp", "main", "not json at all"),
            new("a JSON value nested too deep fails the masking", "tts", "jsapp", "main", """{"password":[[[["s-deep"]]]]}"""),
            new("key-value: repeated keys, a bare key, quotes, an empty value", "tts", "kv-1", "main", "a=1 a=2 flag q=\"x y\" count=3 e= k=v"),
            new("key-value: a count that is not a number fails the rule", "tts", "kv-2", "main", "count=many z = 1"),
            new("FIX tags of all types are masked; the store's default class", "tts", "gw", "fix", "8=FIX.4.4|554=hunter2|925=new|10=1"),
            new("an optional group that did not take part sets no field", "tts", "opt", "main", "yyy-rest"),
            new("a rule whose pattern does not match fails", "tts", "bad", "main", "abc"),
            new("a log glob with '?' that does not match runs no rule", "tts", "bad", "mains", "abc"),
            new("a route to a class the store does not have", "tts", "legacy", "x", "plain"),
            new("(?-u), a POSIX class, (?i) and \\x{..}", "tts", "dialect", "main", "word_1 0123 rest TAGA"),
            new("a line of another application passes as it is", "tts", "other", "main", "nothing to do"),
        ];

        internal static LogRuleSet TimeRules()
        {
            LogParsingRule Rule(string id, string format) => new()
            {
                Id = id, Application = id,
                Steps =
                [
                    new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Regex, Pattern = @"^(?P<t>.*)$" },
                    new LogRuleStep { Kind = LogRuleStepKind.Timestamp, Source = "t", Format = format },
                ],
            };

            return new([],
            [
                new LogProductType
                {
                    Name = "time",
                    ParsingRules =
                    [
                        Rule("clf", "%d/%b/%Y:%H:%M:%S %z"),
                        Rule("frac", "%Y-%m-%dT%H:%M:%S%.f"),
                        Rule("epoch", "%s"),
                        Rule("rfc", "%+"),
                        Rule("dateonly", "%Y-%m-%d"),
                        Rule("syslog", "%b %e %H:%M:%S %Y"),
                        Rule("ampm", "%d/%m/%y %I:%M:%S %p"),
                        Rule("compact", "%Y%m%d%H%M%S"),
                    ],
                },
            ]);
        }

        internal static Case[] TimeCases() =>
        [
            new("a CLF time with an offset", "time", "clf", "main", "10/Oct/2000:13:55:36 -0700"),
            new("a fraction of six digits", "time", "frac", "main", "2026-01-02T03:04:05.123456"),
            new("a fraction of nine digits", "time", "frac", "main", "2026-01-02T03:04:05.123456789"),
            new("no fraction where it is optional", "time", "frac", "main", "2026-01-02T03:04:05"),
            new("single digits", "time", "frac", "main", "2026-1-2T3:4:5"),
            new("trailing text fails", "time", "frac", "main", "2026-01-02T03:04:05 x"),
            new("seconds since the epoch", "time", "epoch", "main", "1700000000"),
            new("RFC 3339 with Z", "time", "rfc", "main", "2026-01-02T03:04:05.5Z"),
            new("RFC 3339 with an offset", "time", "rfc", "main", "2026-01-02T03:04:05+01:00"),
            new("a date alone is not enough", "time", "dateonly", "main", "2026-01-02"),
            new("a syslog time with a padded day", "time", "syslog", "main", "Jan  2 03:04:05 2026"),
            new("twelve hours", "time", "ampm", "main", "02/01/26 03:04:05 PM"),
            new("an impossible date fails", "time", "compact", "main", "20260230030405"),
            new("a compact time", "time", "compact", "main", "20260102030405"),
        ];

        internal static LogRuleSet ReplacementRules() => new([],
        [
            new LogProductType
            {
                Name = "repl",
                MaskingRules =
                [
                    new LogMaskingRule { Id = "named", Kind = LogMaskingKind.Regex, Pattern = @"(?P<k>secret)=(?P<v>\w+)", Replacement = "${k}=<$v-len>" },
                    new LogMaskingRule { Id = "digits", Kind = LogMaskingKind.Regex, Pattern = @"(card) (\d{4})\d{8}(\d{4})", Replacement = "$1 $2-xxxx-$3a $$ $9" },
                    new LogMaskingRule { Id = "ci", Kind = LogMaskingKind.Regex, Pattern = @"(?i)token:\s*\S+", Replacement = "token: ***" },
                    new LogMaskingRule { Id = "empty", Kind = LogMaskingKind.Regex, Pattern = "x*", Replacement = "-" },
                ],
            },
        ]);

        internal static Case[] ReplacementCases() =>
        [
            new("named groups, $name and ${name}", "repl", "app", "main", "a secret=abc b"),
            new("numbered groups, $1a reads group '1a', $$ and a missing group", "repl", "app", "main", "card 1234567812345678"),
            new("an empty match after a match is skipped as Rust skips it", "repl", "app", "main", "axxb"),
            new("case-insensitive", "repl", "app", "main", "TOKEN:   abc def"),
        ];


        internal static LogRuleSet JsonKeyRules() => new(
            [new LogMaskingRule { Id = "all", Kind = LogMaskingKind.JsonKeys, Keys = ["password"] }],
            [
                new LogProductType
                {
                    Name = "js",
                    MaskingRules = [new LogMaskingRule { Id = "own", Kind = LogMaskingKind.JsonKeys, Keys = ["apiKey"] }],
                    ParsingRules =
                    [
                        new LogParsingRule { Id = "json", Application = "app", Steps = [new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Json }] },
                        new LogParsingRule { Id = "lf", Application = "lf", Steps = [new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Logfmt }] },
                    ],
                },
            ]);

        // A backslash and a 'u', written so that no tool on the way reads them as an escape.
        private static readonly string U = "\\" + "u";

        // A JSON text written inside a JSON string, escaped as a JSON encoder writes it.
        private static string Embed(string json) =>
            JsonSerializer.Serialize(json, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

        private static string NestedInStrings(int levels, string secretKey, string secret)
        {
            var json = $"{{\"{secretKey}\":\"{secret}\",\"n\":1}}";

            for (var i = 0; i < levels; i++)
                json = $"{{\"a\":{Embed(json)}}}";

            return json;
        }

        internal static Case[] JsonKeyCases() =>
        [
            new("a number", "js", "app", "main", """{"password":12345,"level":"info"}"""),
            new("a boolean and null", "js", "app", "main", """{"password":true,"apiKey":null}"""),
            new("another case", "js", "app", "main", """{"APIKEY":"s-case"}"""),
            new("an array", "js", "app", "main", """{"password":["s-a1",{"x":"s-a2"}],"n":1}"""),
            new("a nested object", "js", "app", "main", """{"cfg":{"apiKey":"s-nest","port":1}}"""),
            new("JSON inside a string", "js", "app", "main", """{"inner":"{\"apiKey\":\"s-in\",\"n\":1}"}"""),
            new("JSON inside a string, with an escaped quote", "js", "app", "main", """{"inner":"{\"apiKey\":\"a\\\"s-q\"}"}"""),
            new("JSON inside a string, pretty-printed", "js", "app", "main", """{"inner":"{\n  \"password\": \"s-pp\"\n}"}"""),
            new("a key spelled with a \\u escape", "js", "app", "main", $"{{\"api{U}004bey\":\"s-top\",\"level\":\"info\"}}"),
            new("an escaped key two strings deep", "js", "app", "main", NestedInStrings(2, $"api{U}004bey", "s-in2")),
            new("a plain key three strings deep", "js", "app", "main", NestedInStrings(3, "password", "s-in3p")),
            new("a plain key four strings deep is not stored", "js", "app", "main", NestedInStrings(4, "password", "s-in4p")),
            new("an escaped key in text that is not JSON is not stored", "js", "app", "main", $"body={{\"pass{U}0077ord\":\"s-txt\"}}"),
            new("text with a \\u that names no key", "js", "app", "main", "open C:\\users\\data"),
            new("a parsed logfmt field named by a masking rule", "js", "lf", "main", "password=s-lf level=info"),
            new("JSON keys in a line no rule parses", "js", "other", "main", """{"apiKey":"s-other","list":[1,{"password":"x"}]}"""),
        ];


        // === The tests ===

        [VectorFact]
        public void ThePreview_EqualsVector_OnMaskingParsingDropRoutesAndFailures() => AssertParity(TextRules(), TextCases());

        [VectorFact]
        public void ThePreview_EqualsVector_OnJsonKeyMaskingOfEverySpelling() => AssertParity(JsonKeyRules(), JsonKeyCases());

        [VectorFact]
        public void ThePreview_EqualsVector_OnTimestampFormats() => AssertParity(TimeRules(), TimeCases());

        [VectorFact]
        public void ThePreview_EqualsVector_OnRustReplacementsAndEmptyMatches() => AssertParity(ReplacementRules(), ReplacementCases());

        /// <summary>
        /// The preview's own step: a value the credentials check of the log sensors still finds after the masking is redacted
        /// in the answer, where the host (with no rule for it) stores it. The one difference by design, said by the answer
        /// (<c>redactions</c>).
        /// </summary>
        [VectorFact]
        public void TheCredentialsCheck_RedactsInThePreviewOnly_AndSaysSo()
        {
            var rules = new LogRuleSet([], [new LogProductType { Name = "tts", ParsingRules = [new LogParsingRule { Id = "json", Steps = [new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Json }] }] }]);
            var line = new Case("a token no rule masks", "tts", "app", "main", """{"token":"abcdefghijkl","level":"info"}""");

            var preview = new LogRulePreview(rules, "tts", Options).Run(Input(line));

            Assert.Equal(1, preview.Redactions);
            Assert.DoesNotContain("abcdefghijkl", preview.Message);
            Assert.Equal("***", Assert.IsType<string>(preview.Fields["token"]));

            RunInVector(rules, Test(line.Name, Line(line), LogVrlGenerator.ClassOutput(Router(), "standard"),
                ".token == \"abcdefghijkl\"", "contains(string!(.message), \"abcdefghijkl\")"));
        }


        // === The harness ===

        private static void AssertParity(LogRuleSet rules, Case[] cases)
        {
            var errors = new ProductLogsValidator.Errors();

            foreach (var type in rules.Types)
                ProductLogsValidator.CheckRules(new LogTypeRules { ParsingRules = type.ParsingRules, MaskingRules = type.MaskingRules, ClassRoutes = type.ClassRoutes, DefaultClass = type.DefaultClass }, null, errors);

            ProductLogsValidator.CheckMaskingRules(rules.GlobalMasking, "global", errors);
            Assert.False(errors.Any, errors.ToString());

            var router = Router();
            var tests = new List<JsonObject>();

            foreach (var line in cases)
            {
                var preview = new LogRulePreview(rules, line.Type, Options);
                var result = preview.Run(Input(line));

                Assert.Empty(preview.Problems);
                Assert.True(result.Redactions == 0, $"{line.Name}: the credentials check redacted the line, which the host does not do");
                Assert.True(result.Notes.Count == 0, $"{line.Name}: {string.Join("; ", result.Notes)}");

                if (result.Dropped)
                {
                    tests.Add(DropTest(line.Name, Line(line), [.. Classes.Select(c => LogVrlGenerator.ClassOutput(router, c)), $"{router.OutputId}._unmatched"]));
                    continue;
                }

                var expected = Vrl.NewObject();

                foreach (var (key, value) in result.Fields)
                    expected[key] = value;

                expected[Options.MessageField] = result.Message;

                if (result.RuleFailed is not null)
                    expected[Options.FailureField] = result.RuleFailed;

                if (result.MaskingFailed)
                    expected[Options.MaskingFailedField] = true;

                var output = result.Class is not null && Classes.Contains(result.Class)
                    ? LogVrlGenerator.ClassOutput(router, result.Class)
                    : $"{router.OutputId}._unmatched";

                // Vector's tests give every event the time it was made at; the host's sources give it the time read. Only a
                // Timestamp step's time is compared.
                var ignored = ProductLogsValidator.StampedFields.Concat(expected.ContainsKey(Options.TimeField) ? [] : [Options.TimeField]);
                var stamped = string.Join(", ", ignored.Order(StringComparer.Ordinal).Select(LogVrlGenerator.Str));

                tests.Add(Test(line.Name, Line(line), output,
                    $"parse_json!(encode_json(filter(object!(.)) -> |hsm_k, _hsm_v| {{ !includes([{stamped}], hsm_k) }})) == parse_json!({LogVrlGenerator.Str(Vrl.EncodeJson(expected))})",
                    ".product == \"real\"", ".host == \"h1\"", $".product_type == {LogVrlGenerator.Str(line.Type)}"));
            }

            RunInVector(rules, [.. tests]);
        }

        internal static LogPreviewInput Input(Case line) => new()
        {
            Message = line.Message,
            Application = line.Application,
            Log = line.Log,
            Product = "real",
            Host = "h1",
        };

        private static JsonObject Line(Case line) => new()
        {
            ["product"] = "real",
            ["product_type"] = line.Type,
            ["host"] = "h1",
            ["application"] = line.Application,
            ["log"] = line.Log,
            ["message"] = line.Message,
        };

        private static VrlStage Router() => LogVrlGenerator.ClassRouter(Classes, "x", Options);

        private static void RunInVector(LogRuleSet rules, params JsonObject[] tests)
        {
            Assert.NotEmpty(tests);

            var stages = LogVrlGenerator.All(rules, "in", Options);
            var router = LogVrlGenerator.ClassRouter(Classes, stages.OutputId, Options);
            var transforms = LogVrlGenerator.ToTransforms(stages);

            foreach (var component in router.Components)
                transforms[component.Id] = component.Definition.DeepClone();

            var config = new JsonObject
            {
                ["sources"] = new JsonObject { ["in"] = new JsonObject { ["type"] = "demo_logs", ["format"] = "shuffle", ["lines"] = new JsonArray("x") } },
                ["transforms"] = transforms,
                ["sinks"] = new JsonObject
                {
                    ["out"] = new JsonObject
                    {
                        ["type"] = "blackhole",
                        ["inputs"] = new JsonArray([.. Classes.Select(c => (JsonNode)LogVrlGenerator.ClassOutput(router, c)), $"{router.OutputId}._unmatched"]),
                    },
                },
                ["tests"] = new JsonArray([.. tests]),
            };

            var folder = Path.Combine(Path.GetTempPath(), "hsm-preview-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);

            try
            {
                File.WriteAllText(Path.Combine(folder, "vector.json"), config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

                var (exit, output) = Run("docker", $"run --rm -v \"{folder}:/w\" {VectorFactAttribute.Image} test /w/vector.json");

                Assert.True(exit == 0, $"vector test exited {exit}:\n{output}");
            }
            finally
            {
                Directory.Delete(folder, recursive: true);
            }
        }

        private static JsonObject Test(string name, JsonObject line, string output, params string[] conditions) => new()
        {
            ["name"] = name,
            ["inputs"] = new JsonArray(new JsonObject { ["insert_at"] = "hsm_logs_mask", ["type"] = "log", ["log_fields"] = line }),
            ["outputs"] = new JsonArray(new JsonObject
            {
                ["extract_from"] = output,
                ["conditions"] = new JsonArray(new JsonObject
                {
                    ["type"] = "vrl",
                    ["source"] = string.Join("\n", conditions.Select(c => $"assert!({c})")),
                }),
            }),
        };

        private static JsonObject DropTest(string name, JsonObject line, string[] outputs) => new()
        {
            ["name"] = name,
            ["inputs"] = new JsonArray(new JsonObject { ["insert_at"] = "hsm_logs_mask", ["type"] = "log", ["log_fields"] = line }),
            ["no_outputs_from"] = new JsonArray([.. outputs.Select(o => (JsonNode)o)]),
        };

        private static (int Exit, string Output) Run(string file, string arguments)
        {
            using var process = Process.Start(new ProcessStartInfo(file, arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            })!;

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(TimeSpan.FromMinutes(3)))
            {
                process.Kill(entireProcessTree: true);
                return (-1, "timed out");
            }

            return (process.ExitCode, stdout.Result + stderr.Result);
        }
    }
}
