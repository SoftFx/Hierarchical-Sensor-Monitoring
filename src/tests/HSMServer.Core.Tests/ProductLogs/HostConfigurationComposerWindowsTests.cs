using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    /// <summary>
    /// The host configuration of a product's Windows agents (#2040, part W2): the same secrets, sinks and pipeline as the
    /// Linux one, other sources. Folders under a root the agent resolves (the conventional root as <c>convention</c>, no
    /// root literal), masks relative to it; Event Log channels; no journal and no containers.
    /// </summary>
    public sealed class HostConfigurationComposerWindowsTests
    {
        internal static HostComposition Compose(HostLogInput input = null) =>
            HostConfigurationComposer.Compose(input ?? WindowsInput(), HostConfigurationComposerTests.Store(), HostConfigurationComposerTests.Secrets(),
                HostConfigurationComposerTests.VersionKey, HostPlatform.Windows);

        // The standard product with the Windows sources of a typical Windows host.
        internal static HostLogInput WindowsInput() => HostConfigurationComposerTests.Input(own:
        [
            new LogSource { Id = "srv-logs", Kind = LogSourceKind.Folder, Path = "/var/log/gateway", Include = ["*.log"], Module = "api", LogKind = "main" },
            new LogSource { Id = "Audit:Journal", Kind = LogSourceKind.Journal, Units = ["gateway-audit.service"], Module = "audit", LogKind = "journal" },
            new LogSource { Id = "win-folder", Kind = LogSourceKind.Folder, Path = "C:\\Logs\\Gateway", Include = ["*.log", "archive/*.txt"], Exclude = ["*.gz"], Module = "api", LogKind = "win" },
            new LogSource { Id = "events", Kind = LogSourceKind.WindowsEventLog, Channels = ["Application", "System"], EventFilter = "*[System[Level<=3]]", Module = "windows", LogKind = "events" },
        ]);


        [Fact]
        public void TheStandardWindowsProduct_IsComposed_AndTheWindowsChecksPass()
        {
            var composition = Compose();

            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);
            Assert.Null(HostConfigurationSchema.Check(composition.Configuration, HostPlatform.Windows));

            // The Linux checks refuse it: a Windows configuration never passes for a Linux one.
            Assert.NotNull(HostConfigurationSchema.Check(composition.Configuration, HostPlatform.Linux));

            Assert.Equal([HostConfigurationComposer.PipelineFile, "source-events.json", "source-root.json", "source-win-folder.json"],
                composition.Configuration.Files.Select(f => f.Name));
        }

        [Fact]
        public void EachSourceIsReported_TheLinuxOnesSkippedWithTheirReason()
        {
            var sources = Compose().Sources.ToDictionary(s => s.SourceId);

            Assert.True(sources[LogSource.ConventionRootId].Included);
            Assert.True(sources["win-folder"].Included);
            Assert.True(sources["events"].Included);
            Assert.Contains("Linux folder", sources["srv-logs"].Skipped);
            Assert.Contains("system journal", sources["Audit:Journal"].Skipped);
            Assert.Contains("no containers on Windows agents", sources[LogSource.ConventionContainersId].Skipped);
        }

        [Fact]
        public void TheConventionalRoot_IsNamedConvention_WithRelativeMasks()
        {
            var source = Source(Compose(), "source-root.json", "src-root");

            Assert.Equal("file", (string)source["type"]);
            Assert.Equal(HostConfigurationComposer.ConventionRootReference, (string)source["root"]);
            Assert.Equal(["*\\*\\*"], Strings(source["include"]));
            Assert.Equal((long)TimeSpan.FromDays(365).TotalSeconds, (long)source["retentionSecs"]);
        }

        [Fact]
        public void AFolderSource_KeepsItsDriveLetterRoot_AndItsMasksRelative()
        {
            var source = Source(Compose(), "source-win-folder.json", "src-win-folder");

            Assert.Equal("C:\\Logs\\Gateway", (string)source["root"]);
            Assert.Equal(["*.log", "archive\\*.txt"], Strings(source["include"]));
            Assert.Equal(["*.gz"], Strings(source["exclude"]));
            Assert.Equal(4L << 20, (long)source["maxLineBytes"]);
            Assert.Equal((long)TimeSpan.FromDays(60).TotalSeconds, (long)source["retentionSecs"]);
            Assert.False((bool)source["deleteOutsideRoot"]);
        }

        [Fact]
        public void AnEventLogSource_NamesItsChannelsAndItsQuery()
        {
            var source = Source(Compose(), "source-events.json", "src-events");

            Assert.Equal("windows_event_log", (string)source["type"]);
            Assert.Equal(["Application", "System"], Strings(source["channels"]));
            Assert.Equal("*[System[Level<=3]]", (string)source["eventQuery"]);
            Assert.Equal(["type", "channels", "eventQuery"], source.Select(p => p.Key));

            var stamp = Stamp(Compose(), "source-events.json", "stamp-events");
            Assert.Contains(".module = \"windows\"", stamp);
            Assert.Contains(".kind = \"events\"", stamp);

            // A message is not cut at a CR: an event's text is not a file's line.
            Assert.DoesNotContain("\\r$", stamp);
        }

        [Fact]
        public void AnEventLogSourceWithoutAFilter_HasNoQuery()
        {
            var input = HostConfigurationComposerTests.Input(own: [new LogSource { Id = "app", Kind = LogSourceKind.WindowsEventLog, Channels = ["Application"], Module = "w", LogKind = "a" }]);

            Assert.False(Source(Compose(input), "source-app.json", "src-app").ContainsKey("eventQuery"));
        }

        [Fact]
        public void TheStamp_TakesApplicationAndLogFromTheLastParts_WithoutARootLiteral_AndDropsTheTrailingCr()
        {
            var stamp = Stamp(Compose(), "source-root.json", "stamp-root");

            Assert.Contains("hsm_p = split(string(.file) ?? \"\", r'[\\\\/]')", stamp);
            Assert.Contains(".module = string(hsm_p[-3]) ?? \"\"", stamp);
            Assert.Contains(".kind = string(hsm_p[-2]) ?? \"\"", stamp);
            Assert.DoesNotContain("ProgramData", stamp, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(HostConfigurationComposer.ConventionalRoot, stamp);

            // The CR goes before the masking, which is the pipeline's first stage after the stamp.
            Assert.Contains("if is_string(.message) { .message = replace(string!(.message), r'\\r$', \"\") }", stamp);
            Assert.Contains("\\r$", Stamp(Compose(), "source-win-folder.json", "stamp-win-folder"));
        }

        [Theory]
        [InlineData("*\\*.log")]
        [InlineData("*/*/*/*.log")]
        [InlineData("**\\*.log")]
        [InlineData("*/**/*")]
        public void AConventionalRootMaskThatIsNotApplicationLogFile_IsSkippedOnWindows(string mask)
        {
            var input = WindowsInput();
            input = input with
            {
                Sources = [.. input.Sources.Select(s => s.Source.Id == LogSource.ConventionRootId ? s with { Source = s.Source with { Include = [mask] } } : s)],
            };

            var entry = Compose(input).Sources.Single(s => s.SourceId == LogSource.ConventionRootId);

            Assert.False(entry.Included);
            Assert.Contains("three parts", entry.Skipped);
        }

        [Fact]
        public void SecretsSinksAndPipeline_AreTheLinuxOnes_ForTheSameFileSources()
        {
            var windows = Compose();
            var linux = HostConfigurationComposerTests.Compose();

            Assert.Equal(linux.Configuration.Secrets, windows.Configuration.Secrets);

            var windowsPipeline = HostConfigurationComposerTests.FileSpec(windows, HostConfigurationComposer.PipelineFile);
            var linuxPipeline = HostConfigurationComposerTests.FileSpec(linux, HostConfigurationComposer.PipelineFile);

            // The same file sinks with the same memory buffer; no containers chain, since a Windows host has none.
            Assert.Equal(["store-long", "store-short"], windowsPipeline["sinks"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));
            Assert.Equal(linuxPipeline["sinks"]!["store-short"]!.ToJsonString(), windowsPipeline["sinks"]!["store-short"]!.ToJsonString());
            Assert.Equal(linuxPipeline["transforms"]![HostConfigurationComposer.GuardId]!["source"]!.ToJsonString(),
                windowsPipeline["transforms"]![HostConfigurationComposer.GuardId]!["source"]!.ToJsonString());

            // Event Log lines join the file chain: masked first, then to the memory-buffered sinks.
            Assert.Equal(["stamp-events", "stamp-root", "stamp-win-folder"], Strings(windowsPipeline["transforms"]!["logs_mask"]!["inputs"]));
            Assert.DoesNotContain("logs_ctr_mask", windowsPipeline["transforms"]!.AsObject().Select(p => p.Key));
        }

        [Fact]
        public void ThePlatforms_HaveDifferentVersions_AndEachIsDeterministic()
        {
            Assert.Equal(Compose().Configuration.ToJson(), Compose().Configuration.ToJson());
            Assert.NotEqual(HostConfigurationComposerTests.Compose(WindowsInput()).Version, Compose().Version);
        }

        [Fact]
        public void AProductWithLinuxSourcesOnly_HasNothingToSendToWindows()
        {
            var input = HostConfigurationComposerTests.Input(own:
                [new LogSource { Id = "srv", Kind = LogSourceKind.Folder, Path = "/var/log/a", Include = ["*.log"], Module = "a", LogKind = "b" }]);
            input = input with { Sources = [.. input.Sources.Where(s => s.Source.Id != LogSource.ConventionRootId)] };

            var composition = Compose(input);

            Assert.Equal(HostCompositionOutcome.NothingToSend, composition.Outcome);
            Assert.Contains("Windows agent", composition.Reason);
        }

        [Fact]
        public void FingerprintSettings_AreNotSentToAWindowsAgent()
        {
            var input = HostConfigurationComposerTests.Input(own:
                [new LogSource { Id = "banner", Kind = LogSourceKind.Folder, Path = "D:\\Banner", Include = ["*.log"], Module = "a", LogKind = "b", FingerprintLines = 3 }]);

            Assert.Contains("Fingerprint", Compose(input).Sources.Single(s => s.SourceId == "banner").Skipped);
        }


        // === The Windows schema ===

        [Fact]
        public void EverythingOutsideTheWindowsSchema_IsRefused()
        {
            var cases = new (string Name, Action<JsonObject> Change)[]
            {
                ("journald", v => v["sources"]!["j"] = new JsonObject { ["type"] = "journald", ["includeUnits"] = new JsonArray("a.service") }),
                ("docker_logs", v => v["sources"]!["c"] = new JsonObject { ["type"] = "docker_logs", ["includeContainers"] = new JsonArray("app-") }),
                ("no root", v => v["sources"]!["app"]!.AsObject().Remove("root")),
                ("a Linux root", v => v["sources"]!["app"]!["root"] = "/var/log/app"),
                ("a relative root", v => v["sources"]!["app"]!["root"] = "Logs\\App"),
                ("a UNC root", v => v["sources"]!["app"]!["root"] = "\\\\server\\share\\logs"),
                ("a device root", v => v["sources"]!["app"]!["root"] = "\\\\?\\C:\\Logs"),
                ("a stream in the root", v => v["sources"]!["app"]!["root"] = "C:\\Logs\\App:hidden"),
                ("a short name in the root", v => v["sources"]!["app"]!["root"] = "C:\\PROGRA~3\\HSM"),
                ("a trailing dot in the root", v => v["sources"]!["app"]!["root"] = "C:\\Logs\\App."),
                ("a device name in the root", v => v["sources"]!["app"]!["root"] = "C:\\Logs\\NUL"),
                ("a wildcard in the root", v => v["sources"]!["app"]!["root"] = "C:\\Logs\\*"),
                ("an absolute mask", v => v["sources"]!["app"]!["include"] = new JsonArray("C:\\Windows\\*.log")),
                ("a rooted mask", v => v["sources"]!["app"]!["include"] = new JsonArray("\\Windows\\*.log")),
                ("a dot-dot mask", v => v["sources"]!["app"]!["include"] = new JsonArray("..\\*.log")),
                ("a dot part with a wildcard", v => v["sources"]!["app"]!["exclude"] = new JsonArray(".*\\x.log")),
                ("a stream in a mask", v => v["sources"]!["app"]!["include"] = new JsonArray("app.log:secret")),
                ("a trailing space in a mask", v => v["sources"]!["app"]!["include"] = new JsonArray("app \\*.log")),
                ("a device name in a mask", v => v["sources"]!["app"]!["include"] = new JsonArray("CON.log")),
                ("no channel", v => v["sources"]!["ev"]!["channels"] = new JsonArray()),
                ("a channel pattern", v => v["sources"]!["ev"]!["channels"] = new JsonArray("Microsoft-*")),
                ("a channel with a quote", v => v["sources"]!["ev"]!["channels"] = new JsonArray("App\"lication")),
                ("a channel twice", v => v["sources"]!["ev"]!["channels"] = new JsonArray("Application", "application")),
                ("an XML query", v => v["sources"]!["ev"]!["eventQuery"] = "<QueryList><Query><Select Path=\"Security\">*</Select></Query></QueryList>"),
                ("an unbalanced query", v => v["sources"]!["ev"]!["eventQuery"] = "*[System[Level=1]"),
                ("an event log option the server does not send", v => v["sources"]!["ev"]!["readExistingEvents"] = true),
                ("an event log data folder", v => v["sources"]!["ev"]!["dataDir"] = "C:\\Temp"),
            };

            Assert.Null(HostConfigurationSchema.CheckSpec(WindowsSpec(), HostPlatform.Windows));

            foreach (var (name, change) in cases)
            {
                var spec = WindowsSpec();
                change(spec);

                Assert.True(HostConfigurationSchema.CheckSpec(spec, HostPlatform.Windows) is not null, $"{name}: accepted {spec.ToJsonString()}");
            }

            // A Linux agent takes neither of the Windows sources.
            Assert.NotNull(HostConfigurationSchema.CheckSpec(WindowsSpec(), HostPlatform.Linux));
        }


        // An Event Log source declares no schema, so `.` can be typed `any` in the shared pipeline, and Vector's inference
        // of it varies from run to run where it joins file sources: a call that needs an object then fails `vector
        // validate` only some of the time (E103 on merge, E630 on flatten). Every such call takes `object!(.)`.
        [Fact]
        public void NoTransform_PassesTheBareRootWhereAnObjectIsNeeded()
        {
            var composition = Compose();
            var sources = composition.Configuration.Files
                .SelectMany(f => f.Spec["transforms"] is JsonObject transforms ? transforms.Select(t => (string)t.Value!["source"]) : [])
                .Where(source => source is not null)
                .ToList();

            Assert.Contains(sources, source => source.Contains("flatten(object!(.))"));
            Assert.Contains(sources, source => source.Contains("merge(object!(.), "));

            foreach (var source in sources)
            {
                Assert.DoesNotContain("flatten(.)", source);
                Assert.DoesNotContain("merge(., ", source);
            }
        }

        // === Golden file shared with the Windows agent ===

        /// <summary>
        /// The composed configuration of the standard product for a Windows agent, kept as
        /// <c>tests/contracts/product-logs/host-configuration.windows.json</c>, the contract with the Windows agent's core
        /// (part W2). Regenerate with HSM_UPDATE_GOLDEN=1.
        /// </summary>
        [Fact]
        public void TheStandardWindowsProduct_MatchesTheGoldenFile()
        {
            var json = JsonNode.Parse(Compose().Configuration.ToJson(knownSources: true))!.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }).Replace("\r\n", "\n") + "\n";

            var path = Path.Combine(HostConfigurationComposerTests.RepositoryRoot(), "tests", "contracts", "product-logs", "host-configuration.windows.json");

            if (Environment.GetEnvironmentVariable("HSM_UPDATE_GOLDEN") == "1")
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, json);
            }

            Assert.True(File.Exists(path), $"{path} is missing: run with HSM_UPDATE_GOLDEN=1");
            Assert.Equal(File.ReadAllText(path).Replace("\r\n", "\n"), json);
        }


        /// <summary>
        /// The agents' template for a Windows agent (the agent's own log folder and the computer's own log), kept as
        /// <c>tests/contracts/product-logs/host-configuration.windows-system-log.json</c>: the elevated end-to-end smoke of the
        /// agent reads the real Event Log with its source and stamp. Regenerate with HSM_UPDATE_GOLDEN=1.
        /// </summary>
        [Fact]
        public void TheAgentTemplateOnWindows_MatchesTheGoldenFile()
        {
            var type = ProductLogsService.AgentTemplate();
            var product = new HSMServer.Core.ProductLogs.ProductLogs
            {
                ProductType = type.Name,
                ModuleFolders = [new LogModuleFolder { Module = ProductLogsService.AgentModuleName, Folder = "C:\\ProgramData\\HSM Agent\\logs", Origin = LogSourceOrigin.Administrator }],
            };
            var input = HostConfigurationComposerTests.Input(type, own: []);
            var composition = Compose(input with { Sources = [.. input.Sources, .. ProductLogsService.ModuleSources(product, type), ProductLogsService.SystemLogSource(type)] });

            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);

            var json = JsonNode.Parse(composition.Configuration.ToJson(knownSources: true))!.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }).Replace("\r\n", "\n") + "\n";

            var path = Path.Combine(HostConfigurationComposerTests.RepositoryRoot(), "tests", "contracts", "product-logs", "host-configuration.windows-system-log.json");

            if (Environment.GetEnvironmentVariable("HSM_UPDATE_GOLDEN") == "1")
                File.WriteAllText(path, json);

            Assert.True(File.Exists(path), $"{path} is missing: run with HSM_UPDATE_GOLDEN=1");
            Assert.Equal(File.ReadAllText(path).Replace("\r\n", "\n"), json);
        }


        // === Helpers ===

        private static JsonObject WindowsSpec() => JsonNode.Parse("""
            {
              "sources": {
                "app": { "type": "file", "root": "C:\\Logs\\App", "include": ["*.log", "archive\\*.txt"], "exclude": ["*.gz"], "maxLineBytes": 4194304, "retentionSecs": 2592000 },
                "root": { "type": "file", "root": "convention", "include": ["*\\*\\*"], "maxLineBytes": 4194304, "retentionSecs": 2592000, "deleteOutsideRoot": false },
                "ev": { "type": "windows_event_log", "channels": ["Application", "Microsoft-Windows-PowerShell/Operational", "Windows PowerShell"], "eventQuery": "*[System[(Level=1 or Level=2)]]" }
              },
              "transforms": {
                "mask_app": { "type": "remap", "inputs": ["app", "root", "ev"], "source": ".message = redact(string!(.message), filters: [r'\\d{16}'])" }
              },
              "sinks": {
                "class_short": {
                  "type": "http", "inputs": ["mask_app"],
                  "uri": "https://logs.example.com/insert/jsonline?_msg_field=message",
                  "auth": { "strategy": "basic", "user": "SECRET[store.short_user]", "password": "SECRET[store.short_password]" },
                  "buffer": "memory"
                }
              }
            }
            """)!.AsObject();

        private static JsonObject Source(HostComposition composition, string file, string id) =>
            HostConfigurationComposerTests.FileSpec(composition, file)["sources"]![id]!.AsObject();

        private static string Stamp(HostComposition composition, string file, string id) =>
            (string)HostConfigurationComposerTests.FileSpec(composition, file)["transforms"]![id]!["source"];

        private static string[] Strings(JsonNode node) => [.. node!.AsArray().Select(n => (string)n)];
    }
}
