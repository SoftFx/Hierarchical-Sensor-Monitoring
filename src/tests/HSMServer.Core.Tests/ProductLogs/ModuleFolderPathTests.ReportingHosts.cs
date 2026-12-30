using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;
using System.Collections.Generic;
using System.Linq;
using Xunit;
using LogModel = HSMServer.Core.ProductLogs.ProductLogs;

namespace HSMServer.Core.Tests.ProductLogs
{
    // The folder an administrator entered for a module that reported from named hosts (#2118, server 3.46.21): Change moves
    // only the place. The hosts that report the module read it, each under the ids of its reported folder, so neither Change
    // nor Reset makes a host read a file again.
    public sealed partial class ModuleFolderPathTests
    {
        private static LogModuleFolder EnteredOfHosts(string module, string folder) => Entered(module, folder) with { OfReportingHosts = true };

        private static LogModel TableOf(params LogModuleFolder[] rows) => ProductWith() with { ModuleFolders = rows };

        // What decides where a host's read position is and what it reads: the id, the host, the folder and the mask.
        private static IEnumerable<(string Id, string Host, string Path, string Mask)> Read(LogModel product, LogProductType type) =>
            ProductLogsService.ModuleSources(product, type).Select(s => (s.Source.Id, s.ModuleFolder.Host, s.Source.Path, s.Source.Include.Single()));

        private static IEnumerable<string> Ids(LogModel product, LogProductType type) => ProductLogsService.ModuleSources(product, type).Select(s => s.Source.Id);

        private static readonly LogModuleFolder HostA = Declaring(Reported("Api", "/var/log/api", "Host-A"), CountersKind, EventKind);
        private static readonly LogModuleFolder HostB = Reported("Api", "/srv/api", "host-b");


        // Change to the folder already reported: the host gets the same files under the same versions, so Vector is not even
        // reloaded; to another folder: the same sources in the same order, the place alone differs. Reset gives them back.
        [Fact]
        public void ChangeAndReset_OfAFolderReportedFromNamedHosts_KeepEverySource_AndMoveOnlyThePlace()
        {
            var type = TypeWithTree();
            var alone = TableOf(HostA);
            var both = TableOf(HostA, HostB);

            Assert.Equal(Read(alone, type), Read(TableOf(EnteredOfHosts("Api", "/var/log/api"), HostA), type));

            var moved = TableOf(EnteredOfHosts("Api", "/opt/api"), HostA, HostB);
            Assert.Equal(Read(both, type).Select(s => s with { Path = "/opt/api" }), Read(moved, type));
            Assert.Equal(["module:Api@host-a/info", "module:Api@host-a/errors", "module:Api@host-a/counters", "module:Api@host-a/event", "module:Api@host-b/info", "module:Api@host-b/errors"],
                Ids(moved, type));

            var before = HostConfigurationComposerTests.Compose(InputWith(type, alone));
            var same = HostConfigurationComposerTests.Compose(InputWith(type, TableOf(EnteredOfHosts("Api", "/var/log/api"), HostA)));
            Assert.True(before.Outcome == HostCompositionOutcome.Composed, before.Reason);
            Assert.Equal(before.Configuration.Version, same.Configuration.Version);
            Assert.Equal(before.Configuration.Files.Select(f => f.Spec.ToJsonString()), same.Configuration.Files.Select(f => f.Spec.ToJsonString()));

            // Every source of the moved folder is its host's alone, and keeps its component: the read position.
            var bothComposed = HostConfigurationComposerTests.Compose(InputWith(type, both));
            var movedComposed = HostConfigurationComposerTests.Compose(InputWith(type, moved));
            Assert.Null(HostConfigurationSchema.Check(movedComposed.Configuration));
            Assert.Equal(bothComposed.Sources.Select(s => (s.SourceId, s.ComponentId, s.FileName)), movedComposed.Sources.Select(s => (s.SourceId, s.ComponentId, s.FileName)));
            Assert.Equal(bothComposed.Configuration.KnownSources, movedComposed.Configuration.KnownSources);

            var info = Source(movedComposed, "module:Api@host-b/info", out var entry);
            Assert.True(entry.Included && entry.ModuleFolder, entry.Skipped);
            Assert.Equal(("host-b", "/opt/api/* Info.log"), ((string)info["host"], (string)info["include"]!.AsArray().Single()));
        }

