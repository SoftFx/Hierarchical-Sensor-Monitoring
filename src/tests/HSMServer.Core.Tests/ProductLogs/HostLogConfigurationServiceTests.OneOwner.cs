using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    // What to read has one owner (#2118): the product's own sources moved into its type, or into a type made from it,
    // keep what its hosts get. Moved into its own type: byte for byte. Into a new type: the same files, components, known
    // sources and stream labels; only the stamp of product_type changes, and with it the version, once.
    public sealed partial class HostLogConfigurationServiceTests
    {
        [Fact]
        public Task MovingTheOwnSourcesIntoTheType_KeepsTheHostConfigurationByteForByte() => AssertMoveKeepsTheHostConfiguration(HostShapedSources(), withRules: true);

        [Fact]
        public Task MovingTheOwnSourcesIntoATypeWithoutRules_KeepsTheHostConfigurationByteForByte() => AssertMoveKeepsTheHostConfiguration(HostShapedSources(), withRules: false);

        [Fact]
        public Task MakingATypeFromAProduct_KeepsFilesComponentsKnownSourcesAndLabels_AndChangesOnlyTheProductTypeStamp() =>
            AssertMakeTypeChangesOnlyTheStamp(HostShapedSources());


        [Fact]
        public Task OneHostShippingSeveralProducts_KeepsWhatItRuns_ButTheStampOfTheProductMadeIntoAType() =>
            AssertSeveralProductsOnOneHost(HostShapedSources(), HostShapedSources());


        // One agent ships four products (#2118 part 6): A, its own, with a type and own sources (the host's: its containers
        // convention lists several prefixes); B, an additional one, on a type of its own with the type's sources; C, an
        // additional one, without a type and with own sources; D, an additional application product with several modules, on
        // a type whose explicit containers source names containers A's convention names too. A's sources move into its type
        // and a type is made from C. Every answer of A, B and D stays byte for byte; C's answers change only in the stamp of
        // product_type. What the agent loads together (A's own answer, B's, C's and D's additional ones) shares no name. The
        // server composes each product alone: both A's convention and D's source name D's containers, and the Linux agent
        // reads them once, under D (its helper's rule, src/probe-linux claims.rs).
        internal async Task AssertSeveralProductsOnOneHost(IReadOnlyList<LogSource> aSources, IReadOnlyList<LogSource> cSources)
        {
            var (logs, hosts) = CreateServices();

            var aType = Unique("type").ToLowerInvariant();
            Assert.True(logs.CreateType(aType, null, Admin).Success);
            var a = await AddProductAsync(logs, aType);
            Assert.True(logs.SetProductSources(a.Id, aSources, null, Admin).Success);

            var bType = CreateType(logs);
            var bSources = logs.SetTypeSources(bType,
            [
                new() { Id = "shop", Kind = LogSourceKind.Folder, Module = "shop", LogKind = "main", Path = "/srv/shop/logs", Include = ["*.log"] },
                Journal("shop-journal", "shop", "journal", "shop.service"),
            ], Admin);
            Assert.True(bSources.Success, bSources.Message);
            var b = await AddProductAsync(logs, bType);

            var c = await AddProductAsync(logs, null);
            Assert.True(logs.SetProductSources(c.Id, cSources, null, Admin).Success);

            var dType = CreateType(logs);
            var dSources = logs.SetTypeSources(dType,
            [
                new() { Id = "app-workers", Kind = LogSourceKind.Containers, Module = "workers", LogKind = "main", IncludeNames = ["billing-api", "jobs-worker-"] },
                new() { Id = "app-api", Kind = LogSourceKind.Folder, Module = "api", LogKind = "main", Path = "/srv/app/api/logs", Include = ["*.log"] },
                new() { Id = "app-web", Kind = LogSourceKind.Folder, Module = "web", LogKind = "main", Path = "/srv/app/web/logs", Include = ["*.log"] },
            ], Admin);
            Assert.True(dSources.Success, dSources.Message);
            var d = await AddProductAsync(logs, dType);

            var products = new[] { a, b, c, d };
            var before = products.ToDictionary(p => p.Id, p => Compositions(hosts, p));
            var hostBefore = OneAgent(before[a.Id], before[b.Id], before[c.Id], before[d.Id]);

            Assert.Equal(hostBefore.Select(f => f.Name).Distinct().Count(), hostBefore.Count);

            // Both name D's containers: the server leaves them to the agent, which reads them once.
            var containers = DockerIncludes(hostBefore);
            var dTag = HostNaming.TagOf(d.Id);
            var convention = containers["src-containers"];
            var workers = containers[$"{dTag}-src-app-workers"];
            Assert.Contains("billing-", convention.Include);
            Assert.Contains("jobs-", convention.Include);
            Assert.Equal(["billing-api", "jobs-worker-"], workers.Include);
            Assert.DoesNotContain(convention.Exclude, x => workers.Include.Contains(x));

            Assert.True(logs.MoveSourcesToType(a.Id, Admin).Success);
            var made = logs.MakeTypeFromProduct(c.Id, Unique("made").ToLowerInvariant(), null, Admin);
            Assert.True(made.Success, made.Message);

            var after = products.ToDictionary(p => p.Id, p => Compositions(hosts, p));

            foreach (var product in new[] { a, b, d })
                foreach (var (key, was) in before[product.Id])
                {
                    var now = after[product.Id][key];

                    Assert.Equal(was.Outcome, now.Outcome);
                    Assert.Equal(was.Version, now.Version);
                    Assert.Equal(was.Configuration?.ToJson(knownSources: true), now.Configuration?.ToJson(knownSources: true));
                }

            foreach (var (key, was) in before[c.Id])
            {
                var now = after[c.Id][key];

                Assert.Equal(was.Outcome, now.Outcome);
                Assert.Equal(Entries(was), Entries(now));
                Assert.Equal(was.Configuration?.Files.Select(f => f.Name), now.Configuration?.Files.Select(f => f.Name));
                Assert.Equal(was.Configuration?.KnownSources, now.Configuration?.KnownSources);
            }

            // What the one agent loads: the same names, and the same text but the stamp of C's lines.
            var hostAfter = OneAgent(after[a.Id], after[b.Id], after[c.Id], after[d.Id]);
            var cTag = HostNaming.TagOf(c.Id);

            Assert.Equal(hostBefore.Select(f => f.Name), hostAfter.Select(f => f.Name));

            foreach (var (old, @new) in hostBefore.Zip(hostAfter))
            {
                var oldText = old.Spec.ToJsonString();
                var newText = @new.Spec.ToJsonString();

                if (!old.Name.StartsWith(cTag + "-", StringComparison.Ordinal))
                    Assert.Equal(oldText, newText);
                else
                    Assert.Equal(WithoutProductTypeStamp(oldText), WithoutProductTypeStamp(newText));
            }

            Assert.Contains(hostBefore.Zip(hostAfter), p => p.First.Spec.ToJsonString() != p.Second.Spec.ToJsonString());
        }

        // The docker_logs sources of the files, by component id: what each names and leaves out.
        private static Dictionary<string, (List<string> Include, List<string> Exclude)> DockerIncludes(IEnumerable<HostConfigurationFile> files)
        {
            static List<string> Strings(System.Text.Json.Nodes.JsonNode node) =>
                node is System.Text.Json.Nodes.JsonArray array ? [.. array.Select(v => v!.GetValue<string>())] : [];

            var found = new Dictionary<string, (List<string>, List<string>)>();

            foreach (var file in files)
                if (file.Spec["sources"] is System.Text.Json.Nodes.JsonObject sources)
                    foreach (var (id, source) in sources)
                        if (source?["type"]?.GetValue<string>() == "docker_logs")
                            found[id] = (Strings(source["includeContainers"]), Strings(source["excludeContainers"]));

            return found;
        }

        // The files one Linux agent loads: its own product's answer and the additional answers of the others.
        private static List<HostConfigurationFile> OneAgent(Dictionary<(HostPlatform, HostConfigurationVariant), HostComposition> own,
            params Dictionary<(HostPlatform, HostConfigurationVariant), HostComposition>[] additional) =>
            [.. own[(HostPlatform.Linux, HostConfigurationVariant.Own)].Configuration.Files
                .Concat(additional.SelectMany(c => c[(HostPlatform.Linux, HostConfigurationVariant.Additional)].Configuration?.Files ?? []))];


        internal async Task AssertMoveKeepsTheHostConfiguration(IReadOnlyList<LogSource> sources, bool withRules)
        {
            var (logs, hosts) = CreateServices();
            var type = withRules ? CreateType(logs) : Unique("type").ToLowerInvariant();

            if (!withRules)
                Assert.True(logs.CreateType(type, null, Admin).Success);

            var product = await AddProductAsync(logs, type);
            var set = logs.SetProductSources(product.Id, sources, null, Admin);
            Assert.True(set.Success, set.Message);

            var before = Compositions(hosts, product);

            var moved = logs.MoveSourcesToType(product.Id, Admin, set.Value.Model.Revision, set.Value.ProductTypeRevision);
            Assert.True(moved.Success, moved.Message);
            Assert.Equal(sources.Where(s => LogSource.IsConventionId(s.Id)).Select(s => s.Id), moved.Value.Model.Sources.Select(s => s.Id));

            var after = Compositions(hosts, product);

            Assert.Equal(HostConfigurationVariants.All.Length * 2, before.Count);

            foreach (var (key, was) in before)
            {
                var now = after[key];

                Assert.Equal(was.Outcome, now.Outcome);
                Assert.Equal(was.Reason, now.Reason);
                Assert.Equal(Entries(was), Entries(now));

                if (was.Configuration is null)
                    continue;

                Assert.Equal(was.Configuration.Version, now.Configuration.Version);
                Assert.Equal(was.Configuration.KnownSourcesVersion, now.Configuration.KnownSourcesVersion);
                Assert.Equal(was.Configuration.ToJson(knownSources: true), now.Configuration.ToJson(knownSources: true));
            }

            Assert.Equal(HostCompositionOutcome.Composed, HostConfigurationOutcomeLinux(before));
        }

        internal async Task AssertMakeTypeChangesOnlyTheStamp(IReadOnlyList<LogSource> sources)
        {
            var (logs, hosts) = CreateServices();
            var product = await AddProductAsync(logs, null);
            var set = logs.SetProductSources(product.Id, sources, null, Admin);
            Assert.True(set.Success, set.Message);

            var before = Compositions(hosts, product);
            var typeName = Unique("made").ToLowerInvariant();

            var made = logs.MakeTypeFromProduct(product.Id, typeName, null, Admin, set.Value.Model.Revision);
            Assert.True(made.Success, made.Message);

            var after = Compositions(hosts, product);

            foreach (var (key, was) in before)
            {
                var now = after[key];

                Assert.Equal(was.Outcome, now.Outcome);
                Assert.Equal(Entries(was), Entries(now));

                if (was.Configuration is null)
                    continue;

                Assert.Equal(was.Configuration.Files.Select(f => f.Name), now.Configuration.Files.Select(f => f.Name));
                Assert.Equal(was.Configuration.KnownSources, now.Configuration.KnownSources);
                Assert.Equal(was.Configuration.Secrets, now.Configuration.Secrets);

                var stamped = 0;

                foreach (var (old, @new) in was.Configuration.Files.Zip(now.Configuration.Files))
                {
                    var oldText = old.Spec.ToJsonString();
                    var newText = @new.Spec.ToJsonString();

                    // The one difference: the stamp names the new type where it removed the field.
                    Assert.Equal(WithoutProductTypeStamp(oldText), WithoutProductTypeStamp(newText));

                    if (oldText != newText)
                    {
                        Assert.Contains("del(.product_type)", oldText);
                        Assert.Contains($".product_type = \\u0022{typeName}\\u0022", newText.Replace("\\\"", "\\u0022"));
                        stamped++;
                    }
                }

                Assert.True(stamped > 0, key.ToString());
                Assert.NotEqual(was.Configuration.Version, now.Configuration.Version);
            }

            // The stream labels: every source keeps its module and kind.
            var linux = after[(HostPlatform.Linux, HostConfigurationVariant.Own)].Configuration;

            foreach (var source in sources.Where(s => s.Module is not null))
                Assert.Contains(linux.Files, f => f.Spec.ToJsonString().Contains(source.Module) && f.Spec.ToJsonString().Contains(source.LogKind));
        }


        // The shape of a field host (a Linux server): the containers convention listed with name prefixes, journal units in
        // several kinds of one module, an agent's own journal, /var/log and an application folder with two masks. Ids are
        // generated ones (32 hex digits), as the page writes them. Neutral names only.
        internal static IReadOnlyList<LogSource> HostShapedSources() =>
        [
            new()
            {
                Id = LogSource.ConventionContainersId, Kind = LogSourceKind.Containers, Origin = LogSourceOrigin.Convention,
                IncludeNames = ["web-", "db-", "cache-", "proxy-", "tunnel-", "monitor-", "billing-", "jobs-", "storage-", "game-"],
                ExcludeNames = ["log-store-"],
            },
            Journal("0a1b2c3d4e5f40718293a4b5c6d7e8f9", "journal", "system", "init.scope", "cron.service", "systemd-logind.service", "network.service"),
            Journal("1b2c3d4e5f60418293a4b5c6d7e8f90a", "journal", "ssh", "ssh.service"),
            Journal("2c3d4e5f6071429384a5b6c7d8e9f0a1", "journal", "docker", "docker.service", "containerd.service"),
            Journal("3d4e5f607182439485b6c7d8e9f0a1b2", "journal", "backups", "app-backup.service", "db-backup.service", "config-backup.service"),
            Journal("4e5f60718293449586c7d8e9f0a1b2c3", "journal", "jobs", "report-publish.service", "metrics-publish.service"),
            Journal("5f60718293a4459687d8e9f0a1b2c3d4", "journal", "virt-share", "libvirtd.service", "smbd.service"),
            Journal("60718293a4b5469788e9f0a1b2c3d4e5", "monitor-agent", "journal", "monitor-agent.service", "monitor-agent-logs.service"),
            new()
            {
                Id = "718293a4b5c6479889f0a1b2c3d4e5f6", Kind = LogSourceKind.Folder, Origin = LogSourceOrigin.Administrator,
                Module = "var-log", LogKind = "files", Path = "/var/log", Include = ["*.log"],
            },
            new()
            {
                Id = "8293a4b5c6d7489980a1b2c3d4e5f607", Kind = LogSourceKind.Folder, Origin = LogSourceOrigin.Administrator,
                Module = "app-server", LogKind = "all", Path = "/srv/app-server-logs", Include = ["app-all-log.txt", "Archives/app-all-log*.zip"],
            },
        ];

        private static LogSource Journal(string id, string module, string kind, params string[] units) => new()
        {
            Id = id, Kind = LogSourceKind.Journal, Origin = LogSourceOrigin.Administrator, Module = module, LogKind = kind, Units = units,
        };

        private static Dictionary<(HostPlatform, HostConfigurationVariant), HostComposition> Compositions(HostLogConfigurationService hosts, Core.Model.ProductModel product) =>
            (from platform in new[] { HostPlatform.Linux, HostPlatform.Windows }
             from variant in HostConfigurationVariants.All
             select (platform, variant)).ToDictionary(k => k, k => hosts.Get(product.Id, k.platform, k.variant));

        private static HostCompositionOutcome HostConfigurationOutcomeLinux(Dictionary<(HostPlatform, HostConfigurationVariant), HostComposition> compositions) =>
            compositions[(HostPlatform.Linux, HostConfigurationVariant.Own)].Outcome;

        // What became of each source, without whether it came from the type: that is the one thing a move changes, and no
        // file carries it.
        private static List<string> Entries(HostComposition composition) =>
            [.. composition.Sources.Select(e => $"{e.SourceId} {e.Kind} {e.ComponentId} {e.FileName} {e.Skipped} {e.ModuleFolder}")];

        internal static string WithoutProductTypeStamp(string json) =>
            Regex.Replace(json.Replace("del(.product_type)", "<product_type>"), @"\.product_type = (\\u0022|\\"")[^\\]*(\\u0022|\\"")", "<product_type>");
    }
}
