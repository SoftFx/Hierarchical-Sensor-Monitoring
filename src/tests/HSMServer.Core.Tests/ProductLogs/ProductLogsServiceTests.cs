using HSMDatabase.AccessManager.DatabaseEntities.ProductLogs;
using HSMServer.Core.Cache.UpdateEntities;
using HSMServer.Core.Journal;
using HSMServer.Core.LogSensors;
using HSMServer.Core.Model;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;
using HSMServer.Core.ProductLogs.Vrl;
using HSMServer.Core.TableOfChanges;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Core.Tests.MonitoringCoreTests;
using HSMServer.Core.Tests.MonitoringCoreTests.Fixture;
using Moq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    public sealed class ProductLogsFixture : DatabaseFixture
    {
        protected override string DatabaseFolder => nameof(ProductLogsServiceTests);
    }


    /// <summary>
    /// The log model of products (#2037) over a real cache and a real configuration database: one namespace of product
    /// names and log names, the rename that keeps the old name, the names a deleted product leaves, the folder tenant, the
    /// rule checks and the journal.
    /// </summary>
    public sealed class ProductLogsServiceTests : MonitoringCoreTestsBase<ProductLogsFixture>, IDisposable
    {
        private static readonly InitiatorInfo Admin = InitiatorInfo.AsUser("admin");

        private readonly FailingDatabaseCore _database;
        private readonly Mock<IJournalService> _journal = new();
        private readonly ConcurrentQueue<JournalRecordModel> _records = new();
        private readonly List<ProductLogsService> _services = [];


        public ProductLogsServiceTests(ProductLogsFixture fixture, DatabaseRegisterFixture registerFixture)
            : base(fixture, registerFixture, addTestProduct: false)
        {
            _database = new FailingDatabaseCore(_databaseCoreManager.DatabaseCore, _ => false);
            _journal.Setup(j => j.AddRecord(It.IsAny<JournalRecordModel>())).Callback<JournalRecordModel>(_records.Enqueue);
        }

        public void Dispose()
        {
            foreach (var service in _services)
                service.Dispose();
        }


        // === One namespace of names ===

        [Fact]
        public async Task AddLogName_TheNameOfAnotherProduct_IsRefused()
        {
            var service = CreateService();
            var a = await AddProductAsync();
            var b = await AddProductAsync();

            var result = service.AddLogName(a.Id, b.DisplayName, null, Admin);

            Assert.Equal(ProductLogsOutcome.Conflict, result.Outcome);
            Assert.Contains(b.DisplayName, result.Message);
            Assert.Equal(b.Id, _valuesCache.GetNameHolder(b.DisplayName));
        }

        [Fact]
        public async Task AddLogName_ALogNameOfAnotherProduct_IsRefused()
        {
            var service = CreateService();
            var a = await AddProductAsync();
            var b = await AddProductAsync();
            var legacy = Unique("legacy");

            Assert.True(service.AddLogName(a.Id, legacy, null, Admin).Success);

            var result = service.AddLogName(b.Id, legacy, null, Admin);

            Assert.Equal(ProductLogsOutcome.Conflict, result.Outcome);
            Assert.Equal(a.Id, _valuesCache.GetNameHolder(legacy));
            Assert.DoesNotContain(service.GetProduct(b.Id).Value.Model.Names, n => n.Name == legacy);
        }

        [Fact]
        public async Task AddProduct_WithANameHeldAsALogName_IsRefused()
        {
            var service = CreateService();
            var a = await AddProductAsync();
            var legacy = Unique("legacy");

            Assert.True(service.AddLogName(a.Id, legacy, null, Admin).Success);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _valuesCache.AddProductAsync(legacy, Guid.Empty));

            Assert.Contains("name already in use", error.Message);
            Assert.Null(_valuesCache.GetProductByName(legacy));
        }

        [Fact]
        public async Task Rename_ToALogNameOfAnotherProduct_IsRefused()
        {
            var service = CreateService();
            var a = await AddProductAsync();
            var b = await AddProductAsync();
            var legacy = Unique("legacy");
            var bName = b.DisplayName;

            Assert.True(service.AddLogName(a.Id, legacy, null, Admin).Success);

            var result = await RenameAsync(b, legacy);

            Assert.False(result.IsOk);
            Assert.Equal(bName, b.DisplayName);
            Assert.Equal(a.Id, _valuesCache.GetNameHolder(legacy));
        }

        [Fact]
        public async Task AddLogName_TheOwnName_IsRefused_AndRemovingIt_IsRefused()
        {
            var service = CreateService();
            var a = await AddProductAsync();

            Assert.Equal(ProductLogsOutcome.Invalid, service.AddLogName(a.Id, a.DisplayName, null, Admin).Outcome);
            Assert.Equal(ProductLogsOutcome.Invalid, service.RemoveLogName(a.Id, a.DisplayName, null, Admin).Outcome);
        }

        [Theory]
        [InlineData("")]
        [InlineData(" padded")]
        [InlineData("line\nbreak")]
        public async Task AddLogName_AMalformedName_IsRefused(string name)
        {
            var service = CreateService();
            var a = await AddProductAsync();

            Assert.Equal(ProductLogsOutcome.Invalid, service.AddLogName(a.Id, name, null, Admin).Outcome);
        }

        [Fact]
        public async Task RemoveLogName_ReleasesTheName()
        {
            var service = CreateService();
            var a = await AddProductAsync();
            var legacy = Unique("legacy");

            Assert.True(service.AddLogName(a.Id, legacy, null, Admin).Success);
            Assert.True(service.RemoveLogName(a.Id, legacy, null, Admin).Success);

            Assert.Null(_valuesCache.GetNameHolder(legacy));
            Assert.NotNull(await _valuesCache.AddProductAsync(legacy, Guid.Empty));
        }


        // === A rename of a product with logs in use keeps the old name ===

        // Logs in use: a product type set on the product.
        private async Task<ProductModel> AddProductWithLogsAsync(ProductLogsService service, Guid? folder = null)
        {
            var product = await AddProductAsync(folder);
            var type = Unique("type").ToLowerInvariant();

            CreateType(service, type);
            Assert.True(service.SetProductType(product.Id, type, Admin).Success);

            return product;
        }

        [Fact]
        public async Task Rename_KeepsTheOldName_AsALogNameOfTheProduct()
        {
            var service = CreateService();
            var a = await AddProductWithLogsAsync(service);
            var oldName = a.DisplayName;
            var newName = Unique("renamed");

            Assert.True((await RenameAsync(a, newName)).IsOk);

            var view = service.GetProduct(a.Id).Value;
            var former = Assert.Single(view.Model.Names);

            Assert.Equal(oldName, former.Name);
            Assert.Equal(LogNameOrigin.FormerName, former.Origin);
            Assert.Equal(LogTenant.Default, former.Tenant);
            Assert.Equal(a.Id, _valuesCache.GetNameHolder(oldName));
            Assert.Equal(a.Id, _valuesCache.GetNameHolder(newName));

            // Stored, so it survives a restart.
            var row = Assert.Single(_databaseCoreManager.DatabaseCore.GetAllProductLogs().Rows, r => r.ProductId == a.Id);
            Assert.Equal(newName, row.LastSeenOwnName);
            Assert.Contains(row.Names, n => n.Name == oldName);

            // And no other product takes the old name.
            await Assert.ThrowsAsync<InvalidOperationException>(() => _valuesCache.AddProductAsync(oldName, Guid.Empty));
            Assert.Contains(_records, r => r.Kind == JournalKinds.ProductLogs && r.NewValue.Contains(oldName));
        }

        [Fact]
        public async Task Rename_BackToTheOwnFormerName_IsAllowed()
        {
            var service = CreateService();
            var a = await AddProductWithLogsAsync(service);
            var first = a.DisplayName;
            var second = Unique("renamed");

            Assert.True((await RenameAsync(a, second)).IsOk);
            Assert.True((await RenameAsync(a, first)).IsOk);

            Assert.Equal(first, a.DisplayName);

            var names = service.GetProduct(a.Id).Value.Model.Names.Select(n => n.Name).ToList();
            Assert.Equal([second], names);
            Assert.Equal(a.Id, _valuesCache.GetNameHolder(first));
            Assert.Equal(a.Id, _valuesCache.GetNameHolder(second));
        }

        [Fact]
        public async Task Load_ARenameMadeWhileTheModelDidNotRun_KeepsTheOldName()
        {
            var a = await AddProductAsync();
            var oldName = Unique("before-downgrade");

            // The row as the previous run left it; the product has been renamed since (on a server without the model).
            _databaseCoreManager.DatabaseCore.PutProductLogs(new ProductLogsEntity { ProductId = a.Id, LastSeenOwnName = oldName, ProductType = "gateway" });

            var service = CreateService();

            var entry = Assert.Single(service.GetProduct(a.Id).Value.Model.Names);
            Assert.Equal(oldName, entry.Name);
            Assert.Equal(LogNameOrigin.FormerName, entry.Origin);
            Assert.Equal(a.Id, _valuesCache.GetNameHolder(oldName));
        }

        [Fact]
        public async Task Load_ARenameMadeWhileTheModelDidNotRun_OfAProductWithoutLogs_KeepsNothing()
        {
            var a = await AddProductAsync();
            var oldName = Unique("before-downgrade");

            _databaseCoreManager.DatabaseCore.PutProductLogs(new ProductLogsEntity { ProductId = a.Id, LastSeenOwnName = oldName, ProductType = null });

            var service = CreateService();

            Assert.Empty(service.GetProduct(a.Id).Value.Model.Names);
            Assert.Null(_valuesCache.GetNameHolder(oldName));
        }

        [Fact]
        public async Task RenameThenDelete_OfAProductWithoutLogs_FreesBothNames_AndLocksNoTenant()
        {
            var service = CreateService();
            var folder = Guid.NewGuid();
            var a = await AddProductAsync(folder);
            var oldName = a.DisplayName;
            var newName = Unique("renamed");

            Assert.True((await RenameAsync(a, newName)).IsOk);

            Assert.Empty(service.GetProduct(a.Id).Value.Model.Names);
            Assert.Null(_valuesCache.GetNameHolder(oldName));
            Assert.True(service.SetFolderTenant(folder, new LogTenant(3, 4), Admin).Success);

            await RemoveAsync(a);

            Assert.Null(_valuesCache.GetNameHolder(oldName));
            Assert.Null(_valuesCache.GetNameHolder(newName));
            Assert.Empty(service.GetLogNames(orphanedOnly: true));
            Assert.NotNull(await _valuesCache.AddProductAsync(oldName, Guid.Empty));
            Assert.NotNull(await _valuesCache.AddProductAsync(newName, Guid.Empty));
        }

        [Fact]
        public async Task RenameThenDelete_OfAProductWhoseLogsWereTakenOff_FreesBothNames()
        {
            var service = CreateService();
            var a = await AddProductWithLogsAsync(service);
            var oldName = a.DisplayName;
            var newName = Unique("renamed");

            Assert.True(service.SetProductType(a.Id, null, Admin).Success);
            Assert.True((await RenameAsync(a, newName)).IsOk);

            Assert.Empty(service.GetProduct(a.Id).Value.Model.Names);
            Assert.Null(_valuesCache.GetNameHolder(oldName));

            await RemoveAsync(a);

            Assert.Null(_valuesCache.GetNameHolder(newName));
            Assert.NotNull(await _valuesCache.AddProductAsync(oldName, Guid.Empty));
            Assert.NotNull(await _valuesCache.AddProductAsync(newName, Guid.Empty));
        }

        [Fact]
        public async Task RenameThenDelete_OfAProductWithLogs_KeepsBothNamesReserved()
        {
            var service = CreateService();
            var a = await AddProductWithLogsAsync(service);
            var oldName = a.DisplayName;
            var newName = Unique("renamed");

            Assert.True((await RenameAsync(a, newName)).IsOk);
            await RemoveAsync(a);

            var orphaned = service.GetLogNames(orphanedOnly: true);
            Assert.Contains(orphaned, n => n.Name == oldName && n.Orphaned);
            Assert.Contains(orphaned, n => n.Name == newName && n.Orphaned);

            await Assert.ThrowsAsync<InvalidOperationException>(() => _valuesCache.AddProductAsync(oldName, Guid.Empty));
            await Assert.ThrowsAsync<InvalidOperationException>(() => _valuesCache.AddProductAsync(newName, Guid.Empty));
        }


        // === The race between a product name and a log name ===

        [Fact]
        public async Task AProductCreateAndALogNameClaimOfOneName_ExactlyOneWins()
        {
            var service = CreateService();
            var owner = await AddProductAsync();

            for (var i = 0; i < 100; i++)
            {
                var name = Unique("race");
                using var start = new ManualResetEventSlim();

                var create = Task.Run(async () =>
                {
                    start.Wait();
                    try
                    {
                        return await _valuesCache.AddProductAsync(name, Guid.Empty);
                    }
                    catch (InvalidOperationException)
                    {
                        return null;
                    }
                });

                var claim = Task.Run(() =>
                {
                    start.Wait();
                    return service.AddLogName(owner.Id, name, null, Admin);
                });

                start.Set();

                var created = await create;
                var claimed = await claim;

                Assert.True(created is not null ^ claimed.Success,$"iteration {i}: product {(created is null ? "refused" : "created")}, claim {claimed.Outcome}");
                Assert.Equal(created?.Id ?? owner.Id, _valuesCache.GetNameHolder(name));
            }
        }


        // === A deleted product's names stay reserved ===

        [Fact]
        public async Task Delete_AProductWithLogs_LeavesItsNamesReserved_UntilReleased()
        {
            var service = CreateService();
            var a = await AddProductAsync();
            var name = a.DisplayName;
            var legacy = Unique("legacy");

            Assert.True(service.AddLogName(a.Id, legacy, null, Admin).Success);
            await RemoveAsync(a);

            var orphaned = service.GetLogNames(orphanedOnly: true);
            Assert.Contains(orphaned, n => n.Name == name && n.Orphaned);
            Assert.Contains(orphaned, n => n.Name == legacy && n.Orphaned);

            await Assert.ThrowsAsync<InvalidOperationException>(() => _valuesCache.AddProductAsync(name, Guid.Empty));
            Assert.Equal(ProductLogsOutcome.Conflict, service.AddLogName((await AddProductAsync()).Id, legacy, null, Admin).Outcome);

            var released = service.ReleaseOrphanedNames(a.Id, Admin);

            Assert.True(released.Success);
            Assert.Null(_valuesCache.GetNameHolder(name));
            Assert.NotNull(await _valuesCache.AddProductAsync(name, Guid.Empty));
        }

        [Fact]
        public async Task Delete_AProductWithoutLogs_FreesItsName()
        {
            var service = CreateService();
            var a = await AddProductAsync();
            var name = a.DisplayName;

            await RemoveAsync(a);

            Assert.Null(_valuesCache.GetNameHolder(name));
            Assert.Empty(service.GetLogNames(orphanedOnly: true));
        }


        // === Folder tenant ===

        [Fact]
        public async Task FolderTenant_CannotChange_OnceAProductOfTheFolderHasLogs()
        {
            var service = CreateService();
            var folder = Guid.NewGuid();
            var a = await AddProductAsync(folder);

            Assert.True(service.SetFolderTenant(folder, new LogTenant(1, 2), Admin).Success);
            Assert.Equal(new LogTenant(1, 2), service.GetProduct(a.Id).Value.Tenant);

            CreateType(service, "gateway");
            Assert.True(service.SetProductType(a.Id, "gateway", Admin).Success);

            var refused = service.SetFolderTenant(folder, LogTenant.Default, Admin);

            Assert.Equal(ProductLogsOutcome.Conflict, refused.Outcome);
            Assert.Equal(new LogTenant(1, 2), service.GetFolderTenant(folder));
        }

        [Fact]
        public async Task FolderMove_OfAProductWithLogs_KeepsTheOldTenant()
        {
            var service = CreateService();
            var other = Guid.NewGuid();
            var a = await AddProductAsync();

            Assert.True(service.SetFolderTenant(other, new LogTenant(5, 0), Admin).Success);
            CreateType(service, "backend");
            Assert.True(service.SetProductType(a.Id, "backend", Admin).Success);

            var moved = await _valuesCache.UpdateProductAsync(new ProductUpdate { Id = a.Id, FolderId = other, Initiator = Admin }, default);
            Assert.True(moved.IsOk, moved.Error);

            var view = service.GetProduct(a.Id).Value;
            Assert.Equal(new LogTenant(5, 0), view.Tenant);
            Assert.Contains(view.Model.Names, n => n.Name == a.DisplayName && n.Tenant == LogTenant.Default && n.Origin == LogNameOrigin.FormerTenant);
        }


        // === Types, sources and rules ===

        [Fact]
        public async Task SetTypeRules_ARuleThatSetsAStampedField_IsRefused_AndThePreviousRulesStay()
        {
            var service = CreateService();
            var type = CreateType(service, "gateway");

            var good = new LogTypeRules { ParsingRules = [Rule(new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "component", Value = "api" })] };
            Assert.True(service.SetTypeRules("gateway", good, null, Admin).Success);
            var revision = service.GetProductType("gateway").Value.Revision;

            foreach (var stamped in new[] { "product", "product_type", "host", "module", "kind" })
            {
                var bad = new LogTypeRules { ParsingRules = [Rule(new LogRuleStep { Kind = LogRuleStepKind.Set, Field = stamped, Value = "evil" })] };
                var result = service.SetTypeRules("gateway", bad, null, Admin);

                Assert.Equal(ProductLogsOutcome.Invalid, result.Outcome);
                Assert.Contains("parsingRules[0].steps[0].field", result.Errors.Keys);
            }

            var regexGroup = new LogTypeRules
            {
                ParsingRules = [Rule(new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Regex, Pattern = "^(?P<product>\\w+) (?P<level>\\w+)" })],
            };
            Assert.Contains("parsingRules[0].steps[0].pattern", service.SetTypeRules("gateway", regexGroup, null, Admin).Errors.Keys);

            var rename = new LogTypeRules { ParsingRules = [Rule(new LogRuleStep { Kind = LogRuleStepKind.Rename, Source = "svc", Field = "module" })] };
            Assert.Contains("parsingRules[0].steps[0].field", service.SetTypeRules("gateway", rename, null, Admin).Errors.Keys);

            var after = service.GetProductType("gateway").Value;
            Assert.Equal(revision, after.Revision);
            Assert.Equal("component", Assert.Single(Assert.Single(after.ParsingRules).Steps).Field);
        }

        [Fact]
        public async Task TheRuleSetOfAProduct_HoldsTheMaskingOfAllTypes_AndOnlyItsOwnType()
        {
            var service = CreateService();
            var a = await AddProductAsync();
            var untyped = await AddProductAsync();

            CreateType(service, "gateway");
            CreateType(service, "backend");
            Assert.True(service.SetProductType(a.Id, "gateway", Admin).Success);
            Assert.True(service.SetGlobalMasking([new LogMaskingRule { Kind = LogMaskingKind.FixTags, Tags = [554] }], Admin).Success);

            var rules = service.GetRuleSet(a.Id).Value;

            Assert.Equal("gateway", Assert.Single(rules.Types).Name);
            Assert.Single(rules.GlobalMasking);

            Assert.Empty(service.GetRuleSet(untyped.Id).Value.Types);
            Assert.Single(service.GetRuleSet(untyped.Id).Value.GlobalMasking);
            Assert.Equal(ProductLogsOutcome.NotFound, service.GetRuleSet(Guid.NewGuid()).Outcome);
        }

        [Fact]
        public async Task TheRuleSetOfAProduct_IsNotGiven_WhileARowItComesFromCannotBeRead()
        {
            var a = await AddProductAsync();
            var typeName = "gone-" + Guid.NewGuid().ToString("N")[..8];

            var first = CreateService();
            CreateType(first, typeName);
            Assert.True(first.SetProductType(a.Id, typeName, Admin).Success);
            first.Dispose();
            _services.Remove(first);

            // The type's row is lost: a host configuration without its masking rules is not generated.
            _databaseCoreManager.DatabaseCore.RemoveLogProductType(typeName);
            var second = CreateService();
            Assert.Equal(ProductLogsOutcome.Conflict, second.GetRuleSet(a.Id).Outcome);
            second.Dispose();
            _services.Remove(second);

            // The masking rules of all types cannot be read: no product gets its rules.
            var untyped = await AddProductAsync();
            _database.ShouldFailProductLogsOp = op => op == nameof(FailingDatabaseCore.GetLogSettings);

            Assert.Equal(ProductLogsOutcome.Conflict, CreateService().GetRuleSet(untyped.Id).Outcome);
        }

        // === A row that failed to read or parse is never replaced or deleted ===

        [Fact]
        public void UnreadableMaskingRulesOfAllTypes_AreNotOverwritten_AndTheConflictNamesTheRow()
        {
            var stored = new LogMaskingRule { Kind = LogMaskingKind.JsonKeys, Keys = ["password"] };
            Assert.True(CreateService().SetGlobalMasking([stored], Admin).Success);
            var before = JsonSerializer.Serialize(_databaseCoreManager.DatabaseCore.GetLogSettings());

            _database.ShouldFailProductLogsOp = op => op == nameof(FailingDatabaseCore.GetLogSettings);
            var service = CreateService();
            _database.ShouldFailProductLogsOp = null;

            Assert.Contains("LogSettings_", service.UnreadableRows);

            var result = service.SetGlobalMasking([new LogMaskingRule { Kind = LogMaskingKind.JsonKeys, Keys = ["secret"] }], Admin);

            Assert.Equal(ProductLogsOutcome.Conflict, result.Outcome);
            Assert.Contains("LogSettings_", result.Message);
            Assert.Equal(before, JsonSerializer.Serialize(_databaseCoreManager.DatabaseCore.GetLogSettings()));
        }

        [Fact]
        public void AFolderTenantThatDoesNotParse_IsUnreadable_AndIsNeitherReplacedNorRemoved()
        {
            var folder = Guid.NewGuid();
            var key = "FolderLogTenant_" + folder;
            _databaseCoreManager.DatabaseCore.PutFolderLogTenant(new FolderLogTenantEntity { FolderId = folder, Tenant = "not a tenant" });

            var service = CreateService();

            Assert.Contains(key, service.UnreadableRows);
            Assert.True(service.IsRowUnreadable(key));

            foreach (var tenant in new LogTenant?[] { new LogTenant(3, 7), null })
            {
                var result = service.SetFolderTenant(folder, tenant, Admin);

                Assert.Equal(ProductLogsOutcome.Conflict, result.Outcome);
                Assert.Contains(key, result.Message);
            }

            Assert.Equal("not a tenant", Assert.Single(_databaseCoreManager.DatabaseCore.GetAllFolderLogTenants().Rows, r => r.FolderId == folder).Tenant);
            Assert.Empty(_records);
        }

        [Fact]
        public void AnUnreadableFolderTenant_IsNotReplaced()
        {
            var folder = Guid.NewGuid();
            var key = "FolderLogTenant_" + folder;
            Assert.True(CreateService().SetFolderTenant(folder, new LogTenant(3, 7), Admin).Success);
            _database.UnreadableProductLogsKeys.Add(key);

            var service = CreateService();
            var result = service.SetFolderTenant(folder, new LogTenant(4, 4), Admin);

            Assert.Equal(ProductLogsOutcome.Conflict, result.Outcome);
            Assert.Contains(key, result.Message);
            Assert.Equal("3:7", Assert.Single(_databaseCoreManager.DatabaseCore.GetAllFolderLogTenants().Rows, r => r.FolderId == folder).Tenant);
        }

        [Fact]
        public void AnUnreadableProductType_IsNeitherReplacedNorRemoved_AndReadsAsUnreadable()
        {
            var name = "broken-" + Guid.NewGuid().ToString("N")[..8];
            var key = "LogProductType_" + name;
            CreateType(CreateService(), name);
            _database.UnreadableProductLogsKeys.Add(key);

            var service = CreateService();

            var outcomes = new[]
            {
                service.GetProductType(name),
                service.CreateType(name, null, Admin),
                service.UpdateTypeDescription(name, "changed", Admin),
                service.SetTypeSources(name, [], Admin),
                service.SetTypeRules(name, new LogTypeRules(), null, Admin),
                service.DeleteType(name, Admin),
            };

            Assert.All(outcomes, result =>
            {
                Assert.Equal(ProductLogsOutcome.Conflict, result.Outcome);
                Assert.Contains(key, result.Message);
            });
            Assert.Contains(_databaseCoreManager.DatabaseCore.GetAllLogProductTypes().Rows, r => r.Name == name);
        }

        [Fact]
        public async Task AnUnreadableProductRow_IsNotReplaced_AndTheViewNamesIt()
        {
            var a = await AddProductAsync();
            var key = "ProductLogs_" + a.Id;
            Assert.True(CreateService().AddLogName(a.Id, Unique("legacy"), null, Admin).Success);
            var before = JsonSerializer.Serialize(_databaseCoreManager.DatabaseCore.GetAllProductLogs().Rows.Single(r => r.ProductId == a.Id));
            _database.UnreadableProductLogsKeys.Add(key);

            var service = CreateService();

            Assert.Contains(key, service.GetProduct(a.Id).Value.UnreadableRows);

            var result = service.AddLogName(a.Id, Unique("other"), null, Admin);

            Assert.Equal(ProductLogsOutcome.Conflict, result.Outcome);
            Assert.Contains(key, result.Message);
            Assert.Equal(before, JsonSerializer.Serialize(_databaseCoreManager.DatabaseCore.GetAllProductLogs().Rows.Single(r => r.ProductId == a.Id)));
        }

        [Fact]
        public void SetTypeRules_AStaleRevision_IsAConflict()
        {
            var service = CreateService();
            CreateType(service, "gateway");

            var rules = new LogTypeRules { ClassRoutes = [new LogClassRoute("*", "audit", "long")] };

            Assert.Equal(ProductLogsOutcome.Conflict, service.SetTypeRules("gateway", rules, expectedRevision: 99, Admin).Outcome);
            Assert.True(service.SetTypeRules("gateway", rules, expectedRevision: 1, Admin).Success);
        }

        // === The budget of what one host runs: the masking of all types and one product type ===

        private static LogMaskingRule[] RegexMasking(int count, string pattern) =>
            [.. Enumerable.Range(0, count).Select(i => new LogMaskingRule { Kind = LogMaskingKind.Regex, Pattern = pattern + "|q" + i, Replacement = "x" })];

        [Fact]
        public void SetTypeRules_MoreRegularExpressionsThanAHostMayRun_AreRefused()
        {
            var service = CreateService();
            CreateType(service, "gateway");

            Assert.True(service.SetGlobalMasking(RegexMasking(10, "a"), Admin).Success);

            var many = new LogTypeRules { MaskingRules = RegexMasking(ProductLogsValidator.MaxHostRegexes - 9, "b") };
            var result = service.SetTypeRules("gateway", many, null, Admin);

            Assert.Equal(ProductLogsOutcome.Invalid, result.Outcome);
            Assert.Contains("rules", result.Errors.Keys);
            Assert.Empty(service.GetProductType("gateway").Value.MaskingRules);

            Assert.True(service.SetTypeRules("gateway", many with { MaskingRules = RegexMasking(ProductLogsValidator.MaxHostRegexes - 10, "b") }, null, Admin).Success);
        }

        [Fact]
        public void SetGlobalMasking_ThatPutsAHostOfAnyTypeOverTheBudget_IsRefused()
        {
            var service = CreateService();
            CreateType(service, "gateway");
            CreateType(service, "backend");

            Assert.True(service.SetTypeRules("backend", new LogTypeRules { MaskingRules = RegexMasking(40, "b") }, null, Admin).Success);

            var result = service.SetGlobalMasking(RegexMasking(ProductLogsValidator.MaxHostRegexes - 39, "a"), Admin);

            Assert.Equal(ProductLogsOutcome.Invalid, result.Outcome);
            Assert.Contains("backend", string.Join(" ", result.Errors["maskingRules"]));
            Assert.Empty(service.GetGlobalMasking().Rules);
        }

        [Fact]
        public void SetTypeRules_MorePatternTextThanAHostMayRun_IsRefused()
        {
            var service = CreateService();
            CreateType(service, "gateway");

            var count = ProductLogsValidator.MaxHostPatternCharacters / ProductLogsValidator.MaxPatternLength + 1;
            var result = service.SetTypeRules("gateway", new LogTypeRules { MaskingRules = RegexMasking(count, new string('a', ProductLogsValidator.MaxPatternLength - 10)) }, null, Admin);

            Assert.Equal(ProductLogsOutcome.Invalid, result.Outcome);
            Assert.Contains("rules", result.Errors.Keys);
        }

        [Fact]
        public void SetTypeRules_MoreUnicodeClassCopiesThanAHostMayRun_AreRefused()
        {
            var service = CreateService();
            CreateType(service, "gateway");

            var count = ProductLogsValidator.MaxHostUnicodeWeight / LogRegexBudget.MaxUnicodeClassRepetition + 1;
            var result = service.SetTypeRules("gateway", new LogTypeRules { MaskingRules = RegexMasking(count, @"\w{16}") }, null, Admin);

            Assert.Equal(ProductLogsOutcome.Invalid, result.Outcome);
            Assert.Contains("rules", result.Errors.Keys);
        }

        private static LogTypeRules LookupOf(int length) => new()
        {
            ParsingRules =
            [
                Rule(new LogRuleStep
                {
                    Kind = LogRuleStepKind.Set, Field = "looked", Source = "message",
                    Table = Enumerable.Range(0, ProductLogsValidator.MaxTableEntries).ToDictionary(i => "k" + i, i => new string('v', length)),
                }),
            ],
        };

        [Fact]
        public void SetTypeRules_ThatMakeTheHostRulesLargerThanTheCap_AreRefused()
        {
            var service = CreateService();
            CreateType(service, "gateway");

            var result = service.SetTypeRules("gateway", LookupOf(300), null, Admin);

            Assert.Equal(ProductLogsOutcome.Invalid, result.Outcome);
            Assert.Contains("rules", result.Errors.Keys);
            Assert.Empty(service.GetProductType("gateway").Value.ParsingRules);
        }

        [Fact]
        public void SetGlobalMasking_ThatMakesTheHostRulesOfATypeLargerThanTheCap_IsRefused()
        {
            var service = CreateService();
            CreateType(service, "gateway");

            // A lookup that brings the type 4 KiB short of the cap, and one JSON-key rule well within the regex budget
            // that weighs more than those 4 KiB.
            static int SizeOf(int length) => Encoding.UTF8.GetByteCount(LogVrlGenerator.ToTransforms(LogVrlGenerator.All(
                new LogRuleSet([], [new LogProductType { Name = "gateway", ParsingRules = LookupOf(length).ParsingRules }]), "in")).ToJsonString());

            var perCharacter = SizeOf(151) - SizeOf(150);
            var length = 150 + (ProductLogsValidator.MaxHostRulesBytes - 4096 - SizeOf(150)) / perCharacter;

            Assert.True(service.SetTypeRules("gateway", LookupOf(length), null, Admin).Success);

            var masking = new List<LogMaskingRule>
            {
                new() { Kind = LogMaskingKind.JsonKeys, Keys = [.. Enumerable.Range(0, ProductLogsValidator.MaxListItems).Select(k => $"key{k}" + new string('k', 12))] },
            };

            var result = service.SetGlobalMasking(masking, Admin);

            Assert.Equal(ProductLogsOutcome.Invalid, result.Outcome);
            Assert.Contains("gateway", string.Join(" ", result.Errors["maskingRules"]));
            Assert.Contains("KiB", string.Join(" ", result.Errors["maskingRules"]));
            Assert.Empty(service.GetGlobalMasking().Rules);
        }

        [Fact]
        public void SetTypeRules_ThatTheDatabaseRefuses_ChangeNothing()
        {
            var service = CreateService();
            CreateType(service, "gateway");

            _database.ShouldFailProductLogsOp = op => op == nameof(FailingDatabaseCore.PutLogProductType);

            var result = service.SetTypeRules("gateway", new LogTypeRules { DefaultClass = "long" }, null, Admin);

            Assert.Equal(ProductLogsOutcome.Conflict, result.Outcome);
            Assert.Null(service.GetProductType("gateway").Value.DefaultClass);
        }

        [Fact]
        public async Task Sources_AWindowsChannelInTwoSourcesInEffect_IsRefused()
        {
            var service = CreateService();
            var a = await AddProductAsync();
            CreateType(service, "gateway");

            Assert.True(service.SetTypeSources("gateway", [EventLog("type-events", "Application", "System")], Admin).Success);
            Assert.True(service.SetProductType(a.Id, "gateway", Admin).Success);

            var own = service.SetProductSources(a.Id, [EventLog(null, "application")], [], Admin);
            Assert.Equal(ProductLogsOutcome.Invalid, own.Outcome);

            // Switching the type's source off for the product frees the channel.
            Assert.True(service.SetProductSources(a.Id, [EventLog(null, "Application")], ["type-events"], Admin).Success);

            var view = service.GetProduct(a.Id).Value;
            Assert.DoesNotContain(view.EffectiveSources, s => s.Source.Id == "type-events");
            Assert.Contains(view.EffectiveSources, s => s.Source.Id == LogSource.ConventionRootId && s.Implicit);
        }

        [Fact]
        public async Task Sources_AFolderSource_NeedsAnAbsolutePathMasksAndNames()
        {
            var service = CreateService();
            var a = await AddProductAsync();

            var result = service.SetProductSources(a.Id, [new LogSource { Kind = LogSourceKind.Folder, Path = "relative\\logs" }], [], Admin);

            Assert.Equal(ProductLogsOutcome.Invalid, result.Outcome);
            Assert.Contains("sources[0].path", result.Errors.Keys);
            Assert.Contains("sources[0].include", result.Errors.Keys);
            Assert.Contains("sources[0].module", result.Errors.Keys);

            var ok = service.SetProductSources(a.Id,
                [new LogSource { Kind = LogSourceKind.Folder, Path = "C:\\HSM\\Logs", Include = ["*.log", "Archives/*.txt"], Module = "hsm", LogKind = "server" }], [], Admin);

            Assert.True(ok.Success);
            Assert.False(Assert.Single(ok.Value.Model.Sources).DeleteUploaded);

            Assert.Contains(service.GetProduct(a.Id).Value.EffectiveSources, s => s.Source.Path == "C:\\HSM\\Logs");
        }

        // #2102: a source id is the host's Vector source id and its read positions; a PUT from a file without ids must
        // not give every source a new one (each would read its journal or folder again from the start).
        [Fact]
        public async Task SetProductSources_TheSameSourcesWithoutIds_KeepTheirIds()
        {
            var service = CreateService();
            var a = await AddProductAsync();
            LogSource[] sources =
            [
                new() { Kind = LogSourceKind.Journal, Module = "web", LogKind = "nginx", Units = ["nginx.service"] },
                new() { Kind = LogSourceKind.Folder, Path = "/var/log", Include = ["syslog"], Module = "system", LogKind = "syslog" },
            ];

            var first = service.SetProductSources(a.Id, sources, [], Admin);
            Assert.True(first.Success, first.Message);
            var ids = first.Value.Model.Sources.Select(s => s.Id).ToList();

            var again = service.SetProductSources(a.Id, [.. sources.Reverse()], [], Admin);
            Assert.True(again.Success, again.Message);

            Assert.Equal(ids.AsEnumerable().Reverse(), again.Value.Model.Sources.Select(s => s.Id));
        }

        [Fact]
        public async Task SetTypeSources_TheSameSourcesWithoutIds_KeepTheirIds_SoAProductStillSwitchesThemOff()
        {
            var service = CreateService();
            var a = await AddProductAsync();
            CreateType(service, "gateway");
            LogSource[] sources = [EventLog(null, "Application", "System")];

            var first = service.SetTypeSources("gateway", sources, Admin);
            Assert.True(first.Success, first.Message);
            var id = Assert.Single(first.Value.Sources).Id;
            Assert.True(service.SetProductType(a.Id, "gateway", Admin).Success);
            Assert.True(service.SetProductSources(a.Id, [], [id], Admin).Success);

            var again = service.SetTypeSources("gateway", sources, Admin);

            Assert.True(again.Success, again.Message);
            Assert.Equal(id, Assert.Single(again.Value.Sources).Id);
            Assert.DoesNotContain(service.GetProduct(a.Id).Value.EffectiveSources, s => s.Source.Kind == LogSourceKind.WindowsEventLog);
        }

        // The agents keep the read positions of a type source the product switched off (#2102): the host input names it.
        [Fact]
        public async Task GetHostInput_NamesTheTypeSourcesTheProductSwitchedOff()
        {
            var service = CreateService();
            var a = await AddProductAsync();
            CreateType(service, "gateway");

            var set = service.SetTypeSources("gateway", [EventLog("app-events", "Application"), EventLog("sys-events", "System")], Admin);
            Assert.True(set.Success, set.Message);
            Assert.True(service.SetProductType(a.Id, "gateway", Admin).Success);
            Assert.True(service.SetProductSources(a.Id, [], ["sys-events"], Admin).Success);

            var input = service.GetHostInput(a.Id);

            Assert.True(input.Success, input.Message);
            Assert.Equal(["sys-events"], input.Value.SwitchedOffSourceIds);
            Assert.DoesNotContain(input.Value.Sources, s => s.Source.Id == "sys-events");
        }

        [Fact]
        public async Task DeleteType_InUse_IsRefused()
        {
            var service = CreateService();
            var a = await AddProductAsync();
            CreateType(service, "gateway");
            Assert.True(service.SetProductType(a.Id, "gateway", Admin).Success);

            Assert.Equal(ProductLogsOutcome.Conflict, service.DeleteType("gateway", Admin).Outcome);
            Assert.True(service.SetProductType(a.Id, null, Admin).Success);
            Assert.True(service.DeleteType("gateway", Admin).Success);
        }

        [Fact]
        public async Task DeleteType_OfDeletedProductsOnly_IsAllowed_AndTheirNamesStayReserved()
        {
            var service = CreateService();
            var a = await AddProductAsync();
            var name = a.DisplayName;
            CreateType(service, "gateway");
            Assert.True(service.SetProductType(a.Id, "gateway", Admin).Success);

            await RemoveAsync(a);

            Assert.True(service.DeleteType("gateway", Admin).Success);
            Assert.Contains(service.GetLogNames(orphanedOnly: true), n => n.Name == name && n.Orphaned);
        }

        [Fact]
        public async Task Changes_AreJournaled_AsProductLogs_AndTheProductRowIsUntouched()
        {
            var service = CreateService();
            var a = await AddProductAsync();
            var productRow = JsonSerializer.Serialize(_databaseCoreManager.DatabaseCore.GetProduct(a.Id.ToString()));

            CreateType(service, "gateway");
            Assert.True(service.SetProductType(a.Id, "gateway", Admin).Success);
            Assert.True(service.AddLogName(a.Id, Unique("legacy"), new LogTenant(0, 1), Admin).Success);
            Assert.True(service.SetGlobalMasking([new LogMaskingRule { Kind = LogMaskingKind.FixTags, Tags = [554, 925] }], Admin).Success);

            Assert.All(_records, r => Assert.Equal(JournalKinds.ProductLogs, r.Kind));
            Assert.Contains(_records, r => r.PropertyName == "Product type" && r.NewValue == "gateway" && r.ProductId == a.Id.ToString());
            Assert.Contains(_records, r => r.PropertyName == "Log name" && r.NewValue.Contains("tenant 0:1"));
            Assert.Contains(_records, r => r.PropertyName == "Masking rules of all types");
            Assert.All(_records, r => Assert.Equal(Admin.ToString(), r.Initiator));

            // The model is stored in rows of its own: the product's row (which a previous server version rewrites) is as it was.
            Assert.Equal(productRow, JsonSerializer.Serialize(_databaseCoreManager.DatabaseCore.GetProduct(a.Id.ToString())));
        }

        [Fact]
        public async Task AStoreName_EqualToAProduct_IsAttachedByItself_TheRestAreListed()
        {
            var service = CreateService();
            var a = await AddProductAsync();
            var unknown = Unique("windows-events");
            var store = new FakeStore(new LogTenant(0, 1), (a.DisplayName, 10), (unknown, 3));

            var states = await service.AttachStoreNamesAsync(store, TimeSpan.FromDays(1), default);

            var mine = Assert.Single(states, s => s.Name == a.DisplayName);
            Assert.Equal(a.Id, mine.ProductId);
            Assert.True(mine.AttachedNow);
            Assert.Null(Assert.Single(states, s => s.Name == unknown).ProductId);

            Assert.Contains(service.GetProduct(a.Id).Value.Model.Names, n => n.Name == a.DisplayName && n.Tenant == new LogTenant(0, 1) && n.Origin == LogNameOrigin.Store);

            // A second pass attaches nothing new.
            Assert.DoesNotContain(await service.AttachStoreNamesAsync(store, TimeSpan.FromDays(1), default), s => s.AttachedNow);
        }


        // === The names a reader reads through the read gate (#2039) ===

        [Fact]
        public async Task GetReadableNames_GivesTheOwnName_InTheProductsTenant_AlsoWithoutLogsInUse()
        {
            var service = CreateService();
            var folder = Guid.NewGuid();
            var a = await AddProductAsync(folder);

            Assert.True(service.SetFolderTenant(folder, new LogTenant(3, 4), Admin).Success);

            var names = service.GetReadableNames([a.Id]);

            Assert.Equal([new LogTenant(3, 4)], names.Keys);
            Assert.Equal([a.DisplayName], names[new LogTenant(3, 4)]);
        }

        [Fact]
        public async Task GetReadableNames_GivesEveryNameInItsTenant_EachOnce_Ordered_AcrossProducts()
        {
            var service = CreateService();
            var a = await AddProductAsync();
            var b = await AddProductAsync();
            var legacy = Unique("zz-legacy");
            var seven = Unique("aa-seven");

            Assert.True(service.AddLogName(a.Id, legacy, null, Admin).Success);
            Assert.True(service.AddLogName(a.Id, seven, new LogTenant(7, 0), Admin).Success);
            Assert.True(service.AddLogName(b.Id, a.DisplayName + "-b", null, Admin).Success);

            var names = service.GetReadableNames([a.Id, b.Id, a.Id]);

            Assert.Equal([.. new[] { a.DisplayName, legacy, b.DisplayName, a.DisplayName + "-b" }.Order(StringComparer.Ordinal)], names[LogTenant.Default]);
            Assert.Equal([seven], names[new LogTenant(7, 0)]);
        }

        [Fact]
        public async Task GetReadableNames_GivesNothing_ForUnknownIds_AndDeletedProducts()
        {
            var service = CreateService();
            var a = await AddProductWithLogsAsync(service);
            var legacy = Unique("legacy");

            Assert.True(service.AddLogName(a.Id, legacy, null, Admin).Success);

            await RemoveAsync(a);

            // The deleted product's names are orphaned: for administrators, never in a reader's filter.
            Assert.Contains(service.GetLogNames(orphanedOnly: true), n => n.Name == legacy);
            Assert.Empty(service.GetReadableNames([a.Id, Guid.NewGuid()]));
        }

        [Fact]
        public async Task GetReadableNames_OfAProductWithAnUnreadableRow_IsItsOwnNameOnly()
        {
            var a = await AddProductAsync();
            var legacy = Unique("legacy");

            Assert.True(CreateService().AddLogName(a.Id, legacy, null, Admin).Success);
            _database.UnreadableProductLogsKeys.Add("ProductLogs_" + a.Id);

            var names = CreateService().GetReadableNames([a.Id]);

            Assert.Equal([a.DisplayName], Assert.Single(names).Value);
        }

        [Fact]
        public async Task GetReadableNames_AfterARename_KeepsTheOldName()
        {
            var service = CreateService();
            var a = await AddProductWithLogsAsync(service);
            var oldName = a.DisplayName;
            var newName = Unique("renamed");

            Assert.True((await RenameAsync(a, newName)).IsOk);

            Assert.Equal([.. new[] { oldName, newName }.Order(StringComparer.Ordinal)], service.GetReadableNames([a.Id])[LogTenant.Default]);
        }

        // === Log-based sensors of a type (#2041) ===

        private static LogSensorDefinition CountSensor(string name, string id = null) =>
            new() { Id = id, Name = name, Filter = "level:error", Stat = LogSensorStat.Count, PeriodMinutes = 5, WindowMinutes = 5 };

        [Fact]
        public async Task TypeSensors_AreSavedInTheirOwnRow_Journaled_AndChangeNoHostConfiguration()
        {
            var service = CreateService();
            var name = Unique("sensors").Replace('_', '-')[..24];
            CreateType(service, name);
            var product = await AddProductAsync();
            Assert.True(service.SetProductType(product.Id, name, Admin).Success);

            using var hosts = new HSMServer.Core.ProductLogs.Host.HostLogConfigurationService(service, _valuesCache, HostConfigurationComposerTests.Store(),
                HostConfigurationComposerTests.Secrets());
            var version = hosts.Get(product.Id, HSMServer.Core.ProductLogs.Host.HostPlatform.Linux).Version;
            var typeRevision = service.GetProductType(name).Value.Revision;
            var rulesChanged = 0;
            service.RulesChanged += () => rulesChanged++;
            _records.Clear();

            var set = service.SetTypeSensors(name, [CountSensor("Errors"), CountSensor("Warnings", id: "warn")], expectedRevision: 0, Admin);

            Assert.True(set.Success, set.Message);
            Assert.Equal(1, set.Value.Revision);
            Assert.Equal(["sensor-1", "warn"], set.Value.Definitions.Select(d => d.Id));

            var row = Assert.Single(_databaseCoreManager.DatabaseCore.GetAllLogTypeSensors().Rows, r => r.TypeName == name);
            Assert.Equal(1, row.Revision);
            Assert.Equal(["Errors", "Warnings"], row.Definitions.Select(d => d.Name));

            Assert.Equal(typeRevision, service.GetProductType(name).Value.Revision);
            Assert.Equal(0, rulesChanged);
            Assert.Equal(version, hosts.Get(product.Id, HSMServer.Core.ProductLogs.Host.HostPlatform.Linux).Version);

            var record = Assert.Single(_records);
            Assert.Equal("Log-based sensors", record.PropertyName);
            Assert.Equal("[]", record.OldValue);
            Assert.Contains("Warnings", record.NewValue);
            Assert.Equal(JournalKinds.ProductLogs, record.Kind);

            // A new service reads them back from the row; a stale revision is a conflict and changes nothing.
            var loaded = CreateService().GetTypeSensors(name);
            Assert.Equal(1, loaded.Value.Revision);
            Assert.Equal(set.Value.Definitions, loaded.Value.Definitions);
            Assert.Equal(ProductLogsOutcome.Conflict, service.SetTypeSensors(name, [], expectedRevision: 0, Admin).Outcome);
            Assert.Equal(2, service.GetTypeSensors(name).Value.Definitions.Count);

            var inputs = service.GetLogSensorInputs();
            Assert.Equal(2, inputs.TypeSensors[name].Definitions.Count);
            var input = Assert.Single(inputs.Products, p => p.ProductId == product.Id);
            Assert.Equal(name, input.ProductType);
            Assert.Equal(product.DisplayName, input.LogNames[0].Name);
        }

        [Fact]
        public void ASensorKeepingItsName_CannotChangeItsKindOfValue_ButARenamedOneCan()
        {
            var service = CreateService();
            var name = Unique("sensors").Replace('_', '-')[..24];
            CreateType(service, name);
            Assert.True(service.SetTypeSensors(name, [CountSensor("Errors", "errors")], null, Admin).Success);

            var average = CountSensor("Errors", "errors") with { Stat = LogSensorStat.Avg, Field = "latency" };

            // The same id, or a new one with the same name (any case): its sensors hold integers, the average is a decimal.
            foreach (var changed in new[] { average, average with { Id = "latency" }, average with { Id = "latency", Name = "ERRORS" } })
            {
                var refused = service.SetTypeSensors(name, [changed], null, Admin);

                Assert.Equal(ProductLogsOutcome.Invalid, refused.Outcome);
                var message = Assert.Single(refused.Errors["sensors[0].stat"]);
                Assert.Contains("'" + changed.Name + "'", message);
                Assert.Contains("Rename it", message);
            }

            Assert.Equal(1, service.GetTypeSensors(name).Value.Revision);

            // Renamed, it makes new sensors; and a decimal statistic may change into another one.
            Assert.True(service.SetTypeSensors(name, [average with { Name = "Latency" }], null, Admin).Success);
            Assert.True(service.SetTypeSensors(name, [average with { Name = "Latency", Stat = LogSensorStat.Max }], null, Admin).Success);
            Assert.Equal(3, service.GetTypeSensors(name).Value.Revision);
        }

        [Fact]
        public void TypeSensors_OfAnUnknownType_AreNotFound_AndInvalidOnes_AreRefusedByItem()
        {
            var service = CreateService();
            var name = Unique("sensors").Replace('_', '-')[..24];
            CreateType(service, name);

            Assert.Equal(ProductLogsOutcome.NotFound, service.GetTypeSensors(Unique("none")).Outcome);
            Assert.Equal(ProductLogsOutcome.NotFound, service.SetTypeSensors(Unique("none"), [], null, Admin).Outcome);
            Assert.Equal(0, service.GetTypeSensors(name).Value.Revision);

            var invalid = service.SetTypeSensors(name, [CountSensor("Errors"), CountSensor("Errors") with { Filter = "a | stats count()" }], null, Admin);

            Assert.Equal(ProductLogsOutcome.Invalid, invalid.Outcome);
            Assert.Contains("sensors[1].name", invalid.Errors.Keys);
            Assert.Contains("sensors[1].filter", invalid.Errors.Keys);
            Assert.DoesNotContain(_databaseCoreManager.DatabaseCore.GetAllLogTypeSensors().Rows, r => r.TypeName == name);
        }

        [Fact]
        public void TypeSensors_GoWithTheirType_AndATypeOfThatNameStartsWithout()
        {
            var service = CreateService();
            var name = Unique("sensors").Replace('_', '-')[..24];
            CreateType(service, name);
            Assert.True(service.SetTypeSensors(name, [CountSensor("Errors")], null, Admin).Success);

            Assert.True(service.DeleteType(name, Admin).Success);

            Assert.DoesNotContain(_databaseCoreManager.DatabaseCore.GetAllLogTypeSensors().Rows, r => r.TypeName == name);
            CreateType(service, name);
            Assert.Empty(service.GetTypeSensors(name).Value.Definitions);
            Assert.Empty(CreateService().GetTypeSensors(name).Value.Definitions);
        }

        [Fact]
        public void UnreadableTypeSensors_AreNeitherReplacedNorRemoved_AndNoneOfThemRuns()
        {
            var name = Unique("sensors").Replace('_', '-')[..24];
            var key = ProductLogsService.TypeSensorsRowKey(name);
            var first = CreateService();
            CreateType(first, name);
            Assert.True(first.SetTypeSensors(name, [CountSensor("Errors")], null, Admin).Success);
            _database.UnreadableProductLogsKeys.Add(key);

            var service = CreateService();

            foreach (var result in new[] { service.GetTypeSensors(name), service.SetTypeSensors(name, [], null, Admin) })
            {
                Assert.Equal(ProductLogsOutcome.Conflict, result.Outcome);
                Assert.Contains(key, result.Message);
            }

            Assert.Contains(name, service.GetLogSensorInputs().UnreadableTypes);
            Assert.False(service.GetLogSensorInputs().TypeSensors.ContainsKey(name));

            // Deleting the type leaves the row it cannot read.
            Assert.True(service.DeleteType(name, Admin).Success);
            Assert.Contains(_databaseCoreManager.DatabaseCore.GetAllLogTypeSensors().Rows, r => r.TypeName == name);
            _database.UnreadableProductLogsKeys.Remove(key);
            _databaseCoreManager.DatabaseCore.RemoveLogTypeSensors(name);
        }

        [Fact]
        public void TypeSensors_ThatTheDatabaseRefuses_ChangeNothing()
        {
            var service = CreateService();
            var name = Unique("sensors").Replace('_', '-')[..24];
            CreateType(service, name);
            _database.ShouldFailProductLogsOp = op => op == nameof(FailingDatabaseCore.PutLogTypeSensors);

            Assert.Equal(ProductLogsOutcome.Conflict, service.SetTypeSensors(name, [CountSensor("Errors")], null, Admin).Outcome);
            Assert.Empty(service.GetTypeSensors(name).Value.Definitions);
        }


        // === Saved queries of a type (#2043) ===

        private static LogSavedQuery SavedQuery(string name, string id = null, string query = "level:error | stats count()") =>
            new() { Id = id, Name = name, Query = query };

        [Fact]
        public async Task TypeQueries_AreSavedInTheirOwnRow_Journaled_AndChangeNoHostConfiguration()
        {
            var service = CreateService();
            var name = Unique("queries").Replace('_', '-')[..24];
            CreateType(service, name);
            var product = await AddProductAsync();
            Assert.True(service.SetProductType(product.Id, name, Admin).Success);

            using var hosts = new HSMServer.Core.ProductLogs.Host.HostLogConfigurationService(service, _valuesCache, HostConfigurationComposerTests.Store(),
                HostConfigurationComposerTests.Secrets());
            var version = hosts.Get(product.Id, HSMServer.Core.ProductLogs.Host.HostPlatform.Linux).Version;
            var typeRevision = service.GetProductType(name).Value.Revision;
            var rulesChanged = 0;
            service.RulesChanged += () => rulesChanged++;
            _records.Clear();

            Assert.Equal(0, service.GetTypeQueries(name).Value.Revision);

            var set = service.SetTypeQueries(name, [SavedQuery("Errors"), SavedQuery("Slow", id: "slow", query: "latency:>500") with { Language = "LogsQL" }],
                expectedRevision: 0, Admin);

            Assert.True(set.Success, set.Message);
            Assert.Equal(1, set.Value.Revision);
            Assert.Equal(["query-1", "slow"], set.Value.Queries.Select(q => q.Id));
            Assert.All(set.Value.Queries, q => Assert.Equal("logsql", q.Language));

            var row = Assert.Single(_databaseCoreManager.DatabaseCore.GetAllLogTypeQueries().Rows, r => r.TypeName == name);
            Assert.Equal(1, row.Revision);
            Assert.Equal(["Errors", "Slow"], row.Queries.Select(q => q.Name));

            Assert.Equal(typeRevision, service.GetProductType(name).Value.Revision);
            Assert.Equal(0, service.GetTypeSensors(name).Value.Revision);
            Assert.Equal(0, rulesChanged);
            Assert.Equal(version, hosts.Get(product.Id, HSMServer.Core.ProductLogs.Host.HostPlatform.Linux).Version);

            var record = Assert.Single(_records);
            Assert.Equal("Saved queries", record.PropertyName);
            Assert.Equal($"product type {name}", record.Path);
            Assert.Equal("[]", record.OldValue);
            Assert.Contains("\"Slow\"", record.NewValue);
            Assert.Equal(JournalKinds.ProductLogs, record.Kind);

            // The same set again changes nothing; a new service reads them back; a stale revision is a conflict.
            Assert.Equal(1, service.SetTypeQueries(name, set.Value.Queries, null, Admin).Value.Revision);
            Assert.Single(_records);

            var loaded = CreateService().GetTypeQueries(name);
            Assert.Equal(1, loaded.Value.Revision);
            Assert.Equal(set.Value.Queries, loaded.Value.Queries);

            var stale = service.SetTypeQueries(name, [], expectedRevision: 0, Admin);
            Assert.Equal(ProductLogsOutcome.Conflict, stale.Outcome);
            Assert.Contains("changed meanwhile", stale.Message);
            Assert.Equal(2, service.GetTypeQueries(name).Value.Queries.Count);

            Assert.Empty(service.SetTypeQueries(name, [], expectedRevision: 1, Admin).Value.Queries);
            Assert.Equal(2, service.GetTypeQueries(name).Value.Revision);
        }

        [Fact]
        public void TypeQueries_OfAnUnknownType_AreNotFound_AndInvalidOnes_AreRefusedByItem()
        {
            var service = CreateService();
            var name = Unique("queries").Replace('_', '-')[..24];
            CreateType(service, name);

            Assert.Equal(ProductLogsOutcome.NotFound, service.GetTypeQueries(Unique("none")).Outcome);
            Assert.Equal(ProductLogsOutcome.NotFound, service.SetTypeQueries(Unique("none"), [], null, Admin).Outcome);

            void Refused(string key, params LogSavedQuery[] queries)
            {
                var result = service.SetTypeQueries(name, queries, null, Admin);

                Assert.Equal(ProductLogsOutcome.Invalid, result.Outcome);
                Assert.Contains(key, result.Errors.Keys);
            }

            Refused("queries[1].name", SavedQuery("Errors"), SavedQuery("ERRORS"));
            Refused("queries[0].name", SavedQuery("by/host"));
            Refused("queries[0].name", SavedQuery(@"by\host"));
            Refused("queries[0].name", SavedQuery(".hidden"));
            Refused("queries[0].name", SavedQuery(" Errors"));
            Refused("queries[0].name", SavedQuery(new string('n', 65)));
            Refused("queries[0].name", SavedQuery("a\tb"));
            Refused("queries[0].query", SavedQuery("Errors", query: ""));
            Refused("queries[0].query", SavedQuery("Errors", query: "password:SECRET[store.short_password]"));
            Refused("queries[0].query", SavedQuery("Errors", query: "error " + new string('x', 4096)));
            Refused("queries[0].query", SavedQuery("Errors", query: "error\u0001"));
            Refused("queries[0].language", SavedQuery("Errors") with { Language = "sql" });
            Refused("queries[1].id", SavedQuery("A", "same"), SavedQuery("B", "same"));
            Refused("queries[0].id", SavedQuery("A", "-bad"));
            Refused("queries[0].description", SavedQuery("A") with { Description = new string('d', 1001) });
            Refused("queries[0]", [null]);
            Refused("queries", [.. Enumerable.Range(0, 51).Select(i => SavedQuery($"Q{i}"))]);

            // A query of exactly 4 KB, with pipes, line breaks and a comment, and 50 of them, are fine.
            Assert.True(service.SetTypeQueries(name, [SavedQuery("Big", query: "error\n| stats count() # by all " + new string('x', 4096 - 31))], null, Admin).Success);
            Assert.True(service.SetTypeQueries(name, [.. Enumerable.Range(0, 50).Select(i => SavedQuery($"Q{i}"))], null, Admin).Success);
            Assert.Equal(2, service.GetTypeQueries(name).Value.Revision);
            Assert.DoesNotContain(_records, r => r.PropertyName != "Saved queries" && r.PropertyName != "Product type");
        }

        [Fact]
        public void TypeQueries_GoWithTheirType_AndATypeOfThatNameStartsWithout()
        {
            var service = CreateService();
            var name = Unique("queries").Replace('_', '-')[..24];
            CreateType(service, name);
            Assert.True(service.SetTypeQueries(name, [SavedQuery("Errors")], null, Admin).Success);

            Assert.True(service.DeleteType(name, Admin).Success);

            Assert.DoesNotContain(_databaseCoreManager.DatabaseCore.GetAllLogTypeQueries().Rows, r => r.TypeName == name);
            Assert.Equal(ProductLogsOutcome.NotFound, service.GetTypeQueries(name).Outcome);
            CreateType(service, name);
            Assert.Empty(service.GetTypeQueries(name).Value.Queries);
            Assert.Empty(CreateService().GetTypeQueries(name).Value.Queries);
        }

        [Fact]
        public void UnreadableTypeQueries_AreNeitherReplacedNorRemoved()
        {
            var name = Unique("queries").Replace('_', '-')[..24];
            var key = ProductLogsService.TypeQueriesRowKey(name);
            var first = CreateService();
            CreateType(first, name);
            Assert.True(first.SetTypeQueries(name, [SavedQuery("Errors")], null, Admin).Success);
            _database.UnreadableProductLogsKeys.Add(key);

            var service = CreateService();

            foreach (var result in new[] { service.GetTypeQueries(name), service.SetTypeQueries(name, [], null, Admin) })
            {
                Assert.Equal(ProductLogsOutcome.Conflict, result.Outcome);
                Assert.Contains(key, result.Message);
            }

            Assert.Contains(key, service.UnreadableRows);

            // The type's sensors are not held up by it, and deleting the type leaves the row it cannot read.
            Assert.True(service.SetTypeSensors(name, [CountSensor("Errors")], null, Admin).Success);
            Assert.True(service.SetTypeSensors(name, [], null, Admin).Success);
            Assert.True(service.DeleteType(name, Admin).Success);
            Assert.Contains(_databaseCoreManager.DatabaseCore.GetAllLogTypeQueries().Rows, r => r.TypeName == name);
            _database.UnreadableProductLogsKeys.Remove(key);
            _databaseCoreManager.DatabaseCore.RemoveLogTypeQueries(name);
        }

        [Fact]
        public void TypeQueries_ThatTheDatabaseRefuses_ChangeNothing()
        {
            var service = CreateService();
            var name = Unique("queries").Replace('_', '-')[..24];
            CreateType(service, name);
            _records.Clear();
            _database.ShouldFailProductLogsOp = op => op == nameof(FailingDatabaseCore.PutLogTypeQueries);

            Assert.Equal(ProductLogsOutcome.Conflict, service.SetTypeQueries(name, [SavedQuery("Errors")], null, Admin).Outcome);
            _database.ShouldFailProductLogsOp = null;

            Assert.Empty(service.GetTypeQueries(name).Value.Queries);
            Assert.Empty(_records);
        }


        // === The module-folder path (#2118) ===

        [Fact]
        public async Task ModuleFoldersAndATypeTree_AreStored_Journaled_AndBecomeFolderSourcesOfTheProduct()
        {
            var service = CreateService();
            var product = await AddProductAsync();
            var type = Unique("type").ToLowerInvariant();
            CreateType(service, type);
            Assert.True(service.SetProductType(product.Id, type, Admin).Success);

            var revision = service.GetProduct(product.Id).Value.Model.Revision;
            var rows = service.SetModuleFolders(product.Id, [new LogModuleFolder { Module = "Api", Folder = "/var/log/billing/api" }], Admin, revision);
            Assert.True(rows.Success, rows.Message);

            // No kind of the module yet: the row is kept and nothing is read.
            Assert.DoesNotContain(service.GetProduct(product.Id).Value.EffectiveSources, s => s.ModuleFolder != null);

            var tree = service.SetTypeModules(type,
                [new LogTypeModule { Name = "Api", Kinds = [new LogTypeKind { Name = "info", Mask = "*.log", Parsing = "api-json" }] }],
                [new LogParsing { Name = "api-json", StartPattern = @"^\d", Vrl = ModuleFolderPathTests.ParsingVrl }], expectedRevision: 1, Admin);
            Assert.True(tree.Success, tree.Message);

            var source = Assert.Single(service.GetProduct(product.Id).Value.EffectiveSources, s => s.ModuleFolder != null);
            Assert.Equal(("module:Api/info", "/var/log/billing/api", "Api", "info"), (source.Source.Id, source.Source.Path, source.Source.Module, source.Source.LogKind));
            Assert.False(source.FromProductType);

            Assert.Contains(_records, r => r.PropertyName == "Module folder" && r.NewValue == "Api: /var/log/billing/api" && r.ProductId == product.Id.ToString());
            Assert.Contains(_records, r => r.PropertyName == "Modules and kinds");
            Assert.Contains(_records, r => r.PropertyName == "Parsings");

            // Stored: a service started again reads the same.
            var again = CreateService();
            Assert.Equal("/var/log/billing/api", Assert.Single(again.GetProduct(product.Id).Value.Model.ModuleFolders).Folder);
            var stored = again.GetProductType(type).Value;
            Assert.Equal("*.log", stored.Modules.Single().Kinds.Single().Mask);
            Assert.Equal(ModuleFolderPathTests.ParsingVrl, stored.Parsings.Single().Vrl);
            Assert.Equal(@"^\d", stored.Parsings.Single().StartPattern);

            // A stale revision is a conflict; a denied VRL function and another extension are refused by field.
            Assert.Equal(ProductLogsOutcome.Conflict, service.SetModuleFolders(product.Id, [], Admin, revision).Outcome);
            Assert.Equal(ProductLogsOutcome.Conflict, service.SetTypeModules(type, [], [], expectedRevision: 1, Admin).Outcome);

            var denied = service.SetTypeModules(type, [], [new LogParsing { Name = "p", Vrl = "get_env_var!(\"HOME\")" }], null, Admin);
            Assert.Equal(ProductLogsOutcome.Invalid, denied.Outcome);
            Assert.True(denied.Errors.ContainsKey("parsings[0].vrl"));

            var txt = service.SetTypeModules(type, [new LogTypeModule { Name = "Api", Kinds = [new LogTypeKind { Name = "info", Mask = "*.txt" }] }], [], null, Admin);
            Assert.Equal(ProductLogsOutcome.Invalid, txt.Outcome);
            Assert.True(txt.Errors.ContainsKey("modules[0].kinds[0].mask"));

            // A source an administrator writes can never take the shape of a generated id (the page, REST and MCP all
            // write through these two).
            var forged = new LogSource { Id = "module:Api/info", Kind = LogSourceKind.Folder, Path = "/var/log/billing/api", Include = ["*.txt"], Module = "Api", LogKind = "info" };
            Assert.Equal(ProductLogsOutcome.Invalid, service.SetProductSources(product.Id, [forged], [], Admin).Outcome);
            Assert.Equal(ProductLogsOutcome.Invalid, service.SetTypeSources(type, [forged], Admin).Outcome);
        }


        // #2118 part 4: a module's log folder its collector reported, per module and host, next to the administrator's rows.
        [Fact]
        public async Task AReportedModuleFolder_IsAHostsRow_ReplacedByItsNextReport_KeptByTheAdministratorsWrites_AndSetAsideByTheirRow()
        {
            var service = CreateService();
            var product = await AddProductAsync();
            var type = Unique("type").ToLowerInvariant();
            CreateType(service, type);
            Assert.True(service.SetProductType(product.Id, type, Admin).Success);
            Assert.True(service.SetTypeModules(type, [new LogTypeModule { Name = "Api", Kinds = [new LogTypeKind { Name = "info", Mask = "*.log" }] }], [], null, Admin).Success);

            var collector = InitiatorInfo.AsCollector("api-key", false);

            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", collector));
            Assert.Null(service.ReportModuleFolder(product.Id, "host-b", "Api", @"D:\Logs\Api", collector));
            Assert.Null(service.ReportModuleFolder(product.Id, null, "Api", "/srv/api/logs", collector));

            var rows = service.GetProduct(product.Id).Value.Model.ModuleFolders;
            Assert.Equal([("Api", "/var/log/api", "host-a"), ("Api", @"D:\Logs\Api", "host-b"), ("Api", "/srv/api/logs", null)],
                rows.Select(r => (r.Module, r.Folder, r.Host)));
            Assert.All(rows, r => Assert.Equal(LogSourceOrigin.Collector, r.Origin));
            Assert.Contains(_records, r => r.PropertyName == "Reported module folder" && r.NewValue == "Api on host-a: /var/log/api" && r.Initiator == collector.ToString());

            // One source per host's row and kind; a host's source names its host in its id. The row for every host is set
            // aside: the module reports per host.
            Assert.Equal(["module:Api@host-a/info", "module:Api@host-b/info"],
                service.GetProduct(product.Id).Value.EffectiveSources.Where(s => s.ModuleFolder != null).Select(s => s.Source.Id));
            Assert.Equal(["host-a", "host-b"],
                service.GetProduct(product.Id).Value.EffectiveSources.Where(s => s.ModuleFolder != null).Select(s => s.ModuleFolder.Host));

            // The same report again changes nothing (a collector reports at every start); the host's name in another case is
            // the same host, and its next report replaces its row.
            var revision = service.GetProduct(product.Id).Value.Model.Revision;
            var journaled = _records.Count;
            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", collector));
            Assert.Equal((revision, journaled), (service.GetProduct(product.Id).Value.Model.Revision, _records.Count));

            Assert.Null(service.ReportModuleFolder(product.Id, "HOST-A", "Api", "/var/log/api-2", collector));
            rows = service.GetProduct(product.Id).Value.Model.ModuleFolders;
            Assert.Equal(3, rows.Count);
            Assert.Equal(("/var/log/api-2", "HOST-A"), (rows[0].Folder, rows[0].Host));
            Assert.Contains(_records, r => r.PropertyName == "Reported module folder" && r.OldValue == "Api on host-a: /var/log/api" && r.NewValue == "Api on HOST-A: /var/log/api-2");

            // Refused as an administrator's folder is, and a host of another shape; nothing changes.
            revision = service.GetProduct(product.Id).Value.Model.Revision;
            Assert.Contains("folder", service.ReportModuleFolder(product.Id, "host-a", "Api", "relative/logs", collector));
            Assert.Contains("computerName", service.ReportModuleFolder(product.Id, "host a", "Api", "/var/log/api", collector));
            Assert.Contains("module", service.ReportModuleFolder(product.Id, "host-a", "bad name", "/var/log/api", collector));
            Assert.Contains("module", service.ReportModuleFolder(product.Id, "host-a", null, "/var/log/api", collector));
            Assert.Equal(revision, service.GetProduct(product.Id).Value.Model.Revision);

            // The administrator's writes keep the reported rows, which they cannot write.
            var admin = service.SetModuleFolders(product.Id, [new LogModuleFolder { Module = "Worker", Folder = "/var/log/worker" }], Admin);
            Assert.True(admin.Success, admin.Message);
            Assert.Equal(4, service.GetProduct(product.Id).Value.Model.ModuleFolders.Count);
            Assert.Equal(ProductLogsOutcome.Invalid, service.SetModuleFolders(product.Id,
                [new LogModuleFolder { Module = "Api", Folder = "/var/log/api", Origin = LogSourceOrigin.Collector, Host = "host-a" }], Admin).Outcome);

            // An administrator's row of the module wins on every host: its collectors' rows are kept but not read.
            Assert.True(service.SetModuleFolders(product.Id, [new LogModuleFolder { Module = "Api", Folder = "/opt/api/logs" }], Admin).Success);
            var model = service.GetProduct(product.Id).Value.Model;
            Assert.Equal(4, model.ModuleFolders.Count);
            Assert.Equal(["module:Api/info"], service.GetProduct(product.Id).Value.EffectiveSources.Where(s => s.ModuleFolder != null).Select(s => s.Source.Id));
            Assert.Equal("/opt/api/logs", service.GetProduct(product.Id).Value.EffectiveSources.Single(s => s.ModuleFolder != null).Source.Path);
            Assert.All(model.ModuleFolders.Where(r => r.IsReported), r => Assert.True(ProductLogsService.IsOverridden(model, r)));

            // Stored with their hosts: a service started again reads the same.
            var again = CreateService();
            Assert.Equal(model.ModuleFolders, again.GetProduct(product.Id).Value.Model.ModuleFolders);

            // Not a root product: refused.
            Assert.NotNull(service.ReportModuleFolder(Guid.NewGuid(), "host-a", "Api", "/var/log/api", collector));
        }

        [Fact]
        public async Task ReportedModuleFolders_AreCappedPerProduct_ButAHostsNextReportIsStillTaken()
        {
            var service = CreateService();
            var product = await AddProductAsync();
            var collector = InitiatorInfo.AsCollector("api-key", false);

            for (var i = 0; i < ProductLogsValidator.MaxReportedModuleFolders; i++)
                Assert.Null(service.ReportModuleFolder(product.Id, $"host-{i}", "Api", "/var/log/api", collector));

            Assert.Contains($"{ProductLogsValidator.MaxReportedModuleFolders} module folders", service.ReportModuleFolder(product.Id, "one-more", "Api", "/var/log/api", collector));
            Assert.Null(service.ReportModuleFolder(product.Id, "host-0", "Api", "/var/log/api-2", collector));
            Assert.Equal(ProductLogsValidator.MaxReportedModuleFolders, service.GetProduct(product.Id).Value.Model.ModuleFolders.Count);
        }

        // === Declared kinds (#2118, part 5a): taken with the report, stored with its row; read from part 5c ===

        private static readonly LogDeclaredKind EventKind = new() { Name = "event", Mask = "*.log" };

        private static readonly LogDeclaredKind CountersKind = new() { Name = "counters", Mask = @"Counters\*.csv", StartPattern = @"^\d{4}-", Vrl = ".kind = \"counters\"" };

        [Fact]
        public async Task DeclaredKinds_AreStoredWithTheHostsRow_JournaledAndReplacedByTheNextReport_AndAReportWithoutThemStillWorks()
        {
            var (service, product, collector) = await ProductWithApiModuleAsync();

            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", collector, [EventKind, CountersKind]));
            Assert.Null(service.ReportModuleFolder(product.Id, "host-b", "Api", "/var/log/api", collector, [CountersKind]));
            // A collector before part 5 sends none: taken as before.
            Assert.Null(service.ReportModuleFolder(product.Id, null, "Worker", "/var/log/worker", collector));

            var rows = service.GetProduct(product.Id).Value.Model.ModuleFolders;
            Assert.Equal([EventKind, CountersKind], rows.Single(r => r.Host == "host-a").DeclaredKinds);
            // Each host's row keeps what its module declared there.
            Assert.Equal([CountersKind], rows.Single(r => r.Host == "host-b").DeclaredKinds);
            Assert.Empty(rows.Single(r => r.Module == "Worker").DeclaredKinds);
            Assert.Contains(_records, r => r.PropertyName == "Reported module folder" &&
                                           r.NewValue == @"Api on host-a: /var/log/api; declared kinds: event (*.log), counters (Counters\*.csv +start pattern +VRL)");
            Assert.Contains(_records, r => r.PropertyName == "Reported module folder" && r.NewValue == "Worker on every host: /var/log/worker");

            // Stored: a service started again reads the same.
            Assert.Equal(rows, CreateService().GetProduct(product.Id).Value.Model.ModuleFolders);

            // The same report again changes nothing.
            var revision = service.GetProduct(product.Id).Value.Model.Revision;
            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", collector, [EventKind, CountersKind]));
            Assert.Equal(revision, service.GetProduct(product.Id).Value.Model.Revision);

            // A report is the module's whole declaration: the next one replaces the kinds, one without them leaves none.
            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", collector, [CountersKind with { Vrl = ".kind = \"other\"" }]));
            Assert.Equal(revision + 1, service.GetProduct(product.Id).Value.Model.Revision);
            Assert.Equal(".kind = \"other\"", service.GetProduct(product.Id).Value.Model.ModuleFolders.Single(r => r.Host == "host-a").DeclaredKinds.Single().Vrl);

            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", collector));
            Assert.Empty(service.GetProduct(product.Id).Value.Model.ModuleFolders.Single(r => r.Host == "host-a").DeclaredKinds);

            // Read (part 5c): the type's kind and the kinds each host's module declares now (host-a's none any more).
            Assert.Equal(["module:Api@host-a/k0", "module:Api@host-b/k0", "module:Api@host-b/counters"], ModuleSourceIds(service, product.Id));
        }

        [Fact]
        public async Task ABadDeclaredKind_IsRefusedAlone_TheFolderAndTheOtherKindsAreTaken_AndTheAnswerNamesEach()
        {
            var (service, product, collector) = await ProductWithApiModuleAsync();

            LogDeclaredKind[] kinds =
            [
                EventKind,
                new() { Name = "escape", Mask = "../other/*.log" },
                new() { Name = "text", Mask = "*.txt" },
                new() { Name = "logs", Mask = "*.log", Vrl = "log(\"x\")" },
                new() { Name = "open", Mask = "*.log", StartPattern = "(abc" },
                new() { Name = "ahead", Mask = "*.log", StartPattern = "(?=x)" },
                new() { Name = "secret", Mask = "*.log", StartPattern = "SECRET[a.b]" },
                new() { Name = "bad name", Mask = "*.log" },
                new() { Name = "event", Mask = "again *.log" },
                null,
                CountersKind,
            ];

            var answer = service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", collector, kinds);

            Assert.StartsWith("The log folder is taken; 9 of its 11 declared kinds are refused and not stored: ", answer);
            Assert.Contains("kinds[1].mask:", answer);
            Assert.Contains("kinds[2].mask: Only files ending with", answer);
            Assert.Contains("kinds[3].vrl: VRL: the VRL function log is not allowed.", answer);
            Assert.Contains("kinds[4].startPattern: The pattern does not close a group it opened.", answer);
            Assert.Contains("kinds[5].startPattern:", answer);
            Assert.Contains("kinds[6].startPattern: Must not contain 'SECRET['", answer);
            Assert.Contains("kinds[7].name:", answer);
            Assert.Contains("kinds[8].name: The kind 'event' is declared twice in the report.", answer);
            Assert.Contains("kinds[9]: A kind must not be null.", answer);
            Assert.DoesNotContain("kinds[0]", answer);
            Assert.DoesNotContain("kinds[10]", answer);

            var row = Assert.Single(service.GetProduct(product.Id).Value.Model.ModuleFolders);
            Assert.Equal(("/var/log/api", "host-a"), (row.Folder, row.Host));
            Assert.Equal([EventKind, CountersKind], row.DeclaredKinds);

            // The same report again writes nothing, and answers the same refusals.
            var revision = service.GetProduct(product.Id).Value.Model.Revision;
            Assert.Equal(answer, service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", collector, kinds));
            Assert.Equal(revision, service.GetProduct(product.Id).Value.Model.Revision);

            // A bad folder still refuses the whole report, kinds and all.
            Assert.StartsWith("The log folder report is refused", service.ReportModuleFolder(product.Id, "host-a", "Api", "relative", collector, [EventKind]));
            Assert.Equal(revision, service.GetProduct(product.Id).Value.Model.Revision);
        }

        private static LogDeclaredKind[] DeclaredKindsOf(int count, string vrl = null) =>
            [.. Enumerable.Range(0, count).Select(i => new LogDeclaredKind { Name = $"k{i}", Mask = $"*.{i}.log", Vrl = vrl })];

        // No cap on declared kinds refuses the folder (bot review of #2139): part 4's delivery never stops for a 5a feature.
        // A report past a cap clears the row's kinds (part 5c): the kinds read are the module's latest accepted declaration.
        [Fact]
        public async Task PastThePerReportCap_TheFolderIsTaken_AndTheRowsKindsAreCleared()
        {
            var (service, product, collector) = await ProductWithApiModuleAsync();
            var tooMany = DeclaredKindsOf(ProductLogsValidator.MaxKindsPerModule + 1);

            // A new row: its folder is taken, with no kinds, and the answer says why.
            var answer = service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", collector, tooMany);
            Assert.Equal($"The log folder is taken; its {ProductLogsValidator.MaxKindsPerModule + 1} declared kinds are not stored and the row has none: " +
                         $"the report declares {ProductLogsValidator.MaxKindsPerModule + 1} kinds, at most {ProductLogsValidator.MaxKindsPerModule} for a module.", answer);
            var row = Assert.Single(service.GetProduct(product.Id).Value.Model.ModuleFolders);
            Assert.Equal(("/var/log/api", 0), (row.Folder, row.DeclaredKinds.Count));
            Assert.Equal(["module:Api@host-a/k0"], ModuleSourceIds(service, product.Id));

            // A row with kinds: its new folder is taken, and the kinds it had are cleared, so they are no longer read.
            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", collector, [EventKind]));
            Assert.Equal(["module:Api@host-a/k0", "module:Api@host-a/event"], ModuleSourceIds(service, product.Id));
            answer = service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api-2", collector, tooMany);
            Assert.StartsWith($"The log folder is taken; its {ProductLogsValidator.MaxKindsPerModule + 1} declared kinds are not stored and the row has none (the 1 it had are cleared): ", answer);
            row = Assert.Single(service.GetProduct(product.Id).Value.Model.ModuleFolders);
            Assert.Equal("/var/log/api-2", row.Folder);
            Assert.Empty(row.DeclaredKinds);
            Assert.Equal(["module:Api@host-a/k0"], ModuleSourceIds(service, product.Id));

            // The same folder past the cap clears them too: a report that changes the kinds alone is a change.
            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api-2", collector, [EventKind]));
            Assert.Contains("(the 1 it had are cleared)", service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api-2", collector, tooMany));
            Assert.Empty(Assert.Single(service.GetProduct(product.Id).Value.Model.ModuleFolders).DeclaredKinds);
        }

        // Many hosts report one module with the same kinds: past the product's cap every folder is still taken, and the later
        // rows carry no kinds, the answer saying the cap is reached.
        [Fact]
        public async Task PastTheProductsCap_EveryHostsFolderIsTaken_AndTheLaterRowsCarryNoKinds()
        {
            var (service, product, collector) = await ProductWithApiModuleAsync();
            var kinds = DeclaredKindsOf(10);

            // An administrator's row of the module: the reported rows compose nothing, so only the stored caps apply.
            Assert.True(service.SetModuleFolders(product.Id, [new LogModuleFolder { Module = "Api", Folder = "/opt/api" }], Admin).Success);
            var fitting = ProductLogsValidator.MaxDeclaredKinds / kinds.Length;

            for (var i = 0; i < fitting; i++)
                Assert.Null(service.ReportModuleFolder(product.Id, $"host-{i}", "Api", "/var/log/api", collector, kinds));

            for (var i = fitting; i < fitting + 10; i++)
            {
                var answer = service.ReportModuleFolder(product.Id, $"host-{i}", "Api", "/var/log/api", collector, kinds);
                Assert.Equal($"The log folder is taken; its 10 declared kinds are not stored and the row has none: the product's declared-kind cap is reached: " +
                             $"its reported rows would hold {ProductLogsValidator.MaxDeclaredKinds + 10} declared kinds, at most {ProductLogsValidator.MaxDeclaredKinds}.", answer);
            }

            var rows = service.GetProduct(product.Id).Value.Model.ModuleFolders.Where(r => r.IsReported).ToList();
            Assert.Equal(fitting + 10, rows.Count);
            Assert.All(rows.Take(fitting), r => Assert.Equal(kinds, r.DeclaredKinds));
            Assert.All(rows.Skip(fitting), r => Assert.Empty(r.DeclaredKinds));
            Assert.Equal(ProductLogsValidator.MaxDeclaredKinds, rows.Sum(r => r.DeclaredKinds.Count));
            // The administrator's row is read, with the type's kind only.
            Assert.Equal(["module:Api/k0"], ModuleSourceIds(service, product.Id));

            // The same report again writes nothing; a host that had kinds keeps them when it reports them again.
            var revision = service.GetProduct(product.Id).Value.Model.Revision;
            Assert.NotNull(service.ReportModuleFolder(product.Id, $"host-{fitting}", "Api", "/var/log/api", collector, kinds));
            Assert.Null(service.ReportModuleFolder(product.Id, "host-0", "Api", "/var/log/api", collector, kinds));
            Assert.Equal(revision, service.GetProduct(product.Id).Value.Model.Revision);

            // Once a host's row is removed, another host's kinds fit again.
            Assert.True(service.RemoveReportedModuleFolder(product.Id, "Api", "host-0", Admin).Success);
            Assert.Null(service.ReportModuleFolder(product.Id, $"host-{fitting}", "Api", "/var/log/api", collector, kinds));
            Assert.Equal(kinds, service.GetProduct(product.Id).Value.Model.ModuleFolders.Single(r => r.Host == $"host-{fitting}").DeclaredKinds);
        }

        [Fact]
        public async Task PastTheProductsByteCap_TheFolderIsTaken_WithoutTheKinds()
        {
            var (service, product, collector) = await ProductWithApiModuleAsync();
            var vrl = "# " + new string('x', 63_998);

            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", collector, DeclaredKindsOf(10, vrl)));

            var answer = service.ReportModuleFolder(product.Id, "host-b", "Api", "/var/log/api", collector, DeclaredKindsOf(7, vrl));
            Assert.StartsWith("The log folder is taken; its 7 declared kinds are not stored and the row has none: the product's declared-kind cap is reached: ", answer);
            Assert.Contains($"at most {ProductLogsValidator.MaxDeclaredKindBytes}", answer);
            Assert.Equal([10, 0], service.GetProduct(product.Id).Value.Model.ModuleFolders.Select(r => r.DeclaredKinds.Count));

            Assert.Null(service.ReportModuleFolder(product.Id, "host-b", "Api", "/var/log/api", collector, DeclaredKindsOf(6, vrl)));
            Assert.Equal(16, service.GetProduct(product.Id).Value.Model.ModuleFolders.Sum(r => r.DeclaredKinds.Count));

            // The kinds named as the type's kind (k0) are the type's: 1 + 9 on host-a, 1 + 5 on host-b.
            Assert.Equal(16, ModuleSourceIds(service, product.Id).Count);
        }

        [Fact]
        public async Task RemovingAReportedRowByHand_RemovesItsDeclaredKinds()
        {
            var (service, product, collector) = await ProductWithApiModuleAsync();
            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", collector, [EventKind]));
            Assert.Null(service.ReportModuleFolder(product.Id, "host-b", "Api", "/var/log/api", collector, [CountersKind]));
            _records.Clear();

            Assert.True(service.RemoveReportedModuleFolder(product.Id, "Api", "host-a", Admin).Success);

            var row = Assert.Single(service.GetProduct(product.Id).Value.Model.ModuleFolders);
            Assert.Equal([CountersKind], row.DeclaredKinds);
            Assert.Equal("Api on host-a: /var/log/api; declared kinds: event (*.log)", Assert.Single(_records).OldValue);
            // Its declared sources leave the composition with it; the other host's stay.
            Assert.Equal(["module:Api@host-b/k0", "module:Api@host-b/counters"], ModuleSourceIds(service, product.Id));
            Assert.Equal([row], CreateService().GetProduct(product.Id).Value.Model.ModuleFolders);

            // The module's next report brings back what it declares then, as a first report.
            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", collector));
            Assert.Empty(service.GetProduct(product.Id).Value.Model.ModuleFolders.Single(r => r.Host == "host-a").DeclaredKinds);
        }

        // A row stored before part 5a has no kinds field: it reads as a row without declared kinds, and a row without them is
        // stored as before (no field).
        [Fact]
        public async Task AStoredRowWithoutTheKindsField_ReadsAsARowWithoutDeclaredKinds()
        {
            var product = await AddProductAsync();
            var json = $"{{\"ProductId\":\"{product.Id}\",\"LastSeenOwnName\":\"{product.DisplayName}\",\"ModuleFolders\":" +
                       "[{\"Module\":\"Api\",\"Folder\":\"/var/log/api\",\"Origin\":2,\"Host\":\"host-a\"}],\"Revision\":3}";
            _databaseCoreManager.DatabaseCore.PutProductLogs(JsonSerializer.Deserialize<ProductLogsEntity>(json));

            var row = Assert.Single(CreateService().GetProduct(product.Id).Value.Model.ModuleFolders);
            Assert.Equal(("Api", "host-a", LogSourceOrigin.Collector), (row.Module, row.Host, row.Origin));
            Assert.Empty(row.DeclaredKinds);

            Assert.Null(ProductLogsEntityMapper.ToEntity(new HSMServer.Core.ProductLogs.ProductLogs { ModuleFolders = [row] }).ModuleFolders.Single().Kinds);
            Assert.Equal(2, ProductLogsEntityMapper.ToEntity(new HSMServer.Core.ProductLogs.ProductLogs { ModuleFolders = [row with { DeclaredKinds = [EventKind, CountersKind] }] })
                .ModuleFolders.Single().Kinds.Count);
        }

        // === Declared kinds are read (#2118, part 5c) ===

        // A report whose declared kinds would take the product past MaxKinds module sources keeps its folder: its kinds are
        // left out (the row has none), the answer says so; a report whose folder alone would pass it is refused as before.
        [Fact]
        public async Task AReportWhoseDeclaredKindsPassTheCapOfModuleSources_KeepsItsFolder_WithoutItsKinds()
        {
            var (service, product, collector) = await ProductWithApiModuleAsync();
            var counted = ProductLogsValidator.MaxKinds / 2 - 1;

            // Each host: the type's kind and one declared kind, two sources.
            for (var i = 0; i < counted; i++)
                Assert.Null(service.ReportModuleFolder(product.Id, $"host-{i}", "Api", "/var/log/api", collector, [EventKind]));

            Assert.Equal(ProductLogsValidator.MaxKinds - 2, ModuleSourceCount(service, product.Id));

            // Three more sources would be 101: the folder is taken with the type's kind, its kinds are not.
            var answer = service.ReportModuleFolder(product.Id, "host-x", "Api", "/var/log/api", collector, [EventKind, CountersKind]);
            Assert.Equal($"The log folder is taken; its 2 declared kinds are not stored and the row has none: the product would get {ProductLogsValidator.MaxKinds + 1} " +
                         $"module sources (one per module folder and kind of its module, the declared kinds included), at most {ProductLogsValidator.MaxKinds}.", answer);
            var row = service.GetProduct(product.Id).Value.Model.ModuleFolders.Single(r => r.Host == "host-x");
            Assert.Empty(row.DeclaredKinds);
            Assert.Equal(ProductLogsValidator.MaxKinds - 1, ModuleSourceCount(service, product.Id));
            Assert.Contains("module:Api@host-x/k0", ModuleSourceIds(service, product.Id));

            // The same report again changes nothing and answers the same.
            var revision = service.GetProduct(product.Id).Value.Model.Revision;
            Assert.Equal(answer, service.ReportModuleFolder(product.Id, "host-x", "Api", "/var/log/api", collector, [EventKind, CountersKind]));
            Assert.Equal(revision, service.GetProduct(product.Id).Value.Model.Revision);

            // A host's row that had kinds: past the cap they are cleared, not kept.
            Assert.Null(service.ReportModuleFolder(product.Id, "host-y", "Api", "/var/log/api", collector));
            Assert.Equal(ProductLogsValidator.MaxKinds, ModuleSourceCount(service, product.Id));
            Assert.Contains("(the 1 it had are cleared)", service.ReportModuleFolder(product.Id, "host-0", "Api", "/var/log/api", collector, [EventKind, CountersKind]));
            Assert.Empty(service.GetProduct(product.Id).Value.Model.ModuleFolders.Single(r => r.Host == "host-0").DeclaredKinds);
            Assert.Equal(ProductLogsValidator.MaxKinds - 1, ModuleSourceCount(service, product.Id));

            // A folder whose type's kind alone passes the cap is refused, kinds and all.
            Assert.Null(service.ReportModuleFolder(product.Id, "host-z", "Api", "/var/log/api", collector));
            Assert.StartsWith("The log folder report is refused: the product would get", service.ReportModuleFolder(product.Id, "one-more", "Api", "/var/log/api", collector, [EventKind]));
            Assert.DoesNotContain(service.GetProduct(product.Id).Value.Model.ModuleFolders, r => r.Host == "one-more");
        }

        // A product without a type reads the kinds its modules declare; the report path counts them.
        [Fact]
        public async Task TheDeclaredKindsOfAProductWithoutAType_AreRead_AndCounted()
        {
            var service = CreateService();
            var product = await AddProductAsync();
            var collector = InitiatorInfo.AsCollector("api-key", false);

            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", collector, [EventKind, CountersKind]));
            Assert.Equal(["module:Api@host-a/event", "module:Api@host-a/counters"], ModuleSourceIds(service, product.Id));

            for (var i = 0; i < ProductLogsValidator.MaxKinds / 2 - 1; i++)
                Assert.Null(service.ReportModuleFolder(product.Id, $"host-{i}", "Api", "/var/log/api", collector, [EventKind, CountersKind]));

            Assert.Equal(ProductLogsValidator.MaxKinds, ModuleSourceCount(service, product.Id));
            Assert.Contains("declared kinds are not stored", service.ReportModuleFolder(product.Id, "host-x", "Api", "/var/log/api", collector, [EventKind]));
            Assert.Equal(ProductLogsValidator.MaxKinds, ModuleSourceCount(service, product.Id));
        }

        // The ids of a row's declared sources stay while the module keeps its kind names: a host's next report with another
        // folder reads its kinds under the same ids, and a type that takes a kind over by name keeps it too.
        [Fact]
        public async Task TheIdsOfDeclaredSources_StayAcrossReports_AndWhenTheTypeTakesAKindOver()
        {
            var (service, product, collector) = await ProductWithApiModuleAsync();
            var type = service.GetProduct(product.Id).Value.Model.ProductType;

            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", collector, [EventKind, CountersKind]));
            Assert.Equal(["module:Api@host-a/k0", "module:Api@host-a/event", "module:Api@host-a/counters"], ModuleSourceIds(service, product.Id));

            Assert.Null(service.ReportModuleFolder(product.Id, "HOST-A", "Api", "/var/log/api-2", collector, [CountersKind, EventKind]));
            Assert.Equal(["module:Api@host-a/k0", "module:Api@host-a/counters", "module:Api@host-a/event"], ModuleSourceIds(service, product.Id));
            Assert.All(service.GetProduct(product.Id).Value.EffectiveSources.Where(s => s.ModuleFolder is not null), s => Assert.Equal("/var/log/api-2", s.Source.Path));

            // The type takes "event" over: one source of that id, with the type's mask.
            SetTree(service, type, new LogTypeModule { Name = "Api", Kinds = [new LogTypeKind { Name = "k0", Mask = "*.0.log" }, new LogTypeKind { Name = "event", Mask = "typed *.log" }] });
            Assert.Equal(["module:Api@host-a/k0", "module:Api@host-a/event", "module:Api@host-a/counters"], ModuleSourceIds(service, product.Id));
            Assert.Equal("typed *.log", service.GetProduct(product.Id).Value.EffectiveSources.Single(s => s.Source.Id == "module:Api@host-a/event").Source.Include.Single());
        }

        // === Override of a declared kind on the type (#2118, part 5d) ===

        private static EffectiveLogSource SourceOfKind(ProductLogsService service, Guid productId, string kind) =>
            service.GetProduct(productId).Value.EffectiveSources.Single(s => s.ModuleFolder?.Kind == kind);

        // Override on "Logs of a type" puts the declared kind into the type's draft as a kind set here, with the declared
        // mask and its start pattern and VRL as a parsing, and Save writes the tree. That kind is then read for every product
        // of the type instead of the declared one (the declaration stays stored), under the same source ids, so the hosts
        // keep their read positions; an edit of it here is what is read.
        [Fact]
        public async Task AKindOverriddenOnTheType_IsReadForEveryProductOfTheType_InsteadOfTheDeclaredOne_UnderTheSameIds()
        {
            var (service, a, collector) = await ProductWithApiModuleAsync();
            var type = service.GetProduct(a.Id).Value.Model.ProductType;
            var b = await AddProductAsync();
            Assert.True(service.SetProductType(b.Id, type, Admin).Success);

            Assert.Null(service.ReportModuleFolder(a.Id, "host-a", "Api", "/var/log/api", collector, [EventKind, CountersKind]));
            Assert.Null(service.ReportModuleFolder(b.Id, null, "Api", "/srv/api", collector, [CountersKind]));

            var products = new[] { a.Id, b.Id };
            var before = products.ToDictionary(id => id, id => ModuleSourceIds(service, id));
            Assert.Equal(["module:Api@host-a/k0", "module:Api@host-a/event", "module:Api@host-a/counters"], before[a.Id]);
            Assert.Equal(["module:Api/k0", "module:Api/counters"], before[b.Id]);
            Assert.All(products, id => Assert.True(SourceOfKind(service, id, "counters").ModuleFolder.Declared));

            // What Override puts into the draft, saved as any tree edit.
            var current = service.GetProductType(type).Value;
            var api = current.Modules.Single(m => m.Name == "Api");
            var parsing = new LogParsing { Name = "Api-counters", StartPattern = CountersKind.StartPattern, Vrl = CountersKind.Vrl };
            var overriding = new LogTypeKind { Name = "counters", Mask = CountersKind.Mask, Parsing = parsing.Name };
            Assert.True(service.SetTypeModules(type, [api with { Kinds = [.. api.Kinds, overriding] }], [.. current.Parsings, parsing], current.Revision, Admin).Success);
            Assert.True(ProductLogsService.IsDeclaredKindOverridden(service.GetProductType(type).Value, "Api", "counters"));

            // The same ids (a type's kinds are listed before the declared ones, so the order may change).
            foreach (var id in products)
            {
                Assert.Equal(before[id].Order(), ModuleSourceIds(service, id).Order());

                var counters = SourceOfKind(service, id, "counters");
                Assert.False(counters.ModuleFolder.Declared);
                Assert.Equal(parsing, counters.ModuleFolder.Parsing);
                Assert.Equal([CountersKind.Mask], counters.Source.Include);
                Assert.Contains(CountersKind, service.GetProduct(id).Value.Model.ModuleFolders.Single().DeclaredKinds);
            }

            // The kind is edited here like any other: the edit is read, the ids stay.
            current = service.GetProductType(type).Value;
            api = current.Modules.Single(m => m.Name == "Api");
            Assert.True(service.SetTypeModules(type, [api with { Kinds = [api.Kinds[0], overriding with { Mask = "edited *.csv" }] }], current.Parsings, current.Revision, Admin).Success);

            foreach (var id in products)
            {
                Assert.Equal(before[id].Order(), ModuleSourceIds(service, id).Order());
                Assert.Equal(["edited *.csv"], SourceOfKind(service, id, "counters").Source.Include);
            }
        }

        // === Switch off a declared kind on the type (#2118, part 5e) ===

        private static LogSwitchedOffKind Off(string module, string kind) => new() { Module = module, Kind = kind };

        // The tree as it is, with these declared kinds switched off: what the page's Save sends.
        private static ProductLogsResult<LogProductType> SwitchOff(ProductLogsService service, string type, params LogSwitchedOffKind[] kinds)
        {
            var current = service.GetProductType(type).Value;
            return service.SetTypeModules(type, current.Modules, current.Parsings, current.Revision, Admin, kinds);
        }

        // Switch off on "Logs of a type" stops reading a declared kind on every product of the type, per host and for every
        // host; the module's declaration stays stored. The agents keep the source's read positions (it is a known source),
        // and Switch on brings it back under the same id and components, so a host goes on where it was.
        [Fact]
        public async Task ADeclaredKindSwitchedOff_IsReadOnNoProductOfTheType_AndSwitchedOnComesBackUnderTheSameId()
        {
            var (service, a, collector) = await ProductWithApiModuleAsync();
            var type = service.GetProduct(a.Id).Value.Model.ProductType;
            var b = await AddProductAsync();
            Assert.True(service.SetProductType(b.Id, type, Admin).Success);

            Assert.Null(service.ReportModuleFolder(a.Id, "host-a", "Api", "/var/log/api", collector, [EventKind, CountersKind]));
            Assert.Null(service.ReportModuleFolder(b.Id, null, "Api", "/srv/api", collector, [CountersKind]));

            string ComponentOf(HostComposition composition, string id) => composition.Sources.Single(s => s.SourceId == id).ComponentId;
            HostComposition Compose(Guid id) => HostConfigurationComposerTests.Compose(service.GetHostInput(id).Value);

            var before = Compose(a.Id);
            var component = ComponentOf(before, "module:Api@host-a/counters");
            Assert.Equal("module:Api/counters", Compose(b.Id).Sources.Single(s => s.ModuleFolder && s.SourceId.EndsWith("/counters")).SourceId);

            var off = SwitchOff(service, type, Off("Api", "counters"));
            Assert.True(off.Success, off.Message);

            Assert.Equal(["module:Api@host-a/k0", "module:Api@host-a/event"], ModuleSourceIds(service, a.Id));
            Assert.Equal(["module:Api/k0"], ModuleSourceIds(service, b.Id));
            Assert.Contains(CountersKind, service.GetProduct(a.Id).Value.Model.ModuleFolders.Single().DeclaredKinds);

            // Not composed, still known: the agents keep its read positions.
            Assert.Equal(["module:Api@host-a/counters"], service.GetHostInput(a.Id).Value.SwitchedOffSourceIds);
            Assert.Equal(["module:Api/counters"], service.GetHostInput(b.Id).Value.SwitchedOffSourceIds);
            var switchedOff = Compose(a.Id);
            Assert.True(switchedOff.Outcome == HostCompositionOutcome.Composed, switchedOff.Reason);
            Assert.DoesNotContain(switchedOff.Sources, s => s.SourceId == "module:Api@host-a/counters");
            Assert.Contains(component, switchedOff.Configuration.KnownSources);
            Assert.DoesNotContain(component, before.Configuration.KnownSources);

            // Switch on: the same source, components and file as before.
            var on = SwitchOff(service, type);
            Assert.True(on.Success, on.Message);
            Assert.Equal(["module:Api@host-a/k0", "module:Api@host-a/event", "module:Api@host-a/counters"], ModuleSourceIds(service, a.Id));
            Assert.Empty(service.GetHostInput(a.Id).Value.SwitchedOffSourceIds);
            var after = Compose(a.Id);
            Assert.Equal(component, ComponentOf(after, "module:Api@host-a/counters"));
            Assert.Equal(before.Configuration.Files.Select(f => (f.Name, f.Version)), after.Configuration.Files.Select(f => (f.Name, f.Version)));
            Assert.Equal(before.Configuration.Version, after.Configuration.Version);
        }

        // The list is written with the tree: the same row, one revision and the journal of the type; the same list again
        // writes nothing; a write that leaves it out (null, a caller that predates it) keeps it; a service started again
        // reads it.
        [Fact]
        public async Task SwitchedOffKinds_AreWrittenWithTheTree_Journaled_KeptByAWriteWithoutThem_AndStored()
        {
            var (service, product, collector) = await ProductWithApiModuleAsync();
            var type = service.GetProduct(product.Id).Value.Model.ProductType;
            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", collector, [EventKind, CountersKind]));
            var revision = service.GetProductType(type).Value.Revision;
            _records.Clear();

            // A pair for a kind no product declares now is kept: the module may declare it later.
            Assert.True(SwitchOff(service, type, Off("Api", "counters"), Off("Billing", "audit")).Success);
            var stored = service.GetProductType(type).Value;
            Assert.Equal([Off("Api", "counters"), Off("Billing", "audit")], stored.SwitchedOffKinds);
            Assert.Equal(revision + 1, stored.Revision);
            var record = Assert.Single(_records);
            Assert.Equal(("Switched-off kinds", "", "Api/counters, Billing/audit"), (record.PropertyName, record.OldValue, record.NewValue));
            Assert.Equal($"product type {type}", record.Path);

            // The same list again: nothing written.
            Assert.True(SwitchOff(service, type, Off("Api", "counters"), Off("Billing", "audit")).Success);
            Assert.Equal(revision + 1, service.GetProductType(type).Value.Revision);
            Assert.Single(_records);

            // A tree write without the list keeps it.
            SetTree(service, type, ModuleOf("Api", 2));
            Assert.Equal([Off("Api", "counters"), Off("Billing", "audit")], service.GetProductType(type).Value.SwitchedOffKinds);
            Assert.DoesNotContain(_records, r => r.PropertyName == "Switched-off kinds" && r.NewValue != "Api/counters, Billing/audit");

            // Stored: a service started again reads the same, and does not read the switched-off kind.
            var again = CreateService();
            Assert.Equal([Off("Api", "counters"), Off("Billing", "audit")], again.GetProductType(type).Value.SwitchedOffKinds);
            Assert.DoesNotContain("module:Api@host-a/counters", ModuleSourceIds(again, product.Id));

            // Switched on: journaled from the old list to the new.
            _records.Clear();
            Assert.True(SwitchOff(service, type, Off("Billing", "audit")).Success);
            Assert.Equal(("Api/counters, Billing/audit", "Billing/audit"), (Assert.Single(_records).OldValue, _records.Single().NewValue));
            Assert.Contains("module:Api@host-a/counters", ModuleSourceIds(service, product.Id));
        }

        // Switching off never affects the type's own kinds: a pair named like a kind of the tree changes nothing (the type's
        // kind wins over the declared one anyway); deleting the type's kind is how that kind stops.
        [Fact]
        public async Task SwitchingOff_NeverAffectsTheTypesOwnKind()
        {
            var (service, product, collector) = await ProductWithApiModuleAsync();
            var type = service.GetProduct(product.Id).Value.Model.ProductType;
            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", collector, [new LogDeclaredKind { Name = "k0", Mask = "declared *.log" }]));

            Assert.True(SwitchOff(service, type, Off("Api", "k0")).Success);

            var k0 = service.GetProduct(product.Id).Value.EffectiveSources.Single(s => s.Source.Id == "module:Api@host-a/k0");
            Assert.Equal(["*.0.log"], k0.Source.Include);
            Assert.False(k0.ModuleFolder.Declared);
            Assert.Empty(service.GetHostInput(product.Id).Value.SwitchedOffSourceIds);
            Assert.False(ProductLogsService.IsDeclaredKindSwitchedOff(service.GetProductType(type).Value, "Api", "k0"));

            // The type's kind deleted: now the pair switches the declared kind off, and nothing of that name is read.
            var current = service.GetProductType(type).Value;
            Assert.True(service.SetTypeModules(type, [new LogTypeModule { Name = "Api" }], current.Parsings, current.Revision, Admin).Success);
            Assert.Empty(ModuleSourceIds(service, product.Id));
            Assert.Equal(["module:Api@host-a/k0"], service.GetHostInput(product.Id).Value.SwitchedOffSourceIds);
        }

        // The list is checked as the tree is: at most MaxSwitchedOffKinds pairs, names as a module's and a kind's, none twice.
        [Fact]
        public void SwitchedOffKinds_AreCapped_AndTheirNamesChecked()
        {
            var service = CreateService();
            var type = CreateType(service, Unique("type")).Name;

            var tooMany = Enumerable.Range(0, ProductLogsValidator.MaxSwitchedOffKinds + 1).Select(i => Off("Api", $"k{i}")).ToArray();
            var refused = SwitchOff(service, type, tooMany);
            Assert.Equal(ProductLogsOutcome.Invalid, refused.Outcome);
            Assert.Equal([$"At most {ProductLogsValidator.MaxSwitchedOffKinds} switched-off kinds."], refused.Errors["switchedOffKinds"]);
            Assert.True(SwitchOff(service, type, tooMany[..ProductLogsValidator.MaxSwitchedOffKinds]).Success);

            var bad = SwitchOff(service, type, Off("Api", "ok"), Off("-api", "k"), Off("Api", "bad kind"), null, Off(null, "k"), Off("Api", "ok"));
            Assert.Equal(ProductLogsOutcome.Invalid, bad.Outcome);
            Assert.Equal(["switchedOffKinds[1].module", "switchedOffKinds[2].kind", "switchedOffKinds[3]", "switchedOffKinds[4].module", "switchedOffKinds[5]"],
                bad.Errors.Keys.Order(StringComparer.Ordinal));
            Assert.Equal(ProductLogsValidator.MaxSwitchedOffKinds, service.GetProductType(type).Value.SwitchedOffKinds.Count);
        }

        // A type stored before part 5e has no SwitchedOffKinds field: it reads with an empty list, and a type without
        // switched-off kinds is stored as before (no field).
        [Fact]
        public void AStoredTypeWithoutTheSwitchedOffKindsField_ReadsWithAnEmptyList()
        {
            var name = Unique("type").ToLowerInvariant();
            var json = $"{{\"Name\":\"{name}\",\"Modules\":[{{\"Name\":\"Api\",\"Kinds\":[{{\"Name\":\"info\",\"Mask\":\"*.log\"}}]}}],\"Revision\":4}}";
            _databaseCoreManager.DatabaseCore.PutLogProductType(JsonSerializer.Deserialize<LogProductTypeEntity>(json));

            var type = CreateService().GetProductType(name).Value;
            Assert.Equal(("Api", 4L), (type.Modules.Single().Name, type.Revision));
            Assert.Empty(type.SwitchedOffKinds);

            Assert.Null(ProductLogsEntityMapper.ToEntity(type).SwitchedOffKinds);
            Assert.Equal([("Api", "counters")], ProductLogsEntityMapper.ToEntity(type with { SwitchedOffKinds = [Off("Api", "counters")] })
                .SwitchedOffKinds.Select(k => (k.Module, k.Kind)));
        }

        // === The cap of a product's module sources (#2118, part 4): one per effective row and kind, at most MaxKinds ===

        private static LogTypeModule ModuleOf(string name, int kinds) =>
            new() { Name = name, Kinds = [.. Enumerable.Range(0, kinds).Select(k => new LogTypeKind { Name = $"k{k}", Mask = $"*.{k}.log" })] };

        private static void SetTree(ProductLogsService service, string type, params LogTypeModule[] modules) =>
            Assert.True(service.SetTypeModules(type, modules, [], null, Admin).Success);

        private static int ModuleSourceCount(ProductLogsService service, Guid productId) =>
            service.GetProduct(productId).Value.EffectiveSources.Count(s => s.ModuleFolder is not null);

        [Fact]
        public async Task AReport_IsRefusedPastTheProductsCapOfModuleSources_AndTheRowsAlreadyTakenStay()
        {
            var service = CreateService();
            var type = CreateType(service, Unique("type")).Name;
            SetTree(service, type, ModuleOf("Api", 1));
            var product = await AddProductAsync();
            Assert.True(service.SetProductType(product.Id, type, Admin).Success);
            var collector = InitiatorInfo.AsCollector("api-key", false);

            for (var i = 0; i < ProductLogsValidator.MaxKinds; i++)
                Assert.Null(service.ReportModuleFolder(product.Id, $"host-{i}", "Api", "/var/log/api", collector));

            Assert.Equal(ProductLogsValidator.MaxKinds, ModuleSourceCount(service, product.Id));

            var refused = service.ReportModuleFolder(product.Id, "one-more", "Api", "/var/log/api", collector);
            Assert.Contains($"{ProductLogsValidator.MaxKinds + 1} module sources", refused);
            Assert.Contains($"at most {ProductLogsValidator.MaxKinds}", refused);
            Assert.Equal(ProductLogsValidator.MaxKinds, service.GetProduct(product.Id).Value.Model.ModuleFolders.Count);

            // A host's next report adds nothing: still taken.
            Assert.Null(service.ReportModuleFolder(product.Id, "host-0", "Api", "/var/log/api-2", collector));
        }

        // The row for every host of a module that reports per host is set aside, so the cap does not count it.
        [Fact]
        public async Task ARowForEveryHostSetAside_IsNotCountedInTheCap()
        {
            var service = CreateService();
            var type = CreateType(service, Unique("type")).Name;
            SetTree(service, type, ModuleOf("Api", 1));
            var product = await AddProductAsync();
            Assert.True(service.SetProductType(product.Id, type, Admin).Success);
            var collector = InitiatorInfo.AsCollector("api-key", false);

            Assert.Null(service.ReportModuleFolder(product.Id, null, "Api", "/srv/api", collector));
            Assert.Equal(1, ModuleSourceCount(service, product.Id));

            for (var i = 0; i < ProductLogsValidator.MaxKinds; i++)
                Assert.Null(service.ReportModuleFolder(product.Id, $"host-{i}", "Api", "/var/log/api", collector));

            Assert.Equal(ProductLogsValidator.MaxKinds, ModuleSourceCount(service, product.Id));
            Assert.Equal(ProductLogsValidator.MaxKinds + 1, service.GetProduct(product.Id).Value.Model.ModuleFolders.Count);
            Assert.DoesNotContain(service.GetProduct(product.Id).Value.EffectiveSources, s => s.Source.Id == "module:Api/k0");
            Assert.Contains("module sources", service.ReportModuleFolder(product.Id, "one-more", "Api", "/var/log/api", collector));
        }

        // A stored source that holds a generated id (a row stored before the ids were checked) keeps it, and the composition
        // skips that module source: the report path counts exactly what the composition generates, so a report that brings
        // the product to the cap is taken, and the composition stays within it (Codex review of part 5c).
        [Fact]
        public async Task AStoredSourceHoldingAGeneratedId_IsNotCountedByTheReportsCap_AsTheCompositionSkipsIt()
        {
            var (service, product, collector) = await ProductWithApiModuleAsync();

            for (var i = 0; i < ProductLogsValidator.MaxKinds; i++)
                Assert.Null(service.ReportModuleFolder(product.Id, $"host-{i}", "Api", "/var/log/api", collector));

            // Stored as it was before the ids were checked: the product's own source holds host-0's generated id.
            var held = new LogSource { Id = LogSource.ModuleSourceId("Api", "k0", "host-0"), Kind = LogSourceKind.Folder, Path = "/var/log/held", Include = ["*.log"] };
            var stored = service.GetProduct(product.Id).Value.Model;
            _databaseCoreManager.DatabaseCore.PutProductLogs(ProductLogsEntityMapper.ToEntity(stored with { Sources = [held] }));

            service = CreateService();
            Assert.Equal(ProductLogsValidator.MaxKinds - 1, ModuleSourceCount(service, product.Id));

            // The composition gets 100 module sources with it: taken.
            Assert.Null(service.ReportModuleFolder(product.Id, "one-more", "Api", "/var/log/api", collector));
            Assert.Equal(ProductLogsValidator.MaxKinds + 1, service.GetProduct(product.Id).Value.Model.ModuleFolders.Count);

            var effective = service.GetProduct(product.Id).Value;
            Assert.Equal(ProductLogsValidator.MaxKinds, ModuleSourceCount(service, product.Id));
            Assert.Empty(ProductLogsService.ModuleSourcesOverCap(effective.Model, service.GetProductType(effective.Model.ProductType).Value));
            Assert.Single(effective.EffectiveSources, s => s.Source.Id == held.Id);

            // One more would pass it: refused, counted as the composition counts.
            Assert.Contains($"{ProductLogsValidator.MaxKinds + 1} module sources", service.ReportModuleFolder(product.Id, "two-more", "Api", "/var/log/api", collector));
        }

        // === Removing a reported row by hand (#2118; owner decision 2026-12-09: no expiry, the row comes back with a report) ===

        private async Task<(ProductLogsService Service, ProductModel Product, InitiatorInfo Collector)> ProductWithApiModuleAsync()
        {
            var service = CreateService();
            var type = CreateType(service, Unique("type")).Name;
            SetTree(service, type, ModuleOf("Api", 1));
            var product = await AddProductAsync();
            Assert.True(service.SetProductType(product.Id, type, Admin).Success);

            return (service, product, InitiatorInfo.AsCollector("api-key", false));
        }

        [Fact]
        public async Task ARemovedReportedRow_LeavesTheComposition_IsJournaled_AndTheProductsRevisionMoves()
        {
            var (service, product, collector) = await ProductWithApiModuleAsync();
            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", collector));
            Assert.Null(service.ReportModuleFolder(product.Id, "host-b", "Api", "/var/log/api", collector));
            Assert.True(service.SetModuleFolders(product.Id, [new LogModuleFolder { Module = "Worker", Folder = "/var/log/worker" }], Admin).Success);
            Assert.Equal(["module:Api@host-a/k0", "module:Api@host-b/k0"], ModuleSourceIds(service, product.Id));

            var revision = service.GetProduct(product.Id).Value.Model.Revision;
            var changed = new List<Guid>();
            service.SourcesChanged += changed.Add;
            _records.Clear();

            // The host is compared as a report compares it: in any case.
            var removed = service.RemoveReportedModuleFolder(product.Id, "Api", "HOST-A", Admin, revision);
            Assert.True(removed.Success, removed.Message);

            var model = service.GetProduct(product.Id).Value.Model;
            Assert.Equal([("Worker", null), ("Api", "host-b")], model.ModuleFolders.Select(r => (r.Module, r.Host)));
            Assert.Equal(["module:Api@host-b/k0"], ModuleSourceIds(service, product.Id));
            Assert.Equal(revision + 1, model.Revision);
            Assert.Equal([product.Id], changed);

            var record = Assert.Single(_records);
            Assert.Equal(("Reported module folder", "Api on host-a: /var/log/api", "", Admin.ToString(), product.Id.ToString()),
                (record.PropertyName, record.OldValue, record.NewValue, record.Initiator, record.ProductId));
            Assert.Equal(JournalKinds.ProductLogs, record.Kind);

            // Stored: a service started again reads the same.
            Assert.Equal(model.ModuleFolders, CreateService().GetProduct(product.Id).Value.Model.ModuleFolders);
        }

        [Fact]
        public async Task ARemovedReportedRow_ComesBackWithTheModulesNextReport()
        {
            var (service, product, collector) = await ProductWithApiModuleAsync();
            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", collector));
            Assert.Null(service.ReportModuleFolder(product.Id, null, "Worker", "/var/log/worker", collector));

            Assert.True(service.RemoveReportedModuleFolder(product.Id, "Api", "host-a", Admin).Success);
            Assert.True(service.RemoveReportedModuleFolder(product.Id, "Worker", null, Admin).Success);
            Assert.Empty(service.GetProduct(product.Id).Value.Model.ModuleFolders);
            Assert.Empty(ModuleSourceIds(service, product.Id));

            // Nothing remembers the removal: the next report is taken as a first one.
            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", collector));
            Assert.Null(service.ReportModuleFolder(product.Id, null, "Worker", "/var/log/worker", collector));

            Assert.Equal([("Api", "host-a"), ("Worker", null)], service.GetProduct(product.Id).Value.Model.ModuleFolders.Select(r => (r.Module, r.Host)));
            Assert.Equal(["module:Api@host-a/k0"], ModuleSourceIds(service, product.Id));
            Assert.Contains(_records, r => r.PropertyName == "Reported module folder" && r.OldValue == "" && r.NewValue == "Api on host-a: /var/log/api");
        }

        // The set-aside rule (part 4) is computed from the rows that remain: the row for every host is read again once the
        // module's last per-host row is removed, and stays set aside while another one is left.
        [Fact]
        public async Task RemovingTheLastPerHostRow_PutsTheRowForEveryHostBackIntoEffect()
        {
            var (service, product, collector) = await ProductWithApiModuleAsync();
            Assert.Null(service.ReportModuleFolder(product.Id, null, "Api", "/srv/api", collector));
            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", collector));
            Assert.Null(service.ReportModuleFolder(product.Id, "host-b", "Api", "/var/log/api", collector));

            Assert.True(service.RemoveReportedModuleFolder(product.Id, "Api", "host-a", Admin).Success);
            Assert.Equal(["module:Api@host-b/k0"], ModuleSourceIds(service, product.Id));
            var model = service.GetProduct(product.Id).Value.Model;
            Assert.True(ProductLogsService.IsSetAsideForHosts(model, model.ModuleFolders.Single(r => r.Host is null)));

            Assert.True(service.RemoveReportedModuleFolder(product.Id, "Api", "host-b", Admin).Success);
            model = service.GetProduct(product.Id).Value.Model;
            var everyHost = Assert.Single(model.ModuleFolders);
            Assert.False(ProductLogsService.IsSetAsideForHosts(model, everyHost));
            Assert.Equal(["module:Api/k0"], ModuleSourceIds(service, product.Id));
            Assert.Equal("/srv/api", service.GetProduct(product.Id).Value.EffectiveSources.Single(s => s.ModuleFolder is not null).Source.Path);

            // And the other way round: removing the row for every host leaves the per-host rows as they were.
            Assert.Null(service.ReportModuleFolder(product.Id, "host-c", "Api", "/var/log/api", collector));
            Assert.True(service.RemoveReportedModuleFolder(product.Id, "Api", "", Admin).Success);
            Assert.Equal(["module:Api@host-c/k0"], ModuleSourceIds(service, product.Id));
        }

        [Fact]
        public async Task RemovingARowThatIsNotThere_IsANotFoundNamingIt_AndNothingChanges()
        {
            var (service, product, collector) = await ProductWithApiModuleAsync();
            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", collector));
            Assert.True(service.SetModuleFolders(product.Id, [new LogModuleFolder { Module = "Worker", Folder = "/var/log/worker" }], Admin).Success);
            var before = service.GetProduct(product.Id).Value.Model;
            _records.Clear();

            // Another host, the row for every host (none was reported), another module, and an administrator's row: none is
            // a reported row.
            var otherHost = service.RemoveReportedModuleFolder(product.Id, "Api", "host-b", Admin);
            Assert.Equal(ProductLogsOutcome.NotFound, otherHost.Outcome);
            Assert.Equal($"Product '{product.DisplayName}' has no folder reported by module 'Api' from host 'host-b'.", otherHost.Message);

            var everyHost = service.RemoveReportedModuleFolder(product.Id, "Api", null, Admin);
            Assert.Equal(ProductLogsOutcome.NotFound, everyHost.Outcome);
            Assert.Contains("for every host", everyHost.Message);

            Assert.Equal(ProductLogsOutcome.NotFound, service.RemoveReportedModuleFolder(product.Id, "api", "host-a", Admin).Outcome);
            Assert.Equal(ProductLogsOutcome.NotFound, service.RemoveReportedModuleFolder(product.Id, "Worker", null, Admin).Outcome);

            // An unknown product is the plain not-found; no module is refused; a stale revision is the 409 of every write.
            var unknown = service.RemoveReportedModuleFolder(Guid.NewGuid(), "Api", "host-a", Admin);
            Assert.Equal(ProductLogsOutcome.NotFound, unknown.Outcome);
            Assert.Null(unknown.Message);
            Assert.Equal(ProductLogsOutcome.Invalid, service.RemoveReportedModuleFolder(product.Id, "", "host-a", Admin).Outcome);
            Assert.Equal(ProductLogsOutcome.Invalid, service.RemoveReportedModuleFolder(product.Id, null, "host-a", Admin).Outcome);

            var stale = service.RemoveReportedModuleFolder(product.Id, "Api", "host-a", Admin, before.Revision - 1);
            Assert.Equal(ProductLogsOutcome.Conflict, stale.Outcome);
            Assert.Contains("changed meanwhile", stale.Message);

            Assert.Equal(before, service.GetProduct(product.Id).Value.Model);
            Assert.Empty(_records);
        }

        // An administrator's write is never refused because of what collectors reported (#2118, part 4): it counts the
        // administrator's rows alone, and the composition cuts the total at the cap, the reported rows past it shown not sent.
        [Fact]
        public async Task TheModuleTable_IsTakenWhateverTheReportedRows_AndItsOwnRowsAreComposedFirst()
        {
            var service = CreateService();
            var type = CreateType(service, Unique("type")).Name;
            SetTree(service, type, ModuleOf("Api", 1), ModuleOf("Worker", 1), ModuleOf("Other", 1));
            var product = await AddProductAsync();
            Assert.True(service.SetProductType(product.Id, type, Admin).Success);
            var collector = InitiatorInfo.AsCollector("api-key", false);

            for (var i = 0; i < ProductLogsValidator.MaxKinds - 1; i++)
                Assert.Null(service.ReportModuleFolder(product.Id, $"host-{i}", "Api", "/var/log/api", collector));

            Assert.True(service.SetModuleFolders(product.Id, [new LogModuleFolder { Module = "Worker", Folder = "/var/log/worker" }], Admin).Success);
            Assert.Equal(ProductLogsValidator.MaxKinds, ModuleSourceCount(service, product.Id));

            var taken = service.SetModuleFolders(product.Id,
                [new LogModuleFolder { Module = "Worker", Folder = "/var/log/worker" }, new LogModuleFolder { Module = "Other", Folder = "/var/log/other" }], Admin);
            Assert.True(taken.Success, taken.Message);

            Assert.Equal(ProductLogsValidator.MaxKinds, ModuleSourceCount(service, product.Id));
            var ids = ModuleSourceIds(service, product.Id);
            Assert.Contains("module:Worker/k0", ids);
            Assert.Contains("module:Other/k0", ids);
            Assert.DoesNotContain($"module:Api@host-{ProductLogsValidator.MaxKinds - 2}/k0", ids);
            AssertCutRowsAreNotSent(service, product.Id, type, [$"host-{ProductLogsValidator.MaxKinds - 2}"]);
        }

        // The lock-out of the bot's round 2: an administrator removes their own row of a module that 120 hosts reported.
        [Fact]
        public async Task AnAdministrator_RemovesTheirOverride_Of120ReportedHosts_AndTheCompositionCutsThemAtTheCap()
        {
            var service = CreateService();
            var type = CreateType(service, Unique("type")).Name;
            SetTree(service, type, ModuleOf("Api", 2));
            var product = await AddProductAsync();
            Assert.True(service.SetProductType(product.Id, type, Admin).Success);
            Assert.True(service.SetModuleFolders(product.Id, [new LogModuleFolder { Module = "Api", Folder = "/opt/api" }], Admin).Success);
            var collector = InitiatorInfo.AsCollector("api-key", false);

            for (var i = 0; i < 120; i++)
                Assert.Null(service.ReportModuleFolder(product.Id, $"host-{i}", "Api", "/var/log/api", collector));

            Assert.Equal(2, ModuleSourceCount(service, product.Id));

            var removed = service.SetModuleFolders(product.Id, [], Admin);
            Assert.True(removed.Success, removed.Message);
            Assert.DoesNotContain(service.GetProduct(product.Id).Value.Model.ModuleFolders, r => !r.IsReported);

            Assert.Equal(ProductLogsValidator.MaxKinds, ModuleSourceCount(service, product.Id));
            Assert.Equal(Enumerable.Range(0, 50).Select(i => $"host-{i}"),
                service.GetProduct(product.Id).Value.EffectiveSources.Where(s => s.ModuleFolder is not null).Select(s => s.ModuleFolder.Host).Distinct());
            AssertCutRowsAreNotSent(service, product.Id, type, [.. Enumerable.Range(50, 70).Select(i => $"host-{i}")]);
        }

        [Fact]
        public async Task TheTypesTree_IsTakenWhateverTheReportedRows_AndTheCompositionCutsThemAtTheCap()
        {
            var service = CreateService();
            var type = CreateType(service, Unique("type")).Name;
            SetTree(service, type, ModuleOf("Api", 1), ModuleOf("Worker", 0));
            var product = await AddProductAsync();
            Assert.True(service.SetProductType(product.Id, type, Admin).Success);
            var collector = InitiatorInfo.AsCollector("api-key", false);

            for (var i = 0; i < ProductLogsValidator.MaxKinds / 2; i++)
                Assert.Null(service.ReportModuleFolder(product.Id, $"host-{i}", "Api", "/var/log/api", collector));

            Assert.True(service.SetModuleFolders(product.Id, [new LogModuleFolder { Module = "Worker", Folder = "/var/log/worker" }], Admin).Success);

            SetTree(service, type, ModuleOf("Api", 2), ModuleOf("Worker", 0));
            Assert.Equal(ProductLogsValidator.MaxKinds, ModuleSourceCount(service, product.Id));

            var taken = service.SetTypeModules(type, [ModuleOf("Api", 2), ModuleOf("Worker", 1)], [], null, Admin);
            Assert.True(taken.Success, taken.Message);
            Assert.Single(service.GetProductType(type).Value.Modules[1].Kinds);

            Assert.Equal(ProductLogsValidator.MaxKinds, ModuleSourceCount(service, product.Id));
            Assert.Contains("module:Worker/k0", ModuleSourceIds(service, product.Id));

            // The administrator's row comes first, so the last kind of the last reported row is the one cut.
            var cut = $"module:Api@host-{ProductLogsValidator.MaxKinds / 2 - 1}/k1";
            Assert.Equal([cut], ProductLogsService.ModuleSourcesOverCap(service.GetProduct(product.Id).Value.Model, service.GetProductType(type).Value));
            Assert.DoesNotContain(cut, ModuleSourceIds(service, product.Id));
        }

        // The lock-out of the bot's round 2: 150 hosts reported while the product had no type.
        [Fact]
        public async Task TheProductsType_IsTakenAfter150ReportsWithoutAType_AndTheCompositionCutsThemAtTheCap()
        {
            var service = CreateService();
            var type = CreateType(service, Unique("type")).Name;
            SetTree(service, type, ModuleOf("Api", 1));
            var product = await AddProductAsync();
            var collector = InitiatorInfo.AsCollector("api-key", false);

            // Without a type a product's rows generate nothing, so they are taken.
            for (var i = 0; i < 150; i++)
                Assert.Null(service.ReportModuleFolder(product.Id, $"host-{i}", "Api", "/var/log/api", collector));

            var typed = service.SetProductType(product.Id, type, Admin);
            Assert.True(typed.Success, typed.Message);
            Assert.Equal(type, service.GetProduct(product.Id).Value.Model.ProductType);

            Assert.Equal(ProductLogsValidator.MaxKinds, ModuleSourceCount(service, product.Id));
            AssertCutRowsAreNotSent(service, product.Id, type, [.. Enumerable.Range(ProductLogsValidator.MaxKinds, 50).Select(i => $"host-{i}")]);

            // A report past the cap is still refused: the collector's own check is unchanged.
            Assert.Contains("module sources", service.ReportModuleFolder(product.Id, "one-more", "Api", "/var/log/api", collector));
        }

        private static IReadOnlyList<string> ModuleSourceIds(ProductLogsService service, Guid productId) =>
            [.. service.GetProduct(productId).Value.EffectiveSources.Where(s => s.ModuleFolder is not null).Select(s => s.Source.Id)];

        // The rows of exactly these hosts are cut by the composition, and shown not sent for it; no other row is.
        private static void AssertCutRowsAreNotSent(ProductLogsService service, Guid productId, string type, IReadOnlyList<string> cutHosts)
        {
            var model = service.GetProduct(productId).Value.Model;
            var states = ModuleLogStates.Of(model, service.GetProductType(type).Value, null);
            var overCap = states.Where(s => s.Detail?.Contains($"more than {ProductLogsValidator.MaxKinds} module sources") == true).ToList();

            Assert.Equal(cutHosts, overCap.Select(s => s.Row.Host));
            Assert.All(overCap, s => Assert.Equal(ModuleLogState.NotSent, s.State));
        }


        private ProductLogsService CreateService()
        {
            var service = new ProductLogsService(_database, _valuesCache, _journal.Object, new UnconfiguredLogStore());
            _services.Add(service);
            return service;
        }

        private static LogProductType CreateType(ProductLogsService service, string name)
        {
            var result = service.CreateType(name, null, Admin);
            Assert.True(result.Success, result.Message);
            return result.Value;
        }

        private static LogParsingRule Rule(params LogRuleStep[] steps) => new() { Steps = steps };

        private static LogSource EventLog(string id, params string[] channels) =>
            new() { Id = id, Kind = LogSourceKind.WindowsEventLog, Channels = channels, Module = "windows", LogKind = "events" };

        private async Task<ProductModel> AddProductAsync(Guid? folder = null)
        {
            var product = await _valuesCache.AddProductAsync(Unique("product"), Guid.Empty);

            if (folder is not null)
            {
                var result = await _valuesCache.UpdateProductAsync(new ProductUpdate { Id = product.Id, FolderId = folder, Initiator = Admin }, default);
                Assert.True(result.IsOk, result.Error);
            }

            return product;
        }

        private Task<HSMCommon.TaskResult.TaskResult> RenameAsync(ProductModel product, string name) =>
            _valuesCache.UpdateProductAsync(new ProductUpdate { Id = product.Id, Name = name, Initiator = Admin }, default);

        private async Task RemoveAsync(ProductModel product)
        {
            await _valuesCache.RemoveProductAsync(product.Id, Admin);
            Assert.Null(_valuesCache.GetProduct(product.Id));
        }

        private static string Unique(string prefix) => $"{prefix}_{Guid.NewGuid():N}";


        private sealed class FakeStore(LogTenant tenant, params (string Name, long Lines)[] values) : ILogStoreNameSource
        {
            public bool IsConfigured => true;

            public IReadOnlyList<LogTenant> Tenants => [tenant];

            public Task<IReadOnlyList<StoreNameValue>> GetNameValuesAsync(LogTenant asked, TimeSpan window, CancellationToken token) =>
                Task.FromResult<IReadOnlyList<StoreNameValue>>(asked == tenant ? [.. values.Select(v => new StoreNameValue(v.Name, v.Lines))] : []);
        }
    }
}