        // A row stored before server 3.46.21, and one entered for a module that had reported nothing or only for every host:
        // read on every host, under the ids without a host. A report for every host has those ids, so Change keeps them too.
        [Fact]
        public void ARowWithoutTheMark_IsReadOnEveryHost_UnderTheGeneralIds()
        {
            var type = TypeWithTree();
            var stored = TableOf(Entered("Api", "/opt/api"), HostA, HostB);

            Assert.Equal([("module:Api/info", null), ("module:Api/errors", null)], Read(stored, type).Take(2).Select(s => (s.Id, s.Host)));
            Assert.DoesNotContain("module:Api@host-b/info", Ids(stored, type));
            Assert.Null(ProductLogsService.HostsReading(stored, stored.ModuleFolders[0]));

            var everyHost = Declaring(Reported("Api", "/srv/api", null), CountersKind);
            Assert.Equal(Ids(TableOf(everyHost), type), Ids(TableOf(Entered("Api", "/opt/api"), everyHost), type));
        }

        [Fact]
        public void AHostThatReportsLater_ReadsTheEnteredFolderToo_AndWithTheLastReportGone_EveryHostDoes()
        {
            var type = TypeWithTree();
            var entered = EnteredOfHosts("Api", "/opt/api");

            var one = TableOf(entered, HostB);
            Assert.Equal(["host-b"], ProductLogsService.HostsReading(one, entered));

            var later = TableOf(entered, HostB, Reported("Api", "/srv/api", "host-c"));
            Assert.Equal([.. Read(one, type), ("module:Api@host-c/info", "host-c", "/opt/api", "* Info.log"), ("module:Api@host-c/errors", "host-c", "/opt/api", "*.csv")], Read(later, type));

            // No host reports it any more: as a row without the mark, the only place left to read it from.
            var none = TableOf(entered);
            Assert.Null(ProductLogsService.HostsReading(none, entered));
            Assert.Equal(Read(TableOf(Entered("Api", "/opt/api")), type), Read(none, type));

            // A report for every host stays set aside by the named ones, and is read through once they are gone.
            var everyHost = Declaring(Reported("Api", "/srv/api", null), CountersKind);
            Assert.Equal(Ids(one, type), Ids(TableOf(entered, everyHost, HostB), type));
            Assert.Equal(["module:Api/info", "module:Api/errors", "module:Api/counters"], Ids(TableOf(entered, everyHost), type));
        }

        // A host whose stored report is refused (the conventional folder) reports the module all the same: it reads the
        // entered folder through the type's categories; what it declared stays unread.
        [Fact]
        public void AHostWithARefusedReport_ReadsTheEnteredFolder_ThroughTheTypesKindsOnly()
        {
            var type = TypeWithTree();
            var refused = Declaring(Reported("Api", "/var/log/hsm", "host-c"), EventKind);
            var product = TableOf(EnteredOfHosts("Api", "/opt/api"), HostB, refused);

            Assert.Equal(["host-b", "host-c"], ProductLogsService.HostsReading(product, product.ModuleFolders[0]));
            Assert.Equal(["module:Api@host-b/info", "module:Api@host-b/errors", "module:Api@host-c/info", "module:Api@host-c/errors"], Ids(product, type));

            var composition = HostConfigurationComposerTests.Compose(InputWith(type, product));
            Source(composition, "module:Api@host-c/info", out var entry);
            Assert.True(entry.Included, entry.Skipped);
        }

        // Only refused reports are left: nobody is known to read the module by its host, so every host does, as when the row
        // is entered then.
        [Fact]
        public void WithRefusedReportsOnly_EveryHostReadsTheEnteredFolder()
        {
            var type = TypeWithTree();
            var refused = Reported("Api", "/var/log/hsm", "host-c");
            var product = TableOf(EnteredOfHosts("Api", "/opt/api"), refused);

            Assert.Null(ProductLogsService.HostsReading(product, product.ModuleFolders[0]));
            Assert.Equal(["module:Api/info", "module:Api/errors"], Ids(product, type));
        }

