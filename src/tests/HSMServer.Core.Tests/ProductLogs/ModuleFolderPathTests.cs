using HSMCommon.Model;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;
using HSMServer.Core.ProductLogs.Vrl;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Xunit;
using LogModel = HSMServer.Core.ProductLogs.ProductLogs;

namespace HSMServer.Core.Tests.ProductLogs
{
    /// <summary>
    /// The module-folder path of product logs (#2118, part 2): the product's module table, the type's tree module -> kind ->
    /// parsing, the folder sources composed from them (marked logFilesOnly), the parsing's VRL in the parse stage, the
    /// checks the agents mirror and the state of a row.
    /// </summary>
    public sealed class ModuleFolderPathTests
    {
        // Vector compiles VRL strictly (a fallible call must be handled); the server checks the deny-list only, so a VRL that
        // does not compile is refused by `vector validate` on the host.
        internal const string ParsingVrl = "parsed = object!(parse_json!(string!(.message)))\n. = merge!(., parsed)\n.parsed_by = \"api-json\"";

        internal static LogProductType TypeWithTree(string vrl = ParsingVrl) => HostConfigurationComposerTests.GatewayType() with
        {
            Modules =
            [
                new LogTypeModule { Name = "Api", Kinds = [new LogTypeKind { Name = "info", Mask = "* Info.log", Parsing = "api-json" }, new LogTypeKind { Name = "errors", Mask = "*.csv" }] },
                new LogTypeModule { Name = "Worker" },
            ],
            Parsings = [new LogParsing { Name = "api-json", StartPattern = @"^\d{4}-", Vrl = vrl }],
        };

        internal static LogModel ProductWith(params (string Module, string Folder)[] rows) => new()
        {
            ProductType = "gateway",
            ModuleFolders = [.. rows.Select(r => new LogModuleFolder { Module = r.Module, Folder = r.Folder, Origin = LogSourceOrigin.Administrator })],
        };

        // The standard product's sources with the module-folder sources the service adds.
        internal static HostLogInput InputWith(LogProductType type, LogModel product)
        {
            var input = HostConfigurationComposerTests.Input(type);

            return input with { Sources = [.. input.Sources, .. ProductLogsService.ModuleSources(product, type).Select(s => new EffectiveLogSource(s, false, false))] };
        }


        // === The sources composed from the table and the tree ===

        [Fact]
        public void ARowOfAModuleWithKinds_IsOneFolderSourcePerKind_AndAModuleWithoutKindsIsNotRead()
        {
            var sources = ProductLogsService.ModuleSources(ProductWith(("Api", "/var/log/billing/api"), ("Worker", "/var/log/billing/worker"), ("Other", "/var/log/other")), TypeWithTree()).ToList();

            Assert.Equal(["module:Api/info", "module:Api/errors"], sources.Select(s => s.Id));
            Assert.All(sources, s => Assert.Equal(("/var/log/billing/api", "Api", LogSourceKind.Folder), (s.Path, s.Module, s.Kind)));
            Assert.Equal(["info", "errors"], sources.Select(s => s.LogKind));
            Assert.Equal(["* Info.log"], sources[0].Include);
            Assert.False(ProductLogsValidator.SourceIdRegex().IsMatch(sources[0].Id));
        }

        [Fact]
        public void WithoutRows_OrWithoutAType_NothingIsAdded() =>
            Assert.Empty(ProductLogsService.ModuleSources(ProductWith(), TypeWithTree()).Concat(ProductLogsService.ModuleSources(ProductWith(("Api", "/var/log/billing/api")), null)));

        [Fact]
        public void ALinuxModuleFolder_IsComposedMarkedLogFilesOnly_WithTheModuleAndKindStamped()
        {
            var composition = HostConfigurationComposerTests.Compose(InputWith(TypeWithTree(), ProductWith(("Api", "/var/log/billing/api"))));

            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);
            Assert.Null(HostConfigurationSchema.Check(composition.Configuration));

            var entry = composition.Sources.Single(s => s.SourceId == "module:Api/info");
            Assert.True(entry.Included, entry.Skipped);

            var spec = HostConfigurationComposerTests.FileSpec(composition, entry.FileName);
            var source = spec["sources"]![entry.ComponentId]!.AsObject();

            Assert.True((bool)source["logFilesOnly"]!);
            Assert.Equal(["/var/log/billing/api/* Info.log"], source["include"]!.AsArray().Select(n => (string)n));

            var stamp = spec["transforms"]!.AsObject().Single().Value!["source"]!.ToString();
            Assert.Contains("\"Api\"", stamp);
            Assert.Contains("\"info\"", stamp);

            // The product's other folder sources are rendered as before, without the mark.
            var other = composition.Sources.Single(s => s.SourceId == "srv-logs");
            Assert.Null(HostConfigurationComposerTests.FileSpec(composition, other.FileName)["sources"]![other.ComponentId]!["logFilesOnly"]);
        }

