using System.Linq;
using System.Threading.Tasks;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.TableOfChanges;
using HSMServer.Mcp;
using HSMServer.Model.ManagementApi;
using HSMServer.Model.ManagementApi.ProductLogs;
using ModelContextProtocol;
using Xunit;

namespace HSMServer.Core.Tests.Controllers
{
    // The containers of a product's modules and the container categories of a type (#2118, server 3.46.18) over REST and
    // MCP: written with the module table and the tree, answered by their reads (from 3.46.19 with their state), refused by field.
    public sealed partial class ProductLogsApiControllerTests
    {
        [Fact]
        public async Task ModuleContainers_AreWrittenWithTheModuleTable_AndAnswered_OverRestAndMcp()
        {
            var (product, _) = await WorldAsync();
            var tools = new ProductLogsMcpTools(Service(), HttpOf(_caller));
            var revision = _model.GetProduct(product.Id).Value.Model.Revision;

            var set = Controller().SetProductLogModules(product.Id, new SetProductLogModulesRequestDto
            {
                Modules = [new LogModuleFolderDto { Module = "api", Folder = "/srv/shop/api" }],
                Containers = [new LogModuleContainerDto { Module = "worker", Name = "shop-worker-", Prefix = true }, new LogModuleContainerDto { Module = "db", Name = "shop-db" }],
                ExpectedRevision = revision,
            });
            Assert.Equal(200, StatusOf(set));

            var written = Assert.IsType<ProductLogsDto>(BodyOf(set)).ModuleContainers;
            Assert.Equal([("worker", "shop-worker-", true), ("db", "shop-db", false)], written.Select(c => (c.Module, c.Name, c.Prefix == true)));
            Assert.All(written, c => Assert.NotNull(c.EnteredAt));

            Assert.Equal(written, Assert.IsType<ProductModuleLogsDto>(BodyOf(Controller().GetProductLogModules(product.Id))).Containers);
            Assert.Equal(written, tools.GetProductLogModules(product.Id).Containers);
            Assert.Equal(written, tools.GetProductLogs(product.Id).ModuleContainers);

            // MCP: left out, kept; an empty list removes every one.
            var table = tools.GetProductLogs(product.Id).ModuleFolders.ToArray();
            Assert.Equal(written, tools.SetProductLogModules(product.Id, table).ModuleContainers);
            Assert.Empty(tools.SetProductLogModules(product.Id, table, containers: []).ModuleContainers);
        }

        // From server 3.46.19 the module table's read answers each module that reads containers with its state: a module of
        // the type with a container category (here without a host configuration: not sent, with the reason), a category
        // without containers, and containers without a category.
        [Fact]
        public async Task ContainerModules_AreAnsweredWithTheirState_OverRestAndMcp()
        {
            var (product, type) = await WorldAsync();
            var tools = new ProductLogsMcpTools(Service(), HttpOf(_caller));
            var setup = InitiatorInfo.AsUser("setup");

            Assert.True(_model.SetTypeModules(type,
            [
                new LogTypeModule { Name = "worker", Kinds = [new LogTypeKind { Name = "main", ReadsFrom = LogKindReadsFrom.Container }] },
                new LogTypeModule { Name = "cache", Kinds = [new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container }] },
            ], [], null, setup).Success);
            Assert.True(_model.SetProductType(product.Id, type, setup).Success);
            Assert.True(_model.SetModuleFolders(product.Id, [], setup, containers:
            [
                new LogModuleContainer { Module = "worker", Name = "shop-worker-", Prefix = true },
                new LogModuleContainer { Module = "db", Name = "shop-db" },
            ]).Success);

            var read = Assert.IsType<ProductModuleLogsDto>(BodyOf(Controller().GetProductLogModules(product.Id)));

            Assert.Equal(["worker", "cache", "db"], read.ContainerModules.Select(m => m.Module));
            Assert.All(read.ContainerModules, m => Assert.Equal("notSent", m.State));

            var worker = read.ContainerModules[0];
            Assert.Equal(["shop-worker-"], worker.Containers.Select(c => c.Name));
            var kind = Assert.Single(worker.Kinds);
            Assert.Equal(("main", "container:worker/main", "type"), (kind.Kind, kind.SourceId, kind.Origin));

            Assert.StartsWith("No containers are listed", read.ContainerModules[1].Detail);
            Assert.Empty(read.ContainerModules[2].Kinds);
            Assert.Contains("no container category", read.ContainerModules[2].Detail);

            Assert.Equal(read.ContainerModules.Select(m => (m.Module, m.State, m.Detail)), tools.GetProductLogModules(product.Id).ContainerModules.Select(m => (m.Module, m.State, m.Detail)));
        }

