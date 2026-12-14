using HSMServer.Core.ProductLogs;
using System;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    // The containers of a product's modules and the container categories of a type (#2118, server 3.46.18): stored,
    // written with the module table and the tree, journaled, checked; read by no host yet.
    public sealed partial class ProductLogsServiceTests
    {
        [Fact]
        public async Task ModuleContainers_AreStoredWithTheModuleTable_Journaled_AndKeptByAWriteThatLeavesThemOut()
        {
            var service = CreateService();
            var product = await AddProductAsync();
            var folders = new[] { new LogModuleFolder { Module = "api", Folder = "/srv/shop/api" } };

            var revision = service.GetProduct(product.Id).Value.Model.Revision;
            var before = DateTime.UtcNow;
            var set = service.SetModuleFolders(product.Id, folders, Admin, revision,
            [
                new LogModuleContainer { Module = "worker", Name = "shop-worker-", Prefix = true },
                new LogModuleContainer { Module = "db", Name = "shop-db" },
            ]);
            Assert.True(set.Success, set.Message);

            var model = set.Value.Model;
            Assert.Equal(revision + 1, model.Revision);
            Assert.Equal([("worker", "shop-worker-", true), ("db", "shop-db", false)], model.ModuleContainers.Select(c => (c.Module, c.Name, c.Prefix)));
            Assert.All(model.ModuleContainers, c => Assert.InRange(c.EnteredAt, before, DateTime.UtcNow));
            Assert.All(model.ModuleContainers, c => Assert.Equal(DateTimeKind.Utc, c.EnteredAt.Kind));
            Assert.Contains(_records, r => r.PropertyName == "Module container" && r.NewValue == "worker: names starting with shop-worker-" && r.ProductId == product.Id.ToString());
            Assert.Contains(_records, r => r.PropertyName == "Module container" && r.NewValue == "db: shop-db");

            // Stored: a service started again reads the same, with the same times.
            var again = CreateService().GetProduct(product.Id).Value.Model;
            Assert.Equal(model.ModuleContainers, again.ModuleContainers);

            // A write of the module table alone (a caller that predates them) keeps them; the same list again changes nothing.
            Assert.True(service.SetModuleFolders(product.Id, [], Admin).Success);
            Assert.Equal(model.ModuleContainers, service.GetProduct(product.Id).Value.Model.ModuleContainers);
            var unchanged = service.GetProduct(product.Id).Value.Model.Revision;
            Assert.Equal(unchanged, service.SetModuleFolders(product.Id, [], Admin, containers: model.ModuleContainers).Value.Model.Revision);

            // A product with containers alone has no logs in use yet (they are not read); an empty list removes every one.
            Assert.False((service.GetProduct(product.Id).Value.Model with { ModuleFolders = [] }).HasLogs);
            Assert.Empty(service.SetModuleFolders(product.Id, [], Admin, containers: []).Value.Model.ModuleContainers);
            Assert.Contains(_records, r => r.PropertyName == "Module container" && r.OldValue == "db: shop-db" && r.NewValue == "");

            // A stale revision is a conflict, and nothing changes.
            Assert.Equal(ProductLogsOutcome.Conflict, service.SetModuleFolders(product.Id, [], Admin, revision, [new LogModuleContainer { Module = "db", Name = "shop-db" }]).Outcome);
            Assert.Empty(service.GetProduct(product.Id).Value.Model.ModuleContainers);
        }

        [Fact]
        public async Task AContainersEnteredTime_IsKeptWhileItsNameStays_AndANewOrChangedNameIsEnteredNow()
        {
            var service = CreateService();
            var product = await AddProductAsync();

            var first = service.SetModuleFolders(product.Id, [], Admin, containers:
            [
                new LogModuleContainer { Module = "api", Name = "shop-api" },
                new LogModuleContainer { Module = "worker", Name = "shop-worker-1" },
                new LogModuleContainer { Module = "db", Name = "shop-db" },
            ]).Value.Model.ModuleContainers;
            await Task.Delay(20);

            // The time sent is not read; switching to a prefix alone keeps the time; another entry's edit keeps it; a changed
            // name and a new one are entered now.
            var next = service.SetModuleFolders(product.Id, [], Admin, containers:
            [
                new LogModuleContainer { Module = "api", Name = "shop-api", EnteredAt = DateTime.UnixEpoch },
                new LogModuleContainer { Module = "worker", Name = "shop-worker-", Prefix = true },
                new LogModuleContainer { Module = "db", Name = "shop-db", Prefix = true },
                new LogModuleContainer { Module = "cache", Name = "shop-cache" },
            ]).Value.Model.ModuleContainers;

            Assert.Equal(first[0].EnteredAt, next[0].EnteredAt);
            Assert.True(next[1].EnteredAt > first[1].EnteredAt);
            Assert.Equal(first[2].EnteredAt, next[2].EnteredAt);
            Assert.True(next[3].EnteredAt > first[2].EnteredAt);

            // The same entries in another order are stored in it, and journaled.
            var reordered = service.SetModuleFolders(product.Id, [], Admin, containers: [.. next.Reverse()]).Value.Model.ModuleContainers;
            Assert.Equal(next.Reverse().Select(c => (c.Name, c.EnteredAt)), reordered.Select(c => (c.Name, c.EnteredAt)));
            Assert.Contains(_records, r => r.PropertyName == "Module containers");

            // A reorder written with a change of the folders is journaled too.
            _records.Clear();
            var withFolder = service.SetModuleFolders(product.Id, [new LogModuleFolder { Module = "api", Folder = "/srv/shop/api" }], Admin, containers: next);
            Assert.True(withFolder.Success, withFolder.Message);
            Assert.Equal(next.Select(c => c.Name), withFolder.Value.Model.ModuleContainers.Select(c => c.Name));
            Assert.Contains(_records, r => r.PropertyName == "Module folder");
            Assert.Contains(_records, r => r.PropertyName == "Module containers");
        }

        [Fact]
        public async Task ModuleContainers_ARefusedList_Is422ByField_AndNothingChanges()
        {
            var service = CreateService();
            var product = await AddProductAsync();
            var folders = new[] { new LogModuleFolder { Module = "api", Folder = "/srv/shop/api" } };
            Assert.True(service.SetModuleFolders(product.Id, folders, Admin, containers: [new LogModuleContainer { Module = "api", Name = "shop-api" }]).Success);
            var stored = service.GetProduct(product.Id).Value.Model;

            var refused = service.SetModuleFolders(product.Id, [], Admin, containers:
            [
                new LogModuleContainer { Module = "api", Name = "shop-api" },
                new LogModuleContainer { Module = "worker", Name = "shop-" , Prefix = true },
            ]);

            Assert.Equal(ProductLogsOutcome.Invalid, refused.Outcome);
            var message = Assert.Single(refused.Errors["containers[1].name"]);
            Assert.Contains("'api'", message);
            Assert.Contains("'worker'", message);
            Assert.Equal(stored, service.GetProduct(product.Id).Value.Model);
        }

        [Fact]
        public async Task ContainerCategories_AreStoredApartFromTheFileCategories_WithoutAMask_AndJournaled()
        {
            var service = CreateService();
            var type = Unique("type").ToLowerInvariant();
            CreateType(service, type);

            var set = service.SetTypeModules(type,
            [
                new LogTypeModule
                {
                    Name = "api",
                    Kinds =
                    [
                        new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container, Mask = "ignored.log", Parsing = "json" },
                        new LogTypeKind { Name = "info", Mask = "*.log" },
                    ],
                },
                new LogTypeModule { Name = "db", Kinds = [new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container }] },
            ], [new LogParsing { Name = "json", Vrl = ModuleFolderPathTests.ParsingVrl }], null, Admin);
            Assert.True(set.Success, set.Message);

            // The module's file categories first, then its container category, without the mask it was sent with.
            var expected = new[]
            {
                ("api", "info", "*.log", (string)null, LogKindReadsFrom.Files),
                ("api", "out", null, "json", LogKindReadsFrom.Container),
                ("db", "out", null, null, LogKindReadsFrom.Container),
            };
            Assert.Equal(expected, set.Value.Modules.SelectMany(m => m.Kinds.Select(k => (m.Name, k.Name, k.Mask, k.Parsing, k.ReadsFrom))));
            Assert.Equal(expected, CreateService().GetProductType(type).Value.Modules.SelectMany(m => m.Kinds.Select(k => (m.Name, k.Name, k.Mask, k.Parsing, k.ReadsFrom))));

            // The journal names the container category, and leaves a file category's text as it was.
            var tree = Assert.Single(_records, r => r.PropertyName == "Modules and kinds").NewValue;
            Assert.Contains("\"ReadsFrom\":\"Container\"", tree);
            Assert.Contains("{\"Name\":\"info\",\"Mask\":\"*.log\",\"Parsing\":null}", tree);

            // Two container categories of a module are refused, naming the module and both.
            var two = service.SetTypeModules(type,
            [
                new LogTypeModule
                {
                    Name = "api",
                    Kinds = [new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container }, new LogTypeKind { Name = "err", ReadsFrom = LogKindReadsFrom.Container }],
                },
            ], [], null, Admin);
            Assert.Equal(ProductLogsOutcome.Invalid, two.Outcome);
            var message = Assert.Single(two.Errors["modules[0].kinds[1].readsFrom"]);
            Assert.Contains("'api'", message);
            Assert.Contains("'out' and 'err'", message);

            // The keys of a refusal index the kinds as they were sent, before the file categories are put first.
            var badMask = service.SetTypeModules(type,
            [
                new LogTypeModule
                {
                    Name = "api",
                    Kinds = [new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container }, new LogTypeKind { Name = "info", Mask = "info.exe" }],
                },
            ], [], null, Admin);
            Assert.Equal(["modules[0].kinds[1].mask"], badMask.Errors.Keys);
        }

        [Fact]
        public async Task AContainerCategory_ReadsNoFolder_AndOverridesNoDeclaredKind()
        {
            var service = CreateService();
            var product = await AddProductAsync();
            var type = Unique("type").ToLowerInvariant();
            CreateType(service, type);
            Assert.True(service.SetProductType(product.Id, type, Admin).Success);
            Assert.True(service.SetTypeModules(type,
            [
                new LogTypeModule
                {
                    Name = "api",
                    Kinds = [new LogTypeKind { Name = "info", Mask = "*.log" }, new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container }],
                },
                new LogTypeModule { Name = "worker", Kinds = [new LogTypeKind { Name = "audit", ReadsFrom = LogKindReadsFrom.Container }] },
            ], [], null, Admin).Success);
            Assert.True(service.SetModuleFolders(product.Id, [new LogModuleFolder { Module = "api", Folder = "/srv/shop/api" }], Admin,
                containers: [new LogModuleContainer { Module = "api", Name = "shop-api" }, new LogModuleContainer { Module = "worker", Name = "shop-worker" }]).Success);
            Assert.Null(service.ReportModuleFolder(product.Id, "host-1", "worker", "/srv/shop/worker", InitiatorInfoOfCollector(),
                [new LogDeclaredKind { Name = "audit", Mask = "audit/*.log" }]));

            var sources = service.GetProduct(product.Id).Value.EffectiveSources.Where(s => s.ModuleFolder is not null).Select(s => s.Source.Id).ToList();

            // The folder of api is read through its file category only; the declared kind of worker is read, though the type
            // has a container category of its name.
            Assert.Equal(["module:api/info", "module:worker@host-1/audit"], sources);
            var stored = service.GetProductType(type).Value;
            Assert.False(ProductLogsService.IsDeclaredKindOverridden(stored, "worker", "audit"));
            Assert.True(ProductLogsService.IsDeclaredKindOverridden(stored, "api", "info"));
        }

        private static TableOfChanges.InitiatorInfo InitiatorInfoOfCollector() => TableOfChanges.InitiatorInfo.AsCollector("api-key", false);
    }
}
