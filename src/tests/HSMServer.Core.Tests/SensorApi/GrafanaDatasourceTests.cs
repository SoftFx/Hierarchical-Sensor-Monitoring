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
    // CanReadSensorData. Two root products, `payroll` and `shop`, each with one sensor open for Grafana under
    // a node of its own; the keys are a full one of each product, a reading-only key of `shop`, a sending-only
    // key of `shop`, a key of one of payroll's nodes and a master key (no product). A request that names the
    // other product or its sensor, or comes with a key that may not read here, is refused with its reason, the
    // way the Sensor API refuses; nothing of `payroll` is in an answer to a key of `shop`.
    // Every test makes its own products and its own host, and stops the host when it ends. The refusal of a
    // key is also one WARN line in the log; it is not asserted here, the controller's logger being the
    // process-wide one.
    // The texts of the refusals are written out on purpose: they are the contract.
    public class GrafanaDatasourceTests : MonitoringCoreTestsBase<GrafanaDatasourceFixture>
    {
        private const string ReadPermissionMissing = "AccessKey doesn't have CanReadSensorData.";
        private const string ForeignProduct = "The chosen product is not the product of the key.";
        private const string ForeignSensor = "The chosen sensor is not in the product of the key.";
        private const string KeyRequired = "An access key is required";
        private const string MasterKeyRefused = "Master key is invalid for this request because product is not specified.";
        private const string NodeKeyRefused = "Product doesn't exist.";

        private const string PlainText = "text/plain; charset=utf-8";

        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
        private static readonly int[] Salaries = [100, 101, 102];
        private static readonly int[] Orders = [7, 8, 9];


        public GrafanaDatasourceTests(GrafanaDatasourceFixture fixture, DatabaseRegisterFixture registerFixture)
            : base(fixture, registerFixture, addTestProduct: false) { }


        // === A key without the permission to read ===

        [Fact]
        public async Task A_key_without_the_read_permission_cannot_test_the_connection()
        {
            await using var ds = await StartAsync();

            var answer = await SendAsync(ds.Host, HttpMethod.Get, null, ds.Seed.ShopSender);

            AssertRefused(answer, ReadPermissionMissing);
        }

        [Fact]
        public async Task A_key_without_the_read_permission_cannot_list_the_products()
        {
            await using var ds = await StartAsync();

            var answer = await SendAsync(ds.Host, HttpMethod.Post, "metrics", ds.Seed.ShopSender, "{}");

            AssertRefused(answer, ReadPermissionMissing);
        }

        [Fact]
        public async Task A_key_without_the_read_permission_cannot_list_the_sensors()
        {
            await using var ds = await StartAsync();

            var answer = await SendAsync(ds.Host, HttpMethod.Post, "metric-payload-options", ds.Seed.ShopSender, SensorsOf(ds.Seed.Shop.Id));

            AssertRefused(answer, ReadPermissionMissing);
        }

        [Fact]
        public async Task A_key_without_the_read_permission_cannot_read_the_history()
        {
            await using var ds = await StartAsync();

            var answer = await SendAsync(ds.Host, HttpMethod.Post, "query", ds.Seed.ShopSender, Query((ds.Seed.Orders.ToString(), "Datapoints")));

            AssertRefused(answer, ReadPermissionMissing);
        }

        // === A key the data source is not for ===

        // The kind of key the access key form no longer makes (#2213), refused by the telemetry middleware.
        [Fact]
        public async Task A_master_key_is_refused()
        {
            await using var ds = await StartAsync();

            var answer = await SendAsync(ds.Host, HttpMethod.Post, "metrics", ds.Seed.MasterKey, "{}");

            AssertRefused(answer, MasterKeyRefused, contentType: null);
        }

        // A key is issued for a root product: one of a node below it is refused by the telemetry middleware,
        // for the Sensor API as for Grafana.
        [Fact]
        public async Task A_key_of_a_node_is_refused()
        {
            await using var ds = await StartAsync();

            var answer = await SendAsync(ds.Host, HttpMethod.Post, "metrics", ds.Seed.NodeKey, "{}");

            AssertRefused(answer, NodeKeyRefused, contentType: null);
        }

        // === The reading key of the other product ===

        [Fact]
        public async Task The_connection_test_passes_for_a_reading_key()
        {
            await using var ds = await StartAsync();

            var answer = await SendAsync(ds.Host, HttpMethod.Get, null, ds.Seed.ShopReader);

            Assert.Equal(HttpStatusCode.OK, answer.Status);
            Assert.Equal("true", answer.Body);
        }

        [Fact]
        public async Task The_products_listed_are_the_keys_own_only()
        {
            await using var ds = await StartAsync();

            var answer = await SendAsync(ds.Host, HttpMethod.Post, "metrics", ds.Seed.ShopReader, "{}");

            Assert.Equal(HttpStatusCode.OK, answer.Status);

            using var json = JsonDocument.Parse(answer.Body);
            var metric = Assert.Single(json.RootElement.EnumerateArray());

            Assert.Equal(ds.Seed.Shop.DisplayName, metric.GetProperty("label").GetString());
            Assert.Equal(ds.Seed.Shop.Id.ToString(), metric.GetProperty("value").GetString());
        }

        [Fact]
        public async Task Another_products_id_cannot_list_its_sensors()
        {
            await using var ds = await StartAsync();

            var answer = await SendAsync(ds.Host, HttpMethod.Post, "metric-payload-options", ds.Seed.ShopReader, SensorsOf(ds.Seed.Payroll.Id));

            AssertRefused(answer, ForeignProduct);
        }

        [Fact]
        public async Task An_unknown_products_id_is_not_the_keys_either()
        {
            await using var ds = await StartAsync();

            var answer = await SendAsync(ds.Host, HttpMethod.Post, "metric-payload-options", ds.Seed.ShopReader, SensorsOf(Guid.NewGuid()));

            AssertRefused(answer, ForeignProduct);
        }

        [Fact]
        public async Task The_own_products_sensors_are_listed_and_no_other()
        {
            await using var ds = await StartAsync();

            var answer = await SendAsync(ds.Host, HttpMethod.Post, "metric-payload-options", ds.Seed.ShopReader, SensorsOf(ds.Seed.Shop.Id));

            Assert.Equal(HttpStatusCode.OK, answer.Status);

            using var json = JsonDocument.Parse(answer.Body);
            var option = Assert.Single(json.RootElement.EnumerateArray());

            Assert.Equal("orders/count", option.GetProperty("label").GetString());
            Assert.Equal(ds.Seed.Orders.ToString(), option.GetProperty("value").GetString());
            Assert.DoesNotContain(ds.Seed.Salaries.ToString(), answer.Body);
        }

        [Fact]
        public async Task The_own_sensors_formats_are_listed()
        {
            await using var ds = await StartAsync();

            var answer = await SendAsync(ds.Host, HttpMethod.Post, "metric-payload-options", ds.Seed.ShopReader, TypesOf(ds.Seed.Orders));

            Assert.Equal(HttpStatusCode.OK, answer.Status);
            Assert.Equal("""["Datapoints","Table"]""", Values(answer.Body));
        }

        [Fact]
        public async Task Another_products_sensor_has_no_formats_to_choose()
        {
            await using var ds = await StartAsync();

            var answer = await SendAsync(ds.Host, HttpMethod.Post, "metric-payload-options", ds.Seed.ShopReader, TypesOf(ds.Seed.Salaries));

            AssertRefused(answer, ForeignSensor);
        }

        [Fact]
        public async Task An_unknown_sensor_has_no_formats_as_before()
        {
            await using var ds = await StartAsync();

            var answer = await SendAsync(ds.Host, HttpMethod.Post, "metric-payload-options", ds.Seed.ShopReader, TypesOf(Guid.NewGuid()));

            Assert.Equal(HttpStatusCode.OK, answer.Status);
            Assert.Equal("[]", answer.Body);
        }

        [Fact]
        public async Task Another_products_sensor_history_is_not_read()
        {
            await using var ds = await StartAsync();

            var answer = await SendAsync(ds.Host, HttpMethod.Post, "query", ds.Seed.ShopReader, Query((ds.Seed.Salaries.ToString(), "Datapoints")));

            AssertRefused(answer, ForeignSensor);
        }

        [Fact]
        public async Task A_query_with_one_sensor_of_another_product_is_refused_whole()
        {
            await using var ds = await StartAsync();

            var answer = await SendAsync(ds.Host, HttpMethod.Post, "query", ds.Seed.ShopReader,
                Query((ds.Seed.Orders.ToString(), "Datapoints"), (ds.Seed.Salaries.ToString(), "Datapoints")));

            AssertRefused(answer, ForeignSensor);
        }

        // A target without a type reads nothing, so it is skipped like an unknown one, whatever sensor it names.
        [Fact]
        public async Task A_target_without_a_type_is_skipped_even_for_another_products_sensor()
        {
            await using var ds = await StartAsync();

            var answer = await SendAsync(ds.Host, HttpMethod.Post, "query", ds.Seed.ShopReader, Query((ds.Seed.Salaries.ToString(), "")));

            Assert.Equal(HttpStatusCode.OK, answer.Status);
            Assert.Equal("[]", answer.Body);
        }

        // === The data source still works for a key of the product ===

        // What the access check is about: the history of the key's own sensor is read, and named by its id.
        // How many points a query answers is not asserted here — the query answers the newest value only
        // today (GetSensorValues filters by ReceivingTime a page that comes newest first), a defect of its own.
        [Fact]
        public async Task The_history_of_the_keys_own_sensor_is_read()
        {
            await using var ds = await StartAsync();

            var answer = await SendAsync(ds.Host, HttpMethod.Post, "query", ds.Seed.PayrollKey, Query((ds.Seed.Salaries.ToString(), "Datapoints")));

            Assert.Equal(HttpStatusCode.OK, answer.Status);

            using var json = JsonDocument.Parse(answer.Body);
            var history = Assert.Single(json.RootElement.EnumerateArray());

            Assert.Equal(ds.Seed.Salaries.ToString(), history.GetProperty("target").GetString());

            var points = history.GetProperty("datapoints").EnumerateArray().Select(point => point[0].GetInt32()).ToArray();

            Assert.Contains(Salaries[^1], points);
            Assert.All(points, value => Assert.Contains(value, Salaries));
        }

        [Fact]
        public async Task An_unknown_sensor_in_a_query_is_skipped_as_before()
        {
            await using var ds = await StartAsync();

            var answer = await SendAsync(ds.Host, HttpMethod.Post, "query", ds.Seed.PayrollKey, Query((Guid.NewGuid().ToString(), "Datapoints")));

            Assert.Equal(HttpStatusCode.OK, answer.Status);
            Assert.Equal("[]", answer.Body);
        }

        // === The shape of a refusal ===

        // Grafana asks for JSON: the reason is plain text all the same, as every refused key is.
        [Fact]
        public async Task A_refusal_is_plain_text_whatever_the_client_accepts()
        {
            await using var ds = await StartAsync();

            var answer = await SendAsync(ds.Host, HttpMethod.Post, "query", ds.Seed.ShopReader,
                Query((ds.Seed.Salaries.ToString(), "Datapoints")), accept: "application/json");

            AssertRefused(answer, ForeignSensor);
        }

        // === No key at all ===

        [Fact]
        public async Task A_request_without_a_key_is_refused()
        {
            await using var ds = await StartAsync();

            var answer = await SendAsync(ds.Host, HttpMethod.Post, "metrics", null, "{}");

            AssertRefused(answer, KeyRequired);
        }


        // === Helpers ===

        // A refusal of the controller: 406 with the reason as plain text. The refusals of the telemetry
        // middleware (a master key, a key of a node) are asserted by status and reason only: they are written
        // without a content type.
        private static void AssertRefused(Reply answer, string reason, string contentType = PlainText)
        {
            Assert.Equal(HttpStatusCode.NotAcceptable, answer.Status);
            Assert.Equal(reason, answer.Body);
            Assert.Equal(contentType, answer.ContentType);
        }

        // One test's data source: the host over the two products with their sensors and keys.
        private async Task<Datasource> StartAsync()
        {
            var seed = await SeedAsync();
            var tree = new TreeViewModel(_valuesCache, new Mock<IFolderManager>().Object, _userManager);

            return new Datasource(await GrafanaDatasourceTestHost.StartAsync(_valuesCache, _userManager, tree), seed);
        }

        // The products are made new for every test, under names of their own: the folder of the database is
        // the class's, and what the earlier tests made is still in it.
        private async Task<Seed> SeedAsync()
        {
            var tag = Guid.NewGuid().ToString("N")[..6];

            var payroll = await _valuesCache.AddProductAsync($"payroll-{tag}", Guid.NewGuid());
            var shop = await _valuesCache.AddProductAsync($"shop-{tag}", Guid.NewGuid());

            var payrollKey = AddKey(payroll);
            var shopFullKey = AddKey(shop);

            var salaries = await AddSensorAsync(payroll, payrollKey, "salaries/total", Salaries);
            var orders = await AddSensorAsync(shop, shopFullKey, "orders/count", Orders);

            Assert.True(_valuesCache.TryGetSensorByPath(payroll.Id, "salaries/total", out var payrollSensor));

            return new Seed(payroll, shop, salaries, orders, payrollKey,
                ShopReader: AddKey(shop, KeyPermissions.CanReadSensorData),
                ShopSender: AddKey(shop, KeyPermissions.CanSendSensorData),
                NodeKey: AddKey(payrollSensor.Parent),
                MasterKey: AddKey(product: null));
        }

        private Guid AddKey(ProductModel product, KeyPermissions? permissions = null)
        {
            // No product: a master key.
            var entity = EntitiesFactory.BuildAccessKeyEntity(productId: (product?.Id ?? Guid.Empty).ToString(),
                permissions: permissions ?? AccessKeyModel.FullPermissions);

            return _valuesCache.AddAccessKey(new AccessKeyModel(entity)).Id;
        }

        // An Integer sensor open for Grafana with the values, a second apart, sent just before now. The path
        // puts a node between the root product and the sensor, as a real tree has: the sensor's root product is
        // a parent up from it.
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
            Assert.NotEqual(product.Id, sensor.Parent.Id);
            Assert.Equal(product.Id, sensor.Parent.Root.Id);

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

        private static async Task<Reply> SendAsync(GrafanaDatasourceTestHost host, HttpMethod method, string action, Guid? key, string body = null, string accept = null)
        {
            using var deadline = new CancellationTokenSource(Patience);

            using var http = new HttpClient();
            using var request = new HttpRequestMessage(method, action is null ? host.Base : new Uri($"{host.Base}/{action}"));

            if (body is not null)
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");

            if (key is { } id)
                request.Headers.Add("Key", id.ToString());

            if (accept is not null)
                request.Headers.Accept.ParseAdd(accept);

            using var response = await http.SendAsync(request, deadline.Token);

            return new Reply(response.StatusCode, response.Content.Headers.ContentType?.ToString(), await response.Content.ReadAsStringAsync(deadline.Token));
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

        // The values of the `value` field of every option of an answer, as a JSON array.
        private static string Values(string body)
        {
            using var json = JsonDocument.Parse(body);

            return JsonSerializer.Serialize(json.RootElement.EnumerateArray().Select(option => option.GetProperty("value").GetString()));
        }


        private sealed record Seed(ProductModel Payroll, ProductModel Shop, Guid Salaries, Guid Orders, Guid PayrollKey, Guid ShopReader, Guid ShopSender,
            Guid NodeKey, Guid MasterKey);

        private readonly record struct Reply(HttpStatusCode Status, string ContentType, string Body);


        // Disposing it stops the host.
        private sealed class Datasource(GrafanaDatasourceTestHost host, Seed seed) : IAsyncDisposable
        {
            internal GrafanaDatasourceTestHost Host { get; } = host;

            internal Seed Seed { get; } = seed;


            public ValueTask DisposeAsync() => Host.DisposeAsync();
        }
    }
}
