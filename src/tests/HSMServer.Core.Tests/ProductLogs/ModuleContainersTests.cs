using HSMDatabase.AccessManager.DatabaseEntities.ProductLogs;
using HSMServer.Core.ProductLogs;
using System;
using System.Linq;
using System.Text.Json;
using Xunit;
using LogModel = HSMServer.Core.ProductLogs.ProductLogs;

namespace HSMServer.Core.Tests.ProductLogs
{
    /// <summary>
    /// The containers of a product's modules and the container categories of a type (#2118, server 3.46.18): the checks of
    /// a write and the stored rows.
    /// </summary>
    public sealed class ModuleContainersTests
    {
        private static ProductLogsValidator.Errors Check(params LogModuleContainer[] containers)
        {
            var errors = new ProductLogsValidator.Errors();
            ProductLogsValidator.NormalizeModuleContainers(containers, errors);
            return errors;
        }

        private static LogModuleContainer Exact(string module, string name) => new() { Module = module, Name = name };

        private static LogModuleContainer Prefix(string module, string name) => new() { Module = module, Name = name, Prefix = true };


        // === The containers of a product's modules ===

        [Fact]
        public void ContainersOfDifferentNames_InOneModuleOrMany_AreTaken()
        {
            Assert.False(Check(
                Exact("api", "shop-api"),
                Exact("api", "shop-api-2"),
                Prefix("worker", "shop-worker-"),
                Exact("content", "shop-content-writer"),
                Exact("content", "shop-content-writer-critic"),
                Prefix("db", "shop-db.")).Any);
        }

        [Theory]
        [InlineData("api", "worker")]
        [InlineData("api", "api")]
        public void TheSameNameTwice_IsRefused_NamingBothModules(string first, string second)
        {
            var errors = Check(Exact(first, "shop-api"), Exact(second, "shop-api")).ToDictionary();

            var message = Assert.Single(Assert.Single(errors, e => e.Key == "containers[1].name").Value);
            Assert.Contains($"'{first}'", message);
            Assert.Contains($"'{second}'", message);
            Assert.Contains("(containers[0])", message);
        }

        [Fact]
        public void APrefixCoveringAnotherEntrysName_IsRefused_EitherWay()
        {
            Assert.Contains("containers[1].name", Check(Exact("api", "shop-api"), Prefix("worker", "shop-")).ToDictionary().Keys);
            Assert.Contains("containers[1].name", Check(Prefix("worker", "shop-"), Exact("api", "shop-api")).ToDictionary().Keys);
            Assert.Contains("containers[1].name", Check(Prefix("worker", "shop-"), Prefix("api", "shop-a")).ToDictionary().Keys);
            Assert.Contains("containers[1].name", Check(Prefix("worker", "shop-a"), Prefix("api", "shop-")).ToDictionary().Keys);
            Assert.Contains("containers[1].name", Check(Exact("api", "shop-"), Prefix("worker", "shop-")).ToDictionary().Keys);
        }

        [Fact]
        public void AnExactNameStartingWithAnother_IsNotCoveredByIt()
        {
            // As an exact entry, shop-content names that container only, never shop-content-critic.
            Assert.False(Check(Exact("content", "shop-content"), Exact("critic", "shop-content-critic")).Any);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("-shop")]
        [InlineData("shop api")]
        [InlineData("shop/api")]
        [InlineData("SECRET[x]")]
        [InlineData("dead42")]
        [InlineData("shop-api\n")]
        [InlineData("dead42\n")]
        public void ANameThatIsNotAContainerName_IsRefused(string name)
        {
            Assert.Contains("containers[0].name", Check(Exact("api", name)).ToDictionary().Keys);
        }

        [Fact]
        public void ANameOf128_IsTaken_And129IsNot()
        {
            Assert.False(Check(Exact("api", "s" + new string('x', 127))).Any);
            Assert.True(Check(Exact("api", "s" + new string('x', 128))).Any);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("bad module")]
        [InlineData("api\n")]
        public void AModuleNamedAsNoModuleIs_IsRefused(string module)
        {
            Assert.Contains("containers[0].module", Check(Exact(module, "shop-api")).ToDictionary().Keys);
        }

        [Fact]
        public void ANullEntry_AndMoreThanTheCap_AreRefused()
        {
            Assert.Contains("containers[0]", Check([null]).ToDictionary().Keys);

            var many = Enumerable.Range(0, ProductLogsValidator.MaxModuleContainers + 1).Select(i => Exact("api", $"shop-api-{i}")).ToArray();
            Assert.Contains("containers", Check(many).ToDictionary().Keys);
            Assert.False(Check([.. many.Take(ProductLogsValidator.MaxModuleContainers)]).Any);
        }


        // === Container categories of a type ===

        private static ProductLogsValidator.Errors CheckTree(params LogTypeKind[] kinds)
        {
            var errors = new ProductLogsValidator.Errors();
            ProductLogsValidator.CheckTypeModules([new LogTypeModule { Name = "api", Kinds = kinds }], [], errors);
            return errors;
        }

