using HSMDatabase.AccessManager;
using HSMDatabase.AccessManager.DatabaseEntities.ProductLogs;
using HSMDatabase.DatabaseWorkCore;
using HSMDatabase.Settings;
using HSMServer.Core.Cache;
using HSMServer.Core.Journal;
using HSMServer.Core.Model;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.TableOfChanges;
using Moq;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    // The built-in template of the agents' own logs (#2034, owner 2026-12-20).
    public sealed partial class ProductLogsServiceTests
    {
        private const string AgentFolder = "/var/log/hsm-linux-probe";

        private static readonly InitiatorInfo Agent = InitiatorInfo.AsCollector("agent-key", false);


        [Fact]
        public async Task TheFirstReportOfAProductsAgent_GivesItTheAgentTemplate_AndItsLogIsRead()
        {
            var service = CreateService();
            var product = await AddProductAsync();
            _records.Clear();

            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", ProductLogsService.AgentModuleName, AgentFolder, Agent));

            Assert.Equal(ProductLogsService.AgentTemplateName, service.GetProduct(product.Id).Value.Model.ProductType);

            var source = Assert.Single(service.GetProduct(product.Id).Value.EffectiveSources, s => s.ModuleFolder is not null);
            Assert.Equal((AgentFolder, "host-a", "log"), (source.Source.Path, source.ModuleFolder.Host, source.ModuleFolder.Kind));
            Assert.Equal(["*.log"], source.Source.Include);
            Assert.NotNull(source.ModuleFolder.Parsing.Vrl);

            var change = Assert.Single(_records, r => r.PropertyName == "Product type");
            Assert.Equal(("", ProductLogsService.AgentTemplateName), (change.OldValue, change.NewValue));
            Assert.Contains("the agent reports its logs", change.Initiator);
        }

        // Decided once, by the first report: neither a later module nor a later report changes it, nor what an administrator chose.
        [Fact]
        public async Task AnAdministratorsLaterChoice_Stays_WhateverTheAgentReports()
        {
            var service = CreateService();
            var product = await AddProductAsync();

            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", ProductLogsService.AgentModuleName, AgentFolder, Agent));
            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", Agent));
            Assert.Equal(ProductLogsService.AgentTemplateName, service.GetProduct(product.Id).Value.Model.ProductType);

            Assert.True(service.SetProductType(product.Id, null, Admin).Success);
            Assert.True(service.RemoveReportedModuleFolder(product.Id, "Api", "host-a", Admin).Success);
            Assert.True(service.RemoveReportedModuleFolder(product.Id, ProductLogsService.AgentModuleName, "host-a", Admin).Success);

            // After a restart of the server too.
            service = CreateService();
            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", ProductLogsService.AgentModuleName, AgentFolder, Agent));
            Assert.Null(service.ReportModuleFolder(product.Id, "host-b", ProductLogsService.AgentModuleName, AgentFolder, Agent));
            Assert.Null(service.GetProduct(product.Id).Value.Model.ProductType);
        }

        // The agent was updated before the server: the server before stored the report and knew no template.
        [Fact]
        public async Task AReportAnEarlierServerStored_StillBringsTheTemplate_AtTheNextOne()
        {
            var product = await AddProductAsync();
            _databaseCoreManager.DatabaseCore.PutProductLogs(new ProductLogsEntity
            {
                ProductId = product.Id,
                ModuleFolders = [new LogModuleFolderEntity { Module = ProductLogsService.AgentModuleName, Folder = AgentFolder, Origin = (byte)LogSourceOrigin.Collector, Host = "host-a" }],
            });

            var service = CreateService();
            Assert.Single(service.GetProduct(product.Id).Value.Model.ModuleFolders);
            _records.Clear();

            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", ProductLogsService.AgentModuleName, AgentFolder, Agent));
            Assert.Equal(ProductLogsService.AgentTemplateName, service.GetProduct(product.Id).Value.Model.ProductType);
            Assert.DoesNotContain(_records, r => r.PropertyName == "Reported module folder");
        }

        [Theory]
        [InlineData("template")]
        [InlineData("module")]
        [InlineData("container")]
        public async Task AProductWhoseLogsAreSetUpOtherwise_KeepsWhatItHas(string has)
        {
            var service = CreateService();
            var product = await AddProductAsync();

            if (has == "template")
                Assert.True(service.TakeOwnTemplate(product.Id, Admin).Success);
            else if (has == "module")
                Assert.Null(service.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", Agent));
            else
                Assert.True(service.SetModuleFolders(product.Id, [], Admin, containers: [new LogModuleContainer { Module = "Api", Name = "shop-api" }]).Success);

            var before = service.GetProduct(product.Id).Value.Model.ProductType;

            Assert.Null(service.ReportModuleFolder(product.Id, "host-a", ProductLogsService.AgentModuleName, AgentFolder, Agent));
            Assert.Equal(before, service.GetProduct(product.Id).Value.Model.ProductType);

            // Any other module never brings the template.
            var other = await AddProductAsync();
            Assert.Null(service.ReportModuleFolder(other.Id, "host-a", "Agent", AgentFolder, Agent));
            Assert.Null(service.GetProduct(other.Id).Value.Model.ProductType);
        }

        // A server has the template from its first start; what an administrator does to it stays, masking rules written meanwhile too.
        [Fact]
        public void TheAgentTemplate_IsCreatedOnce_AndNotAgainAfterItWasDeleted()
        {
            var folder = Path.Combine(Path.GetTempPath(), $"hsm-agent-template-{Guid.NewGuid():N}");
            IDatabaseSettings settings = new DatabaseSettings { DatabaseFolder = folder, LargeFilesFolder = Path.Combine(folder, "LargeFiles") };

            void WithServer(Action<ProductLogsService> use)
            {
                using var database = new DatabaseCore(settings);
                var cache = new Mock<ITreeValuesCache>();
                cache.Setup(c => c.GetProducts()).Returns([]);
                using var service = new ProductLogsService(database, cache.Object, new Mock<IJournalService>().Object, null);

                use(service);
            }

            try
            {
                WithServer(service =>
                {
                    var type = Assert.Single(service.GetProductTypes(), t => t.Name == ProductLogsService.AgentTemplateName);
                    Assert.Null(ProductLogsValidator.CheckTemplateName(type.Name));

                    var errors = new ProductLogsValidator.Errors();
                    ProductLogsValidator.CheckTypeModules(type.Modules, type.Parsings, errors);
                    Assert.False(errors.Any, errors.ToString());

                    // The page writes it like any other.
                    var modules = ProductLogsService.TemplateModules(type);
                    Assert.Equal([(ProductLogsService.AgentModuleName, false), (ProductLogsService.SystemModuleName, true)], modules.Select(m => (m.Name, m.SystemLog)));
                    var module = modules[0];
                    Assert.True(service.SaveTemplateModule(type.Name, module.Name, module with { Sources = [.. module.Sources.Select(s => s with { Mask = "hsm*.log" })] }, null, Admin).Success);
                });

                WithServer(service =>
                {
                    Assert.Equal("hsm*.log", service.GetProductType(ProductLogsService.AgentTemplateName).Value.Modules.Single(m => m.Name == ProductLogsService.AgentModuleName).Kinds.Single().Mask);
                    Assert.True(service.DeleteType(ProductLogsService.AgentTemplateName, Admin).Success);
                    Assert.True(service.SetGlobalMasking([new LogMaskingRule { Id = "pw", Kind = LogMaskingKind.JsonKeys, Keys = ["password"] }], Admin).Success);
                });

                WithServer(service => Assert.False(service.GetProductType(ProductLogsService.AgentTemplateName).Success));
            }
            finally
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }
}
