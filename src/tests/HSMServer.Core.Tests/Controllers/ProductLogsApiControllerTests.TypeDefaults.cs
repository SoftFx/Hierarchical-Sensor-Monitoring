using System.Linq;
using System.Threading.Tasks;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.TableOfChanges;
using HSMServer.Mcp;
using HSMServer.Model.ManagementApi.ProductLogs;
using ModelContextProtocol;
using Xunit;

namespace HSMServer.Core.Tests.Controllers
{
    // The default container of a type's module over REST and MCP (#2118, server 3.46.20): written and answered with the
    // type's tree, kept by a tree written without it, removed by {}; the module table's read says per module whether its
    // containers are the type's default or entered on the product, and gives the default; a collision is 422 by field.
    public sealed partial class ProductLogsApiControllerTests
    {
        private static LogTypeModuleDto[] TreeWithDefaultsDto(LogDefaultContainerDto api, LogDefaultContainerDto db) =>
        [
            new LogTypeModuleDto
            {
                Name = "api",
                Kinds = [new LogTypeKindDto { Name = "info", Mask = "*.log" }, new LogTypeKindDto { Name = "out", ReadsFrom = "container" }],
                DefaultContainer = api,
            },
            new LogTypeModuleDto { Name = "db", Kinds = [new LogTypeKindDto { Name = "out", ReadsFrom = "container" }], DefaultContainer = db },
        ];

        private static LogTypeModuleDto[] TreeWithDefaultsDto() =>
            TreeWithDefaultsDto(new LogDefaultContainerDto { Name = "shop-api" }, new LogDefaultContainerDto { Name = "shop-db", Prefix = true });

        [Fact]
        public async Task DefaultContainers_AreWrittenWithTheTree_KeptWhenLeftOut_AndRemovedByAnEmptyOne_OverRestAndMcp()
        {
            var (_, type) = await WorldAsync();
            var tools = new ProductLogsMcpTools(Service(), HttpOf(_caller));

            var set = Controller().SetLogProductTypeModules(type, new SetLogProductTypeModulesRequestDto { Modules = TreeWithDefaultsDto(), Parsings = [] });
            Assert.Equal(200, StatusOf(set));

            var modules = Assert.IsType<LogProductTypeDto>(BodyOf(set)).Modules;
            Assert.Equal(("shop-api", false), (modules[0].DefaultContainer.Name, modules[0].DefaultContainer.Prefix == true));
            Assert.NotNull(modules[0].DefaultContainer.EnteredAt);
            Assert.Equal(("shop-db", true), (modules[1].DefaultContainer.Name, modules[1].DefaultContainer.Prefix == true));

            // MCP answers the same; the tree read and sent back is the same tree, the type's revision does not move.
            var read = tools.GetLogProductType(type);
            Assert.Equal(modules.Select(m => m.DefaultContainer), read.Modules.Select(m => m.DefaultContainer));
            Assert.Equal(read.Revision, tools.SetLogProductTypeModules(type, [.. read.Modules], [], read.Revision).Revision);

            // A client of 3.46.19 sends name and kinds only: the defaults stay.
            var older = Controller().SetLogProductTypeModules(type, new SetLogProductTypeModulesRequestDto
            {
                Modules = [.. TreeWithDefaultsDto().Select(m => new LogTypeModuleDto { Name = m.Name, Kinds = m.Kinds })],
                Parsings = [],
            });
            Assert.Equal(200, StatusOf(older));
            Assert.Equal(modules.Select(m => m.DefaultContainer), Assert.IsType<LogProductTypeDto>(BodyOf(older)).Modules.Select(m => m.DefaultContainer));

            // {} removes one.
            var cleared = tools.SetLogProductTypeModules(type, TreeWithDefaultsDto(new LogDefaultContainerDto(), null), []);
            Assert.Equal([null, "shop-db"], cleared.Modules.Select(m => m.DefaultContainer?.Name));

            // A default container without a container category is 422 by field.
            var revision = _model.GetProductType(type).Value.Revision;
            var refused = Controller().SetLogProductTypeModules(type, new SetLogProductTypeModulesRequestDto
            {
                Modules = [new LogTypeModuleDto { Name = "api", Kinds = [new LogTypeKindDto { Name = "info", Mask = "*.log" }], DefaultContainer = new LogDefaultContainerDto { Name = "shop-api" } }],
            });
            Assert.Equal(422, StatusOf(refused));
            Assert.Equal(["modules[0].defaultContainer"], ErrorOf(refused).Details.Keys);
            Assert.Throws<McpException>(() => tools.SetLogProductTypeModules(type,
                [new LogTypeModuleDto { Name = "db", Kinds = [new LogTypeKindDto { Name = "out", ReadsFrom = "container" }], DefaultContainer = new LogDefaultContainerDto { Name = "SECRET[a.b]" } }]));
            Assert.Equal(revision, _model.GetProductType(type).Value.Revision);
        }

