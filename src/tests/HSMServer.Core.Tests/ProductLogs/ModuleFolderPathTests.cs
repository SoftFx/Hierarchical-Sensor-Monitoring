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
    /// parsing, the folder sources composed from them (marked logFilesOnly), each parsing as a program of its own in its kind's file, the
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

            return input with { Sources = [.. input.Sources, .. ProductLogsService.ModuleSources(product, type)] };
        }

        internal static JsonObject Transforms(HostComposition composition, string fileName) =>
            HostConfigurationComposerTests.FileSpec(composition, fileName)["transforms"]!.AsObject();

        internal static IReadOnlyList<string> MaskInputs(HostComposition composition) =>
            [.. Transforms(composition, HostConfigurationComposer.PipelineFile)[$"{HostConfigurationComposer.IdPrefix}mask"]!["inputs"]!.AsArray().Select(n => (string)n)];


        // === The sources composed from the table and the tree ===

        [Fact]
        public void ARowOfAModuleWithKinds_IsOneFolderSourcePerKind_AndAModuleWithoutKindsIsNotRead()
        {
            var sources = ProductLogsService.ModuleSources(ProductWith(("Api", "/var/log/billing/api"), ("Worker", "/var/log/billing/worker"), ("Other", "/var/log/other")), TypeWithTree()).ToList();

            Assert.Equal(["module:Api/info", "module:Api/errors"], sources.Select(s => s.Source.Id));
            Assert.All(sources, s => Assert.Equal(("/var/log/billing/api", "Api", LogSourceKind.Folder), (s.Source.Path, s.Source.Module, s.Source.Kind)));
            Assert.Equal(["info", "errors"], sources.Select(s => s.Source.LogKind));
            Assert.Equal(["* Info.log"], sources[0].Source.Include);
            Assert.Equal(("Api", "info", "api-json"), (sources[0].ModuleFolder.Module, sources[0].ModuleFolder.Kind, sources[0].ModuleFolder.Parsing.Name));
            Assert.Null(sources[1].ModuleFolder.Parsing);
            Assert.False(ProductLogsValidator.SourceIdRegex().IsMatch(sources[0].Source.Id));
        }

        [Fact]
        public void WithoutRows_OrWithoutAType_NothingIsAdded() =>
            Assert.Empty(ProductLogsService.ModuleSources(ProductWith(), TypeWithTree()).Concat(ProductLogsService.ModuleSources(ProductWith(("Api", "/var/log/billing/api")), null)));

        [Fact]
        public void ALinuxModuleFolder_IsMarkedLogFilesOnly_AndItsParsingIsAProgramOfItsOwnInItsFile()
        {
            var composition = HostConfigurationComposerTests.Compose(InputWith(TypeWithTree(), ProductWith(("Api", "/var/log/billing/api"))));

            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);
            Assert.Null(HostConfigurationSchema.Check(composition.Configuration));

            var info = composition.Sources.Single(s => s.SourceId == "module:Api/info");
            var errors = composition.Sources.Single(s => s.SourceId == "module:Api/errors");
            Assert.True(info.Included && info.ModuleFolder, info.Skipped);

            var spec = HostConfigurationComposerTests.FileSpec(composition, info.FileName);
            var source = spec["sources"]![info.ComponentId]!.AsObject();

            Assert.True((bool)source["logFilesOnly"]!);
            Assert.Equal(["/var/log/billing/api/* Info.log"], source["include"]!.AsArray().Select(n => (string)n));

            // The stamp, the product's masking, the parsing and the restamp, in this file; the pipeline reads the restamp.
            var key = info.ComponentId["src-".Length..];
            var transforms = Transforms(composition, info.FileName);
            Assert.Equal([$"p-{key}-mask", $"p-{key}-mask_failed", $"p-{key}-out", $"p-{key}-parse", $"stamp-{key}"], transforms.Select(t => t.Key).Order(StringComparer.Ordinal));
            Assert.Equal([$"p-{key}-mask"], transforms[$"p-{key}-parse"]!["inputs"]!.AsArray().Select(n => (string)n));
            Assert.Equal(ParsingVrl, (string)transforms[$"p-{key}-parse"]!["source"]);
            // Vector's defaults: abort drops the line, a runtime error passes it on as it came in.
            Assert.Null(transforms[$"p-{key}-parse"]!["dropOnAbort"]);
            Assert.Null(transforms[$"p-{key}-parse"]!["dropOnError"]);
            Assert.Equal([$"p-{key}-parse", $"p-{key}-mask_failed"], transforms[$"p-{key}-out"]!["inputs"]!.AsArray().Select(n => (string)n));
            Assert.Equal((string)Transforms(composition, HostConfigurationComposer.PipelineFile)[$"{HostConfigurationComposer.IdPrefix}mask"]!["source"],
                (string)transforms[$"p-{key}-mask"]!["source"]);

            var restamp = (string)transforms[$"p-{key}-out"]!["source"];
            Assert.Contains(".product = \"gateway-eu\"", restamp);
            Assert.Contains(".module = \"Api\"", restamp);
            Assert.Contains("%hsm_stamp = null", restamp);
            Assert.Contains("%hsm_class = null", restamp);

            Assert.Contains($"p-{key}-out", MaskInputs(composition));
            Assert.DoesNotContain($"stamp-{key}", MaskInputs(composition));

            // A kind without a parsing is a plain source: its stamp feeds the pipeline.
            Assert.Single(Transforms(composition, errors.FileName));
            Assert.Contains("stamp-" + errors.ComponentId["src-".Length..], MaskInputs(composition));

            // The pipeline runs no parsing of the tree.
            Assert.DoesNotContain("parsed_by", HostConfigurationComposerTests.FileSpec(composition, HostConfigurationComposer.PipelineFile).ToJsonString());

            // The product's other folder sources are rendered as before, without the mark.
            var other = composition.Sources.Single(s => s.SourceId == "srv-logs");
            Assert.False(other.ModuleFolder);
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
            Assert.Contains($"p-{entry.ComponentId["src-".Length..]}-out", MaskInputs(windows));

            var linux = HostConfigurationComposerTests.Compose(input);
            Assert.NotNull(linux.Sources.Single(s => s.SourceId == "module:Api/info").Skipped);
        }

        // Codex review: a product of the type without module rows must not change with the type's tree.
        [Fact]
        public void AProductWithoutModuleRows_ComposesByteForByteAsBefore_WhateverItsTypesTree()
        {
            var before = HostConfigurationComposerTests.Compose();
            var after = HostConfigurationComposerTests.Compose(InputWith(TypeWithTree(), ProductWith()));
            var broken = HostConfigurationComposerTests.Compose(InputWith(TypeWithTree("if true { .x = 1"), ProductWith()));

            Assert.Equal(before.Configuration.Files.Select(f => (f.Name, f.Version)), after.Configuration.Files.Select(f => (f.Name, f.Version)));
            Assert.Equal(before.Configuration.Files.Select(f => f.Spec.ToJsonString()), after.Configuration.Files.Select(f => f.Spec.ToJsonString()));
            Assert.Equal(before.Configuration.Files.Select(f => (f.Name, f.Version)), broken.Configuration.Files.Select(f => (f.Name, f.Version)));
        }

        // A parsing's change touches the files of the kinds that chose it, nothing else.
        [Fact]
        public void AParsingsChange_ChangesOnlyTheFilesOfItsKinds()
        {
            var product = ProductWith(("Api", "/var/log/billing/api"));
            var before = HostConfigurationComposerTests.Compose(InputWith(TypeWithTree(), product));
            var after = HostConfigurationComposerTests.Compose(InputWith(TypeWithTree(".parsed_by = \"other\""), product));

            var info = before.Sources.Single(s => s.SourceId == "module:Api/info").FileName;
            var changed = before.Configuration.Files.Zip(after.Configuration.Files).Where(p => p.First.Version != p.Second.Version).Select(p => p.First.Name);

            Assert.Equal([info], changed);
        }


        // === Multi-line records (part 3) ===

        // The start pattern of a kind's parsing is the startPattern of its source, for both agents; a kind without a parsing,
        // or whose parsing has no start pattern, is composed as before.
        [Fact]
        public void AParsingsStartPattern_IsTheStartPatternOfItsKindsSource_OnBothPlatforms()
        {
            var linux = HostConfigurationComposerTests.Compose(InputWith(TypeWithTree(), ProductWith(("Api", "/var/log/billing/api"))));
            var windows = HostConfigurationComposerWindowsTests.Compose(InputWith(TypeWithTree(), ProductWith(("Api", @"D:\Logs\Billing\Api"))));

            Assert.Null(HostConfigurationSchema.Check(linux.Configuration));
            Assert.Null(HostConfigurationSchema.Check(windows.Configuration, HostPlatform.Windows));

            foreach (var composition in new[] { linux, windows })
            {
                Assert.Equal(@"^\d{4}-", (string)Source(composition, "module:Api/info")["startPattern"]);
                Assert.Null(Source(composition, "module:Api/errors")["startPattern"]);
            }

            // Only module sources carry one.
            Assert.Equal(1, linux.Configuration.Files.Count(f => f.Spec.ToJsonString().Contains("startPattern")));
        }

        [Fact]
        public void AParsingWithoutAStartPattern_ComposesItsSourceAsBefore_AndOneWithoutVrlStillJoinsLines()
        {
            var product = ProductWith(("Api", "/var/log/billing/api"));
            var with = HostConfigurationComposerTests.Compose(InputWith(TypeWithTree(), product));
            var without = HostConfigurationComposerTests.Compose(InputWith(TypeWithTree() with { Parsings = [new LogParsing { Name = "api-json", Vrl = ParsingVrl }] }, product));

            var source = Source(without, "module:Api/info");
            Assert.Null(source["startPattern"]);

            // The file differs by the field alone.
            var withSpec = Spec(with, "module:Api/info").DeepClone().AsObject();
            withSpec["sources"]![with.Sources.Single(s => s.SourceId == "module:Api/info").ComponentId]!.AsObject().Remove("startPattern");
            Assert.Equal(Spec(without, "module:Api/info").ToJsonString(), withSpec.ToJsonString());

            // The other files do not change with it.
            var changed = with.Configuration.Files.Zip(without.Configuration.Files).Where(p => p.First.Version != p.Second.Version).Select(p => p.First.Name);
            Assert.Equal([with.Sources.Single(s => s.SourceId == "module:Api/info").FileName], changed);

            // A start pattern with no VRL: the lines are joined and kept as text.
            var joinOnly = HostConfigurationComposerTests.Compose(InputWith(TypeWithTree() with { Parsings = [new LogParsing { Name = "api-json", StartPattern = @"^\[" }] }, product));
            Assert.Null(HostConfigurationSchema.Check(joinOnly.Configuration));
            Assert.Equal(@"^\[", (string)Source(joinOnly, "module:Api/info")["startPattern"]);
            Assert.Single(Transforms(joinOnly, joinOnly.Sources.Single(s => s.SourceId == "module:Api/info").FileName));
        }

        [Fact]
        public void TheHelperChecks_RefuseAStartPatternTheAgentsRefuse()
        {
            var composition = HostConfigurationComposerTests.Compose(InputWith(TypeWithTree(), ProductWith(("Api", "/var/log/billing/api"))));
            var windows = HostConfigurationComposerWindowsTests.Compose(InputWith(TypeWithTree(), ProductWith(("Api", @"D:\Logs\Billing\Api"))));

            foreach (var (from, platform) in new[] { (composition, HostPlatform.Linux), (windows, HostPlatform.Windows) })
            {
                var entry = from.Sources.Single(s => s.SourceId == "module:Api/info");
                var spec = HostConfigurationComposerTests.FileSpec(from, entry.FileName).DeepClone().AsObject();
                var source = spec["sources"]![entry.ComponentId]!.AsObject();

                foreach (var (bad, problem) in new (JsonNode Value, string Problem)[]
                {
                    (42, "startPattern is not text"),
                    ("", "startPattern: empty"),
                    (new string('a', HostConfigurationSchema.MaxStartPatternLength + 1), "startPattern: empty or longer"),
                    ("^a\tb", "startPattern: control characters"),
                    ("^SECRET[store.x]", "startPattern: SECRET["),
                })
                {
                    source["startPattern"] = bad;
                    Assert.Contains(problem, HostConfigurationSchema.CheckSpec(spec, platform));
                }

                source["startPattern"] = "^Ошибка";
                Assert.Null(HostConfigurationSchema.CheckSpec(spec, platform));

                // Whether it is a regex is the agent's check (schema.rs a_start_pattern_that_is_not_a_plain_regex_is_refused).
                source["startPattern"] = @"^(\d{4}-";
                Assert.Null(HostConfigurationSchema.CheckSpec(spec, platform));
            }
        }

        private static JsonObject Spec(HostComposition composition, string sourceId) =>
            HostConfigurationComposerTests.FileSpec(composition, composition.Sources.Single(s => s.SourceId == sourceId).FileName);

        private static JsonObject Source(HostComposition composition, string sourceId) =>
            Spec(composition, sourceId)["sources"]![composition.Sources.Single(s => s.SourceId == sourceId).ComponentId]!.AsObject();


        // === Provenance, not the shape of an id (Codex review) ===

        [Fact]
        public void AnAdministratorsSourceWithAModuleLikeId_IsNotAModuleFolderSource()
        {
            // module:manual is a valid id an administrator can write; module:Api/info is not, but a stored row may hold one.
            var own = new List<LogSource>
            {
                new() { Id = "module:manual", Kind = LogSourceKind.Folder, Path = "/var/log/manual", Include = ["*.txt"], Module = "manual", LogKind = "main" },
                new() { Id = "module:Api/info", Kind = LogSourceKind.Folder, Path = "/var/log/stored", Include = ["*.txt"], Module = "Api", LogKind = "info" },
            };
            var type = TypeWithTree();
            var input = HostConfigurationComposerTests.Input(type, own);
            var taken = input.Sources.Select(s => s.Source.Id).ToHashSet(StringComparer.Ordinal);
            input = input with { Sources = [.. input.Sources, .. ProductLogsService.ModuleSources(ProductWith(("Api", "/var/log/billing/api")), type, taken)] };

            Assert.True(ProductLogsValidator.SourceIdRegex().IsMatch("module:manual"));
            Assert.Single(input.Sources, s => s.Source.Id == "module:Api/info");

            var composition = HostConfigurationComposerTests.Compose(input);
            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);

            foreach (var id in new[] { "module:manual", "module:Api/info" })
            {
                var entry = composition.Sources.Single(s => s.SourceId == id);
                var spec = HostConfigurationComposerTests.FileSpec(composition, entry.FileName);

                Assert.False(entry.ModuleFolder);
                Assert.Null(spec["sources"]![entry.ComponentId]!["logFilesOnly"]);
                Assert.Single(spec["transforms"]!.AsObject());
            }

            // The generated kind that kept its id reads; the stored one is not shown as the module's.
            Assert.True(composition.Sources.Single(s => s.SourceId == "module:Api/errors").ModuleFolder);
        }


        // === The program of a parsing ===

        [Fact]
        public void AParsingsProgram_MasksFirst_AndSetsWhoseLineItIsFromValuesItCannotReach()
        {
            var stage = LogVrlGenerator.ModuleParsing(new LogRuleSet([], [TypeWithTree()]), "stamp-x", "p-x-", "gateway-eu", "gateway", "Api", "info", ParsingVrl);

            Assert.Equal(["p-x-mask", "p-x-mask_failed", "p-x-parse", "p-x-out"], stage.Components.Select(c => c.Id));
            Assert.Equal(["stamp-x"], stage.Components[0].Definition["inputs"]!.AsArray().Select(n => (string)n));
            Assert.Equal("p-x-out", stage.OutputId);

            var restamp = (string)stage.Components[3].Definition["source"];
            Assert.Contains(".product_type = \"gateway\"", restamp);
            Assert.Contains("if hsm_kind == \"\" || strlen(hsm_kind) > 64 { .kind = \"info\" } else { .kind = hsm_kind }", restamp);

            // The host is stamped as on every other line.
            var composition = HostConfigurationComposerTests.Compose(InputWith(TypeWithTree(), ProductWith(("Api", "/var/log/billing/api"))));
            var plain = composition.Sources.Single(s => s.SourceId == "srv-logs");
            var stamp = (string)Transforms(composition, plain.FileName)[$"stamp-{plain.ComponentId["src-".Length..]}"]!["source"];
            Assert.Contains(LogVrlGenerator.HostStamp + "\n", stamp);
            Assert.Contains(LogVrlGenerator.HostStamp + "\n", restamp);
        }

        [Fact]
        public void AnAdministratorsIdEqualToAGeneratedKey_DoesNotShareItsComponentsOrFile()
        {
            var type = TypeWithTree();
            var generated = HostConfigurationComposer.KeyOf("module:Api/info", new HashSet<string>(StringComparer.Ordinal));
            Assert.Matches("^module-api-info-[0-9a-f]{8}$", generated);
            Assert.True(ProductLogsValidator.SourceIdRegex().IsMatch(generated));

            // The administrator's source comes first, so it takes the key as its own id.
            var own = new List<LogSource> { new() { Id = generated, Kind = LogSourceKind.Folder, Path = "/var/log/manual", Include = ["*.txt"], Module = "manual", LogKind = "main" } };
            var input = HostConfigurationComposerTests.Input(type, own);
            var taken = input.Sources.Select(s => s.Source.Id).ToHashSet(StringComparer.Ordinal);
            input = input with { Sources = [.. input.Sources, .. ProductLogsService.ModuleSources(ProductWith(("Api", "/var/log/billing/api")), type, taken)] };

            var composition = HostConfigurationComposerTests.Compose(input);
            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);
            Assert.Null(HostConfigurationSchema.Check(composition.Configuration));

            var admin = composition.Sources.Single(s => s.SourceId == generated);
            var module = composition.Sources.Single(s => s.SourceId == "module:Api/info");
            Assert.True(admin.Included && module.Included, admin.Skipped ?? module.Skipped);
            Assert.Equal($"src-{generated}", admin.ComponentId);
            Assert.NotEqual(admin.ComponentId, module.ComponentId);
            Assert.NotEqual(admin.FileName, module.FileName);
            Assert.Equal(composition.Sources.Count(s => s.Included), composition.Sources.Where(s => s.Included).Select(s => s.FileName).Distinct().Count());

            Assert.Null(HostConfigurationComposerTests.FileSpec(composition, admin.FileName)["sources"]![admin.ComponentId]!["logFilesOnly"]);
            Assert.True((bool)HostConfigurationComposerTests.FileSpec(composition, module.FileName)["sources"]![module.ComponentId]!["logFilesOnly"]!);

            // The same input gives the same keys.
            Assert.Equal(module.ComponentId, HostConfigurationComposerTests.Compose(input).Sources.Single(s => s.SourceId == "module:Api/info").ComponentId);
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
        public void TheKindsOfATree_AreCappedInAll_SoAProductGetsAtMostThatManyGeneratedSources()
        {
            static LogTypeModule Module(string name, int kinds) =>
                new() { Name = name, Kinds = [.. Enumerable.Range(0, kinds).Select(k => new LogTypeKind { Name = $"k{k}", Mask = $"k{k}.log" })] };

            var atCap = new ProductLogsValidator.Errors();
            ProductLogsValidator.CheckTypeModules([Module("A", 50), Module("B", 50)], [], atCap);
            Assert.False(atCap.Any, atCap.ToString());

            var overCap = new ProductLogsValidator.Errors();
            ProductLogsValidator.CheckTypeModules([Module("A", 50), Module("B", 50), Module("C", 1)], [], overCap);
            Assert.Equal(["modules"], overCap.ToDictionary().Keys);
            Assert.Contains($"At most {ProductLogsValidator.MaxKinds} kinds", string.Join(" ", overCap.ToDictionary()["modules"]));
        }

        [Fact]
        public void ATreeOfLogFileMasks_IsAccepted()
        {
            var errors = new ProductLogsValidator.Errors();
            var type = TypeWithTree();

            ProductLogsValidator.CheckTypeModules(type.Modules, type.Parsings, errors);

            Assert.False(errors.Any, errors.ToString());
        }


        // === Folders a collector reported (part 4) ===

        private static LogModuleFolder Reported(string module, string folder, string host) =>
            new() { Module = module, Folder = folder, Origin = LogSourceOrigin.Collector, Host = host };

        [Fact]
        public void AReportedFolder_IsReadByItsHostAlone_AndOneForEveryHostNamesNone()
        {
            var type = TypeWithTree() with
            {
                Modules = [TypeWithTree().Modules[0], new LogTypeModule { Name = "Worker", Kinds = [new LogTypeKind { Name = "info", Mask = "*.log" }] }],
            };
            var product = ProductWith() with { ModuleFolders = [Reported("Api", "/var/log/api", "Host-A"), Reported("Worker", "/srv/worker", null)] };

            var sources = ProductLogsService.ModuleSources(product, type).ToList();
            Assert.Equal(["module:Api@host-a/info", "module:Api@host-a/errors", "module:Worker/info"], sources.Select(s => s.Source.Id));
            Assert.Equal(["Host-A", "Host-A", null], sources.Select(s => s.ModuleFolder.Host));
            Assert.All(sources, s => Assert.Equal(LogSourceOrigin.Collector, s.Source.Origin));

            var composition = HostConfigurationComposerTests.Compose(InputWith(type, product));
            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);
            Assert.Null(HostConfigurationSchema.Check(composition.Configuration));

            var hosted = composition.Sources.Single(s => s.SourceId == "module:Api@host-a/info");
            var everywhere = composition.Sources.Single(s => s.SourceId == "module:Worker/info");
            Assert.True(hosted.Included && everywhere.Included, hosted.Skipped ?? everywhere.Skipped);
            Assert.NotEqual(hosted.ComponentId, everywhere.ComponentId);

            var hostedSource = HostConfigurationComposerTests.FileSpec(composition, hosted.FileName)["sources"]![hosted.ComponentId]!.AsObject();
            Assert.Equal("Host-A", (string)hostedSource["host"]);
            Assert.True((bool)hostedSource["logFilesOnly"]!);
            Assert.Equal(["/var/log/api/* Info.log"], hostedSource["include"]!.AsArray().Select(n => (string)n));
            Assert.False(HostConfigurationComposerTests.FileSpec(composition, everywhere.FileName)["sources"]![everywhere.ComponentId]!.AsObject().ContainsKey("host"));

            // A Windows host's folder names its host the same way.
            var windowsProduct = ProductWith() with { ModuleFolders = [Reported("Api", @"D:\Logs\Api", "WIN-01")] };
            var windows = HostConfigurationComposerWindowsTests.Compose(InputWith(type, windowsProduct));
            Assert.True(windows.Outcome == HostCompositionOutcome.Composed, windows.Reason);
            Assert.Null(HostConfigurationSchema.Check(windows.Configuration, HostPlatform.Windows));
            var windowsEntry = windows.Sources.Single(s => s.SourceId == "module:Api@win-01/info");
            Assert.Equal("WIN-01", (string)HostConfigurationComposerTests.FileSpec(windows, windowsEntry.FileName)["sources"]![windowsEntry.ComponentId]!["host"]);
        }

        // A module that reports from named hosts and also without a computer name (the wrapper, or before ComputerName was
        // set) would be read twice on those hosts: the row for every host is set aside, shown as not sent, and not counted.
        [Fact]
        public void AModuleThatReportsPerHost_SetsAsideItsRowForEveryHost()
        {
            var type = TypeWithTree();
            var product = ProductWith() with { ModuleFolders = [Reported("Api", "/srv/api", null), Reported("Api", "/var/log/api", "host-a")] };

            var sources = ProductLogsService.ModuleSources(product, type).ToList();
            Assert.Equal(["module:Api@host-a/info", "module:Api@host-a/errors"], sources.Select(s => s.Source.Id));
            Assert.True(ProductLogsService.IsSetAsideForHosts(product, product.ModuleFolders[0]));
            Assert.False(ProductLogsService.IsSetAsideForHosts(product, product.ModuleFolders[1]));

            var composition = HostConfigurationComposerTests.Compose(InputWith(type, product));
            Assert.DoesNotContain(composition.Sources, s => s.SourceId.StartsWith("module:Api/", StringComparison.Ordinal));

            var states = ModuleLogStates.Of(product, type, States(composition));
            Assert.Equal(ModuleLogState.NotSent, states[0].State);
            Assert.StartsWith("Set aside: this module reports per host", states[0].Detail);
            Assert.Equal(ModuleLogState.Waiting, states[1].State);

            // Alone, the row for every host is read on every host; an administrator's row still wins over both.
            Assert.Equal(["module:Api/info", "module:Api/errors"],
                ProductLogsService.ModuleSources(product with { ModuleFolders = [product.ModuleFolders[0]] }, type).Select(s => s.Source.Id));
            var administered = product with { ModuleFolders = [new LogModuleFolder { Module = "Api", Folder = "/opt/api" }, .. product.ModuleFolders] };
            Assert.Equal([("/opt/api", (string)null), ("/opt/api", null)], ProductLogsService.ModuleSources(administered, type).Select(s => (s.Source.Path, s.ModuleFolder.Host)));
            Assert.All(ModuleLogStates.Of(administered, type, States(composition)).Skip(1), s => Assert.Contains("administrator", s.Detail));
        }

        [Fact]
        public void AnAdministratorsRowOfAModule_WinsOverItsReportedRows_OnEveryHost()
        {
            var type = TypeWithTree();
            var product = ProductWith(("Api", "/opt/api")) with
            {
                ModuleFolders = [new LogModuleFolder { Module = "Api", Folder = "/opt/api" }, Reported("Api", "/var/log/api", "host-a"), Reported("Api", "/srv/api", null), Reported("Worker", "/var/log/worker", "host-a")],
            };

            var sources = ProductLogsService.ModuleSources(product, type).ToList();
            Assert.Equal(["module:Api/info", "module:Api/errors"], sources.Select(s => s.Source.Id));
            Assert.All(sources, s => Assert.Equal(("/opt/api", LogSourceOrigin.Administrator, null), (s.Source.Path, s.Source.Origin, s.ModuleFolder.Host)));

            var composition = HostConfigurationComposerTests.Compose(InputWith(type, product));
            var states = ModuleLogStates.Of(product, type, States(composition));
            Assert.Equal(ModuleLogState.Waiting, states[0].State);
            Assert.All(states.Skip(1).Take(2), s => Assert.Equal(ModuleLogState.NotSent, s.State));
            Assert.All(states.Skip(1).Take(2), s => Assert.Contains("administrator", s.Detail));
            Assert.Equal(ModuleLogState.NoKinds, states[3].State);
        }

        [Fact]
        public void AReportedRowsState_FollowsWhatItsHostReportsForItsOwnSource()
        {
            var type = TypeWithTree();
            var product = ProductWith() with { ModuleFolders = [Reported("Api", "/var/log/api", "host-a")] };
            var composition = HostConfigurationComposerTests.Compose(InputWith(type, product));
            var info = composition.Sources.Single(s => s.SourceId == "module:Api@host-a/info").ComponentId;
            var errors = composition.Sources.Single(s => s.SourceId == "module:Api@host-a/errors").ComponentId;

            var state = ModuleLogStates.Of(product, type, States(composition, ("host-a", info, "ok", null), ("host-a", errors, "ok", null))).Single();
            Assert.Equal(ModuleLogState.Read, state.State);
            Assert.Equal(["module:Api@host-a/info", "module:Api@host-a/errors"], state.Kinds.Select(k => k.SourceId));
            Assert.Equal(ModuleLogState.Waiting, ModuleLogStates.Of(product, type, States(composition)).Single().State);
        }

        // The sources generated and the ones cut come from one enumeration (bot round 2, finding 2): an id a stored source
        // holds already is skipped by both, so the page names exactly what the host configuration left out.
        [Fact]
        public void TheSourcesCutAtTheCap_AreExactlyThoseNotGenerated_WhenAStoredSourceHoldsAGeneratedId()
        {
            var type = TypeWithTree();
            var rows = Enumerable.Range(0, 150).Select(i => Reported("Api", "/var/log/api", $"host-{i:D3}")).ToList();
            var held = new LogSource { Id = LogSource.ModuleSourceId("Api", "info", "host-000"), Kind = LogSourceKind.Folder, Path = "/var/log/api", Include = ["*.log"] };
            var product = ProductWith() with { ModuleFolders = rows, Sources = [held] };

            var all = rows.SelectMany(r => type.Modules.Single(m => m.Name == "Api").Kinds.Select(k => LogSource.ModuleSourceId("Api", k.Name, r.Host))).ToList();
            var generated = ProductLogsService.ModuleSources(product, type).Select(s => s.Source.Id).ToList();
            var cut = ProductLogsService.ModuleSourcesOverCap(product, type);

            Assert.Equal(ProductLogsValidator.MaxKinds, generated.Count);
            Assert.DoesNotContain(held.Id, generated);
            Assert.DoesNotContain(held.Id, cut);
            Assert.Empty(generated.Intersect(cut));
            Assert.Equal(all.Where(id => id != held.Id).OrderBy(id => id, StringComparer.Ordinal), generated.Concat(cut).OrderBy(id => id, StringComparer.Ordinal));
        }

        // The cap check counts the module sources exactly as they are generated (Codex review of part 5c): an id a source of
        // the product or of its type holds is skipped by the composition, so it is not counted either, and a report that
        // brings the generated sources to MaxKinds is taken.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void TheCapCheck_SkipsTheIdsAStoredSourceHolds_AsTheCompositionDoes(bool heldByTheType)
        {
            var type = TypeWithTree();
            var rows = Enumerable.Range(0, ProductLogsValidator.MaxKinds / 2).Select(i => Reported("Api", "/var/log/api", $"host-{i:D3}")).ToList();
            var held = new LogSource { Id = LogSource.ModuleSourceId("Api", "info", "host-000"), Kind = LogSourceKind.Folder, Path = "/var/log/held", Include = ["*.log"] };
            var current = ProductWith() with { ModuleFolders = rows };

            if (heldByTheType)
                type = type with { Sources = [held] };
            else
                current = current with { Sources = [held] };

            var next = current with { ModuleFolders = [.. rows, Reported("Api", "/var/log/api", "host-new")] };

            // Api has two kinds: 51 hosts make 102 ids, one of them held, so 101 module sources, one past the cap.
            Assert.Equal(ProductLogsValidator.MaxKinds - 1, ProductLogsService.ModuleSources(current, type).Count());
            Assert.Contains($"{ProductLogsValidator.MaxKinds + 1} module sources", ProductLogsService.ModuleSourcesProblem(current, type, next, type));

            // At exactly the cap: the row for host-new reads one kind, the other is held by a stored source too.
            var heldToo = new LogSource { Id = LogSource.ModuleSourceId("Api", "errors", "host-new"), Kind = LogSourceKind.Folder, Path = "/var/log/held", Include = ["*.log"] };
            var (atCapCurrent, atCapType) = heldByTheType
                ? (current, type with { Sources = [held, heldToo] })
                : (current with { Sources = [held, heldToo] }, type);
            var atCap = atCapCurrent with { ModuleFolders = next.ModuleFolders };

            Assert.Null(ProductLogsService.ModuleSourcesProblem(atCapCurrent, atCapType, atCap, atCapType));
            Assert.Equal(ProductLogsValidator.MaxKinds, ProductLogsService.ModuleSources(atCap, atCapType).Count());
            Assert.Empty(ProductLogsService.ModuleSourcesOverCap(atCap, atCapType));
        }

        // The writes keep a product at MaxKinds module sources; stored data past it (written before the cap) composes the
        // first MaxKinds in the table's order, and the rest are shown as not sent: the configuration stays one the agents take.
        [Fact]
        public void StoredRowsPastTheCapOfModuleSources_ComposeTheFirstHundred_AndTheRestAreNotSent()
        {
            var type = TypeWithTree();
            var rows = Enumerable.Range(0, 150).Select(i => Reported("Api", "/var/log/api", $"host-{i:D3}")).ToList();
            var product = ProductWith() with { ModuleFolders = rows };

            var sources = ProductLogsService.ModuleSources(product, type).ToList();
            Assert.Equal(ProductLogsValidator.MaxKinds, sources.Count);
            Assert.Equal(Enumerable.Range(0, 50).Select(i => $"host-{i:D3}"), sources.Select(s => s.ModuleFolder.Host).Distinct());

            var composition = HostConfigurationComposerTests.Compose(InputWith(type, product));
            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);
            Assert.Null(HostConfigurationSchema.Check(composition.Configuration));
            Assert.True(composition.Configuration.KnownSources.Count <= HostConfigurationSchema.MaxKnownSources);

            var states = ModuleLogStates.Of(product, type, States(composition));
            Assert.All(states.Take(50), s => Assert.Equal(ModuleLogState.Waiting, s.State));
            Assert.All(states.Skip(50), s => Assert.Equal(ModuleLogState.NotSent, s.State));
            Assert.All(states.Skip(50), s => Assert.Contains($"more than {ProductLogsValidator.MaxKinds} module sources", s.Detail));
        }

        [Theory]
        [InlineData("host-a", true)]
        [InlineData("Host_A.example.com", true)]
        [InlineData("9host", true)]
        [InlineData("", false)]
        [InlineData("-host", false)]
        [InlineData(".host", false)]
        [InlineData("host a", false)]
        [InlineData("h\u00E9", false)]
        [InlineData("host/a", false)]
        public void AHostName_TakesTheAgentsShape(string host, bool valid)
        {
            Assert.Equal(valid, ProductLogsValidator.IsHostName(host));
            Assert.Equal(valid, ProductLogsValidator.CheckReportedModuleFolder(host, "Api", "/var/log/api") is null);
        }

        [Fact]
        public void AHostNameOf253Characters_IsTheLongest()
        {
            Assert.True(ProductLogsValidator.IsHostName(new string('a', 253)));
            Assert.False(ProductLogsValidator.IsHostName(new string('a', 254)));
            Assert.False(ProductLogsValidator.IsHostName(null));
        }

        // The page, REST and MCP answer a reported row with its origin and host, and leave it out of a write that sends it back.
        [Fact]
        public void AReportedRow_IsAnsweredWithItsHost_AndLeftOutOfAWriteThatSendsItBack()
        {
            var dto = HSMServer.Model.ManagementApi.ProductLogs.ProductLogsDtoMapper.ToDto(Reported("Api", "/var/log/api", "host-a"));
            Assert.Equal(("collector", "host-a"), (dto.Origin, dto.Host));

            var admin = HSMServer.Model.ManagementApi.ProductLogs.ProductLogsDtoMapper.ToDto(new LogModuleFolder { Module = "Api", Folder = "/opt/api" });
            Assert.Equal(("administrator", null), (admin.Origin, admin.Host));

            var written = HSMServer.Model.ManagementApi.ProductLogs.ProductLogsDtoMapper.ToModel([dto, admin, dto with { Origin = null, Host = "ignored" }]);
            Assert.Equal([("/opt/api", LogSourceOrigin.Administrator, null), ("/var/log/api", LogSourceOrigin.Administrator, null)],
                written.Select(r => (r.Folder, r.Origin, r.Host)));
        }

        [Fact]
        public void TheHelperChecks_RefuseAHostOfAnotherShape()
        {
            var product = ProductWith() with { ModuleFolders = [Reported("Api", "/var/log/api", "host-a")] };
            var composition = HostConfigurationComposerTests.Compose(InputWith(TypeWithTree(), product));
            var entry = composition.Sources.Single(s => s.SourceId == "module:Api@host-a/info");
            var spec = HostConfigurationComposerTests.FileSpec(composition, entry.FileName).DeepClone().AsObject();
            var source = spec["sources"]![entry.ComponentId]!.AsObject();

            Assert.Null(HostConfigurationSchema.CheckSpec(spec));

            foreach (var bad in new JsonNode[] { JsonValue.Create("-host"), JsonValue.Create(""), JsonValue.Create(1), null })
            {
                source["host"] = bad?.DeepClone();
                Assert.Contains("host is not", HostConfigurationSchema.CheckSpec(spec));
            }
        }

        // === Declared kinds are read (part 5c) ===

        internal const string DeclaredVrl = ".declared_by = \"application\"";

        internal static readonly LogDeclaredKind CountersKind = new() { Name = "counters", Mask = "counters-*.csv", StartPattern = @"^\d{4}-", Vrl = DeclaredVrl };

        internal static readonly LogDeclaredKind EventKind = new() { Name = "event", Mask = "event *.log" };

        internal static LogModuleFolder Declaring(LogModuleFolder row, params LogDeclaredKind[] kinds) => row with { DeclaredKinds = kinds };

        private static JsonObject Source(HostComposition composition, string sourceId, out HostSourceEntry entry)
        {
            var found = composition.Sources.Single(s => s.SourceId == sourceId);
            entry = found;
            return HostConfigurationComposerTests.FileSpec(composition, found.FileName)["sources"]![found.ComponentId]!.AsObject();
        }

        // A reported row's declared kinds are composed exactly as a type's kinds are, the parsing coming from the
        // declaration: the mask under the row's folder, the start pattern as the source's multiline, the VRL as a program of
        // its own in the kind's file; per host for a host's row, for every host for a row without one.
        [Fact]
        public void ADeclaredKind_IsComposedAsATypesKind_WithItsMaskStartPatternAndVrl_PerHostAndForEveryHost()
        {
            var type = TypeWithTree();
            var product = ProductWith() with
            {
                ModuleFolders = [Declaring(Reported("Api", "/var/log/api", "Host-A"), CountersKind, EventKind), Declaring(Reported("Worker", "/srv/worker", null), EventKind)],
            };

            var sources = ProductLogsService.ModuleSources(product, type).ToList();
            Assert.Equal(["module:Api@host-a/info", "module:Api@host-a/errors", "module:Api@host-a/counters", "module:Api@host-a/event", "module:Worker/event"],
                sources.Select(s => s.Source.Id));
            Assert.Equal(["Host-A", "Host-A", "Host-A", "Host-A", null], sources.Select(s => s.ModuleFolder.Host));
            Assert.All(sources, s => Assert.Equal(LogSourceOrigin.Collector, s.Source.Origin));
            Assert.Equal(["counters-*.csv"], sources[2].Source.Include);

            var composition = HostConfigurationComposerTests.Compose(InputWith(type, product));
            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);
            Assert.Null(HostConfigurationSchema.Check(composition.Configuration));

            var counters = Source(composition, "module:Api@host-a/counters", out var countersEntry);
            Assert.True(countersEntry.Included && countersEntry.ModuleFolder, countersEntry.Skipped);
            Assert.Equal(["/var/log/api/counters-*.csv"], counters["include"]!.AsArray().Select(n => (string)n));
            Assert.Equal(@"^\d{4}-", (string)counters["startPattern"]);
            Assert.Equal("Host-A", (string)counters["host"]);
            Assert.True((bool)counters["logFilesOnly"]!);

            var key = countersEntry.ComponentId["src-".Length..];
            Assert.Equal(DeclaredVrl, (string)Transforms(composition, countersEntry.FileName)[$"p-{key}-parse"]!["source"]);
            Assert.Contains(".module = \"Api\"", (string)Transforms(composition, countersEntry.FileName)[$"p-{key}-out"]!["source"]);
            Assert.Contains($"p-{key}-out", MaskInputs(composition));

            // A declared kind without a parsing is a plain source, for every host when its row names none.
            var worker = Source(composition, "module:Worker/event", out var workerEntry);
            Assert.False(worker.ContainsKey("host"));
            Assert.Null(worker["startPattern"]);
            Assert.Equal(["/srv/worker/event *.log"], worker["include"]!.AsArray().Select(n => (string)n));
            Assert.Single(Transforms(composition, workerEntry.FileName));

            // A Windows host's row is composed for Windows agents the same way.
            var windowsProduct = ProductWith() with { ModuleFolders = [Declaring(Reported("Api", @"D:\Logs\Api", "WIN-01"), CountersKind)] };
            var windows = HostConfigurationComposerWindowsTests.Compose(InputWith(type, windowsProduct));
            Assert.True(windows.Outcome == HostCompositionOutcome.Composed, windows.Reason);
            Assert.Null(HostConfigurationSchema.Check(windows.Configuration, HostPlatform.Windows));
            var windowsCounters = Source(windows, "module:Api@win-01/counters", out _);
            Assert.Equal((@"D:\Logs\Api", "WIN-01", @"^\d{4}-"), ((string)windowsCounters["root"], (string)windowsCounters["host"], (string)windowsCounters["startPattern"]));
        }

        // The implicit override: a type's kind with the same module and kind name wins over the declared one, whose mask,
        // start pattern and VRL are not read. The source keeps the one id, so the hosts keep their read positions when a type
        // takes over a kind its module declared.
        [Fact]
        public void ATypesKindOfTheSameName_WinsOverTheDeclaredOne()
        {
            var type = TypeWithTree();
            var declaredInfo = new LogDeclaredKind { Name = "info", Mask = "declared *.log", StartPattern = "^#", Vrl = ".from_declaration = true" };
            var product = ProductWith() with { ModuleFolders = [Declaring(Reported("Api", "/var/log/api", "host-a"), declaredInfo, EventKind)] };

            var sources = ProductLogsService.ModuleSources(product, type).ToList();
            Assert.Equal(["module:Api@host-a/info", "module:Api@host-a/errors", "module:Api@host-a/event"], sources.Select(s => s.Source.Id));
            Assert.Equal(["* Info.log"], sources[0].Source.Include);
            Assert.Equal("api-json", sources[0].ModuleFolder.Parsing.Name);

            var composition = HostConfigurationComposerTests.Compose(InputWith(type, product));
            var all = string.Concat(composition.Configuration.Files.Select(f => f.Spec.ToJsonString()));
            Assert.DoesNotContain("from_declaration", all);
            Assert.DoesNotContain("declared *.log", all);

            // Without the type's kind of that name, the declared one is read under the same id.
            var withoutInfo = type with { Modules = [new LogTypeModule { Name = "Api", Kinds = [type.Modules[0].Kinds[1]] }] };
            var declared = ProductLogsService.ModuleSources(product, withoutInfo).Single(s => s.Source.LogKind == "info");
            Assert.Equal(("module:Api@host-a/info", "declared *.log"), (declared.Source.Id, declared.Source.Include.Single()));
        }

        // Override (part 5d): the kind the page copies into the type's tree (the declared mask, and the start pattern and VRL
        // as a parsing) composes the kind's source as the declaration did: the same id, so the same components (src-<key>,
        // whose read positions the host keeps) and the same file, byte for byte.
        [Fact]
        public void ADeclaredKindCopiedIntoTheType_ComposesTheSameSourceAndFile()
        {
            var type = TypeWithTree();
            var product = ProductWith() with { ModuleFolders = [Declaring(Reported("Api", "/var/log/api", "host-a"), CountersKind, EventKind)] };
            var api = type.Modules[0];
            var overriding = type with
            {
                Modules = [api with { Kinds = [.. api.Kinds, new LogTypeKind { Name = "counters", Mask = CountersKind.Mask, Parsing = "Api-counters" }] }, type.Modules[1]],
                Parsings = [.. type.Parsings, new LogParsing { Name = "Api-counters", StartPattern = CountersKind.StartPattern, Vrl = CountersKind.Vrl }],
            };

            var declared = HostConfigurationComposerTests.Compose(InputWith(type, product));
            var overridden = HostConfigurationComposerTests.Compose(InputWith(overriding, product));
            Assert.True(overridden.Outcome == HostCompositionOutcome.Composed, overridden.Reason);

            var before = declared.Sources.Single(s => s.SourceId == "module:Api@host-a/counters");
            var after = overridden.Sources.Single(s => s.SourceId == "module:Api@host-a/counters");
            Assert.True(after.Included && after.ModuleFolder, after.Skipped);
            Assert.Equal((before.ComponentId, before.FileName), (after.ComponentId, after.FileName));
            Assert.Equal(HostConfigurationComposerTests.FileSpec(declared, before.FileName).ToJsonString(),
                HostConfigurationComposerTests.FileSpec(overridden, after.FileName).ToJsonString());
            Assert.False(ProductLogsService.ModuleSources(product, overriding).Single(s => s.Source.LogKind == "counters").ModuleFolder.Declared);
        }

        // The set-aside rule of part 4 covers a row's declared kinds: a module that reports per host is read through its
        // hosts' rows, with their kinds; the declared kinds of its row for every host are not read.
        [Fact]
        public void TheSetAsideRowForEveryHost_IsNotReadWithItsDeclaredKinds()
        {
            var type = TypeWithTree();
            var product = ProductWith() with
            {
                ModuleFolders = [Declaring(Reported("Api", "/srv/api", null), CountersKind), Declaring(Reported("Api", "/var/log/api", "host-a"), EventKind)],
            };

            Assert.Equal(["module:Api@host-a/info", "module:Api@host-a/errors", "module:Api@host-a/event"],
                ProductLogsService.ModuleSources(product, type).Select(s => s.Source.Id));

            // Alone, the row for every host is read with its kinds on every host.
            Assert.Equal(["module:Api/info", "module:Api/errors", "module:Api/counters"],
                ProductLogsService.ModuleSources(product with { ModuleFolders = [product.ModuleFolders[0]] }, type).Select(s => s.Source.Id));
        }

        // === Declared kinds in a folder an administrator entered (owner decision 2026-12-16: it moves only the place) ===

        private static LogModuleFolder Entered(string module, string folder) => new() { Module = module, Folder = folder };

        // The folder is the administrator's on every host; each host reads the type's kinds there under the ids of an entered
        // folder and the kinds declared from it, under the ids they have in the reported folder: two hosts with different
        // declarations never mix, and nothing is read in the reported folders.
        [Fact]
        public void AnEnteredFolder_IsReadThroughTheTypesKinds_AndOnEachHostThroughThoseItDeclared()
        {
            var type = TypeWithTree();
            var otherCounters = CountersKind with { Mask = "other-*.csv" };
            var product = ProductWith() with
            {
                ModuleFolders =
                [
                    Entered("Api", "/opt/api"), Entered("Worker", "/opt/worker"),
                    Declaring(Reported("Api", "/var/log/api", "Host-A"), CountersKind, EventKind, new LogDeclaredKind { Name = "info", Mask = "declared *.log" }),
                    Declaring(Reported("Api", "/srv/api", "host-b"), otherCounters),
                    Declaring(Reported("Worker", "/var/log/worker", null), EventKind),
                ],
            };

            var sources = ProductLogsService.ModuleSources(product, type).ToList();
            Assert.Equal(
            [
                ("module:Api/info", "/opt/api", null, "* Info.log", false),
                ("module:Api/errors", "/opt/api", null, type.Modules[0].Kinds[1].Mask, false),
                ("module:Api@host-a/counters", "/opt/api", "Host-A", "counters-*.csv", true),
                ("module:Api@host-a/event", "/opt/api", "Host-A", "event *.log", true),
                ("module:Api@host-b/counters", "/opt/api", "host-b", "other-*.csv", true),
                ("module:Worker/event", "/opt/worker", null, "event *.log", true),
            ], sources.Select(s => (s.Source.Id, s.Source.Path, s.ModuleFolder.Host, s.Source.Include.Single(), s.ModuleFolder.Declared)));

            // The type's kinds keep the sources they have without any report, and the declared ones the ids of the reported folder.
            Assert.Equal(ProductLogsService.ModuleSources(ProductWith(("Api", "/opt/api")), type).Select(s => s.Source.Id), sources.Take(2).Select(s => s.Source.Id));
            Assert.Subset(ProductLogsService.ModuleSources(product with { ModuleFolders = [.. product.ModuleFolders.Skip(2)] }, type).Select(s => s.Source.Id).ToHashSet(),
                sources.Where(s => s.ModuleFolder.Declared).Select(s => s.Source.Id).ToHashSet());

            var composition = HostConfigurationComposerTests.Compose(InputWith(type, product));
            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);
            Assert.Null(HostConfigurationSchema.Check(composition.Configuration));
            Assert.DoesNotContain("/var/log/api", string.Concat(composition.Configuration.Files.Select(f => f.Spec.ToJsonString())));

            var counters = Source(composition, "module:Api@host-a/counters", out var entry);
            Assert.True(entry.Included && entry.ModuleFolder, entry.Skipped);
            Assert.Equal(("/opt/api/counters-*.csv", "Host-A", CountersKind.StartPattern),
                ((string)counters["include"]!.AsArray().Single(), (string)counters["host"], (string)counters["startPattern"]));
            Assert.Equal(DeclaredVrl, (string)Transforms(composition, entry.FileName)[$"p-{entry.ComponentId["src-".Length..]}-parse"]!["source"]);
            Assert.False(Source(composition, "module:Worker/event", out _).ContainsKey("host"));
        }

        // The entered folder decides the platform, the reported one does not.
        [Fact]
        public void ADeclaredKind_InAnEnteredWindowsFolder_IsComposedForWindowsAgents()
        {
            var type = TypeWithTree();
            var product = ProductWith() with { ModuleFolders = [Entered("Api", @"D:\Logs\Api"), Declaring(Reported("Api", @"C:\App\Logs", "WIN-01"), CountersKind)] };

            var windows = HostConfigurationComposerWindowsTests.Compose(InputWith(type, product));
            Assert.True(windows.Outcome == HostCompositionOutcome.Composed, windows.Reason);
            var counters = Source(windows, "module:Api@win-01/counters", out _);
            Assert.Equal((@"D:\Logs\Api", "WIN-01"), ((string)counters["root"], (string)counters["host"]));
        }

        // The exceptions are a reported row's: the type's kind of the name wins (the case above), a switched-off kind is not
        // read, a row for every host is set aside by the module's per-host rows, so no host reads a kind twice. A refused
        // row (the conventional folder, stored before the rule) stays read by nobody, as it sets nothing aside.
        [Fact]
        public void InAnEnteredFolder_SwitchedOffSetAsideAndRefusedDeclarations_AreNotRead()
        {
            var type = TypeWithTree();
            var everyHost = Declaring(Reported("Api", "/srv/api", null), CountersKind);
            var perHost = Declaring(Reported("Api", "/var/log/api", "host-a"), CountersKind, EventKind);
            LogModel With(params LogModuleFolder[] rows) => ProductWith() with { ModuleFolders = [Entered("Api", "/opt/api"), .. rows] };
            IEnumerable<string> Declared(LogModel product, LogProductType of) =>
                ProductLogsService.ModuleSources(product, of).Where(s => s.ModuleFolder.Declared).Select(s => s.Source.Id);

            Assert.Equal(["module:Api@host-a/counters", "module:Api@host-a/event"], Declared(With(everyHost, perHost), type));
            Assert.Equal(["module:Api@host-a/event"], Declared(With(everyHost, perHost), SwitchingOff(type, ("Api", "counters"))));
            Assert.Equal(["module:Api/counters"], Declared(With(everyHost), type));
            Assert.Equal(["module:Api/counters"], Declared(With(everyHost, perHost with { Folder = "/var/log/hsm" }), type));
        }

        // The conventional folder is refused to a collector's report, not to an administrator: entered by hand, it is read
        // through the declared kinds as through the type's.
        [Fact]
        public void ADeclaredKind_InAConventionalFolderAnAdministratorEntered_IsRead()
        {
            var product = ProductWith() with { ModuleFolders = [Entered("Api", "/var/log/hsm/api"), Declaring(Reported("Api", "/var/log/api", "host-a"), EventKind)] };

            var composition = HostConfigurationComposerTests.Compose(InputWith(TypeWithTree(), product));

            Source(composition, "module:Api@host-a/event", out var entry);
            Assert.True(entry.Included, entry.Skipped);
        }

        // Under the cap the declared kinds of an entered folder are cut after everything an administrator entered, and the
        // entered row says they are not sent, naming the host.
        [Fact]
        public void DeclaredKindsInAnEnteredFolder_CountTowardTheCap_AndTheOnesCutAreNotSent()
        {
            var type = TypeWithTree();
            var rows = Enumerable.Range(0, 60).Select(i => Declaring(Reported("Api", "/var/log/api", $"host-{i:D2}"), CountersKind, EventKind)).ToList();
            var product = ProductWith() with { ModuleFolders = [Entered("Api", "/opt/api"), .. rows] };

            var sources = ProductLogsService.ModuleSources(product, type).ToList();
            var cut = ProductLogsService.ModuleSourcesOverCap(product, type);
            Assert.Equal(ProductLogsValidator.MaxKinds, sources.Count);
            Assert.Equal(["module:Api/info", "module:Api/errors"], sources.Take(2).Select(s => s.Source.Id));
            Assert.Equal(22, cut.Count);
            Assert.Contains("module:Api@host-49/counters", cut);

            var state = ModuleLogStates.Of(product, type, States(HostConfigurationComposerTests.Compose(InputWith(type, product))))[0];
            Assert.Equal(ModuleLogState.NotSent, state.State);
            Assert.Equal(cut, state.Kinds.Where(k => k.State == ModuleLogState.NotSent).Select(k => k.SourceId).ToHashSet());
            Assert.StartsWith("counters (declared from host-49): not sent, the product has more than", state.Detail);
        }

        // The declared kinds' states are on the entered row, each with the host it was declared from, and its state is the
        // worst of them; the reported rows say their folder is not read.
        [Fact]
        public void TheStateOfAnEnteredFolder_IsTheWorstOfTheTypesKindsAndTheDeclaredOnes()
        {
            var type = TypeWithTree();
            var product = ProductWith() with
            {
                ModuleFolders =
                [
                    Entered("Api", "/opt/api"), Entered("Worker", "/opt/worker"), Entered("Other", "/opt/other"),
                    Declaring(Reported("Api", "/var/log/api", "host-a"), EventKind), Declaring(Reported("Api", "/var/log/api", "host-b"), EventKind),
                    Declaring(Reported("Worker", "/var/log/worker", null), EventKind),
                ],
            };
            var composition = HostConfigurationComposerTests.Compose(InputWith(type, product));
            string Component(string id) => composition.Sources.Single(s => s.SourceId == id).ComponentId;

            var states = ModuleLogStates.Of(product, type, States(composition,
                ("host-a", Component("module:Api/info"), "ok", null), ("host-a", Component("module:Api/errors"), "ok", null),
                ("host-a", Component("module:Api@host-a/event"), "ok", null),
                ("host-b", Component("module:Api@host-b/event"), "not applied", "'/opt/api' is not under readRoots of /etc/hsm/policy.json")));

            Assert.Equal(
            [
                ("info", false, null, ModuleLogState.Read), ("errors", false, null, ModuleLogState.Read),
                ("event", true, "host-a", ModuleLogState.Read), ("event", true, "host-b", ModuleLogState.NotAllowed),
            ], states[0].Kinds.Select(k => (k.Kind, k.Declared, k.DeclaredFrom, k.State)));
            Assert.Equal(ModuleLogState.NotAllowed, states[0].State);
            Assert.Contains("/opt/api", states[0].Detail);

            // A module the type names no kind for is read through what it declared; one that declared nothing is not read.
            Assert.Equal(("event", (string)null, ModuleLogState.Waiting), (states[1].Kinds.Single().Kind, states[1].Kinds.Single().DeclaredFrom, states[1].State));
            Assert.Equal(ModuleLogState.NoKinds, states[2].State);

            Assert.All(states.Skip(3), s => Assert.Equal((ModuleLogState.NotSent, 0), (s.State, s.Kinds.Count)));
            Assert.All(states.Skip(3), s => Assert.StartsWith("An administrator set this module's folder", s.Detail));
        }

        // A product without a type reads its modules' declared kinds: nothing overrides them. A product whose type cannot be
        // read reads nothing of the module path (the composition is refused for its rules anyway).
        [Fact]
        public void DeclaredKinds_OfAProductWithoutAType_AreRead()
        {
            var product = new LogModel { ModuleFolders = [Declaring(Reported("Api", "/var/log/api", "host-a"), CountersKind)] };

            Assert.Equal(["module:Api@host-a/counters"], ProductLogsService.ModuleSources(product, null).Select(s => s.Source.Id));
            Assert.Empty(ProductLogsService.ModuleSources(product with { ProductType = "gone" }, null));

            var input = HostConfigurationComposerTests.UntypedInput();
            var composition = HostConfigurationComposerTests.Compose(input with { Sources = [.. input.Sources, .. ProductLogsService.ModuleSources(product, null)] });
            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);
            Assert.True(composition.Sources.Single(s => s.SourceId == "module:Api@host-a/counters").Included);
        }

        // Declared sources count toward the cap of module sources; past it the composition cuts them in the table's order and
        // the page shows the rows cut as not sent, from the same enumeration.
        [Fact]
        public void DeclaredSources_CountTowardTheCap_AndTheRowsCutAreNotSent()
        {
            var type = TypeWithTree();
            var rows = Enumerable.Range(0, 30).Select(i => Declaring(Reported("Api", "/var/log/api", $"host-{i:D2}"), CountersKind, EventKind)).ToList();
            var product = ProductWith() with { ModuleFolders = rows };

            var sources = ProductLogsService.ModuleSources(product, type).ToList();
            Assert.Equal(ProductLogsValidator.MaxKinds, sources.Count);
            Assert.Equal(Enumerable.Range(0, 25).Select(i => $"host-{i:D2}"), sources.Select(s => s.ModuleFolder.Host).Distinct());
            Assert.Equal(20, ProductLogsService.ModuleSourcesOverCap(product, type).Count);
            Assert.Contains("module:Api@host-25/counters", ProductLogsService.ModuleSourcesOverCap(product, type));

            var composition = HostConfigurationComposerTests.Compose(InputWith(type, product));
            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);

            var states = ModuleLogStates.Of(product, type, States(composition));
            Assert.All(states.Skip(25), s => Assert.Equal(ModuleLogState.NotSent, s.State));
            Assert.All(states.Skip(25), s => Assert.Contains($"more than {ProductLogsValidator.MaxKinds} module sources", s.Detail));
        }

        // The id of a declared source is the module and kind (and the host of a host's row), as a type kind's: the same
        // declaration composes the same files, byte for byte, report after report.
        [Fact]
        public void ADeclaredSourcesId_FollowsItsModuleKindAndHost_AndTheSameDeclarationComposesTheSameFiles()
        {
            var type = TypeWithTree();
            LogModel Product() => ProductWith() with { ModuleFolders = [Declaring(Reported("Api", "/var/log/api", "host-a"), CountersKind, EventKind)] };

            Assert.Equal(LogSource.ModuleSourceId("Api", "counters", "host-a"), ProductLogsService.ModuleSources(Product(), type).Single(s => s.Source.LogKind == "counters").Source.Id);

            var first = HostConfigurationComposerTests.Compose(InputWith(type, Product()));
            var second = HostConfigurationComposerTests.Compose(InputWith(type, Product()));
            Assert.Equal(first.Configuration.Files.Select(f => (f.Name, f.Version)), second.Configuration.Files.Select(f => (f.Name, f.Version)));

            // A kind renamed by its module is another source: its host reads its files from the start, as for a type's kind.
            var renamed = Product() with { ModuleFolders = [Declaring(Reported("Api", "/var/log/api", "host-a"), CountersKind with { Name = "metrics" }, EventKind)] };
            Assert.Contains("module:Api@host-a/metrics", ProductLogsService.ModuleSources(renamed, type).Select(s => s.Source.Id));
        }


        // A declared kind has a state of its own, from what the hosts report for its source; the row's state is the worst of
        // its kinds'. A module the type has no kind for is read through what it declared, so it is no longer "no kinds".
        [Fact]
        public void TheStateOfADeclaredKind_FollowsItsSource_AndTheRowsIsTheWorstOfItsKinds()
        {
            var type = TypeWithTree();
            var product = ProductWith() with
            {
                ModuleFolders =
                [
                    Declaring(Reported("Api", "/var/log/api", "host-a"), CountersKind, new LogDeclaredKind { Name = "info", Mask = "declared *.log" }),
                    Declaring(Reported("Worker", "/var/log/worker", null), EventKind),
                    Reported("Other", "/var/log/other", null),
                ],
            };
            var composition = HostConfigurationComposerTests.Compose(InputWith(type, product));
            string Component(string id) => composition.Sources.Single(s => s.SourceId == id).ComponentId;

            var states = ModuleLogStates.Of(product, type, States(composition,
                ("host-a", Component("module:Api@host-a/info"), "ok", null),
                ("host-a", Component("module:Api@host-a/errors"), "ok", null),
                ("host-a", Component("module:Api@host-a/counters"), "not applied", "'/var/log/api' is not under readRoots of /etc/hsm/policy.json")));

            var api = states[0];
            Assert.Equal([("info", false, ModuleLogState.Read), ("errors", false, ModuleLogState.Read), ("counters", true, ModuleLogState.NotAllowed)],
                api.Kinds.Select(k => (k.Kind, k.Declared, k.State)));
            Assert.Equal(ModuleLogState.NotAllowed, api.State);
            Assert.Contains("counters", api.Kinds[2].Detail);
            Assert.Equal(api.Detail, api.Kinds[2].Detail);

            Assert.Equal(ModuleLogState.Waiting, states[1].State);
            Assert.Equal(("event", true, ModuleLogState.Waiting), (states[1].Kinds.Single().Kind, states[1].Kinds.Single().Declared, states[1].Kinds.Single().State));

            Assert.Equal(ModuleLogState.NoKinds, states[2].State);
            Assert.Contains("declared none", states[2].Detail);

            Assert.True(ProductLogsService.IsDeclaredKindOverridden(type, "Api", "info"));
            Assert.False(ProductLogsService.IsDeclaredKindOverridden(type, "Api", "counters"));
            Assert.False(ProductLogsService.IsDeclaredKindOverridden(null, "Api", "info"));
        }

        // === Declared kinds switched off on the type (part 5e) ===

        internal static LogProductType SwitchingOff(LogProductType type, params (string Module, string Kind)[] kinds) =>
            type with { SwitchedOffKinds = [.. kinds.Select(k => new LogSwitchedOffKind { Module = k.Module, Kind = k.Kind })] };

        // A declared kind the type switched off is composed for no product of the type, on a host's row and on a row for
        // every host alike; the module's other declared kinds and the type's kinds are read as before. A pair for a kind no
        // row declares changes nothing.
        [Fact]
        public void ADeclaredKindSwitchedOffOnTheType_IsNotComposed_PerHostAndForEveryHost()
        {
            var type = TypeWithTree();
            var product = ProductWith() with
            {
                ModuleFolders = [Declaring(Reported("Api", "/var/log/api", "Host-A"), CountersKind, EventKind), Declaring(Reported("Worker", "/srv/worker", null), CountersKind, EventKind)],
            };
            var off = SwitchingOff(type, ("Api", "counters"), ("Worker", "counters"), ("Billing", "audit"));

            Assert.Equal(["module:Api@host-a/info", "module:Api@host-a/errors", "module:Api@host-a/event", "module:Worker/event"],
                ProductLogsService.ModuleSources(product, off).Select(s => s.Source.Id));
            Assert.True(ProductLogsService.IsDeclaredKindSwitchedOff(off, "Api", "counters"));
            Assert.False(ProductLogsService.IsDeclaredKindSwitchedOff(off, "Api", "event"));
            Assert.False(ProductLogsService.IsDeclaredKindSwitchedOff(type, "Api", "counters"));
            Assert.False(ProductLogsService.IsDeclaredKindSwitchedOff(null, "Api", "counters"));

            // Names are compared ordinally: another case is another kind.
            Assert.Contains("module:Api@host-a/counters", ProductLogsService.ModuleSources(product, SwitchingOff(type, ("Api", "Counters"))).Select(s => s.Source.Id));

            var composition = HostConfigurationComposerTests.Compose(InputWith(off, product));
            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);
            var all = string.Concat(composition.Configuration.Files.Select(f => f.Spec.ToJsonString()));
            Assert.DoesNotContain("counters-*.csv", all);
            Assert.DoesNotContain(DeclaredVrl, all);

            // Switched on again: the same sources and files as before it was switched off.
            var before = HostConfigurationComposerTests.Compose(InputWith(type, product));
            var after = HostConfigurationComposerTests.Compose(InputWith(SwitchingOff(type), product));
            Assert.Equal(before.Configuration.Files.Select(f => (f.Name, f.Version)), after.Configuration.Files.Select(f => (f.Name, f.Version)));
        }

        // Switching off never affects a kind of the type's own tree: where the tree has a kind of the module and name, it
        // wins over the declared one anyway, and the pair changes nothing.
        [Fact]
        public void SwitchingOff_NeverAffectsAKindOfTheTypesTree()
        {
            var type = SwitchingOff(TypeWithTree(), ("Api", "info"), ("Api", "errors"));
            var declaredInfo = new LogDeclaredKind { Name = "info", Mask = "declared *.log" };
            var reported = ProductWith() with { ModuleFolders = [Declaring(Reported("Api", "/var/log/api", "host-a"), declaredInfo)] };
            var administrators = ProductWith(("Api", "/opt/api"));

            Assert.Equal(["module:Api@host-a/info", "module:Api@host-a/errors"], ProductLogsService.ModuleSources(reported, type).Select(s => s.Source.Id));
            Assert.Equal("* Info.log", ProductLogsService.ModuleSources(reported, type).First().Source.Include.Single());
            Assert.Equal(["module:Api/info", "module:Api/errors"], ProductLogsService.ModuleSources(administrators, type).Select(s => s.Source.Id));
            Assert.False(ProductLogsService.IsDeclaredKindSwitchedOff(type, "Api", "info"));
            Assert.True(ProductLogsService.IsDeclaredKindOverridden(type, "Api", "info"));
        }

        // The state: a switched-off declared kind is not among the row's kinds (its state is said by the declared kind's
        // mark, "switched off on the type"); a row whose kinds are all switched off is not read, and says so.
        [Fact]
        public void TheStateOfARow_LeavesOutItsSwitchedOffKinds_AndARowWithAllSwitchedOffSaysSo()
        {
            var type = SwitchingOff(TypeWithTree() with { Modules = [] }, ("Api", "counters"), ("Worker", "event"));
            var product = ProductWith() with
            {
                ModuleFolders = [Declaring(Reported("Api", "/var/log/api", "host-a"), CountersKind, EventKind), Declaring(Reported("Worker", "/var/log/worker", null), EventKind)],
            };
            var composition = HostConfigurationComposerTests.Compose(InputWith(type, product));

            var states = ModuleLogStates.Of(product, type, States(composition));

            Assert.Equal(["event"], states[0].Kinds.Select(k => k.Kind));
            Assert.Equal(ModuleLogState.Waiting, states[0].State);
            Assert.Equal(ModuleLogState.NoKinds, states[1].State);
            Assert.Equal("The product type names no kind of this module and switched off the kinds the module declared: it is not read.", states[1].Detail);
        }

        // A reported row that is not read at all (an administrator's row of its module, or set aside for its per-host rows)
        // says so even when the type switched off every kind it declared: whether the row is read comes before its kinds.
        [Fact]
        public void ARowNotRead_SaysWhy_EvenWithAllItsDeclaredKindsSwitchedOff()
        {
            var type = SwitchingOff(TypeWithTree() with { Modules = [] }, ("Worker", "event"));
            var administrators = ProductWith(("Worker", "/opt/worker"));
            var overridden = administrators with { ModuleFolders = [.. administrators.ModuleFolders, Declaring(Reported("Worker", "/var/log/worker", "host-a"), EventKind)] };
            var setAside = ProductWith() with
            {
                ModuleFolders = [Declaring(Reported("Worker", "/srv/worker", null), EventKind), Declaring(Reported("Worker", "/var/log/worker", "host-a"), EventKind)],
            };

            var overriddenStates = ModuleLogStates.Of(overridden, type, States(HostConfigurationComposerTests.Compose(InputWith(type, overridden))));
            Assert.Equal(ModuleLogState.NotSent, overriddenStates[1].State);
            Assert.StartsWith("An administrator set this module's folder", overriddenStates[1].Detail);

            var setAsideStates = ModuleLogStates.Of(setAside, type, States(HostConfigurationComposerTests.Compose(InputWith(type, setAside))));
            Assert.Equal(ModuleLogState.NotSent, setAsideStates[0].State);
            Assert.StartsWith("Set aside: this module reports per host", setAsideStates[0].Detail);
            Assert.Equal(ModuleLogState.NoKinds, setAsideStates[1].State);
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
            // The row tells the host's administrator the one command that allows the folder on that host (#2118 part 7).
            // The command is the line's end, alone: copied as it is, nothing after it becomes an argument.
            Assert.EndsWith("To allow the folder, run this in a shell on web-1: sudo hsm-linux-probe-logs --allow-folder /var/log/billing/api", refused.Detail);
        }

        [Theory]
        [InlineData(HostPlatform.Linux, "/var/log/billing/api", "sudo hsm-linux-probe-logs --allow-folder /var/log/billing/api")]
        [InlineData(HostPlatform.Linux, "/srv/my logs/it's", "sudo hsm-linux-probe-logs --allow-folder '/srv/my logs/it'\\''s'")]
        [InlineData(HostPlatform.Windows, @"D:\Logs\Billing\Api\",
            @"& ""$env:ProgramFiles\HSM Agent\hsm-agent.exe"" --allow-logs-folder 'D:\Logs\Billing\Api'")]
        // PowerShell single quotes: '%' (CMD would expand %NAME% even in double quotes), '$' and spaces stay literal; a quote is doubled.
        [InlineData(HostPlatform.Windows, @"D:\100% Logs\%TEMP%\it's $HOME",
            @"& ""$env:ProgramFiles\HSM Agent\hsm-agent.exe"" --allow-logs-folder 'D:\100% Logs\%TEMP%\it''s $HOME'")]
        // PowerShell reads a curly single quote as a quote too.
        [InlineData(HostPlatform.Windows, "D:\\Logs\\it\u2019s",
            "& \"$env:ProgramFiles\\HSM Agent\\hsm-agent.exe\" --allow-logs-folder 'D:\\Logs\\it\u2019\u2019s'")]
        public void TheAllowFolderCommand_IsTheAgentsOwnForTheFoldersPlatform(HostPlatform platform, string folder, string expected) =>
            Assert.Equal(expected, ModuleLogStates.AllowFolderCommand(platform, folder));
    }
}
