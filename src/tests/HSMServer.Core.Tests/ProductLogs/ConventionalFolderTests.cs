using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;
using LogModel = HSMServer.Core.ProductLogs.ProductLogs;

namespace HSMServer.Core.Tests.ProductLogs
{
    /// <summary>
    /// A collector may not report the conventional log folder, a folder above it or one in it (#2118): it holds the lines of
    /// every product of a host. A report of it is refused, and one stored before the rule is sent to no host.
    /// </summary>
    public sealed class ConventionalFolderTests
    {
        public static TheoryData<string, bool> Folders => new()
        {
            // Linux: the folder, in it, above it.
            { "/var/log/hsm", true },
            { "/var/log/hsm/", true },
            { "/var/log/hsm/gateway/main", true },
            { "/var/log", true },
            { "/var", true },
            { "/", true },
            // Another spelling of the same folder.
            { "/var//log///hsm", true },
            { "/var/./log/hsm/.", true },
            { "/var/log/billing/../hsm/gateway", true },
            { "/srv/..", true },
            // Vector reads a '[' of a folder as a pattern: this names /var/log/hsm.
            { "/var/log/[h]sm/gateway", true },
            { "/[v]ar/log/hsm", true },
            // Another folder: a longer name, another case (Linux), a sibling.
            { "/var/log/hsm-billing", false },
            { "/var/log/HSM", false },
            { "/var/log/billing", false },
            { "/var/log/hsm/../billing", false },
            { "/srv/var/log/hsm", false },
            { "/srv/billing/logs[1]", false },

            // Windows: either separator, any case, any drive.
            { @"C:\ProgramData\HSM\logs", true },
            { @"C:\ProgramData\HSM\logs\", true },
            { @"C:\ProgramData\HSM\logs\gateway\main", true },
            { @"c:/programdata/hsm/LOGS", true },
            { @"C:\ProgramData\\HSM\logs", true },
            { @"C:\ProgramData\Billing\..\HSM\.\logs", true },
            { @"C:\ProgramData\HSM", true },
            { @"C:\ProgramData", true },
            { @"C:\", true },
            { @"D:\", true },
            { @"D:\ProgramData\HSM\logs\gateway", true },
            { @"C:\ProgramData\HSM\logs-billing", false },
            { @"C:\ProgramData\Billing\logs", false },
            { @"C:\Logs\HSM\logs", false },
            { @"D:\Logs\Billing", false },
        };

        [Theory]
        [MemberData(nameof(Folders))]
        public void TheConventionalFolder_OneAboveIt_AndOneInIt_AreKnownByTheirText(string folder, bool overlaps)
        {
            Assert.Equal(overlaps, ConventionalFolder.Overlaps(folder));

            // A report of it is refused, some spellings for their own reason before; an administrator's row is not.
            var report = ProductLogsValidator.CheckReportedModuleFolder("host-a", "Api", folder);
            var row = new ProductLogsValidator.Errors();
            ProductLogsValidator.NormalizeModuleFolders([new LogModuleFolder { Module = "Api", Folder = folder }], row);

            Assert.Equal(row.Any ? row.ToString().Replace("modules[0].folder", "folder") : overlaps ? ConventionalFolder.ReportRefused : null, report);
        }

        // What no report may be, whatever it names: the server cannot resolve %ProgramData%, and a UNC or device path is none.
        [Theory]
        [InlineData(@"%ProgramData%\HSM\logs")]
        [InlineData(@"\\?\C:\ProgramData\HSM\logs")]
        [InlineData(@"\\host-a\C$\ProgramData\HSM\logs")]
        [InlineData(@"C:\PROGRA~3\HSM\logs")]
        [InlineData(@"C:\ProgramData.\HSM\logs")]
        [InlineData("C:")]
        [InlineData("var/log/hsm")]
        public void AnotherNameOfIt_IsNoFolderToReport(string folder) =>
            Assert.NotNull(ProductLogsValidator.CheckReportedModuleFolder("host-a", "Api", folder));


        private static LogModuleFolder Row(LogSourceOrigin origin, string folder, string host = null, params LogDeclaredKind[] kinds) =>
            new() { Module = "Api", Folder = folder, Origin = origin, Host = host, DeclaredKinds = kinds };

        private static (HostLogInput Input, LogModel Product) With(params LogModuleFolder[] rows)
        {
            var type = ModuleFolderPathTests.TypeWithTree();
            var product = ModuleFolderPathTests.ProductWith() with { ModuleFolders = rows };

            return (ModuleFolderPathTests.InputWith(type, product), product);
        }

        private static IReadOnlyList<ModuleFolderState> States(LogModel product, HostPlatform platform, HostComposition composition) =>
            ModuleLogStates.Of(product, ModuleFolderPathTests.TypeWithTree(), new HostLogStates(product.ProductId,
                new Dictionary<HostPlatform, HostComposition> { [platform] = composition }, [], []));

        // A row stored before the rule is left out of both answers, its kinds of the type and the one it declared. Its
        // sources stay known, so the agents keep their read positions and delete no file both products read any earlier; the
        // conventional root and its own positions are as they were.
        [Theory]
        [InlineData(HostPlatform.Linux, "/var/log/hsm/gateway/main", "host-a", false)]
        [InlineData(HostPlatform.Linux, "/var/log", null, false)]
        [InlineData(HostPlatform.Linux, "/var/log/hsm", "host-a", true)]
        [InlineData(HostPlatform.Windows, @"C:\ProgramData\HSM\logs", "host-a", false)]
        [InlineData(HostPlatform.Windows, @"C:\ProgramData\HSM", null, true)]
        public void AStoredRefusedRow_IsSentToNoHost_AndItsReadPositionsStay(HostPlatform platform, string folder, string host, bool additional)
        {
            var (input, product) = With(Row(LogSourceOrigin.Collector, folder, host, new LogDeclaredKind { Name = "event", Mask = "*.log" }));
            input = HostConfigurationAdditionalTests.WithListedRoot(input);
            var naming = additional ? HostNaming.Additional(input.ProductId) : HostNaming.Own;

            var composition = HostConfigurationAdditionalTests.Compose(input, platform, naming);
            var without = HostConfigurationAdditionalTests.Compose(HostConfigurationAdditionalTests.WithListedRoot(With().Input), platform, naming);
            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);

            var entries = composition.Sources.Where(s => s.ModuleFolder).ToList();
            Assert.Equal(["info", "errors", "event"], entries.Select(e => e.SourceId[(e.SourceId.LastIndexOf('/') + 1)..]));
            Assert.All(entries, e => Assert.Equal(ConventionalFolder.ReportRefused, e.Skipped));
            Assert.All(entries, e => Assert.Contains(e.ComponentId, composition.Configuration.KnownSources));

            // The files are those of the product without the row, the root's included.
            Assert.Equal(without.Configuration.Files.Select(f => (f.Name, f.Version)), composition.Configuration.Files.Select(f => (f.Name, f.Version)));
            Assert.Contains(composition.Configuration.Files, f => f.Name == naming.File("source-root.json"));
            Assert.Equal(without.Configuration.Version, composition.Configuration.Version);

            var state = Assert.Single(States(product, platform, composition));
            Assert.Equal((ModuleLogState.Refused, ConventionalFolder.ReportRefused), (state.State, state.Detail));
        }

        [Theory]
        [InlineData(HostPlatform.Linux, "/var/log/hsm/gateway/main")]
        [InlineData(HostPlatform.Windows, @"C:\ProgramData\HSM\logs\gateway\main")]
        public void AnAdministratorsRowOfTheSameFolder_IsSentInBothAnswers(HostPlatform platform, string folder)
        {
            var (input, product) = With(Row(LogSourceOrigin.Administrator, folder));

            foreach (var naming in new[] { HostNaming.Own, HostNaming.Additional(input.ProductId) })
            {
                var composition = HostConfigurationAdditionalTests.Compose(input, platform, naming);

                Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);
                Assert.All(composition.Sources.Where(s => s.ModuleFolder), s => Assert.True(s.Included, s.Skipped));
                Assert.Equal(2, composition.Sources.Count(s => s.ModuleFolder));
                Assert.Equal(ModuleLogState.Waiting, Assert.Single(States(product, platform, composition)).State);
            }
        }

        // A refused row of a host is read by nobody, so it does not set the module's row for every host aside; under an
        // administrator's row it still says that it is refused.
        [Fact]
        public void ARefusedRow_SetsNothingAside_AndSaysSoBesideAnyRow()
        {
            var refused = Row(LogSourceOrigin.Collector, "/var/log/hsm", "host-a");
            var (input, product) = With(refused, Row(LogSourceOrigin.Collector, "/srv/api"));
            var composition = HostConfigurationAdditionalTests.Compose(input, naming: HostNaming.Own);

            Assert.Equal(["module:Api/info", "module:Api/errors"], composition.Sources.Where(s => s.ModuleFolder && s.Included).Select(s => s.SourceId));
            Assert.Equal([ModuleLogState.Refused, ModuleLogState.Waiting], States(product, HostPlatform.Linux, composition).Select(s => s.State));

            (input, product) = With(Row(LogSourceOrigin.Administrator, "/opt/api"), refused);
            composition = HostConfigurationAdditionalTests.Compose(input, naming: HostNaming.Own);
            Assert.Equal([ModuleLogState.Waiting, ModuleLogState.Refused], States(product, HostPlatform.Linux, composition).Select(s => s.State));
        }
    }
}
