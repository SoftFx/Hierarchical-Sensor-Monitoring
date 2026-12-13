using HSMServer.Core.ProductLogs;
using HSMServer.Core.Tests.Infrastructure;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    // What to read has one owner (#2118): the type when the product has one, else the product. A product's own sources
    // move into its type (MoveSourcesToType), or into a type made from it (MakeTypeFromProduct), under the same ids.
    public sealed partial class ProductLogsServiceTests
    {
        private static readonly LogSource OwnJournal = new()
        {
            Id = "a1b2c3d4e5f6478899aabbccddeeff00", Kind = LogSourceKind.Journal, Module = "journal", LogKind = "ssh", Units = ["ssh.service"],
        };

        private static readonly LogSource OwnFolder = new()
        {
            Id = "b1b2c3d4e5f6478899aabbccddeeff00", Kind = LogSourceKind.Folder, Module = "app", LogKind = "all", Path = "/srv/app-logs",
            Include = ["app.txt", "Archives/app*.zip"],
        };

        private static readonly LogSource ListedContainers = new()
        {
            Id = LogSource.ConventionContainersId, Kind = LogSourceKind.Containers, Origin = LogSourceOrigin.Convention, IncludeNames = ["web-"],
        };


        // === Make a type from a product ===

        [Fact]
        public async Task MakeType_FromAProductWithoutOne_MovesItsOwnSourcesUnderTheSameIds_AndKeepsTheConventionEntries()
        {
            var service = CreateService();
            var product = await AddProductAsync();
            var set = service.SetProductSources(product.Id, [ListedContainers, OwnJournal, OwnFolder], null, Admin);
            Assert.True(set.Success, set.Message);
            _records.Clear();

            var name = Unique("made").ToLowerInvariant();
            var made = service.MakeTypeFromProduct(product.Id, name, "Made from a product", Admin, set.Value.Model.Revision);

            Assert.True(made.Success, made.Message);
            Assert.Equal(name, made.Value.Model.ProductType);
            Assert.Equal([LogSource.ConventionContainersId], made.Value.Model.Sources.Select(s => s.Id));

            var type = service.GetProductType(name).Value;
            Assert.Equal([OwnJournal, OwnFolder], type.Sources);
            Assert.Equal("Made from a product", type.Description);
            Assert.Equal(1, type.Revision);

            // The effective sources are the same ones, in the same order.
            Assert.Equal(set.Value.EffectiveSources.Select(s => s.Source), made.Value.EffectiveSources.Select(s => s.Source));
            Assert.Equal([false, false, true, true], made.Value.EffectiveSources.Select(s => s.FromProductType));

            Assert.Contains(_records, r => r.PropertyName == "Product type" && r.NewValue == name && r.ProductId == product.Id.ToString());
            Assert.Contains(_records, r => r.PropertyName == $"Log source {OwnJournal.Id}" && r.OldValue == "" && r.ProductId is null);
            Assert.Contains(_records, r => r.PropertyName == $"Log source {OwnJournal.Id}" && r.NewValue == "" && r.ProductId == product.Id.ToString());
        }

        [Fact]
        public async Task MakeType_OfAProductWithAType_ANameTaken_OrAnOlderRevision_IsRefused_AndChangesNothing()
        {
            var service = CreateService();
            var typed = await AddProductAsync();
            var typeless = await AddProductAsync();
            var existing = Unique("type").ToLowerInvariant();
            Assert.True(service.CreateType(existing, null, Admin).Success);
            Assert.True(service.SetProductType(typed.Id, existing, Admin).Success);
            var set = service.SetProductSources(typeless.Id, [OwnJournal], null, Admin);
            Assert.True(set.Success, set.Message);

            Assert.Equal(ProductLogsOutcome.Invalid, service.MakeTypeFromProduct(typed.Id, Unique("t").ToLowerInvariant(), null, Admin).Outcome);
            Assert.Equal(ProductLogsOutcome.Conflict, service.MakeTypeFromProduct(typeless.Id, existing, null, Admin).Outcome);
            Assert.Equal(ProductLogsOutcome.Invalid, service.MakeTypeFromProduct(typeless.Id, "Not A Name", null, Admin).Outcome);

            var name = Unique("t").ToLowerInvariant();
            Assert.Equal(ProductLogsOutcome.Conflict, service.MakeTypeFromProduct(typeless.Id, name, null, Admin, set.Value.Model.Revision - 1).Outcome);
            Assert.Equal(ProductLogsOutcome.NotFound, service.GetProductType(name).Outcome);
            Assert.Equal([OwnJournal], service.GetProduct(typeless.Id).Value.Model.Sources);
        }

        [Fact]
        public async Task MakeType_AProductWriteTheDatabaseRefuses_RemovesTheNewTypeAgain()
        {
            var service = CreateService();
            var product = await AddProductAsync();
            Assert.True(service.SetProductSources(product.Id, [OwnJournal], null, Admin).Success);
            var name = Unique("made").ToLowerInvariant();

            _database.ShouldFailProductLogsOp = op => op == nameof(FailingDatabaseCore.PutProductLogs);
            var made = service.MakeTypeFromProduct(product.Id, name, null, Admin);
            _database.ShouldFailProductLogsOp = null;

            Assert.Equal(ProductLogsOutcome.Conflict, made.Outcome);
            Assert.Equal(ProductLogsOutcome.NotFound, service.GetProductType(name).Outcome);
            Assert.Null(service.GetProduct(product.Id).Value.Model.ProductType);
            Assert.Equal([OwnJournal], service.GetProduct(product.Id).Value.Model.Sources);

            // Nothing stored either: a new service reads no such type.
            Assert.Equal(ProductLogsOutcome.NotFound, CreateService().GetProductType(name).Outcome);
        }


        // === Move the own sources into the type ===

        [Fact]
        public async Task MoveToType_PutsTheOwnSourcesFirstInTheType_AndASecondRunChangesNothing()
        {
            var service = CreateService();
            var product = await AddProductAsync();
            var type = Unique("type").ToLowerInvariant();
            var shared = new LogSource { Id = "shared", Kind = LogSourceKind.Folder, Path = "/opt/shared/logs", Include = ["*.log"], Module = "shared", LogKind = "main" };
            Assert.True(service.CreateType(type, null, Admin).Success);
            var typeSet = service.SetTypeSources(type, [shared], Admin);
            Assert.True(typeSet.Success, typeSet.Message + string.Join("; ", typeSet.Errors?.Select(e => $"{e.Key}: {string.Join(", ", e.Value)}") ?? []));
            Assert.True(service.SetProductType(product.Id, type, Admin).Success);
            var set = service.SetProductSources(product.Id, [OwnJournal, ListedContainers, OwnFolder], null, Admin);
            Assert.True(set.Success, set.Message);

            var moved = service.MoveSourcesToType(product.Id, Admin, set.Value.Model.Revision, set.Value.ProductTypeRevision);

            Assert.True(moved.Success, moved.Message);
            Assert.Equal([ListedContainers], moved.Value.Model.Sources);
            Assert.Equal([OwnJournal, OwnFolder, shared], service.GetProductType(type).Value.Sources);
            // The same effective sources; a convention entry listed between own sources now comes before them.
            Assert.Equal(set.Value.EffectiveSources.Select(s => s.Source.Id).Order(), moved.Value.EffectiveSources.Select(s => s.Source.Id).Order());

            var again = service.MoveSourcesToType(product.Id, Admin, moved.Value.Model.Revision, moved.Value.ProductTypeRevision);

            Assert.True(again.Success, again.Message);
            Assert.Equal(moved.Value.Model.Revision, again.Value.Model.Revision);
            Assert.Equal(moved.Value.ProductTypeRevision, again.Value.ProductTypeRevision);
        }

        [Fact]
        public async Task MoveToType_WithoutAType_AnIdTheTypeHas_OrAnOlderTypeRevision_IsRefused()
        {
            var service = CreateService();
            var typeless = await AddProductAsync();
            Assert.True(service.SetProductSources(typeless.Id, [OwnJournal], null, Admin).Success);
            Assert.Equal(ProductLogsOutcome.Invalid, service.MoveSourcesToType(typeless.Id, Admin).Outcome);

            var product = await AddProductAsync();
            var type = Unique("type").ToLowerInvariant();
            Assert.True(service.CreateType(type, null, Admin).Success);
            Assert.True(service.SetTypeSources(type, [OwnJournal with { Units = ["other.service"] }], Admin).Success);
            Assert.True(service.SetProductType(product.Id, type, Admin).Success);
            var set = service.SetProductSources(product.Id, [OwnJournal], null, Admin);
            Assert.True(set.Success, set.Message);

            var clash = service.MoveSourcesToType(product.Id, Admin);
            Assert.Equal(ProductLogsOutcome.Invalid, clash.Outcome);
            Assert.Contains(OwnJournal.Id, clash.Errors["sources"].Single());

            Assert.Equal(ProductLogsOutcome.Conflict, service.MoveSourcesToType(product.Id, Admin, null, set.Value.ProductTypeRevision - 1).Outcome);
            Assert.Equal([OwnJournal], service.GetProduct(product.Id).Value.Model.Sources);
        }

        [Fact]
        public async Task MoveToType_AProductWriteTheDatabaseRefuses_PutsTheTypeBackAsItWas()
        {
            var service = CreateService();
            var product = await AddProductAsync();
            var type = Unique("type").ToLowerInvariant();
            Assert.True(service.CreateType(type, null, Admin).Success);
            Assert.True(service.SetProductType(product.Id, type, Admin).Success);
            Assert.True(service.SetProductSources(product.Id, [OwnJournal], null, Admin).Success);
            var before = service.GetProductType(type).Value;

            _database.ShouldFailProductLogsOp = op => op == nameof(FailingDatabaseCore.PutProductLogs);
            var moved = service.MoveSourcesToType(product.Id, Admin);
            _database.ShouldFailProductLogsOp = null;

            Assert.Equal(ProductLogsOutcome.Conflict, moved.Outcome);
            Assert.Equal(before, service.GetProductType(type).Value);
            var stored = CreateService().GetProductType(type).Value;
            Assert.Equal(before.Revision, stored.Revision);
            Assert.Empty(stored.Sources);
            Assert.Equal([OwnJournal], service.GetProduct(product.Id).Value.Model.Sources);
        }

        // The product write fails and the type cannot be put back either: the type keeps the copies, the product its own
        // sources under the same ids, each read once (from the product), no rollback is journaled, and the answer names the type.
        [Fact]
        public async Task MoveToType_AProductWriteRefused_AndATypeThatCannotBePutBack_ReadsEachSourceOnce_AndNamesTheType()
        {
            var service = CreateService();
            var product = await AddProductAsync();
            var type = Unique("type").ToLowerInvariant();
            Assert.True(service.CreateType(type, null, Admin).Success);
            Assert.True(service.SetProductType(product.Id, type, Admin).Success);
            Assert.True(service.SetProductSources(product.Id, [OwnJournal, OwnFolder], null, Admin).Success);
            _records.Clear();

            var typeWrites = 0;
            _database.ShouldFailProductLogsOp = op => op == nameof(FailingDatabaseCore.PutProductLogs) ||
                (op == nameof(FailingDatabaseCore.PutLogProductType) && ++typeWrites > 1);
            var moved = service.MoveSourcesToType(product.Id, Admin);
            _database.ShouldFailProductLogsOp = null;

            Assert.Equal(ProductLogsOutcome.Conflict, moved.Outcome);
            Assert.Contains($"'{type}' could not be put back", moved.Message);
            Assert.Contains(OwnJournal.Id, moved.Message);

            Assert.Equal([OwnJournal, OwnFolder], service.GetProductType(type).Value.Sources);
            Assert.Equal([OwnJournal.Id, OwnFolder.Id], CreateService().GetProductType(type).Value.Sources.Select(s => s.Id));

            var view = service.GetProduct(product.Id).Value;
            Assert.Equal([OwnJournal, OwnFolder], view.Model.Sources);
            Assert.False(Assert.Single(view.EffectiveSources, e => e.Source.Id == OwnJournal.Id).FromProductType);
            Assert.False(Assert.Single(view.EffectiveSources, e => e.Source.Id == OwnFolder.Id).FromProductType);

            // The move's type write is journaled; no rollback of it, as there was none.
            Assert.Contains(_records, r => r.PropertyName == $"Log source {OwnJournal.Id}" && r.OldValue == "" && r.ProductId is null);
            Assert.DoesNotContain(_records, r => r.PropertyName == $"Log source {OwnJournal.Id}" && r.NewValue == "" && r.ProductId is null);
        }

        [Fact]
        public async Task MakeType_AProductWriteRefused_AndATypeThatCannotBeRemoved_LeavesTheProductWithoutIt_AndNamesTheType()
        {
            var service = CreateService();
            var product = await AddProductAsync();
            Assert.True(service.SetProductSources(product.Id, [OwnJournal], null, Admin).Success);
            var name = Unique("made").ToLowerInvariant();
            _records.Clear();

            _database.ShouldFailProductLogsOp = op => op is nameof(FailingDatabaseCore.PutProductLogs) or nameof(FailingDatabaseCore.RemoveLogProductType);
            var made = service.MakeTypeFromProduct(product.Id, name, null, Admin);
            _database.ShouldFailProductLogsOp = null;

            Assert.Equal(ProductLogsOutcome.Conflict, made.Outcome);
            Assert.Contains($"'{name}' made for it could not be removed again", made.Message);

            Assert.Equal([OwnJournal], service.GetProductType(name).Value.Sources);
            var view = service.GetProduct(product.Id).Value;
            Assert.Null(view.Model.ProductType);
            Assert.Single(view.EffectiveSources, e => e.Source.Id == OwnJournal.Id);
            Assert.DoesNotContain(_records, r => r.PropertyName == "Product type" && r.OldValue == name && r.NewValue == "");
        }

        [Fact]
        public async Task MoveToType_IntoATypeOtherProductsHave_IsRefused_SoNoHostReadsAHostWideSourceTwice()
        {
            var service = CreateService();
            var a = await AddProductAsync();
            var b = await AddProductAsync();
            var type = Unique("type").ToLowerInvariant();
            Assert.True(service.CreateType(type, null, Admin).Success);
            Assert.True(service.SetProductType(a.Id, type, Admin).Success);
            Assert.True(service.SetProductType(b.Id, type, Admin).Success);
            Assert.True(service.SetProductSources(a.Id, [OwnJournal], null, Admin).Success);

            var moved = service.MoveSourcesToType(a.Id, Admin);

            Assert.Equal(ProductLogsOutcome.Conflict, moved.Outcome);
            Assert.Contains(b.DisplayName, moved.Message);
            Assert.Empty(service.GetProductType(type).Value.Sources);
            Assert.DoesNotContain(service.GetProduct(b.Id).Value.EffectiveSources, s => s.Source.Id == OwnJournal.Id);
            Assert.Equal([OwnJournal], service.GetProduct(a.Id).Value.Model.Sources);
        }
    }
}
