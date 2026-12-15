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

        // A Windows report never takes the place of a Linux source (review of a084f1e47): it is counted with the module
        // containers, as the Linux configuration with them holds every row, so a Windows row before a Linux one in the table
        // cannot push the Linux one past the cap. Here a Windows row's report that would do so keeps its folder and loses
        // its declared kinds, as any report past the cap does.
        [Fact]
        public async Task AWindowsReport_NeverPushesALinuxSourcePastTheCap()
        {
            var (logs, hosts) = CreateServices();
            var type = CreateType(logs);
            Assert.True(logs.SetTypeModules(type,
                [new LogTypeModule { Name = "db", Kinds = [new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container }], DefaultContainer = new LogDefaultContainer { Name = "shop-db" } }],
                [], null, Admin).Success);
            var product = await AddProductAsync(logs, type);

            static LogDeclaredKind[] Kinds(string prefix, int count) => [.. Enumerable.Range(1, count).Select(i => new LogDeclaredKind { Name = $"{prefix}{i}", Mask = $"{prefix}{i}.log" })];

            Assert.Null(logs.ReportModuleFolder(product.Id, "win-1", "win", @"D:\Shop\Win", InitiatorInfo.AsCollector("win-key", false), Kinds("w", 49)));
            Assert.Null(logs.ReportModuleFolder(product.Id, "lin-1", "lin", "/srv/shop/lin", InitiatorInfo.AsCollector("lin-key", false), Kinds("l", 50)));

            // One container source and 99 folder sources: the Windows row, before the Linux one, reports one kind more.
            var answer = logs.ReportModuleFolder(product.Id, "win-1", "win", @"D:\Shop\Win", InitiatorInfo.AsCollector("win-key", false), Kinds("w", 50));
            Assert.NotNull(answer);

            var model = logs.GetProduct(product.Id).Value.Model;
            Assert.DoesNotContain(ProductLogsService.ModuleSourcesOverCap(model, logs.GetProductType(type).Value), id => id.StartsWith("module:lin@", StringComparison.Ordinal));

            var linux = hosts.Get(product.Id, HostPlatform.Linux);
            foreach (var composition in new[] { linux, linux.For(HostPlatform.Linux, NewerAgent) })
                Assert.Equal(50, composition.Sources.Count(s => s.SourceId.StartsWith("module:lin@lin-1/", StringComparison.Ordinal) && s.Included));
        }

        // A folder past the cap only in the configuration with the module containers is read by the agents on the older one
        // (review of a084f1e47): its state is not "not sent" while no host runs the newer configuration; a host that runs it
        // is named as not reading it.
        [Fact]
        public async Task AFolderPastTheCapOnlyWithTheContainers_IsNotSentOnlyToTheHostsThatTakeThem()
        {
            var (logs, hosts) = CreateServices();
            var type = CreateType(logs);
            var db = new LogTypeModule { Name = "db", Kinds = [new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container }] };
            Assert.True(logs.SetTypeModules(type, [new LogTypeModule { Name = "w", Kinds = [new LogTypeKind { Name = "main", Mask = "*.log" }] }, db], [], null, Admin).Success);
            var product = await AddProductAsync(logs, type);

            for (var i = 1; i <= ProductLogsValidator.MaxKinds; i++)
                Assert.Null(logs.ReportModuleFolder(product.Id, $"h{i}", "w", "/srv/shop/w", InitiatorInfo.AsCollector("w-key", false)));

            // A default container: one module source more, before the reported rows, in the newer configuration only.
            var current = logs.GetProductType(type).Value;
            Assert.True(logs.SetTypeModules(type, [current.Modules[0], current.Modules[1] with { DefaultContainer = new LogDefaultContainer { Name = "shop-db" } }],
                [], current.Revision, Admin).Success);

            LogProductType Type() => logs.GetProductType(type).Value;
            ModuleKindState Last() => ModuleLogStates.Of(logs.GetProduct(product.Id).Value.Model, Type(), hosts.GetStates(product.Id))
                .Single(s => s.Row.Host == $"h{ProductLogsValidator.MaxKinds}").Kinds.Single();

            var all = hosts.Get(product.Id, HostPlatform.Linux);
            var sourceId = $"module:w@h{ProductLogsValidator.MaxKinds}/main";
            Assert.Contains(all.Sources, s => s.SourceId == sourceId && s.Included);
            Assert.DoesNotContain(all.ModuleContainers.Sources, s => s.SourceId == sourceId && s.Included);

            var last = Last();
            Assert.Equal(ModuleLogState.Waiting, last.State);
            Assert.DoesNotContain("module sources", last.Detail);

            // A host on the configuration with the containers does not read it.
            var key = AddKey(product, LogKey);
            await AddValueAsync(key, product, $"h{ProductLogsValidator.MaxKinds}/.module/Product logs/Configuration",
                $"{all.ModuleContainers.Configuration.VersionFor(knownSources: true)} applied");

            last = Last();
            Assert.Equal(ModuleLogState.NotSent, last.State);
            Assert.Contains($"h{ProductLogsValidator.MaxKinds}: main: not sent to this host's agent", last.Detail);
        }
    }
}
