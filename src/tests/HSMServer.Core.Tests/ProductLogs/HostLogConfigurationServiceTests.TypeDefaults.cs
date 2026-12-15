using HSMServer.Core.Model;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;
using HSMServer.Core.TableOfChanges;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    // The default container of a type's module (#2118, server 3.46.20): a product that lists no containers of a module reads
    // its type's default. It composes exactly as the same entry listed on the product (the goldens of 3.46.17 and 3.46.19
    // unchanged).
    public sealed partial class HostLogConfigurationServiceTests
    {
        // The product of ProductWithModuleFoldersAsync and AddModuleContainers, with the three modules' containers set as its
        // type's default containers instead of on the product.
        private async Task<(string Type, ProductModel Product)> ProductReadingDefaultContainersAsync(ProductLogsService logs)
        {
            var (type, product) = await ProductWithModuleFoldersAsync(logs);
            var current = logs.GetProductType(type).Value;

            var tree = logs.SetTypeModules(type,
            [
                current.Modules[0] with
                {
                    Kinds = [.. current.Modules[0].Kinds, new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container, Parsing = "api-json" }],
                    DefaultContainer = new LogDefaultContainer { Name = "shop-api" },
                },
                current.Modules[1] with
                {
                    Kinds = [.. current.Modules[1].Kinds, new LogTypeKind { Name = "audit", ReadsFrom = LogKindReadsFrom.Container }],
                    DefaultContainer = new LogDefaultContainer { Name = "shop-worker-", Prefix = true },
                },
                current.Modules[2] with
                {
                    Kinds = [new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container }],
                    DefaultContainer = new LogDefaultContainer { Name = "shop-db" },
                },
            ], current.Parsings, current.Revision, Admin);
            Assert.True(tree.Success, tree.Message + string.Join("; ", tree.Errors?.Select(e => $"{e.Key}: {string.Join(" ", e.Value)}") ?? []));
            Assert.Empty(logs.GetProduct(product.Id).Value.Model.ModuleContainers);

            return (type, product);
        }

        // Identity: the defaults compose byte for byte as the same containers listed on the product did, for the agents that
        // take module containers and for those that do not (which get no container source from a default either).
        [Fact]
        public async Task DefaultContainers_ComposeExactlyAsTheSameContainersListedOnTheProduct()
        {
            var (logs, hosts) = CreateServices();
            var (type, product) = await ProductReadingDefaultContainersAsync(logs);

            var folders = File.ReadAllText(Path.Combine(GoldenFolder(), ModuleFoldersGolden)).ReplaceLineEndings("\n");
            var containers = File.ReadAllText(Path.Combine(GoldenFolder(), ModuleContainersGolden)).ReplaceLineEndings("\n");

            foreach (var older in new[] { null, "0.18.17", "0.9.9" })
                Assert.Equal(folders, Snapshot(hosts, product, type, older));

            Assert.Equal(containers, Snapshot(hosts, product, type, NewerAgent));
        }

        // A changed default reaches the hosts of every product of the type at once.
        [Fact]
        public async Task AChangedDefaultContainer_GivesEveryProductOfTheTypeANewConfiguration()
        {
            var (logs, hosts) = CreateServices();
            var (type, product) = await ProductReadingDefaultContainersAsync(logs);
            var second = await AddProductAsync(logs, type);

            HostConfiguration Newer(ProductModel p) => hosts.Get(p.Id, HostPlatform.Linux).For(HostPlatform.Linux, NewerAgent).Configuration;

            var before = (Newer(product).Version, Newer(second).Version);
            var current = logs.GetProductType(type).Value;

            Assert.True(logs.SetTypeModules(type,
                [.. current.Modules.Select(m => m.Name == "db" ? m with { DefaultContainer = new LogDefaultContainer { Name = "shop-database" } } : m)],
                current.Parsings, current.Revision, Admin).Success);

            Assert.NotEqual(before.Item1, Newer(product).Version);
            Assert.NotEqual(before.Item2, Newer(second).Version);

            foreach (var p in new[] { product, second })
                Assert.Contains("\"shop-database\"", Newer(p).Files.Single(f => f.Name.Contains("container-db-out", StringComparison.Ordinal)).Spec.ToJsonString());
        }

        // The Windows agents take no module containers, so they enumerate the module sources without them: a Windows folder
        // past the cap only with the containers counted is sent to them, its report is taken with its declared kinds, and its
        // state does not say it is past the cap (#2118; a default container makes every product of a type count one).
        private async Task<(ProductLogsService Logs, HostLogConfigurationService Hosts, string Type, ProductModel Product)> FiftyAdministratorSourcesAndAContainerAsync(
            bool defaultFirst)
        {
            var (logs, hosts) = CreateServices();
            var type = CreateType(logs);
            var api = new LogTypeModule { Name = "api", Kinds = [.. Enumerable.Range(1, 50).Select(i => new LogTypeKind { Name = $"k{i}", Mask = $"k{i}.log" })] };
            var db = new LogTypeModule { Name = "db", Kinds = [new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container }] };
            var withDefault = db with { DefaultContainer = new LogDefaultContainer { Name = "shop-db" } };

            Assert.True(logs.SetTypeModules(type, [api, defaultFirst ? withDefault : db], [], null, Admin).Success);
            var product = await AddProductAsync(logs, type);
            Assert.True(logs.SetModuleFolders(product.Id, [new LogModuleFolder { Module = "api", Folder = "/srv/shop/api" }], Admin).Success);

            return (logs, hosts, type, product);
        }

        private static readonly LogDeclaredKind[] FiftyDeclaredKinds = [.. Enumerable.Range(1, 50).Select(i => new LogDeclaredKind { Name = $"w{i}", Mask = $"w{i}.log" })];

        [Fact]
        public async Task AWindowsReport_IsCountedWithoutTheModuleContainers_TheWindowsAgentsDoNotTake()
        {
            var (logs, _, _, product) = await FiftyAdministratorSourcesAndAContainerAsync(defaultFirst: true);

            Assert.Null(logs.ReportModuleFolder(product.Id, "win-1", "win", @"D:\Shop\Win", InitiatorInfo.AsCollector("win-key", false), FiftyDeclaredKinds));

            Assert.Equal(50, logs.GetProduct(product.Id).Value.Model.ModuleFolders.Single(r => r.Module == "win").DeclaredKinds.Count);
        }

        [Fact]
        public async Task AWindowsFolderPastTheCapOnlyWithTheContainers_IsNotShownPastIt()
        {
            var (logs, hosts, type, product) = await FiftyAdministratorSourcesAndAContainerAsync(defaultFirst: false);
            Assert.Null(logs.ReportModuleFolder(product.Id, "win-1", "win", @"D:\Shop\Win", InitiatorInfo.AsCollector("win-key", false), FiftyDeclaredKinds));

            // The default container then counts one more module source on Linux.
            var current = logs.GetProductType(type).Value;
            Assert.True(logs.SetTypeModules(type, [current.Modules[0], current.Modules[1] with { DefaultContainer = new LogDefaultContainer { Name = "shop-db" } }],
                [], current.Revision, Admin).Success);

            var model = logs.GetProduct(product.Id).Value.Model;
            Assert.Contains("module:win@win-1/w50", ProductLogsService.ModuleSourcesOverCap(model, logs.GetProductType(type).Value));

            var windows = hosts.Get(product.Id, HostPlatform.Windows);
            Assert.Contains(windows.Sources, s => s.SourceId == "module:win@win-1/w50" && s.Included);

            var row = ModuleLogStates.Of(model, logs.GetProductType(type).Value, hosts.GetStates(product.Id)).Single(s => s.Row.Module == "win");
            var w50 = row.Kinds.Single(k => k.Kind == "w50");
            Assert.DoesNotContain("module sources", w50.Detail ?? "");
            Assert.NotNull(w50.ComponentId);
        }
    }
}
