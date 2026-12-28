using HSMCommon.Model;
using HSMSensorDataObjects.SensorValueRequests;
using HSMServer.Authentication;
using HSMServer.Controllers.GrafanaDatasources.JsonSource;
using HSMServer.Core.Cache;
using HSMServer.Core.Cache.UpdateEntities;
using HSMServer.Core.Model;
using HSMServer.Core.Model.Requests;
using HSMServer.Core.Model.Sensors;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Core.Tests.MonitoringCoreTests;
using HSMServer.Core.Tests.MonitoringCoreTests.Fixture;
using HSMServer.Folders;
using HSMServer.Middleware.Telemetry;
using HSMServer.Model.TreeViewModel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.SensorApi
{
    public sealed class GrafanaDatasourceFixture : DatabaseFixture
    {
        protected override string DatabaseFolder => nameof(GrafanaDatasourceTests);
    }


    // The Grafana JSON data source on a real Kestrel listener (loopback, ephemeral port): the real
    // TelemetryMiddleware and JsonDatasourceController over the cache and the tree a test hands in. Only the
    // server's self-monitoring collector is replaced, by RecordingTelemetry.
    internal sealed class GrafanaDatasourceTestHost : IAsyncDisposable
    {
        private readonly WebApplication _app;


        // http://127.0.0.1:<port>/grafana/JsonDatasource, the data source's URL as Grafana is given it.
        public Uri Base { get; }


        private GrafanaDatasourceTestHost(WebApplication app)
        {
            _app = app;
            Base = new Uri($"http://127.0.0.1:{new Uri(app.Urls.First()).Port}/grafana/JsonDatasource");
        }


        public static async Task<GrafanaDatasourceTestHost> StartAsync(ITreeValuesCache cache, IUserManager users, TreeViewModel tree)
        {
            var builder = WebApplication.CreateBuilder();

            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));

            builder.Services.AddSingleton(cache);
            builder.Services.AddSingleton<ISensorApiTelemetry>(new RecordingTelemetry());
            builder.Services.AddSingleton(users);
            builder.Services.AddSingleton(tree);

            builder.Services.AddControllers()
                .ConfigureApplicationPartManager(manager =>
                {
                    manager.ApplicationParts.Clear();
                    manager.ApplicationParts.Add(new AssemblyPart(typeof(JsonDatasourceController).Assembly));

                    foreach (var provider in manager.FeatureProviders.OfType<ControllerFeatureProvider>().ToList())
                        manager.FeatureProviders.Remove(provider);

                    manager.FeatureProviders.Add(new OnlyDatasourceController());
                });

            var app = builder.Build();

            // The part of the server pipeline the data source runs through, in its order.
            app.UseRouting();
            app.UseMiddleware<TelemetryMiddleware>();
            app.MapControllers();

            await app.StartAsync();

            return new GrafanaDatasourceTestHost(app);
        }


        public ValueTask DisposeAsync() => _app.DisposeAsync();


        private sealed class OnlyDatasourceController : ControllerFeatureProvider
        {
            protected override bool IsController(TypeInfo typeInfo) => typeInfo.AsType() == typeof(JsonDatasourceController);
        }
    }


    // #2211: a key of the Grafana JSON data source reads the sensors of its own product only, and only with
    // CanReadSensorData. Two root products, `payroll` and `shop`, each with one sensor open for Grafana; the
    // keys are a full one of each product, a reading-only key of `shop` and a sending-only key of `shop`.
    // A request that names the other product or its sensor, or comes with the sending key, is refused with
    // its reason, the way the Sensor API refuses; nothing of `payroll` is in an answer to a key of `shop`.
    // The texts of the refusals are written out on purpose: they are the contract.
    public class GrafanaDatasourceTests : MonitoringCoreTestsBase<GrafanaDatasourceFixture>
    {
        private const string ReadPermissionMissing = "AccessKey doesn't have CanReadSensorData.";
        private const string ForeignProduct = "The chosen product is not the product of the key.";
        private const string ForeignSensor = "The chosen sensor is not in the product of the key.";
        private const string KeyRequired = "An access key is required";

        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
        private static readonly int[] Salaries = [100, 101, 102];
        private static readonly int[] Orders = [7, 8, 9];

        private Seed _seed;


        public GrafanaDatasourceTests(GrafanaDatasourceFixture fixture, DatabaseRegisterFixture registerFixture)
            : base(fixture, registerFixture, addTestProduct: false) { }


        // === A key without the permission to read ===

        [Fact]
        public async Task A_key_without_the_read_permission_cannot_test_the_connection()
        {
            var (host, seed) = await StartHostAsync();

            var answer = await SendAsync(host, HttpMethod.Get, null, seed.ShopSender);

            Assert.Equal(HttpStatusCode.NotAcceptable, answer.Status);
            Assert.Equal(ReadPermissionMissing, answer.Body);
        }

        [Fact]
        public async Task A_key_without_the_read_permission_cannot_list_the_products()
        {
            var (host, seed) = await StartHostAsync();

            var answer = await SendAsync(host, HttpMethod.Post, "metrics", seed.ShopSender, "{}");

            Assert.Equal(HttpStatusCode.NotAcceptable, answer.Status);
            Assert.Equal(ReadPermissionMissing, answer.Body);
        }

        [Fact]
        public async Task A_key_without_the_read_permission_cannot_list_the_sensors()
        {
            var (host, seed) = await StartHostAsync();

            var answer = await SendAsync(host, HttpMethod.Post, "metric-payload-options", seed.ShopSender, SensorsOf(seed.Shop.Id));

            Assert.Equal(HttpStatusCode.NotAcceptable, answer.Status);
            Assert.Equal(ReadPermissionMissing, answer.Body);
        }

        [Fact]
        public async Task A_key_without_the_read_permission_cannot_read_the_history()
        {
            var (host, seed) = await StartHostAsync();

            var answer = await SendAsync(host, HttpMethod.Post, "query", seed.ShopSender, Query((seed.Orders.ToString(), "Datapoints")));

            Assert.Equal(HttpStatusCode.NotAcceptable, answer.Status);
            Assert.Equal(ReadPermissionMissing, answer.Body);
        }

        // === The reading key of the other product ===

        [Fact]
        public async Task The_connection_test_passes_for_a_reading_key()
        {
            var (host, seed) = await StartHostAsync();

            var answer = await SendAsync(host, HttpMethod.Get, null, seed.ShopReader);

            Assert.Equal(HttpStatusCode.OK, answer.Status);
            Assert.Equal("true", answer.Body);
        }

        [Fact]
        public async Task The_products_listed_are_the_keys_own_only()
        {
            var (host, seed) = await StartHostAsync();

            var answer = await SendAsync(host, HttpMethod.Post, "metrics", seed.ShopReader, "{}");

            Assert.Equal(HttpStatusCode.OK, answer.Status);

            using var json = JsonDocument.Parse(answer.Body);
            var metric = Assert.Single(json.RootElement.EnumerateArray());

            Assert.Equal("shop", metric.GetProperty("label").GetString());
            Assert.Equal(seed.Shop.Id.ToString(), metric.GetProperty("value").GetString());
        }

        [Fact]
        public async Task Another_products_id_cannot_list_its_sensors()
        {
            var (host, seed) = await StartHostAsync();

            var answer = await SendAsync(host, HttpMethod.Post, "metric-payload-options", seed.ShopReader, SensorsOf(seed.Payroll.Id));

            Assert.Equal(HttpStatusCode.NotAcceptable, answer.Status);
            Assert.Equal(ForeignProduct, answer.Body);
        }

        [Fact]
        public async Task An_unknown_products_id_is_not_the_keys_either()
        {
            var (host, seed) = await StartHostAsync();

            var answer = await SendAsync(host, HttpMethod.Post, "metric-payload-options", seed.ShopReader, SensorsOf(Guid.NewGuid()));

            Assert.Equal(HttpStatusCode.NotAcceptable, answer.Status);
            Assert.Equal(ForeignProduct, answer.Body);
        }

        [Fact]
        public async Task The_own_products_sensors_are_listed_and_no_other()
        {
            var (host, seed) = await StartHostAsync();

            var answer = await SendAsync(host, HttpMethod.Post, "metric-payload-options", seed.ShopReader, SensorsOf(seed.Shop.Id));

            Assert.Equal(HttpStatusCode.OK, answer.Status);

            using var json = JsonDocument.Parse(answer.Body);
            var option = Assert.Single(json.RootElement.EnumerateArray());

            Assert.Equal("orders/count", option.GetProperty("label").GetString());
            Assert.Equal(seed.Orders.ToString(), option.GetProperty("value").GetString());
            Assert.DoesNotContain(seed.Salaries.ToString(), answer.Body);
        }

        [Fact]
        public async Task Another_products_sensor_has_no_formats_to_choose()
        {
            var (host, seed) = await StartHostAsync();

            var answer = await SendAsync(host, HttpMethod.Post, "metric-payload-options", seed.ShopReader, TypesOf(seed.Salaries));

            Assert.Equal(HttpStatusCode.NotAcceptable, answer.Status);
            Assert.Equal(ForeignSensor, answer.Body);
        }

        [Fact]
        public async Task Another_products_sensor_history_is_not_read()
        {
            var (host, seed) = await StartHostAsync();

            var answer = await SendAsync(host, HttpMethod.Post, "query", seed.ShopReader, Query((seed.Salaries.ToString(), "Datapoints")));

            Assert.Equal(HttpStatusCode.NotAcceptable, answer.Status);
            Assert.Equal(ForeignSensor, answer.Body);
        }

        [Fact]
        public async Task A_query_with_one_sensor_of_another_product_is_refused_whole()
        {
            var (host, seed) = await StartHostAsync();

            var answer = await SendAsync(host, HttpMethod.Post, "query", seed.ShopReader,
                Query((seed.Orders.ToString(), "Datapoints"), (seed.Salaries.ToString(), "Datapoints")));

            Assert.Equal(HttpStatusCode.NotAcceptable, answer.Status);
            Assert.Equal(ForeignSensor, answer.Body);
        }

        // === The data source still works for a key of the product ===

        // What the access check is about: the history of the key's own sensor is read, and named by its id.
        // How many points a query answers is not asserted here — the query answers the newest value only
        // today (GetSensorValues filters by ReceivingTime a page that comes newest first), a defect of its own.
        [Fact]
        public async Task The_history_of_the_keys_own_sensor_is_read()
        {
            var (host, seed) = await StartHostAsync();

            var answer = await SendAsync(host, HttpMethod.Post, "query", seed.PayrollKey, Query((seed.Salaries.ToString(), "Datapoints")));

            Assert.Equal(HttpStatusCode.OK, answer.Status);

            using var json = JsonDocument.Parse(answer.Body);
            var history = Assert.Single(json.RootElement.EnumerateArray());

            Assert.Equal(seed.Salaries.ToString(), history.GetProperty("target").GetString());

            var points = history.GetProperty("datapoints").EnumerateArray().Select(point => point[0].GetInt32()).ToArray();

            Assert.Contains(Salaries[^1], points);
            Assert.All(points, value => Assert.Contains(value, Salaries));
        }

        [Fact]
        public async Task An_unknown_sensor_in_a_query_is_skipped_as_before()
        {
            var (host, seed) = await StartHostAsync();

            var answer = await SendAsync(host, HttpMethod.Post, "query", seed.PayrollKey, Query((Guid.NewGuid().ToString(), "Datapoints")));

            Assert.Equal(HttpStatusCode.OK, answer.Status);
            Assert.Equal("[]", answer.Body);
        }

        // === No key at all ===

        [Fact]
        public async Task A_request_without_a_key_is_refused()
        {
            var (host, _) = await StartHostAsync();

            var answer = await SendAsync(host, HttpMethod.Post, "metrics", null, "{}");

            Assert.Equal(HttpStatusCode.NotAcceptable, answer.Status);
            Assert.Equal(KeyRequired, answer.Body);
        }


        // === Helpers ===

        // A host over the two products, which are made once for the class.
        private async Task<(GrafanaDatasourceTestHost Host, Seed Seed)> StartHostAsync()
        {
            var seed = _seed ??= await SeedAsync();
            var tree = new TreeViewModel(_valuesCache, new Mock<IFolderManager>().Object, _userManager);

            return (await GrafanaDatasourceTestHost.StartAsync(_valuesCache, _userManager, tree), seed);
        }

        private async Task<Seed> SeedAsync()
        {
            var payroll = await _valuesCache.AddProductAsync("payroll", Guid.NewGuid());
            var shop = await _valuesCache.AddProductAsync("shop", Guid.NewGuid());

            var payrollKey = AddKey(payroll);
            var shopFullKey = AddKey(shop);

            var salaries = await AddSensorAsync(payroll, payrollKey, "salaries/total", Salaries);
            var orders = await AddSensorAsync(shop, shopFullKey, "orders/count", Orders);

            return new Seed(payroll, shop, salaries, orders, payrollKey,
                ShopReader: AddKey(shop, KeyPermissions.CanReadSensorData),
                ShopSender: AddKey(shop, KeyPermissions.CanSendSensorData));
        }

        private Guid AddKey(ProductModel product, KeyPermissions? permissions = null)
        {
            var entity = EntitiesFactory.BuildAccessKeyEntity(productId: product.Id.ToString(),
                permissions: permissions ?? AccessKeyModel.FullPermissions);

            return _valuesCache.AddAccessKey(new AccessKeyModel(entity)).Id;
        }

        // An Integer sensor open for Grafana with the values, a second apart, sent just before now.
        private async Task<Guid> AddSensorAsync(ProductModel product, Guid key, string path, int[] values)
        {
            var registration = new SensorAddOrUpdateRequest(product.Id, path)
            {
                Update = new SensorUpdate { Id = Guid.Empty },
                Type = SensorType.Integer,
                TypeIsExplicit = true,
            };

            var result = await _valuesCache.AddOrUpdateSensorAsync(registration);
            Assert.True(result.IsOk, result.Error);

            Assert.True(_valuesCache.TryGetSensorByPath(product.Id, path, out var sensor));

            result = await _valuesCache.UpdateSensorAsync(new SensorUpdate { Id = sensor.Id, Integration = Integration.Grafana });
            Assert.True(result.IsOk, result.Error);

            var time = DateTime.UtcNow.AddSeconds(-values.Length - 1);

            foreach (var value in values)
            {
                time = time.AddSeconds(1);

                result = await _valuesCache.AddSensorValueAsync(key, product.Id, new IntSensorValue { Path = path, Value = value, Time = time });
                Assert.True(result.IsOk, result.Error);
            }

            return sensor.Id;
        }

        private static async Task<Reply> SendAsync(GrafanaDatasourceTestHost host, HttpMethod method, string action, Guid? key, string body = null)
        {
            using var deadline = new CancellationTokenSource(Patience);

            using var http = new HttpClient();
            using var request = new HttpRequestMessage(method, action is null ? host.Base : new Uri($"{host.Base}/{action}"));

            if (body is not null)
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");

            if (key is { } id)
                request.Headers.Add("Key", id.ToString());

            using var response = await http.SendAsync(request, deadline.Token);

            return new Reply(response.StatusCode, await response.Content.ReadAsStringAsync(deadline.Token));
        }

        // The bodies as Grafana's plugin sends them.
        private static string SensorsOf(Guid product) =>
            JsonSerializer.Serialize(new { name = "Sensor", metric = product.ToString(), payload = new { } });

        private static string TypesOf(Guid sensor) =>
            JsonSerializer.Serialize(new { name = "Type", payload = new { sensor = sensor.ToString() } });

        private static string Query(params (string Sensor, string Type)[] targets) =>
            JsonSerializer.Serialize(new
            {
                targets = targets.Select(t => new { target = "A", refId = "A", payload = new { sensor = t.Sensor, type = t.Type } }).ToArray(),
                range = new { from = "2000-01-01T00:00:00.000Z", to = "2100-01-01T00:00:00.000Z" },
                intervalMs = 0,
                maxDataPoints = 100,
            });


        private sealed record Seed(ProductModel Payroll, ProductModel Shop, Guid Salaries, Guid Orders, Guid PayrollKey, Guid ShopReader, Guid ShopSender);

        private readonly record struct Reply(HttpStatusCode Status, string Body);
    }
}
