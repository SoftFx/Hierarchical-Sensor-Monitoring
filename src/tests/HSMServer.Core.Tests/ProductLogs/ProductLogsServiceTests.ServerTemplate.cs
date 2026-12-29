using System;
using System.Linq;
using System.Threading.Tasks;
using HSMCommon.Constants;
using HSMServer.Core.DataLayer;
using HSMDatabase.AccessManager.DatabaseEntities.ProductLogs;
using HSMServer.Core.Model;
using HSMServer.Core.ProductLogs;
using Moq;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    // The built-in template of the server's own log (#2034, owner 2026-12-29).
    public sealed partial class ProductLogsServiceTests
    {
        [Fact]
        public void TheServerTemplate_IsOneThePageCouldWrite_AndReadsTheShippedContainer()
        {
            var type = CreateService().GetProductType(ProductLogsService.ServerTemplateName).Value;
            Assert.Null(ProductLogsValidator.CheckTemplateName(type.Name));

            var errors = new ProductLogsValidator.Errors();
            ProductLogsValidator.CheckTypeModules(type.Modules, type.Parsings, errors);
            Assert.False(errors.Any, errors.ToString());

            var module = Assert.Single(ProductLogsService.TemplateModules(type));
            Assert.Equal((ProductLogsService.ServerModuleName, true, ProductLogsService.ServerContainerName), (module.Name, module.Docker, module.Place));
            Assert.NotNull(Assert.Single(module.Sources).Vrl);
            Assert.InRange(Assert.Single(type.Modules).DefaultContainer.EnteredAt, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow);
        }

        // A new server: the self-monitoring product is made after the service has started.
        [Fact]
        public async Task ANewSelfMonitoringProduct_GetsTheTemplate_AndNoOtherProductDoes()
        {
            var service = CreateService();
            var other = await AddProductAsync();
            var self = await SelfMonitoringAsync();

            Assert.Equal(ProductLogsService.ServerTemplateName, TemplateOf(service, self));
            Assert.Null(TemplateOf(service, other));
        }

        // An updated server: the product was there first. An administrator's later choice stays, after a restart too.
        [Fact]
        public async Task AnExistingSelfMonitoringProduct_GetsTheTemplateOnce()
        {
            var self = await SelfMonitoringAsync();
            var service = CreateService();
            Assert.Equal(ProductLogsService.ServerTemplateName, TemplateOf(service, self));

            Assert.True(service.SetProductType(self.Id, null, Admin).Success);
            Assert.Null(TemplateOf(CreateService(), self));

            // Another write of the settings keeps the record.
            Assert.True(service.SetGlobalMasking([new LogMaskingRule { Id = "pw", Kind = LogMaskingKind.JsonKeys, Keys = ["password"] }], Admin).Success);
            Assert.True(service.DeleteType(ProductLogsService.ServerTemplateName, Admin).Success);
            Assert.False(CreateService().GetProductType(ProductLogsService.ServerTemplateName).Success);
        }

        [Fact]
        public async Task ASelfMonitoringProductWithATemplate_KeepsIt()
        {
            var self = await SelfMonitoringAsync();
            _databaseCoreManager.DatabaseCore.PutLogProductType(new LogProductTypeEntity { Name = "Mine template" });
            _databaseCoreManager.DatabaseCore.PutProductLogs(new ProductLogsEntity { ProductId = self.Id, ProductType = "Mine template" });

            var service = CreateService();

            Assert.Equal("Mine template", TemplateOf(service, self));
            Assert.True(service.GetProductType(ProductLogsService.ServerTemplateName).Success);
        }


        // A template an administrator made under the name (the own template of a product "HSM Server", say) reads something else.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnAdministratorsTemplateOfTheSameName_IsNotGiven(bool productFirst)
        {
            _databaseCoreManager.DatabaseCore.PutLogProductType(new LogProductTypeEntity { Name = ProductLogsService.ServerTemplateName });
            var self = productFirst ? await SelfMonitoringAsync() : null;
            var service = CreateService();
            self ??= await SelfMonitoringAsync();

            Assert.Null(TemplateOf(service, self));
            Assert.Empty(service.GetProductType(ProductLogsService.ServerTemplateName).Value.Modules);
        }

        // The assignment is refused once: the next start makes it, whether the product was there before the server or not.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ARefusedAssignment_IsMadeAtTheNextStart(bool productFirst)
        {
            var real = _databaseCoreManager.DatabaseCore;
            var self = productFirst ? await SelfMonitoringAsync() : null;
            var database = new Mock<IDatabaseCore>();
            database.Setup(d => d.GetAllLogProductTypes()).Returns(real.GetAllLogProductTypes());
            database.Setup(d => d.GetAllProductLogs()).Returns(real.GetAllProductLogs());
            database.Setup(d => d.GetAllFolderLogTenants()).Returns(real.GetAllFolderLogTenants());
            database.Setup(d => d.PutLogProductType(It.IsAny<LogProductTypeEntity>())).Callback<LogProductTypeEntity>(real.PutLogProductType);
            database.Setup(d => d.PutLogSettings(It.IsAny<LogSettingsEntity>())).Callback<LogSettingsEntity>(real.PutLogSettings);
            database.Setup(d => d.PutProductLogs(It.IsAny<ProductLogsEntity>())).Throws(new InvalidOperationException("the disk is full"));

            using (var refused = new ProductLogsService(database.Object, _valuesCache, _journal.Object, new UnconfiguredLogStore()))
            {
                self ??= await SelfMonitoringAsync();
                Assert.Null(TemplateOf(refused, self));
            }

            Assert.Equal(ProductLogsService.ServerTemplateName, TemplateOf(CreateService(), self));
        }


        private static string TemplateOf(ProductLogsService service, ProductModel product) => service.GetProduct(product.Id).Value.Model.ProductType;

        private Task<ProductModel> SelfMonitoringAsync() => _valuesCache.AddProductAsync(CommonConstants.SelfMonitoringProductName, Guid.Empty);
    }
}
