using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Vrl;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    /// <summary>Runs when HSM_VECTOR_TESTS=1 and Docker can run the Vector image; skipped otherwise.</summary>
    public sealed class VectorFactAttribute : FactAttribute
    {
        public const string Image = "timberio/vector:0.63.0-debian";

        public VectorFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("HSM_VECTOR_TESTS") != "1")
                Skip = $"Set HSM_VECTOR_TESTS=1 to run the generated host configuration in Vector ({Image}, through Docker)";
        }
    }


    /// <summary>
    /// A child process started with redirected output inherits every inheritable handle of this process (LevelDB opens its
    /// files inheritable on Windows): the Vector tests run alone, never beside a class that has a database open.
    /// </summary>
    [CollectionDefinition(Name, DisableParallelization = true)]
    public sealed class VectorAloneCollection
    {
        public const string Name = "Vector child process (alone)";
    }


    /// <summary>
    /// The generated transforms run by Vector itself (<c>vector test</c>), as the host configuration would run them: a
    /// field a parser produces cannot change whose line it is, the masking rules mask, what an administrator wrote stays
    /// a literal, a rule that fails leaves the line as text with its marker, and each class leaves by its own output.
    /// </summary>
    [Collection(VectorAloneCollection.Name)]
    public sealed class LogVrlGeneratorVectorTests
    {
        private static readonly string[] Classes = ["long", "short", "standard"];


        [VectorFact]
        public void TheGeneratedHostTransforms_PassVectorsOwnTests()
        {
            var rules = LogVrlGeneratorTests.SampleRules();

            rules = rules with
            {
                Types =
                [
                    .. rules.Types,
                    new LogProductType
                    {
                        Name = "rx",
                        ParsingRules =
                        [
                            new LogParsingRule
                            {
                                Id = "rule-rx",
                                // Refused by the validator; here it proves the restamp guard on its own.
                                Steps = [new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Regex, Pattern = @"^(?P<product>\w+) (?P<lvl>\w+)" }],
                            },
                        ],
                    },
                ],
            };

            var note = "{{ .host }}\" + \"x";
            var router = Router();

            RunInVector(rules,
                    Test("a parsed JSON field cannot change whose line it is; JSON keys are masked before parsing",
                        Line("tts", "webapp", "main", """{"product":"evil","host":"evil","kind":"evil","level":"info","apiKey":"k-123"}"""),
                        LogVrlGenerator.ClassOutput(router, "long"),
                        ".product == \"real\"", ".host == \"h1\"", ".kind == \"main\"", ".product_type == \"tts\"",
                        ".level == \"info\"", ".apiKey == \"***\"", "!contains(string!(.message), \"k-123\")",
                        $".note == {LogVrlGenerator.Str(note)}"),

                    Test("FIX tags of all types are masked; a line of no type gets the store's default class",
                        Line("other", "gw", "fix", "8=FIX.4.4|554=hunter2|925=new|10=1"),
                        LogVrlGenerator.ClassOutput(router, "standard"),
                        ".message == \"8=FIX.4.4|554=***|925=***|10=1\""),

                    Test("a rule that fails keeps the line as text with its marker; a class route picks the class",
                        Line("tts", "web", "access", "GET / 200"),
                        LogVrlGenerator.ClassOutput(router, "short"),
                        ".message == \"GET / 200\"", ".hsm_rule_failed == \"rule-1\"", ".product == \"real\""),

                    Test("a regex group named after a stamped field cannot change it",
                        Line("rx", "svc", "main", "evil INFO rest"),
                        LogVrlGenerator.ClassOutput(router, "standard"),
                        ".product == \"real\"", ".lvl == \"INFO\""),

                    // The masking remap reroutes a line it fails on to this component (no rule can make the masking
                    // fail, so the line is put where the reroute puts it): it goes on with a marker, never its text.
                    TestAt("hsm_logs_mask_failed", "a line whose masking failed is stored with a marker instead of its text, and not parsed",
                        Line("tts", "webapp", "main", """{"apiKey":"raw-secret","level":"info"}"""),
                        LogVrlGenerator.ClassOutput(router, "long"),
                        ".message == \"[masking failed]\"", ".hsm_masking_failed == true", ".product == \"real\"",
                        ".product_type == \"tts\"", "!exists(.apiKey)", "!exists(.hsm_rule_failed)", "!exists(.note)"),

                    DropTest("a Drop step drops the line", Line("tts", "webapp", "main", """{"level":"trace"}"""),
                        [.. Classes.Select(c => LogVrlGenerator.ClassOutput(router, c))]));
        }

        [VectorFact]
        public void NoRulesAtAll_StillMakeAConfigurationVectorRuns()
        {
            var router = Router();

            RunInVector(new LogRuleSet([], []),
                Test("a line passes unchanged to the store's default class",
                    Line("tts", "web", "main", "plain line"),
                    LogVrlGenerator.ClassOutput(router, "standard"),
                    ".message == \"plain line\"", ".product == \"real\"", "!exists(.hsm_masking_failed)"));
        }


        [VectorFact]
        public void TheLogfmtAndKeyValueParsers_Compile_AndCannotChangeWhoseLineItIs()
        {
            var rules = new LogRuleSet([],
            [
                new LogProductType { Name = "kv", ParsingRules = [new LogParsingRule { Id = "kv", Steps = [new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.KeyValue }] }] },
                new LogProductType { Name = "lf", ParsingRules = [new LogParsingRule { Id = "lf", Steps = [new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Logfmt }] }] },
            ]);

            var router = Router();

            RunInVector(rules,
                Test("logfmt fields join the line; a key that says whose line it is does not",
                    Line("lf", "svc", "main", "level=warn product=evil user=\"bob smith\""),
                    LogVrlGenerator.ClassOutput(router, "standard"),
                    ".level == \"warn\"", ".user == \"bob smith\"", ".product == \"real\"", "!exists(.hsm_rule_failed)"),
                Test("key-value fields join the line; a key that says whose line it is does not",
                    Line("kv", "svc", "main", "level=error host=evil n=5"),
                    LogVrlGenerator.ClassOutput(router, "standard"),
                    ".level == \"error\"", ".n == \"5\"", ".host == \"h1\"", "!exists(.hsm_rule_failed)"));
        }

        [VectorFact]
        public void ARuleSetUsingEveryKindOfRuleAndStep_CompilesAndRuns()
        {
            var rules = new LogRuleSet(
                [new LogMaskingRule { Id = "fix", Kind = LogMaskingKind.FixTags, Tags = [554] }],
                [
                    new LogProductType
                    {
                        Name = "all",
                        MaskingRules =
                        [
                            new LogMaskingRule { Id = "json", Kind = LogMaskingKind.JsonKeys, Keys = ["apiKey"] },
                            new LogMaskingRule { Id = "rx", Kind = LogMaskingKind.Regex, Pattern = @"pw=\S+", Replacement = "pw=***" },
                        ],
                        ParsingRules =
                        [
                            new LogParsingRule
                            {
                                Id = "text", Module = "svc",
                                Steps =
                                [
                                    new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Regex, Pattern = @"^(?P<lvl>[a-z]+) (?P<rest>.*)$" },
                                    new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Logfmt, Source = "rest" },
                                    new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.KeyValue, Source = "rest" },
                                    new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "who", Source = "user" },
                                    new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "level_name", Source = "lvl", Table = new System.Collections.Generic.Dictionary<string, string> { ["info"] = "INFO" }, Value = "OTHER" },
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
                            new LogParsingRule
                            {
                                Id = "json", Module = "jsapp",
                                Steps = [new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Json }],
                            },
                        ],
                        ClassRoutes = [new LogClassRoute("jsapp", "*", "short")],
                        DefaultClass = "long",
                    },
                ]);

            var errors = new ProductLogsValidator.Errors();
            ProductLogsValidator.CheckRules(new LogTypeRules { ParsingRules = rules.Types[0].ParsingRules, MaskingRules = rules.Types[0].MaskingRules, ClassRoutes = rules.Types[0].ClassRoutes }, null, errors);
            ProductLogsValidator.CheckMaskingRules(rules.GlobalMasking, "global", errors);
            Assert.False(errors.Any, errors.ToString());

            var router = Router();

            RunInVector(rules,
                Test("every step of the text rule runs",
                    Line("all", "svc", "main", "info user=bob n=5 f=1.5 ok=true when=2026-01-02T03:04:05 pw=hunter2"),
                    LogVrlGenerator.ClassOutput(router, "long"),
                    ".lvl == \"INFO\"", ".level_name == \"INFO\"", ".account == \"bob\"", "!exists(.who)", ".origin == \"fixed\"",
                    ".n == 5", ".f == 1.5", ".ok == true", ".timestamp == t'2026-01-02T03:04:05Z'",
                    "!contains(string!(.message), \"hunter2\")", "!exists(.hsm_rule_failed)"),
                Test("the JSON rule runs and its class route picks the class",
                    Line("all", "jsapp", "main", """{"apiKey":"k-1","level":"info"}"""),
                    LogVrlGenerator.ClassOutput(router, "short"),
                    ".level == \"info\"", ".apiKey == \"***\"", "!exists(.hsm_rule_failed)"),
                DropTest("the Drop step drops the line", Line("all", "svc", "main", "trace user=bob"),
                    [.. Classes.Select(c => LogVrlGenerator.ClassOutput(router, c))]));
        }

        [VectorFact]
        public void JsonKeyMasking_CoversEverySpellingAndValueKind_InTheMessageAndInTheParsedFields()
        {
            var rules = new LogRuleSet(
                [new LogMaskingRule { Id = "all", Kind = LogMaskingKind.JsonKeys, Keys = ["password"] }],
                [
                    new LogProductType
                    {
                        Name = "js",
                        MaskingRules = [new LogMaskingRule { Id = "own", Kind = LogMaskingKind.JsonKeys, Keys = ["apiKey"] }],
                        ParsingRules = [new LogParsingRule { Id = "json", Steps = [new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Json }] }],
                    },
                    new LogProductType
                    {
                        Name = "lf",
                        ParsingRules = [new LogParsingRule { Id = "lf", Steps = [new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Logfmt }] }],
                    },
                ]);

            var router = Router();
            var output = LogVrlGenerator.ClassOutput(router, "standard");

            JsonObject Masked(string name, string message, string secret, params string[] conditions) =>
                Test(name, Line("js", "app", "main", message), output,
                    [$"!contains(string!(.message), {LogVrlGenerator.Str(secret)})", $"!contains(encode_json(.), {LogVrlGenerator.Str(secret)})",
                     "!exists(.hsm_rule_failed)", "!exists(.hsm_masking_failed)", .. conditions]);

            RunInVector(rules,
                Masked("a number", """{"password":12345,"level":"info"}""", "12345", ".password == \"***\""),
                Masked("a boolean and null", """{"password":true,"apiKey":null}""", "true", ".password == \"***\"", ".apiKey == \"***\""),
                Masked("another case", """{"APIKEY":"s-case"}""", "s-case", ".APIKEY == \"***\""),
                Masked("an array", """{"password":["s-a1",{"x":"s-a2"}],"n":1}""", "s-a", ".password == \"***\"", ".n == 1"),
                Masked("a nested object", """{"cfg":{"apiKey":"s-nest","port":1}}""", "s-nest", ".cfg.apiKey == \"***\"", ".cfg.port == 1"),
                Masked("JSON inside a string", """{"inner":"{\"apiKey\":\"s-in\",\"n\":1}"}""", "s-in"),
                Masked("JSON inside a string, with an escaped quote", """{"inner":"{\"apiKey\":\"a\\\"s-q\"}"}""", "s-q"),
                Masked("JSON inside a string, pretty-printed", """{"inner":"{\n  \"password\": \"s-pp\"\n}"}""", "s-pp"),
                Test("a value nested deeper than the masking reads is not stored: the line gets the marker",
                    Line("js", "app", "main", """{"password":[[[["s-deep"]]]]}"""), output,
                    ".message == \"[masking failed]\"", ".hsm_masking_failed == true", "!contains(encode_json(.), \"s-deep\")"),
                Test("a parsed logfmt field named by a masking rule of all types is masked",
                    Line("lf", "app", "main", "password=s-lf level=info"), output,
                    ".password == \"***\"", ".level == \"info\""));
        }

        // A backslash and a 'u', written so that no tool on the way reads them as an escape.
        private static readonly string U = "\\" + "u";

        // A JSON text written inside a JSON string, escaped as a JSON encoder writes it (\" and \\).
        private static string Embed(string json) =>
            JsonSerializer.Serialize(json, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

        // The JSON {"a":{"a":...{secretKey:secret}}} with each level written inside a string of the level above.
        private static string NestedInStrings(int levels, string secretKey, string secret)
        {
            var json = $"{{\"{secretKey}\":\"{secret}\",\"n\":1}}";

            for (var i = 0; i < levels; i++)
                json = $"{{\"a\":{Embed(json)}}}";

            return json;
        }

        [VectorFact]
        public void JsonKeyMasking_ReadsKeysSpelledWithEscapes_AtTheTopAndInJsonWrittenInStrings()
        {
            var rules = new LogRuleSet(
                [new LogMaskingRule { Id = "all", Kind = LogMaskingKind.JsonKeys, Keys = ["password"] }],
                [
                    new LogProductType
                    {
                        Name = "js",
                        MaskingRules = [new LogMaskingRule { Id = "own", Kind = LogMaskingKind.JsonKeys, Keys = ["apiKey"] }],
                        ParsingRules = [new LogParsingRule { Id = "json", Steps = [new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Json }] }],
                    },
                ]);

            var output = LogVrlGenerator.ClassOutput(Router(), "standard");

            var top = $"{{\"api{U}004bey\":\"s-top\",\"level\":\"info\"}}";
            var inner = $"{{\"inner\":{Embed($"{{\"pass{U}0077ord\":\"s-in1\"}}")}}}";
            var messages = new[] { top, inner, NestedInStrings(2, $"api{U}004bey", "s-in2"), NestedInStrings(3, $"pass{U}0077ord", "s-in3"),
                                   NestedInStrings(3, "password", "s-in3p") };

            Assert.All(messages[..4], m => Assert.Contains(U + "00", m));

            JsonObject Masked(string name, string message, string secret, params string[] conditions) =>
                Test(name, Line("js", "app", "main", message), output,
                    [$"!contains(encode_json(.), {LogVrlGenerator.Str(secret)})", "!exists(.hsm_rule_failed)", "!exists(.hsm_masking_failed)", .. conditions]);

            JsonObject Refused(string name, string message, string secret) =>
                Test(name, Line("js", "app", "main", message), output,
                    ".message == \"[masking failed]\"", ".hsm_masking_failed == true", $"!contains(encode_json(.), {LogVrlGenerator.Str(secret)})");

            RunInVector(rules,
                Masked("a key spelled with a \\u escape", top, "s-top", ".apiKey == \"***\"", ".level == \"info\""),
                Masked("an escaped key in JSON inside a string", inner, "s-in1"),
                Masked("an escaped key two strings deep", messages[2], "s-in2"),
                Masked("an escaped key three strings deep", messages[3], "s-in3"),
                Masked("a plain key three strings deep", messages[4], "s-in3p"),
                Refused("an escaped key four strings deep is not stored", NestedInStrings(4, $"pass{U}0077ord", "s-in4"), "s-in4"),
                Refused("a plain key four strings deep is not stored", NestedInStrings(4, "password", "s-in4p"), "s-in4p"),
                Refused("an escaped key in text that is not JSON is not stored", $"body={{\"pass{U}0077ord\":\"s-txt\"}}", "s-txt"),
                Test("text that is not JSON with a \\u that names no key is stored as it is",
                    Line("js", "app", "main", "open C:\\users\\data"), output,
                    ".message == \"open C:\\\\users\\\\data\"", "!exists(.hsm_masking_failed)"));
        }

        [VectorFact]
        public void ARuleReadsAFieldItProduced_EvenWhenItsValueIsNull()
        {
            var rules = TypeWith([],
                new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Json },
                new LogRuleStep { Kind = LogRuleStepKind.Rename, Source = "old", Field = "renamed" },
                new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "copy", Source = "n" });

            RunInVector(rules,
                Test("a parsed null field is present, as on the line",
                    Line("tts", "app", "main", """{"old":null,"n":null}"""), LogVrlGenerator.ClassOutput(Router(), "standard"),
                    "exists(.renamed)", ".renamed == null", "!exists(.old)", "exists(.copy)", ".copy == null", "!exists(.hsm_rule_failed)"));
        }

        [VectorFact]
        public void ARuleReadsOnlyTheMessage_TheStampedFields_AndWhatItProduced_NeverAnotherFieldOfTheSource()
        {
            // After a dynamic parse any name may be read (the parser may produce it), but only from what the rule
            // produced: a field of the source that the parsed message lacks (journald _CMDLINE) stays unread.
            var rules = TypeWith([],
                new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Json },
                new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "cmd", Source = "_CMDLINE" },
                new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "lvl", Source = "level" },
                new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "sort", Value = "a" },
                new LogRuleStep { Kind = LogRuleStepKind.Convert, Field = "sort", To = "upper" },
                new LogRuleStep { Kind = LogRuleStepKind.Rename, Source = "sort", Field = "category" },
                new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "copy", Source = "category" },
                new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "gone", Source = "sort" },
                new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "where", Source = "host" },
                new LogRuleStep { Kind = LogRuleStepKind.Drop, Field = "event_data", Values = ["x-event"] });

            var errors = new ProductLogsValidator.Errors();
            ProductLogsValidator.CheckRules(new LogTypeRules { ParsingRules = rules.Types[0].ParsingRules }, null, errors);
            Assert.False(errors.Any, errors.ToString());

            var router = Router();
            var line = Line("tts", "app", "main", """{"level":"info"}""");
            line["_CMDLINE"] = "/usr/bin/app --password=s-cmd";
            line["event_data"] = "x-event";

            RunInVector(rules,
                Test("a field of the source is not read through a rule",
                    line, LogVrlGenerator.ClassOutput(router, "standard"),
                    "!exists(.cmd)", ".lvl == \"info\"", ".category == \"A\"", ".copy == \"A\"", "!exists(.sort)", "!exists(.gone)",
                    ".where == \"h1\"", "!exists(.hsm_rule_failed)"));
        }

        [VectorFact]
        public void FixTagMasking_ReachesATagAtTheStartOfEveryLineOfAMultiLineRecord()
        {
            var router = Router();

            RunInVector(new LogRuleSet([new LogMaskingRule { Id = "fix", Kind = LogMaskingKind.FixTags, Tags = [554, 925] }], []),
                Test("a tag starting a later line is masked, and a value ends at its line",
                    Line("tts", "gw", "fix", "8=FIX.4.4|554=s-one|10=1\n554=s-two\r\n925=s-three\x01" + "10=2"),
                    LogVrlGenerator.ClassOutput(router, "standard"),
                    "!contains(string!(.message), \"s-\")", "starts_with(string!(.message), \"8=FIX.4.4|554=***|10=1\\n554=***\\r\\n925=***\")",
                    "ends_with(string!(.message), \"10=2\")"));
        }

        [VectorFact]
        public void ADynamicParser_DropsAReservedKey_InAnyCaseAndWithSpacesAround()
        {
            var router = Router();

            RunInVector(TypeWith([], new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Json }),
                Test("a reserved key in another case or with spaces does not join the line",
                    Line("tts", "app", "main", """{"HOST":"evil"," product ":"evil","Log":"evil","_MSG":"evil","Message":"evil","level":"info"}"""),
                    LogVrlGenerator.ClassOutput(router, "standard"),
                    "!exists(.HOST)", "!exists(.\" product \")", "!exists(.Kind)", "!exists(._MSG)", "!exists(.Message)",
                    ".level == \"info\"", ".host == \"h1\""));
        }

        [VectorFact]
        public void ASecretReference_NeverReachesTheHost_AndTextNearOneStaysLiteral()
        {
            // Vector replaces SECRET[backend.key] in the configuration text with the host's secret, string literals
            // included: the validator refuses the reference, and the generator refuses to write one.
            var reference = "SECRET[agentfile.hsm_key]";
            var withReference = TypeWith([new LogMaskingRule { Id = "m", Kind = LogMaskingKind.Regex, Pattern = @"pw=\S+", Replacement = "pw=" + reference }],
                new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "note", Value = reference });

            var errors = new ProductLogsValidator.Errors();
            ProductLogsValidator.CheckRules(new LogTypeRules { ParsingRules = withReference.Types[0].ParsingRules, MaskingRules = withReference.Types[0].MaskingRules }, null, errors);

            Assert.Equal(["maskingRules[0].replacement", "parsingRules[0].steps[0].value"], errors.ToDictionary().Keys.Order(StringComparer.Ordinal));
            Assert.Throws<ArgumentException>(() => LogVrlGenerator.All(withReference, "in", Options));

            // Text that is not a reference reaches the line as written, with the host's secrets configured.
            var near = "secret[agentfile.hsm_key] SECRET [agentfile.hsm_key]";
            var router = Router();

            RunInVectorWithSecrets(TypeWith([new LogMaskingRule { Id = "m", Kind = LogMaskingKind.Regex, Pattern = @"pw=\S+", Replacement = "pw=secret[agentfile.hsm_key]" }],
                    new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "note", Value = near }),
                new JsonObject { ["hsm_key"] = "leaked-key" },
                Test("text near a secret reference stays literal",
                    Line("tts", "web", "main", "login pw=hunter2"),
                    LogVrlGenerator.ClassOutput(router, "standard"),
                    $".note == {LogVrlGenerator.Str(near)}", ".message == \"login pw=secret[agentfile.hsm_key]\"",
                    "!contains(encode_json(.), \"leaked-key\")"));
        }


        private static readonly LogVrlOptions Options = new() { DefaultClass = "standard" };

        private static LogRuleSet TypeWith(LogMaskingRule[] masking, params LogRuleStep[] steps) =>
            new([], [new LogProductType { Name = "tts", MaskingRules = masking, ParsingRules = [new LogParsingRule { Id = "r1", Steps = steps }] }]);

        // The router as RunInVector builds it: its ids do not depend on the rules.
        private static VrlStage Router() => LogVrlGenerator.ClassRouter(Classes, "x", Options);

        private static void RunInVector(LogRuleSet rules, params JsonObject[] tests) => RunInVectorWithSecrets(rules, null, tests);

        // secrets: the host's secrets, as Vector's file backend "agentfile" reads them.
        private static void RunInVectorWithSecrets(LogRuleSet rules, JsonObject secrets, params JsonObject[] tests)
        {
            // vector test passes a configuration with no tests: an empty list would prove nothing.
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

            RunConfig(config, secrets);
        }

        private static void RunConfig(JsonObject config, JsonObject secrets = null)
        {
            var folder = Path.Combine(Path.GetTempPath(), "hsm-vrl-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);

            if (secrets is not null)
            {
                File.WriteAllText(Path.Combine(folder, "secrets.json"), secrets.ToJsonString());
                config["secret"] = new JsonObject { ["agentfile"] = new JsonObject { ["type"] = "file", ["path"] = "/w/secrets.json" } };
            }

            try
            {
                File.WriteAllText(Path.Combine(folder, "vector.json"), config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

                var (exit, output) = Run("docker", $"run --rm -v \"{folder}:/w\" {VectorFactAttribute.Image} test /w/vector.json");

                Assert.True(exit == 0, $"vector test exited {exit}:\n{output}\n\nconfig:\n{File.ReadAllText(Path.Combine(folder, "vector.json"))}");
            }
            finally
            {
                Directory.Delete(folder, recursive: true);
            }
        }


        // The built-in template of the agents' own logs: both line formats, and a line of neither stays as it is.
        [VectorFact]
        public void TheAgentTemplatesParsing_TakesTimeAndLevel_OfBothAgents()
        {
            var parsing = Assert.Single(ProductLogsService.AgentTemplate().Parsings);
            JsonObject Agent(string name, string message, params string[] conditions) =>
                TestAt("p", name, new JsonObject { ["message"] = message }, "p", conditions);

            var config = new JsonObject
            {
                ["timezone"] = "Europe/Riga",
                ["sources"] = new JsonObject { ["in"] = new JsonObject { ["type"] = "demo_logs", ["format"] = "shuffle", ["lines"] = new JsonArray("x") } },
                ["transforms"] = new JsonObject
                {
                    ["p"] = new JsonObject { ["type"] = "remap", ["inputs"] = new JsonArray("in"), ["source"] = parsing.Vrl },
                },
                ["sinks"] = new JsonObject { ["out"] = new JsonObject { ["type"] = "blackhole", ["inputs"] = new JsonArray("p") } },
                ["tests"] = new JsonArray(
                    Agent("Linux", "2026-12-20 10:00:00|WARN| two\nlines", ".level == \"warn\"", ".message == \"two\\nlines\"", ".timestamp == t'2026-12-20T10:00:00Z'"),
                    Agent("Windows", "2026-12-20 10:00:00 [ERROR] a [b] c", ".level == \"error\"", ".message == \"a [b] c\"", ".timestamp == t'2026-12-20T08:00:00Z'"),
                    Agent("neither", "no time here", "!exists(.level)", ".message == \"no time here\"")),
            };

            RunConfig(config);
        }

        // The built-in template of the server's own log: the lines of nlog.config's "console" target, a crash of the
        // runtime, and a line of neither.
        [VectorFact]
        public void TheServerTemplatesParsing_TakesTheConsoleLinesApart()
        {
            var parsing = Assert.Single(ProductLogsService.ServerTemplate().Parsings);
            JsonObject Server(string name, string message, params string[] conditions) =>
                TestAt("p", name, new JsonObject { ["message"] = message, ["stream"] = "stdout", ["image"] = "hsm" }, "p", conditions);

            var config = new JsonObject
            {
                ["sources"] = new JsonObject { ["in"] = new JsonObject { ["type"] = "demo_logs", ["format"] = "shuffle", ["lines"] = new JsonArray("x") } },
                ["transforms"] = new JsonObject
                {
                    ["p"] = new JsonObject { ["type"] = "remap", ["inputs"] = new JsonArray("in"), ["source"] = parsing.Vrl },
                },
                ["sinks"] = new JsonObject { ["out"] = new JsonObject { ["type"] = "blackhole", ["inputs"] = new JsonArray("p") } },
                ["tests"] = new JsonArray(
                    Server("info", """{"time":"2026-12-29T10:00:00.0000000Z","level":"info","logger":"HSMServer.Program","message":"started"}""",
                        ".level == \"info\"", ".logger == \"HSMServer.Program\"", ".message == \"started\"", "!exists(.exception)", "!exists(.stream)", "!exists(.image)"),
                    Server("warn", """{"level":"warn","logger":"a","message":"slow"}""", ".level == \"warning\""),
                    Server("fatal", """{"level":"fatal","logger":"a","message":"x","exception":"E: y","trace_id":"t1"}""",
                        ".level == \"critical\"", ".message == \"x\"", ".exception == \"E: y\"", ".trace_id == \"t1\""),
                    Server("crash", "Unhandled exception. System.Exception: x", ".level == \"critical\""),
                    Server("stack", "   at A.B() in /x.cs:line 1", ".level == \"critical\""),
                    Server("exception only", """{"level":"error","logger":"a","exception":"E: y"}""", ".level == \"error\"", ".message == \"E: y\""),
                    Server("neither", "plain text", ".level == \"info\"", ".message == \"plain text\"")),
            };

            RunConfig(config);
        }


        private static JsonObject Line(string type, string module, string kind, string message) => new()
        {
            ["product"] = "real",
            ["product_type"] = type,
            ["host"] = "h1",
            ["module"] = module,
            ["kind"] = kind,
            ["message"] = message,
        };

        private static JsonObject Test(string name, JsonObject line, string output, params string[] conditions) =>
            TestAt("hsm_logs_mask", name, line, output, conditions);

        private static JsonObject TestAt(string insertAt, string name, JsonObject line, string output, params string[] conditions) => new()
        {
            ["name"] = name,
            ["inputs"] = new JsonArray(new JsonObject { ["insert_at"] = insertAt, ["type"] = "log", ["log_fields"] = line }),
            ["outputs"] = new JsonArray(new JsonObject
            {
                ["extract_from"] = output,
                ["conditions"] = new JsonArray(new JsonObject
                {
                    ["type"] = "vrl",
                    ["source"] = string.Join("\n", conditions.Select(c => $"assert!({c}, {LogVrlGenerator.Str(c)})")),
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
