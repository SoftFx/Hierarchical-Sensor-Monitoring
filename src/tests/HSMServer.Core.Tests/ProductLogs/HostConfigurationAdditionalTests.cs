using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    /// <summary>
    /// The host configuration of a product as an agent of another product runs it beside its own in one Vector (#2118 part
    /// 6b, <c>?as=additional</c>): the own answer with every name tagged with the product (<see cref="HostNaming"/>), so two
    /// products' configurations load into one config folder; the own answer stays byte for byte what it was.
    /// </summary>
    public sealed class HostConfigurationAdditionalTests
    {
        // Product B: the product whose additional answer runs beside product A's own (the standard input's id).
        internal static readonly Guid ProductB = Guid.Parse("b0b0b0b0-0000-4000-8000-00000000000b");

        private const string StandardTag = "p2038a1d4";


        internal static HostComposition Compose(HostLogInput input = null, HostPlatform platform = HostPlatform.Linux, HostNaming naming = null)
        {
            input ??= HostConfigurationComposerTests.Input();

            return HostConfigurationComposer.Compose(input, HostConfigurationComposerTests.Store(), HostConfigurationComposerTests.Secrets(),
                HostConfigurationComposerTests.VersionKey, platform, naming ?? HostNaming.Additional(input.ProductId));
        }

        internal static HostLogInput ProductBInput(HostLogInput input = null) => (input ?? HostConfigurationComposerTests.Input()) with { ProductId = ProductB };

        // The conventional root as an administrator lists it: only then an additional answer reads it (#2118).
        internal static HostLogInput WithListedRoot(HostLogInput input) =>
            input with { Sources = [.. input.Sources.Select(s => s.Source.Id == LogSource.ConventionRootId ? s with { Implicit = false } : s)] };

        // The standard product with a module's folder on the platform, whose kind has a parsing of its own (p-<key>-...).
        internal static HostLogInput ModuleInput(HostPlatform platform, LogProductType type = null, string module = "Api") =>
            ModuleFolderPathTests.InputWith(type ?? ModuleFolderPathTests.TypeWithTree(),
                ModuleFolderPathTests.ProductWith((module, platform == HostPlatform.Windows ? @"D:\Logs\Billing\Api" : "/var/log/billing/api")));


        // === The own answer ===

        [Theory]
        [InlineData(HostPlatform.Linux)]
        [InlineData(HostPlatform.Windows)]
        public void TheOwnAnswer_IsTheAnswerWithoutANaming(HostPlatform platform)
        {
            var input = HostConfigurationComposerTests.Input();
            var before = HostConfigurationComposer.Compose(input, HostConfigurationComposerTests.Store(), HostConfigurationComposerTests.Secrets(),
                HostConfigurationComposerTests.VersionKey, platform);
            var own = Compose(input, platform, HostNaming.Own);

            Assert.Equal(before.Configuration.ToJson(knownSources: true), own.Configuration.ToJson(knownSources: true));
            Assert.Equal(before.Configuration.ToJson(knownSources: false), own.Configuration.ToJson(knownSources: false));
        }


        // === The additional answer ===

        [Fact]
        public void TheTag_IsPAndTheFirst8HexDigitsOfTheProductId()
        {
            Assert.Equal(StandardTag, HostNaming.TagOf(HostConfigurationComposerTests.Input().ProductId));
            Assert.Equal("pb0b0b0b0", HostNaming.TagOf(ProductB));
            Assert.Null(HostNaming.Own.Tag);
            Assert.Equal(HostNaming.OwnMaxPlainKey, HostNaming.Own.MaxPlainKey);
            Assert.Equal(HostNaming.OwnMaxPlainKey - StandardTag.Length - 1, HostNaming.Additional(HostConfigurationComposerTests.Input().ProductId).MaxPlainKey);
        }

        // Every name is tagged, and nothing else changes: the additional answer is the own answer with its names renamed,
        // file by file (the standard product's source ids are short, so their keys are the own answer's).
        [Theory]
        [InlineData(HostPlatform.Linux)]
        [InlineData(HostPlatform.Windows)]
        public void TheAdditionalAnswer_IsTheOwnAnswer_WithEveryNameTagged(HostPlatform platform)
        {
            var input = WithListedRoot(ModuleInput(platform));
            var own = Compose(input, platform, HostNaming.Own);
            var additional = Compose(input, platform);

            Assert.True(own.Outcome == HostCompositionOutcome.Composed, own.Reason);
            Assert.True(additional.Outcome == HostCompositionOutcome.Composed, additional.Reason);
            Assert.Null(HostConfigurationSchema.Check(additional.Configuration, platform));

            // A module folder's parsing has its own chain (p-<key>-...): it is in the answer and tagged too.
            Assert.Contains(additional.Configuration.Files.SelectMany(f => Ids(f.Spec)), id => id.StartsWith($"{StandardTag}-p-", StringComparison.Ordinal));

            Assert.Equal(own.Configuration.Files.Select(f => $"{StandardTag}-{f.Name}"), additional.Configuration.Files.Select(f => f.Name));
            Assert.Equal($"{StandardTag}-{HostConfigurationComposer.PipelineFile}", additional.Configuration.Files[0].Name);

            foreach (var (ownFile, file) in own.Configuration.Files.Zip(additional.Configuration.Files))
            {
                Assert.True(JsonNode.DeepEquals(Tagged(ownFile.Spec, StandardTag), file.Spec), $"{file.Name}: {file.Spec.ToJsonString()}");

                // Every file's version is of its tagged spec.
                Assert.Equal(HostConfigurationComposer.Hash(file.Spec.ToJsonString()), file.Version);
                Assert.NotEqual(ownFile.Version, file.Version);
            }

            Assert.Equal(own.Configuration.Secrets.Select(p => KeyValuePair.Create($"{StandardTag}.{p.Key}", p.Value)), additional.Configuration.Secrets);
            Assert.Equal(own.Configuration.KnownSources.Select(id => $"{StandardTag}-{id}").Order(StringComparer.Ordinal), additional.Configuration.KnownSources);
            Assert.NotEmpty(additional.Configuration.KnownSources);

            // Every name the agent keys on carries the tag.
            foreach (var file in additional.Configuration.Files)
            {
                Assert.StartsWith($"{StandardTag}-", file.Name);
                Assert.All(Ids(file.Spec), id => Assert.StartsWith($"{StandardTag}-", id));
                Assert.All(Inputs(file.Spec), input => Assert.StartsWith($"{StandardTag}-", input));
                Assert.All(SecretReferences(file.Spec), reference => Assert.StartsWith($"SECRET[store.{StandardTag}.", reference));
            }

            Assert.All(additional.Configuration.Secrets.Keys, key => Assert.StartsWith($"{StandardTag}.", key));

            // The sources' entries name the tagged component ids and files; the version is of the tagged answer.
            Assert.All(additional.Sources.Where(s => s.Included), s => Assert.StartsWith($"{StandardTag}-src-", s.ComponentId));
            Assert.NotEqual(own.Configuration.Version, additional.Configuration.Version);
            Assert.NotEqual(own.Configuration.KnownSourcesVersion, additional.Configuration.KnownSourcesVersion);
        }

        // === What covers the whole host (#2118) ===

        // Every source a product has without anyone listing it is left out of its additional answer. The conventional root is
        // the only one the server would send: the containers without names are sent to nobody, and nothing adds a journal or
        // an event log. Before, an additional answer read the root as the own one does, and every product of the host got
        // every other one's lines.
        [Theory]
        [InlineData(HostPlatform.Linux, HostConfigurationVariant.Own, true)]
        [InlineData(HostPlatform.Linux, HostConfigurationVariant.Additional, false)]
        [InlineData(HostPlatform.Windows, HostConfigurationVariant.Own, true)]
        [InlineData(HostPlatform.Windows, HostConfigurationVariant.Additional, false)]
        public void ASourceNobodyListed_IsReadForTheAgentsOwnProductOnly(HostPlatform platform, HostConfigurationVariant variant, bool readsTheRoot)
        {
            var input = Unlisted(Folder(platform));
            var naming = HostNaming.For(variant, input.ProductId);
            var composition = Compose(input, platform, naming);

            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);

            // The product's own folder is read in both answers.
            Assert.True(composition.Sources.Single(s => s.SourceId == "billing").Included);

            var root = composition.Sources.Single(s => s.SourceId == LogSource.ConventionRootId);
            Assert.Equal(readsTheRoot ? null : HostConfigurationComposer.ConventionalRootIsShared, root.Skipped);
            Assert.False(composition.Sources.Single(s => s.SourceId == LogSource.ConventionContainersId).Included);
            Assert.Equal(readsTheRoot, composition.Configuration.Files.Any(f => f.Name == naming.File("source-root.json")));

            // Left out, its read positions stay on the host.
            Assert.Equal(!readsTheRoot, composition.Configuration.KnownSources.Contains(naming.Id("src-root")));
        }

        // A product that only relied on the conventional root has nothing to send as an additional one, and the reason says why.
        [Theory]
        [InlineData(HostPlatform.Linux)]
        [InlineData(HostPlatform.Windows)]
        public void AProductWithNoSourceListed_HasNothingToSendAsAnAdditionalOne(HostPlatform platform)
        {
            var additional = Compose(Unlisted(), platform);

            Assert.Equal(HostCompositionOutcome.Composed, Compose(Unlisted(), platform, HostNaming.Own).Outcome);
            Assert.Equal(HostCompositionOutcome.NothingToSend, additional.Outcome);
            Assert.EndsWith(HostConfigurationComposer.ConventionalRootIsShared, additional.Reason);
        }

        // Listed by the product or its type, a source that covers the host is in the additional answer as it was.
        [Theory]
        [InlineData(HostPlatform.Linux, LogSource.ConventionRootId, false)]
        [InlineData(HostPlatform.Windows, LogSource.ConventionRootId, false)]
        [InlineData(HostPlatform.Linux, LogSource.ConventionContainersId, false)]
        [InlineData(HostPlatform.Linux, "containers", true)]
        [InlineData(HostPlatform.Linux, "journal", false)]
        [InlineData(HostPlatform.Linux, "journal", true)]
        [InlineData(HostPlatform.Linux, "whole-folder", false)]
        [InlineData(HostPlatform.Linux, "whole-folder", true)]
        [InlineData(HostPlatform.Windows, "events", false)]
        [InlineData(HostPlatform.Windows, "events", true)]
        public void AListedSource_IsReadInBothAnswers(HostPlatform platform, string id, bool ofTheType)
        {
            LogSource source = id switch
            {
                LogSource.ConventionRootId => new() { Id = id, Kind = LogSourceKind.Folder, Origin = LogSourceOrigin.Convention },
                LogSource.ConventionContainersId => new() { Id = id, Kind = LogSourceKind.Containers, Origin = LogSourceOrigin.Convention, IncludeNames = ["billing-"] },
                "containers" => new() { Id = id, Kind = LogSourceKind.Containers, IncludeNames = ["billing-"] },
                "journal" => new() { Id = id, Kind = LogSourceKind.Journal, Units = ["billing.service"], Module = "billing", LogKind = "journal" },
                "events" => new() { Id = id, Kind = LogSourceKind.WindowsEventLog, Channels = ["Application"], Module = "windows", LogKind = "application" },
                _ => new() { Id = id, Kind = LogSourceKind.Folder, Path = "/var/log/hsm", Include = ["*/*/*"], Module = "all", LogKind = "all" },
            };

            var input = Unlisted();
            input = input with { Sources = [.. input.Sources.Where(s => s.Source.Id != id), new EffectiveLogSource(source, ofTheType, false)] };

            foreach (var naming in new[] { HostNaming.Own, HostNaming.Additional(input.ProductId) })
            {
                var composition = Compose(input, platform, naming);

                Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);
                Assert.True(composition.Sources.Single(s => s.SourceId == id).Included);
            }
        }

        // Listed later, the root has the id it had before the server stopped sending it, so the agent goes on from the read
        // positions it kept; a source beside it keeps its names with and without it.
        [Fact]
        public void TheListedRoot_KeepsTheReadPositionsOfTheUnlistedOne()
        {
            var input = Unlisted(Folder(HostPlatform.Linux));
            var (unlisted, listed) = (Compose(input), Compose(WithListedRoot(input)));

            Assert.Contains($"{StandardTag}-src-root", unlisted.Configuration.KnownSources);
            Assert.Equal(unlisted.Sources.Select(s => s.ComponentId), listed.Sources.Select(s => s.ComponentId));
            Assert.Contains(listed.Configuration.Files, f => Ids(f.Spec).Contains($"{StandardTag}-src-root"));
        }

        private static LogSource Folder(HostPlatform platform) => new()
        {
            Id = "billing", Kind = LogSourceKind.Folder, Path = platform == HostPlatform.Windows ? @"D:\Logs\Billing" : "/var/log/billing",
            Include = ["*.log"], Module = "billing", LogKind = "main",
        };

        // A product with a type and the sources given; the conventional ones as the server adds them (EffectiveSources).
        private static HostLogInput Unlisted(params LogSource[] own) => HostConfigurationComposerTests.Input() with
        {
            Sources =
            [
                new(new LogSource { Id = LogSource.ConventionRootId, Kind = LogSourceKind.Folder, Origin = LogSourceOrigin.Convention }, false, true),
                new(new LogSource { Id = LogSource.ConventionContainersId, Kind = LogSourceKind.Containers, Origin = LogSourceOrigin.Convention }, false, true),
                .. own.Select(s => new EffectiveLogSource(s, false, false)),
            ],
        };


        // Product A's own answer and product B's additional one, with the same sources (and A with sources named like B's
        // tagged names): not one file name, component id, known source or secret key in common.
        [Theory]
        [InlineData(HostPlatform.Linux, false)]
        [InlineData(HostPlatform.Linux, true)]
        [InlineData(HostPlatform.Windows, false)]
        [InlineData(HostPlatform.Windows, true)]
        public void TheOwnAnswerOfOneProduct_AndTheAdditionalAnswerOfAnother_ShareNoName(HostPlatform platform, bool moduleFolders)
        {
            var input = WithListedRoot(moduleFolders ? ModuleInput(platform) : HostConfigurationComposerTests.Input());

            // Sources of A named as B's tagged names would be, were the tag only put in front of the key.
            var lookalikes = new[] { "pb0b0b0b0-src-srv-logs", "pb0b0b0b0-root", "src-pb0b0b0b0-srv-logs", "pb0b0b0b0" }
                .Select(id => new EffectiveLogSource(new LogSource { Id = id, Kind = LogSourceKind.Folder, Path = platform == HostPlatform.Windows ? @"C:\Logs\X" : "/var/log/x",
                    Include = ["*.log"], Module = "x", LogKind = "y" }, false, false));

            var a = Compose(input with { Sources = [.. input.Sources, .. lookalikes] }, platform, HostNaming.Own).Configuration;
            var b = Compose(ProductBInput(input), platform).Configuration;

            Assert.Empty(a.Files.Select(f => f.Name).Intersect(b.Files.Select(f => f.Name)));
            Assert.Empty(a.Files.SelectMany(f => Ids(f.Spec)).Intersect(b.Files.SelectMany(f => Ids(f.Spec))));
            Assert.Empty(a.KnownSources.Intersect(b.KnownSources));
            Assert.Empty(a.Secrets.Keys.Intersect(b.Secrets.Keys));

            // Both together are one configuration the agent takes, and no input of either reads the other's components.
            var together = new HostConfiguration { Version = "both", Files = [.. a.Files, .. b.Files], Secrets = a.Secrets.Concat(b.Secrets).ToDictionary(), KnownSources = [.. a.KnownSources, .. b.KnownSources] };
            Assert.Null(HostConfigurationSchema.Check(together, platform));

            var idsOfA = a.Files.SelectMany(f => Ids(f.Spec)).ToHashSet();
            Assert.All(b.Files.SelectMany(f => Inputs(f.Spec)), input => Assert.DoesNotContain(input, idsOfA));
        }

        // The tag takes room in the 64 characters of an id and a file stem: the longest source id still composes, with
        // every name within the limits, and its key is the own answer's when it is short enough.
        [Theory]
        [InlineData(HostPlatform.Linux)]
        [InlineData(HostPlatform.Windows)]
        public void TheLongestIds_StayWithinTheLimits(HostPlatform platform)
        {
            var module = new string('m', 64);
            var type = ModuleFolderPathTests.TypeWithTree() with
            {
                Modules = [new LogTypeModule { Name = module, Kinds = [new LogTypeKind { Name = new string('k', 32), Mask = "* Info.log", Parsing = "api-json" }] }],
            };
            var input = ModuleInput(platform, type, module);
            var longest = new LogSource
            {
                Id = new string('a', 128), Kind = LogSourceKind.Folder, Path = platform == HostPlatform.Windows ? @"C:\Logs\X" : "/var/log/x",
                Include = ["*.log"], Module = "x", LogKind = "y",
            };
            input = input with { Sources = [.. input.Sources, new EffectiveLogSource(longest, false, false)] };

            var additional = Compose(input, platform);

            Assert.True(additional.Outcome == HostCompositionOutcome.Composed, additional.Reason);
            Assert.Null(HostConfigurationSchema.Check(additional.Configuration, platform));
            Assert.All(additional.Sources, s => Assert.True(s.Skipped is null || !s.Skipped.Contains("is not 1-64"), $"{s.SourceId}: {s.Skipped}"));
            Assert.Contains(additional.Sources, s => s.SourceId == longest.Id && s.Included);
            Assert.Contains(additional.Sources, s => s.ModuleFolder && s.Included);
            Assert.True(additional.Configuration.Files.SelectMany(f => Ids(f.Spec)).Max(id => id.Length) <= 64);

            // A short source id has the same key in both answers.
            var own = Compose(input, platform, HostNaming.Own);
            Assert.Equal(own.Sources.Single(s => s.SourceId == LogSource.ConventionRootId).ComponentId,
                additional.Sources.Single(s => s.SourceId == LogSource.ConventionRootId).ComponentId[(StandardTag.Length + 1)..]);
        }

        // Two products whose ids begin with the same 8 hex digits: the tag is the older one's.
        [Fact]
        public void ATagSharedByTwoProducts_IsTheOlderProducts()
        {
            var older = Guid.Parse("1a2b3c4d-0000-4000-8000-000000000001");
            var newer = Guid.Parse("1a2b3c4d-ffff-4000-8000-000000000002");
            var other = Guid.Parse("9a2b3c4d-0000-4000-8000-000000000003");
            var day = new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc);

            (Guid, DateTime)[] products = [(older, day), (newer, day.AddDays(1)), (other, day.AddDays(-1))];

            Assert.Equal(HostNaming.TagOf(older), HostNaming.TagOf(newer));
            Assert.False(HostNaming.IsTakenByAnOlderProduct(older, day, products));
            Assert.True(HostNaming.IsTakenByAnOlderProduct(newer, day.AddDays(1), products));
            Assert.False(HostNaming.IsTakenByAnOlderProduct(other, day.AddDays(-1), products));

            // Created at the same moment: the lower id.
            (Guid, DateTime)[] twins = [(older, day), (newer, day)];
            Assert.False(HostNaming.IsTakenByAnOlderProduct(older, day, twins));
            Assert.True(HostNaming.IsTakenByAnOlderProduct(newer, day, twins));
        }

        [Theory]
        [InlineData(null, HostConfigurationVariant.Own, true)]
        [InlineData("", HostConfigurationVariant.Own, true)]
        [InlineData("own", HostConfigurationVariant.Own, true)]
        [InlineData("additional", HostConfigurationVariant.Additional, true)]
        [InlineData("Additional", HostConfigurationVariant.Additional, true)]
        [InlineData("extra", HostConfigurationVariant.Own, false)]
        public void TheAnswerAskedFor_IsParsed(string text, HostConfigurationVariant expected, bool known)
        {
            Assert.Equal(known, HostConfigurationVariants.TryParse(text, out var variant));
            Assert.Equal(expected, variant);
        }


        // === Golden file shared with the agents ===

        /// <summary>
        /// The standard product's additional answer, kept as <c>tests/contracts/product-logs/host-configuration.additional.json</c>
        /// beside the own one (<see cref="HostConfigurationComposerTests.TheStandardProduct_MatchesTheGoldenFile"/>); the
        /// Linux agent's helper loads both into one configuration in its own tests. Regenerate with HSM_UPDATE_GOLDEN=1.
        /// </summary>
        [Fact]
        public void TheStandardProductsAdditionalAnswer_MatchesTheGoldenFile()
        {
            var json = JsonNode.Parse(Compose().Configuration.ToJson(knownSources: true))!.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }).Replace("\r\n", "\n") + "\n";

            var path = Path.Combine(HostConfigurationComposerTests.RepositoryRoot(), "tests", "contracts", "product-logs", "host-configuration.additional.json");

            if (Environment.GetEnvironmentVariable("HSM_UPDATE_GOLDEN") == "1")
                File.WriteAllText(path, json);

            Assert.True(File.Exists(path), $"{path} is missing: run with HSM_UPDATE_GOLDEN=1");
            Assert.Equal(File.ReadAllText(path).Replace("\r\n", "\n"), json);
        }


        // === Helpers ===

        private static readonly string[] Sections = ["sources", "transforms", "sinks"];

        internal static IEnumerable<string> Ids(JsonObject spec) =>
            Sections.SelectMany(section => spec[section] is JsonObject table ? table.Select(p => p.Key) : []);

        // The component each input reads (an output `<id>.<name>` reads `<id>`).
        internal static IEnumerable<string> Inputs(JsonObject spec) =>
            Sections.SelectMany(section => spec[section] is JsonObject table ? table.Select(p => p.Value) : [])
                .SelectMany(component => component?["inputs"] is JsonArray inputs ? inputs.Select(i => ((string)i).Split('.')[0]) : []);

        private static IEnumerable<string> SecretReferences(JsonObject spec) =>
            spec["sinks"] is JsonObject sinks
                ? sinks.SelectMany(p => p.Value?["auth"] is JsonObject auth ? auth.Where(a => a.Key != "strategy").Select(a => (string)a.Value) : [])
                : [];

        // An own spec with every name tagged as an additional answer tags it: the component ids, the inputs and the
        // secret references; nothing else.
        private static JsonObject Tagged(JsonObject spec, string tag)
        {
            var tagged = new JsonObject();

            foreach (var (section, node) in spec)
            {
                var table = new JsonObject();

                foreach (var (id, component) in node!.AsObject())
                {
                    var copy = component!.DeepClone().AsObject();

                    if (copy["inputs"] is JsonArray inputs)
                        copy["inputs"] = new JsonArray([.. inputs.Select(i => (JsonNode)$"{tag}-{(string)i}")]);

                    if (copy["auth"] is JsonObject auth)
                        foreach (var name in auth.Where(a => a.Key != "strategy").Select(a => a.Key).ToList())
                            auth[name] = ((string)auth[name]).Replace("SECRET[store.", $"SECRET[store.{tag}.", StringComparison.Ordinal);

                    table[$"{tag}-{id}"] = copy;
                }

                tagged[section] = table;
            }

            return tagged;
        }
    }
}
