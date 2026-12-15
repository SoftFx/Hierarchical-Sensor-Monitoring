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
        // category's name, one alone in a module without a folder), from server 3.46.19: one docker_logs source per module is
        // added, and every other file of every platform and answer is composed exactly as the server of 3.46.17 composed it
        // (only pipeline.json changes, by the containers' chain), so the hosts keep the folder sources' versions and read
        // positions. The new sources are pinned by a golden file of their own.
        [Fact]
        public async Task ModuleContainersAndContainerCategories_AddTheirSources_AndLeaveEveryOtherFileAsItWas()
        {
            var (logs, hosts) = CreateServices();
            var (type, product) = await ProductWithModuleFoldersAsync(logs);
            var before = Compositions(hosts, product);

            Assert.Equal(File.ReadAllText(Path.Combine(GoldenFolder(), ModuleFoldersGolden)).ReplaceLineEndings("\n"), Snapshot(hosts, product, type));

            AddModuleContainers(logs, type, product);

            var snapshot = Snapshot(hosts, product, type);
            var path = Path.Combine(GoldenFolder(), ModuleContainersGolden);

            if (Environment.GetEnvironmentVariable("HSM_WRITE_PRODUCT_LOGS_GOLDEN") == "1")
                File.WriteAllText(path, snapshot);

            Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), snapshot);

            foreach (var (key, composition) in Compositions(hosts, product))
            {
                var old = before[key];

                // Linux: one source per module with a category and containers; Windows: the same, skipped with the reason.
                var added = composition.Sources.Where(s => s.ModuleContainer).ToList();
                Assert.Equal(["container:api/out", "container:worker/audit", "container:db/out"], added.Select(s => s.SourceId));
                Assert.All(added, s => Assert.Equal(key.Item1 == HostPlatform.Windows, s.Skipped is not null));
                Assert.Equal(old.Sources, composition.Sources.Where(s => !s.ModuleContainer));
                Assert.Equal(old.Outcome, composition.Outcome);

                if (old.Configuration is null)
                    continue;

                foreach (var file in old.Configuration.Files.Where(f => !f.Name.EndsWith(HostConfigurationComposer.PipelineFile, StringComparison.Ordinal)))
                    Assert.Equal(file.Spec.ToJsonString(), composition.Configuration.Files.Single(f => f.Name == file.Name).Spec.ToJsonString());
            }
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
