using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Vrl;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    /// <summary>
    /// The static checks of the log model (#2037) that guard the host configuration the rules are written into.
    /// </summary>
    public sealed class ProductLogsValidatorTests
    {
        // Vector replaces SECRET[backend.key] anywhere in the configuration text with the host's secret.
        private const string SecretReference = "SECRET[agentfile.hsm_key]";


        public static TheoryData<string, LogTypeRules> RulesWithASecretReference => new()
        {
            { "parsingRules[0].steps[0].value", Rules(new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "note", Value = "x " + SecretReference }) },
            { "parsingRules[0].steps[0].table", Rules(new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "note", Source = "message", Table = new Dictionary<string, string> { ["a"] = SecretReference } }) },
            { "parsingRules[0].steps[0].table", Rules(new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "note", Source = "message", Table = new Dictionary<string, string> { [SecretReference] = "a" } }) },
            { "parsingRules[0].steps[0].pattern", Rules(new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Regex, Pattern = "(?P<x>SECRET[a.b])" }) },
            { "parsingRules[0].steps[0].format", Rules(new LogRuleStep { Kind = LogRuleStepKind.Timestamp, Source = "message", Format = "%Y " + SecretReference }) },
            { "parsingRules[0].steps[0].values", Rules(new LogRuleStep { Kind = LogRuleStepKind.Drop, Field = "message", Values = ["ok", SecretReference] }) },
            { "maskingRules[0].replacement", new LogTypeRules { MaskingRules = [new LogMaskingRule { Kind = LogMaskingKind.Regex, Pattern = "pw=\\S+", Replacement = "pw=" + SecretReference }] } },
            { "maskingRules[0].pattern", new LogTypeRules { MaskingRules = [new LogMaskingRule { Kind = LogMaskingKind.Regex, Pattern = "SECRET[x.y]", Replacement = "***" }] } },
        };

        [Theory]
        [MemberData(nameof(RulesWithASecretReference))]
        public void ASecretReference_InAnyTextOfARule_IsRefused(string key, LogTypeRules rules)
        {
            var errors = new ProductLogsValidator.Errors();

            ProductLogsValidator.CheckRules(rules, null, errors);

            Assert.True(errors.ToDictionary().ContainsKey(key), $"expected an error at {key}, got: {errors}");
        }

        [Fact]
        public void ASecretReference_InAMaskingRuleOfAllTypes_IsRefused()
        {
            var errors = new ProductLogsValidator.Errors();

            ProductLogsValidator.CheckMaskingRules([new LogMaskingRule { Kind = LogMaskingKind.Regex, Pattern = "x", Replacement = SecretReference }], "global", errors);

            Assert.True(errors.ToDictionary().ContainsKey("global[0].replacement"), errors.ToString());
        }

        [Theory]
        [InlineData("SECRET[agentfile.hsm_key]")]
        [InlineData("app SECRET[a.b] logs")]
        public void ASecretReference_InALogName_IsRefused(string name) =>
            Assert.NotNull(ProductLogsValidator.CheckLogName(name));

        [Theory]
        [InlineData("secret[a.b]")]
        [InlineData("SECRET [a.b]")]
        [InlineData("SECRET")]
        public void TextThatIsNotASecretReference_IsAccepted(string text)
        {
            var errors = new ProductLogsValidator.Errors();

            ProductLogsValidator.CheckRules(Rules(new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "note", Value = text }), null, errors);

            Assert.False(errors.Any, errors.ToString());
            Assert.Null(ProductLogsValidator.CheckLogName(text));
        }

        public static TheoryData<string, LogSource> SourcesWithASecretReference => new()
        {
            { "sources[0].path", new LogSource { Kind = LogSourceKind.Folder, Application = "app", Log = "main", Path = "/var/log/SECRET[a.b]", Include = ["*.log"] } },
            { "sources[0].include", new LogSource { Kind = LogSourceKind.Folder, Application = "app", Log = "main", Path = "/var/log/app", Include = ["SECRET[a.b].log"] } },
            { "sources[0].exclude", new LogSource { Kind = LogSourceKind.Folder, Application = "app", Log = "main", Path = "/var/log/app", Include = ["*.log"], Exclude = ["SECRET[a.b]"] } },
            { "sources[0].channels", new LogSource { Kind = LogSourceKind.WindowsEventLog, Application = "app", Log = "main", Channels = ["SECRET[a.b]"] } },
            { "sources[0].eventFilter", new LogSource { Kind = LogSourceKind.WindowsEventLog, Application = "app", Log = "main", Channels = ["Application"], EventFilter = "SECRET[a.b]" } },
            { "sources[0].includeNames", new LogSource { Kind = LogSourceKind.Containers, IncludeNames = ["SECRET[a.b]"] } },
            { "sources[0].excludeLabels", new LogSource { Kind = LogSourceKind.Containers, ExcludeLabels = ["SECRET[a.b]"] } },
        };

        [Theory]
        [MemberData(nameof(SourcesWithASecretReference))]
        public void ASecretReference_InAnyTextOfASource_IsRefused(string key, LogSource source)
        {
            var errors = new ProductLogsValidator.Errors();

            ProductLogsValidator.NormalizeSources([source], ofType: false, errors);

            Assert.True(errors.ToDictionary().ContainsKey(key), $"expected an error at {key}, got: {errors}");
        }

        // As the Linux agent's helper checks the patterns it reads: no '.', '..' or empty part, and no wildcard in a part
        // that starts with '.' (the glob Vector uses would match it against '..').
        [Theory]
        [InlineData("include", "./x.log")]
        [InlineData("include", "a/../x.log")]
        [InlineData("include", "a//x.log")]
        [InlineData("include", "archive/")]
        [InlineData("include", ".*/x.log")]
        [InlineData("include", "a/.?/x.log")]
        [InlineData("exclude", ".[.a]/x.log")]
        [InlineData("exclude", ".{a,.}\\x.log")]
        [InlineData("path", "/var/log/./app")]
        public void AFolderPatternTheHelperRefuses_IsRefused(string field, string text)
        {
            var source = new LogSource { Kind = LogSourceKind.Folder, Application = "app", Log = "main", Path = "/var/log/app", Include = ["*.log"] };
            source = field switch
            {
                "include" => source with { Include = [text] },
                "exclude" => source with { Exclude = [text] },
                _ => source with { Path = text },
            };
            var errors = new ProductLogsValidator.Errors();

            ProductLogsValidator.NormalizeSources([source], ofType: false, errors);

            Assert.True(errors.ToDictionary().ContainsKey($"sources[0].{field}"), $"expected an error at {field}, got: {errors}");
        }

        [Theory]
        [InlineData("*.log")]
        [InlineData(".hidden.log")]
        [InlineData("archive/*.txt")]
        [InlineData("a.b/*.log")]
        public void AFolderPatternTheHelperTakes_IsAccepted(string mask)
        {
            var errors = new ProductLogsValidator.Errors();

            ProductLogsValidator.NormalizeSources([new LogSource { Kind = LogSourceKind.Folder, Application = "app", Log = "main", Path = "/var/log/app", Include = [mask] }],
                ofType: false, errors);

            Assert.False(errors.Any, errors.ToString());
        }

        // A container filter is a name prefix of the name or the id: a name, and not only hex digits.
        [Theory]
        [InlineData("abc123", false)]
        [InlineData("-web", false)]
        [InlineData("web/1", false)]
        [InlineData("gateway-", true)]
        [InlineData("web_1.a", true)]
        public void AContainerName_IsANamePrefixThatCannotMatchAnId(string name, bool accepted)
        {
            var errors = new ProductLogsValidator.Errors();

            ProductLogsValidator.NormalizeSources([new LogSource { Kind = LogSourceKind.Containers, IncludeNames = [name] }], ofType: false, errors);

            Assert.Equal(accepted, !errors.ToDictionary().ContainsKey("sources[0].includeNames"));
        }

        [Fact]
        public void TheGenerator_RefusesASecretReference_InAStringAndInARegex()
        {
            Assert.Throws<ArgumentException>(() => LogVrlGenerator.Str("pw=" + SecretReference));
            Assert.Throws<ArgumentException>(() => LogVrlGenerator.Regex("SECRET[a.b]"));
        }


        // === The cost of a pattern on every host ===

        [Theory]
        [InlineData(@"a{65}")]
        [InlineData(@"a{1,65}")]
        [InlineData(@"a{65,}")]
        [InlineData(@"(?:a{2}){3}")]
        [InlineData(@"(?:[\w\W]{1,300}a){1,8}")]
        [InlineData(@"(?:ab{2})+{2}")]
        [InlineData(@"\w{17}")]
        [InlineData(@"\d{1,30}")]
        [InlineData(@"\s{20,}")]
        [InlineData(@"\p{L}{17}")]
        [InlineData(@"\pL{17}")]
        [InlineData(@".{20}")]
        [InlineData(@"[\w-]{20}")]
        [InlineData(@"[^,]{20}")]
        [InlineData(@"[[:^alpha:]]{20}")]
        [InlineData(@"(?:x\w){17}")]
        [InlineData(@"(?x)\w {30}")]
        [InlineData(@"(?-u)\w{8}(?u)\w{17}")]
        [InlineData(@"\w{16}\w{16}\w{16}\w{16}\w")]
        public void ACostlyPattern_IsRefused(string pattern)
        {
            var errors = new ProductLogsValidator.Errors();

            ProductLogsValidator.CheckMaskingRules([new LogMaskingRule { Kind = LogMaskingKind.Regex, Pattern = pattern, Replacement = "x" }], "m", errors);
            ProductLogsValidator.CheckRules(Rules(new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Regex, Pattern = "(?P<x>" + pattern + ")" }), null, errors);

            Assert.True(errors.ToDictionary().ContainsKey("m[0].pattern"), errors.ToString());
            Assert.True(errors.ToDictionary().ContainsKey("parsingRules[0].steps[0].pattern"), errors.ToString());
        }

        [Theory]
        [InlineData(@"a{64}")]
        [InlineData(@"a{2,64}")]
        [InlineData(@"\w{16}")]
        [InlineData(@"\w+")]
        [InlineData(@"(?-u)\w{64}")]
        [InlineData(@"(?-u:[\w.]{1,64})")]
        [InlineData(@"(?i-u)\d{30}")]
        [InlineData(@"[A-Za-z0-9_]{64}")]
        [InlineData(@"[[:alpha:]]{64}")]
        [InlineData(@"x{2}y{3}(?:ab)*")]
        [InlineData(@"\{100\}")]
        [InlineData(@"[{]100}")]
        [InlineData(@"^(?P<lvl>\w+) (?<rest>.*)$")]
        [InlineData(@"pw=\S+")]
        [InlineData(@"\x{41}{3}\u{42}{2}")]
        public void APatternWithinTheBudget_IsAccepted(string pattern)
        {
            var errors = new ProductLogsValidator.Errors();

            ProductLogsValidator.CheckMaskingRules([new LogMaskingRule { Kind = LogMaskingKind.Regex, Pattern = pattern, Replacement = "x" }], "m", errors);

            Assert.False(errors.Any, errors.ToString());
        }


        // === What a rule may read ===

        public static TheoryData<string, LogTypeRules> RulesReadingAFieldNoStepProduced => new()
        {
            { "parsingRules[0].steps[0].source", Rules(new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "cmd", Source = "_CMDLINE" }) },
            { "parsingRules[0].steps[0].source", Rules(new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "x", Source = "label", Table = new Dictionary<string, string> { ["a"] = "b" } }) },
            { "parsingRules[0].steps[0].source", Rules(new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Json, Source = "event_data" }) },
            { "parsingRules[0].steps[0].source", Rules(new LogRuleStep { Kind = LogRuleStepKind.Rename, Source = "label", Field = "x" }) },
            { "parsingRules[0].steps[0].source", Rules(new LogRuleStep { Kind = LogRuleStepKind.Timestamp, Source = "time", Format = "%s" }) },
            { "parsingRules[0].steps[0].field", Rules(new LogRuleStep { Kind = LogRuleStepKind.Drop, Field = "level", Values = ["x"] }) },
            { "parsingRules[0].steps[0].field", Rules(new LogRuleStep { Kind = LogRuleStepKind.Convert, Field = "n", To = "integer" }) },
            {
                "parsingRules[0].steps[1].source", Rules(
                    new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Regex, Pattern = "(?P<lvl>[a-z]+)" },
                    new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "x", Source = "other" })
            },
        };

        [Theory]
        [MemberData(nameof(RulesReadingAFieldNoStepProduced))]
        public void ARuleReadingAFieldOfTheSource_ThatNoStepOfItProduced_IsRefused(string key, LogTypeRules rules)
        {
            var errors = new ProductLogsValidator.Errors();

            ProductLogsValidator.CheckRules(rules, null, errors);

            Assert.True(errors.ToDictionary().ContainsKey(key), $"expected an error at {key}, got: {errors}");
        }

        public static TheoryData<LogTypeRules> RulesReadingWhatTheyMayRead => new()
        {
            Rules(new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "copy", Source = "message" }),
            Rules(new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "where", Source = "host" }),
            Rules(new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Regex, Pattern = "(?P<lvl>[a-z]+)" },
                new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "level", Source = "lvl" }),
            Rules(new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Json },
                new LogRuleStep { Kind = LogRuleStepKind.Drop, Field = "level", Values = ["trace"] },
                new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Logfmt, Source = "details" }),
            Rules(new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "kind", Value = "a" },
                new LogRuleStep { Kind = LogRuleStepKind.Convert, Field = "kind", To = "upper" },
                new LogRuleStep { Kind = LogRuleStepKind.Rename, Source = "kind", Field = "category" },
                new LogRuleStep { Kind = LogRuleStepKind.Drop, Field = "category", Values = ["B"] }),
        };

        [Theory]
        [MemberData(nameof(RulesReadingWhatTheyMayRead))]
        public void ARuleReadingTheMessage_AStampedField_OrWhatItProduced_IsAccepted(LogTypeRules rules)
        {
            var errors = new ProductLogsValidator.Errors();

            ProductLogsValidator.CheckRules(rules, null, errors);

            Assert.False(errors.Any, errors.ToString());
        }


        // === Reserved names in any case ===

        [Theory]
        [InlineData("Product")]
        [InlineData("HOST")]
        [InlineData("Product_Type")]
        [InlineData("Message")]
        [InlineData("TIMESTAMP")]
        [InlineData("_MSG")]
        [InlineData("Hsm_Rule_Failed")]
        public void AReservedFieldName_InAnotherCase_IsRefused(string name)
        {
            var errors = new ProductLogsValidator.Errors();

            ProductLogsValidator.CheckRules(Rules(
                new LogRuleStep { Kind = LogRuleStepKind.Set, Field = name, Value = "evil" },
                new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Regex, Pattern = $"(?P<{name}>\\S+)" }), null, errors);

            Assert.True(errors.ToDictionary().ContainsKey("parsingRules[0].steps[0].field"), errors.ToString());
            Assert.True(errors.ToDictionary().ContainsKey("parsingRules[0].steps[1].pattern"), errors.ToString());
        }


        // === Review round 2 ===

        [Fact]
        public void ARenameOfAFieldToItself_IsRefused()
        {
            var errors = new ProductLogsValidator.Errors();

            ProductLogsValidator.CheckRules(Rules(
                new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Regex, Pattern = "(?P<lvl>[a-z]+)" },
                new LogRuleStep { Kind = LogRuleStepKind.Rename, Source = "lvl", Field = "lvl" }), null, errors);

            Assert.True(errors.ToDictionary().ContainsKey("parsingRules[0].steps[1].field"), errors.ToString());
        }

        [Theory]
        [InlineData(@"(?:\bx){17}")]
        [InlineData(@"(?:\Bx){17}")]
        public void AWordBoundary_IsAUnicodeClass_InUnicodeMode(string pattern)
        {
            var errors = new ProductLogsValidator.Errors();

            ProductLogsValidator.CheckMaskingRules([new LogMaskingRule { Kind = LogMaskingKind.Regex, Pattern = pattern, Replacement = "x" }], "m", errors);

            Assert.True(errors.Any, pattern);
            Assert.Equal(1, LogRegexBudget.Of(@"\bword").UnicodeWeight);
            Assert.Equal(1, LogRegexBudget.Of(@"\Bword").UnicodeWeight);
            Assert.Equal(0, LogRegexBudget.Of(@"(?-u)\bword\B").UnicodeWeight);
        }

        [Fact]
        public void TheHostBudget_CountsThePatternsGeneratedForJsonKeyRules()
        {
            var perRule = LogVrlGenerator.JsonKeyMaskingPatterns(["apiKey"]).Count;
            var rules = Enumerable.Range(0, ProductLogsValidator.MaxHostRegexes / perRule + 1)
                .Select(i => new LogMaskingRule { Id = "j" + i, Kind = LogMaskingKind.JsonKeys, Keys = ["apiKey"] }).ToList();

            var errors = new ProductLogsValidator.Errors();
            ProductLogsValidator.CheckHostRules(new LogRuleSet(rules, []), "k", errors);
            Assert.Contains("regular expressions", errors.ToString());

            // The characters of the key lists count too: a few rules of long keys reach the total.
            var keys = Enumerable.Range(0, ProductLogsValidator.MaxListItems).Select(i => "key" + i + new string('k', 55)).ToList();
            var wide = Enumerable.Range(0, 3).Select(i => new LogMaskingRule { Id = "w" + i, Kind = LogMaskingKind.JsonKeys, Keys = keys }).ToList();

            errors = new ProductLogsValidator.Errors();
            ProductLogsValidator.CheckHostRules(new LogRuleSet(wide, []), "k", errors);
            Assert.Contains("characters", errors.ToString());

            Assert.True(LogVrlGenerator.JsonKeyMaskingPatterns(["apiKey"]).Sum(p => LogRegexBudget.Of(p).UnicodeWeight) > 0);
        }


        internal static LogTypeRules Rules(params LogRuleStep[] steps) =>
            new() { ParsingRules = [new LogParsingRule { Id = "r1", Steps = steps }] };
    }
}
