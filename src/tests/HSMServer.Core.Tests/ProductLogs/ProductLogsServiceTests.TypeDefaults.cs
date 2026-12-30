using HSMServer.Core.ProductLogs;
using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    // The default container of a type's module (#2118, server 3.46.20): stored on the type's tree only when set; a product
    // reads its own entries of a module, else the type's default (the effective entries), and the rule of one container, one
    // module, holds on what it reads.
    public sealed partial class ProductLogsServiceTests
    {
        // A type whose module api reads files and a container, db reads a container, and worker reads files.
        private static LogTypeModule[] TreeWithDefaults(LogDefaultContainer api = null, LogDefaultContainer db = null) =>
        [
            new LogTypeModule
            {
                Name = "api",
                Kinds = [new LogTypeKind { Name = "info", Mask = "*.log" }, new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container }],
                DefaultContainer = api,
            },
            new LogTypeModule { Name = "db", Kinds = [new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container }], DefaultContainer = db },
            new LogTypeModule { Name = "worker", Kinds = [new LogTypeKind { Name = "main", Mask = "*.log" }] },
        ];

        private static readonly LogDefaultContainer NoDefault = new() { Name = null };

        private async Task<(ProductLogsService Service, string Type, HSMServer.Core.Model.ProductModel Product)> TypedProductAsync(LogTypeModule[] tree)
        {
            var service = CreateService();
            var type = Unique("type").ToLowerInvariant();
            CreateType(service, type);

            var set = service.SetTypeModules(type, tree, [], null, Admin);
            Assert.True(set.Success, set.Message + string.Join("; ", set.Errors?.Select(e => $"{e.Key}: {string.Join(" ", e.Value)}") ?? []));

            var product = await AddProductAsync();
            Assert.True(service.SetProductType(product.Id, type, Admin).Success);

            return (service, type, product);
        }

        private static string[] EffectiveNames(ProductLogsService service, Guid product, string type) =>
            [.. ProductLogsService.EffectiveModel(service.GetProduct(product).Value.Model, service.GetProductType(type).Value).ModuleContainers
                .Select(c => $"{c.Module}:{c.Name}{(c.FromType ? " (type)" : "")}")];

        [Fact]
        public void DefaultContainers_AreStoredOnTheTreeOnlyWhenSet_AndJournaled()
        {
            var service = CreateService();
            var type = Unique("type").ToLowerInvariant();
            CreateType(service, type);
            var before = DateTime.UtcNow;

            var set = service.SetTypeModules(type, TreeWithDefaults(
                api: new LogDefaultContainer { Name = "shop-api", EnteredAt = DateTime.UnixEpoch },
                db: new LogDefaultContainer { Name = "shop-db-", Prefix = true }), [], null, Admin);
            Assert.True(set.Success, set.Message);

            var stored = CreateService().GetProductType(type).Value;
            Assert.Equal(("shop-api", false), (stored.Modules[0].DefaultContainer.Name, stored.Modules[0].DefaultContainer.Prefix));
            Assert.Equal(("shop-db-", true), (stored.Modules[1].DefaultContainer.Name, stored.Modules[1].DefaultContainer.Prefix));
            Assert.Null(stored.Modules[2].DefaultContainer);

            // The time sent is not read: the server enters the name now.
            Assert.All(stored.Modules.Select(m => m.DefaultContainer).Where(d => d is not null), d => Assert.InRange(d.EnteredAt, before, DateTime.UtcNow));

            // The journal names the defaults, without the time.
            var tree = _records.Last(r => r.PropertyName == "Modules and kinds").NewValue;
            Assert.Contains("\"DefaultContainer\":{\"Name\":\"shop-api\",\"Prefix\":false}", tree);
            Assert.DoesNotContain("EnteredAt", tree);

            // A module without a default and a product without since times are stored as before them.
            var row = JsonSerializer.Serialize(ProductLogsEntityMapper.ToEntity(stored with { Modules = [stored.Modules[2]] }));
            Assert.DoesNotContain("DefaultContainer", row);
            Assert.DoesNotContain("DefaultContainersSince", JsonSerializer.Serialize(ProductLogsEntityMapper.ToEntity(new HSMServer.Core.ProductLogs.ProductLogs { ProductId = Guid.NewGuid() })));
        }

        // A tree written by a client that predates the defaults (no defaultContainer) keeps them; a default without a name
        // removes it; a module that no longer reads containers loses it.
        [Fact]
        public void ATreeWrittenWithoutDefaults_KeepsThem_AndADefaultWithoutANameRemovesIt()
        {
            var service = CreateService();
            var type = Unique("type").ToLowerInvariant();
            CreateType(service, type);
            Assert.True(service.SetTypeModules(type, TreeWithDefaults(api: new LogDefaultContainer { Name = "shop-api" }, db: new LogDefaultContainer { Name = "shop-db" }),
                [], null, Admin).Success);
            var first = service.GetProductType(type).Value;

            var older = service.SetTypeModules(type, TreeWithDefaults(), [], null, Admin);
            Assert.True(older.Success, older.Message);
            Assert.Equal(first.Modules.Select(m => m.DefaultContainer), older.Value.Modules.Select(m => m.DefaultContainer));
            Assert.Equal(first.Revision, older.Value.Revision);

            var cleared = service.SetTypeModules(type, TreeWithDefaults(db: NoDefault), [], null, Admin);
            Assert.True(cleared.Success, cleared.Message);
            Assert.Equal(["shop-api", null, null], cleared.Value.Modules.Select(m => m.DefaultContainer?.Name));

            // api reads files only now: its default, left out, goes with its container category.
            var tree = TreeWithDefaults();
            var filesOnly = service.SetTypeModules(type, [tree[0] with { Kinds = [tree[0].Kinds[0]] }, tree[1], tree[2]], [], null, Admin);
            Assert.True(filesOnly.Success, filesOnly.Message);
            Assert.All(filesOnly.Value.Modules, m => Assert.Null(m.DefaultContainer));
        }

        // A default keeps its time while the module keeps its name; a renamed one, and a name moved to another module, are
        // entered now: for every product that reads the module's default, it is a new value.
        [Fact]
        public async Task ADefaultContainersTime_IsKeptWhileTheModuleKeepsItsName_AndANameMovedToAnotherModuleIsEnteredNow()
        {
            var (service, type, _) = await TypedProductAsync(TreeWithDefaults(api: new LogDefaultContainer { Name = "shop-api" }, db: new LogDefaultContainer { Name = "shop-db" }));
            var first = service.GetProductType(type).Value;
            await Task.Delay(20);

            var toggled = service.SetTypeModules(type, TreeWithDefaults(api: new LogDefaultContainer { Name = "shop-api", Prefix = true }, db: first.Modules[1].DefaultContainer),
                [], null, Admin).Value;
            Assert.Equal(first.Modules[0].DefaultContainer.EnteredAt, toggled.Modules[0].DefaultContainer.EnteredAt);
            Assert.Equal(first.Modules[1].DefaultContainer.EnteredAt, toggled.Modules[1].DefaultContainer.EnteredAt);
            Assert.Equal(toggled.Revision, service.SetTypeModules(type, [.. toggled.Modules], [], toggled.Revision, Admin).Value.Revision);

            var renamed = service.SetTypeModules(type, TreeWithDefaults(api: new LogDefaultContainer { Name = "shop-api", Prefix = true }, db: new LogDefaultContainer { Name = "shop-database" }),
                [], null, Admin).Value;
            Assert.True(renamed.Modules[1].DefaultContainer.EnteredAt > first.Modules[1].DefaultContainer.EnteredAt);

            // api's name moved to db: db's default is a new value.
            await Task.Delay(20);
            var moved = service.SetTypeModules(type, TreeWithDefaults(api: NoDefault, db: new LogDefaultContainer { Name = "shop-api", Prefix = true }), [], null, Admin).Value;
            Assert.True(moved.Modules[1].DefaultContainer.EnteredAt > renamed.Modules[1].DefaultContainer.EnteredAt);
        }

        [Fact]
        public void DefaultContainers_ThatAreRefused_Are422ByField_AndNothingChanges()
        {
            var service = CreateService();
            var type = Unique("type").ToLowerInvariant();
            CreateType(service, type);
            var stored = service.GetProductType(type).Value;

            var refused = service.SetTypeModules(type,
            [
                .. TreeWithDefaults(api: new LogDefaultContainer { Name = "shop-", Prefix = true }, db: new LogDefaultContainer { Name = "shop-db" }),
                new LogTypeModule { Name = "files", Kinds = [new LogTypeKind { Name = "main", Mask = "*.log" }], DefaultContainer = new LogDefaultContainer { Name = "files" } },
                new LogTypeModule { Name = "cache", Kinds = [new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container }], DefaultContainer = new LogDefaultContainer { Name = "SECRET[x.y]" } },
                new LogTypeModule { Name = "ids", Kinds = [new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container }], DefaultContainer = new LogDefaultContainer { Name = "dead42" } },
            ], [], null, Admin);

            Assert.Equal(ProductLogsOutcome.Invalid, refused.Outcome);
            Assert.Equal(["modules[1].defaultContainer.name", "modules[3].defaultContainer", "modules[4].defaultContainer.name", "modules[5].defaultContainer.name"],
                refused.Errors.Keys.Order(StringComparer.Ordinal));

            // One container, one module, among the defaults: db's name is covered by api's prefix, naming both modules.
            var collision = Assert.Single(refused.Errors["modules[1].defaultContainer.name"]);
            Assert.Contains("'db'", collision);
            Assert.Contains("'api'", collision);
            Assert.Contains("no container category", Assert.Single(refused.Errors["modules[3].defaultContainer"]));

            Assert.Equal(stored, service.GetProductType(type).Value);
        }

        // The effective entries: what a product lists for a module replaces the type's default of the module; without them
        // the default is read; Reset to default is removing them.
        [Fact]
        public async Task AProductReadsTheTypesDefault_WhereItListsNoContainersOfTheModule_AndItsOwnReplaceIt()
        {
            var (service, type, product) = await TypedProductAsync(TreeWithDefaults(api: new LogDefaultContainer { Name = "shop-api" }, db: new LogDefaultContainer { Name = "shop-db" }));

            Assert.Equal(["api:shop-api (type)", "db:shop-db (type)"], EffectiveNames(service, product.Id, type));
            Assert.Empty(service.GetProduct(product.Id).Value.Model.ModuleContainers);
            Assert.Equal(["container:api/out", "container:db/out"],
                service.GetHostInput(product.Id).Value.Sources.Where(s => s.ModuleContainer is not null).Select(s => s.Source.Id));

            Assert.True(service.SetModuleFolders(product.Id, [], Admin,
                containers: [new LogModuleContainer { Module = "api", Name = "shop-api-v2" }, new LogModuleContainer { Module = "api", Name = "shop-api-admin" }]).Success);

            Assert.Equal(["api:shop-api-v2", "api:shop-api-admin", "db:shop-db (type)"], EffectiveNames(service, product.Id, type));
            Assert.Equal(["shop-api-admin", "shop-api-v2"], service.GetHostInput(product.Id).Value.Sources.Single(s => s.Source.Id == "container:api/out").Source.IncludeNames);

            // Reset to default: the product's own entries removed.
            Assert.True(service.SetModuleFolders(product.Id, [], Admin, containers: []).Success);
            Assert.Equal(["api:shop-api (type)", "db:shop-db (type)"], EffectiveNames(service, product.Id, type));

            // A product without a type reads no default.
            Assert.True(service.SetProductType(product.Id, null, Admin).Success);
            var model = service.GetProduct(product.Id).Value.Model;
            Assert.Same(model, ProductLogsService.EffectiveModel(model, service.GetProductType(type).Value));
        }

        // A changed default reaches every product of the type that reads it, at once; a product with its own entries of the
        // module keeps them.
        [Fact]
        public async Task AChangedDefault_ReachesEveryProductOfTheTypeThatReadsIt()
        {
            var (service, type, first) = await TypedProductAsync(TreeWithDefaults(db: new LogDefaultContainer { Name = "shop-db" }));
            var second = await AddProductAsync();
            var own = await AddProductAsync();
            Assert.True(service.SetProductType(second.Id, type, Admin).Success);
            Assert.True(service.SetProductType(own.Id, type, Admin).Success);
            Assert.True(service.SetModuleFolders(own.Id, [], Admin, containers: [new LogModuleContainer { Module = "db", Name = "own-db" }]).Success);

            var changed = new System.Collections.Generic.List<Guid>();
            service.SourcesChanged += changed.Add;

            Assert.True(service.SetTypeModules(type, TreeWithDefaults(db: new LogDefaultContainer { Name = "shop-database" }), [], null, Admin).Success);

            Assert.Equal(["db:shop-database (type)"], EffectiveNames(service, first.Id, type));
            Assert.Equal(["db:shop-database (type)"], EffectiveNames(service, second.Id, type));
            Assert.Equal(["db:own-db"], EffectiveNames(service, own.Id, type));
            Assert.Equal(new[] { first.Id, second.Id, own.Id }.Order(), changed.Order());
        }

        // Since when a product has read a default: from when it became the product's effective entry. Joining the type, a
        // reset to the default and a renamed default start it; switching the default to a prefix alone keeps it.
        [Fact]
        public async Task ADefaultsUsingSinceTime_CountsFromWhenItBecameTheProductsEffectiveEntry()
        {
            var (service, type, product) = await TypedProductAsync(TreeWithDefaults(db: new LogDefaultContainer { Name = "shop-db" }));
            var other = await AddProductAsync();

            DateTime Since(Guid p) =>
                ProductLogsService.EffectiveModel(service.GetProduct(p).Value.Model, service.GetProductType(type).Value).ModuleContainers.Single(c => c.Module == "db").EnteredAt;

            var entered = service.GetProductType(type).Value.Modules[1].DefaultContainer.EnteredAt;
            var joined = Since(product.Id);
            Assert.True(joined >= entered);
            Assert.Equal(DateTimeKind.Utc, joined.Kind);

            // Another product that joins later uses it from then; the first keeps its time.
            await Task.Delay(20);
            Assert.True(service.SetProductType(other.Id, type, Admin).Success);
            Assert.True(Since(other.Id) > joined);
            Assert.Equal(joined, Since(product.Id));

            // Kept across a restart: stored on the product's row.
            Assert.Equal(joined, ProductLogsService.EffectiveModel(CreateService().GetProduct(product.Id).Value.Model, service.GetProductType(type).Value)
                .ModuleContainers.Single().EnteredAt);

            // Own entries, then a reset to the default: from the reset. An edit of another module's entries keeps it.
            Assert.True(service.SetModuleFolders(product.Id, [], Admin, containers: [new LogModuleContainer { Module = "db", Name = "own-db" }]).Success);
            await Task.Delay(20);
            Assert.True(service.SetModuleFolders(product.Id, [], Admin, containers: []).Success);
            var reset = Since(product.Id);
            Assert.True(reset > Since(other.Id));
            Assert.True(service.SetModuleFolders(product.Id, [], Admin, containers: [new LogModuleContainer { Module = "api", Name = "shop-api" }]).Success);
            Assert.Equal(reset, Since(product.Id));

            // A prefix toggle of the default keeps every product's time; a renamed default starts it again on every product.
            Assert.True(service.SetTypeModules(type, TreeWithDefaults(db: new LogDefaultContainer { Name = "shop-db", Prefix = true }), [], null, Admin).Success);
            Assert.Equal(reset, Since(product.Id));
            await Task.Delay(20);
            Assert.True(service.SetTypeModules(type, TreeWithDefaults(db: new LogDefaultContainer { Name = "shop-database" }), [], null, Admin).Success);
            var renamed = service.GetProductType(type).Value.Modules[1].DefaultContainer.EnteredAt;
            Assert.Equal(renamed, Since(product.Id));
            Assert.Equal(renamed, Since(other.Id));
            Assert.True(renamed > reset);
        }

        // A default moved from a module the product overrides to one it never read a default of is a new value for it: it
        // counts from the move, not from when the type first gave the name.
        [Fact]
        public async Task ADefaultMovedToAnotherModule_CountsFromTheMove_OnAProductThatNeverReadIt()
        {
            var (service, type, product) = await TypedProductAsync(TreeWithDefaults(api: new LogDefaultContainer { Name = "shop-svc" }));
            Assert.True(service.SetModuleFolders(product.Id, [], Admin, containers: [new LogModuleContainer { Module = "api", Name = "own-api" }]).Success);
            var given = service.GetProductType(type).Value.Modules[0].DefaultContainer.EnteredAt;

            await Task.Delay(20);
            var move = DateTime.UtcNow;
            Assert.True(service.SetTypeModules(type, TreeWithDefaults(api: NoDefault, db: new LogDefaultContainer { Name = "shop-svc" }), [], null, Admin).Success);

            var db = ProductLogsService.EffectiveModel(service.GetProduct(product.Id).Value.Model, service.GetProductType(type).Value).ModuleContainers.Single(c => c.Module == "db");
            Assert.True(db.EnteredAt >= move, $"{db.EnteredAt:O} is before the move {move:O} (the name was given at {given:O})");
        }

        // A since time is stored only where a default became the product's effective entry: removing own entries of a module
        // without a default, or on a product without a type, stores none, so such a row stays as before.
        [Fact]
        public async Task ASinceTime_IsStoredOnlyWhereADefaultBecameEffective()
        {
            var (service, type, product) = await TypedProductAsync(TreeWithDefaults(db: new LogDefaultContainer { Name = "shop-db" }));
            var typeless = await AddProductAsync();

            string Row(Guid id) => JsonSerializer.Serialize(_databaseCoreManager.DatabaseCore.GetAllProductLogs().Rows.Single(r => r.ProductId == id));
            HSMServer.Core.ProductLogs.ProductLogs Model(Guid id) => CreateService().GetProduct(id).Value.Model;

            // A module without a default: api.
            var since = Model(product.Id).DefaultContainersSince;
            Assert.True(service.SetModuleFolders(product.Id, [], Admin, containers: [new LogModuleContainer { Module = "api", Name = "own-api" }]).Success);
            Assert.True(service.SetModuleFolders(product.Id, [], Admin, containers: []).Success);
            Assert.Equal(since, Model(product.Id).DefaultContainersSince);
            Assert.Equal(["db"], Model(product.Id).DefaultContainersSince.Select(s => s.Module));

            // A product without a type.
            Assert.True(service.SetModuleFolders(typeless.Id, [], Admin, containers: [new LogModuleContainer { Module = "db", Name = "own-db" }]).Success);
            Assert.True(service.SetModuleFolders(typeless.Id, [], Admin, containers: []).Success);
            Assert.Empty(Model(typeless.Id).DefaultContainersSince);
            Assert.DoesNotContain("DefaultContainersSince", Row(typeless.Id));

            // A type without defaults stores none either.
            Assert.True(service.SetTypeModules(type, TreeWithDefaults(db: NoDefault), [], null, Admin).Success);
            Assert.True(service.SetModuleFolders(product.Id, [], Admin, containers: [new LogModuleContainer { Module = "db", Name = "own-db" }]).Success);
            Assert.True(service.SetModuleFolders(product.Id, [], Admin, containers: []).Success);
            Assert.DoesNotContain("DefaultContainersSince", Row(product.Id));
        }

        // One container, one module, on the effective entries: a product's own entry that names what its type's default
        // container of another module names is refused, by the product's write, by the type's write and by giving the type.
        [Fact]
        public async Task AnOwnEntryThatCollidesWithADefault_IsRefused_ByEveryWrite_NamingTheProductModuleAndEntry()
        {
            var (service, type, product) = await TypedProductAsync(TreeWithDefaults(db: new LogDefaultContainer { Name = "shop-db" }));
            var model = service.GetProduct(product.Id).Value.Model;

            // The product's write.
            var write = service.SetModuleFolders(product.Id, [], Admin, containers:
                [new LogModuleContainer { Module = "worker", Name = "other-worker" }, new LogModuleContainer { Module = "api", Name = "shop-", Prefix = true }]);
            Assert.Equal(ProductLogsOutcome.Invalid, write.Outcome);
            Assert.Equal(["containers[1].name"], write.Errors.Keys);
            var message = Assert.Single(write.Errors["containers[1].name"]);
            Assert.Contains($"'{product.DisplayName}'", message);
            Assert.Contains("'api' lists names starting with 'shop-'", message);
            Assert.Contains("module 'db' the default container 'shop-db'", message);
            Assert.Equal(model, service.GetProduct(product.Id).Value.Model);

            // Listing db's own containers replaces the default, so nothing collides.
            Assert.True(service.SetModuleFolders(product.Id, [], Admin, containers:
                [new LogModuleContainer { Module = "api", Name = "shop-", Prefix = true }, new LogModuleContainer { Module = "db", Name = "db-1" }]).Success);

            // The type's write: a default of a module the product lists nothing for (cache) that names its own entry of db.
            var stored = service.GetProductType(type).Value;
            var typeWrite = service.SetTypeModules(type,
            [
                .. TreeWithDefaults(db: new LogDefaultContainer { Name = "shop-db" }),
                new LogTypeModule { Name = "cache", Kinds = [new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container }], DefaultContainer = new LogDefaultContainer { Name = "db-1" } },
            ], [], null, Admin);
            Assert.Equal(ProductLogsOutcome.Invalid, typeWrite.Outcome);
            Assert.Equal(["modules[3].defaultContainer.name"], typeWrite.Errors.Keys);
            var typeMessage = Assert.Single(typeWrite.Errors["modules[3].defaultContainer.name"]);
            Assert.Contains($"'{product.DisplayName}'", typeMessage);
            Assert.Contains("'db' lists 'db-1'", typeMessage);
            Assert.Contains("module 'cache' the default container 'db-1'", typeMessage);
            Assert.Equal(stored, service.GetProductType(type).Value);

            // A default the product does not read (it lists api's containers) collides with nothing.
            Assert.True(service.SetTypeModules(type, TreeWithDefaults(api: new LogDefaultContainer { Name = "shop-api" }, db: new LogDefaultContainer { Name = "shop-db" }), [], null, Admin).Success);

            // Giving a product the type.
            var other = await AddProductAsync();
            Assert.True(service.SetModuleFolders(other.Id, [], Admin, containers: [new LogModuleContainer { Module = "worker", Name = "shop-db" }]).Success);
            var typed = service.SetProductType(other.Id, type, Admin);
            Assert.Equal(ProductLogsOutcome.Invalid, typed.Outcome);
            Assert.Contains("'worker' lists 'shop-db'", Assert.Single(typed.Errors["productType"]));
            Assert.Null(service.GetProduct(other.Id).Value.Model.ProductType);
        }

        // A collision the product already has (an entry stored by a server before 3.46.20, say) does not block a write that
        // leaves it as it was; one the write adds is refused.
        [Fact]
        public async Task ACollisionTheProductAlreadyHas_DoesNotBlockAWriteThatKeepsIt()
        {
            var (service, type, product) = await TypedProductAsync(TreeWithDefaults(db: new LogDefaultContainer { Name = "shop-db-", Prefix = true }));

            // As a server before 3.46.20 stored it: api lists what db's default names.
            var row = ProductLogsEntityMapper.ToEntity(service.GetProduct(product.Id).Value.Model with
            {
                ModuleContainers = [new LogModuleContainer { Module = "api", Name = "shop-db-main", EnteredAt = DateTime.UtcNow }],
            });
            _database.PutProductLogs(row);
            service = CreateService();
            var containers = service.GetProduct(product.Id).Value.Model.ModuleContainers;
            Assert.Single(ProductLogsService.DefaultContainerCollisions(service.GetProduct(product.Id).Value.Model, service.GetProductType(type).Value));

            // A folder edit that sends the containers back as they are.
            var edit = service.SetModuleFolders(product.Id, [new LogModuleFolder { Module = "worker", Folder = "/srv/shop/worker" }], Admin, containers: [.. containers]);
            Assert.True(edit.Success, edit.Message + string.Join("; ", edit.Errors?.Select(e => $"{e.Key}: {string.Join(" ", e.Value)}") ?? []));

            // A new colliding entry is still refused, under its own index.
            var added = service.SetModuleFolders(product.Id, [], Admin, containers: [.. containers, new LogModuleContainer { Module = "worker", Name = "shop-db-replica" }]);
            Assert.Equal(ProductLogsOutcome.Invalid, added.Outcome);
            Assert.Equal(["containers[1].name"], added.Errors.Keys);
        }

        // A tree written without defaults keeps those of the tree it replaces, read inside the write (review of a084f1e47):
        // a default another write removed or changed meanwhile is not brought back.
        [Fact]
        public void ATreeWrittenWithoutDefaults_KeepsTheDefaultsOfTheTreeItReplaces_NotOnesReadBeforeIt()
        {
            var service = CreateService();
            var type = Unique("type").ToLowerInvariant();
            CreateType(service, type);
            Assert.True(service.SetTypeModules(type, TreeWithDefaults(api: new LogDefaultContainer { Name = "shop-api" }, db: new LogDefaultContainer { Name = "shop-db" }),
                [], null, Admin).Success);

            // Another administrator removes api's default and renames db's while this write is under way.
            var meanwhile = false;
            service.BeforeTypeModulesLock = () =>
            {
                if (meanwhile)
                    return;

                meanwhile = true;
                Assert.True(service.SetTypeModules(type, TreeWithDefaults(api: NoDefault, db: new LogDefaultContainer { Name = "shop-database" }), [], null, Admin).Success);
            };

            var older = service.SetTypeModules(type, TreeWithDefaults(), [], null, Admin);
            Assert.True(older.Success, older.Message);
            Assert.True(meanwhile);
            Assert.Equal([null, "shop-database", null], older.Value.Modules.Select(m => m.DefaultContainer?.Name));
            Assert.Equal([null, "shop-database", null], CreateService().GetProductType(type).Value.Modules.Select(m => m.DefaultContainer?.Name));
        }

        // Giving a product another type refuses only the collisions the new type adds: one the product already has with its
        // current type (the same entry and the same default) does not block it.
        [Fact]
        public async Task ANewTypeWithACollisionTheProductAlreadyHas_IsTaken_AndOneWithANewCollisionIsRefused()
        {
            var (service, type, product) = await TypedProductAsync(TreeWithDefaults(db: new LogDefaultContainer { Name = "shop-db-", Prefix = true }));

            // As a server before 3.46.20 stored it: api lists what db's default names.
            _database.PutProductLogs(ProductLogsEntityMapper.ToEntity(service.GetProduct(product.Id).Value.Model with
            {
                ModuleContainers = [new LogModuleContainer { Module = "api", Name = "shop-db-main", EnteredAt = DateTime.UtcNow }],
            }));
            service = CreateService();

            var same = Unique("type").ToLowerInvariant();
            CreateType(service, same);
            Assert.True(service.SetTypeModules(same, TreeWithDefaults(db: new LogDefaultContainer { Name = "shop-db-", Prefix = true }), [], null, Admin).Success);

            var other = Unique("type").ToLowerInvariant();
            CreateType(service, other);
            Assert.True(service.SetTypeModules(other, TreeWithDefaults(db: new LogDefaultContainer { Name = "shop-db-main" }), [], null, Admin).Success);

            var refused = service.SetProductType(product.Id, other, Admin);
            Assert.Equal(ProductLogsOutcome.Invalid, refused.Outcome);
            Assert.Contains("'api' lists 'shop-db-main'", Assert.Single(refused.Errors["productType"]));

            var taken = service.SetProductType(product.Id, same, Admin);
            Assert.True(taken.Success, taken.Message + string.Join("; ", taken.Errors?.Select(e => $"{e.Key}: {string.Join(" ", e.Value)}") ?? []));
            Assert.Equal(same, service.GetProduct(product.Id).Value.Model.ProductType);
        }
    }
}
