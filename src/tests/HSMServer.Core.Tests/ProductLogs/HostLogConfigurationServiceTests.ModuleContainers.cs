using HSMServer.Core.Model;
using HSMServer.Core.TableOfChanges;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;
using System;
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