        // containerModules says per module whether its containers are the type's default or entered on the product, and
        // gives the default.
        [Fact]
        public async Task TheModuleTable_SaysWhatIsTheTypesDefaultAndWhatIsEnteredHere_OverRestAndMcp()
        {
            var (product, type) = await WorldAsync();
            var tools = new ProductLogsMcpTools(Service(), HttpOf(_caller));
            var setup = InitiatorInfo.AsUser("setup");

            Assert.Equal(200, StatusOf(Controller().SetLogProductTypeModules(type, new SetLogProductTypeModulesRequestDto { Modules = TreeWithDefaultsDto(), Parsings = [] })));
            Assert.True(_model.SetProductType(product.Id, type, setup).Success);
            Assert.True(_model.SetModuleFolders(product.Id, [], setup, containers: [new LogModuleContainer { Module = "db", Name = "own-db" }]).Success);

            var read = Assert.IsType<ProductModuleLogsDto>(BodyOf(Controller().GetProductLogModules(product.Id)));

            Assert.Equal([("api", "type", "shop-api"), ("db", "product", "own-db")],
                read.ContainerModules.Select(m => (m.Module, m.SetBy, m.Containers.Single().Name)));
            Assert.NotNull(read.ContainerModules[0].Containers[0].EnteredAt);
            Assert.Equal([("shop-api", false), ("shop-db", true)], read.ContainerModules.Select(m => (m.Default.Name, m.Default.Prefix == true)));

            // The product's own containers, as stored, stay apart.
            Assert.Equal(["own-db"], read.Containers.Select(c => c.Name));

            var mcp = tools.GetProductLogModules(product.Id);
            Assert.Equal(read.ContainerModules.Select(m => (m.Module, m.SetBy, m.Default.Name)), mcp.ContainerModules.Select(m => (m.Module, m.SetBy, m.Default.Name)));
        }

        [Fact]
        public async Task AnEntryThatCollidesWithADefault_Is422ByField_OverRestAndMcp()
        {
            var (product, type) = await WorldAsync();
            var tools = new ProductLogsMcpTools(Service(), HttpOf(_caller));
            Assert.Equal(200, StatusOf(Controller().SetLogProductTypeModules(type, new SetLogProductTypeModulesRequestDto { Modules = TreeWithDefaultsDto(), Parsings = [] })));
            Assert.True(_model.SetProductType(product.Id, type, InitiatorInfo.AsUser("setup")).Success);
            var before = Snapshot(product.Id, type);

            var result = Controller().SetProductLogModules(product.Id, new SetProductLogModulesRequestDto
            {
                Modules = [],
                Containers = [new LogModuleContainerDto { Module = "api", Name = "shop-db-primary" }],
            });

            Assert.Equal(422, StatusOf(result));
            var message = Assert.Single(Assert.IsType<string[]>(ErrorOf(result).Details["containers[0].name"]));
            Assert.Contains($"'{product.DisplayName}'", message);
            Assert.Contains("'api' lists 'shop-db-primary'", message);
            Assert.Contains("module 'db' the default container names starting with 'shop-db'", message);
            Assert.Equal(before, Snapshot(product.Id, type));

            Assert.Throws<McpException>(() => tools.SetProductLogModules(product.Id, [], containers: [new LogModuleContainerDto { Module = "api", Name = "shop-db" }]));
            Assert.Equal(before, Snapshot(product.Id, type));
        }
    }
}