        [Fact]
        public void AContainerCategory_NeedsNoMask_AndAFileCategoryStillDoes()
        {
            Assert.False(CheckTree(new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container }).Any);
            Assert.False(CheckTree(new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container, Mask = "not a mask/.." }).Any);
            Assert.Contains("modules[0].kinds[0].mask", CheckTree(new LogTypeKind { Name = "info" }).ToDictionary().Keys);
        }

        [Fact]
        public void AModule_HasAtMostOneContainerCategory_BesideAnyFileCategories()
        {
            Assert.False(CheckTree(
                new LogTypeKind { Name = "info", Mask = "*.log" },
                new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container }).Any);

            var errors = CheckTree(
                new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container },
                new LogTypeKind { Name = "info", Mask = "*.log" },
                new LogTypeKind { Name = "err", ReadsFrom = LogKindReadsFrom.Container }).ToDictionary();

            Assert.Equal(["modules[0].kinds[2].readsFrom"], errors.Keys);
        }

        [Fact]
        public void AKindNameTakenByAFileCategory_IsRefusedForAContainerCategory()
        {
            Assert.Contains("modules[0].kinds[1].name", CheckTree(
                new LogTypeKind { Name = "out", Mask = "*.log" },
                new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container }).ToDictionary().Keys);
        }

        [Fact]
        public void ACategoryNameEndingWithALineFeed_IsRefused()
        {
            Assert.Contains("modules[0].kinds[0].name", CheckTree(new LogTypeKind { Name = "out\n", ReadsFrom = LogKindReadsFrom.Container }).ToDictionary().Keys);
        }

        [Fact]
        public void AnUnknownReadsFrom_IsRefused()
        {
            Assert.Contains("modules[0].kinds[0].readsFrom", CheckTree(new LogTypeKind { Name = "out", ReadsFrom = (LogKindReadsFrom)7 }).ToDictionary().Keys);
        }


        // === The stored rows ===

        [Fact]
        public void ARowWithoutContainers_IsStoredWithoutTheirMembers_AsBefore()
        {
            var product = JsonSerializer.Serialize(ProductLogsEntityMapper.ToEntity(new LogModel
            {
                ProductId = Guid.NewGuid(),
                ModuleFolders = [new LogModuleFolder { Module = "api", Folder = "/srv/shop/api" }],
            }));
            var type = JsonSerializer.Serialize(ProductLogsEntityMapper.ToEntity(ModuleFolderPathTests.TypeWithTree()));

            Assert.DoesNotContain("ModuleContainers", product);
            Assert.DoesNotContain("ContainerKinds", type);
        }

        [Fact]
        public void ARowStoredBeforeContainers_ReadsAsFileCategoriesAndNoContainers()
        {
            var product = ProductLogsEntityMapper.FromEntity(JsonSerializer.Deserialize<ProductLogsEntity>(
                """{"ProductId":"0a1b2c3d-4e5f-4071-8293-a4b5c6d7e8f9","ProductType":"shop","Names":[],"Sources":[],"DisabledTypeSourceIds":[],"ModuleFolders":[{"Module":"api","Folder":"/srv/shop/api","Origin":0,"Host":null,"Kinds":null}],"Revision":3}"""));
            var type = ProductLogsEntityMapper.FromEntity(JsonSerializer.Deserialize<LogProductTypeEntity>(
                """{"Name":"shop","Description":null,"Sources":[],"ParsingRules":[],"MaskingRules":[],"ClassRoutes":[],"DefaultClass":null,"Modules":[{"Name":"api","Kinds":[{"Name":"info","Mask":"*.log","Parsing":null}]}],"Parsings":null,"SwitchedOffKinds":null,"Revision":2}"""));

            Assert.Empty(product.ModuleContainers);
            Assert.Equal(LogKindReadsFrom.Files, Assert.Single(Assert.Single(type.Modules).Kinds).ReadsFrom);
        }

        [Fact]
        public void ContainersAndContainerCategories_RoundTripThroughTheRows()
        {
            var entered = new DateTime(2026, 12, 15, 10, 30, 0, DateTimeKind.Utc);
            var model = new LogModel
            {
                ProductId = Guid.NewGuid(),
                ModuleContainers = [new LogModuleContainer { Module = "api", Name = "shop-api", EnteredAt = entered }, new LogModuleContainer { Module = "worker", Name = "shop-worker-", Prefix = true, EnteredAt = entered.AddDays(1) }],
            };
            var type = ModuleFolderPathTests.TypeWithTree() with
            {
                Modules = [new LogTypeModule { Name = "api", Kinds = [new LogTypeKind { Name = "info", Mask = "*.log" }, new LogTypeKind { Name = "out", Parsing = "api-json", ReadsFrom = LogKindReadsFrom.Container }] }],
            };

            var productRow = JsonSerializer.Serialize(ProductLogsEntityMapper.ToEntity(model));
            var typeRow = JsonSerializer.Serialize(ProductLogsEntityMapper.ToEntity(type));

            // A server before them would read the container category as a file category without a mask: it is stored apart.
            Assert.Contains("\"Kinds\":[{\"Name\":\"info\",\"Mask\":\"*.log\",\"Parsing\":null}],\"ContainerKinds\":[{\"Name\":\"out\",\"Mask\":null,\"Parsing\":\"api-json\"}]", typeRow);

            Assert.Equal(model.ModuleContainers, ProductLogsEntityMapper.FromEntity(JsonSerializer.Deserialize<ProductLogsEntity>(productRow)).ModuleContainers);
            Assert.Equal(type.Modules.Single().Kinds, ProductLogsEntityMapper.FromEntity(JsonSerializer.Deserialize<LogProductTypeEntity>(typeRow)).Modules.Single().Kinds);
        }
    }
}