        [Fact]
        public void AWindowsModuleFolder_IsComposedForWindowsAgents_AndSkippedForLinuxOnes()
        {
            var input = InputWith(TypeWithTree(), ProductWith(("Api", @"D:\Logs\Billing\Api")));
            var windows = HostConfigurationComposerWindowsTests.Compose(input);

            Assert.True(windows.Outcome == HostCompositionOutcome.Composed, windows.Reason);
            Assert.Null(HostConfigurationSchema.Check(windows.Configuration, HostPlatform.Windows));

            var entry = windows.Sources.Single(s => s.SourceId == "module:Api/info");
            var source = HostConfigurationComposerTests.FileSpec(windows, entry.FileName)["sources"]![entry.ComponentId]!.AsObject();

            Assert.True((bool)source["logFilesOnly"]!);
            Assert.Equal(@"D:\Logs\Billing\Api", (string)source["root"]);

            var linux = HostConfigurationComposerTests.Compose(input);
            Assert.NotNull(linux.Sources.Single(s => s.SourceId == "module:Api/info").Skipped);
        }

        // A product without module rows composes exactly as before: the same files with the same versions.
        [Fact]
        public void AProductWithoutModuleRows_ComposesAsBefore_EvenWhenItsTypeHasATree()
        {
            var before = HostConfigurationComposerTests.Compose();
            var after = HostConfigurationComposerTests.Compose(InputWith(TypeWithTree() with { Parsings = [], Modules = [new LogTypeModule { Name = "Api", Kinds = [new LogTypeKind { Name = "info", Mask = "*.log" }] }] }, ProductWith()));

            Assert.Equal(before.Configuration.Files.Select(f => (f.Name, f.Version)), after.Configuration.Files.Select(f => (f.Name, f.Version)));
        }


        // === The parsing's VRL in the parse stage ===

        [Fact]
        public void TheParseStage_RunsTheChosenParsing_OnItsModuleAndKindOnly_AndKeepsAKindItSets()
        {
            var stage = LogVrlGenerator.Parsing(new LogRuleSet([], [TypeWithTree()]), "in");
            var source = string.Join("\n", stage.Components.Select(c => (string)c.Definition["source"]));

            Assert.Contains("== \"Api\" && (string(.kind) ?? \"\") == \"info\" {", source);
            Assert.Contains(ParsingVrl.Split('\n')[0], source);
            Assert.Contains("if is_string(.kind) { %hsm_stamp.kind = .kind }", source);
            Assert.DoesNotContain("\"errors\"", source);
        }

        [Fact]
        public void AParsingWithoutVrl_OrAKindWithoutAParsing_AddsNothing()
        {
            var type = TypeWithTree() with { ParsingRules = [], Parsings = [new LogParsing { Name = "api-json", Vrl = null }] };

            Assert.Empty(LogVrlGenerator.ModuleParsings(type));
            Assert.All(LogVrlGenerator.Parsing(new LogRuleSet([], [type]), "in").Components.Where(c => c.Id.EndsWith("_parse")),
                c => Assert.Equal("", (string)c.Definition["source"]));
        }


        // === The checks ===

        [Theory]
        [InlineData("*.log")]
        [InlineData("* Info.log")]
        [InlineData("Core/*.LOG")]
        [InlineData(@"Core\*.csv")]
        [InlineData("app-?.log")]
        public void ALogFileMask_IsAccepted(string mask) => Assert.Null(HostConfigurationSchema.CheckLogFileMask(mask));

        [Theory]
        [InlineData("*")]
        [InlineData("*.txt")]
        [InlineData("*.log.gz")]
        [InlineData(".log")]
        [InlineData("*.{log,txt}")]
        [InlineData("*[.]log")]
        [InlineData("app.log/*")]
        public void AMaskThatCanNameOtherFiles_IsRefused(string mask) => Assert.NotNull(HostConfigurationSchema.CheckLogFileMask(mask));

        [Fact]
        public void TheHelperChecks_RefuseALogFilesOnlySourceReadingOtherFiles_AndANonBooleanMark()
        {
            var composition = HostConfigurationComposerTests.Compose(InputWith(TypeWithTree(), ProductWith(("Api", "/var/log/billing/api"))));
            var entry = composition.Sources.Single(s => s.SourceId == "module:Api/info");
            var spec = HostConfigurationComposerTests.FileSpec(composition, entry.FileName).DeepClone().AsObject();
            var source = spec["sources"]![entry.ComponentId]!.AsObject();

            source["include"] = new JsonArray("/var/log/billing/api/*.txt");
            Assert.Contains("only files ending with .log or .csv", HostConfigurationSchema.CheckSpec(spec));

            source["include"] = new JsonArray("/var/log/billing/api/*.log");
            source["logFilesOnly"] = "yes";
            Assert.Contains("logFilesOnly is not a boolean", HostConfigurationSchema.CheckSpec(spec));

            source["logFilesOnly"] = false;
            source["include"] = new JsonArray("/var/log/billing/api/*.txt");
            Assert.Null(HostConfigurationSchema.CheckSpec(spec));
        }

