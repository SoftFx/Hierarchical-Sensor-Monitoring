using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Vrl;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    /// <summary>
    /// The generator of the host configuration's transforms (#2037), as text: the order of the stages, the guards that
    /// keep a rule from setting whose line it is, the escaping of what an administrator wrote, and the revision. What
    /// Vector makes of the output is <see cref="LogVrlGeneratorVectorTests"/>.
    /// </summary>
    public sealed class LogVrlGeneratorTests
    {
        internal static LogRuleSet SampleRules() => new(
            [new LogMaskingRule { Id = "mask-1", Kind = LogMaskingKind.FixTags, Tags = [554, 925] }],
            [
                new LogProductType
                {
                    Name = "tts",
                    MaskingRules = [new LogMaskingRule { Id = "mask-2", Kind = LogMaskingKind.JsonKeys, Keys = ["apiKey", "secret"] }],
                    ParsingRules =
                    [
                        new LogParsingRule
                        {
                            Id = "rule-1", Application = "web*", Log = "*",
                            Steps =
                            [
                                new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Json },
                                new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "note", Value = "{{ .host }}\" + \"x" },
                                new LogRuleStep { Kind = LogRuleStepKind.Drop, Field = "level", Values = ["trace"] },
                            ],
                        },
                    ],
                    ClassRoutes = [new LogClassRoute("web", "access", "short")],
                    DefaultClass = "long",
                },
            ]);


        [Fact]
        public void TheStages_TakeTheGivenInput_AndChainInOrder()
        {
            var stage = LogVrlGenerator.All(SampleRules(), "some_source");

            Assert.Equal(["hsm_logs_mask", "hsm_logs_mask_failed", "hsm_logs_parse", "hsm_logs_restamp", "hsm_logs_route"], stage.Components.Select(c => c.Id));
            Assert.Equal("hsm_logs_route", stage.OutputId);

            var inputs = stage.Components.Select(c => string.Join(",", c.Definition["inputs"]!.AsArray().Select(i => i!.GetValue<string>()))).ToList();

            Assert.Equal(["some_source", "hsm_logs_mask.dropped", "hsm_logs_mask,hsm_logs_mask_failed", "hsm_logs_parse", "hsm_logs_restamp"], inputs);
        }

        [Fact]
        public void ALineTheMaskingFailsOn_GoesOnWithAMarker_NeverWithItsText()
        {
            var stage = LogVrlGenerator.Masking(SampleRules(), "in");
            var mask = stage.Components[0];
            var failed = stage.Components[1];

            // Not passed on as it came (drop_on_error), not lost either (rerouted to the component that marks it).
            Assert.True(mask.Definition["drop_on_error"]!.GetValue<bool>());
            Assert.True(mask.Definition["reroute_dropped"]!.GetValue<bool>());
            Assert.Equal(["hsm_logs_mask", "hsm_logs_mask_failed"], stage.Outputs);

            Assert.Contains("%hsm_stamp = {", Source(mask));
            Assert.Contains("%hsm_stamp = {", Source(failed));
            Assert.Contains(".message = \"[masking failed]\"", Source(failed));
            Assert.Contains(".hsm_masking_failed = true", Source(failed));
            Assert.Throws<InvalidOperationException>(() => stage.OutputId);
        }

        [Fact]
        public void ALineWhoseMaskingFailed_IsNotParsed()
        {
            var parse = Source(LogVrlGenerator.Parsing(SampleRules(), "in").Components.First());

            Assert.StartsWith("if .hsm_masking_failed != true {", parse);
        }

        [Fact]
        public void TheRestamp_SetsEveryStampedFieldFromTheSnapshot()
        {
            var restamp = LogVrlGenerator.Parsing(SampleRules(), "in").Components.Last();

            foreach (var field in ProductLogsValidator.StampedFields)
                Assert.Contains($".{field} = %hsm_stamp.{field}", Source(restamp));
        }

        [Fact]
        public void ADynamicParser_FiltersTheReservedKeys_BeforeTheyJoinTheLine()
        {
            var parse = Source(LogVrlGenerator.Parsing(SampleRules(), "in").Components.First());

            Assert.Contains("filter(hsm_o)", parse);

            foreach (var field in ProductLogsValidator.StampedFields)
                Assert.Contains($"\"{field}\"", parse);
        }

        // A source without a schema (Vector's windows_event_log) leaves the root typed `any`, where `merge(., x)` is refused
        // (E103); with a schema (file) `object(.) ?? {}` is refused (E651). Both merges take `object!(.)`, which Vector
        // accepts in either case (the Windows golden's real-Vector test in hsm-linux-probe-logs).
        [Fact]
        public void TheParsedFields_AreMergedIntoTheRootAsAnObject_WithOrWithoutMaskedKeys()
        {
            var masked = Source(LogVrlGenerator.Parsing(SampleRules(), "in").Components.First());

            var sample = SampleRules();
            var plainRules = sample with { Types = [.. sample.Types.Select(t => t with { MaskingRules = [] })] };
            var plain = Source(LogVrlGenerator.Parsing(plainRules, "in").Components.First());

            Assert.Contains("hsm_mt = encode_json(hsm_o)", masked);
            Assert.DoesNotContain("hsm_mt", plain);

            foreach (var vrl in new[] { masked, plain })
            {
                Assert.Contains(". = merge(object!(.), ", vrl);
                Assert.DoesNotContain("merge(., ", vrl);
            }
        }

        [Theory]
        [InlineData("plain", "\"plain\"")]
        [InlineData("{{ .host }}", "\"\\{\\{ .host }}\"")]
        [InlineData("a\"b", "\"a\\\"b\"")]
        [InlineData("a\\b", "\"a\\\\b\"")]
        public void AStringLiteral_HoldsExactlyTheText(string text, string literal) =>
            Assert.Equal(literal, LogVrlGenerator.Str(text));

        [Fact]
        public void AStringLiteral_RefusesAControlCharacter() =>
            Assert.Throws<ArgumentException>(() => LogVrlGenerator.Str("a\u0001b"));

        [Theory]
        [InlineData(@"\d+", @"r'\d+'")]
        [InlineData("it's", @"r'it\'s'")]
        [InlineData(@"a\'b", @"r'a\'b'")]
        [InlineData(@"tail\", @"r'tail\\'")]
        public void ARegexLiteral_KeepsThePattern_AndCannotBeClosedEarly(string pattern, string literal) =>
            Assert.Equal(literal, LogVrlGenerator.Regex(pattern));

        [Fact]
        public void AGlob_BecomesAnAnchoredRegex()
        {
            var parse = Source(LogVrlGenerator.Parsing(SampleRules(), "in").Components.First());

            Assert.Contains(@"match((string(.application) ?? """"), r'^web.*$')", parse);
        }

        [Fact]
        public void TheRevision_IsTheSameForTheSameRules_AndChangesWithThem()
        {
            var a = LogVrlGenerator.Revision(LogVrlGenerator.All(SampleRules(), "in"));
            var b = LogVrlGenerator.Revision(LogVrlGenerator.All(SampleRules(), "in"));

            var changed = SampleRules() with { GlobalMasking = [new LogMaskingRule { Id = "mask-1", Kind = LogMaskingKind.FixTags, Tags = [554] }] };

            Assert.Equal(a, b);
            Assert.NotEqual(a, LogVrlGenerator.Revision(LogVrlGenerator.All(changed, "in")));

            // The same on every platform: no line ends of the one the server runs on.
            Assert.All(LogVrlGenerator.All(SampleRules(), "in").Components, c => Assert.DoesNotContain("\r", Source(c)));
        }

        [Fact]
        public void TheClassRoutes_FallBackToTheTypeDefault_ThenToTheStoreDefault()
        {
            var source = Source(LogVrlGenerator.ClassRoutes(SampleRules(), "in", new LogVrlOptions { DefaultClass = "standard" }).Components.Single());

            Assert.Contains("%hsm_class = \"short\"", source);
            Assert.Contains("%hsm_class = \"long\"", source);
            Assert.Contains("if %hsm_class == null { %hsm_class = \"standard\" }", source);
        }

        [Fact]
        public void TheClassRouter_HasAnOutputPerClass()
        {
            var router = LogVrlGenerator.ClassRouter(["long", "short", "long"], "in");
            var routes = router.Components.Single().Definition["route"]!.AsObject();

            Assert.Equal(["long", "short"], routes.Select(r => r.Key));
            Assert.Equal("%hsm_class == \"short\"", routes["short"]!.GetValue<string>());
            Assert.Equal("hsm_logs_class.short", LogVrlGenerator.ClassOutput(router, "short"));
        }

        [Fact]
        public void TheClassRouter_RefusesAClassNameThatIsNotOne() =>
            Assert.Throws<ArgumentException>(() => LogVrlGenerator.ClassRouter(["bad name"], "in"));

        [Fact]
        public void AnotherIdPrefix_NamesEveryComponent()
        {
            var stage = LogVrlGenerator.All(SampleRules(), "in", new LogVrlOptions { IdPrefix = "p2_" });

            Assert.All(stage.Components, c => Assert.StartsWith("p2_", c.Id));
        }

        [Fact]
        public void NoRules_StillMaskNothingAndRestamp()
        {
            var stage = LogVrlGenerator.All(new LogRuleSet([], []), "in");

            Assert.Equal(5, stage.Components.Count);
            Assert.DoesNotContain("hsm_type", Source(stage.Components[0]));
        }


        private static string Source(VectorComponent component) => component.Definition["source"]!.GetValue<string>();
    }
}
