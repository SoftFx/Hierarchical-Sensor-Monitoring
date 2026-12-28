using HSMServer.Core.Model;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;
using HSMServer.Core.TableOfChanges;
using HSMServer.Model.ManagementApi.ProductLogs;
using Moq;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    // The computer's own log, the module system of the agents' template (#2034): what the page says of it per host, and that
    // a host where it is only not allowed yet is waited for, not refused.
    public sealed partial class HostLogConfigurationServiceTests
    {
        private static readonly InitiatorInfo AgentReport = InitiatorInfo.AsCollector("agent-key", false);

        private const string SystemSource = "system:system/system";

        // A product of the agents' template: its agent reported its own folder on web-1.
        private async Task<(ProductLogsService Logs, HostLogConfigurationService Hosts, ProductModel Product, AccessKeyModel Key)> AgentProductAsync()
        {
            var (logs, hosts) = CreateServices();
            var product = await _valuesCache.AddProductAsync(Unique("product"), System.Guid.Empty);

            Assert.Null(logs.ReportModuleFolder(product.Id, "web-1", ProductLogsService.AgentModuleName, "/var/log/hsm-linux-probe", AgentReport));
            Assert.Equal(ProductLogsService.AgentTemplateName, logs.GetProduct(product.Id).Value.Model.ProductType);

            return (logs, hosts, _valuesCache.GetProduct(product.Id), AddKey(product, LogKey));
        }

        private static SystemLogState SystemLog(ProductLogsService logs, HostLogConfigurationService hosts, ProductModel product)
        {
            var states = hosts.GetStates(product.Id);

            return ModuleLogStates.OfSystemLog(logs.GetProductType(ProductLogsService.AgentTemplateName).Value, states, hosts.GetProductHosts(states, []));
        }

        // The Linux agent posts the configuration as applied, then what it says of the source.
        private async Task ReportAsync(AccessKeyModel key, ProductModel product, HostComposition composition, string state, string detail)
        {
            var component = composition.Sources.Single(s => s.SourceId == SystemSource).ComponentId;

            await AddValueAsync(key, product, "web-1/.probe/Product logs/Configuration", $"{composition.Configuration.VersionFor(knownSources: true)} applied");
            await AddValueAsync(key, product, $"web-1/.probe/Product logs/Sources/{component}", state, detail);
        }

        // Not allowed on the host yet: a permission waited for. The module says so with the command, the host waits; nothing is
        // a fault. Any other refusal of the source stays a problem, and the host is not held for it.
        [Fact]
        public async Task NotAllowedYet_IsWaitedFor_WithTheCommand_AndAnyOtherRefusalIsAProblem()
        {
            var (logs, hosts, product, key) = await AgentProductAsync();
            var newest = hosts.Get(product.Id, HostPlatform.Linux).WithSystemLog;
            Assert.Equal(HostCompositionOutcome.Composed, newest.Outcome);

            await ReportAsync(key, product, newest, "not applied",
                "source-system.json 709b64be098f1f4e: source 'src-system': the system log: '*' is not in journaldUnits of /etc/hsm-linux-probe/logs-policy.json");

            var system = SystemLog(logs, hosts, product);
            Assert.Equal(ModuleLogState.NotAllowed, system.State);
            Assert.Equal(("web-1", ModuleLogState.NotAllowed), (Assert.Single(system.Hosts).Host, system.Hosts[0].State));
            Assert.Equal("sudo hsm-linux-probe-logs --allow-system-log", ModuleLogStates.AllowSystemLogCommand(HostPlatform.Linux));

            var row = Assert.Single(hosts.GetProductHosts(hosts.GetStates(product.Id), []));
            Assert.Equal(ProductLogHostState.Waiting, row.State);
            Assert.Equal("The computer's own log is not allowed on this host yet; everything else is read.", row.Text);

            // Vector's own error is no permission: a problem, and the host is not said to wait for one.
            await ReportAsync(key, product, newest, "error", "Vector: journalctl failed");

            Assert.Equal(ModuleLogState.Problem, SystemLog(logs, hosts, product).State);
            Assert.NotEqual(ProductLogHostState.Waiting, Assert.Single(hosts.GetProductHosts(hosts.GetStates(product.Id), [])).State);

            await ReportAsync(key, product, newest, "ok", null);

            Assert.Equal((ModuleLogState.Read, null), (SystemLog(logs, hosts, product).State, SystemLog(logs, hosts, product).Text));
            Assert.Equal(ProductLogHostState.Applied, Assert.Single(hosts.GetProductHosts(hosts.GetStates(product.Id), [])).State);
        }

        // A host whose agent is too old for the computer's log runs the configuration without it: the module names the agent
        // it needs.
        [Fact]
        public async Task AnOlderAgent_NeedsTheAgentThatReadsTheComputersLog()
        {
            var (logs, hosts, product, key) = await AgentProductAsync();
            var older = hosts.Get(product.Id, HostPlatform.Linux);
            Assert.DoesNotContain(older.Sources, s => s.SystemLog);

            Assert.Equal(HostConfigurationAnswerStatus.Ok, hosts.Serve(key.Id.ToString(), "10.0.0.1", HostPlatform.Linux, "0.20.0").Status);
            await AddValueAsync(key, product, "web-1/.probe/Product logs/Configuration", $"{older.Configuration.VersionFor(knownSources: true)} applied");

            var system = SystemLog(logs, hosts, product);
            Assert.Equal(ModuleLogState.Problem, system.State);
            Assert.Equal("web-1: Needs Linux agent 0.21.0 or later: the agent on this computer is older.", system.Text);

            // Another host's newer agent takes the newest configuration with the same key: web-1 still needs the newer agent.
            Assert.Equal(HostConfigurationAnswerStatus.Ok, hosts.Serve(key.Id.ToString(), "10.0.0.2", HostPlatform.Linux, "0.21.0").Status);
            Assert.Equal(ModuleLogState.Problem, SystemLog(logs, hosts, product).State);
        }

        // On Windows the computer's log reads System and Application. Vector reads an Event Log channel with one source only:
        // while another source of the product reads either, that one keeps working and the computer's log is left out on
        // the Windows hosts, with the reason on the module. Linux reads it as before.
        [Fact]
        public async Task AnotherSourceOfSystemOrApplication_KeepsWorking_AndTheComputersLogIsLeftOutOnWindows()
        {
            var (logs, hosts, product, key) = await AgentProductAsync();
            var events = new LogSource { Id = "events", Kind = LogSourceKind.WindowsEventLog, Channels = ["application"], Module = "windows", LogKind = "events" };
            Assert.True(logs.SetProductSources(product.Id, [events], null, Admin).Success);

            var windows = hosts.Get(product.Id, HostPlatform.Windows).WithSystemLog;
            Assert.Equal(HostCompositionOutcome.Composed, windows.Outcome);
            Assert.True(HostConfigurationSchema.Check(windows.Configuration, HostPlatform.Windows) is null, HostConfigurationSchema.Check(windows.Configuration, HostPlatform.Windows));

            var skipped = windows.Sources.Single(s => s.SourceId == SystemSource);
            Assert.Equal("System or Application is already read by windows of this product: remove that source to read the computer's log here.", skipped.Skipped);
            Assert.DoesNotContain(windows.Configuration.Files, f => f.Name == skipped.FileName);
            Assert.Contains(windows.Configuration.KnownSources, id => id == skipped.ComponentId);
            Assert.Contains(windows.Configuration.Files, f => f.Name == "source-events.json");

            // The hosts API shows it apart, with the reason it leaves the source out.
            var shown = HSMServer.Model.ManagementApi.ProductLogs.ProductLogsDtoMapper.ToDto(hosts.GetStates(product.Id))
                .Platforms.Single(p => p.Platform == "windows").WithSystemLog;
            Assert.Equal((windows.Version, skipped.Skipped), (shown.Version, shown.Sources.Single(s => s.SourceId == SystemSource).Skipped));

            // A Windows host runs it: the reason is the product's, without the host's name.
            await AddValueAsync(key, product, "win-1/HSM Agent/Product logs/Configuration", $"{windows.Configuration.VersionFor(knownSources: true)} applied");

            var system = SystemLog(logs, hosts, product);
            Assert.Equal((ModuleLogState.Skipped, skipped.Skipped), (system.State, system.Text));
            Assert.Equal(ProductLogHostState.Applied, Assert.Single(hosts.GetProductHosts(hosts.GetStates(product.Id), [])).State);

            var linux = hosts.Get(product.Id, HostPlatform.Linux).WithSystemLog;
            Assert.Null(linux.Sources.Single(s => s.SourceId == SystemSource).Skipped);

            // A Linux host reads it beside: the module is read, and says why the Windows host does not.
            var component = linux.Sources.Single(s => s.SourceId == SystemSource).ComponentId;
            await AddValueAsync(key, product, "web-1/.probe/Product logs/Configuration", $"{linux.Configuration.VersionFor(knownSources: true)} applied");
            await AddValueAsync(key, product, $"web-1/.probe/Product logs/Sources/{component}", "ok");

            system = SystemLog(logs, hosts, product);
            Assert.Equal((ModuleLogState.Read, skipped.Skipped), (system.State, system.Text));

            // A channel the computer's log does not read takes nothing from it.
            Assert.True(logs.SetProductSources(product.Id, [events with { Channels = ["Windows PowerShell"] }], null, Admin).Success);
            Assert.Null(hosts.Get(product.Id, HostPlatform.Windows).WithSystemLog.Sources.Single(s => s.SourceId == SystemSource).Skipped);
        }

        // The computer's log is stored once, in the product of the host's agent: the answer for an additional product has none,
        // and a product whose hosts only another product's agent serves says why with a line under its state.
        [Fact]
        public async Task AnAdditionalProduct_GetsNoComputersLog_AndSaysItIsStoredInTheAgentsProduct()
        {
            var (logs, hosts, product, _) = await AgentProductAsync();
            var infra = await AddProductAsync(logs, CreateType(logs));
            var infraKey = AddKey(infra, LogKey);

            foreach (var platform in new[] { HostPlatform.Linux, HostPlatform.Windows })
                Assert.Null(hosts.Get(product.Id, platform, HostConfigurationVariant.Additional).WithSystemLog);

            var additional = hosts.Get(product.Id, HostPlatform.Linux, HostConfigurationVariant.Additional);
            await AddValueAsync(infraKey, infra, "shared-1/.probe/Product logs/Configuration", "00000000000000b1 applied");
            await AddValueAsync(infraKey, infra, "shared-1/.probe/Product logs/Other products",
                $"serves also: {product.DisplayName}; {product.DisplayName}: applied {additional.Configuration.VersionFor(knownSources: true)}");

            var system = SystemLog(logs, hosts, product);
            Assert.Equal((ModuleLogState.OtherProduct, ModuleLogStates.StoredInOtherProduct), (system.State, system.Text));

            // The page knows it, so it shows no "0 errors, No lines" for lines that are elsewhere.
            var details = new ProductLogsTemplatesService(logs, hosts, null).GetDetails(product.Id, Mock.Of<IProductLogsAccess>(a => a.CanRead == true)).Value;
            Assert.Equal(["system"], details.Modules.Where(m => m.StoredElsewhere).Select(m => m.Module));
        }
    }
}