        [Fact]
        public async Task ModuleContainers_ARefusedList_Is422ByField_OverRestAndMcp()
        {
            var (product, type) = await WorldAsync();
            var tools = new ProductLogsMcpTools(Service(), HttpOf(_caller));
            var before = Snapshot(product.Id, type);

            var result = Controller().SetProductLogModules(product.Id, new SetProductLogModulesRequestDto
            {
                Modules = [],
                Containers =
                [
                    new LogModuleContainerDto { Module = "api", Name = "shop-api" },
                    new LogModuleContainerDto { Module = "worker", Name = "shop-", Prefix = true },
                    new LogModuleContainerDto { Module = "db", Name = "dead42" },
                    new LogModuleContainerDto { Module = "bad module", Name = "cache-1" },
                ],
            });

            Assert.Equal(422, StatusOf(result));
            var error = ErrorOf(result);
            Assert.Equal(ManagementApiErrors.UnprocessableEntityCode, error.Error);
            Assert.Equal(["containers[1].name", "containers[2].name", "containers[3].module"], error.Details.Keys.OrderBy(k => k, System.StringComparer.Ordinal));
            Assert.Equal(before, Snapshot(product.Id, type));

            Assert.Throws<McpException>(() => tools.SetProductLogModules(product.Id, [], containers: [new LogModuleContainerDto { Module = "api", Name = "shop api" }]));
            Assert.Equal(before, Snapshot(product.Id, type));
        }

        [Fact]
        public async Task ContainerCategories_AreWrittenWithTheTree_AndAnswered_AndAnUnknownReadsFromIs422()
        {
            var (_, type) = await WorldAsync();
            var tools = new ProductLogsMcpTools(Service(), HttpOf(_caller));

            var set = Controller().SetLogProductTypeModules(type, new SetLogProductTypeModulesRequestDto
            {
                Modules =
                [
                    new LogTypeModuleDto
                    {
                        Name = "api",
                        Kinds = [new LogTypeKindDto { Name = "out", ReadsFrom = "container", Mask = "ignored.log" }, new LogTypeKindDto { Name = "info", Mask = "*.log" }],
                    },
                ],
                Parsings = [],
            });
            Assert.Equal(200, StatusOf(set));

            var expected = new[] { ("info", "*.log", "files"), ("out", (string)null, "container") };
            Assert.Equal(expected, Assert.IsType<LogProductTypeDto>(BodyOf(set)).Modules.Single().Kinds.Select(k => (k.Name, k.Mask, k.ReadsFrom)));
            Assert.Equal(expected, tools.GetLogProductType(type).Modules.Single().Kinds.Select(k => (k.Name, k.Mask, k.ReadsFrom)));

            // The tree read and sent back is the same tree: the type's revision does not move.
            var read = tools.GetLogProductType(type);
            Assert.Equal(read.Revision, tools.SetLogProductTypeModules(type, [.. read.Modules], [], read.Revision).Revision);

            var revision = read.Revision;
            var unknown = Controller().SetLogProductTypeModules(type, new SetLogProductTypeModulesRequestDto
            {
                Modules = [new LogTypeModuleDto { Name = "api", Kinds = [new LogTypeKindDto { Name = "out", ReadsFrom = "stream" }] }],
            });
            Assert.Equal(422, StatusOf(unknown));
            Assert.Equal(["modules[0].kinds[0].readsFrom"], ErrorOf(unknown).Details.Keys);

            // Only a readsFrom left out is files: an empty one is refused.
            var empty = Controller().SetLogProductTypeModules(type, new SetLogProductTypeModulesRequestDto
            {
                Modules = [new LogTypeModuleDto { Name = "api", Kinds = [new LogTypeKindDto { Name = "info", Mask = "*.log", ReadsFrom = "" }] }],
            });
            Assert.Equal(422, StatusOf(empty));
            Assert.Equal(["modules[0].kinds[0].readsFrom"], ErrorOf(empty).Details.Keys);

            var two = Controller().SetLogProductTypeModules(type, new SetLogProductTypeModulesRequestDto
            {
                Modules = [new LogTypeModuleDto { Name = "api", Kinds = [new LogTypeKindDto { Name = "out", ReadsFrom = "container" }, new LogTypeKindDto { Name = "err", ReadsFrom = "Container" }] }],
            });
            Assert.Equal(422, StatusOf(two));
            Assert.Equal(["modules[0].kinds[1].readsFrom"], ErrorOf(two).Details.Keys);
            Assert.Throws<McpException>(() => tools.SetLogProductTypeModules(type,
                [new LogTypeModuleDto { Name = "api", Kinds = [new LogTypeKindDto { Name = "out", ReadsFrom = "stream" }] }]));

            Assert.Equal(revision, _model.GetProductType(type).Value.Revision);
        }
    }
}
