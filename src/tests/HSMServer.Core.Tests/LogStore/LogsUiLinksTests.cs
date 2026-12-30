using HSMServer.Core.Journal;
using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.TableOfChanges;
using HSMServer.Core.Tests.MonitoringCoreTests;
using HSMServer.Core.Tests.MonitoringCoreTests.Fixture;
using HSMServer.Core.Tests.ProductLogs;
using HSMServer.LogStore;
using HSMServer.Model.ManagementApi.ProductLogs;
using HSMServer.ServerConfiguration;
using Moq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.LogStore
{
    /// <summary>The address of vmui a page links to (#2039): vmui v1.55.0 reads it from the URL's fragment.</summary>
    public sealed class LogsUiLinksTests
    {
        [Fact]
        public void TheProductLink_OpensTheLastHour_OfTheNames_InTheTenant()
        {
            var url = LogsUiLinks.Build("short", "{product in (\"billing\")}", new LogTenant(7, 3), null, TimeSpan.FromHours(1));

            Assert.Equal("/logs/short/select/vmui/#/?query=%7Bproduct%20in%20%28%22billing%22%29%7D&g0.range_input=1h" +
                         "&g0.relative_time=last_1_hour&accountID=7&projectID=3", url);
        }

        [Fact]
        public void TheSensorLink_EndsAtAFixedTime_AsVmuiWritesIt()
        {
            var end = new DateTime(2026, 12, 5, 14, 5, 7, 250, DateTimeKind.Utc);

            var url = LogsUiLinks.Build("long", "*", new LogTenant(0, 0), end, TimeSpan.FromMinutes(65));

            Assert.Equal("/logs/long/select/vmui/#/?query=%2A&g0.range_input=1h5m&g0.end_input=2026-12-05T14%3A05%3A07.250000000Z" +
                         "&g0.relative_time=none&accountID=0&projectID=0", url);
        }

        [Fact]
        public void AQueryWithAnySpecialCharacter_StaysInsideItsParameter()
        {
            var url = LogsUiLinks.Build("short", "{product in (\"a&b=c#d\",\"x y\")}", new LogTenant(0, 0), null, TimeSpan.FromHours(1));
            var fragment = url[(url.IndexOf("#/?", StringComparison.Ordinal) + 3)..];
            var parameters = fragment.Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));

            Assert.Equal("{product in (\"a&b=c#d\",\"x y\")}", parameters["query"]);
            Assert.Equal(["query", "g0.range_input", "g0.relative_time", "accountID", "projectID"], parameters.Keys);
        }

        [Fact]
        public void NoBundledStore_NoLinks()
        {
            var existing = new LogsUiLinks(LogQueryAddressesTests.ExistingStore(), null);
            var off = new LogsUiLinks(LogStoreOptions.Off, null);

            Assert.Empty(existing.ForProduct(Guid.NewGuid()));
            Assert.Empty(existing.ForSensor(Guid.NewGuid(), DateTime.UtcNow));
            Assert.Empty(off.ForProduct(Guid.NewGuid()));
        }

        // The setting "VictoriaLogs address" (#2034): an origin the links get as a prefix, or nothing.
        [Theory]
        [InlineData(null, "")]
        [InlineData("", "")]
        [InlineData("   ", "")]
        [InlineData("https://logs.example.com", "https://logs.example.com")]
        [InlineData(" https://logs.example.com/ ", "https://logs.example.com")]
        [InlineData("http://10.0.0.5:9443", "http://10.0.0.5:9443")]
        [InlineData("HTTPS://Logs.Example.com:443/", "https://logs.example.com")]
        public void TheVictoriaLogsAddress_IsAnOrigin_WithoutATrailingSlash(string address, string origin)
        {
            Assert.Equal(origin, LogsUiConfig.Origin(address, out var error));
            Assert.Null(error);
        }

        [Theory]
        [InlineData("javascript:alert(1)", "must start with http:// or https://")]
        [InlineData("ftp://logs.example.com", "must start with http:// or https://")]
        [InlineData("logs.example.com", "must start with http:// or https://")]
        [InlineData("/logs", "must start with http:// or https://")]
        [InlineData("//logs.example.com", "must start with http:// or https://")]
        [InlineData("https://user:secret@logs.example.com", "user name or password")]
        [InlineData("https://logs.example.com/?a=1", "query (?) or a fragment (#)")]
        [InlineData("https://logs.example.com/#x", "query (?) or a fragment (#)")]
        [InlineData("https://logs.example.com/logs/", "without a path")]
        [InlineData("https://logs.example.com/a/../", "without a path")]
        [InlineData("https://logs.example.com/.", "without a path")]
        [InlineData("https://logs.example.com//", "without a path")]
        [InlineData("https://logs.example.com\\x", "The address must")]
        public void AnyOtherAddress_IsRefused_WithItsReason(string address, string reason)
        {
            Assert.Equal(string.Empty, LogsUiConfig.Origin(address, out var error));
            Assert.Contains(reason, error);
        }
    }


    public sealed class LogsUiLinksFixture : DatabaseFixture
    {
        protected override string DatabaseFolder => nameof(LogsUiLinksModelTests);
    }


    /// <summary>The links of a product page and a sensor page over the real log model (#2039).</summary>
    public sealed class LogsUiLinksModelTests : MonitoringCoreTestsBase<LogsUiLinksFixture>, IDisposable
    {
        private static readonly InitiatorInfo Admin = InitiatorInfo.AsUser("admin");

        private readonly List<ProductLogsService> _services = [];


        public LogsUiLinksModelTests(LogsUiLinksFixture fixture, DatabaseRegisterFixture registerFixture)
            : base(fixture, registerFixture, addTestProduct: false)
        {
        }

        public void Dispose()
        {
            foreach (var service in _services)
                service.Dispose();
        }


        [Fact]
        public async Task AProductWithLogsInUse_GetsOneLinkPerClass_OfItsNamesInItsTenant()
        {
            var (links, product, legacy) = await WithLogsAsync();

            var result = links.ForProduct(product.Id);

            Assert.Equal(["short", "long"], result.Select(l => l.Class));
            Assert.All(result, l =>
            {
                Assert.StartsWith($"/logs/{l.Class}/select/vmui/#/?query=", l.Url);
                Assert.Contains(Uri.EscapeDataString($"{{product in (\"{Sorted(product.DisplayName, legacy)}\")}}"), l.Url);
                Assert.Contains("&g0.relative_time=last_1_hour&accountID=0&projectID=0", l.Url);
            });
        }

        // With the setting "VictoriaLogs address" every link opens there: the path, query, tenant and time range as they were.
        // Read for every link, so a save applies at once; a value it refuses keeps the links on HSM's own address.
        [Fact]
        public async Task TheVictoriaLogsAddress_PrefixesEveryLink_OfProductSensorGridAndDetails()
        {
            var (relative, product, _) = await WithLogsAsync();
            var address = "https://logs.example.com/";
            var links = new LogsUiLinks(LogReadGateTests.Bundled(), _services[^1], () => address);
            var update = new DateTime(2026, 12, 5, 14, 0, 0, DateTimeKind.Utc);
            var access = Mock.Of<IProductLogsAccess>(a => a.CanRead == true);
            var page = new ProductLogsTemplatesService(_services[^1], null, links);

            Assert.Equal(relative.ForProduct(product.Id).Select(l => "https://logs.example.com" + l.Url), links.ForProduct(product.Id).Select(l => l.Url));
            Assert.Equal("https://logs.example.com" + relative.ForSensor(product.Id, update)[0].Url, links.ForSensor(product.Id, update)[0].Url);
            Assert.Equal(links.ForProduct(product.Id)[0].Url, page.GetGrid(access).Value.Products.Single(p => p.ProductId == product.Id).LogsUrl);
            Assert.Equal(links.ForProduct(product.Id)[0].Url, page.GetDetails(product.Id, access).Value.LogsUrl);

            address = "javascript:alert(1)";
            Assert.Equal(relative.ForProduct(product.Id).Select(l => l.Url), links.ForProduct(product.Id).Select(l => l.Url));

            address = string.Empty;
            Assert.Equal(relative.ForProduct(product.Id).Select(l => l.Url), links.ForProduct(product.Id).Select(l => l.Url));
        }

        [Fact]
        public async Task ASensorPage_OpensTheHourBeforeItsLastUpdate_AndFiveMinutesAfter()
        {
            var (links, product, _) = await WithLogsAsync();
            var update = new DateTime(2026, 12, 5, 14, 0, 0, DateTimeKind.Utc);

            var link = links.ForSensor(product.Id, update)[0];

            Assert.Contains("&g0.range_input=1h5m&g0.end_input=2026-12-05T14%3A05%3A00.000000000Z&g0.relative_time=none", link.Url);
        }

        [Fact]
        public async Task ASensorThatWasNeverUpdated_OpensTheLastHour()
        {
            var (links, product, _) = await WithLogsAsync();

            Assert.Contains("&g0.relative_time=last_1_hour", links.ForSensor(product.Id, DateTime.MinValue)[0].Url);
        }

        [Fact]
        public async Task AProductWhoseLogsAreNotInUse_GetsNoLink()
        {
            var service = CreateService();
            var product = await _valuesCache.AddProductAsync($"quiet_{Guid.NewGuid():N}", Guid.Empty);

            Assert.Empty(new LogsUiLinks(LogReadGateTests.Bundled(), service).ForProduct(product.Id));
            Assert.Empty(new LogsUiLinks(LogReadGateTests.Bundled(), service).ForProduct(Guid.NewGuid()));
        }


        // "Open logs" of a row of the products grid (#2034) is the one of the product's Details.
        [Fact]
        public async Task TheProductsGrid_GivesTheAddressOfDetails_AndNoneWithoutLogsOrAStore()
        {
            var (links, product, _) = await WithLogsAsync();
            var quiet = await _valuesCache.AddProductAsync($"quiet_{Guid.NewGuid():N}", Guid.Empty);
            var access = Mock.Of<IProductLogsAccess>(a => a.CanRead == true);
            var page = new ProductLogsTemplatesService(_services[^1], null, links);

            string InGrid(ProductLogsTemplatesService service, Guid id) =>
                service.GetGrid(access).Value.Products.Single(p => p.ProductId == id).LogsUrl;

            Assert.Equal(links.ForProduct(product.Id)[0].Url, InGrid(page, product.Id));
            Assert.Equal(page.GetDetails(product.Id, access).Value.LogsUrl, InGrid(page, product.Id));
            Assert.Null(InGrid(page, quiet.Id));
            Assert.Null(InGrid(new ProductLogsTemplatesService(_services[^1], null, new LogsUiLinks(LogStoreOptions.Off, _services[^1])), product.Id));
        }

        // A template that is not made is not listed (owner, 2026-12-28: its made-up name read as a real one).
        [Fact]
        public async Task AProductWithoutATemplate_SaysSo_AndItsOwnIsListedOnceItIsMade()
        {
            var service = CreateService();
            var product = await _valuesCache.AddProductAsync($"shop_{Guid.NewGuid():N}"[..20], Guid.Empty);
            var access = Mock.Of<IProductLogsAccess>(a => a.CanRead == true);
            var page = new ProductLogsTemplatesService(service, null, null);
            var name = $"{product.DisplayName} template";

            LogProductRowDto InGrid() => page.GetGrid(access).Value.Products.Single(p => p.ProductId == product.Id);

            Assert.Equal((name, true, "Not set up"), (InGrid().Template, InGrid().TemplateNotMade, InGrid().State));
            Assert.True(page.GetDetails(product.Id, access).Value.TemplateNotMade);

            Assert.True(service.AddLogName(product.Id, $"legacy_{Guid.NewGuid():N}", null, Admin).Success);
            Assert.Equal("Set up without a template", InGrid().State);
            Assert.DoesNotContain(name, page.GetGrid(access).Value.Templates);

            Assert.True(service.TakeOwnTemplate(product.Id, Admin).Success);

            Assert.Equal((name, false, "Its template has no modules yet"), (InGrid().Template, InGrid().TemplateNotMade, InGrid().State));
            Assert.False(page.GetDetails(product.Id, access).Value.TemplateNotMade);
            Assert.Contains(name, page.GetGrid(access).Value.Templates);
        }


        private async Task<(LogsUiLinks Links, HSMServer.Core.Model.ProductModel Product, string Legacy)> WithLogsAsync()
        {
            var service = CreateService();
            var product = await _valuesCache.AddProductAsync($"billing_{Guid.NewGuid():N}", Guid.Empty);
            var legacy = $"legacy_{Guid.NewGuid():N}";

            Assert.True(service.AddLogName(product.Id, legacy, null, Admin).Success);
            Assert.True(service.AddLogName(product.Id, $"seven_{Guid.NewGuid():N}", new LogTenant(7, 0), Admin).Success);

            return (new LogsUiLinks(LogReadGateTests.Bundled(), service), product, legacy);
        }

        private ProductLogsService CreateService()
        {
            var service = new ProductLogsService(_databaseCoreManager.DatabaseCore, _valuesCache, new Mock<IJournalService>().Object, new UnconfiguredLogStore());
            _services.Add(service);
            return service;
        }

        private static string Sorted(params string[] names) => string.Join("\",\"", names.Order(StringComparer.Ordinal));

    }
}