        // One computer reports under its short and its full name, and its agent takes the sources of both: in the entered
        // folder the same files are read once, under the short name; a declared category that differs is read for its own.
        // The sources left out stay known, so the agent keeps its read positions.
        [Fact]
        public void AHostUnderItsShortAndItsFullName_ReadsTheEnteredFolderOnce()
        {
            var type = TypeWithTree();
            var other = EventKind with { Mask = "other *.log" };
            var full = Declaring(Reported("Api", "/var/log/api", "web.example"), CountersKind, other);
            var shortName = Declaring(Reported("Api", "/srv/api", "Web"), CountersKind, EventKind);
            string[] ofShort = ["module:Api@web/info", "module:Api@web/errors", "module:Api@web/counters", "module:Api@web/event"];

            // Whichever reported first.
            Assert.Equal(["module:Api@web.example/event", .. ofShort], Ids(TableOf(EnteredOfHosts("Api", "/opt/api"), full, shortName), type));
            var product = TableOf(EnteredOfHosts("Api", "/opt/api"), shortName, full);
            Assert.Equal([.. ofShort, "module:Api@web.example/event"], Ids(product, type));

            // The states are of what is read; both names read the folder.
            var row = ModuleLogStates.Of(product, type, States(HostConfigurationComposerTests.Compose(InputWith(type, product))))[0];
            Assert.Equal(["Web", "web.example"], row.ReadOnHosts);
            Assert.Equal(["module:Api@web.example/event"], row.Kinds.Where(k => k.ReadOnHost == "web.example").Select(k => k.SourceId));

            // Alone, or beside a name that only looks alike, the full name reads for itself.
            Assert.Equal(6, Ids(TableOf(EnteredOfHosts("Api", "/opt/api"), full, Reported("Api", "/srv/api", "web-2")), type).Count());
            // Read on every host, the folder has the hosts' names on the declared categories only.
            Assert.Equal(["module:Api/info", "module:Api/errors", .. ofShort[2..], "module:Api@web.example/event"], Ids(TableOf(Entered("Api", "/opt/api"), shortName, full), type));
        }

        // The sources of one host in an entered folder stand where its reported row does, so the cap cuts the same ones after
        // Change as before it, and never a folder an administrator entered for another module.
        [Fact]
        public void PastTheCap_ChangeCutsTheSameSources_AndTheCutHostIsNamed()
        {
            var type = TypeWithTree();
            var rows = Enumerable.Range(0, 60).Select(i => Reported("Api", "/var/log/api", $"host-{i:D2}")).ToList();
            var before = TableOf([.. rows]);
            var product = TableOf([EnteredOfHosts("Api", "/opt/api"), .. rows]);

            Assert.Equal(Ids(before, type), Ids(product, type));
            Assert.Equal(ProductLogsService.ModuleSourcesOverCap(before, type), ProductLogsService.ModuleSourcesOverCap(product, type));
            Assert.Equal(20, ProductLogsService.ModuleSourcesOverCap(product, type).Count);

            var state = ModuleLogStates.Of(product, type, States(HostConfigurationComposerTests.Compose(InputWith(type, product))))[0];
            Assert.Equal((ModuleLogState.NotSent, 60, 120), (state.State, state.ReadOnHosts.Count, state.Kinds.Count));
            Assert.StartsWith("info (on host-50): not sent, the product has more than", state.Detail);

            // One more host's report is refused, as it is without the entered folder; an administrator's write counts the
            // administrator's rows alone.
            var more = TableOf([.. product.ModuleFolders, Reported("Api", "/var/log/api", "host-x")]);
            Assert.NotNull(ProductLogsService.ModuleSourcesProblem(product, type, more, type));
            Assert.Null(ProductLogsService.AdministratorSourcesProblem(before, type, product, type));
        }

