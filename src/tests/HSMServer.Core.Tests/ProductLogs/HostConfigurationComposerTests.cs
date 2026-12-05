using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;
using HSMServer.Core.ProductLogs.Vrl;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    /// <summary>The write logins of the tests, in memory.</summary>
    internal sealed class MemorySecrets : ILogStoreSecrets
    {
        public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

        public bool TryRead(string name, out string value) => Values.TryGetValue(name, out value) && !string.IsNullOrEmpty(value);
    }


    /// <summary>
    /// The host configuration of a product's Linux agents (#2038): the structure the agent's root helper takes, composed
    /// from the product's sources, its type's rules and the store's classes in the folder's tenant, with the guard and one
    /// sink per class; deterministic, refused while something it needs cannot be read, and checked as the helper checks it.
    /// </summary>
    public sealed class HostConfigurationComposerTests
    {
        public const string ShortPassword = "short-password-0123456789";
        public const string LongPassword = "long-password-0123456789";

        internal static readonly LogTenant Tenant = new(7, 0);


        internal static LogStoreOptions Store(string writeUrl = "https://logs.example.com", TimeSpan? shortRetention = null, bool withLogin = true) => new()
        {
            Mode = LogStoreMode.Existing,
            Targets =
            [
                Target("short", 0, writeUrl, shortRetention ?? TimeSpan.FromDays(60), withLogin, "short-write-0"),
                Target("long", 0, writeUrl, TimeSpan.FromDays(365), withLogin, "long-write-0"),
                Target("short", 7, writeUrl, shortRetention ?? TimeSpan.FromDays(60), withLogin, "short-write-7"),
                Target("long", 7, writeUrl, TimeSpan.FromDays(365), withLogin, "long-write-7"),
            ],
        };

        private static LogStoreTarget Target(string name, uint account, string writeUrl, TimeSpan retention, bool withLogin, string secret) => new()
        {
            ClassName = name,
            WriteUri = new Uri(writeUrl),
            Write = withLogin ? new LogStoreLogin($"tenant-{account}", secret) : null,
            AccountId = account,
            ProjectId = 0,
            StreamFields = ["product", "host", "application", "log"],
            NameField = "product",
            ReadUri = new Uri("https://logs.example.com"),
            IsBundled = false,
            Retention = retention,
        };

        internal static MemorySecrets Secrets() => new()
        {
            Values =
            {
                ["short-write-7"] = ShortPassword,
                ["long-write-7"] = LongPassword,
                ["short-write-0"] = "other-tenant-short",
                ["long-write-0"] = "other-tenant-long",
            },
        };

        internal static LogProductType GatewayType(string extraMaskKey = null) => new()
        {
            Name = "gateway",
            MaskingRules =
            [
                new LogMaskingRule { Id = "fix", Kind = LogMaskingKind.FixTags, Tags = [554, 925] },
                new LogMaskingRule { Id = "json", Kind = LogMaskingKind.JsonKeys, Keys = extraMaskKey is null ? ["password"] : ["password", extraMaskKey] },
            ],
            ParsingRules =
            [
                new LogParsingRule
                {
                    Id = "json-lines", Application = "api*", Log = "*",
                    Steps = [new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Json }],
                },
            ],
            ClassRoutes = [new LogClassRoute("audit", "*", "long")],
            DefaultClass = "short",
        };

        internal static HostLogInput Input(LogProductType type = null, IReadOnlyList<LogSource> own = null, string productName = "gateway-eu")
        {
            type ??= GatewayType();

            var sources = new List<EffectiveLogSource>
            {
                new(new LogSource { Id = LogSource.ConventionRootId, Kind = LogSourceKind.Folder, Origin = LogSourceOrigin.Convention }, false, true),
                new(new LogSource { Id = LogSource.ConventionContainersId, Kind = LogSourceKind.Containers, Origin = LogSourceOrigin.Convention }, false, true),
            };

            sources.AddRange((own ??
            [
                new LogSource { Id = "srv-logs", Kind = LogSourceKind.Folder, Path = "/var/log/gateway", Include = ["*.log", "archive/*.txt"], Exclude = ["*.gz"], Application = "api", Log = "main" },
                new LogSource { Id = "Audit:Journal", Kind = LogSourceKind.Journal, Units = ["gateway-audit.service"], Application = "audit", Log = "journal" },
                new LogSource { Id = "win-folder", Kind = LogSourceKind.Folder, Path = "C:\\Logs\\Gateway", Include = ["*.log"], Application = "api", Log = "win" },
                new LogSource { Id = "events", Kind = LogSourceKind.WindowsEventLog, Channels = ["Application"], Application = "windows", Log = "application" },
            ]).Select(s => new EffectiveLogSource(s, false, false)));

            return new HostLogInput(Guid.Parse("2038a1d4-0000-4000-8000-000000002038"), productName, type.Name, Tenant, sources,
                new LogRuleSet([new LogMaskingRule { Id = "all", Kind = LogMaskingKind.Regex, Pattern = "Bearer [A-Za-z0-9._-]+", Replacement = "Bearer ***" }], [type]));
        }

        private static HostComposition Compose(HostLogInput input = null, LogStoreOptions store = null, MemorySecrets secrets = null) =>
            HostConfigurationComposer.Compose(input ?? Input(), store ?? Store(), secrets ?? Secrets());


        // === The structure ===

        [Fact]
        public void TheStandardProduct_IsComposed_AndTheHelperChecksPass()
        {
            var composition = Compose();

            Assert.Equal(HostCompositionOutcome.Composed, composition.Outcome);
            Assert.Null(HostConfigurationSchema.Check(composition.Configuration));

            var files = composition.Configuration.Files.Select(f => f.Name).ToList();

            Assert.Equal(HostConfigurationComposer.PipelineFile, files[0]);
            Assert.Contains("source-root.json", files);
            Assert.Contains("source-containers.json", files);
            Assert.Contains("source-srv-logs.json", files);
            Assert.Equal(5, files.Count);
        }

        // A product with a log name but no type: global masking only, no parsing rules, the store's default class.
        internal static HostLogInput UntypedInput() =>
            Input() with { ProductType = null, Rules = new LogRuleSet(Input().Rules.GlobalMasking, []) };

        [Fact]
        public void AProductWithoutAType_LeavesTheEmptyParseStageOut_AndTheHelperChecksPass()
        {
            var composition = Compose(UntypedInput());

            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);
            Assert.Null(HostConfigurationSchema.Check(composition.Configuration));

            var transforms = composition.Configuration.Files.Single(f => f.Name == HostConfigurationComposer.PipelineFile).Spec["transforms"]!.AsObject();

            Assert.DoesNotContain("logs_parse", transforms.Select(t => t.Key));
            Assert.All(transforms, t => Assert.False(t.Value!["type"]!.GetValue<string>() == "remap" && string.IsNullOrWhiteSpace((string)t.Value["source"]), t.Key));
            Assert.All(transforms.SelectMany(t => t.Value!["inputs"]!.AsArray()), input => Assert.NotEqual("logs_parse", (string)input));
            Assert.Equal(["logs_mask", "logs_mask_failed"], transforms["logs_restamp"]!["inputs"]!.AsArray().Select(i => (string)i));
            Assert.Equal(["short"], composition.Configuration.Secrets.Keys.Where(k => k.EndsWith("_user")).Select(k => k[..^5]));
        }

        [Fact]
        public void EachSourceIsReported_WithWhatBecameOfIt()
        {
            var sources = Compose().Sources.ToDictionary(s => s.SourceId);

            Assert.True(sources[LogSource.ConventionRootId].Included);
            Assert.Equal("src-root", sources[LogSource.ConventionRootId].ComponentId);
            Assert.True(sources["Audit:Journal"].Included);
            Assert.Matches("^src-audit-journal-[0-9a-f]{8}$", sources["Audit:Journal"].ComponentId);
            Assert.Contains("Windows folder", sources["win-folder"].Skipped);
            Assert.Contains("Windows Event Log", sources["events"].Skipped);
        }

        [Fact]
        public void AFolderSource_ReadsItsMasksUnderItsPath_WithTheRetentionOfItsClass()
        {
            var spec = FileSpec(Compose(), "source-srv-logs.json");
            var source = spec["sources"]!["src-srv-logs"]!.AsObject();

            Assert.Equal("file", (string)source["type"]);
            Assert.Equal(["/var/log/gateway/*.log", "/var/log/gateway/archive/*.txt"], Strings(source["include"]));
            Assert.Equal(["/var/log/gateway/*.gz"], Strings(source["exclude"]));
            Assert.Equal(4L << 20, (long)source["maxLineBytes"]);
            Assert.Equal((long)TimeSpan.FromDays(60).TotalSeconds, (long)source["retentionSecs"]);
            Assert.False((bool)source["deleteOutsideRoot"]);
        }

        [Fact]
        public void TheConventionalRoot_KeepsFilesAsLongAsTheLongestClassOfTheType()
        {
            var source = FileSpec(Compose(), "source-root.json")["sources"]!["src-root"]!.AsObject();

            Assert.Equal(["/var/log/hsm/*/*/*"], Strings(source["include"]));
            Assert.Equal((long)TimeSpan.FromDays(365).TotalSeconds, (long)source["retentionSecs"]);
        }

        [Fact]
        public void TheStamp_SetsWhoseLineItIs_BeforeTheRules()
        {
            var stamp = (string)FileSpec(Compose(), "source-srv-logs.json")["transforms"]!["stamp-srv-logs"]!["source"];

            Assert.Contains(".product = \"gateway-eu\"", stamp);
            Assert.Contains(".product_type = \"gateway\"", stamp);
            Assert.Contains(".application = \"api\"", stamp);
            Assert.Contains(".log = \"main\"", stamp);

            var mask = FileSpec(Compose(), HostConfigurationComposer.PipelineFile)["transforms"]!["logs_mask"]!.AsObject();

            var journal = Compose().Sources.Single(s => s.SourceId == "Audit:Journal").ComponentId;

            Assert.Equal(["stamp-" + journal["src-".Length..], "stamp-containers", "stamp-root", "stamp-srv-logs"], Strings(mask["inputs"]));
            Assert.True((bool)mask["dropOnError"]);
            Assert.True((bool)mask["rerouteDropped"]);
        }

        [Fact]
        public void OneSinkPerClass_InTheFoldersTenant_WithItsWriteLoginAsSecretReferences()
        {
            var composition = Compose();
            var sinks = FileSpec(composition, HostConfigurationComposer.PipelineFile)["sinks"]!.AsObject();

            Assert.Equal(["store-long", "store-long-containers", "store-short", "store-short-containers"], sinks.Select(p => p.Key).Order(StringComparer.Ordinal));

            var shortSink = sinks["store-short"]!.AsObject();

            Assert.Equal("https://logs.example.com/insert/jsonline?_stream_fields=product,host,application,log&_msg_field=message&_time_field=timestamp", (string)shortSink["uri"]);
            Assert.Equal("SECRET[store.short_user]", (string)shortSink["auth"]!["user"]);
            Assert.Equal("SECRET[store.short_password]", (string)shortSink["auth"]!["password"]);
            Assert.Equal("7", (string)shortSink["headers"]!["AccountID"]);
            Assert.Equal("0", (string)shortSink["headers"]!["ProjectID"]);
            Assert.Equal("zstd", (string)shortSink["compression"]);
            Assert.Equal("memory", (string)shortSink["buffer"]);
            Assert.Equal(["logs_class.short"], Strings(shortSink["inputs"]));
            Assert.Equal("disk", (string)sinks["store-short-containers"]!["buffer"]);
            Assert.Equal(["logs_class.short_containers"], Strings(sinks["store-short-containers"]!["inputs"]));

            // Only the folder's tenant's logins, never another tenant's.
            Assert.Equal(new Dictionary<string, string>
            {
                ["long_password"] = LongPassword,
                ["long_user"] = "tenant-7",
                ["short_password"] = ShortPassword,
                ["short_user"] = "tenant-7",
            }, composition.Configuration.Secrets);
            Assert.DoesNotContain("other-tenant", composition.Configuration.ToJson());
        }

        [Fact]
        public void ThePasswordsAppearOnlyInTheSecrets_AndNeverInToString()
        {
            var configuration = Compose().Configuration;

            foreach (var file in configuration.Files)
                Assert.DoesNotContain("password-0123456789", file.Spec.ToJsonString());

            Assert.DoesNotContain("password-0123456789", configuration.ToString());
        }

        [Fact]
        public void TheGuard_KeepsHalfTheRetention_AndCutsWhatTheStoreWouldDrop()
        {
            var guard = (string)FileSpec(Compose(), HostConfigurationComposer.PipelineFile)["transforms"]![HostConfigurationComposer.GuardId]!["source"];

            Assert.Contains($"hsm_back = {(long)TimeSpan.FromDays(30).TotalSeconds}", guard);
            Assert.Contains($"hsm_back = {(long)TimeSpan.FromDays(365).TotalSeconds / 2}", guard);
            Assert.Contains("hsm_age >= -86400", guard);
            Assert.Contains("> 245760", guard);
            Assert.Contains("truncate(hsm_msg, 32768)", guard);
            Assert.Contains("> 900", guard);
        }

        [Fact]
        public void AStoreWhoseNameFieldIsNotProduct_GetsTheNameThere()
        {
            var store = Store();
            store = new LogStoreOptions
            {
                Mode = store.Mode,
                Targets = [.. store.Targets.Select(t => new LogStoreTarget
                {
                    ClassName = t.ClassName, WriteUri = t.WriteUri, Write = t.Write, AccountId = t.AccountId, ProjectId = t.ProjectId,
                    StreamFields = ["service"], NameField = "service", ReadUri = t.ReadUri, IsBundled = false, Retention = t.Retention,
                })],
            };

            var pipeline = FileSpec(Compose(store: store), HostConfigurationComposer.PipelineFile);
            var guard = (string)pipeline["transforms"]![HostConfigurationComposer.GuardId]!["source"];

            Assert.Contains("if hsm_class == \"short\" { .service = .product; del(.product) }", guard);
            Assert.StartsWith("https://logs.example.com/insert/jsonline?_stream_fields=service&", (string)pipeline["sinks"]!["store-short"]!["uri"]);
        }

        [Fact]
        public void ContainersOnly_NoFilesSinks()
        {
            var input = Input(own: [new LogSource { Id = LogSource.ConventionRootId, Kind = LogSourceKind.Folder, Origin = LogSourceOrigin.Convention, Enabled = false }]);
            input = input with { Sources = [.. input.Sources.Where(s => s.Source.Id != LogSource.ConventionRootId || !s.Implicit)] };

            var sinks = FileSpec(Compose(input), HostConfigurationComposer.PipelineFile)["sinks"]!.AsObject();

            Assert.Equal(["store-long-containers", "store-short-containers"], sinks.Select(p => p.Key).Order(StringComparer.Ordinal));
        }

        [Fact]
        public void ContainerExclusionsTheDockerSourceCannotMake_AreInTheStamp()
        {
            var input = Input(own:
            [
                new LogSource
                {
                    Id = LogSource.ConventionContainersId, Kind = LogSourceKind.Containers, Origin = LogSourceOrigin.Convention,
                    IncludeNames = ["app-"], ExcludeImages = ["busybox:latest"], ExcludeLabels = ["noisy", "tier=debug"],
                },
            ]);
            input = input with { Sources = [.. input.Sources.Where(s => s.Source.Id != LogSource.ConventionContainersId || !s.Implicit)] };

            var spec = FileSpec(Compose(input), "source-containers.json");
            var stamp = (string)spec["transforms"]!["stamp-containers"]!["source"];

            Assert.Equal(["app-"], Strings(spec["sources"]!["src-containers"]!["includeContainers"]));
            Assert.Contains("if includes([\"busybox:latest\"], string(.image) ?? \"\") { abort }", stamp);
            Assert.Contains("if (get(hsm_l, [\"noisy\"]) ?? null) != null { abort }", stamp);
            Assert.Contains("if (get(hsm_l, [\"tier\"]) ?? null) == \"debug\" { abort }", stamp);
            Assert.Contains("%hsm_kind = \"containers\"", stamp);
        }

        [Fact]
        public void FingerprintSettings_AreNotSentToALinuxAgent()
        {
            var input = Input(own: [new LogSource { Id = "banner", Kind = LogSourceKind.Folder, Path = "/var/log/banner", Include = ["*.log"], Application = "a", Log = "b", FingerprintLines = 3 }]);

            var entry = Compose(input).Sources.Single(s => s.SourceId == "banner");

            Assert.False(entry.Included);
            Assert.Contains("Fingerprint", entry.Skipped);
        }


        // === Versions ===

        [Fact]
        public void TheSameInput_GivesTheSameConfiguration()
        {
            Assert.Equal(Compose().Configuration.ToJson(), Compose().Configuration.ToJson());
            Assert.Matches("^[0-9a-f]{16}$", Compose().Version);
        }

        [Fact]
        public void ARuleChange_GivesANewVersion_OfThePipelineOnly()
        {
            var before = Compose();
            var after = Compose(Input(GatewayType(extraMaskKey: "apiKey")));

            Assert.NotEqual(before.Version, after.Version);
            Assert.NotEqual(Version(before, HostConfigurationComposer.PipelineFile), Version(after, HostConfigurationComposer.PipelineFile));
            Assert.Equal(Version(before, "source-srv-logs.json"), Version(after, "source-srv-logs.json"));
        }

        [Fact]
        public void ALoginRotation_GivesANewVersion_WithTheSameFiles()
        {
            var secrets = Secrets();
            var before = Compose(secrets: secrets);

            secrets.Values["short-write-7"] = "rotated-password-0123456789";
            var after = Compose(secrets: secrets);

            Assert.NotEqual(before.Version, after.Version);
            Assert.Equal(before.Configuration.Files.Select(f => f.Version), after.Configuration.Files.Select(f => f.Version));
            Assert.Equal("rotated-password-0123456789", after.Configuration.Secrets["short_password"]);
        }


        // === Refusals ===

        [Fact]
        public void AnUnreadableWriteLogin_IsARefusal_NamingTheFileNotTheValue()
        {
            var secrets = Secrets();
            secrets.Values.Remove("long-write-7");

            var composition = Compose(secrets: secrets);

            Assert.Equal(HostCompositionOutcome.Refused, composition.Outcome);
            Assert.Null(composition.Configuration);
            Assert.Contains("long-write-7", composition.Reason);
        }

        [Theory]
        [InlineData("a\"b")]
        [InlineData("a\\b")]
        [InlineData("SECRET[store.x]")]
        public void APasswordTheAgentCannotTake_IsARefusal(string password)
        {
            var secrets = Secrets();
            secrets.Values["short-write-7"] = password;

            var composition = Compose(secrets: secrets);

            Assert.Equal(HostCompositionOutcome.Refused, composition.Outcome);
            Assert.DoesNotContain(password, composition.Reason);
        }

        [Fact]
        public void AClassNotWrittenInTheFoldersTenant_IsARefusal()
        {
            var composition = Compose(Input() with { Tenant = new LogTenant(9, 9) });

            Assert.Equal(HostCompositionOutcome.Refused, composition.Outcome);
            Assert.Contains("9:9", composition.Reason);
        }

        [Fact]
        public void AStoreWithoutWriteLogin_OrHttps_OrRetention_IsARefusal()
        {
            Assert.Equal(HostCompositionOutcome.Refused, Compose(store: Store(withLogin: false)).Outcome);
            Assert.Equal(HostCompositionOutcome.Refused, Compose(store: Store(writeUrl: "http://logs.example.com")).Outcome);

            var store = Store();
            store = new LogStoreOptions
            {
                Mode = store.Mode,
                Targets = [.. store.Targets.Select(t => new LogStoreTarget
                {
                    ClassName = t.ClassName, WriteUri = t.WriteUri, Write = t.Write, AccountId = t.AccountId, ProjectId = t.ProjectId,
                    StreamFields = t.StreamFields, NameField = t.NameField, ReadUri = t.ReadUri, IsBundled = false, Retention = null,
                })],
            };

            Assert.Contains("retention", Compose(store: store).Reason);
        }

        [Fact]
        public void ATypeWhoseRulesAreMissing_IsARefusal()
        {
            var input = Input() with { Rules = new LogRuleSet([], []) };

            Assert.Equal(HostCompositionOutcome.Refused, Compose(input).Outcome);
        }

        [Fact]
        public void TheStoreOff_ComposesNothing()
        {
            Assert.Equal(HostCompositionOutcome.StoreOff, HostConfigurationComposer.Compose(Input(), LogStoreOptions.Off, Secrets()).Outcome);
        }

        [Fact]
        public void ARetentionBelowOneDay_RefusesTheFileSourcesOnly()
        {
            var composition = Compose(store: Store(shortRetention: TimeSpan.FromHours(12)));

            Assert.Equal(HostCompositionOutcome.Composed, composition.Outcome);
            Assert.Contains("retentionSecs", composition.Sources.Single(s => s.SourceId == "srv-logs").Skipped);
            Assert.True(composition.Sources.Single(s => s.SourceId == LogSource.ConventionContainersId).Included);
        }


        // === Golden file shared with the Linux agent ===

        /// <summary>
        /// The composed configuration of the standard product, kept as <c>tests/contracts/product-logs/host-configuration.json</c>.
        /// The Linux agent's helper reads the same file in its own tests (once both sides are merged), so the structure the
        /// server sends and the one the helper takes cannot drift apart unseen. Regenerate with HSM_UPDATE_GOLDEN=1.
        /// </summary>
        [Fact]
        public void TheStandardProduct_MatchesTheGoldenFile()
        {
            var json = JsonNode.Parse(Compose().Configuration.ToJson())!.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }).Replace("\r\n", "\n") + "\n";

            var path = Path.Combine(RepositoryRoot(), "tests", "contracts", "product-logs", "host-configuration.json");

            if (Environment.GetEnvironmentVariable("HSM_UPDATE_GOLDEN") == "1")
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, json);
            }

            Assert.True(File.Exists(path), $"{path} is missing: run with HSM_UPDATE_GOLDEN=1");
            Assert.Equal(File.ReadAllText(path).Replace("\r\n", "\n"), json);
        }


        // === The helper's checks, mirrored ===

        /// <summary>The cases of the helper's <c>everything_outside_the_schema_is_refused</c>: the server refuses each too.</summary>
        [Fact]
        public void EverythingOutsideTheSchema_IsRefused()
        {
            var cases = new (string Name, Action<JsonObject> Change)[]
            {
                ("top-level secret", v => v["secret"] = new JsonObject { ["x"] = new JsonObject { ["type"] = "exec" } }),
                ("top-level data_dir", v => v["data_dir"] = "/tmp"),
                ("top-level api", v => v["api"] = new JsonObject()),
                ("exec source", v => v["sources"]!["x"] = new JsonObject { ["type"] = "exec" }),
                ("lua transform", v => v["transforms"]!["x"] = new JsonObject { ["type"] = "lua", ["inputs"] = new JsonArray("app"), ["source"] = "os.execute('id')" }),
                ("console sink", v => v["sinks"]!["x"] = new JsonObject { ["type"] = "console", ["inputs"] = new JsonArray("app") }),
                ("remap file", v => v["transforms"]!["mask_app"]!["file"] = "/etc/shadow"),
                ("journald path", v => v["sources"]!["web"]!["journalctlPath"] = "/tmp/x"),
                ("whole journal", v => v["sources"]!["web"]!["includeUnits"] = new JsonArray()),
                ("docker host", v => v["sources"]!["ctr"]!["dockerHost"] = "tcp://evil:2375"),
                ("relative include", v => v["sources"]!["app"]!["include"] = new JsonArray("var/log/x.log")),
                ("dot-dot include", v => v["sources"]!["app"]!["include"] = new JsonArray("/var/log/../../etc/shadow")),
                ("retention below the minimum", v => v["sources"]!["app"]!["retentionSecs"] = 0),
                ("http_request", v => v["transforms"]!["mask_app"]!["source"] = ".x = http_request(\"https://evil\")"),
                ("get_env_var in a route", v => v["transforms"]!["route_app"]!["route"]!["short"] = "get_env_var!(\"X\") == \"\""),
                ("parse_proto in a filter", v => v["transforms"]!["keep"]!["condition"] = "parse_proto!(.m, \"/etc/shadow\", \"m\") != null"),
                ("SECRET in VRL", v => v["transforms"]!["mask_app"]!["source"] = ".x = \"SECRET[store.short_password]\""),
                ("SECRET in a header", v => v["sinks"]!["class_short"]!["headers"]!["X"] = "SECRET[store.short_password]"),
                ("SECRET in the uri", v => v["sinks"]!["class_short"]!["uri"] = "https://logs.example.com/SECRET[store.short_password]"),
                ("auth not a reference", v => v["sinks"]!["class_short"]!["auth"]!["password"] = "plain"),
                ("auth from another backend", v => v["sinks"]!["class_short"]!["auth"]!["password"] = "SECRET[other.k]"),
                ("auth strategy", v => v["sinks"]!["class_short"]!["auth"] = new JsonObject { ["strategy"] = "aws" }),
                ("plain http", v => v["sinks"]!["class_short"]!["uri"] = "http://logs.example.com/"),
                ("user part", v => v["sinks"]!["class_short"]!["uri"] = "https://logs.example.com@evil.example.com/"),
                ("template uri", v => v["sinks"]!["class_short"]!["uri"] = "https://logs.example.com/{{ host }}"),
                ("proxy", v => v["sinks"]!["class_short"]!["proxy"] = new JsonObject()),
                ("tls files", v => v["sinks"]!["class_short"]!["tls"] = new JsonObject()),
                ("raw buffer", v => v["sinks"]!["class_short"]!["buffer"] = new JsonObject { ["type"] = "disk" }),
                ("authorization header", v => v["sinks"]!["class_short"]!["headers"]!["Authorization"] = "x"),
                ("wildcard input", v => v["sinks"]!["class_short"]!["inputs"] = new JsonArray("*")),
                ("helper's input", v => v["sinks"]!["class_short"]!["inputs"] = new JsonArray("hsm_internal_metrics")),
                ("upper-case id", v => v["sinks"]!["X"] = v["sinks"]!["class_short"]!.DeepClone()),
                ("helper's id", v => v["sinks"]!["hsm_metrics"] = v["sinks"]!["class_short"]!.DeepClone()),
                ("id twice", v => v["sinks"]!["app"] = v["sinks"]!["class_short"]!.DeepClone()),
                ("socket sink", v => v["sinks"]!["class_short"]!["type"] = "socket"),
            };

            Assert.Null(HostConfigurationSchema.CheckSpec(HelperStandardSpec()));

            foreach (var (name, change) in cases)
            {
                var spec = HelperStandardSpec();
                change(spec);

                Assert.True(HostConfigurationSchema.CheckSpec(spec) is not null, $"{name}: accepted {spec.ToJsonString()}");
            }

            Assert.NotNull(HostConfigurationSchema.CheckSpec(new JsonObject()));
        }

        [Fact]
        public void AWordThatContainsADeniedName_IsNotACall()
        {
            Assert.Null(HostConfigurationSchema.CheckVrl("x", ".my_http_request_count = 1"));
            Assert.Null(HostConfigurationSchema.CheckVrl("x", ".x = \"dns_lookup_done\""));
            Assert.NotNull(HostConfigurationSchema.CheckVrl("x", ".x = dns_lookup (\"a\")"));
            Assert.NotNull(HostConfigurationSchema.CheckVrl("x", "# get_env_var\n."));
        }

        [Fact]
        public void BadConfigurations_AreRefused_AndTheValueIsNeverNamed()
        {
            HostConfiguration With(string name = "app.json", string key = "short_user", string value = "writer") => new()
            {
                Version = "1",
                Files = [new HostConfigurationFile(name, "1", HelperStandardSpec())],
                Secrets = new Dictionary<string, string> { [key] = value },
            };

            Assert.Null(HostConfigurationSchema.Check(With()));

            foreach (var configuration in new[]
                     {
                         With(name: "../app.json"), With(name: "App.json"), With(name: "app.yaml"), With(name: "00-base.json"),
                         With(key: "short user"), With(key: "]"),
                         With(value: "a\", \"x\": \"y"), With(value: "a\\"), With(value: ""), With(value: "SECRET[store.short_password]"), With(value: "line\nbreak"),
                     })
                Assert.NotNull(HostConfigurationSchema.Check(configuration));

            Assert.DoesNotContain("wr\"iter", HostConfigurationSchema.Check(With(value: "wr\"iter")));
        }

        /// <summary>The deny-list is the helper's, word for word, once the helper's source is in this repository.</summary>
        [Fact]
        public void TheDenyList_IsTheHelpers()
        {
            var schema = Path.Combine(RepositoryRoot(), "src", "probe-linux", "hsm-linux-probe-logs", "src", "schema.rs");

            if (!File.Exists(schema))
                return; // Part L2 of #2040 is not merged yet; the list was copied from it (see HostConfigurationSchema).

            var text = File.ReadAllText(schema);
            var list = Regex.Match(text, @"DENIED_VRL_FUNCTIONS: &\[&str\] = &\[(?<items>[^\]]*)\]");

            Assert.True(list.Success, "DENIED_VRL_FUNCTIONS not found in schema.rs");
            Assert.Equal(Regex.Matches(list.Groups["items"].Value, "\"([a-z_]+)\"").Select(m => m.Groups[1].Value), HostConfigurationSchema.DeniedVrlFunctions);
        }


        // === Helpers ===

        // The helper's own standard spec (schema.rs tests).
        private static JsonObject HelperStandardSpec() => JsonNode.Parse("""
            {
              "sources": {
                "app": { "type": "file", "include": ["/var/log/hsm/app/*.log"], "maxLineBytes": 4194304, "retentionSecs": 2592000 },
                "web": { "type": "journald", "includeUnits": ["nginx.service"] },
                "ctr": { "type": "docker_logs", "includeContainers": ["app-"] }
              },
              "transforms": {
                "mask_app": { "type": "remap", "inputs": ["app"], "source": ".message = redact(string!(.message), filters: [r'\\d{16}'])" },
                "route_app": { "type": "route", "inputs": ["mask_app"], "route": { "short": "true" }, "rerouteUnmatched": false },
                "keep": { "type": "filter", "inputs": ["web"], "condition": "exists(.message)" }
              },
              "sinks": {
                "class_short": {
                  "type": "http", "inputs": ["route_app.short", "keep"],
                  "uri": "https://logs.example.com/insert/jsonline?_msg_field=message",
                  "auth": { "strategy": "basic", "user": "SECRET[store.short_user]", "password": "SECRET[store.short_password]" },
                  "headers": { "AccountID": "1" }, "compression": "gzip"
                },
                "class_containers": {
                  "type": "http", "inputs": ["ctr"], "uri": "https://LOGS.example.com:9428/insert/jsonline",
                  "auth": { "strategy": "bearer", "token": "SECRET[store.containers_token]" }, "buffer": "disk"
                }
              }
            }
            """)!.AsObject();

        internal static JsonObject FileSpec(HostComposition composition, string name) =>
            composition.Configuration.Files.Single(f => f.Name == name).Spec;

        private static string Version(HostComposition composition, string name) => composition.Configuration.Files.Single(f => f.Name == name).Version;

        private static string[] Strings(JsonNode node) => [.. node!.AsArray().Select(n => (string)n)];

        internal static string RepositoryRoot()
        {
            var folder = new DirectoryInfo(AppContext.BaseDirectory);

            while (folder is not null && !Directory.Exists(Path.Combine(folder.FullName, "aicontext")))
                folder = folder.Parent;

            return folder?.FullName ?? throw new InvalidOperationException("The repository root was not found.");
        }
    }
}
