using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Vrl;
using System;
using System.Collections.Generic;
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

        [Fact]
        public void TheGenerator_RefusesASecretReference_InAStringAndInARegex()
        {
            Assert.Throws<ArgumentException>(() => LogVrlGenerator.Str("pw=" + SecretReference));
            Assert.Throws<ArgumentException>(() => LogVrlGenerator.Regex("SECRET[a.b]"));
        }


        internal static LogTypeRules Rules(params LogRuleStep[] steps) =>
            new() { ParsingRules = [new LogParsingRule { Id = "r1", Steps = steps }] };
    }
}