        // Each host's category is a state of its own, and the row's is the worst of them, naming the host: one host's trouble
        // is not hidden behind the others'.
        [Fact]
        public void TheStateOfAFolderOfReportingHosts_HasEachTypesKindPerHost_AndNamesTheHostOfTheWorst()
        {
            var type = TypeWithTree();
            var product = TableOf(EnteredOfHosts("Api", "/opt/api"), HostA, HostB);
            var composition = HostConfigurationComposerTests.Compose(InputWith(type, product));
            (string, string, string, string) Report(string host, string id, string state, string detail = null) =>
                (host, composition.Sources.Single(s => s.SourceId == id).ComponentId, state, detail);

            var row = ModuleLogStates.Of(product, type, States(composition,
                Report("host-a", "module:Api@host-a/info", "ok"), Report("host-a", "module:Api@host-a/errors", "ok"),
                Report("host-a", "module:Api@host-a/counters", "ok"), Report("host-a", "module:Api@host-a/event", "ok"),
                Report("host-b", "module:Api@host-b/info", "ok"), Report("host-b", "module:Api@host-b/errors", "not applied", "no permission")))[0];

            Assert.Equal(["Host-A", "host-b"], row.ReadOnHosts);
            Assert.Equal(
            [
                ("info", false, "Host-A", ModuleLogState.Read), ("errors", false, "Host-A", ModuleLogState.Read),
                ("info", false, "host-b", ModuleLogState.Read), ("errors", false, "host-b", ModuleLogState.Problem),
                ("counters", true, "Host-A", ModuleLogState.Read), ("event", true, "Host-A", ModuleLogState.Read),
            ], row.Kinds.Select(k => (k.Kind, k.Declared, k.ReadOnHost, k.State)));
            Assert.Equal(ModuleLogState.Problem, row.State);
            Assert.Contains("host-b", row.Detail);
            Assert.Contains("no permission", row.Detail);
        }


        // === The conventional folder entered by hand: the type's categories only ===

        // The conventional folder holds other products' lines, and a declared mask is the application's to change: an
        // administrator who enters it, a folder above it or one in it reads it through the type's categories alone. A
        // declared kind's source is skipped with the reason, so it stays known and its host keeps its read position; the
        // row's state stays that of what is read there.
        [Theory]
        [InlineData("/var/log/hsm")]
        [InlineData("/var/log")]
        [InlineData("/var/log/hsm/api")]
        public void ADeclaredKind_InAConventionalFolderAnAdministratorEntered_IsSkippedWithAReason(string folder)
        {
            var type = TypeWithTree();

            foreach (var entered in new[] { Entered("Api", folder), EnteredOfHosts("Api", folder) })
            {
                var product = TableOf(entered, Declaring(Reported("Api", "/var/log/api", "host-a"), EventKind));
                var composition = HostConfigurationComposerTests.Compose(InputWith(type, product));
                Assert.Null(HostConfigurationSchema.Check(composition.Configuration));

                var read = composition.Sources.Where(s => s.ModuleFolder && s.Included).ToList();
                Assert.Equal(["info", "errors"], read.Select(s => s.SourceId.Split('/')[1]));

                var skipped = composition.Sources.Single(s => s.SourceId == "module:Api@host-a/event");
                Assert.Equal((false, ConventionalFolder.DeclaredNotRead), (skipped.Included, skipped.Skipped));
                Assert.Contains(skipped.ComponentId, composition.Configuration.KnownSources);

                var state = ModuleLogStates.Of(product, type, States(composition, [.. read.Select(s => ("host-a", s.ComponentId, "ok", (string)null))]))[0];
                Assert.Equal((ModuleLogState.Read, null), (state.State, state.Detail));
                var kind = state.Kinds.Single(k => k.Declared);
                Assert.Equal((ModuleLogState.NotSent, ConventionalFolder.DeclaredNotRead, "host-a"), (kind.State, kind.Detail, kind.ReadOnHost));
            }

            // A type's category of that name is read there, under the same id.
            var withEvent = type with { Modules = [type.Modules[0] with { Kinds = [.. type.Modules[0].Kinds, new LogTypeKind { Name = "event", Mask = "event *.log" }] }] };
            var taken = HostConfigurationComposerTests.Compose(InputWith(withEvent, TableOf(EnteredOfHosts("Api", folder), Declaring(Reported("Api", "/var/log/api", "host-a"), EventKind))));
            Assert.True(taken.Sources.Single(s => s.SourceId == "module:Api@host-a/event").Included);
        }

        // Nothing but declared kinds: nothing is read in the folder, and the row says so.
        [Fact]
        public void AConventionalFolderReadThroughDeclaredKindsOnly_IsNotSent()
        {
            var product = TableOf(Entered("Worker", "/var/log/hsm/worker"), Declaring(Reported("Worker", "/var/log/worker", null), EventKind));
            var composition = HostConfigurationComposerTests.Compose(InputWith(TypeWithTree(), product));

            var state = ModuleLogStates.Of(product, TypeWithTree(), States(composition))[0];
            Assert.Equal((ModuleLogState.NotSent, ConventionalFolder.DeclaredNotRead), (state.State, state.Detail));
            Assert.Equal(ModuleLogState.NotSent, state.Kinds.Single().State);
        }
    }
}
