using HSMServer.Core.Journal;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Core.Tests.MonitoringCoreTests;
using HSMServer.Core.Tests.MonitoringCoreTests.Fixture;
using HSMServer.SensorApi;
using HSMServer.ServerConfiguration;
using Moq;
using System;
using System.Buffers;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.SensorApi
{
    public sealed class LogFolderReportRouteFixture : DatabaseFixture
    {
        protected override string DatabaseFolder => nameof(LogFolderReportRouteTests);
    }


    /// <summary>
    /// A module's log folder report (#2118, part 4) over both transports of the Sensor API: the commands route and the
    /// session's commands op read the command, take it for the product of the key that sent it, and answer a refusal as
    /// the per-path error of a 200, as they answer a refused registration.
    /// </summary>
    public sealed class LogFolderReportRouteTests : MonitoringCoreTestsBase<LogFolderReportRouteFixture>, IDisposable
    {
        private const string ClientName = "log-folder-report-tests";

        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

        private readonly string _key = TestProductsManager.TestProductKey.Id;
        private readonly ProductLogsService _logs;


        public LogFolderReportRouteTests(LogFolderReportRouteFixture fixture, DatabaseRegisterFixture registerFixture)
            : base(fixture, registerFixture)
        {
            _logs = new ProductLogsService(_databaseCoreManager.DatabaseCore, _valuesCache, new Mock<IJournalService>().Object, new UnconfiguredLogStore());
        }

        public void Dispose() => _logs.Dispose();


        [Fact]
        public async Task AReport_IsTakenForTheKeysProduct_OverBothTransports()
        {
            await using var host = await SensorApiTestHost.StartAsync(_valuesCache, new CollectorSessionsConfig(), moduleFolders: _logs);
            using var socket = await OpenSessionAsync(host);

            var http = await PostAsync(host, "commands", $"[{Report("http-host", "Api", "/var/log/api")}]");
            var ack = await SendAsync(socket, 1, "commands", $"[{Report(null, "Worker", @"D:\\Logs\\Worker")}]");

            Assert.Equal(HttpStatusCode.OK, http.Status);
            Assert.Equal("{}", http.Body);
            Assert.Equal(200, (int)ack["status"]);

            var rows = _logs.GetProduct(TestProductsManager.ProductId).Value.Model.ModuleFolders;
            Assert.Equal([("Api", "/var/log/api", "http-host"), ("Worker", @"D:\Logs\Worker", null)], rows.Select(r => (r.Module, r.Folder, r.Host)));
            Assert.All(rows, r => Assert.Equal(LogSourceOrigin.Collector, r.Origin));
        }

        [Fact]
        public async Task ARefusedReport_IsThePerPathErrorOfA200_AndTheRegistrationsSentWithItAreApplied()
        {
            await using var host = await SensorApiTestHost.StartAsync(_valuesCache, new CollectorSessionsConfig(), moduleFolders: _logs);
            using var socket = await OpenSessionAsync(host);

            var http = await PostAsync(host, "commands", $"[{Registration("logs/http")},{Report("http-host", "Api", "relative/folder", path: "http-host/Api")}]");
            var ack = await SendAsync(socket, 1, "commands", $"[{Registration("logs/session")},{Report("bad host", "Api", "/var/log/api", path: "bad host/Api")}]");

            Assert.Equal(HttpStatusCode.OK, http.Status);
            Assert.Contains("The log folder report is refused", (string)JsonNode.Parse(http.Body)["http-host/Api"]);
            Assert.Equal(200, (int)ack["status"]);
            Assert.Contains("computerName", (string)ack["body"]["bad host/Api"]);

            Assert.True(_valuesCache.TryGetSensorByPath(TestProductsManager.ProductId, "logs/http", out _));
            Assert.True(_valuesCache.TryGetSensorByPath(TestProductsManager.ProductId, "logs/session", out _));
            Assert.Empty(_logs.GetProduct(TestProductsManager.ProductId).Value.Model.ModuleFolders);
        }

        [Fact]
        public async Task WithoutTheProductLogs_TheReportIsACommandTheServerDoesNotTake()
        {
            await using var host = await SensorApiTestHost.StartAsync(_valuesCache, new CollectorSessionsConfig());
            using var socket = await OpenSessionAsync(host);

            var http = await PostAsync(host, "commands", $"[{Report("h", "Api", "/var/log/api", path: "h/Api")}]");
            var ack = await SendAsync(socket, 1, "commands", $"[{Report("h", "Api", "/var/log/api", path: "h/Api")}]");

            Assert.Equal(HttpStatusCode.OK, http.Status);
            Assert.Equal(SensorIngestionService.UnsupportedCommand, (string)JsonNode.Parse(http.Body)["h/Api"]);
            Assert.Equal(SensorIngestionService.UnsupportedCommand, (string)ack["body"]["h/Api"]);
        }

        [Fact]
        public async Task AReportWithoutAKey_IsRefusedAsEveryCommandIs()
        {
            await using var host = await SensorApiTestHost.StartAsync(_valuesCache, new CollectorSessionsConfig(), moduleFolders: _logs);

            var http = await PostAsync(host, "commands", $"[{Report("h", "Api", "/var/log/api")}]", key: null);

            Assert.Equal(HttpStatusCode.NotAcceptable, http.Status);
            Assert.Empty(_logs.GetProduct(TestProductsManager.ProductId).Value.Model.ModuleFolders);
        }


        // The managed collector's bytes (WireFormatGoldenLockTests.Log_folder_report_matches_the_native_golden_bytes).
        private static string Report(string computer, string module, string folder, string path = null) =>
            $"{{\"Type\":1,\"ComputerName\":{(computer is null ? "null" : $"\"{computer}\"")},\"Module\":\"{module}\",\"Folder\":\"{folder}\",\"Key\":null," +
            $"\"Path\":\"{path ?? (computer is null ? module : $"{computer}/{module}")}\"}}";

        private static string Registration(string path) => $"{{\"Type\":0,\"Path\":\"{path}\",\"SensorType\":1}}";

        private async Task<(HttpStatusCode Status, string Body)> PostAsync(SensorApiTestHost host, string route, string body) =>
            await PostAsync(host, route, body, _key);

        private static async Task<(HttpStatusCode Status, string Body)> PostAsync(SensorApiTestHost host, string route, string body, string key)
        {
            using var deadline = new CancellationTokenSource(Patience);
            using var http = new HttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(host.HttpBase, route))
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };

            request.Headers.Add("ClientName", ClientName);

            if (key is not null)
                request.Headers.Add("Key", key);

            using var response = await http.SendAsync(request, deadline.Token);

            return (response.StatusCode, await response.Content.ReadAsStringAsync(deadline.Token));
        }

        private async Task<ClientWebSocket> OpenSessionAsync(SensorApiTestHost host)
        {
            using var deadline = new CancellationTokenSource(Patience);

            var socket = new ClientWebSocket();

            socket.Options.SetRequestHeader("ClientName", ClientName);
            socket.Options.SetRequestHeader("Key", _key);
            socket.Options.AddSubProtocol("hsm.sensors.v1");

            await socket.ConnectAsync(host.SessionUri, deadline.Token);

            Assert.Equal("hello", (string)(await ReceiveAsync(socket))["op"]);

            return socket;
        }

        private static async Task<JsonNode> SendAsync(ClientWebSocket socket, int id, string op, string body)
        {
            using var deadline = new CancellationTokenSource(Patience);

            await socket.SendAsync(Encoding.UTF8.GetBytes($"{{\"id\":{id},\"op\":\"{op}\",\"body\":{body}}}"), WebSocketMessageType.Text, true, deadline.Token);

            var ack = await ReceiveAsync(socket);

            Assert.Equal(id, (int)ack["ack"]);

            return ack;
        }

        private static async Task<JsonNode> ReceiveAsync(ClientWebSocket socket)
        {
            using var deadline = new CancellationTokenSource(Patience);

            var message = new ArrayBufferWriter<byte>();

            while (true)
            {
                var result = await socket.ReceiveAsync(message.GetMemory(4096), deadline.Token);

                Assert.Equal(WebSocketMessageType.Text, result.MessageType);

                message.Advance(result.Count);

                if (result.EndOfMessage)
                    return JsonNode.Parse(Encoding.UTF8.GetString(message.WrittenSpan));
            }
        }
    }
}
