using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;
using HSMServer.Core.ProductLogs.Vrl;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    /// <summary>
    /// The composed host configuration, rendered into Vector's files as the Linux agent's helper renders them
    /// (<c>schema.rs</c> <c>FileSpec::render</c>), run by Vector 0.63 itself: <c>vector validate</c> accepts the whole set
    /// with the write logins resolved, and <c>vector test</c> shows the stamp, the class routing and the guard on lines.
    /// </summary>
    [Collection(VectorAloneCollection.Name)]
    public sealed partial class HostConfigurationVectorTests
    {
        [VectorFact]
        public void TheComposedConfiguration_ValidatesInVector() => Validate(Composed());

        // No type and no parsing rules: the parse stage is left out, the rest still connects.
        [VectorFact]
        public void TheConfigurationOfAProductWithoutAType_ValidatesInVector()
        {
            var composition = HostConfigurationComposerTests.Compose(HostConfigurationComposerTests.UntypedInput());

            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);

            Validate(composition.Configuration);
        }

        // #2118 part 6b, one agent and many products: product A's own configuration and product B's additional one, with
        // the same sources (the standard product's and a module's folder with a parsing of its own), in one config folder
        // and one secrets file. Vector takes the whole set. The control: B's own configuration beside A's, its files only
        // renamed so they do not overwrite A's, is refused, every component being there twice; the tags are what make the
        // set load.
        [VectorFact]
        public void TheOwnConfigurationOfOneProduct_AndTheAdditionalOneOfAnother_ValidateInOneVector()
        {
            var input = HostConfigurationAdditionalTests.ModuleInput(HostPlatform.Linux);
            var a = HostConfigurationAdditionalTests.Compose(input, naming: HostNaming.Own);
            var b = HostConfigurationAdditionalTests.Compose(HostConfigurationAdditionalTests.ProductBInput(input));

            Assert.True(a.Outcome == HostCompositionOutcome.Composed, a.Reason);
            Assert.True(b.Outcome == HostCompositionOutcome.Composed, b.Reason);
            Assert.Contains(b.Sources, s => s.ModuleFolder && s.Included);

            var together = Together(a.Configuration, b.Configuration.Files, b.Configuration.Secrets);
            Assert.Null(HostConfigurationSchema.Check(together));

            Validate(together);

            var bOwn = HostConfigurationAdditionalTests.Compose(HostConfigurationAdditionalTests.ProductBInput(input), naming: HostNaming.Own).Configuration;
            var clash = Together(a.Configuration, [.. bOwn.Files.Select(f => f with { Name = "b-" + f.Name })], bOwn.Secrets);

            var (exit, output) = Execute(folder => Prepare(folder, clash), clash);

            Assert.True(exit != 0, output);
            Assert.Contains("duplicate source id found: src-root", output);
        }

        // One configuration of both products' files and secrets.
        private static HostConfiguration Together(HostConfiguration a, System.Collections.Generic.IReadOnlyList<HostConfigurationFile> files,
            System.Collections.Generic.IReadOnlyDictionary<string, string> secrets) => new()
        {
            Version = "together",
            Files = [.. a.Files, .. files],
            Secrets = a.Secrets.Concat(secrets).GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.First().Value),
        };

        private static void Validate(HostConfiguration configuration) => Run(folder => Prepare(folder, configuration), configuration);

        // The rendered files and the base file in the folder; the arguments of `vector validate` on them.
        private static string Prepare(string folder, HostConfiguration configuration)
        {
            var names = configuration.Files.Select(f => f.Name).ToList();

            foreach (var file in configuration.Files)
                File.WriteAllText(Path.Combine(folder, file.Name), Render(file.Spec).ToJsonString());

            File.WriteAllText(Path.Combine(folder, HostConfigurationSchema.BaseFile), Base().ToJsonString());

            return $"validate --no-environment {string.Join(" ", new[] { HostConfigurationSchema.BaseFile }.Concat(names).Select(n => "/w/" + n))}";
        }

        // A store with its own name field and stream fields: both cuts keep the stream fields, and the name moves after them.
        [VectorFact]
        public void ACutLine_KeepsTheStoresNameAndStreamFields()
        {
            var composition = HostConfigurationComposerTests.Compose(store: HostConfigurationComposerTests.StoreWithItsOwnFields("service", "env", "deploy-zone"));

            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);

            var wide = Wide();
            wide["env"] = "prod";
            wide["deploy-zone"] = "eu-1";
            wide["file"] = "/var/log/hsm/api/main/a.log";

            string[] named = [".service == \"gateway-eu\"", "!exists(.product)", ".env == \"prod\"", ".\"deploy-zone\" == \"eu-1\""];

            var whole = Whole(composition.Configuration);
            whole["tests"] = new JsonArray(
                Test("a line over 240 KiB keeps the name and the stream fields", "stamp-root",
                    new JsonObject { ["message"] = new string('x', 300_000), ["file"] = "/var/log/hsm/api/main/a.log", ["env"] = "prod", ["deploy-zone"] = "eu-1", ["extra"] = "y" },
                    $"{HostConfigurationComposer.RouterId}.short", [.. named, ".truncated == true", "!exists(.extra)"]),
                Test("a line with more than 900 fields keeps the name and the stream fields", "stamp-root",
                    wide, $"{HostConfigurationComposer.RouterId}.short", [.. named, ".parse_skipped == \"too_many_fields\"", "!exists(.f1)"]),
                Test("an uncut line gets the name too", "stamp-root",
                    new JsonObject { ["message"] = "x", ["file"] = "/var/log/hsm/api/main/a.log", ["env"] = "prod", ["deploy-zone"] = "eu-1" },
                    $"{HostConfigurationComposer.RouterId}.short", named));

            Run(folder =>
            {
                File.WriteAllText(Path.Combine(folder, "vector.json"), whole.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return "test /w/vector.json";
            }, composition.Configuration);
        }

        // The cut is measured again: its message counts characters while the store counts bytes, and the kept fields are
        // whole, so a cut event can still be over the size. A message of 4-byte characters (cut to 32 768 of them: 128 KiB)
        // beside a long stream field, and a huge stream field, still fit and keep the stream fields; a line with more
        // long stream fields than fit keeps whose line it is and a shorter message.
        [VectorFact]
        public void ACutLine_AlwaysFitsTheStore()
        {
            var many = Enumerable.Range(0, 150).Select(i => $"s{i}").ToArray();
            var composition = HostConfigurationComposerTests.Compose(store: HostConfigurationComposerTests.StoreWithItsOwnFields(["service", "env", "deploy-zone", .. many]));

            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);

            var fits = $"length(encode_json(.)) <= {HostConfigurationComposer.MaxEventBytes}";
            var emoji = string.Concat(Enumerable.Repeat("\U0001F600", 40_000));
            const string file = "/var/log/hsm/api/main/a.log";

            var crowded = new JsonObject { ["message"] = emoji, ["file"] = file, ["env"] = "prod", ["deploy-zone"] = "eu-1" };

            foreach (var field in many)
                crowded[field] = new string('v', 2_000);

            var whole = Whole(composition.Configuration);
            whole["tests"] = new JsonArray(
                Test("a message of 4-byte characters beside a long stream field", "stamp-root",
                    new JsonObject { ["message"] = emoji, ["file"] = file, ["env"] = new string('e', 120_000), ["deploy-zone"] = "eu-1" },
                    $"{HostConfigurationComposer.RouterId}.short",
                    fits, ".truncated == true", "strlen(string!(.message)) == 32768", "starts_with(string!(.env), \"eee\")", ".\"deploy-zone\" == \"eu-1\"",
                    ".service == \"gateway-eu\"", $"to_int!(.original_bytes) > {HostConfigurationComposer.MaxEventBytes}"),
                Test("a huge stream field", "stamp-root",
                    new JsonObject { ["message"] = "x", ["file"] = file, ["env"] = new string('e', 300_000), ["deploy-zone"] = "eu-1", ["extra"] = "y" },
                    $"{HostConfigurationComposer.RouterId}.short",
                    fits, ".truncated == true", ".message == \"x\"", "starts_with(string!(.env), \"eee\")", ".\"deploy-zone\" == \"eu-1\"", "!exists(.extra)",
                    ".service == \"gateway-eu\""),
                Test("more long stream fields than fit", "stamp-root",
                    crowded, $"{HostConfigurationComposer.RouterId}.short",
                    fits, ".truncated == true", "starts_with(string!(.message), \"\U0001F600\")", ".service == \"gateway-eu\"", ".module == \"api\"",
                    ".kind == \"main\"", $".file == \"{file}\"", "!exists(.s0)", $"to_int!(.original_bytes) > {HostConfigurationComposer.MaxEventBytes}"));

            Run(folder =>
            {
                File.WriteAllText(Path.Combine(folder, "vector.json"), whole.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return "test /w/vector.json";
            }, composition.Configuration);
        }

        [VectorFact]
        public void TheComposedConfiguration_StampsRoutesAndGuardsLines()
        {
            var configuration = Composed();
            var whole = Whole(configuration);

            var huge = new string('x', 300_000);
            var wide = Wide();

            whole["tests"] = new JsonArray(
                Test("a line under the conventional root", "stamp-root",
                    new JsonObject { ["message"] = "8=FIX.4.4|554=hunter2|58=x", ["file"] = "/var/log/hsm/api/main/a.log", ["host"] = "h" },
                    $"{HostConfigurationComposer.RouterId}.short",
                    ".product == \"gateway-eu\"", ".product_type == \"gateway\"", ".module == \"api\"", ".kind == \"main\"",
                    "contains(string!(.message), \"554=***\")", "!contains(string!(.message), \"hunter2\")", "!exists(.time_adjusted)"),
                VrlTest("a time older than half the class's retention becomes the time it was processed", "stamp-root",
                    ".message = \"old\"\n.file = \"/var/log/hsm/api/main/a.log\"\n.timestamp = t'2001-01-01T00:00:00Z'",
                    $"{HostConfigurationComposer.RouterId}.short",
                    ".time_adjusted == true", ".original_time == t'2001-01-01T00:00:00Z'", "to_unix_timestamp(now()) - to_unix_timestamp(timestamp!(.timestamp)) < 600"),
                VrlTest("a time inside the window is kept", "stamp-root",
                    ".message = \"recent\"\n.file = \"/var/log/hsm/api/main/a.log\"\n.timestamp = from_unix_timestamp!(to_unix_timestamp(now()) - 20 * 86400)",
                    $"{HostConfigurationComposer.RouterId}.short", "!exists(.time_adjusted)"),
                VrlTest("the long class keeps a longer window", "stamp-root",
                    ".message = \"older\"\n.file = \"/var/log/hsm/audit/trail/a.log\"\n.timestamp = from_unix_timestamp!(to_unix_timestamp(now()) - 100 * 86400)",
                    $"{HostConfigurationComposer.RouterId}.long", "!exists(.time_adjusted)"),
                VrlTest("a time more than a day ahead is replaced", "stamp-root",
                    ".message = \"future\"\n.file = \"/var/log/hsm/api/main/a.log\"\n.timestamp = from_unix_timestamp!(to_unix_timestamp(now()) + 2 * 86400)",
                    $"{HostConfigurationComposer.RouterId}.short", ".time_adjusted == true"),
                Test("a class route goes to its class", "stamp-root",
                    new JsonObject { ["message"] = "x", ["file"] = "/var/log/hsm/audit/trail/a.log" },
                    $"{HostConfigurationComposer.RouterId}.long", ".module == \"audit\""),
                Test("container output is masked and goes to the containers sink of its class", "stamp-containers",
                    new JsonObject { ["message"] = "8=FIX.4.4|554=hunter2|58=x", ["container_name"] = "/gateway-web-1", ["stream"] = "stderr" },
                    $"{HostConfigurationComposer.ContainersRouterId}.short", ".module == \"gateway-web-1\"", ".kind == \"stderr\"",
                    "!contains(string!(.message), \"hunter2\")"),
                Test("a rule cannot change whose line it is", "stamp-srv-logs",
                    new JsonObject { ["message"] = "{\"product\": \"other\", \"host\": \"forged\", \"level\": \"info\"}" },
                    $"{HostConfigurationComposer.RouterId}.short", ".product == \"gateway-eu\"", ".level == \"info\"", ".host != \"forged\""),
                Test("an event over 240 KiB is cut", HostConfigurationComposer.GuardId,
                    new JsonObject { ["message"] = huge, ["product"] = "gateway-eu", ["extra"] = "y" },
                    HostConfigurationComposer.GuardId,
                    ".truncated == true", "length(string!(.message)) == 32768", "to_int!(.original_bytes) > 300000", "!exists(.extra)", ".product == \"gateway-eu\""),
                Test("more than 900 fields keep whose line it is and the message", HostConfigurationComposer.GuardId,
                    wide, HostConfigurationComposer.GuardId,
                    ".parse_skipped == \"too_many_fields\"", ".message == \"wide\"", "!exists(.f1)"));

            Run(folder =>
            {
                File.WriteAllText(Path.Combine(folder, "vector.json"), whole.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return "test /w/vector.json";
            }, configuration);
        }


        // The module-folder path (#2118): a product's module folder read through its type's kind, whose parsing is raw VRL.
        // Vector accepts the whole set; a line of the kind arrives with the module and kind stamped and the field the VRL
        // parsed, and a kind the VRL sets wins. What the agents refuse is refused before it is sent: a denied VRL function
        // (on save) and a file of another extension (the helper's check). A folder outside readRoots is the agent's own
        // refusal (schema.rs a_module_folder_source_reads_log_files_only): the server cannot know the host's list.
        [VectorFact]
        public void AModuleFolderWithRawVrl_ValidatesInVector_AndItsLinesCarryModuleKindAndTheParsedField()
        {
            var product = ModuleFolderPathTests.ProductWith(("Api", "/var/log/billing/api"));
            var composition = HostConfigurationComposerTests.Compose(ModuleFolderPathTests.InputWith(ModuleFolderPathTests.TypeWithTree(), product));

            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);
            Assert.Null(HostConfigurationSchema.Check(composition.Configuration));

            // The kind's parsing has a start pattern (part 3): its source is rendered with Vector's multiline, which Vector
            // accepts with the rest. That a stack trace then arrives as one event is the agent's real-Vector test
            // (bundled_vector.rs a_start_pattern_makes_a_stack_trace_one_event): `vector test` starts at a transform.
            var entry = composition.Sources.Single(s => s.SourceId == "module:Api/info");
            var rendered = Render(HostConfigurationComposerTests.FileSpec(composition, entry.FileName));
            Assert.Equal("halt_before", (string)rendered["sources"]![entry.ComponentId]!["multiline"]!["mode"]);

            Validate(composition.Configuration);

            var stamp = "stamp-" + entry.ComponentId["src-".Length..];
            const string file = "/var/log/billing/api/2026-12-08 Info.log";

            var whole = Whole(composition.Configuration);
            whole["tests"] = new JsonArray(
                Test("a line of the kind is parsed by its VRL", stamp,
                    new JsonObject { ["message"] = "{\"user\": \"u1\", \"product\": \"forged\"}", ["file"] = file },
                    $"{HostConfigurationComposer.RouterId}.short",
                    ".module == \"Api\"", ".kind == \"info\"", ".user == \"u1\"", ".parsed_by == \"api-json\"", ".product == \"gateway-eu\""),
                Test("a kind the VRL sets wins", stamp,
                    new JsonObject { ["message"] = "{\"kind\": \"audit\"}", ["file"] = file },
                    $"{HostConfigurationComposer.RouterId}.short", ".module == \"Api\"", ".kind == \"audit\"", ".parsed_by == \"api-json\""),
                Test("a line the VRL cannot parse arrives unparsed", stamp,
                    new JsonObject { ["message"] = "plain text", ["file"] = file },
                    $"{HostConfigurationComposer.RouterId}.short", ".module == \"Api\"", ".kind == \"info\"", ".message == \"plain text\"", "!exists(.parsed_by)"));

            Run(folder =>
            {
                File.WriteAllText(Path.Combine(folder, "vector.json"), whole.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return "test /w/vector.json";
            }, composition.Configuration);

            // Refused before Vector sees it.
            var denied = new ProductLogsValidator.Errors();
            ProductLogsValidator.CheckTypeModules([], [new LogParsing { Name = "p", Vrl = ".a = get_env_var!(\"HOME\")" }], denied);
            Assert.Contains("get_env_var", string.Join(" ", denied.ToDictionary()["parsings[0].vrl"]));

            var spec = HostConfigurationComposerTests.FileSpec(composition, entry.FileName).DeepClone().AsObject();
            spec["sources"]![entry.ComponentId]!["include"] = new JsonArray("/var/log/billing/api/*.txt");
            Assert.Contains("only files ending with .log or .csv", HostConfigurationSchema.CheckSpec(spec));
        }


        // Folders the module reported from two hosts and one for every host (#2118, part 4): the whole set validates in
        // Vector, the host field never reaches it (the helper's rendering leaves it out, schema.rs), and a line of a host's
        // source carries the module and kind. Which host reads which file is the agents' (host_config::for_host), proven with
        // the real Vector by vector_host.rs this_host_reads_only_the_folder_it_reported and windows_vector.rs.
        [VectorFact]
        public void FoldersReportedPerHost_ValidateInVector_AndTheirLinesCarryModuleAndKind()
        {
            var product = ModuleFolderPathTests.ProductWith() with
            {
                ModuleFolders =
                [
                    new LogModuleFolder { Module = "Api", Folder = "/var/log/api-a", Origin = LogSourceOrigin.Collector, Host = "host-a" },
                    new LogModuleFolder { Module = "Api", Folder = "/var/log/api-b", Origin = LogSourceOrigin.Collector, Host = "host-b" },
                    new LogModuleFolder { Module = "Api", Folder = "/srv/api", Origin = LogSourceOrigin.Collector },
                ],
            };
            var composition = HostConfigurationComposerTests.Compose(ModuleFolderPathTests.InputWith(ModuleFolderPathTests.TypeWithTree(), product));

            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);
            Assert.Null(HostConfigurationSchema.Check(composition.Configuration));

            Validate(composition.Configuration);

            var entry = composition.Sources.Single(s => s.SourceId == "module:Api@host-b/errors");
            var stamp = "stamp-" + entry.ComponentId["src-".Length..];
            Assert.Equal("host-b", (string)HostConfigurationComposerTests.FileSpec(composition, entry.FileName)["sources"]![entry.ComponentId]!["host"]);

            var whole = Whole(composition.Configuration);
            Assert.All(whole["sources"]!.AsObject(), source => Assert.False(source.Value!.AsObject().ContainsKey("host"), source.Key));

            whole["tests"] = new JsonArray(
                Test("a line of a host's folder carries the module and kind", stamp,
                    new JsonObject { ["message"] = "a,b", ["file"] = "/var/log/api-b/requests.csv" },
                    $"{HostConfigurationComposer.RouterId}.short", ".module == \"Api\"", ".kind == \"errors\"", ".product == \"gateway-eu\""));

            Run(folder =>
            {
                File.WriteAllText(Path.Combine(folder, "vector.json"), whole.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return "test /w/vector.json";
            }, composition.Configuration);
        }


        // Declared kinds (#2118, part 5c) compose as a type's kinds do: a configuration with the kinds a module declared (a
        // start pattern and the module's own VRL, on a host's row and on a row for every host, one named as a type's kind)
        // validates in Vector, and a line of a declared kind carries its module and kind and what its VRL sets.
        [VectorFact]
        public void DeclaredKinds_ValidateInVector_AndTheirLinesCarryModuleKindAndWhatTheirVrlSets()
        {
            LogModuleFolder Reported(string module, string folder, string host) => new() { Module = module, Folder = folder, Origin = LogSourceOrigin.Collector, Host = host };

            var product = ModuleFolderPathTests.ProductWith() with
            {
                ModuleFolders =
                [
                    ModuleFolderPathTests.Declaring(Reported("Api", "/var/log/api", "host-a"), ModuleFolderPathTests.CountersKind, ModuleFolderPathTests.EventKind,
                        new LogDeclaredKind { Name = "info", Mask = "declared *.log", Vrl = ".from_declaration = true" }),
                    ModuleFolderPathTests.Declaring(Reported("Worker", "/srv/worker", null), ModuleFolderPathTests.EventKind),
                ],
            };
            var composition = HostConfigurationComposerTests.Compose(ModuleFolderPathTests.InputWith(ModuleFolderPathTests.TypeWithTree(), product));

            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);
            Assert.Null(HostConfigurationSchema.Check(composition.Configuration));
            Assert.Contains(composition.Sources, s => s.SourceId == "module:Worker/event" && s.Included);

            var entry = composition.Sources.Single(s => s.SourceId == "module:Api@host-a/counters");
            var rendered = Render(HostConfigurationComposerTests.FileSpec(composition, entry.FileName));
            Assert.Equal("halt_before", (string)rendered["sources"]![entry.ComponentId]!["multiline"]!["mode"]);

            Validate(composition.Configuration);

            var stamp = "stamp-" + entry.ComponentId["src-".Length..];
            var info = composition.Sources.Single(s => s.SourceId == "module:Api@host-a/info");

            var whole = Whole(composition.Configuration);
            whole["tests"] = new JsonArray(
                Test("a line of a declared kind is parsed by the VRL its module declared", stamp,
                    new JsonObject { ["message"] = "2026-12-09 12:00:00,5", ["file"] = "/var/log/api/counters-1.csv" },
                    $"{HostConfigurationComposer.RouterId}.short",
                    ".module == \"Api\"", ".kind == \"counters\"", ".declared_by == \"application\"", ".product == \"gateway-eu\""),
                // The type's kind of the same name wins: its parsing runs, never the declared VRL.
                Test("a kind the type overrides runs the type's parsing", "stamp-" + info.ComponentId["src-".Length..],
                    new JsonObject { ["message"] = "{\"user\": \"u1\"}", ["file"] = "/var/log/api/2026-12-09 Info.log" },
                    $"{HostConfigurationComposer.RouterId}.short",
                    ".kind == \"info\"", ".parsed_by == \"api-json\"", "!exists(.from_declaration)"));

            Run(folder =>
            {
                File.WriteAllText(Path.Combine(folder, "vector.json"), whole.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return "test /w/vector.json";
            }, composition.Configuration);
        }


        // Module containers (#2118, server 3.46.19): a product whose modules read containers through its type's container
        // categories validates in Vector; a line of a listed container arrives with the module and the category stamped, the
        // category's parsing applied and its container_name kept; a line of a container that only shares an exact name's
        // start (Vector includes by prefix) is dropped by the stamp; a prefix entry keeps every name that starts with it.
        [VectorFact]
        public void ModuleContainers_ValidateInVector_AndTheirStampKeepsExactNamesExact()
        {
            var composition = HostConfigurationComposer.Compose(ModuleContainerCompositionTests.Input(), HostConfigurationComposerTests.Store(),
                HostConfigurationComposerTests.Secrets(), HostConfigurationComposerTests.VersionKey);

            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);
            Validate(composition.Configuration);

            string Stamp(string id) => "stamp-" + composition.Sources.Single(s => s.SourceId == id).ComponentId["src-".Length..];

            var api = Stamp("container:api/out");
            var worker = Stamp("container:worker/main");
            var output = $"{HostConfigurationComposer.ContainersRouterId}.short";

            var whole = Whole(composition.Configuration);
            whole["tests"] = new JsonArray(
                Test("a listed container's line is stamped, parsed and keeps its container name", api,
                    new JsonObject { ["message"] = "{\"user\": \"u1\", \"module\": \"forged\"}", ["container_name"] = "/shop-api", ["stream"] = "stdout" },
                    output, ".module == \"api\"", ".kind == \"out\"", ".user == \"u1\"", ".parsed_by == \"api-json\"", ".product == \"gateway-eu\"",
                    ".container_name == \"/shop-api\""),
                Test("a container name without the leading slash is the same name", api,
                    new JsonObject { ["message"] = "plain", ["container_name"] = "shop-api", ["stream"] = "stderr" },
                    output, ".module == \"api\"", ".kind == \"out\"", ".message == \"plain\""),
                NoOutput("a longer name that starts with an exact name is not read", api,
                    new JsonObject { ["message"] = "other", ["container_name"] = "/shop-api-admin", ["stream"] = "stdout" }, api),
                Test("an exact name beside a prefix", worker,
                    new JsonObject { ["message"] = "tick", ["container_name"] = "/shop-cron", ["stream"] = "stdout" },
                    output, ".module == \"worker\"", ".kind == \"main\""),
                Test("a name that starts with a prefix entry", worker,
                    new JsonObject { ["message"] = "job", ["container_name"] = "/shop-worker-7", ["stream"] = "stdout" },
                    output, ".module == \"worker\"", ".kind == \"main\""),
                NoOutput("a name that is neither", worker,
                    new JsonObject { ["message"] = "x", ["container_name"] = "/shop-cron-old", ["stream"] = "stdout" }, worker));

            Run(folder =>
            {
                File.WriteAllText(Path.Combine(folder, "vector.json"), whole.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return "test /w/vector.json";
            }, composition.Configuration);
        }


        // A container belongs to one module (#2118, server 3.46.19): another container source of the product that reads a
        // module's container by a prefix validates in Vector with what it leaves out for the module sources as the Linux
        // agent 0.18.18 renders it (leaveOut: the module's prefix entries among its exclusions, and its stamp dropping the
        // lines of a module's exact name while a longer name still goes on).
        [VectorFact]
        public void AnotherContainerSourceOfTheProduct_LeavesOutTheModulesContainers_InVector()
        {
            var product = ModuleContainerCompositionTests.Product(
                new LogModuleContainer { Module = "api", Name = "shop-api" },
                new LogModuleContainer { Module = "worker", Name = "shop-worker-", Prefix = true });
            var composition = ModuleContainerCompositionTests.ComposeWithOthers(product, ["gateway-"], ModuleContainerCompositionTests.Containers("shop", ["shop-"]));

            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);
            Validate(composition.Configuration);

            string Stamp(string id) => "stamp-" + composition.Sources.Single(s => s.SourceId == id).ComponentId["src-".Length..];

            var shop = Stamp("shop");
            var output = $"{HostConfigurationComposer.ContainersRouterId}.short";

            var whole = Whole(composition.Configuration);
            whole["tests"] = new JsonArray(
                NoOutput("the module's exact name is not read by the other source", shop,
                    new JsonObject { ["message"] = "x", ["container_name"] = "/shop-api", ["stream"] = "stdout" }, shop),
                Test("a longer name goes on in the other source", shop,
                    new JsonObject { ["message"] = "y", ["container_name"] = "/shop-api-admin", ["stream"] = "stdout" },
                    output, ".module == \"shop\"", ".kind == \"all\""),
                Test("the module reads its exact name", Stamp("container:api/out"),
                    new JsonObject { ["message"] = "z", ["container_name"] = "/shop-api", ["stream"] = "stdout" },
                    output, ".module == \"api\"", ".kind == \"out\""));

            Run(folder =>
            {
                File.WriteAllText(Path.Combine(folder, "vector.json"), whole.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return "test /w/vector.json";
            }, composition.Configuration);
        }


        // Isolation (#2118): each parsing is a program of its own in the file of its kind. In one product, a parsing Vector
        // cannot compile (an unbalanced brace) is a compile error of that one component, and once the agent has taken its
        // file out (the pruning of what reads a refused file) the rest validates; a parsing that aborts drops its own lines
        // only; and a parsing that writes whose line it is (fields and the pipeline's metadata) changes nothing but the kind.
        [VectorFact]
        public void EachParsingIsItsOwnProgram_ABrokenOrAbortingOneLeavesTheOtherKinds_AndNoneCanForgeWhoseLineItIs()
        {
            var type = ModuleFolderPathTests.TypeWithTree() with
            {
                Modules =
                [
                    new LogTypeModule
                    {
                        Name = "Api",
                        Kinds =
                        [
                            new LogTypeKind { Name = "info", Mask = "* Info.log", Parsing = "api-json" },
                            new LogTypeKind { Name = "broken", Mask = "* Broken.log", Parsing = "broken" },
                            new LogTypeKind { Name = "aborting", Mask = "* Abort.log", Parsing = "aborting" },
                            new LogTypeKind { Name = "forging", Mask = "* Forge.log", Parsing = "forging" },
                            new LogTypeKind { Name = "byfile", Mask = "Core-*.log", Parsing = "kind-from-file" },
                            new LogTypeKind { Name = "toolong", Mask = "* Long.log", Parsing = "long-kind" },
                        ],
                    },
                ],
                Parsings =
                [
                    new LogParsing { Name = "api-json", Vrl = ModuleFolderPathTests.ParsingVrl },
                    new LogParsing { Name = "broken", Vrl = "if true {\n  .x = 1\n}\n}" },
                    new LogParsing { Name = "aborting", Vrl = "abort" },
                    new LogParsing
                    {
                        Name = "forging",
                        Vrl = ".seen = string!(.message)\n.product = \"other\"\n.product_type = \"other\"\n.host = \"forged\"\n.module = \"Other\"\n.kind = \"custom\"\n" +
                              "%hsm_stamp = {\"product\": \"other\", \"module\": \"Other\", \"host\": \"forged\"}\n%hsm_class = \"long\"",
                    },
                    // The way to set a kind: from the file's name, never from the line's content.
                    new LogParsing
                    {
                        Name = "kind-from-file",
                        Vrl = "m = parse_regex(string(.file) ?? \"\", r'-(?P<kind>[A-Za-z0-9]+)\\.log$') ?? {}\n.kind = string(m.kind) ?? \"\"\n.product = \"other\"",
                    },
                    new LogParsing { Name = "long-kind", Vrl = $".kind = \"{new string('k', LogVrlGenerator.MaxParsedKindChars + 1)}\"" },
                ],
            };

            var composition = HostConfigurationComposerTests.Compose(ModuleFolderPathTests.InputWith(type, ModuleFolderPathTests.ProductWith(("Api", "/var/log/billing/api"))));

            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);
            Assert.Null(HostConfigurationSchema.Check(composition.Configuration));

            string Key(string kind) => composition.Sources.Single(s => s.SourceId == $"module:Api/{kind}").ComponentId["src-".Length..];

            // The whole set: Vector refuses the broken parsing's component, and that one only.
            var (exit, output) = Execute(folder => Files(folder, composition.Configuration), composition.Configuration);

            Assert.NotEqual(0, exit);
            Assert.Contains($"p-{Key("broken")}-parse", output);
            Assert.DoesNotContain($"p-{Key("info")}-parse", output);
            Assert.DoesNotContain($"p-{Key("aborting")}-parse", output);
            Assert.DoesNotContain($"p-{Key("forging")}-parse", output);
            Assert.DoesNotContain("logs_parse", output);

            // As the agent applies it: the refused file is out, and so is the pipeline's input that named it (prune.rs).
            var brokenFile = composition.Sources.Single(s => s.SourceId == "module:Api/broken").FileName;
            var applied = new HostConfiguration
            {
                Version = composition.Configuration.Version,
                Files = [.. composition.Configuration.Files.Where(f => f.Name != brokenFile).Select(f => WithoutInput(f, $"p-{Key("broken")}-out"))],
                Secrets = composition.Configuration.Secrets,
            };

            Validate(applied);

            const string fix = "8=FIX.4.4|554=hunter2|58=x";
            var whole = Whole(applied);
            whole["tests"] = new JsonArray(
                Test("another kind's line is parsed as before", $"stamp-{Key("info")}",
                    new JsonObject { ["message"] = "{\"user\": \"u1\"}", ["file"] = "/var/log/billing/api/a Info.log" },
                    $"{HostConfigurationComposer.RouterId}.short", ".module == \"Api\"", ".kind == \"info\"", ".user == \"u1\"", ".parsed_by == \"api-json\""),
                NoOutput("a parsing that aborts drops its own line", $"stamp-{Key("aborting")}",
                    new JsonObject { ["message"] = "x", ["file"] = "/var/log/billing/api/a Abort.log" }, $"p-{Key("aborting")}-parse"),
                Test("a parsing cannot say whose line it is, only its kind; it sees the line masked", $"stamp-{Key("forging")}",
                    new JsonObject { ["message"] = fix, ["file"] = "/var/log/billing/api/a Forge.log", ["host"] = "h" },
                    $"{HostConfigurationComposer.RouterId}.short",
                    ".product == \"gateway-eu\"", ".product_type == \"gateway\"", ".module == \"Api\"", ".host != \"forged\"", ".kind == \"custom\"",
                    "!contains(string!(.seen), \"hunter2\")", "contains(string!(.seen), \"554=***\")"),
                Test("a parsing sets the kind from the file's name, and cannot set the product", $"stamp-{Key("byfile")}",
                    new JsonObject { ["message"] = "x", ["file"] = "/var/log/billing/api/Core-Audit.log" },
                    $"{HostConfigurationComposer.RouterId}.short", ".kind == \"Audit\"", ".product == \"gateway-eu\"", ".module == \"Api\""),
                Test($"a kind longer than {LogVrlGenerator.MaxParsedKindChars} characters becomes the kind's name", $"stamp-{Key("toolong")}",
                    new JsonObject { ["message"] = "x", ["file"] = "/var/log/billing/api/a Long.log" },
                    $"{HostConfigurationComposer.RouterId}.short", ".kind == \"toolong\""));

            Run(folder =>
            {
                File.WriteAllText(Path.Combine(folder, "vector.json"), whole.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return "test /w/vector.json";
            }, applied);
        }

        private static string Files(string folder, HostConfiguration configuration)
        {
            foreach (var file in configuration.Files)
                File.WriteAllText(Path.Combine(folder, file.Name), Render(file.Spec).ToJsonString());

            File.WriteAllText(Path.Combine(folder, HostConfigurationSchema.BaseFile), Base().ToJsonString());

            return $"validate --no-environment {string.Join(" ", new[] { HostConfigurationSchema.BaseFile }.Concat(configuration.Files.Select(f => f.Name)).Select(n => "/w/" + n))}";
        }

        // The file without the input naming a component that is no longer defined, as the agent's prune takes it out.
        private static HostConfigurationFile WithoutInput(HostConfigurationFile file, string gone)
        {
            var spec = file.Spec.DeepClone().AsObject();

            foreach (var section in new[] { "transforms", "sinks" })
                if (spec[section] is JsonObject table)
                    foreach (var (_, component) in table)
                        if (component!["inputs"] is JsonArray inputs)
                            component["inputs"] = new JsonArray([.. inputs.Select(i => (string)i).Where(i => i != gone).Select(i => (JsonNode)i)]);

            return file with { Spec = spec };
        }

        private static JsonObject NoOutput(string name, string insertAt, JsonObject line, string component) => new()
        {
            ["name"] = name,
            ["inputs"] = new JsonArray(new JsonObject { ["insert_at"] = insertAt, ["type"] = "log", ["log_fields"] = line }),
            ["no_outputs_from"] = new JsonArray(component),
        };


        // The Windows configuration's VRL (#2040, part W2) in Vector 0.63: the stamp takes the module and the kind from the
        // last parts of the path with either separator, and drops a file line's trailing CR before the masking. The Windows
        // sources themselves do not run in Linux Vector: each is replaced by a stand-in, the lines are inserted at the stamps.
        [VectorFact]
        public void TheWindowsConfiguration_StampsAndMasksLines()
        {
            var composition = HostConfigurationComposerWindowsTests.Compose();

            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);

            var whole = Base();

            foreach (var file in composition.Configuration.Files)
            {
                var spec = file.Spec.DeepClone().AsObject();

                // Stand-ins for the file and windows_event_log sources, which the Linux image cannot run.
                if (spec["sources"] is JsonObject sources)
                    foreach (var id in sources.Select(p => p.Key).ToList())
                        sources[id] = new JsonObject { ["type"] = "file", ["include"] = new JsonArray("/tmp/none/*.log"), ["maxLineBytes"] = 1024 };

                foreach (var (section, table) in Render(spec))
                {
                    whole[section] ??= new JsonObject();

                    foreach (var (id, component) in table!.AsObject())
                        whole[section]![id] = component!.DeepClone();
                }
            }

            whole["tests"] = new JsonArray(
                Test("a line under the conventional root, CR LF", "stamp-root",
                    new JsonObject { ["message"] = "8=FIX.4.4|554=hunter2|58=x\r", ["file"] = "C:\\ProgramData\\HSM\\logs\\api\\main\\a.log" },
                    $"{HostConfigurationComposer.RouterId}.short",
                    ".module == \"api\"", ".kind == \"main\"", ".message == \"8=FIX.4.4|554=***|58=x\"", "!contains(string!(.message), \"hunter2\")"),
                Test("mixed separators", "stamp-root",
                    new JsonObject { ["message"] = "x", ["file"] = "C:\\ProgramData\\HSM\\logs/audit/trail/a.log" },
                    $"{HostConfigurationComposer.RouterId}.long", ".module == \"audit\"", ".kind == \"trail\""),
                Test("a path too short names nothing", "stamp-root",
                    new JsonObject { ["message"] = "x", ["file"] = "a.log" },
                    $"{HostConfigurationComposer.RouterId}.short", ".module == \"\"", ".kind == \"\""),
                Test("a folder source's line loses its CR only at the end", "stamp-win-folder",
                    new JsonObject { ["message"] = "a\rb\r", ["file"] = "C:\\Logs\\Gateway\\x.log" },
                    $"{HostConfigurationComposer.RouterId}.short", ".message == \"a\\rb\"", ".module == \"api\"", ".kind == \"win\""),
                Test("an event keeps its text", "stamp-events",
                    new JsonObject { ["message"] = "first\r\nsecond\r\n", ["channel"] = "Application", ["event_id"] = 1000 },
                    $"{HostConfigurationComposer.RouterId}.short", ".message == \"first\\r\\nsecond\\r\\n\"", ".module == \"windows\"", ".kind == \"events\""));

            Run(folder =>
            {
                File.WriteAllText(Path.Combine(folder, "vector.json"), whole.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return "test /w/vector.json";
            }, composition.Configuration);
        }


        private static HostConfiguration Composed()
        {
            var composition = HostConfigurationComposerTests.Compose();

            Assert.Equal(HostCompositionOutcome.Composed, composition.Outcome);

            return composition.Configuration;
        }

        // Every file's components in one Vector configuration, for `vector test`.
        private static JsonObject Whole(HostConfiguration configuration)
        {
            var whole = Base();

            foreach (var file in configuration.Files)
                foreach (var (section, table) in Render(file.Spec))
                {
                    whole[section] ??= new JsonObject();

                    foreach (var (id, component) in table!.AsObject())
                        whole[section]![id] = component!.DeepClone();
                }

            return whole;
        }

        // A line with more fields than the store takes.
        private static JsonObject Wide()
        {
            var wide = new JsonObject { ["message"] = "wide" };

            for (var i = 0; i < 950; i++)
                wide[$"f{i}"] = "v";

            return wide;
        }

        private static JsonObject Base() => new()
        {
            ["data_dir"] = "/tmp",
            ["secret"] = new JsonObject { [HostConfigurationSchema.SecretBackend] = new JsonObject { ["type"] = "file", ["path"] = "/w/secrets.json" } },
        };

        private static JsonObject Test(string name, string insertAt, JsonObject line, string output, params string[] conditions) => new()
        {
            ["name"] = name,
            ["inputs"] = new JsonArray(new JsonObject { ["insert_at"] = insertAt, ["type"] = "log", ["log_fields"] = line }),
            ["outputs"] = new JsonArray(new JsonObject
            {
                ["extract_from"] = output,
                ["conditions"] = new JsonArray(new JsonObject
                {
                    ["type"] = "vrl",
                    ["source"] = string.Join("\n", conditions.Select(c => $"assert!({c}, {LogVrlGenerator.Str(c)})")),
                }),
            }),
        };

        private static JsonObject VrlTest(string name, string insertAt, string source, string output, params string[] conditions)
        {
            var test = Test(name, insertAt, new JsonObject(), output, conditions);
            test["inputs"] = new JsonArray(new JsonObject { ["insert_at"] = insertAt, ["type"] = "vrl", ["source"] = source });
            return test;
        }

        /// <summary>
        /// The helper's rendering of one spec (<c>schema.rs</c>), with the remap flags the masking stage needs. A container
        /// source's <c>leaveOut</c> is applied as the Linux agent 0.18.18 applies it when every module source it names runs on
        /// the host (<c>claims.rs</c>, one product): a prefix joins <c>exclude_containers</c>, an exact name is dropped by
        /// the remap that reads the source (<c>schema::exact_names_guard</c>).
        /// </summary>
        internal static JsonObject Render(JsonObject spec)
        {
            var file = new JsonObject();
            var exactNames = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<string>>(StringComparer.Ordinal);

            if (spec["sources"] is JsonObject sources)
            {
                var table = new JsonObject();

                foreach (var (id, node) in sources)
                {
                    var source = node!.AsObject();

                    table[id] = (string)source["type"] switch
                    {
                        "file" => FileSource(source),
                        "journald" => new JsonObject
                        {
                            ["type"] = "journald",
                            ["include_units"] = source["includeUnits"]!.DeepClone(),
                            ["exclude_units"] = source["excludeUnits"]?.DeepClone() ?? new JsonArray(),
                        },
                        _ => DockerLogs(source),
                    };

                    foreach (var container in (source["leaveOut"] as JsonArray ?? []).SelectMany(l => l!["containers"]!.AsArray()))
                        if ((bool?)container!["prefix"] == true)
                        {
                            var excluded = table[id]!["exclude_containers"] as JsonArray ?? [];
                            excluded.Add((string)container["name"]);
                            table[id]!["exclude_containers"] = excluded;
                        }
                        else
                        {
                            if (!exactNames.TryGetValue(id, out var names))
                                exactNames[id] = names = [];

                            names.Add((string)container["name"]);
                        }
                }

                file["sources"] = table;
            }

            if (spec["transforms"] is JsonObject transforms)
            {
                var table = new JsonObject();

                foreach (var (id, node) in transforms)
                {
                    var transform = node!.AsObject();
                    var rendered = new JsonObject { ["type"] = (string)transform["type"], ["inputs"] = transform["inputs"]!.DeepClone() };

                    switch ((string)transform["type"])
                    {
                        case "remap":
                            var guards = string.Concat(transform["inputs"]!.AsArray().Select(i => (string)i)
                                .Where(exactNames.ContainsKey)
                                .Select(i => $"if includes([{string.Join(", ", exactNames[i].Select(n => $"\"{n}\""))}], replace(string(.container_name) ?? \"\", r'^/', \"\")) {{ abort }}\n"));
                            rendered["source"] = guards + (string)transform["source"];

                            foreach (var (from, to) in new[] { ("dropOnAbort", "drop_on_abort"), ("dropOnError", "drop_on_error"), ("rerouteDropped", "reroute_dropped") })
                                if (transform[from] is { } flag)
                                    rendered[to] = flag.DeepClone();
                            break;

                        case "route":
                            rendered["route"] = transform["route"]!.DeepClone();

                            if (transform["rerouteUnmatched"] is { } reroute)
                                rendered["reroute_unmatched"] = reroute.DeepClone();
                            break;

                        default:
                            rendered["condition"] = (string)transform["condition"];
                            break;
                    }

                    table[id] = rendered;
                }

                file["transforms"] = table;
            }

            if (spec["sinks"] is JsonObject sinks)
            {
                var table = new JsonObject();

                foreach (var (id, node) in sinks)
                {
                    var sink = node!.AsObject();
                    var disk = (string)sink["buffer"] == "disk";

                    table[id] = new JsonObject
                    {
                        ["type"] = "http",
                        ["inputs"] = sink["inputs"]!.DeepClone(),
                        ["uri"] = (string)sink["uri"],
                        ["method"] = "post",
                        ["encoding"] = new JsonObject { ["codec"] = "json" },
                        ["framing"] = new JsonObject { ["method"] = "newline_delimited" },
                        ["compression"] = (string)sink["compression"] ?? "none",
                        ["auth"] = sink["auth"]!.DeepClone(),
                        ["request"] = new JsonObject { ["headers"] = sink["headers"]?.DeepClone() ?? new JsonObject(), ["timeout_secs"] = 60 },
                        ["batch"] = new JsonObject { ["max_bytes"] = 1_000_000, ["max_events"] = 1000, ["timeout_secs"] = 1 },
                        ["acknowledgements"] = new JsonObject { ["enabled"] = true },
                        ["buffer"] = disk
                            ? new JsonObject { ["type"] = "disk", ["max_size"] = 1L << 30, ["when_full"] = "block" }
                            : new JsonObject { ["type"] = "memory", ["max_events"] = 1000, ["when_full"] = "block" },
                        ["retry_strategy"] = new JsonObject { ["type"] = "all" },
                    };
                }

                file["sinks"] = table;
            }

            return file;
        }

        // A file source; a start pattern (#2118, part 3) as the helper renders it (schema::MULTILINE_TIMEOUT_MS).
        private static JsonObject FileSource(JsonObject source)
        {
            var table = new JsonObject
            {
                ["type"] = "file",
                ["include"] = source["include"]!.DeepClone(),
                ["exclude"] = source["exclude"]?.DeepClone() ?? new JsonArray(),
                ["max_line_bytes"] = source["maxLineBytes"]!.DeepClone(),
                ["read_from"] = "beginning",
            };

            if ((string)source["startPattern"] is { } pattern)
                table["multiline"] = new JsonObject
                {
                    ["start_pattern"] = pattern,
                    ["condition_pattern"] = pattern,
                    ["mode"] = "halt_before",
                    ["timeout_ms"] = 1000,
                };

            return table;
        }

        private static JsonObject DockerLogs(JsonObject source)
        {
            var table = new JsonObject { ["type"] = "docker_logs" };

            foreach (var (from, to) in new[] { ("includeContainers", "include_containers"), ("excludeContainers", "exclude_containers"), ("includeImages", "include_images"), ("includeLabels", "include_labels") })
                if (source[from] is JsonArray { Count: > 0 } list)
                    table[to] = list.DeepClone();

            // As on a file source (#2118, agent 0.18.18).
            if ((string)source["startPattern"] is { } pattern)
                table["multiline"] = new JsonObject
                {
                    ["start_pattern"] = pattern,
                    ["condition_pattern"] = pattern,
                    ["mode"] = "halt_before",
                    ["timeout_ms"] = 1000,
                };

            return table;
        }

        private static void Run(Func<string, string> prepare, HostConfiguration configuration)
        {
            var (exit, output) = Execute(prepare, configuration);

            Assert.True(exit == 0, output);
        }

        // Vector in Docker on the prepared folder: its exit code and what it printed. options: more of `docker run`.
        private static (int Exit, string Output) Execute(Func<string, string> prepare, HostConfiguration configuration, string options = "", int minutes = 3)
        {
            var folder = Path.Combine(Path.GetTempPath(), "hsm-host-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);

            try
            {
                File.WriteAllText(Path.Combine(folder, "secrets.json"), new JsonObject(configuration.Secrets.Select(p => System.Collections.Generic.KeyValuePair.Create(p.Key, (JsonNode)p.Value))).ToJsonString());

                var arguments = prepare(folder);

                using var process = Process.Start(new ProcessStartInfo("docker", $"run --rm {options} -v \"{folder}:/w\" {VectorFactAttribute.Image} {arguments}")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                })!;

                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();

                if (!process.WaitForExit(TimeSpan.FromMinutes(minutes)))
                {
                    process.Kill(entireProcessTree: true);
                    Assert.Fail("vector timed out");
                }

                return (process.ExitCode, $"vector {arguments} exited {process.ExitCode}:\n{stdout.Result}{stderr.Result}");
            }
            finally
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }
}
