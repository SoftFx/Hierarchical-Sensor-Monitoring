using HSMServer.Core.ProductLogs.Host;
using HSMServer.LogStore;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    // The setting "VictoriaLogs address" (#2034) is for the links only: no host gets another configuration because of it.
    public sealed partial class HostLogConfigurationServiceTests
    {
        [Fact]
        public async Task TheVictoriaLogsAddress_MovesTheLinks_AndNoHostGetsAnotherConfiguration()
        {
            var (logs, hosts, product, key) = await AgentProductAsync();
            var address = string.Empty;
            var links = new LogsUiLinks(LogReadGateTests.Bundled(), logs, () => address);

            HostConfigurationAnswer Serve(HostPlatform platform, string agent) => hosts.Serve(key.Id.ToString(), "10.0.0.1", platform, agent);

            string Versions() => string.Join(" ", new[] { (HostPlatform.Linux, "0.21.0"), (HostPlatform.Linux, "0.18.0"), (HostPlatform.Windows, "0.11.0") }
                .Select(p => Serve(p.Item1, p.Item2)).Select(a => $"{a.Status}:{a.Configuration?.Version}:{string.Join(",", a.Configuration?.Files.Select(f => f.Version) ?? [])}"));

            var before = Versions();
            var relative = links.ForProduct(product.Id).Select(l => l.Url).ToList();

            address = "https://logs.example.com/";

            Assert.Equal(relative.Select(url => "https://logs.example.com" + url), links.ForProduct(product.Id).Select(l => l.Url));
            Assert.Equal(before, Versions());
            Assert.NotEmpty(relative);
        }
    }
}
