using HSMServer.Core.Cache.UpdateEntities;
using HSMServer.Core.Model;
using HSMServer.Core.TableOfChanges;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    // The module containers of a product and the container categories of a type (#2118, stored from server 3.46.18, read
    // from 3.46.19): what a host reads from the product's module folders and its type's file categories is composed exactly
    // as before, and each module with a container category and containers listed adds one docker_logs source. The golden
    // file typed-product-module-folders was composed by the server of 3.46.17 (commit 000fb1d84) from the same fixture
    // with the same snapshot code; typed-product-module-containers by 3.46.19.
    public sealed partial class HostLogConfigurationServiceTests
    {
        private const string ModuleFoldersGolden = "typed-product-module-folders.golden.json";

        [Fact]
        public async Task AProductsModuleFolders_AreComposedExactlyAsTheServerOf34617ComposedThem()
        {
            var (logs, hosts) = CreateServices();
            var (type, product) = await ProductWithModuleFoldersAsync(logs);
            var snapshot = Snapshot(hosts, product, type);
            var path = Path.Combine(GoldenFolder(), ModuleFoldersGolden);

            if (Environment.GetEnvironmentVariable("HSM_WRITE_PRODUCT_LOGS_GOLDEN") == "1")
                File.WriteAllText(path, snapshot);

            Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), snapshot);
        }

        private const string ModuleContainersGolden = "typed-product-module-containers.golden.json";

        // The same product with containers listed for its modules and container categories in its type (one beside the
        // file categories of a module with a folder, one beside a module's reported folder whose declared kind has the
        // category's name, one alone in a module without a folder), from server 3.46.19. An agent that does not take module
        // containers (Linux before 0.18.18, any Windows agent, one that sends no version) gets exactly what the server of
        // 3.46.17 composed, every platform and answer, byte for byte. A Linux agent 0.18.18 or later gets one docker_logs
        // source per module added, and every other file composed as before (only pipeline.json changes, by the containers'
        // chain), so the hosts keep the folder sources' versions and read positions. The new sources are pinned by a golden
        // file of their own.
        [Fact]
        public async Task ModuleContainersAndContainerCategories_AddTheirSources_ForNewerAgentsOnly_AndLeaveEveryOtherFileAsItWas()
        {
            var (logs, hosts) = CreateServices();
            var (type, product) = await ProductWithModuleFoldersAsync(logs);
            var before = Compositions(hosts, product);
            var golden = File.ReadAllText(Path.Combine(GoldenFolder(), ModuleFoldersGolden)).ReplaceLineEndings("\n");

            Assert.Equal(golden, Snapshot(hosts, product, type));

            AddModuleContainers(logs, type, product);

            // The agents of today: as before, whatever version they send short of 0.18.18.
            foreach (var older in new[] { null, "", "x", "0.18.17", "0.9.9" })
                Assert.Equal(golden, Snapshot(hosts, product, type, older));

            var snapshot = Snapshot(hosts, product, type, NewerAgent);
            var path = Path.Combine(GoldenFolder(), ModuleContainersGolden);

            if (Environment.GetEnvironmentVariable("HSM_WRITE_PRODUCT_LOGS_GOLDEN") == "1")
                File.WriteAllText(path, snapshot);

            Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), snapshot);
            Assert.Equal(snapshot, Snapshot(hosts, product, type, "0.19.0"));

            foreach (var (key, all) in Compositions(hosts, product))
            {
                var old = before[key];
                var composition = all.For(key.Item1, NewerAgent);

                if (key.Item1 == HostPlatform.Windows)
                {
                    Assert.Null(all.ModuleContainers);
                    continue;
                }

                // Linux: one source per module with a category and containers.
                var added = composition.Sources.Where(s => s.ModuleContainer).ToList();
                Assert.Equal(["container:api/out", "container:worker/audit", "container:db/out"], added.Select(s => s.SourceId));
                Assert.All(added, s => Assert.Null(s.Skipped));
                Assert.Equal(old.Sources, composition.Sources.Where(s => !s.ModuleContainer));
                Assert.Equal(old.Outcome, composition.Outcome);

                // Both versions are the product's: a host on either is on its current configuration.
                Assert.True(all.IsVersion(composition.Version));
                Assert.True(all.IsVersion(all.Version));

                if (old.Configuration is null)
                    continue;

                foreach (var file in old.Configuration.Files.Where(f => !f.Name.EndsWith(HostConfigurationComposer.PipelineFile, StringComparison.Ordinal)))
                    Assert.Equal(file.Spec.ToJsonString(), composition.Configuration.Files.Single(f => f.Name == file.Name).Spec.ToJsonString());
            }
        }

        private static readonly string NewerAgent = HostConfiguration.ModuleContainersSinceLinux.ToString();

        // Read positions on an upgrade (review of eaed43ccc, finding 1): a product with 100 reported folder sources gets a
        // module container; in the newer configuration it comes before the reported folders, so the cap leaves the last
        // folder out of it. Every component of the older agents' configuration stays among the newer one's knownSources,
        // so an agent upgraded to it keeps that folder's read position (a downgrade or the container's removal reads
        // nothing twice); the older configuration is unchanged by the container.
        [Fact]
        public async Task TheNewerConfiguration_KnowsEveryComponentOfTheOlderOne_AFolderPastTheCapIncluded()
        {
            var (logs, hosts) = CreateServices();
            var type = CreateType(logs);
            Assert.True(logs.SetTypeModules(type,
            [
                new LogTypeModule { Name = "api", Kinds = [new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container }] },
                new LogTypeModule { Name = "worker", Kinds = [new LogTypeKind { Name = "main", Mask = "*.log" }] },
            ], [], null, Admin).Success);

            var product = await AddProductAsync(logs, type);

            for (var i = 0; i < ProductLogsValidator.MaxKinds; i++)
                Assert.Null(logs.ReportModuleFolder(product.Id, $"host-{i:D3}", "worker", "/srv/shop/worker/logs", InitiatorInfo.AsCollector("worker-key", false)));

            var before = hosts.Get(product.Id, HostPlatform.Linux);
            Assert.Equal(ProductLogsValidator.MaxKinds, before.Sources.Count(s => s.ModuleFolder && s.Included));

            Assert.True(logs.SetModuleFolders(product.Id, [], Admin, containers: [new LogModuleContainer { Module = "api", Name = "shop-api" }]).Success);

            var all = hosts.Get(product.Id, HostPlatform.Linux);
            Assert.Equal(before.Configuration.ToJson(true), all.Configuration.ToJson(true));

            var newer = all.ModuleContainers;
            Assert.True(newer.Sources.Single(s => s.ModuleContainer).Included);

            var cut = before.Sources.Where(s => s.ModuleFolder).Select(s => s.ComponentId).Except(newer.Sources.Select(s => s.ComponentId)).ToList();
            Assert.NotEmpty(cut);

            var olderComponents = all.Sources.Select(s => s.ComponentId).Concat(all.Configuration.KnownSources).ToHashSet();
            var newerComponents = newer.Sources.Where(s => s.Included).Select(s => s.ComponentId).Concat(newer.Configuration.KnownSources).ToHashSet();
            Assert.Subset(newerComponents, olderComponents);
            Assert.All(cut, id => Assert.Contains(id, newer.Configuration.KnownSources));
            Assert.Null(HostConfigurationSchema.Check(newer.Configuration));
        }

        // The agent of another product asks for this product's configuration (?as=additional) with the version it states.
        // The Linux agent 0.18.18 stated none there, so a product with module containers alone got 404 and no host read
        // them. The version is the one the probe of this repository sends (its Cargo version, CARGO_PKG_VERSION).
        [Fact]
        public async Task TheAdditionalAnswer_HasTheModuleContainers_ForTheVersionTheProbeStates()
        {
            var (logs, hosts) = CreateServices();
            var type = CreateType(logs);
            Assert.True(logs.SetTypeModules(type,
                [new LogTypeModule { Name = "api", Kinds = [new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container }] }], [], null, Admin).Success);

            var product = await AddProductAsync(logs, type);
            Assert.True(logs.SetModuleFolders(product.Id, [], Admin, containers: [new LogModuleContainer { Module = "api", Name = "shop-api" }]).Success);
            var key = AddKey(product, LogKey);

            var cargo = File.ReadAllText(Path.Combine(HostConfigurationComposerTests.RepositoryRoot(), "src", "probe-linux", "Cargo.toml"));
            var probeVersion = System.Text.RegularExpressions.Regex.Match(cargo, "(?m)^version = \"([^\"]+)\"").Groups[1].Value;

            Assert.IsType<Microsoft.AspNetCore.Mvc.NotFoundObjectResult>(AgentController(key).GetLogConfiguration(hosts, "linux", "additional"));

            var content = Assert.IsType<Microsoft.AspNetCore.Mvc.ContentResult>(AgentController(key, probeVersion).GetLogConfiguration(hosts, "linux", "additional"));
            var json = System.Text.Json.Nodes.JsonNode.Parse(content.Content)!.AsObject();
            var tag = HostNaming.Additional(product.Id).Tag;

            Assert.Contains(json["files"]!.AsArray(), f => ((string)f["name"]).StartsWith($"{tag}-source-container-api", StringComparison.Ordinal));

            // knownSources comes with the version: every source the host may have read before and does not run now (the
            // conventional root) is named, so the agent keeps its read positions.
            var older = hosts.Get(product.Id, HostPlatform.Linux, HostConfigurationVariant.Additional);
            var known = json["knownSources"]!.AsArray().Select(id => (string)id).ToList();
            Assert.NotEmpty(older.Sources);
            Assert.All(older.Sources, s => Assert.Contains(s.ComponentId, known));
        }

        // A downgrade from 0.18.18 to 0.18.17 (review of eaed43ccc, finding 5): the host applied the older configuration
        // (its knownSources version) and its sensor of the module's container source is still recent. On a host that runs a
        // configuration only that configuration's sources are its own: the module's source is not, so the module shows
        // "needs agent" for the host, never also "ok".
        [Fact]
        public async Task AHostDowngradedToAnOlderAgent_ShowsOnlyThatItNeedsTheNewerOne()
        {
            var (logs, hosts) = CreateServices();
            var (type, product) = await ProductWithModuleFoldersAsync(logs);
            AddModuleContainers(logs, type, product);
            var key = AddKey(product, LogKey);

            var all = hosts.Get(product.Id, HostPlatform.Linux);
            var component = all.ModuleContainers.Sources.Single(s => s.SourceId == "container:api/out").ComponentId;

            await AddValueAsync(key, product, $"web-1/.module/Product logs/Sources/{component}", "ok", "read");
            await AddValueAsync(key, product, "web-1/.module/Product logs/Configuration", $"{all.Configuration.VersionFor(knownSources: true)} applied");

            var states = hosts.GetStates(product.Id);
            var web1 = Assert.Single(states.Hosts);
            Assert.DoesNotContain(web1.Sources, s => s.ComponentId == component);

            var model = logs.GetProduct(product.Id).Value.Model;
            var api = ModuleLogStates.OfContainers(model, logs.GetProductType(type).Value, states).Single(m => m.Module == "api");
            Assert.Equal(ModuleLogState.Problem, api.State);
            Assert.Equal("needs agent", Assert.Single(api.Kinds[0].Hosts).State);
        }

        // #2118, agent 0.18.18: the agent of another product posts the state of this product's container sources in its own
        // product's tree (Product logs/Sources/<tag>-src-*): its row carries them under this product's source ids, and the
        // module's state follows them (read, or a problem naming the product that reads the container). The agent's own
        // product never takes them for its sources. A shared agent on the configuration without module containers posts none.
        [Fact]
        public async Task ASharedAgent_PostsPerSourceWhetherItReadsTheProductsContainers()
        {
            var (logs, hosts) = CreateServices();
            var (type, product) = await ProductWithModuleFoldersAsync(logs);
            AddModuleContainers(logs, type, product);
            var infra = await AddProductAsync(logs, type);
            var key = AddKey(infra, LogKey);

            var additional = hosts.Get(product.Id, HostPlatform.Linux, HostConfigurationVariant.Additional);
            var newer = additional.ModuleContainers;
            var api = newer.Sources.Single(s => s.SourceId == "container:api/out").ComponentId;
            var worker = newer.Sources.Single(s => s.SourceId == "container:worker/audit").ComponentId;
            Assert.StartsWith(HostNaming.TagOf(product.Id) + "-src-container-", api);

            const string lost = "read by product Shop, which listed it first: container 'shop-api' is read there, not by this source";
            await AddValueAsync(key, infra, "shared-1/.probe/Product logs/Configuration", "00000000000000b1 applied");
            await AddValueAsync(key, infra, "shared-1/.probe/Product logs/Other products",
                $"serves also: {product.DisplayName}; {product.DisplayName}: applied {newer.Configuration.VersionFor(knownSources: true)}");
            await AddValueAsync(key, infra, $"shared-1/.probe/Product logs/Sources/{api}", "error", lost);
            await AddValueAsync(key, infra, $"shared-1/.probe/Product logs/Sources/{worker}", "ok");
            await AddValueAsync(key, infra, "shared-1/.probe/Product logs/Sources/src-own", "ok");

            var states = hosts.GetStates(product.Id);
            var row = Assert.Single(hosts.GetProductHosts(states, []));
            Assert.True(row.Shared);
            Assert.Equal(ProductLogHostState.Applied, row.State);
            Assert.Equal([("container:api/out", "error", lost), ("container:worker/audit", "ok", null)],
                row.Sources.OrderBy(s => s.SourceId, StringComparer.Ordinal).Select(s => (s.SourceId, s.State, s.Detail)));

            var model = logs.GetProduct(product.Id).Value.Model;
            var modules = ModuleLogStates.OfContainers(model, logs.GetProductType(type).Value, states, [row]);
            Assert.Equal(ModuleLogState.Problem, modules.Single(m => m.Module == "api").State);
            Assert.Equal($"shared-1: out: error ({lost})", modules.Single(m => m.Module == "api").Detail);
            Assert.Equal(ModuleLogState.Read, modules.Single(m => m.Module == "worker").State);

            // The agent's own product: the tagged sources are not its own.
            var own = hosts.GetStates(infra.Id).Hosts.Single();
            Assert.Equal(["src-own"], own.Sources.Select(s => s.ComponentId));

            // An older agent runs the configuration without module containers and posts no states (its sensors of a newer
            // one's are left in the tree): none taken, not even an empty list.
            var old = DateTime.UtcNow.AddMinutes(30);
            await AddValueAsync(key, infra, "shared-1/.probe/Product logs/Other products",
                $"serves also: {product.DisplayName}; {product.DisplayName}: applied {additional.Configuration.VersionFor(knownSources: true)}", time: old);
            Assert.Null(Assert.Single(hosts.GetProductHosts(hosts.GetStates(product.Id), [])).Sources);
        }

        // The review of 1b2f9278e: a module's state on a host of another product's agent is what that agent posts of its source
        // and nothing else. What it says of the whole configuration holds folder names, Vector's errors and cut texts, and is
        // the same here whichever module's file it speaks of.
        [Fact]
        public async Task ASharedAgent_IsJudgedPerSourceByItsStatesAlone_WhateverItSaysOfTheWhole()
        {
            var (logs, hosts) = CreateServices();
            var (type, product) = await ProductWithModuleFoldersAsync(logs);
            AddModuleContainers(logs, type, product);
            var infra = await AddProductAsync(logs, type);
            var key = AddKey(infra, LogKey);

            var newer = hosts.Get(product.Id, HostPlatform.Linux, HostConfigurationVariant.Additional).ModuleContainers;
            var version = newer.Configuration.VersionFor(knownSources: true);
            HostSourceEntry Entry(string id) => newer.Sources.Single(s => s.SourceId == id);

            async Task<(Dictionary<string, ModuleContainersState> Containers, List<ModuleFolderState> Folders, ProductLogHost Host)> SaysAsync(string report,
                params (string Id, string State, string Detail)[] sources)
            {
                await AddValueAsync(key, infra, "shared-1/.probe/Product logs/Other products", $"serves also: {product.DisplayName}; {product.DisplayName}: {report}");

                foreach (var (id, state, detail) in sources)
                    await AddValueAsync(key, infra, $"shared-1/.probe/Product logs/Sources/{Entry(id).ComponentId}", state, detail);

                var model = logs.GetProduct(product.Id).Value.Model;
                var states = hosts.GetStates(product.Id);
                var rows = hosts.GetProductHosts(states, model.ModuleFolders);
                var of = logs.GetProductType(type).Value;

                return (ModuleLogStates.OfContainers(model, of, states, rows).ToDictionary(m => m.Module), [.. ModuleLogStates.Of(model, of, states, rows)], Assert.Single(rows));
            }

            var folders = newer.Sources.Where(s => s.ModuleFolder && s.Included && !s.SourceId.Contains('@')).Select(s => s.SourceId).ToList();
            Assert.Equal(2, folders.Count);
            ModuleKindState Kind(List<ModuleFolderState> rows, string id) => rows.SelectMany(f => f.Kinds).Single(k => k.SourceId == id);

            const string vector = "x.json 1: component p0000000b-src-x: '/srv/other' is not under";

            // One of each: the aggregate text names none of them and Vector's words are not shown.
            foreach (var report in new[] { $"{version} not fully applied: x.json 1 refused: {vector}; rolled back: {vector}", $"applied {version}" })
            {
                var said = await SaysAsync(report,
                [
                    (folders[0], "not applied", $"{vector} readRoots of /etc/p.json"), (folders[1], "not applied", vector),
                    ("container:api/out", "not applied", vector), ("container:worker/audit", "ok", null),
                ]);

                Assert.Equal((ModuleLogState.Problem, "shared-1: out: not applied (the agent's log on that host says why)"), (said.Containers["api"].State, said.Containers["api"].Detail));
                Assert.Equal(ModuleLogState.Read, said.Containers["worker"].State);
                // Not posted: waited for, not "read" (finding 5, and a source past the agent's 100 sensors).
                Assert.Equal((ModuleLogState.Waiting, $"shared-1: out: {ModuleLogStates.SharedHostNotReported}"), (said.Containers["db"].State, said.Containers["db"].Detail));

                var notAllowed = Kind(said.Folders, folders[0]);
                Assert.Equal((ModuleLogState.NotAllowed, "not applied", "its folder is not allowed on this host"),
                    (notAllowed.State, notAllowed.Hosts.Single().State, notAllowed.Hosts.Single().Detail));
                Assert.Contains("To allow the folder, run this", notAllowed.Detail);
                Assert.DoesNotContain("/srv/other", notAllowed.Detail);
                Assert.Equal((ModuleLogState.Problem, "the agent's log on that host says why"), (Kind(said.Folders, folders[1]).State, Kind(said.Folders, folders[1]).Hosts.Single().Detail));
            }

            // Vector does not run: the agent says so of every source (rule 7 of its states), the report may still say applied.
            var stopped = await SaysAsync($"applied {version}", ("container:worker/audit", "not applied", "Vector does not run"));
            Assert.Equal(ModuleLogState.Problem, stopped.Containers["worker"].State);

            // A file that could not be removed, and a fetch that failed while the current version is in effect: "ok" is "ok".
            foreach (var report in new[] { $"{version} not fully applied: x.json not removed: {vector}", $"not fetched: GET failed; {version} stays in effect" })
            {
                var healthy = await SaysAsync(report, (folders[0], "ok", null), ("container:worker/audit", "ok", null), ("container:api/out", "read twice", "container 'shop-api' is read here and by product Shop too"));
                Assert.Equal(ModuleLogState.Read, healthy.Containers["worker"].State);
                Assert.Equal(ModuleLogState.Read, Kind(healthy.Folders, folders[0]).State);
                Assert.Equal("shared-1: out: read twice (container 'shop-api' is read here and by product Shop too)", healthy.Containers["api"].Detail);
            }

            // Not the current version: an "ok" is waited for, any other state is shown.
            foreach (var report in new[]
                     {
                         "applied 00000000000000b1", $"{version} not fully applied: not fetched: timeout; 00000000000000b1 stays in effect", $"{version} not fully applied: not applied yet",
                         "applied ?", $"{version} not fully applied: left out: {vector}; its files in effect stay",
                     })
            {
                var before = await SaysAsync(report,
                    ("container:worker/audit", "ok", null), ("container:api/out", "error", vector));
                Assert.Equal(ModuleLogState.Waiting, before.Containers["worker"].State);
                Assert.Equal(ModuleLogState.Problem, before.Containers["api"].State);
            }
        }

        // An "ok" posted before the agent said it runs the current configuration is of the one before: the source's id stays
        // while what it reads changes. The agents post both every minute and an unchanged report keeps its first time.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AnOkPostedBeforeTheReportOfTheCurrentConfiguration_IsWaitedFor(bool shared)
        {
            var (logs, hosts) = CreateServices();
            var (type, product) = await ProductWithModuleFoldersAsync(logs);
            AddModuleContainers(logs, type, product);
            var agent = shared ? await AddProductAsync(logs, type) : product;
            var key = AddKey(agent, LogKey);

            var newer = hosts.Get(product.Id, HostPlatform.Linux, shared ? HostConfigurationVariant.Additional : HostConfigurationVariant.Own).ModuleContainers;
            var version = newer.Configuration.VersionFor(knownSources: true);
            var start = DateTime.UtcNow.AddMinutes(-4);

            Task ReportAsync(string state, int minute) => shared
                ? AddValueAsync(key, agent, "web-1/.module/Product logs/Other products", $"serves also: {product.DisplayName}; {product.DisplayName}: {state}", time: start.AddMinutes(minute))
                : AddValueAsync(key, agent, "web-1/.module/Product logs/Configuration", state.StartsWith("applied ") ? $"{state[8..]} applied" : state, time: start.AddMinutes(minute));

            Task OkAsync(int minute) => AddValueAsync(key, agent,
                $"web-1/.module/Product logs/Sources/{newer.Sources.Single(s => s.SourceId == "container:api/out").ComponentId}", "ok", time: start.AddMinutes(minute));

            ModuleLogState State()
            {
                var model = logs.GetProduct(product.Id).Value.Model;
                var states = hosts.GetStates(product.Id);

                return ModuleLogStates.OfContainers(model, logs.GetProductType(type).Value, states, hosts.GetProductHosts(states, [])).Single(m => m.Module == "api").State;
            }

            await ReportAsync($"{version} not fully applied: not fetched: timeout; 00000000000000b1 stays in effect", 0);
            await OkAsync(0);
            Assert.Equal(ModuleLogState.Waiting, State());

            await ReportAsync($"applied {version}", 1);
            Assert.Equal(ModuleLogState.Waiting, State());

            await OkAsync(1);
            Assert.Equal(ModuleLogState.Read, State());

            // As the agents create it: an unchanged report keeps its first time.
            var sensor = _valuesCache.GetSensors().Single(s => s.Root.Id == agent.Id && s.DisplayName == (shared ? "Other products" : "Configuration"));
            await _valuesCache.UpdateSensorAsync(new SensorUpdate { Id = sensor.Id, AggregateValues = true, Initiator = InitiatorInfo.System });

            await ReportAsync($"applied {version}", 2);
            Assert.Equal(ModuleLogState.Read, State());
        }

        // A source the agent no longer posts is gone by the time of its live sensors (Host and others, every minute), not by
        // its report, which an agent may post once an hour while it does not change.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ASourceIsStaleByTheAgentsLastSignOfLife_NotByItsUnchangedReport(bool shared)
        {
            var (logs, hosts) = CreateServices();
            var (type, product) = await ProductWithModuleFoldersAsync(logs);
            AddModuleContainers(logs, type, product);
            var agent = shared ? await AddProductAsync(logs, type) : product;
            var key = AddKey(agent, LogKey);

            var newer = hosts.Get(product.Id, HostPlatform.Linux, shared ? HostConfigurationVariant.Additional : HostConfigurationVariant.Own).ModuleContainers;
            var version = newer.Configuration.VersionFor(knownSources: true);
            var hourAgo = DateTime.UtcNow.AddMinutes(-50);

            await AddValueAsync(key, agent, $"web-1/.module/Product logs/{(shared ? "Other products" : "Configuration")}",
                shared ? $"serves also: {product.DisplayName}; {product.DisplayName}: applied {version}" : $"{version} applied", time: hourAgo);

            foreach (var id in new[] { "container:api/out", "container:worker/audit" })
                await AddValueAsync(key, agent, $"web-1/.module/Product logs/Sources/{newer.Sources.Single(s => s.SourceId == id).ComponentId}", "ok",
                    time: id == "container:api/out" ? DateTime.UtcNow : hourAgo.AddMinutes(1));

            List<string> Sources() => [.. (shared ? Assert.Single(hosts.GetProductHosts(hosts.GetStates(product.Id), [])).Sources
                : Assert.Single(hosts.GetStates(product.Id).Hosts).Sources).Select(s => s.SourceId)];

            Assert.Equal(["container:api/out"], Sources());

            // Its sources are all gone and the agent lives.
            await AddValueAsync(key, agent, "web-1/.module/Product logs/Host", "web-1", time: DateTime.UtcNow.AddMinutes(20));
            Assert.Empty(Sources());
        }

        // Two agents of other products on one host ship the same product: one row for the host, the states of both, the worst
        // counts.
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public async Task TwoAgentsOnOneHost_BothSayTheirSources_TheWorstCounts(int failing)
        {
            var (logs, hosts) = CreateServices();
            var (type, product) = await ProductWithModuleFoldersAsync(logs);
            AddModuleContainers(logs, type, product);

            var newer = hosts.Get(product.Id, HostPlatform.Linux, HostConfigurationVariant.Additional).ModuleContainers;
            var api = newer.Sources.Single(s => s.SourceId == "container:api/out").ComponentId;

            for (var i = 0; i < 2; i++)
            {
                var agent = await AddProductAsync(logs, type);
                var key = AddKey(agent, LogKey);
                await AddValueAsync(key, agent, "shared-1/.probe/Product logs/Other products",
                    $"serves also: {product.DisplayName}; {product.DisplayName}: applied {newer.Configuration.VersionFor(knownSources: true)}");
                await AddValueAsync(key, agent, $"shared-1/.probe/Product logs/Sources/{api}", i == failing ? "error" : "ok");
            }

            var states = hosts.GetStates(product.Id);
            var row = Assert.Single(hosts.GetProductHosts(states, []));
            Assert.Single(row.Others);

            var module = ModuleLogStates.OfContainers(logs.GetProduct(product.Id).Value.Model, logs.GetProductType(type).Value, states, [row]).Single(m => m.Module == "api");
            Assert.Equal(ModuleLogState.Problem, module.State);
            Assert.Equal(["error", "ok"], module.Kinds[0].Hosts.Select(h => h.State).Order());
        }

        // Review of 5f0d60b4f, point 3: an agent that ships other products only posts no configuration of its own; its row
        // is judged by the time of its report on the other products, and the cutoff of stale sources does not underflow.
        [Fact]
        public async Task ASharedAgentWithoutAConfigurationOfItsOwn_IsJudgedByItsReportOnTheOtherProducts()
        {
            var (logs, hosts) = CreateServices();
            var (type, product) = await ProductWithModuleFoldersAsync(logs);
            AddModuleContainers(logs, type, product);
            var infra = await AddProductAsync(logs, type);
            var key = AddKey(infra, LogKey);

            var newer = hosts.Get(product.Id, HostPlatform.Linux, HostConfigurationVariant.Additional).ModuleContainers;
            var api = newer.Sources.Single(s => s.SourceId == "container:api/out").ComponentId;
            var worker = newer.Sources.Single(s => s.SourceId == "container:worker/audit").ComponentId;

            await AddValueAsync(key, infra, $"shared-1/.probe/Product logs/Sources/{worker}", "ok", time: DateTime.UtcNow.AddMinutes(-20));
            await AddValueAsync(key, infra, $"shared-1/.probe/Product logs/Sources/{api}", "ok");
            await AddValueAsync(key, infra, "shared-1/.probe/Product logs/Other products",
                $"serves also: {product.DisplayName}; {product.DisplayName}: applied {newer.Configuration.VersionFor(knownSources: true)}");

            var row = Assert.Single(hosts.GetProductHosts(hosts.GetStates(product.Id), []));
            Assert.Equal(["container:api/out"], row.Sources.Select(s => s.SourceId));
        }

        // The agents send their plain version (~ci is only in a CI build's Debian package name); the gate compares
        // major.minor.patch and, defensively, drops a Debian suffix or a pre-release should one be sent (review of eaed43ccc,
        // point 7).
        [Theory]
        [InlineData("0.18.18~ci", true)]
        [InlineData("0.18.18~ci1+g1234abc", true)]
        [InlineData("0.18.18-rc.1", true)]
        [InlineData("0.19.0~ci", true)]
        [InlineData("0.18.17~ci", false)]
        [InlineData("0.18.17-rc", false)]
        [InlineData("~ci", false)]
        public void TheGate_ComparesMajorMinorPatch_WithoutASuffix(string agent, bool takes)
        {
            Assert.Equal(takes, HostConfiguration.TakesModuleContainers(HostPlatform.Linux, agent));
            Assert.False(HostConfiguration.TakesModuleContainers(HostPlatform.Windows, agent));
        }

        // The gate (#2118, server 3.46.19): what an agent is served and told to fetch follows its version. A Linux agent
        // before 0.18.18, a Windows agent and one that sends no version get the configuration without the module's
        // containers; a Linux agent from 0.18.18 the one with them, under its own version, and the delivery records it.
        [Fact]
        public async Task OnlyALinuxAgentFrom01818_IsServedAndToldTheConfigurationWithModuleContainers()
        {
            var (logs, hosts) = CreateServices();
            var (type, product) = await ProductWithModuleFoldersAsync(logs);
            AddModuleContainers(logs, type, product);
            var key = AddKey(product, LogKey);

            HostConfiguration Served(HostPlatform platform, string agent)
            {
                var answer = hosts.Serve(key.Id.ToString(), "10.0.0.1", platform, agent);
                Assert.Equal(HostConfigurationAnswerStatus.Ok, answer.Status);
                Assert.Equal(answer.Configuration.VersionFor(answer.KnownSources), hosts.DirectiveFor(key, platform, agent));
                return answer.Configuration;
            }

            bool HasContainers(HostConfiguration configuration) => configuration.Files.Any(f => f.Name.StartsWith("source-container-", StringComparison.Ordinal));

            foreach (var older in new[] { null, "0.18.17", "0.18.3", "garbage" })
                Assert.False(HasContainers(Served(HostPlatform.Linux, older)));

            Assert.False(HasContainers(Served(HostPlatform.Windows, "0.9.9")));
            Assert.False(HasContainers(Served(HostPlatform.Windows, "1.0.0")));

            var olderVersion = Served(HostPlatform.Linux, "0.18.17").Version;
            var newer = Served(HostPlatform.Linux, NewerAgent);
            Assert.True(HasContainers(newer));
            Assert.NotEqual(olderVersion, newer.Version);
            Assert.Null(HostConfigurationSchema.Check(newer));

            Assert.Contains(hosts.GetStates(product.Id).Deliveries, d => d.Version == newer.VersionFor(true));
        }

        // Containers listed for modules whose type has no container category compose nothing: the 3.46.17 golden as it is.
        [Fact]
        public async Task ModuleContainers_WithoutAContainerCategory_ComposeNothing()
        {
            var (logs, hosts) = CreateServices();
            var (type, product) = await ProductWithModuleFoldersAsync(logs);

            var containers = logs.SetModuleFolders(product.Id, [.. logs.GetProduct(product.Id).Value.Model.ModuleFolders.Where(r => !r.IsReported)], Admin,
                containers: [new LogModuleContainer { Module = "api", Name = "shop-api" }, new LogModuleContainer { Module = "db", Name = "shop-db" }]);
            Assert.True(containers.Success, containers.Message);

            Assert.Equal(File.ReadAllText(Path.Combine(GoldenFolder(), ModuleFoldersGolden)).ReplaceLineEndings("\n"), Snapshot(hosts, product, type));
        }

        // Container categories in three modules of the type, containers for them on the product.
        private static void AddModuleContainers(ProductLogsService logs, string type, HSMServer.Core.Model.ProductModel product)
        {
            var current = logs.GetProductType(type).Value;

            var tree = logs.SetTypeModules(type,
            [
                current.Modules[0] with { Kinds = [.. current.Modules[0].Kinds, new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container, Parsing = "api-json" }] },
                current.Modules[1] with { Kinds = [.. current.Modules[1].Kinds, new LogTypeKind { Name = "audit", ReadsFrom = LogKindReadsFrom.Container }] },
                current.Modules[2] with { Kinds = [new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container }] },
            ], current.Parsings, current.Revision, Admin);
            Assert.True(tree.Success, tree.Message + string.Join("; ", tree.Errors?.Select(e => $"{e.Key}: {string.Join(" ", e.Value)}") ?? []));

            var containers = logs.SetModuleFolders(product.Id, [.. logs.GetProduct(product.Id).Value.Model.ModuleFolders.Where(r => !r.IsReported)], Admin,
                containers:
                [
                    new LogModuleContainer { Module = "api", Name = "shop-api" },
                    new LogModuleContainer { Module = "worker", Name = "shop-worker-", Prefix = true },
                    new LogModuleContainer { Module = "db", Name = "shop-db" },
                ]);
            Assert.True(containers.Success, containers.Message);
            Assert.Equal(3, logs.GetProduct(product.Id).Value.Model.ModuleContainers.Count);
        }

        // A product with no logs in use (no type, no name beyond its own, no source, no folder) that gets containers for its
        // modules still has none: no host configuration of it is composed, the conventional folder included, on any platform
        // and answer, exactly as before the containers were listed.
        [Fact]
        public async Task AProductWithModuleContainersAlone_StillHasNoLogs_AndNoHostConfiguration()
        {
            var (logs, hosts) = CreateServices();
            var product = await _valuesCache.AddProductAsync(Unique("product"), Guid.Empty);
            var noType = Unique("no-type");
            var before = Snapshot(hosts, product, noType);
            Assert.Null(logs.GetHostInput(product.Id).Value);

            var set = logs.SetModuleFolders(product.Id, [], Admin, containers: [new LogModuleContainer { Module = "api", Name = "shop-api" }]);
            Assert.True(set.Success, set.Message);
            Assert.Single(logs.GetProduct(product.Id).Value.Model.ModuleContainers);

            Assert.False(logs.GetProduct(product.Id).Value.Model.HasLogs);
            Assert.Null(logs.GetHostInput(product.Id).Value);
            Assert.Equal(before, Snapshot(hosts, product, noType));
        }

        // A type with file categories and a parsing; a product of it with an administrator's folder of a module, a module
        // reported from a host with a declared kind, and a module of the type without a folder.
        private async Task<(string Type, ProductModel Product)> ProductWithModuleFoldersAsync(ProductLogsService logs)
        {
            var type = CreateType(logs);
            var tree = logs.SetTypeModules(type,
            [
                new LogTypeModule
                {
                    Name = "api",
                    Kinds = [new LogTypeKind { Name = "info", Mask = "*.log", Parsing = "api-json" }, new LogTypeKind { Name = "errors", Mask = "errors/*.log" }],
                },
                new LogTypeModule { Name = "worker", Kinds = [new LogTypeKind { Name = "main", Mask = "*.log" }] },
                new LogTypeModule { Name = "db" },
            ],
            [new LogParsing { Name = "api-json", StartPattern = @"^\d{4}-", Vrl = ModuleFolderPathTests.ParsingVrl }], null, Admin);
            Assert.True(tree.Success, tree.Message + string.Join("; ", tree.Errors?.Select(e => $"{e.Key}: {string.Join(" ", e.Value)}") ?? []));

            var product = await AddProductAsync(logs, type);
            var folders = logs.SetModuleFolders(product.Id, [new LogModuleFolder { Module = "api", Folder = "/srv/shop/api/logs" }], Admin);
            Assert.True(folders.Success, folders.Message);

            Assert.Null(logs.ReportModuleFolder(product.Id, "host-1", "worker", "/srv/shop/worker/logs", InitiatorInfo.AsCollector("worker-key", false),
                [new LogDeclaredKind { Name = "audit", Mask = "audit/*.log" }]));

            return (type, product);
        }
    }
}