        [Fact]
        public void TheModuleTable_IsChecked()
        {
            var errors = new ProductLogsValidator.Errors();

            ProductLogsValidator.NormalizeModuleFolders(
            [
                new LogModuleFolder { Module = "Api", Folder = "/var/log/billing/api" },
                new LogModuleFolder { Module = "Api", Folder = @"D:\Logs\Billing\Api" },
                new LogModuleFolder { Module = "bad name", Folder = "relative/folder" },
                new LogModuleFolder { Module = "Worker", Folder = "/var/log/billing/worker", Origin = LogSourceOrigin.Collector },
            ], errors);

            var keys = errors.ToDictionary().Keys;

            Assert.Equal(["modules[1].module", "modules[2].folder", "modules[2].module", "modules[3].origin"], keys.Order(StringComparer.Ordinal));
        }

        [Fact]
        public void TheTypeTree_IsChecked()
        {
            var errors = new ProductLogsValidator.Errors();

            ProductLogsValidator.CheckTypeModules(
            [
                new LogTypeModule
                {
                    Name = "Api",
                    Kinds =
                    [
                        new LogTypeKind { Name = "info", Mask = "*.txt" },
                        new LogTypeKind { Name = "info", Mask = "*.log", Parsing = "missing" },
                        new LogTypeKind { Name = "audit", Mask = "/abs/*.log" },
                    ],
                },
                new LogTypeModule { Name = "Api" },
            ],
            [
                new LogParsing { Name = "x", Vrl = "http_request(\"https://example.com\")" },
                new LogParsing { Name = "x", StartPattern = "", Vrl = ".a = 1" },
            ], errors);

            var keys = errors.ToDictionary().Keys.Order(StringComparer.Ordinal).ToList();

            Assert.Equal(
            [
                "modules[0].kinds[0].mask", "modules[0].kinds[1].name", "modules[0].kinds[1].parsing", "modules[0].kinds[2].mask", "modules[1].name",
                "parsings[0].vrl", "parsings[1].name", "parsings[1].startPattern",
            ], keys);
            Assert.Contains("http_request", string.Join(" ", errors.ToDictionary()["parsings[0].vrl"]));
        }

        [Fact]
        public void ATreeOfLogFileMasks_IsAccepted()
        {
            var errors = new ProductLogsValidator.Errors();
            var type = TypeWithTree();

            ProductLogsValidator.CheckTypeModules(type.Modules, type.Parsings, errors);

            Assert.False(errors.Any, errors.ToString());
        }


        // === The state of a row ===

        private static HostLogStates States(HostComposition composition, params (string Host, string ComponentId, string State, string Detail)[] reports) =>
            new(Guid.Empty, new Dictionary<HostPlatform, HostComposition> { [HostPlatform.Linux] = composition }, [],
                [.. reports.GroupBy(r => r.Host).Select(g => new HostReportedState(g.Key, "v", true, null, null, SensorStatus.Ok, DateTime.UtcNow,
                    [.. g.Select(r => new HostReportedSource(r.ComponentId, null, r.State, r.Detail, DateTime.UtcNow))]))]);

        [Fact]
        public void TheStateOfARow_FollowsTheKindsAndWhatTheHostsReport()
        {
            var type = TypeWithTree();
            var product = ProductWith(("Api", "/var/log/billing/api"), ("Worker", "/var/log/billing/worker"));
            var composition = HostConfigurationComposerTests.Compose(InputWith(type, product));
            var info = composition.Sources.Single(s => s.SourceId == "module:Api/info").ComponentId;
            var errors = composition.Sources.Single(s => s.SourceId == "module:Api/errors").ComponentId;

            ModuleLogState Api(HostLogStates states) => ModuleLogStates.Of(product, type, states).Single(s => s.Row.Module == "Api").State;

            Assert.Equal(ModuleLogState.NoKinds, ModuleLogStates.Of(product, type, States(composition)).Single(s => s.Row.Module == "Worker").State);
            Assert.Equal(ModuleLogState.NotSent, Api(null));
            Assert.Equal(ModuleLogState.Waiting, Api(States(composition)));
            Assert.Equal(ModuleLogState.Read, Api(States(composition, ("web-1", info, "ok", null), ("web-1", errors, "ok", null))));
            Assert.Equal(ModuleLogState.Problem, Api(States(composition, ("web-1", info, "ok", null), ("web-1", errors, "not applied", "unknown field `logFilesOnly`"))));

            var refused = ModuleLogStates.Of(product, type, States(composition, ("web-1", info, "not applied", "'/var/log/billing/api' is not under readRoots of /etc/hsm/policy.json"),
                ("web-1", errors, "ok", null))).Single(s => s.Row.Module == "Api");

            Assert.Equal(ModuleLogState.NotAllowed, refused.State);
            Assert.Contains("web-1", refused.Detail);
        }
    }
}
