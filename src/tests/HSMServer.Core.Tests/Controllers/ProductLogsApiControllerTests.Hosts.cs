using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using HSMSensorDataObjects.SensorValueRequests;
using HSMServer.Core.Model;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;
using HSMServer.Core.Tests.ProductLogs;
using HSMServer.Mcp;
using HSMServer.Model.ManagementApi;
using HSMServer.Model.ManagementApi.ProductLogs;
using ModelContextProtocol;
using Xunit;

namespace HSMServer.Core.Tests.Controllers
{
    // The Hosts tab's read (#2043, step 8.6): the hosts of every product, over REST and MCP.
    public sealed partial class ProductLogsApiControllerTests
    {
        // === GET logs/hosts ===

        [Fact]
        public async Task TheHostsOfEveryProduct_AreListedWithTheirState_FilteredAndPaged()
        {
            var a = await AddProductAsync();
            var b = await AddProductAsync();
            Assert.Equal(200, StatusOf(Controller().AddLogName(a.Id, new AddLogNameRequestDto { Name = $"legacy-{Guid.NewGuid():N}"[..20] })));

            var secrets = HostConfigurationComposerTests.Secrets();
            using var hosts = new HostLogConfigurationService(_model, _valuesCache, HostConfigurationComposerTests.Store(), secrets);
            var linux = hosts.Get(a.Id, HostPlatform.Linux).Version;
            var windows = hosts.Get(a.Id, HostPlatform.Windows);

            var keyA = AddLogKey(a);
            var keyB = AddLogKey(b);
            // #2118 part 8: the host's line about its local Vector folder is the comment of Configuration.
            const string LocalValid = "Local Vector config on this host: 1 file, valid. Not managed by HSM.";
            const string LocalBroken = "Local Vector config on this host: 2 files, invalid: duplicate sink id found: out. Not managed by HSM. " +
                                       "Vector keeps its last good configuration; HSM's changes wait until it is fixed.";
            await AddReportAsync(keyA, a, "lin-1/.module/Product logs/Configuration", $"{linux} applied", LocalValid);
            await AddReportAsync(keyA, a, "win-1/.module/Product logs/Configuration", $"{windows.Version} not fully applied: source-root.json refused",
                LocalBroken);
            await AddReportAsync(keyB, b, "old-1/.module/Product logs/Configuration", "0123456789abcdef applied");
            // #2101: a source Vector does not read is reported error with the container named; an ok one is not listed.
            const string NotRead = "container lingua-seq (a864bf6c3b0f) is not read: Docker cannot read its log and answers with an error line";
            await AddReportAsync(keyA, a, "lin-1/.module/Product logs/Sources/src-containers", "error", NotRead);
            await AddReportAsync(keyA, a, "lin-1/.module/Product logs/Sources/src-app", "ok");
            // A source the host no longer reports (removed or renamed; the server keeps its sensor) is not listed.
            await AddReportAsync(keyA, a, "lin-1/.module/Product logs/Sources/src-gone", "error", "cannot open /var/log/hsm/gone", DateTime.UtcNow.AddHours(-1));
            _records.Clear();

            LogHostsListDto List(Guid? product = null, string platform = null, string state = null, int? offset = null, int? limit = null) =>
                Assert.IsType<LogHostsListDto>(BodyOf(Controller(hosts: hosts).GetLogHosts(product, platform, state, offset, limit)));

            var mine = List().Hosts.Where(h => h.ProductId == a.Id || h.ProductId == b.Id).ToList();
            Assert.Equal(3, mine.Count);

            var lin = mine.Single(h => h.Host == "lin-1/.module");
            Assert.Equal((a.Id, a.DisplayName, "linux", linux, linux, true, "current", "composed", (string)null),
                (lin.ProductId, lin.ProductName, lin.Platform, lin.Version, lin.CurrentVersion, lin.Applied, lin.State, lin.Configuration, lin.Problem));
            var notRead = Assert.Single(lin.SourceProblems);
            Assert.Equal(("src-containers", "error", NotRead), (notRead.ComponentId, notRead.State, notRead.Detail));
            Assert.Equal((LocalValid, true), (lin.LocalConfig, lin.LocalConfigValid));

            var win = mine.Single(h => h.Host == "win-1/.module");
            Assert.Equal(("windows", false, "notApplied", "source-root.json refused"), (win.Platform, win.Applied, win.State, win.Problem));
            Assert.Equal(windows.Sources.Where(s => s.Skipped is not null).Select(s => (s.SourceId, s.Skipped)), win.SkippedSources.Select(s => (s.SourceId, s.Reason)));
            Assert.Equal((LocalBroken, false), (win.LocalConfig, win.LocalConfigValid));

            var old = mine.Single(h => h.Host == "old-1/.module");
            Assert.Equal((b.Id, (string)null, "0123456789abcdef", (string)null, true, "behind", (string)null),
                (old.ProductId, old.Platform, old.Version, old.CurrentVersion, old.Applied, old.State, old.Configuration));
            Assert.True(old.LastSeen > DateTime.UtcNow.AddMinutes(-5));
            // An agent older than the local folder sends no line.
            Assert.Equal(((string)null, (bool?)null), (old.LocalConfig, old.LocalConfigValid));

            // The filters.
            Assert.Equal(["lin-1/.module", "win-1/.module"], List(product: a.Id).Hosts.Select(h => h.Host));
            Assert.Equal(["old-1/.module"], List(product: b.Id).Hosts.Select(h => h.Host));
            Assert.Equal(["lin-1/.module"], List(product: a.Id, platform: "linux").Hosts.Select(h => h.Host));
            Assert.Equal(["old-1/.module"], List(product: b.Id, platform: "unknown").Hosts.Select(h => h.Host));
            Assert.Equal(["win-1/.module"], List(product: a.Id, state: "notApplied").Hosts.Select(h => h.Host));
            Assert.Empty(List(product: Guid.NewGuid()).Hosts);

            // The pages: the total counts what the filters match.
            var first = List(product: a.Id, limit: 1);
            var second = List(product: a.Id, offset: 1, limit: 1);
            Assert.Equal((2, 0, 1, "lin-1/.module"), (first.Total, first.Offset, first.Limit, Assert.Single(first.Hosts).Host));
            Assert.Equal((2, 1, "win-1/.module"), (second.Total, second.Offset, Assert.Single(second.Hosts).Host));
            Assert.Equal(ProductLogsAdministrationService.DefaultHostsPage, List().Limit);

            // The MCP twin renders the same service.
            var tools = new ProductLogsMcpTools(Service(hosts: hosts), HttpOf(_caller));
            Assert.Equal(JsonSerializer.Serialize(List(product: a.Id)), JsonSerializer.Serialize(tools.ListLogHosts(a.Id)));

            Assert.Empty(_records);

            // Administrators only.
            Admit(read: false, write: false);
            Assert.Throws<McpException>(() => tools.ListLogHosts());
        }

