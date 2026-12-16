using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    // Change and Reset of a module's folder keep the source id, so the component and its read positions (#2118, server
    // 3.46.21). What Vector makes of it: it keeps the position of a file it no longer sees, so a folder left and come back
    // to goes on where it was read to.
    public sealed partial class HostConfigurationVectorTests
    {
        // The folder a host reported, another entered instead, then Reset: Vector restarted between the first two, stopped
        // for over a minute (the age at which it forgets a file that went while it was watched), and reloaded back and
        // forth. Every line is read once, those written to the folder while it was not read included. Takes four minutes.
        [VectorFact]
        public void AFolderChangedAndResetUnderOneSourceId_IsReadFromWhereItWas_WithNoLineTwice()
        {
            var reported = new LogModuleFolder { Module = "Api", Folder = "/srv/a", Origin = LogSourceOrigin.Collector, Host = "host-1" };
            var entered = new LogModuleFolder { Module = "Api", Folder = "/srv/b", OfReportingHosts = true };
            var before = ComposedOf(reported);
            var changed = ComposedOf(entered, reported);

            // Both configurations read one source, "module:Api@host-1/info", under one component.
            var (id, atA) = InfoSource(before);
            var (changedId, atB) = InfoSource(changed);
            Assert.Equal(id, changedId);
            Assert.Equal(("/srv/a/* Info.log", "/srv/b/* Info.log"), ((string)atA["include"]!.AsArray().Single(), (string)atB["include"]!.AsArray().Single()));

            var (exit, output) = Execute(folder =>
            {
                File.WriteAllText(Path.Combine(folder, "a.json"), Reading(id, atA).ToJsonString());
                File.WriteAllText(Path.Combine(folder, "b.json"), Reading(id, atB).ToJsonString());
                File.WriteAllText(Path.Combine(folder, "run.sh"), PositionsScript);

                return "/w/run.sh";
            }, before.Configuration, "--entrypoint sh", minutes: 8);

            Assert.True(exit == 0, output);
            Assert.Equal(["2026-01 a1", "2026-02 a2", "2026-03 a3 while /b was read", "2026-04 a4 while stopped", "2026-05 a5 after the reload", "2026-11 b1", "2026-12 b2"],
                output.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("read: ")).Select(l => l["read: ".Length..]));
        }

        private static HostComposition ComposedOf(params LogModuleFolder[] rows)
        {
            var composition = HostConfigurationComposerTests.Compose(ModuleFolderPathTests.InputWith(ModuleFolderPathTests.TypeWithTree(),
                ModuleFolderPathTests.ProductWith() with { ModuleFolders = rows }));
            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);

            return composition;
        }

        private static (string Id, JsonObject Source) InfoSource(HostComposition composition)
        {
            var entry = composition.Sources.Single(s => s.SourceId == "module:Api@host-1/info");
            var source = Render(HostConfigurationComposerTests.FileSpec(composition, entry.FileName))["sources"]![entry.ComponentId]!.DeepClone().AsObject();
            // One line is one record here: the join of records is not what is looked at.
            source.Remove("multiline");

            return (entry.ComponentId, source);
        }

        // The source alone, its lines as they come written to a file.
        private static JsonObject Reading(string id, JsonObject source) => new()
        {
            ["data_dir"] = "/tmp/data",
            ["sources"] = new JsonObject { [id] = source.DeepClone() },
            ["sinks"] = new JsonObject
            {
                ["out"] = new JsonObject
                {
                    ["type"] = "file",
                    ["inputs"] = new JsonArray(id),
                    ["path"] = "/tmp/out.txt",
                    ["encoding"] = new JsonObject { ["codec"] = "text" },
                },
            },
        };

        // Waits for what is expected to be read, then a little longer for what is not; the pauses are the case itself.
        private static readonly string PositionsScript = string.Join('\n',
            "set -u; cd /tmp; mkdir -p data /srv/a /srv/b; touch out.txt",
            "A='/srv/a/api Info.log'; B='/srv/b/api Info.log'",
            "start() { cp /w/$1.json now.json; vector -c now.json > vector.log 2>&1 & P=$!; }",
            "reload() { cp /w/$1.json now.json; kill -HUP $P; }",
            "stop() { kill -TERM $P; wait $P; }",
            "expect() { for i in $(seq 60); do grep -q \"$1\" out.txt && sleep 3 && return; sleep 1; done; echo \"not read: $1\"; cat vector.log; exit 1; }",
            "echo '2026-01 a1' > \"$A\"; echo '2026-11 b1' > \"$B\"",
            "start a; expect a1; echo '2026-02 a2' >> \"$A\"; expect a2; stop",
            // Change, with a restart: more than a minute without the folder /srv/a, Vector running, then stopped as long.
            "start b; expect b1; echo '2026-03 a3 while /b was read' >> \"$A\"; sleep 70; stop",
            "echo '2026-04 a4 while stopped' >> \"$A\"; sleep 65",
            // Reset, with a restart; then Change and Reset again, with reloads.
            "start a; expect a4",
            "reload b; echo '2026-12 b2' >> \"$B\"; expect b2; sleep 65",
            "echo '2026-05 a5 after the reload' >> \"$A\"; reload a; expect a5; stop",
            "sort out.txt | sed 's/^/read: /'", "");
    }
}
