using System.Collections.Generic;
using System.Linq;
using HSMServer.Core.LogSensors;
using HSMServer.Core.ProductLogs;
using Xunit;

namespace HSMServer.Core.Tests.LogSensors
{
    // The credentials check (#2041, owner decision 2) in .NET's engine. The store runs the same text in Go's RE2;
    // LogSensorsVictoriaLogsTests runs this corpus there and is the authoritative check.
    public class CredentialPatternsTests
    {
        [Theory]
        [MemberData(nameof(CredentialCorpus.PositiveCases), MemberType = typeof(CredentialCorpus))]
        public void EveryPositive_IsCounted(string line, string reason)
        {
            Assert.True(CredentialCorpus.Counts(CredentialPatterns.Default, line), reason);
        }

        [Theory]
        [MemberData(nameof(CredentialCorpus.NegativeCases), MemberType = typeof(CredentialCorpus))]
        public void EveryNegative_IsNotCounted(string line, string reason)
        {
            Assert.False(CredentialCorpus.Counts(CredentialPatterns.Default, line), reason);
        }

        [Fact]
        public void TheJsonKeysOfTheMaskingRules_AreCheckedToo()
        {
            const string line = """{"pin_code":"12345678"}""";
            var rules = new[] { new LogMaskingRule { Id = "m", Kind = LogMaskingKind.JsonKeys, Keys = ["Pin_Code"] } };

            Assert.False(CredentialCorpus.Counts(CredentialPatterns.Default, line));
            Assert.True(CredentialCorpus.Counts(CredentialPatterns.From(rules), line));
            Assert.Equal(["pin_code"], CredentialPatterns.From(rules).ExtraKeys);
        }

        [Fact]
        public void AKeyWithRegexCharacters_IsALiteral()
        {
            var patterns = CredentialPatterns.From([new LogMaskingRule { Kind = LogMaskingKind.JsonKeys, Keys = ["db.pass"] }]);

            Assert.True(CredentialCorpus.Counts(patterns, """{"db.pass":"12345678"}"""));
            Assert.False(CredentialCorpus.Counts(patterns, """{"dbXpass":"12345678"}"""));
        }

        [Fact]
        public void TheFixTagsOfTheMaskingRules_AreCheckedInLogonMessages()
        {
            const string line = "8=FIX.4.4|35=A|96=rawsecret|10=1";
            var patterns = CredentialPatterns.From([new LogMaskingRule { Kind = LogMaskingKind.FixTags, Tags = [96, 554] }]);

            Assert.False(CredentialCorpus.Counts(CredentialPatterns.Default, line));
            Assert.True(CredentialCorpus.Counts(patterns, line));
            Assert.Equal([96], patterns.ExtraTags);
            Assert.False(CredentialCorpus.Counts(patterns, "8=FIX.4.4|35=D|96=rawsecret|10=1"));
        }

        [Fact]
        public void TheLiteralsTheRegexRulesWrite_ArePlaceholders()
        {
            const string line = """{"password":"<<gone>>"}""";
            var patterns = CredentialPatterns.From([new LogMaskingRule { Kind = LogMaskingKind.Regex, Pattern = "x", Replacement = "${1}<<gone>>" }]);

            Assert.True(CredentialCorpus.Counts(CredentialPatterns.Default, line));
            Assert.False(CredentialCorpus.Counts(patterns, line));
        }

        [Theory]
        [InlineData("${1}=***${name}", new[] { "=***" })]
        [InlineData("$1<hidden>$2", new[] { "<hidden>" })]
        [InlineData("$$secret$1", new[] { "$secret" })]
        [InlineData("${1}ab$2", new string[0])]
        [InlineData("", new string[0])]
        [InlineData(null, new string[0])]
        public void TheLiteralsOfAReplacement_AreItsTextBetweenReferences(string replacement, string[] expected)
        {
            Assert.Equal(expected, CredentialPatterns.LiteralsOf(replacement));
        }

        [Theory]
        [InlineData("a.b-c", @"a\.b\-c")]
        [InlineData("x y", "x y")]
        [InlineData("(*)", @"\(\*\)")]
        [InlineData("Привет", "Привет")]
        [InlineData("a\u0001", @"a\x01")]
        public void Escape_MakesALiteral(string text, string expected)
        {
            Assert.Equal(expected, CredentialPatterns.Escape(text));
        }

        [Fact]
        public void ThePatterns_AreTheSame_WhateverTheOrderOfTheRules()
        {
            var a = CredentialPatterns.From(
            [
                new LogMaskingRule { Kind = LogMaskingKind.JsonKeys, Keys = ["b", "a"] },
                new LogMaskingRule { Kind = LogMaskingKind.FixTags, Tags = [97, 96] },
            ]);
            var b = CredentialPatterns.From(
            [
                new LogMaskingRule { Kind = LogMaskingKind.FixTags, Tags = [96, 97] },
                new LogMaskingRule { Kind = LogMaskingKind.JsonKeys, Keys = ["a", "B"] },
            ]);

            Assert.Equal(a.Json, b.Json);
            Assert.Equal(a.Fix, b.Fix);
            Assert.Equal(a.Placeholder, b.Placeholder);
        }

        [Fact]
        public void TheCorpus_IsLargeEnoughToMeanSomething()
        {
            Assert.True(CredentialCorpus.Positives.Count >= 20);
            Assert.True(CredentialCorpus.Negatives.Count >= 25);
            Assert.Empty(CredentialCorpus.Positives.Select(p => p.Line).Intersect(CredentialCorpus.Negatives.Select(n => n.Line)));
        }
    }
}