        [Theory]
        [InlineData("macos", null, null, null, "platform")]
        [InlineData(null, "broken", null, null, "state")]
        [InlineData(null, null, -1, null, "offset")]
        [InlineData(null, null, null, 0, "limit")]
        [InlineData(null, null, null, 501, "limit")]
        public void AHostsFilterOrPageOutOfItsBounds_Is400OnItsKey(string platform, string state, int? offset, int? limit, string key)
        {
            var result = Controller().GetLogHosts(null, platform, state, offset, limit);

            Assert.Equal(400, StatusOf(result));
            Assert.Equal([key], ErrorOf(result).Details.Keys);
        }

        [Fact]
        public void TheHostsOfEveryProduct_WithoutAHostConfigurationService_Are503()
        {
            var service = new ProductLogsAdministrationService(_model, _storeNames, new UnconfiguredLogStore(), new UnconfiguredLogStore(), _folders.Object,
                _authorization.Object, _users.Object);

            Assert.Equal(503, StatusOf(service.GetLogHosts(null, null, null, null, null, _caller).ToActionResult()));
        }


        private AccessKeyModel AddLogKey(ProductModel product)
        {
            var key = new AccessKeyModel(Guid.NewGuid(), product.Id) { ExpirationTime = DateTime.MaxValue }
                .Update(new HSMServer.Core.Cache.UpdateEntities.AccessKeyUpdate(Guid.Empty, KeyState.Active)
                {
                    Permissions = AccessKeyModel.FullPermissions | KeyPermissions.CanSendLogs,
                    DisplayName = $"key_{Guid.NewGuid():N}",
                });

            Assert.NotNull(_valuesCache.AddAccessKey(key));

            return key;
        }

        private async Task AddReportAsync(AccessKeyModel key, ProductModel product, string path, string value, string comment = null, DateTime? time = null)
        {
            var result = await _valuesCache.AddSensorValueAsync(key.Id, product.Id,
                new StringSensorValue { Path = path, Value = value, Comment = comment, Time = time ?? DateTime.UtcNow });

            Assert.True(result.IsOk, result.Error);
        }
    }
}
