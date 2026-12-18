using HSMServer.Core.ProductLogs;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    // Templates (#2118, mockup v4, owner 2026-12-17): a product type is a template, every product has one.
    public sealed partial class ProductLogsServiceTests
    {
        private static LogTemplateModule Docker(string name, string container, string vrl = null) =>
            new(name, true, container, [new LogTemplateSource(null, null, null, null, vrl)]);

        private static LogTemplateModule Folder(string name, string folder, params (string Name, string Mask, string Vrl)[] sources) =>
            new(name, false, folder, [.. sources.Select(s => new LogTemplateSource(s.Name, s.Name, s.Mask, null, s.Vrl))]);

        [Theory]
        [InlineData("Shop template", true)]
        [InlineData("Shop-staging 2 template", true)]
        [InlineData("template", false)]
        [InlineData(" Shop template", false)]
        [InlineData("Shop", false)]
        [InlineData("Shop templates", false)]
        [InlineData("\u041c\u0430\u0433\u0430\u0437\u0438\u043d 2 (EU) template", true)]
        [InlineData("Shop/EU template", false)]
        [InlineData("Shop? template", false)]
        [InlineData("Shop#1 template", false)]
        [InlineData("Shop 50% template", false)]
        [InlineData("SECRET[a] template", false)]
        [InlineData("-- template", false)]
        public void ATemplatesName_EndsWithTemplate(string name, bool taken) =>
            Assert.Equal(taken, ProductLogsValidator.CheckTemplateName(name) is null);

        [Fact]
        public async Task AProductWithoutATemplate_GetsItsOwnOnFirstNeed_NumberedWhenTheNameIsTaken()
        {
            var service = CreateService();
            var product = await AddProductAsync();
            var other = await AddProductAsync();
            var name = ProductLogsService.OwnTemplateName(product.DisplayName);

            Assert.True(service.CreateTemplate(ProductLogsService.OwnTemplateName(other.DisplayName), null, Admin).Success);
            Assert.Null(service.GetProduct(product.Id).Value.Model.ProductType);
            Assert.Equal(name, service.FreeOwnTemplateName(product.DisplayName));

            Assert.Equal(name, service.TakeOwnTemplate(product.Id, Admin).Value.Model.ProductType);
            Assert.Empty(service.GetProductType(name).Value.Modules);

            // Taken by the other product's: the own one is numbered.
            Assert.Equal($"{other.DisplayName} 2 template", service.TakeOwnTemplate(other.Id, Admin).Value.Model.ProductType);
            // A product that has one keeps it.
            Assert.Equal(name, service.TakeOwnTemplate(product.Id, Admin).Value.Model.ProductType);
        }

        [Fact]
        public void ACopy_HasTheModulesAndParsings_AndIsUsedByNoProduct()
        {
            var service = CreateService();
            Assert.True(service.CreateTemplate("Shop template", null, Admin).Success);
            Assert.True(service.SaveTemplateModule("Shop template", null, Docker("api", "shop-api", ".level = \"info\""), null, Admin).Success);

            var copy = service.CreateTemplate("Shop-staging template", "Shop template", Admin);

            Assert.True(copy.Success);
            Assert.Equal(service.GetProductType("Shop template").Value.Modules, copy.Value.Modules);
            Assert.Equal(service.GetProductType("Shop template").Value.Parsings, copy.Value.Parsings);
            Assert.Empty(service.ProductsOfType("Shop-staging template"));
            Assert.Equal("name", Assert.Single(service.CreateTemplate("Shop staging", null, Admin).Errors).Key);
        }

        [Fact]
        public async Task ADockerModule_ReadsTheContainerItNamesExactly_AndAStarIsRefused()
        {
            var service = CreateService();
            var product = await AddProductAsync();
            var name = service.TakeOwnTemplate(product.Id, Admin).Value.Model.ProductType;

            Assert.Equal("One container per module: add a module for each container.",
                Assert.Single(service.SaveTemplateModule(name, null, Docker("api", "shop-*"), null, Admin).Errors["place"]));
            Assert.True(service.SaveTemplateModule(name, null, Docker("api", "shop-api"), null, Admin).Success);

            var module = Assert.Single(service.GetProductType(name).Value.Modules);
            Assert.Equal(("shop-api", false), (module.DefaultContainer.Name, module.DefaultContainer.Prefix));
            Assert.Equal(ProductLogsService.DockerKindName, Assert.Single(module.Kinds).Name);
            Assert.True(Assert.Single(module.Kinds).ReadsContainer);

            var source = service.GetHostInput(product.Id).Value.Sources.Single(s => s.ModuleContainer is not null);
            Assert.Equal(["shop-api"], source.ModuleContainer.ExactNames);
            Assert.Empty(source.ModuleContainer.Prefixes);
        }

        // Each Docker module and each file source has its own parsing: changing one never changes another that shared it.
        [Fact]
        public void AChangedScript_GetsAParsingOfItsOwn_AndTheOneItLeftIsDroppedWhenNoOneUsesIt()
        {
            var service = CreateService();
            Assert.True(service.CreateTemplate("Shop template", null, Admin).Success);
            Assert.True(service.SetTypeModules("Shop template",
            [
                new LogTypeModule { Name = "api", Kinds = [new LogTypeKind { Name = "app", ReadsFrom = LogKindReadsFrom.Container, Parsing = "json" }], DefaultContainer = new LogDefaultContainer { Name = "shop-api" } },
                new LogTypeModule { Name = "admin", Kinds = [new LogTypeKind { Name = "app", ReadsFrom = LogKindReadsFrom.Container, Parsing = "json" }], DefaultContainer = new LogDefaultContainer { Name = "shop-admin" } },
            ], [new LogParsing { Name = "json", Vrl = ".a = 1" }], null, Admin).Success);

            // Saved unchanged: still the shared one.
            Assert.True(service.SaveTemplateModule("Shop template", "api", Docker("api", "shop-api", ".a = 1"), null, Admin).Success);
            Assert.Equal(["json", "json"], service.GetProductType("Shop template").Value.Modules.Select(m => m.Kinds[0].Parsing));

            Assert.True(service.SaveTemplateModule("Shop template", "api", Docker("api", "shop-api", ".a = 2"), null, Admin).Success);
            var type = service.GetProductType("Shop template").Value;
            Assert.Equal(["api/app", "json"], type.Modules.Select(m => m.Kinds[0].Parsing));
            Assert.Equal([("api/app", ".a = 2"), ("json", ".a = 1")], type.Parsings.Select(p => (p.Name, p.Vrl)).Order());

            Assert.True(service.SaveTemplateModule("Shop template", "admin", Docker("admin", "shop-admin", ".a = 3"), null, Admin).Success);
            Assert.Equal(["api/app", "admin/app"], service.GetProductType("Shop template").Value.Parsings.Select(p => p.Name).Order().Reverse());
        }

        // A Folder module's folder is inside the one the module reports (owner decision 2026-12-18): every product of the
        // template reads its sources' files there, on each host in the folder that host reported; nothing before a report.
        [Fact]
        public async Task AFolderModule_IsReadInsideTheReportedFolder_OnEveryProductOfIt()
        {
            var service = CreateService();
            var shop = await AddProductAsync();
            var staging = await AddProductAsync();
            var name = service.TakeOwnTemplate(shop.Id, Admin).Value.Model.ProductType;
            Assert.True(service.SetProductType(staging.Id, name, Admin).Success);

            foreach (var absolute in new[] { "/srv/shop/importer", "C:\\Shop", "../logs", "logs/*" })
                Assert.Equal("modules[0].folder", Assert.Single(service.SaveTemplateModule(name, null, Folder("importer", absolute, ("requests", "requests-*.log", null)), null, Admin).Errors).Key);

            Assert.True(service.SaveTemplateModule(name, null,
                Folder("importer", "./logs/", ("requests", "requests-*.log", null), ("errors", "errors-*.log", ".e = 1")), null, Admin).Success);

            // Not reported yet: read nowhere.
            Assert.DoesNotContain(service.GetHostInput(shop.Id).Value.Sources, s => s.ModuleFolder is not null);

            var collector = TableOfChanges.InitiatorInfo.AsCollector("api-key", false);
            Assert.Null(service.ReportModuleFolder(shop.Id, "host-1", "importer", "/srv/shop/importer/", collector, [new LogDeclaredKind { Name = "old", Mask = "old-*.log" }]));
            Assert.Null(service.ReportModuleFolder(staging.Id, "host-2", "importer", "C:\\Shop\\Importer", collector));

            List<(string, string, string)> Read(System.Guid product) =>
                [.. service.GetHostInput(product).Value.Sources.Where(s => s.Source.Kind == LogSourceKind.Folder && s.ModuleFolder is not null)
                    .Select(s => (s.Source.LogKind, s.Source.Path, Assert.Single(s.Source.Include))).Order()];

            // The kinds the module declared name files of the reported folder: not read in the template's.
            Assert.Equal([("errors", "/srv/shop/importer/logs", "errors-*.log"), ("requests", "/srv/shop/importer/logs", "requests-*.log")], Read(shop.Id));
            Assert.Equal([("errors", "C:\\Shop\\Importer\\logs", "errors-*.log"), ("requests", "C:\\Shop\\Importer\\logs", "requests-*.log")], Read(staging.Id));

            var module = Assert.Single(ProductLogsService.TemplateModules(service.GetProductType(name).Value));
            Assert.Equal(("importer", false, "logs"), (module.Name, module.Docker, module.Place));
            Assert.Equal([("requests", "requests-*.log", null), ("errors", "errors-*.log", ".e = 1")], module.Sources.Select(s => (s.Name, s.Mask, s.Vrl)));

            // Empty: the reported folder itself, where the declared kinds are read too.
            Assert.True(service.SaveTemplateModule(name, "importer", Folder("importer", "", ("requests", "requests-*.log", null)), null, Admin).Success);
            Assert.Null(Assert.Single(service.GetProductType(name).Value.Modules).Folder);
            Assert.Equal([("old", "/srv/shop/importer/", "old-*.log"), ("requests", "/srv/shop/importer/", "requests-*.log")], Read(shop.Id));

            Assert.True(service.RemoveTemplateModule(name, "importer", null, Admin).Success);
            Assert.Equal([("old", "/srv/shop/importer/", "old-*.log")], Read(shop.Id));
            Assert.Empty(service.GetProductType(name).Value.Parsings);
        }

        // The first write to a product's own template makes it only when the module is accepted.
        [Fact]
        public async Task ARefusedFirstWrite_MakesNoTemplate()
        {
            var service = CreateService();
            var product = await AddProductAsync();
            var name = service.FreeOwnTemplateName(product.DisplayName);

            Assert.False(service.SaveOwnTemplateModule(product.Id, Folder("importer", "/srv/abs", ("requests", "requests-*.log", null)), Admin).Success);
            Assert.False(service.SaveOwnTemplateModule(product.Id, Folder("importer", "logs", ("requests", "", null)), Admin).Success);
            Assert.Null(service.GetProduct(product.Id).Value.Model.ProductType);
            Assert.False(service.GetProductType(name).Success);

            Assert.True(service.SaveOwnTemplateModule(product.Id, Folder("importer", "logs", ("requests", "requests-*.log", null)), Admin).Success);
            Assert.Equal(name, service.GetProduct(product.Id).Value.Model.ProductType);
            Assert.Equal("importer", Assert.Single(service.GetProductType(name).Value.Modules).Name);
        }
    
        // The own template of any product has a name a template may have, and the API's address can hold.
        [Theory]
        [InlineData("Shop/EU", "Shop-EU template")]
        [InlineData("SECRET[a]", "SECRET-a- template")]
        [InlineData("50% off? #1", "50- off- -1 template")]
        [InlineData("\u041c\u0430\u0433\u0430\u0437\u0438\u043d", "\u041c\u0430\u0433\u0430\u0437\u0438\u043d template")]
        [InlineData("/?#", "Product template")]
        public void AnOwnTemplatesName_IsSafe(string product, string expected)
        {
            Assert.Equal(expected, ProductLogsService.OwnTemplateName(product));
            Assert.Null(ProductLogsValidator.CheckTemplateName(ProductLogsService.OwnTemplateName(product)));
        }

        // A letter of two chars is not cut in half where the name ends.
        [Fact]
        public void AnOwnTemplatesName_IsNotCutInsideALetter() =>
            Assert.Null(ProductLogsValidator.CheckTemplateName(ProductLogsService.OwnTemplateName("a" + string.Concat(Enumerable.Repeat("\U00020000", 40)))));

        // The card shows a container or files: a module stored with both (through the API) is refused, not cut to the card.
        [Fact]
        public async Task AModuleWithAContainerAndFiles_IsNotSavedFromTheCard_AndKeepsItsParts()
        {
            var service = CreateService();
            var product = await AddProductAsync();
            var name = service.TakeOwnTemplate(product.Id, Admin).Value.Model.ProductType;

            Assert.True(service.SetTypeModules(name,
                [new LogTypeModule
                {
                    Name = "web",
                    Kinds = [new LogTypeKind { Name = "access", Mask = "access-*.log", Parsing = "json" }, new LogTypeKind { Name = "app", ReadsFrom = LogKindReadsFrom.Container }],
                    DefaultContainer = new LogDefaultContainer { Name = "shop-web" },
                }],
                [new LogParsing { Name = "json", Vrl = ".a = 1" }], null, Admin).Success);
            var before = service.GetProductType(name).Value;

            foreach (var module in new[] { Docker("web", "shop-web-2"), Folder("web", "logs", ("access", "access-*.log", null)) })
                Assert.Contains("access", Assert.Single(Assert.Single(service.SaveTemplateModule(name, "web", module, null, Admin).Errors).Value));

            Assert.Equal(before, service.GetProductType(name).Value);

            // Another module of the template is written as usual, and the mixed one stays whole.
            Assert.True(service.SaveTemplateModule(name, null, Docker("api", "shop-api"), null, Admin).Success);
            var web = service.GetProductType(name).Value.Modules.Single(m => m.Name == "web");
            Assert.Equal(["access", "app"], web.Kinds.Select(k => k.Name));
            Assert.Equal("json", Assert.Single(service.GetProductType(name).Value.Parsings).Name);
        }

        // Codex review: the numbered own template of a long name, and the parsing of a long module's second source, each got
        // the same cut name on every try and never ended (under the service's lock).
        [Fact]
        public async Task LongNames_AreNumberedWithinTheirLength()
        {
            var service = CreateService();
            var product = await AddProductAsync();
            var longName = new string('p', 80);

            Assert.True(service.CreateTemplate(ProductLogsService.OwnTemplateName(longName), null, Admin).Success);
            var numbered = service.FreeOwnTemplateName(longName);
            Assert.EndsWith(" 2 template", numbered);
            Assert.True(numbered.Length <= ProductLogsValidator.MaxTemplateNameLength);

            var name = service.TakeOwnTemplate(product.Id, Admin).Value.Model.ProductType;
            var module = new string('m', 64);
            Assert.True(service.SaveTemplateModule(name, null, Folder(module, "logs", ("requests", "requests-*.log", ".a = 1"), ("errors", "errors-*.log", ".b = 2")), null, Admin).Success);

            var parsings = service.GetProductType(name).Value.Parsings.Select(p => p.Name).ToList();
            Assert.Equal(2, parsings.Distinct().Count());
            Assert.All(parsings, p => Assert.True(p.Length <= ProductLogsValidator.MaxParsingNameLength));
        }

        // Codex review: a first write refused against the product itself (a container it lists) made the template anyway.
        [Fact]
        public async Task AFirstWriteRefusedForTheProductsOwnContainer_LeavesNothing()
        {
            var service = CreateService();
            var product = await AddProductAsync();
            var name = service.FreeOwnTemplateName(product.DisplayName);

            Assert.True(service.SetModuleFolders(product.Id, [], Admin, containers: [new LogModuleContainer { Module = "worker", Name = "shop-api" }]).Success);
            var before = service.GetProduct(product.Id).Value.Model;

            // Refused by the template's write, after the template was made for the product: the collision with its own container.
            Assert.Equal("modules[0].defaultContainer.name", Assert.Single(service.SaveOwnTemplateModule(product.Id, Docker("api", "shop-api"), Admin).Errors).Key);
            Assert.Null(service.GetProduct(product.Id).Value.Model.ProductType);
            Assert.Equal(before.ModuleContainers, service.GetProduct(product.Id).Value.Model.ModuleContainers);
            Assert.False(service.GetProductType(name).Success);
        }
    }
}
