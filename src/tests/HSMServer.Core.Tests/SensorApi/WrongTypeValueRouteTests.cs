using HSMCommon.Model;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Core.Tests.MonitoringCoreTests;
using HSMServer.Core.Tests.MonitoringCoreTests.Fixture;
using HSMServer.ServerConfiguration;
using System;
using System.Collections.Generic;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.SensorApi
{
    // #1991: a value of another type than the sensor at its path is refused to its sender. A typed single-value
    // route answers 406 with the reason, as it does for a key that may not send; /list answers 200 with the reason
    // under the path, beside a value it stores. The bodies are written out because the tests pin the wire contract.
    public class WrongTypeValueRouteTests : MonitoringCoreTestsBase<CollectorSessionFixture>
    {
        private const string ClientName = "wrong-type-tests";

        private readonly string _key = TestProductsManager.TestProductKey.Id;
        private readonly string _telemetryPath = $"{TestProductsManager.ProductName}/{TestProductsManager.TestProductKey.DisplayName}/{ClientName}";


        public WrongTypeValueRouteTests(CollectorSessionFixture fixture, DatabaseRegisterFixture registerFixture)
            : base(fixture, registerFixture)
        {
        }


        [Fact]
        public async Task TypedRoute_AValueOfAnotherType_Is406WithTheReason()
        {
            await using var host = await StartHost();

            Assert.Equal(HttpStatusCode.OK, (await host.PostAsync("double", Double("wrongType/typed", 2.5), _key, ClientName)).Status);
            Assert.True(_valuesCache.TryGetSensorByPath(TestProductsManager.ProductId, "wrongType/typed", out var sensor));
            Assert.Equal(2.5, Assert.IsType<DoubleValue>(sensor.LastValue).Value);

            var refused = await host.PostAsync("int", Int("wrongType/typed", 3), _key, ClientName);

            Assert.Equal(HttpStatusCode.NotAcceptable, refused.Status);
            Assert.Equal("sensor \"wrongType/typed\" is Double, a value of type Integer is refused", refused.Body);

            // The refused value is not one the server received: only the double is counted.
            Assert.Equal(1, host.Telemetry.Sum("values", _telemetryPath));

            // The sensor holds what it held, and is not in Error.
            Assert.Equal(2.5, Assert.IsType<DoubleValue>(sensor.LastValue).Value);
            Assert.True(sensor.Status.Value.IsOk, sensor.Status.Value.Message);
        }

        [Fact]
        public async Task ListRoute_AValueOfAnotherType_IsAnEntryUnderItsPath_AndTheRestOfTheBatchIsStored()
        {
            await using var host = await StartHost();

            Assert.Equal(HttpStatusCode.OK, (await host.PostAsync("list", $"[{Int("wrongType/list", 3)}]", _key, ClientName)).Status);

            var (status, body) = await host.PostAsync("list", $"[{Double("wrongType/list", 2.5)},{Int("wrongType/listNext", 4)}]", _key, ClientName);

            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(new Dictionary<string, string> { ["wrongType/list"] = "sensor \"wrongType/list\" is Integer, a value of type Double is refused" },
                JsonSerializer.Deserialize<Dictionary<string, string>>(body));

            Assert.True(_valuesCache.TryGetSensorByPath(TestProductsManager.ProductId, "wrongType/list", out var refused));
            Assert.Equal(3, Assert.IsType<IntegerValue>(refused.LastValue).Value);

            Assert.True(_valuesCache.TryGetSensorByPath(TestProductsManager.ProductId, "wrongType/listNext", out var stored));
            Assert.Equal(4, Assert.IsType<IntegerValue>(stored.LastValue).Value);
        }


        private Task<SensorApiTestHost> StartHost() => SensorApiTestHost.StartAsync(_valuesCache, new CollectorSessionsConfig());

        private static string Int(string path, int value) =>
            $"{{\"Type\":1,\"Value\":{value},\"Comment\":null,\"Time\":\"{DateTime.UtcNow:O}\",\"Status\":1,\"Key\":null,\"Path\":\"{path}\"}}";

        private static string Double(string path, double value) =>
            $"{{\"Type\":2,\"Value\":{value.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"Comment\":null,\"Time\":\"{DateTime.UtcNow:O}\",\"Status\":1,\"Key\":null,\"Path\":\"{path}\"}}";
    }
}
