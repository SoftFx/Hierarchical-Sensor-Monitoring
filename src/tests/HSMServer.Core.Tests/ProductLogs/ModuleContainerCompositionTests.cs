using HSMCommon.Model;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using LogModel = HSMServer.Core.ProductLogs.ProductLogs;

namespace HSMServer.Core.Tests.ProductLogs
{
    /// <summary>
    /// The composition of a product's module containers (#2118, server 3.46.19): one <c>docker_logs</c> source per module
    /// of the type with a container category and containers listed on the product, holding every name of the module; its
    /// stamp keeps the exact names exact (Vector includes by prefix); the category's parsing runs on its lines; it is a Linux
    /// source; it counts toward the cap of module sources; and its state on the module table.
    /// </summary>
    public sealed class ModuleContainerCompositionTests
    {
        internal const string ParsingVrl = ModuleFolderPathTests.ParsingVrl;

        // Neutral data: api reads files and its containers (exact names), worker its containers (an exact name and a prefix),
        // jobs its containers by prefix only, db has a container category and no containers listed; audit has no container
        // category and containers listed.
        internal static LogProductType Type() => HostConfigurationComposerTests.GatewayType() with
        {
            Modules =
            [
                new LogTypeModule
                {
                    Name = "api",
                    Kinds =
                    [
                        new LogTypeKind { Name = "info", Mask = "*.log" },
                        new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container, Parsing = "api-json" },
                    ],
                },
                new LogTypeModule { Name = "worker", Kinds = [new LogTypeKind { Name = "main", ReadsFrom = LogKindReadsFrom.Container }] },
                new LogTypeModule { Name = "jobs", Kinds = [new LogTypeKind { Name = "run", ReadsFrom = LogKindReadsFrom.Container, Parsing = "plain" }] },
                new LogTypeModule { Name = "db", Kinds = [new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container }] },
                new LogTypeModule { Name = "audit", Kinds = [new LogTypeKind { Name = "trail", Mask = "*.log" }] },
            ],
            Parsings =
            [
                new LogParsing { Name = "api-json", StartPattern = @"^\d{4}-", Vrl = ParsingVrl },
                new LogParsing { Name = "plain", Vrl = ".parsed_by = \"plain\"" },
            ],
        };

        internal static LogModel Product(params LogModuleContainer[] containers) => new()
        {
            ProductType = "gateway",
            ModuleFolders = [new LogModuleFolder { Module = "api", Folder = "/srv/shop/api/logs", Origin = LogSourceOrigin.Administrator }],
            ModuleContainers = containers.Length > 0 ? containers :
            [
                new LogModuleContainer { Module = "api", Name = "shop-api", EnteredAt = Listed(1) },
                new LogModuleContainer { Module = "worker", Name = "shop-worker-", Prefix = true, EnteredAt = Listed(2) },
                new LogModuleContainer { Module = "worker", Name = "shop-cron", EnteredAt = Listed(3) },
                new LogModuleContainer { Module = "jobs", Name = "shop-job-", Prefix = true, EnteredAt = Listed(4) },
                new LogModuleContainer { Module = "audit", Name = "shop-audit", EnteredAt = Listed(5) },
            ],
        };

        // When the fixture's product listed a name: day n of December 2026, at 10:00 UTC and a fraction of a second.
        internal static DateTime Listed(int day) => new DateTime(2026, 12, day, 10, 0, 0, DateTimeKind.Utc).AddTicks(1234567);

        // The product id of the fixtures (HostConfigurationComposerTests.Input), as the agent takes it.
        private const string ProductId = "2038a1d4-0000-4000-8000-000000002038";

        internal static HostLogInput Input(LogProductType type = null, LogModel product = null) =>
            ModuleFolderPathTests.InputWith(type ?? Type(), product ?? Product());

        private static HostComposition Compose(LogProductType type = null, LogModel product = null, HostPlatform platform = HostPlatform.Linux, HostNaming naming = null) =>
            HostConfigurationComposer.Compose(Input(type, product), HostConfigurationComposerTests.Store(), HostConfigurationComposerTests.Secrets(),
                HostConfigurationComposerTests.VersionKey, platform, naming);

        private static HostSourceEntry Entry(HostComposition composition, string id) => composition.Sources.Single(s => s.SourceId == id);

        private static JsonObject SpecOf(HostComposition composition, string id) =>
            HostConfigurationComposerTests.FileSpec(composition, Entry(composition, id).FileName);

        private static string StampOf(HostComposition composition, string id)
        {
            var entry = Entry(composition, id);

            return (string)SpecOf(composition, id)["transforms"]!["stamp-" + entry.ComponentId["src-".Length..]]!["source"];
        }

        private static string[] Strings(JsonNode node) => [.. node!.AsArray().Select(n => (string)n)];


        // === The sources ===

        [Fact]
        public void OneSourcePerModuleWithACategoryAndContainers_HoldingEveryNameOfTheModule()
        {
            var sources = ProductLogsService.ModuleContainerSources(Product(), Type()).ToList();

            Assert.Equal(["container:api/out", "container:worker/main", "container:jobs/run"], sources.Select(s => s.Source.Id));
            Assert.All(sources, s =>
            {
                Assert.Equal(LogSourceKind.Containers, s.Source.Kind);
                Assert.Equal(LogSourceOrigin.Administrator, s.Source.Origin);
                Assert.False(s.FromProductType);
                Assert.False(s.Implicit);
                Assert.Null(s.ModuleFolder);
                Assert.NotNull(s.ModuleContainer);
            });

            var worker = sources[1];
            Assert.Equal("worker", worker.Source.Module);
            Assert.Equal("main", worker.Source.LogKind);
            Assert.Equal(["shop-cron", "shop-worker-"], worker.Source.IncludeNames);
            Assert.Equal(["shop-cron"], worker.ModuleContainer.ExactNames);
            Assert.Equal(["shop-worker-"], worker.ModuleContainer.Prefixes);

            Assert.Equal("api-json", sources[0].ModuleContainer.Parsing.Name);
            Assert.Null(worker.ModuleContainer.Parsing);
        }

        [Fact]
        public void NoSource_WithoutACategory_WithoutContainers_WithoutAType_OrWithAnUnreadableType()
        {
            Assert.DoesNotContain(ProductLogsService.ModuleContainerSources(Product(), Type()), s => s.Source.Module is "db" or "audit");
            Assert.Empty(ProductLogsService.ModuleContainerSources(Product() with { ModuleContainers = [] }, Type()));
            Assert.Empty(ProductLogsService.ModuleContainerSources(Product() with { ProductType = null }, null));
            Assert.Empty(ProductLogsService.ModuleContainerSources(Product(), null));
        }

        // The sources follow the names, never the order of the product's entries: reordering them changes no file.
        [Fact]
        public void TheProductsOrderOfEntries_ChangesNothing()
        {
            var product = Product();
            var reversed = product with { ModuleContainers = [.. product.ModuleContainers.Reverse()] };

            Assert.Equal(Compose(product: product).Configuration.ToJson(knownSources: true), Compose(product: reversed).Configuration.ToJson(knownSources: true));
        }

        // The containers come after the administrator's module rows and before the rows collectors reported, so the cap of
        // module sources cuts them after the first and before the second; a product without containers enumerates as before.
        [Fact]
        public void ContainerSources_ComeAfterTheAdministratorsRows_AndBeforeTheReportedOnes()
        {
            var product = Product() with
            {
                ModuleFolders =
                [
                    new LogModuleFolder { Module = "api", Folder = "/srv/shop/api/logs", Origin = LogSourceOrigin.Administrator },
                    new LogModuleFolder { Module = "audit", Folder = "/srv/shop/audit", Origin = LogSourceOrigin.Collector, Host = "host-1" },
                ],
            };

            Assert.Equal(["module:api/info", "container:api/out", "container:worker/main", "container:jobs/run", "module:audit@host-1/trail"],
                ProductLogsService.ModuleSources(product, Type()).Select(s => s.Source.Id));

            Assert.Equal(["module:api/info", "module:audit@host-1/trail"],
                ProductLogsService.ModuleSources(product with { ModuleContainers = [] }, Type()).Select(s => s.Source.Id));
        }

        // A container source is a module source: it counts toward MaxKinds, past which the composition cuts and the state says so.
        [Fact]
        public void ContainerSources_CountTowardTheCapOfModuleSources()
        {
            var type = Type() with
            {
                Modules = [.. Enumerable.Range(0, 100).Select(i => new LogTypeModule { Name = $"m{i:D3}", Kinds = [new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container }] })],
                Parsings = [],
            };
            var product = new LogModel
            {
                ProductType = "gateway",
                ModuleContainers = [.. Enumerable.Range(0, 100).Select(i => new LogModuleContainer { Module = $"m{i:D3}", Name = $"shop-m{i:D3}" })],
            };

            Assert.Equal(ProductLogsValidator.MaxKinds, ProductLogsService.ModuleSources(product, type).Count());
            Assert.Empty(ProductLogsService.ModuleSourcesOverCap(product, type));

            var more = product with { ModuleFolders = [new LogModuleFolder { Module = "m000", Folder = "/srv/m000", Origin = LogSourceOrigin.Collector, Host = "host-1" }] };
            var typeWithFile = type with { Modules = [type.Modules[0] with { Kinds = [.. type.Modules[0].Kinds, new LogTypeKind { Name = "file", Mask = "*.log" }] }, .. type.Modules.Skip(1)] };

            Assert.Contains($"{ProductLogsValidator.MaxKinds + 1} module sources", ProductLogsService.ModuleSourcesProblem(product, typeWithFile, more, typeWithFile));

            // An administrator's write counts the containers too: one more module with containers is past the cap.
            var typeWithOneMore = type with { Modules = [.. type.Modules, new LogTypeModule { Name = "m100", Kinds = [new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container }] }] };
            var oneMore = product with { ModuleContainers = [.. product.ModuleContainers, new LogModuleContainer { Module = "m100", Name = "shop-m100" }] };

            Assert.NotNull(ProductLogsService.AdministratorSourcesProblem(product, typeWithOneMore, oneMore, typeWithOneMore));
            Assert.Equal(["container:m100/out"], ProductLogsService.ModuleSourcesOverCap(oneMore, typeWithOneMore));

            var composition = HostConfigurationComposer.Compose(ModuleFolderPathTests.InputWith(typeWithOneMore, oneMore), HostConfigurationComposerTests.Store(),
                HostConfigurationComposerTests.Secrets(), HostConfigurationComposerTests.VersionKey);
            var state = ModuleLogStates.OfContainers(oneMore, typeWithOneMore, States(composition)).Single(s => s.Module == "m100");

            Assert.Equal(ModuleLogState.NotSent, state.State);
            Assert.Contains($"more than {ProductLogsValidator.MaxKinds} module sources", state.Detail);
        }


        // === The composition ===

        [Fact]
        public void AModulesContainers_AreOneDockerLogsSource_WithItsNames_AndTheHelperChecksPass()
        {
            var composition = Compose();

            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);
            Assert.Null(HostConfigurationSchema.Check(composition.Configuration));

            var api = Entry(composition, "container:api/out");
            Assert.Null(api.Skipped);
            Assert.True(api.ModuleContainer);
            Assert.False(api.ModuleFolder);
            Assert.Equal(LogSourceKind.Containers, api.Kind);
            Assert.Matches("^src-container-api-out-[0-9a-f]{8}$", api.ComponentId);
            Assert.Equal($"source-{api.ComponentId["src-".Length..]}.json", api.FileName);

            var source = SpecOf(composition, "container:api/out")["sources"]![api.ComponentId]!.AsObject();

            // What the Linux agent 0.18.18 takes on a docker_logs source (only it gets module container sources): the names,
            // the category's start pattern, and what the product lists for its claims between products.
            Assert.Equal(["type", "includeContainers", "startPattern", "module"], source.Select(p => p.Key));
            Assert.Equal("docker_logs", (string)source["type"]);
            Assert.Equal(["shop-api"], Strings(source["includeContainers"]));
            Assert.Equal(
                $$"""{"product":"{{ProductId}}","containers":[{"name":"shop-api","prefix":false,"enteredAt":"2026-12-01T10:00:00.1234567Z"}]}""",
                source["module"]!.ToJsonString());

            var worker = SpecOf(composition, "container:worker/main")["sources"]![Entry(composition, "container:worker/main").ComponentId]!.AsObject();
            Assert.Equal(["type", "includeContainers", "module"], worker.Select(p => p.Key));
            Assert.Equal(["shop-cron", "shop-worker-"], Strings(worker["includeContainers"]));
            Assert.Equal(
                """[{"name":"shop-cron","prefix":false,"enteredAt":"2026-12-03T10:00:00.1234567Z"},{"name":"shop-worker-","prefix":true,"enteredAt":"2026-12-02T10:00:00.1234567Z"}]""",
                worker["module"]!["containers"]!.ToJsonString());
        }

        // A name listed both ways is a prefix (it covers the exact one), each name once, since the product first listed it
        // that way; a time of unknown kind is taken as UTC.
        [Fact]
        public void TheModulesNames_AreListedOnce_WithWhenTheProductListedThem()
        {
            var product = Product(
                new LogModuleContainer { Module = "worker", Name = "shop-worker-", EnteredAt = Listed(1) },
                new LogModuleContainer { Module = "worker", Name = "shop-worker-", Prefix = true, EnteredAt = Listed(9) },
                new LogModuleContainer { Module = "worker", Name = "shop-worker-", Prefix = true, EnteredAt = Listed(7) },
                new LogModuleContainer { Module = "worker", Name = "shop-cron", EnteredAt = DateTime.SpecifyKind(Listed(2), DateTimeKind.Unspecified) });
            var composition = Compose(product: product);

            Assert.Null(HostConfigurationSchema.Check(composition.Configuration));
            Assert.Equal(
                """[{"name":"shop-cron","prefix":false,"enteredAt":"2026-12-02T10:00:00.1234567Z"},{"name":"shop-worker-","prefix":true,"enteredAt":"2026-12-07T10:00:00.1234567Z"}]""",
                DockerSourceOf(composition, "container:worker/main")["module"]!["containers"]!.ToJsonString());
        }

        // Vector includes a container whose name starts with a filter, so an exact name would read a longer name too: the
        // stamp drops the lines of every container that is not an exact name and does not start with a prefix entry. A module
        // listed by prefix only has no such filter.
        [Fact]
        public void TheStamp_SetsModuleAndCategory_AndKeepsExactNamesExact()
        {
            var composition = Compose();

            var api = StampOf(composition, "container:api/out");
            Assert.Contains(".module = \"api\"", api);
            Assert.Contains(".kind = \"out\"", api);
            Assert.Contains(".product_type = \"gateway\"", api);
            Assert.Contains("hsm_c = replace(string(.container_name) ?? \"\", r'^/', \"\")", api);
            Assert.EndsWith("if !(includes([\"shop-api\"], hsm_c)) { abort }\n", api);

            var worker = StampOf(composition, "container:worker/main");
            Assert.Contains(".module = \"worker\"", worker);
            Assert.Contains(".kind = \"main\"", worker);
            Assert.EndsWith("if !(includes([\"shop-cron\"], hsm_c) || starts_with(hsm_c, \"shop-worker-\")) { abort }\n", worker);

            var jobs = StampOf(composition, "container:jobs/run");
            Assert.Contains(".module = \"jobs\"", jobs);
            Assert.DoesNotContain("hsm_c", jobs);
            Assert.DoesNotContain("abort", jobs);
        }

        // The category's parsing runs on the container's lines as on a module folder's: a program of its own in the source's
        // file, read by the containers' chain; its start pattern joins a record's lines on the source (agent 0.18.18).
        [Fact]
        public void TheCategorysParsing_RunsInTheSourcesFile_AndFeedsTheContainersChain_WithItsStartPattern()
        {
            var composition = Compose();
            var api = Entry(composition, "container:api/out");
            var key = api.ComponentId["src-".Length..];
            var transforms = SpecOf(composition, "container:api/out")["transforms"]!.AsObject();

            Assert.Equal(ParsingVrl, (string)transforms[$"p-{key}-parse"]!["source"]);
            Assert.Equal([$"stamp-{key}"], Strings(transforms[$"p-{key}-mask"]!["inputs"]));
            Assert.Contains(".module = \"api\"", (string)transforms[$"p-{key}-out"]!["source"]);
            Assert.Equal(@"^\d{4}-", (string)DockerSourceOf(composition, "container:api/out")["startPattern"]);
            Assert.Null(DockerSourceOf(composition, "container:jobs/run")["startPattern"]);

            var pipeline = HostConfigurationComposerTests.FileSpec(composition, HostConfigurationComposer.PipelineFile)["transforms"]!.AsObject();
            var containersMask = Strings(pipeline[$"{HostConfigurationComposer.ContainersIdPrefix}mask"]!["inputs"]);
            var filesMask = Strings(pipeline[$"{HostConfigurationComposer.IdPrefix}mask"]!["inputs"]);

            Assert.Contains($"p-{key}-out", containersMask);
            Assert.DoesNotContain($"p-{key}-out", filesMask);
            Assert.Contains($"stamp-{Entry(composition, "container:worker/main").ComponentId["src-".Length..]}", containersMask);

            var jobs = Entry(composition, "container:jobs/run").ComponentId["src-".Length..];
            Assert.Contains($"p-{jobs}-out", containersMask);

            // The containers' lines go to the disk-buffered sinks, never to the files' memory-buffered ones.
            var sinks = HostConfigurationComposerTests.FileSpec(composition, HostConfigurationComposer.PipelineFile)["sinks"]!.AsObject();
            Assert.Equal("disk", (string)sinks[HostConfigurationComposer.SinkId("short", containers: true)]!["buffer"]);
        }

        [Fact]
        public void OnWindows_AContainerSource_IsSkippedWithItsReason()
        {
            var composition = Compose(platform: HostPlatform.Windows);

            foreach (var id in new[] { "container:api/out", "container:worker/main", "container:jobs/run" })
            {
                Assert.Contains("no containers on Windows agents", Entry(composition, id).Skipped);
                Assert.Contains(Entry(composition, id).ComponentId, composition.Configuration?.KnownSources ?? []);
            }
        }

        // An agent of another product gets them too, tagged: they are listed, not added by the server on its own.
        [Fact]
        public void TheAdditionalAnswer_HasThemTagged()
        {
            var input = Input();
            var naming = HostNaming.Additional(input.ProductId);
            var composition = HostConfigurationComposer.Compose(input, HostConfigurationComposerTests.Store(), HostConfigurationComposerTests.Secrets(),
                HostConfigurationComposerTests.VersionKey, HostPlatform.Linux, naming);

            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);
            var api = Entry(composition, "container:api/out");
            Assert.Null(api.Skipped);
            Assert.StartsWith(HostNaming.TagOf(input.ProductId) + "-src-container-api-out-", api.ComponentId);
            Assert.Null(HostConfigurationSchema.Check(composition.Configuration));
        }

        [Fact]
        public void AProductWithoutModuleContainers_ComposesAsBefore()
        {
            var type = Type();
            var withContainers = Compose(type, Product());
            var without = Compose(type, Product() with { ModuleContainers = [] });

            Assert.DoesNotContain(without.Sources, s => s.ModuleContainer);

            // Every file but the pipeline (which gains the containers' chain) is the same, byte for byte.
            foreach (var file in without.Configuration.Files.Where(f => f.Name != HostConfigurationComposer.PipelineFile))
                Assert.Equal(file.Version, withContainers.Configuration.Files.Single(f => f.Name == file.Name).Version);
        }


        // The helper's checks of what a docker_logs source carries for the claims (schema::check_docker_extras), mirrored:
        // the cases of the helper's what_a_module_container_source_carries_is_refused_when_it_is_not_well_formed, and
        // leftOut, which only the helper writes.
        [Fact]
        public void WhatAModuleContainerSourceCarries_IsRefusedWhenItIsNotWellFormed()
        {
            JsonObject Spec()
            {
                var spec = HostConfigurationComposerTests.HelperStandardSpec();
                spec["sources"]!["ctr"] = JsonNode.Parse("""
                    {"type": "docker_logs", "includeContainers": ["app-api", "app-worker-"], "startPattern": "^\\d{4}-",
                     "module": {"product": "0a1b2c3d-0000-4000-8000-000000000001", "containers": [
                        {"name": "app-api", "prefix": false, "enteredAt": "2026-12-01T10:00:00.0000000Z"},
                        {"name": "app-worker-", "prefix": true, "enteredAt": "2026-12-02T10:00:00.0000000Z"}]},
                     "leaveOut": [{"source": "other", "containers": [{"name": "app-api-admin", "prefix": false}]}]}
                    """);
                return spec;
            }

            Assert.Null(HostConfigurationSchema.CheckSpec(Spec()));

            var cases = new (string Name, Action<JsonObject> Change)[]
            {
                ("an upper-case product id", s => s["sources"]!["ctr"]!["module"]!["product"] = "0A1B2C3D-0000-4000-8000-000000000001"),
                ("a time in another form", s => s["sources"]!["ctr"]!["module"]!["containers"]![0]!["enteredAt"] = "2026-12-01T10:00:00Z"),
                ("a name twice", s => s["sources"]!["ctr"]!["module"]!["containers"]![1]!["name"] = "app-api"),
                ("names that are not includeContainers", s => s["sources"]!["ctr"]!["includeContainers"] = new JsonArray("app-")),
                ("no names", s => s["sources"]!["ctr"]!["module"]!["containers"] = new JsonArray()),
                ("an unknown field", s => s["sources"]!["ctr"]!["module"]!["containers"]![0]!["image"] = "x"),
                ("prefix not a boolean", s => s["sources"]!["ctr"]!["module"]!["containers"]![0]!["prefix"] = "yes"),
                ("a name that is not a container's", s => s["sources"]!["ctr"]!["leaveOut"]![0]!["containers"]![0]!["name"] = "a\"b"),
                ("a source id that is not one", s => s["sources"]!["ctr"]!["leaveOut"]![0]!["source"] = "Other"),
                ("a source id with a line feed", s => s["sources"]!["ctr"]!["leaveOut"]![0]!["source"] = "other\n"),
                ("leaving out nothing", s => s["sources"]!["ctr"]!["leaveOut"]![0]!["containers"] = new JsonArray()),
                ("leaving out too many", s => s["sources"]!["ctr"]!["leaveOut"]![0]!["containers"] = new JsonArray(
                    [.. Enumerable.Range(0, HostConfigurationSchema.MaxListedContainers + 1).Select(i => (JsonNode)new JsonObject { ["name"] = $"app-{i:D3}" })])),
                ("a start pattern with a control character", s => s["sources"]!["ctr"]!["startPattern"] = "^a\tb"),
                ("what only the helper writes", s => s["sources"]!["ctr"]!["leftOut"] = new JsonArray()),
                // As the helper's serde refuses them (review of 5f0d60b4f, point 8).
                ("leaving out for its own source", s => s["sources"]!["ctr"]!["leaveOut"]![0]!["source"] = "ctr"),
                ("leaveOut null", s => s["sources"]!["ctr"]!["leaveOut"] = null),
                ("a module container's prefix null", s => s["sources"]!["ctr"]!["module"]!["containers"]![0]!["prefix"] = null),
                ("a left-out container's prefix null", s => s["sources"]!["ctr"]!["leaveOut"]![0]!["containers"]![0]!["prefix"] = null),
                ("module containers null", s => s["sources"]!["ctr"]!["module"]!["containers"] = null),
            };

            foreach (var (name, change) in cases)
            {
                var spec = Spec();
                change(spec);

                Assert.True(HostConfigurationSchema.CheckSpec(spec) is not null, $"{name}: accepted {spec.ToJsonString()}");
            }
        }


        // === A container belongs to one module ===

        // The product's own container sources beside its module containers: the containers convention (named gateway-, as
        // in every fixture) and an administrator's containers source, each with what it includes.
        internal static HostLogInput InputWithOthers(LogModel product, string[] convention, params LogSource[] others)
        {
            var type = Type();
            var input = HostConfigurationComposerTests.Input(type, others);
            var sources = input.Sources.Select(e => e.Source.Id == LogSource.ConventionContainersId
                ? e with { Source = e.Source with { IncludeNames = convention } }
                : e);

            return input with { Sources = [.. sources, .. ProductLogsService.ModuleSources(product, type)] };
        }

        internal static LogSource Containers(string id, string[] include, string[] exclude = null) => new()
        {
            Id = id, Kind = LogSourceKind.Containers, Module = "shop", LogKind = "all", IncludeNames = include, ExcludeNames = exclude,
        };

        internal static HostComposition ComposeWithOthers(LogModel product, string[] convention, params LogSource[] others) =>
            HostConfigurationComposer.Compose(InputWithOthers(product, convention, others), HostConfigurationComposerTests.Store(), HostConfigurationComposerTests.Secrets(),
                HostConfigurationComposerTests.VersionKey);

        private static JsonObject DockerSourceOf(HostComposition composition, string id) =>
            SpecOf(composition, id)["sources"]![Entry(composition, id).ComponentId]!.AsObject();

        // What another source leaves out for the module sources (#2118, agent 0.18.18): per module source, its component id
        // and the names, each exact or a prefix. The agent leaves them out only while that module source is applied on the
        // host, so the server changes neither the source's own excludeContainers nor its stamp.
        private static string LeaveOutOf(HostComposition composition, params (string SourceId, string Names)[] modules) =>
            "[" + string.Join(",", modules.OrderBy(m => Entry(composition, m.SourceId).ComponentId, StringComparer.Ordinal)
                .Select(m => $$"""{"source":"{{Entry(composition, m.SourceId).ComponentId}}","containers":[{{m.Names}}]}""")) + "]";

        // A module's exact name that another source of the product reads by a prefix: the other source leaves out that one
        // container (the agent drops it in the source's stamp) and keeps every longer name.
        [Fact]
        public void AModulesExactName_IsLeftOutOfASourceThatReadsItByPrefix_AndLongerNamesStay()
        {
            var composition = ComposeWithOthers(Product(), ["gateway-"], Containers("shop", ["shop-"]));
            var alone = ComposeWithOthers(Product() with { ModuleContainers = [] }, ["gateway-"], Containers("shop", ["shop-"]));

            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);
            Assert.Null(HostConfigurationSchema.Check(composition.Configuration));

            var shop = DockerSourceOf(composition, "shop");
            Assert.Equal(["shop-"], Strings(shop["includeContainers"]));
            Assert.Null(shop["excludeContainers"]);
            Assert.Equal(StampOf(alone, "shop"), StampOf(composition, "shop"));
            Assert.Equal(LeaveOutOf(composition,
                    ("container:api/out", """{"name":"shop-api","prefix":false}"""),
                    ("container:jobs/run", """{"name":"shop-job-","prefix":true}"""),
                    ("container:worker/main", """{"name":"shop-cron","prefix":false},{"name":"shop-worker-","prefix":true}""")),
                shop["leaveOut"]!.ToJsonString());

            // The modules still read them: their sources are as without the other source.
            var modulesAlone = ComposeWithOthers(Product(), ["gateway-"]);
            foreach (var id in new[] { "container:api/out", "container:worker/main", "container:jobs/run" })
                Assert.Equal(SpecOf(modulesAlone, id).ToJsonString(), SpecOf(composition, id).ToJsonString());
        }

        // A module's prefix entry is left out of a source that reads any of it: by a shorter prefix, by a name the entry
        // begins (a single container), or by the same prefix; the source's own exclusions stay as they are.
        [Theory]
        [InlineData("shop-")]
        [InlineData("shop-job-7")]
        [InlineData("shop-job-")]
        public void AModulesPrefix_IsLeftOutOfASourceThatReadsAnyOfIt(string otherInclude)
        {
            var product = Product(new LogModuleContainer { Module = "jobs", Name = "shop-job-", Prefix = true });
            var composition = ComposeWithOthers(product, ["gateway-"], Containers("shop", [otherInclude], ["shop-old-"]));

            Assert.Null(HostConfigurationSchema.Check(composition.Configuration));

            var shop = DockerSourceOf(composition, "shop");
            Assert.Equal([otherInclude], Strings(shop["includeContainers"]));
            Assert.Equal(["shop-old-"], Strings(shop["excludeContainers"]));
            Assert.Equal(LeaveOutOf(composition, ("container:jobs/run", """{"name":"shop-job-","prefix":true}""")), shop["leaveOut"]!.ToJsonString());
            Assert.DoesNotContain("container_name", StampOf(composition, "shop"));
        }

        // The containers convention with names is one of the product's sources too.
        [Fact]
        public void TheContainersConvention_LeavesOutTheModulesContainers()
        {
            var product = Product(
                new LogModuleContainer { Module = "api", Name = "gateway-api" },
                new LogModuleContainer { Module = "worker", Name = "gateway-worker-", Prefix = true });
            var composition = ComposeWithOthers(product, ["gateway-"]);

            Assert.Null(HostConfigurationSchema.Check(composition.Configuration));

            var convention = DockerSourceOf(composition, LogSource.ConventionContainersId);
            Assert.Equal(["gateway-"], Strings(convention["includeContainers"]));
            Assert.Null(convention["excludeContainers"]);
            Assert.Equal(LeaveOutOf(composition,
                    ("container:api/out", """{"name":"gateway-api","prefix":false}"""),
                    ("container:worker/main", """{"name":"gateway-worker-","prefix":true}""")),
                convention["leaveOut"]!.ToJsonString());
            Assert.Equal(StampOf(ComposeWithOthers(Product() with { ModuleContainers = [] }, ["gateway-"]), LogSource.ConventionContainersId),
                StampOf(composition, LogSource.ConventionContainersId));
        }

        // Nothing is added that the other source does not read: a name outside its prefixes, a name it already leaves out, a
        // prefix entry inside one of its exclusions, a longer name than its one exact-looking prefix does not start with. Its
        // file is then the file it was without module containers.
        [Fact]
        public void ASourceThatReadsNoneOfTheModulesContainers_IsUnchanged()
        {
            var product = Product(
                new LogModuleContainer { Module = "api", Name = "shop-api" },
                new LogModuleContainer { Module = "worker", Name = "shop-old-worker-", Prefix = true },
                new LogModuleContainer { Module = "jobs", Name = "shop-a" });
            var others = new[] { Containers("shop", ["shop-api-", "shop-b"], ["shop-old-"]) };

            var composition = ComposeWithOthers(product, ["gateway-"], others);
            var without = ComposeWithOthers(Product() with { ModuleContainers = [] }, ["gateway-"], others);

            foreach (var id in new[] { "shop", LogSource.ConventionContainersId })
                Assert.Equal(SpecOf(without, id).ToJsonString(), SpecOf(composition, id).ToJsonString());
        }

        // Only what a module's source reads is left out: on Windows no container source is sent, and a module whose type
        // has no container category reads nothing, so the other source keeps reading its containers.
        [Fact]
        public void WhatNoModuleSourceReads_IsNotLeftOut()
        {
            var product = Product(new LogModuleContainer { Module = "audit", Name = "shop-audit" });
            var composition = ComposeWithOthers(product, ["gateway-"], Containers("shop", ["shop-"]));

            Assert.Null(DockerSourceOf(composition, "shop")["excludeContainers"]);
            Assert.Null(DockerSourceOf(composition, "shop")["leaveOut"]);
            Assert.DoesNotContain("container_name", StampOf(composition, "shop"));
        }


        // === Golden file shared with the Linux agent ===

        /// <summary>
        /// The composed configuration of a product with module containers, kept as
        /// <c>tests/contracts/product-logs/host-configuration.module-containers.json</c>: the Linux agent's contract test takes
        /// it through the helper's schema, policy, claims and pruning, so agent 0.18.18 is shown to take the container sources
        /// this server composes (module, startPattern) and what another source leaves out for them (leaveOut, here the
        /// administrator's source <c>shop</c>). Regenerate with HSM_UPDATE_GOLDEN=1.
        /// </summary>
        [Fact]
        public void AProductWithModuleContainers_MatchesTheGoldenFile()
        {
            // The standard product's sources (its Windows ones known, not run), the administrator's source shop, the modules'.
            var input = Input();
            input = input with { Sources = [.. input.Sources.Take(2), new EffectiveLogSource(Containers("shop", ["shop-"]), false, false), .. input.Sources.Skip(2)] };
            var composition = HostConfigurationComposer.Compose(input, HostConfigurationComposerTests.Store(), HostConfigurationComposerTests.Secrets(),
                HostConfigurationComposerTests.VersionKey);

            var json = JsonNode.Parse(composition.Configuration.ToJson(knownSources: true))!.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }).Replace("\r\n", "\n") + "\n";

            var path = Path.Combine(HostConfigurationComposerTests.RepositoryRoot(), "tests", "contracts", "product-logs", "host-configuration.module-containers.json");

            if (Environment.GetEnvironmentVariable("HSM_UPDATE_GOLDEN") == "1")
                File.WriteAllText(path, json);

            Assert.True(File.Exists(path), $"{path} is missing: run with HSM_UPDATE_GOLDEN=1");
            Assert.Equal(File.ReadAllText(path).Replace("\r\n", "\n"), json);
        }


        // === The state of a module that reads containers ===

        private static HostLogStates States(HostComposition linux, HostComposition windows = null, params (string Host, string ComponentId, string State, string Detail, HostPlatform? Platform)[] reports)
        {
            var compositions = new Dictionary<HostPlatform, HostComposition> { [HostPlatform.Linux] = linux };

            if (windows is not null)
                compositions[HostPlatform.Windows] = windows;

            return new(Guid.Empty, compositions, [],
                [.. reports.GroupBy(r => r.Host).Select(g => new HostReportedState(g.Key, "v", true, null, null, SensorStatus.Ok, DateTime.UtcNow,
                    [.. g.Where(r => r.ComponentId is not null).Select(r => new HostReportedSource(r.ComponentId, null, r.State, r.Detail, DateTime.UtcNow))], g.First().Platform))]);
        }

        [Fact]
        public void TheStateOfAModulesContainers_FollowsTheCategoryTheContainersAndWhatTheHostsReport()
        {
            var type = Type();
            var product = Product();
            var composition = Compose(type, product);
            var api = Entry(composition, "container:api/out").ComponentId;
            var worker = Entry(composition, "container:worker/main").ComponentId;

            var states = ModuleLogStates.OfContainers(product, type, States(composition, null,
                ("host-1", api, "ok", null, HostPlatform.Linux),
                ("host-1", worker, "problem", "read by product Other: it listed 'shop-cron' first", HostPlatform.Linux)));

            // The type's modules with a container category first, then the product's modules without one.
            Assert.Equal(["api", "worker", "jobs", "db", "audit"], states.Select(s => s.Module));

            var apiState = states[0];
            Assert.Equal(ModuleLogState.Read, apiState.State);
            Assert.Equal(["shop-api"], apiState.Containers.Select(c => c.Name));
            var apiKind = Assert.Single(apiState.Kinds);
            Assert.Equal("out", apiKind.Kind);
            Assert.Equal("container:api/out", apiKind.SourceId);
            Assert.Equal(api, apiKind.ComponentId);
            Assert.Equal("host-1", Assert.Single(apiKind.Hosts).Host);

            Assert.Equal(ModuleLogState.Problem, states[1].State);
            Assert.Contains("read by product Other", states[1].Detail);

            Assert.Equal(ModuleLogState.Waiting, states[2].State);
            Assert.Contains("no host reports it yet", states[2].Detail);

            Assert.Equal(ModuleLogState.NotSent, states[3].State);
            Assert.StartsWith("No containers are listed for this module", states[3].Detail);
            Assert.Empty(states[3].Containers);
            Assert.Equal("out", Assert.Single(states[3].Kinds).Kind);

            Assert.Equal(ModuleLogState.NotSent, states[4].State);
            Assert.Equal("Not sent: the product type has no container category for this module.", states[4].Detail);
            Assert.Empty(states[4].Kinds);
        }

        [Fact]
        public void TheStateOfAModulesContainers_WithoutATypeOrWithOnlyWindowsHosts_IsNotSent()
        {
            var untyped = Product() with { ProductType = null };
            var none = ModuleLogStates.OfContainers(untyped, null, null);

            Assert.All(none, s => Assert.Equal(ModuleLogState.NotSent, s.State));
            Assert.StartsWith("The product has no type", none[0].Detail);

            var type = Type();
            var product = Product();
            var windowsOnly = ModuleLogStates.OfContainers(product, type, States(Compose(type, product), Compose(type, product, HostPlatform.Windows),
                ("win-1", null, null, null, HostPlatform.Windows)));

            Assert.Equal(ModuleLogState.NotSent, windowsOnly[0].State);
            Assert.Equal(ModuleLogStates.NoContainersOnWindows, windowsOnly[0].Detail);

            // A Linux host beside it: waiting for it, not "not sent".
            var mixed = ModuleLogStates.OfContainers(product, type, States(Compose(type, product), null,
                ("win-1", null, null, null, HostPlatform.Windows), ("host-1", null, null, null, HostPlatform.Linux)));

            Assert.Equal(ModuleLogState.Waiting, mixed[0].State);
        }

        // A container source past the store's reach: the composition's reason, as for a module folder.
        [Fact]
        public void TheStateOfAModulesContainers_WithoutAComposition_SaysWhy()
        {
            var type = Type();
            var refused = HostComposition.Refuse("The log store has no storage class.");
            var states = ModuleLogStates.OfContainers(Product(), type, States(refused));

            Assert.Equal(ModuleLogState.NotSent, states[0].State);
            Assert.Equal("The log store has no storage class.", states[0].Detail);
        }

        // === Findings of the review (#2118, server 3.46.19) ===

        // Hosts with the configuration's version given, for the gate's states.
        private static HostLogStates StatesOf(HostComposition linux, params (string Host, string Version, HostPlatform? Platform)[] hosts) =>
            new(Guid.Empty, new Dictionary<HostPlatform, HostComposition> { [HostPlatform.Linux] = linux }, [],
                [.. hosts.Select(h => new HostReportedState(h.Host, h.Version, true, null, null, SensorStatus.Ok, DateTime.UtcNow, [], h.Platform))]);

        // The composition of the agents before 0.18.18 with the one of newer agents beside it, as the service makes them.
        private static HostComposition Gated(LogProductType type, LogModel product) =>
            Compose(type, product with { ModuleContainers = [] }) with { ModuleContainers = Compose(type, product) };

        // The gate: a host that applied the configuration without the module's containers runs an older agent (a problem
        // naming the version it needs); without any host on either, the containers are sent to newer agents only (not sent);
        // a host on the newer configuration that has not reported the source yet is waited for.
        [Fact]
        public void TheGate_AnOlderAgentIsAProblem_NoHostIsNotSent_ANewerOneIsWaitedFor()
        {
            var type = Type();
            var product = Product();
            var gated = Gated(type, product);

            var older = ModuleLogStates.OfContainers(product, type, StatesOf(gated, ("host-1", gated.Configuration.Version, HostPlatform.Linux)));
            Assert.Equal(ModuleLogState.Problem, older[0].State);
            Assert.Equal($"host-1: out: {ModuleLogStates.NeedsAgent}", older[0].Detail);
            Assert.Contains("0.18.18", older[0].Detail);
            Assert.Equal("needs agent", Assert.Single(older[0].Kinds[0].Hosts).State);
            Assert.Equal(gated.ModuleContainers.Sources.Single(s => s.SourceId == "container:api/out").ComponentId, older[0].Kinds[0].ComponentId);

            var none = ModuleLogStates.OfContainers(product, type, StatesOf(gated));
            Assert.Equal(ModuleLogState.NotSent, none[0].State);
            Assert.Equal($"out: {ModuleLogStates.SentToNewerAgentsOnly}", none[0].Detail);

            var newer = ModuleLogStates.OfContainers(product, type, StatesOf(gated, ("host-1", gated.ModuleContainers.Configuration.Version, HostPlatform.Linux)));
            Assert.Equal(ModuleLogState.Waiting, newer[0].State);
        }

        // An agent of another product that runs this product's configuration with module containers (agent 0.18.18) posts
        // this source's state in its own product's tree: read, or a problem with the reason when another product that listed
        // the container first reads it; not reported yet: waited for, whatever it says of the whole configuration. An older
        // agent posts none: whether it reads the containers is not known, and (finding 5 of the review of server 3.46.19) its
        // refusal of a folder says nothing of them.
        [Fact]
        public void AnAgentOfAnotherProduct_SaysPerSourceWhetherItReadsTheContainers()
        {
            var type = Type();
            var product = Product();
            var composition = Gated(type, product);

            ProductLogHost Shared(ProductLogHostState state, IReadOnlyList<HostReportedSource> sources, params string[] refused) =>
                new("host-2", state, "text of the host", DateTime.UtcNow, false, HostPlatform.Linux, true, refused, sources);

            HostReportedSource Said(string sourceId, string state, string detail = null) =>
                new("p2038a1d4-src-container-x", sourceId, state, detail, DateTime.UtcNow);

            var read = ModuleLogStates.OfContainers(product, type, States(composition), [Shared(ProductLogHostState.Applied, [Said("container:api/out", "ok")])]);
            Assert.Equal(ModuleLogState.Read, read[0].State);
            Assert.Equal(("host-2", "ok"), (read[0].Kinds[0].Hosts.Single().Host, read[0].Kinds[0].Hosts.Single().State));

            const string lost = "read by product Shop, which listed it first: container 'shop-api' is read there, not by this source";
            var other = ModuleLogStates.OfContainers(product, type, States(composition), [Shared(ProductLogHostState.Applied, [Said("container:api/out", "error", lost)])]);
            Assert.Equal(ModuleLogState.Problem, other[0].State);
            Assert.Equal($"host-2: out: error ({lost})", other[0].Detail);

            var notYet = ModuleLogStates.OfContainers(product, type, States(composition), [Shared(ProductLogHostState.Applied, [Said("container:worker/main", "ok")])]);
            Assert.Equal(ModuleLogState.Waiting, notYet[0].State);
            Assert.Contains(ModuleLogStates.SharedHostNotReported, notYet[0].Detail);
            Assert.Equal(ModuleLogState.Read, notYet[1].State);

            var older = ModuleLogStates.OfContainers(product, type, States(composition), [Shared(ProductLogHostState.Applied, null)]);
            Assert.Equal(ModuleLogState.Waiting, older[0].State);
            Assert.Contains(ModuleLogStates.SharedHostNotKnown, older[0].Detail);
            Assert.Equal("not known", Assert.Single(older[0].Kinds[0].Hosts).State);

            var none = ModuleLogStates.OfContainers(product, type, States(composition), [Shared(ProductLogHostState.Refused, [])]);
            Assert.Equal((ModuleLogState.Waiting, $"host-2: out: {ModuleLogStates.SharedHostNotReported}"), (none[0].State, none[0].Detail));

            var folderRefused = ModuleLogStates.OfContainers(product, type, States(composition), [Shared(ProductLogHostState.Refused, null, "/srv/shop/api/logs")]);
            Assert.Equal(ModuleLogState.Waiting, folderRefused[0].State);

            var refused = ModuleLogStates.OfContainers(product, type, States(composition), [Shared(ProductLogHostState.Refused, null)]);
            Assert.Equal(ModuleLogState.Problem, refused[0].State);

            // Not applied yet by the agent of another product: waited for, not "not sent".
            var waiting = ModuleLogStates.OfContainers(product, type, States(composition), [Shared(ProductLogHostState.Waiting, null)]);
            Assert.Equal(ModuleLogState.Waiting, waiting[0].State);
        }

        // #2118, agent 0.18.18: containers two sources read ("read twice", rather than read by nobody) are a problem that says
        // which other product or why, on an own host and on another product's; never "read" and never "waiting".
        [Fact]
        public void ContainersReadTwice_AreAProblemThatNamesTheOtherProduct()
        {
            var type = Type();
            var product = Product();
            var composition = Gated(type, product);
            var api = Entry(composition.ModuleContainers, "container:api/out").ComponentId;
            const string twice = "container 'shop-api' is read here and by product Shop too";

            var own = ModuleLogStates.OfContainers(product, type, States(composition, null, ("host-1", api, "read twice", twice, HostPlatform.Linux)))[0];
            Assert.Equal((ModuleLogState.Problem, $"host-1: out: read twice ({twice})"), (own.State, own.Detail));
            Assert.Equal(("host-1", "read twice", twice), own.Kinds[0].Hosts.Single() is var host ? (host.Host, host.State, host.Detail) : default);

            var shared = OnASharedHost(type, product, composition, "read twice", twice);
            Assert.Equal((ModuleLogState.Problem, $"host-2: out: read twice ({twice})"), (shared.State, shared.Detail));
        }

        private static ModuleContainersState OnASharedHost(LogProductType type, LogModel product, HostComposition composition, string state, string detail, bool isCurrent = true) =>
            ModuleLogStates.OfContainers(product, type, States(composition),
            [
                new("host-2", ProductLogHostState.Refused, "text of the host", DateTime.UtcNow, false, HostPlatform.Linux, true, [],
                    [new("p2038a1d4-src-container-x", "container:api/out", state, detail, DateTime.UtcNow, isCurrent)]),
            ])[0];

        // The agent of another product (agent 0.18.18) says of a source what may name that product's files, folders and
        // components: only the claims' own words, its first line, are shown, else the state and a fixed sentence.
        [Theory]
        [InlineData("not applied", "x.json 1: component p0000000a-src-other: /srv/other", "not applied (the agent's log on that host says why)")]
        [InlineData("error", "container 'other-db': not read: read twice: no", "error (the agent's log on that host says why)")]
        [InlineData("error", null, "error (the agent's log on that host says why)")]
        [InlineData("not applied", "read twice: container 'shop-api' is read here and by product Shop too;\nx.json 1: /srv/other",
            "not applied (read twice: container 'shop-api' is read here and by product Shop too; the agent's log on that host says why)")]
        [InlineData("read twice", "container 'shop-api' is read here and by product Shop too;\ncontainer 'other-db': not read",
            "read twice (container 'shop-api' is read here and by product Shop too; the agent's log on that host says why)")]
        [InlineData("error", "read by product Shop, which listed it first: container 'shop-api' is read there, not by this source",
            "error (read by product Shop, which listed it first: container 'shop-api' is read there, not by this source)")]
        [InlineData("error", "container shop-api (5d20c97e41ab) is not read: its logging driver is 'local', and only json-file keeps the log where the agent reads it; line too long: /srv/other",
            "error (container shop-api (5d20c97e41ab) is not read: its logging driver is 'local', and only json-file keeps the log where the agent reads it)")]
        [InlineData("error", "its containers are not read: /var/lib/docker/containers does not exist: Docker is not on this host, or keeps its containers elsewhere",
            "error (its containers are not read: /var/lib/docker/containers does not exist: Docker is not on this host, or keeps its containers elsewhere)")]
        public void AnAgentOfAnotherProduct_IsNeverQuoted_ButForItsClaimsAndTheSourcesContainers(string state, string detail, string shown)
        {
            var type = Type();
            var product = Product();
            var api = OnASharedHost(type, product, Gated(type, product), state, detail);

            Assert.Equal((ModuleLogState.Problem, $"host-2: out: {shown}"), (api.State, api.Detail));
            Assert.Equal(shown, api.Kinds[0].Hosts.Single() is var host ? $"{host.State} ({host.Detail})" : null);
        }

        // An "ok" counts for the current configuration only; a state that is not ok is shown whatever it is of.
        [Fact]
        public void AnOkOfAnEarlierConfiguration_IsWaitedFor_AndAnyOtherStateIsShown()
        {
            var type = Type();
            var product = Product();
            var composition = Gated(type, product);

            var ok = OnASharedHost(type, product, composition, "ok", null, isCurrent: false);
            Assert.Equal(ModuleLogState.Waiting, ok.State);
            Assert.StartsWith("host-2: out: the host does not run the current configuration yet", ok.Detail);

            Assert.Equal(ModuleLogState.Problem, OnASharedHost(type, product, composition, "error", null, isCurrent: false).State);
            Assert.Equal(ModuleLogState.Read, OnASharedHost(type, product, composition, "ok", null).State);
        }

        // Finding 6: a host whose platform is not known is not a Windows host.
        [Fact]
        public void AWindowsHostBesideAHostOfUnknownPlatform_IsNotWindowsOnly()
        {
            var type = Type();
            var product = Product();
            var states = ModuleLogStates.OfContainers(product, type, States(Compose(type, product), null,
                ("win-1", null, null, null, HostPlatform.Windows), ("host-1", null, null, null, null)));

            Assert.Equal(ModuleLogState.Waiting, states[0].State);
        }

        // Finding 7: leaving a module's exact names out of another source must not push that source's stamp past the
        // agents' VRL limit. Since agent 0.18.18 the server does not touch the stamp (the agent drops the names, leaveOut):
        // a stamp near the limit stays as it was and the module is sent.
        [Fact]
        public void AnExclusionBesideAStampNearTheLimit_LeavesTheStampAsItWas_AndTheModulesSourceIsSent()
        {
            var images = Enumerable.Range(0, 870).Select(i => $"registry.example/shop/image-{i:D4}-{new string('x', 36)}").ToArray();
            var other = Containers("shop", ["shop-"]) with { ExcludeImages = images };
            var exact = Enumerable.Range(0, 40).Select(i => new LogModuleContainer { Module = "api", Name = $"shop-api-{i:D2}-{new string('y', 40)}" }).ToArray();
            var product = Product(exact);

            var alone = ComposeWithOthers(Product() with { ModuleContainers = [] }, ["gateway-"], other);
            Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(StampOf(alone, "shop")), HostConfigurationSchema.MaxVrlBytes - 3000, HostConfigurationSchema.MaxVrlBytes);

            var composition = ComposeWithOthers(product, ["gateway-"], other);

            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);
            Assert.Null(HostConfigurationSchema.Check(composition.Configuration));
            Assert.Equal(StampOf(alone, "shop"), StampOf(composition, "shop"));
            Assert.Equal(40, DockerSourceOf(composition, "shop")["leaveOut"]![0]!["containers"]!.AsArray().Count);
            Assert.True(Entry(composition, "container:api/out").Included);
        }

        // An other source is never displaced: when what it leaves out would make it refused (past the names it may carry),
        // the module container sources that asked it are not sent, with the reason, the other source keeps reading their
        // containers as it did, and the modules' state is a problem.
        [Fact]
        public void ALeaveOutThatWouldMakeAnotherSourceRefused_LeavesItAsItWas_AndTheModulesSourcesAreAProblem()
        {
            var other = Containers("shop", ["shop-"]);
            LogModuleContainer[] Names(string module, int count) =>
                [.. Enumerable.Range(0, count).Select(i => new LogModuleContainer { Module = module, Name = $"shop-{module}-{i:D3}", EnteredAt = Listed(1) })];
            // Each module within the names a source may list; together past what the other source may leave out.
            var product = Product([.. Names("api", 150), .. Names("worker", 150)]);

            var alone = ComposeWithOthers(Product() with { ModuleContainers = [] }, ["gateway-"], other);
            var composition = ComposeWithOthers(product, ["gateway-"], other);

            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);
            Assert.Null(HostConfigurationSchema.Check(composition.Configuration));
            Assert.True(Entry(composition, "shop").Included);
            Assert.Equal(SpecOf(alone, "shop").ToJsonString(), SpecOf(composition, "shop").ToJsonString());

            foreach (var id in new[] { "container:api/out", "container:worker/main" })
            {
                var module = Entry(composition, id);
                Assert.StartsWith(HostConfigurationComposer.ModuleContainersNotSent, module.Skipped);
                Assert.Contains("'shop'", module.Skipped);
                Assert.Contains("leaveOut", module.Skipped);
                Assert.DoesNotContain(composition.Configuration.Files, f => f.Name == module.FileName);
                Assert.Contains(module.ComponentId, composition.Configuration.KnownSources);
                Assert.DoesNotContain(module.ComponentId, string.Join(" ", MaskInputsOfContainers(composition)));
            }

            var state = ModuleLogStates.OfContainers(product, Type(), States(composition))[0];
            Assert.Equal(ModuleLogState.Problem, state.State);
            Assert.Contains(Entry(composition, "container:api/out").Skipped, state.Detail);
        }

        // Finding 8: every container source feeds one transform of at most 256 inputs. The module container sources past
        // it are not sent, with the reason, and the rest is composed (not refused); the module's state is a problem.
        [Fact]
        public void ModuleContainerSourcesPastTheInputsOfTheContainersTransform_AreNotSent_AndTheRestIsComposed()
        {
            var others = Enumerable.Range(0, HostConfigurationSchema.MaxComponents - 2).Select(i => Containers($"c{i:D3}", [$"other-{i:D3}-"])).ToArray();
            var composition = ComposeWithOthers(Product(), ["gateway-"], others);

            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);
            Assert.Null(HostConfigurationSchema.Check(composition.Configuration));
            Assert.Equal(HostConfigurationSchema.MaxComponents, MaskInputsOfContainers(composition).Count);

            // 254 + the convention + api: worker and jobs are past it.
            Assert.True(Entry(composition, "container:api/out").Included);

            foreach (var (id, module) in new[] { ("container:worker/main", "worker"), ("container:jobs/run", "jobs") })
            {
                var entry = Entry(composition, id);
                Assert.Equal(HostConfigurationComposer.ModuleContainersPastInputs(
                    ProductLogsService.ModuleContainerSources(Product(), Type()).Single(s => s.Source.Id == id).ModuleContainer), entry.Skipped);
                Assert.StartsWith(HostConfigurationComposer.ModuleContainersNotSent + module, entry.Skipped);
            }

            var states = ModuleLogStates.OfContainers(Product(), Type(), States(composition));
            Assert.Equal(ModuleLogState.Problem, states.Single(s => s.Module == "worker").State);
            Assert.Contains("at most 256", states.Single(s => s.Module == "worker").Detail);
        }

        // Finding 8, at write time: a write that would give a product more container sources that feed the containers'
        // transform than it takes is refused; one that does not add to them is taken. Only what feeds it counts: the
        // containers convention as it comes and a container source without names are skipped by the composition.
        // Within the per-product limits: 100 own, 100 of the type, and module container sources.
        [Fact]
        public void AWriteOverTheInputsOfTheContainersTransform_IsRefused_CountingOnlyWhatFeedsIt()
        {
            LogSource[] Named(string prefix) => [.. Enumerable.Range(0, ProductLogsValidator.MaxSources).Select(i => Containers($"{prefix}{i:D3}", [$"{prefix}-{i:D3}-"]))];

            var modules = Enumerable.Range(0, 57).Select(i => new LogTypeModule
            {
                Name = $"m{i:D3}", Kinds = [new LogTypeKind { Name = "out", ReadsFrom = LogKindReadsFrom.Container }],
            });
            var type = Type() with { Sources = Named("t"), Modules = [.. Type().Modules, .. modules] };
            var none = Product() with { Sources = Named("o"), ModuleContainers = [] };

            LogModel With(int count) => none with
            {
                ModuleContainers = [.. Enumerable.Range(0, count).Select(i => new LogModuleContainer { Module = $"m{i:D3}", Name = $"shop-m{i:D3}" })],
            };

            Assert.Equal(200, ProductLogsService.ContainerSourceCount(none, type));
            Assert.Equal(HostConfigurationSchema.MaxComponents + 1, ProductLogsService.ContainerSourceCount(With(57), type));
            Assert.Contains("at most 256", ProductLogsService.ContainerSourcesProblem(none, type, With(57), type));
            Assert.Contains("at most 256", ProductLogsService.AdministratorSourcesProblem(none, type, With(57), type));
            Assert.Null(ProductLogsService.ContainerSourcesProblem(none, type, With(56), type));
            Assert.Null(ProductLogsService.ContainerSourcesProblem(With(57), type, With(57), type));

            // The convention as it comes, and an own containers source without names, feed nothing.
            var bare = new LogModel { ProductType = "gateway", Sources = [Containers("nameless", null)] };
            Assert.Equal(0, ProductLogsService.ContainerSourceCount(bare, null));
        }

        // Review of eaed43ccc, finding 3: each host is judged on its own. Host A reads the module's containers, host B runs
        // the same configuration and has not reported the source yet: the module waits for B, it is not "read".
        [Fact]
        public void AHostThatReadsIt_SaysNothingOfAnotherThatHasNotReportedIt()
        {
            var type = Type();
            var product = Product();
            var gated = Gated(type, product);
            var newer = gated.ModuleContainers.Configuration.Version;
            var api = gated.ModuleContainers.Sources.Single(s => s.SourceId == "container:api/out").ComponentId;

            var states = new HostLogStates(Guid.Empty, new Dictionary<HostPlatform, HostComposition> { [HostPlatform.Linux] = gated }, [],
            [
                new HostReportedState("host-a", newer, true, null, null, SensorStatus.Ok, DateTime.UtcNow, [new HostReportedSource(api, null, "ok", null, DateTime.UtcNow)], HostPlatform.Linux),
                new HostReportedState("host-b", newer, true, null, null, SensorStatus.Ok, DateTime.UtcNow, [], HostPlatform.Linux),
            ]);

            var apiState = ModuleLogStates.OfContainers(product, type, states)[0];
            Assert.Equal(ModuleLogState.Waiting, apiState.State);
            Assert.StartsWith("host-b: out:", apiState.Detail);
            Assert.Equal("host-a", Assert.Single(apiState.Kinds[0].Hosts).Host);
        }

        // Review of eaed43ccc, finding 6: the hosts read answers each composition whole and apart: what every agent gets
        // (here nothing to send) with its own sources, and the one of the agents that take module containers with its
        // state, version, files and sources; never a module source beside a state that says nothing is sent.
        [Fact]
        public void TheHostsRead_AnswersTheNewerCompositionApart()
        {
            var type = Type();
            var product = Product();
            var newer = Compose(type, product);
            var older = HostComposition.Nothing("nothing for older agents") with { ModuleContainers = newer };

            var dto = HSMServer.Model.ManagementApi.ProductLogs.ProductLogsDtoMapper.ToDto(
                new HostLogStates(Guid.Empty, new Dictionary<HostPlatform, HostComposition> { [HostPlatform.Linux] = older }, [], []));

            var linux = Assert.Single(dto.Platforms);
            Assert.Equal(("nothingToSend", (string)null), (linux.State, linux.Version));
            Assert.Empty(linux.Sources);
            Assert.Empty(linux.Files);

            Assert.Equal(("composed", newer.Version), (linux.ModuleContainers.State, linux.ModuleContainers.Version));
            Assert.Contains(linux.ModuleContainers.Sources, s => s.SourceId == "container:api/out" && s.File is not null);
            Assert.Equal(newer.Configuration.Files.Count, linux.ModuleContainers.Files.Count);
            Assert.Null(linux.ModuleContainers.ModuleContainers);
        }

        private static IReadOnlyList<string> MaskInputsOfContainers(HostComposition composition) =>
            [.. ModuleFolderPathTests.Transforms(composition, HostConfigurationComposer.PipelineFile)[$"{HostConfigurationComposer.IdPrefix}ctr_mask"]!["inputs"]!.AsArray()
                .Select(n => (string)n)];
    }
}
