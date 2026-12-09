using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HSMServer.Authentication;
using HSMServer.Core.Cache;
using HSMServer.Core.Schedule;
using HSMDatabase.AccessManager.DatabaseEntities;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Mcp;
using HSMServer.Middleware;
using HSMServer.Model.ManagementApi;
using HSMServer.Model.ManagementApi.Alerts;
using HSMServer.Model.ManagementApi.SensorTree;
using HSMServer.ServerConfiguration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.TestHost;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Moq;
using Xunit;

namespace HSMServer.Core.Tests.Mcp
{
    // The wire-level smoke test of the /mcp endpoint (#1392 review, round 3):
    // a minimal in-memory host assembles the REAL pieces — MapMcp with the
    // RequireAuthorization policy, McpEndpointGuardMiddleware, the real
    // HsmApiToken scheme (over mocked token/user managers) and AddHsmMcpServer's
    // registrations — and a real SDK McpClient drives initialize → tools/list →
    // tools/call through the full ASP.NET pipeline. No Kestrel, LevelDB or the
    // dual fixed-port listeners; that is exactly what made a WebApplicationFactory
    // test infeasible for the whole server.
    //
    // This closes the three load-bearing integration assumptions at once:
    //   1. the ambient principal flows (IHttpContextAccessor) — the tools/call
    //      body executes inline in its POST, so the stubbed cache is reached and
    //      the answer is data, not the McpToolContext backstop error;
    //   2. the SDK constructs tool instances in the REQUEST scope — the host runs
    //      in Development (ValidateScopes + ValidateOnBuild), so a root-scope
    //      resolution of the scoped SensorTreeReadService fails loudly;
    //   3. the guard reads the metadata MapMcp actually emits — a mismatch
    //      fail-closes the endpoint to a uniform 404 and the client cannot even
    //      initialize.
    public class HsmMcpWireTests
    {
        private static readonly string[] SpecTools =
        [
            "create_access_key",
            "create_alert_schedule",
            "create_alert_template",
            "create_chat",
            "create_chat_telegram_invitation",
            "create_product",
            "create_sensor_policy",
            "create_sensor_ttl_policy",
            "delete_access_key",
            "delete_alert_schedule",
            "delete_alert_template",
            "delete_chat",
            "delete_sensor",
            "delete_sensor_policy",
            "delete_sensor_ttl_policy",
            "find_sensors",
            "get_agent_installer",
            "get_alert_schedule",
            "get_alert_template",
            "get_chat",
            "get_chat_setup_guide",
            "get_folder",
            "get_journal_record",
            "get_large_file",
            "get_node",
            "get_sensor",
            "get_sensor_history",
            "get_telegram_bot",
            "list_access_keys",
            "list_alert_schedules",
            "list_alert_templates",
            "list_chats",
            "list_folders",
            "list_journal_records",
            "list_products",
            "list_sensor_policies",
            "list_sensor_ttl_policies",
            "move_sensors",
            "mute_sensor",
            "remove_sensor_alias",
            "rollback_journal_record",
            "send_chat_test_message",
            "unmute_sensor",
            "update_access_key",
            "update_alert_schedule",
            "update_alert_template",
            "update_chat",
            "update_sensor_policy",
            "update_sensor_ttl_policy",
            "update_telegram_bot",

            // Product logs (#2037).
            "add_product_log_name",
            "create_log_product_type",
            "delete_log_product_type",
            "get_folder_log_tenant",
            "get_log_masking_rules",
            "get_log_product_type",
            "get_product_log_host_rules",
            "get_product_log_hosts",
            "get_product_logs",
            "list_log_names",
            "list_log_product_types",
            "list_store_log_names",
            "preview_log_product_type_rules",
            "release_orphaned_log_names",
            "remove_product_log_name",
            "set_folder_log_tenant",
            "set_log_masking_rules",
            "set_log_product_type_rules",
            "set_log_product_type_sources",
            "set_product_log_sources",
            "set_product_log_type",
            "update_log_product_type",

            // The module-folder path (#2118).
            "get_product_log_modules",
            "remove_reported_product_log_module",
            "set_log_product_type_modules",
            "set_product_log_modules",

            // The log catalog (#2042).
            "get_log_catalog",

            // Sensors from logs (#2041).
            "get_log_product_type_sensors",
            "get_product_log_sensors",
            "set_log_product_type_sensors",

            // The admin page's seams (#2043).
            "get_log_store",

            // The store and hosts tabs (#2043, step 8.6).
            "get_log_volumes",
            "list_log_hosts",

            // Deletion by filter: the preview only, without a token (#2043, step 8.7).
            "preview_log_deletion",

            // The saved queries of a product type (#2043).
            "get_log_product_type_queries",
            "set_log_product_type_queries",
        ];


        private delegate void TryAuthenticateCallback(string presented, out ApiTokenInfo token);


        private readonly Mock<ITreeValuesCache> _cache = new();
        private readonly Mock<IApiTokenAuthorizationService> _authorization = new();
        private readonly Mock<IAlertScheduleProvider> _schedules = new();
        private readonly Mock<HSMServer.Notifications.Chats.IChatsManager> _chats = new();
        private readonly Mock<HSMServer.Folders.IFolderManager> _foldersManager = new();
        private readonly Mock<IApiTokenManager> _tokens = new();
        private readonly Mock<IUserManager> _users = new();
        private readonly Mock<IApiTokenSecurityEventSink> _securityEvents = new();

        // The stored bot credential (#1831): the setup guide names the bot in its steps.
        private readonly Mock<IServerConfig> _config = new();
        private readonly Mock<HSMServer.Core.ChangeSets.IChangeSetJournal> _journalMock = new();

        // #1588: the recorder's unified-journal writes are a no-op in this
        // host (no DB); the journal surface itself is covered by its own
        // suites. An instance mock (not a nulls helper): the get_journal_record
        // wire pin below seeds GetRecord through it.
        private readonly Mock<HSMServer.Core.Journal.IJournalService> _journalServiceMock = new();

        private readonly Guid _ownerId = Guid.NewGuid();
        private readonly string _credential = ApiTokenMaterial.FormatToken(new string('A', 22), new string('B', 43));

        private readonly Core.Model.ProductModel _productA =
            new(EntitiesFactory.BuildProductEntity(name: "alpha") with { Id = Guid.NewGuid().ToString() });

        // #1605: a live sensor for the write-tool wire calls — the cache mock
        // mirrors the PoliciesMcpToolsTests harness (UpdateSensorAsync
        // dispatches onto the live model, so a TTL write round-trips).
        private readonly Core.Model.BaseSensorModel _sensorA =
            Infrastructure.SensorModelFactory.Build(EntitiesFactory.BuildSensorEntity(
                name: "cpu", type: (byte)HSMCommon.Model.SensorType.Integer) with
            {
                Id = Guid.NewGuid().ToString(),
            });


        public HsmMcpWireTests()
        {
            _productA.AddSensor(_sensorA);

            _cache.Setup(c => c.GetProducts()).Returns(new List<Core.Model.ProductModel> { _productA });
            _cache.Setup(c => c.GetSensors()).Returns(new List<Core.Model.BaseSensorModel> { _sensorA });
            _cache.Setup(c => c.GetAlertTemplateModels()).Returns(new List<Core.Model.AlertTemplateModel>());
            _cache.Setup(c => c.GetSensorsByAlertSchedules(It.IsAny<IReadOnlyCollection<Guid>>()))
                .Returns(new Dictionary<Guid, List<Core.Model.BaseSensorModel>>());
            _cache.Setup(c => c.GetSensorsByAlertSchedule(It.IsAny<Guid>()))
                .Returns(new List<Core.Model.BaseSensorModel>());

            // The write-call half of the #1605 wire pin: the TTL policy tools
            // resolve the sensor and apply through the live model.
            _cache.Setup(c => c.GetSensor(It.IsAny<Guid>()))
                .Returns((Guid id) => id == _sensorA.Id ? _sensorA : null);
            _cache.Setup(c => c.UpdateSensorAsync(It.IsAny<Core.Cache.UpdateEntities.SensorUpdate>()))
                .ReturnsAsync((Core.Cache.UpdateEntities.SensorUpdate update) =>
                {
                    _sensorA.TryUpdate(update, out _);

                    return HSMCommon.TaskResult.TaskResult.Ok;
                });

            _schedules.Setup(s => s.GetAllSchedules())
                .Returns(new List<Core.Model.Policies.AlertSchedule>());

            _chats.Setup(c => c.GetValues())
                .Returns(new List<HSMServer.Notifications.Chats.Chat>());

            _foldersManager.Setup(f => f.GetValues())
                .Returns(new List<HSMServer.Model.Folders.FolderModel>());

            _authorization.Setup(a => a.AuthorizeRead(It.IsAny<System.Security.Claims.ClaimsPrincipal>(), It.IsAny<ApiTokenResource>()))
                .Returns(ApiTokenAuthorization.Allowed);
            _authorization.Setup(a => a.AuthorizeWrite(It.IsAny<System.Security.Claims.ClaimsPrincipal>(), It.IsAny<ApiTokenResource>()))
                .Returns(ApiTokenAuthorization.Allowed);
            _authorization.Setup(a => a.IsVisible(It.IsAny<System.Security.Claims.ClaimsPrincipal>(), It.IsAny<ApiTokenResource>()))
                .Returns(true);
            _authorization.Setup(a => a.CanSeeAnyBoundary(It.IsAny<System.Security.Claims.ClaimsPrincipal>()))
                .Returns(true);

            // The single authentication decision the real handler delegates to
            // the manager: a credential of the right shape authenticates as the
            // owner, everything else fails closed (the loose mock's default).
            _tokens.Setup(m => m.TryAuthenticate(_credential, out It.Ref<ApiTokenInfo>.IsAny))
                .Callback(new TryAuthenticateCallback((string _, out ApiTokenInfo token) =>
                    token = new ApiTokenInfo { OwnerUserId = _ownerId }))
                .Returns(true);

            _users.Setup(u => u[_ownerId]).Returns(new HSMServer.Model.Authentication.User(EntitiesFactory.BuildUser()));

            _config.SetupGet(c => c.Telegram).Returns(new TelegramConfig { BotName = "hsm_alerts_bot" });
        }


        [Fact]
        public async Task Wire_InitializeListsTools_AndCallsListProductsWithTheAmbientPrincipal()
        {
            using var host = BuildHost();
            host.Start();

            await using var client = await ConnectAsync(host);

            var tools = await client.ListToolsAsync();

            Assert.Equal(
                SpecTools.Order(StringComparer.Ordinal),
                tools.Select(t => t.ProtocolTool.Name).Order(StringComparer.Ordinal));

            var result = await client.CallToolAsync("list_products", new Dictionary<string, object> { ["limit"] = 1 });

            // The wire envelope omits isError on success (null), sets it only on
            // a tool error — the backstop McpException would have set it true.
            Assert.NotEqual(true, result.IsError);

            // The answer came through the REAL pipeline — the stubbed cache fed
            // the tool, meaning the principal flowed and the request-scope
            // resolution worked; the backstop error would have been an isError.
            var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
            Assert.Contains("alpha", text);
            Assert.Contains("totalFound", text);

            // #1553: the tools are opted into structured content, so a success
            // carries the structured JSON ALONGSIDE the text fallback — the
            // text block above is kept for clients that never read
            // structuredContent, and the shape change (a new member on every
            // tools/call result) is pinned here rather than assumed.
            Assert.True(result.StructuredContent.HasValue);
            var structured = result.StructuredContent.Value;
            Assert.Equal("alpha", structured.GetProperty("products")[0].GetProperty("name").GetString());
            Assert.Equal(1, structured.GetProperty("totalFound").GetInt32());

            // The failure hop: an expected tool error must reach the client as
            // isError text carrying the exception's message (the agent
            // self-correction design), with the anti-enumeration text intact —
            // the SDK relays McpException.Message rather than redacting it
            // (#1392 review, round 4).
            var error = await client.CallToolAsync("get_sensor",
                new Dictionary<string, object> { ["sensorId"] = Guid.NewGuid() });

            Assert.True(error.IsError);
            Assert.Contains(ManagementApiErrors.NotFoundMessage,
                Assert.IsType<TextContentBlock>(Assert.Single(error.Content)).Text);

            _cache.Verify(c => c.GetProducts(), Times.AtLeastOnce);
        }


        [Fact]
        public async Task Wire_ToolSchemasCarryTheFieldValueDocumentation()
        {
            // #1545: the agent-facing documentation of the write DTOs — the enum
            // tables and the schedule YAML grammar — must reach the wire through
            // the tools/list schemas. The schema exporter surfaces only
            // [Description] attributes (XML doc comments never travel); a DTO
            // refactor or an SDK drift that drops them fails here instead of
            // silently returning the agent to guessing field values.
            using var host = BuildHost();
            host.Start();

            await using var client = await ConnectAsync(host);

            var tools = (await client.ListToolsAsync())
                .ToDictionary(t => t.ProtocolTool.Name, t => t.ProtocolTool);

            // The wire escapes non-ASCII conservatively (apostrophes travel as
            // \u0027), so the assertions run against the DECODED description
            // strings, not the raw JSON text.
            string Descriptions(ModelContextProtocol.Protocol.Tool tool) =>
                string.Join("\n", AllDescriptions(tool.InputSchema));

            // The template surface carries the byte-coded enum tables.
            var template = Descriptions(tools["create_alert_template"]);
            Assert.Contains("0=Boolean, 1=Integer", template);
            Assert.Contains("0=LessThanOrEqual, 1=LessThan", template);
            Assert.Contains("20=Value, 101=Min", template);
            Assert.Contains("26784000000000=Month", template);
            Assert.Contains("0=Immediately, 5=FiveMinutes", template);

            // The schedule surface carries the YAML grammar.
            var schedule = Descriptions(tools["create_alert_schedule"]);
            Assert.Contains("daySchedules", schedule);
            Assert.Contains("customScheduleDates", schedule);
            Assert.Contains("start: 09:00", schedule);

            // The policy surface carries the name tables.
            var policy = Descriptions(tools["create_sensor_policy"]);
            Assert.Contains("LessThanOrEqual, LessThan, GreaterThan, GreaterThanOrEqual", policy);
            Assert.Contains("Immediately (default), FiveMinutes", policy);
            Assert.Contains("FromParent (the parent node's routing)", policy);

            // #1556: the full alert-template variable table and the property x
            // sensor-type matrix on BOTH write surfaces. The variable fragments
            // are derived from AlertState.VariablesHelp at runtime — the
            // registry's own words — while AlertSchemaDocsTests guards the
            // full sets against the code (every variable, the exact matrix).
            foreach (var (variable, help) in Core.Model.Policies.AlertState.VariablesHelp)
            {
                Assert.Contains($"{variable} — {help}", policy);
                Assert.Contains($"{variable} — {help}", template);
            }

            Assert.Contains("every type — Status, Comment, NewSensorData", policy);
            Assert.Contains("Boolean — nothing beyond the common set", policy);
            Assert.Contains("IntegerBar, DoubleBar — Min, Max, Mean", policy);
            Assert.Contains("every type — Status, Comment, NewSensorData", template);
            Assert.Contains("Boolean — nothing beyond the common set", template);
            Assert.Contains("IntegerBar, DoubleBar — Min, Max, Mean", template);

            // #1565: the path-pattern MATCHING SEMANTICS — the one field where
            // Unix-glob intuition submits silently-dead patterns ('*Total CPU*'
            // has no '/', so it can never match; '**' is not an any-depth
            // wildcard). The facts live in PathTemplateConverter's behavior;
            // these assertions pin that they reach the agent through the wire.
            Assert.Contains("matched against the sensor's FULL path", template);
            Assert.Contains("product-name first segment", template);
            Assert.Contains("cannot cross '/'", template);
            Assert.Contains("no multi-segment or any-depth wildcard", template);

            // #1565, output side: the write echo's warnings field names the
            // zero-match diagnostic class, and the warning entry's sensor field
            // documents carrying the PATTERN itself when nothing matched. The
            // docs ride BOTH the tool description and — since the #1605
            // envelope put the DTO back into the output schema — the schema's
            // `value.warnings` arm.
            var templateDescription = tools["create_alert_template"].Description ?? string.Empty;
            Assert.Contains("path pattern matched NO sensors", templateDescription);
            Assert.Contains("warnings", templateDescription);

            var templateOutput = string.Join("\n",
                AllDescriptions(tools["create_alert_template"].OutputSchema!.Value));
            Assert.Contains("path pattern that matched no sensors", templateOutput);
            Assert.Contains("The stored resource after an applied write", templateOutput);

            // #1569: the mute surface — the period semantics (indefinite vs
            // auto-unmute) and the Blocked refusal travel on the TOOL
            // description (the input schema carries the parameters only).
            Assert.Contains("mute indefinitely (never auto-unmutes)", tools["mute_sensor"].Description);
            Assert.Contains("the server auto-unmutes at expiry", tools["mute_sensor"].Description);
            Assert.Contains("Fails on a Blocked sensor", tools["mute_sensor"].Description);

            var muteParameters = Descriptions(tools["mute_sensor"]);
            Assert.Contains("must be in the future", muteParameters);
            Assert.Contains("mute indefinitely", muteParameters);

            Assert.Contains("notifications resume and the stored muting period clears", tools["unmute_sensor"].Description);
            Assert.Contains("Fails on a Blocked sensor", tools["unmute_sensor"].Description);

            // The chat write trio (#1829): the admission and the secrets rule ride the
            // tool descriptions, the folder scope and the write-only webhooks ride the
            // parameters — an agent must know before its first call that a webhook never
            // comes back, and that `folders` replaces its bindings.
            Assert.Contains("ADMIN tokens only", tools["create_chat"].Description);
            Assert.Contains("never the URL", tools["create_chat"].Description);

            var createChat = Descriptions(tools["create_chat"]);
            Assert.Contains("write-only, never echoed", createChat);
            Assert.Contains("each must be a folder the token's owner manages", createChat);
            // The delay's range reaches the agent (a negative delay would drop the chat's alerts).
            Assert.Contains("0 sends every message at once, at most 86400 (a day)", createChat);

            Assert.Contains("an empty webhook value changes nothing", tools["update_chat"].Description);
            Assert.Contains("the manager of a folder the chat is bound to", tools["update_chat"].Description);

            var updateChat = Descriptions(tools["update_chat"]);
            Assert.Contains("Remove the Telegram binding", updateChat);
            Assert.Contains("omitted: unchanged", updateChat);
            Assert.Contains("0 sends every message at once, at most 86400 (a day)", updateChat);

            Assert.Contains("Use dryRun first", tools["delete_chat"].Description);
            Assert.Contains("WITHOUT removing anything", Descriptions(tools["delete_chat"]));

            // The bot credential (#1830): the probe-first order and the secrets rule ride the
            // tool description, the name rule and the write-only token ride the parameters —
            // an agent must know before its first call that the token never comes back, and
            // that a name of another bot is refused.
            Assert.Contains("checked with Telegram BEFORE anything is saved", tools["update_telegram_bot"].Description);
            Assert.Contains("never returned, never logged", tools["update_telegram_bot"].Description);

            var updateBot = Descriptions(tools["update_telegram_bot"]);
            Assert.Contains("Must match the bot Telegram reports for the effective token", updateBot);
            Assert.Contains("write-only: never returned, never logged", updateBot);

            // The chat setup (#1831): the guide's own description says what it answers and that it
            // is the web modals' text, and its parameter names every channel.
            Assert.Contains("The web UI's help modals' own text", tools["get_chat_setup_guide"].Description);
            Assert.Contains("relay `steps` to the person", tools["get_chat_setup_guide"].Description);

            var guideChannels = Descriptions(tools["get_chat_setup_guide"]);
            Assert.Contains("\"telegram-bot\", \"telegram-chat\", \"slack\" or \"mattermost\"", guideChannels);
        }


        [Fact]
        public async Task Wire_ToolOutputSchemasCarryTheReadDocumentation()
        {
            // #1553: the read-DTO documentation — the null-semantics, value
            // tables and visibility rules #1545 attached to the sensor tree,
            // chats, folders and list envelopes — must reach the wire through
            // the tools/list OUTPUT schemas. The SDK emits Tool.OutputSchema
            // only for tools opted into structured content
            // (UseStructuredContent, default false); without the opt-in the
            // read descriptions served Swagger/IDE only and an agent saw no
            // output schema at all. Like the input-side fact above, the
            // assertions walk the DECODED description values — the wire
            // escapes non-ASCII conservatively (an apostrophe travels as
            // \u0027).
            using var host = BuildHost();
            host.Start();

            await using var client = await ConnectAsync(host);

            var tools = (await client.ListToolsAsync())
                .ToDictionary(t => t.ProtocolTool.Name, t => t.ProtocolTool);

            // Every tool opts in, and every return type is a non-nullable
            // object (the write tools answer the McpWriteResult envelope,
            // #1605), so each output schema is a plain type:"object" document
            // — no legacy-wire {"result": ...} wrapping for older clients to
            // trip over, whatever protocol version they negotiate.
            foreach (var name in SpecTools)
            {
                var schema = tools[name].OutputSchema;
                Assert.True(schema.HasValue, $"{name} carries no output schema");
                Assert.True(schema.Value.ValueKind == JsonValueKind.Object &&
                            schema.Value.GetProperty("type").GetString() == "object",
                    $"{name} carries no plain object schema");
            }

            string Descriptions(ModelContextProtocol.Protocol.Tool tool) =>
                string.Join("\n", AllDescriptions(tool.OutputSchema!.Value));

            // The sensor tree: the list envelope's effective-paging echo and
            // the ProductDto docs nested under the items property.
            var products = Descriptions(tools["list_products"]);
            Assert.Contains("The 1-based page actually served (a page past the end serves the last page).", products);
            Assert.Contains("A root product visible to the token's owner", products);

            var node = Descriptions(tools["get_node"]);
            Assert.Contains("DIRECT children only (no recursion)", node);

            // The item DTO's value table and null-semantics — the tables an
            // agent needs to interpret status/state without guessing.
            var sensor = Descriptions(tools["get_sensor"]);
            Assert.Contains("Value table: Boolean, Integer, Double, String, IntegerBar, DoubleBar, File, TimeSpan, Version, Rate, Enum, Table (a table sensor: rows, no values).", sensor);
            Assert.Contains("null when the sensor has no data yet", sensor);

            // #1569: the muted-until semantics on every sensor echo — an agent
            // reading a mute result must know a null endOfMuting means
            // indefinite, not unmuted.
            var muteEcho = Descriptions(tools["mute_sensor"]);
            Assert.Contains("a Muted sensor with a null `endOfMuting` never auto-unmutes", muteEcho);

            var history = Descriptions(tools["get_sensor_history"]);
            Assert.Contains("the NEWEST maxPoints values inside [from, to], oldest first", history);
            Assert.Contains("narrow the window for full resolution", history);
            Assert.Contains("retry shortly", history);

            // The search surface: the compact summary is an MCP-only shape (no
            // REST twin to inherit a pin from), so its own docs are pinned here.
            var sensors = Descriptions(tools["find_sensors"]);
            Assert.Contains("Compact sensor summary of the find_sensors tool", sensors);
            Assert.Contains("the id get_sensor and the policy tools take", sensors);

            // The alert surface: the schedule YAML grammar and the visibility
            // filter travel on the READ side too, not only on the upsert body.
            var schedule = Descriptions(tools["get_alert_schedule"]);
            Assert.Contains("daySchedules", schedule);
            Assert.Contains("start: 09:00", schedule);
            Assert.Contains("filtered to the products the token's owner can see", schedule);

            // The chat surface: the secrets rule (webhook URLs never exposed).
            var chats = Descriptions(tools["list_chats"]);
            Assert.Contains("the webhook URLs themselves are never exposed", chats);

            // The chat write trio (#1829), output side: an echo never carries a webhook
            // URL, and the delete's preview arm names what its count is.
            var createdChat = Descriptions(tools["create_chat"]);
            Assert.Contains("the webhook URLs themselves are never exposed", createdChat);

            var deletedChat = Descriptions(tools["delete_chat"]);
            Assert.Contains("how many sensors' alerts reference the chat", deletedChat);
            Assert.Contains("Nothing was removed. Absent after an applied deletion.", deletedChat);

            // The bot credential (#1830), output side: the status never carries the token,
            // and `isRunning` after a token change says whether the bot came up.
            var botStatus = Descriptions(tools["get_telegram_bot"]);
            Assert.Contains("hasBotToken says whether one is stored", botStatus);
            Assert.Contains("read it after a token change", botStatus);

            // The chat setup (#1831), output side: what the guide's two lists are for a person and
            // for the orchestrator, and that the invitation's steps are the guide's own words.
            var guide = Descriptions(tools["get_chat_setup_guide"]);
            Assert.Contains("The steps a PERSON performs inside the messenger, in order — relay them.", guide);
            Assert.Contains("The calls that do HSM's part of the channel, in order", guide);
            Assert.Contains("absent when no bot is stored", guide);

            var invitation = Descriptions(tools["create_chat_telegram_invitation"]);
            Assert.Contains("the guide's steps of the invitation's kind", invitation);

            // The folder surface: the entity disambiguation (access-grouping
            // folder, not the tree's nested products).
            var folder = Descriptions(tools["get_folder"]);
            Assert.Contains("NOT a tree node", folder);

            // The policy list reads (#1615): the item docs of the list
            // envelope reach the wire — the template-linkage note an agent
            // needs before it touches a template-owned policy with the
            // update/delete tools.
            var policies = Descriptions(tools["list_sensor_policies"]);
            Assert.Contains("template-owned ones included, with their template linkage", policies);
        }


        /// <summary>
        /// The SDK writes a whole JSON-RPC message (a tool's arguments: a rules preview's lines, #2043) through its
        /// "...Sensitive" log variants when its logger is enabled at Trace. The server sets the minimum level to Trace for every
        /// category, so AddHsmMcpServer keeps the SDK's categories at Information: nothing it logs holds an argument.
        /// </summary>
        /// <remarks>
        /// The floor is not a filter: configuration cannot lower it, neither by a more specific category nor for one
        /// provider (the second case turns both on, as an appsettings.json or an environment variable could).
        /// </remarks>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Wire_NoLogOfTheSdk_HoldsAToolsArguments_UnderTheServersTraceLevel(bool configurationAsksForTrace)
        {
            const string Marker = "line-7f1e2d9c-never-logged";
            var logs = new CapturingLoggerProvider();

            using var host = BuildHost(logs, configurationAsksForTrace);
            host.Start();

            await using (var client = await ConnectAsync(host))
            {
                await client.CallToolAsync("preview_log_product_type_rules", new Dictionary<string, object>
                {
                    ["name"] = "no-such-type",
                    ["lines"] = new[] { new Dictionary<string, object> { ["message"] = Marker, ["module"] = "app", ["kind"] = "main" } },
                });
            }

            // The capture works (the pipeline logs at Trace), and nothing it took holds the line.
            Assert.Contains(logs.Lines, l => l.Category.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal));
            Assert.DoesNotContain(logs.Lines, l => l.Text.Contains(Marker, StringComparison.Ordinal));
            Assert.DoesNotContain(logs.Lines, l => l.Category.StartsWith(HsmMcpServiceCollectionExtensions.McpLogCategory, StringComparison.Ordinal)
                                                   && l.Level < Microsoft.Extensions.Logging.LogLevel.Information);
        }


        private sealed class CapturingLoggerProvider : Microsoft.Extensions.Logging.ILoggerProvider
        {
            private readonly System.Collections.Concurrent.ConcurrentQueue<(string Category, Microsoft.Extensions.Logging.LogLevel Level, string Text)> _lines = new();

            public IReadOnlyList<(string Category, Microsoft.Extensions.Logging.LogLevel Level, string Text)> Lines => [.. _lines];

            public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new Logger(categoryName, _lines);

            public void Dispose() { }


            private sealed class Logger(string category, System.Collections.Concurrent.ConcurrentQueue<(string, Microsoft.Extensions.Logging.LogLevel, string)> lines)
                : Microsoft.Extensions.Logging.ILogger
            {
                public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

                public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

                public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
                    Exception exception, Func<TState, Exception, string> formatter) =>
                    lines.Enqueue((category, logLevel, $"{formatter(state, exception)} {state} {exception}"));
            }
        }


        /// <summary>
        /// The log catalog (#2042) over the wire: a viewer's token calls it and gets the guide and an empty page with its
        /// paging echo as structured content (the stubbed model holds no product whose logs are in use).
        /// </summary>
        [Fact]
        public async Task Wire_GetLogCatalog_AnswersTheGuide_AsStructuredContent()
        {
            using var host = BuildHost();
            host.Start();

            await using var client = await ConnectAsync(host);

            var result = await client.CallToolAsync("get_log_catalog", new Dictionary<string, object> { ["limit"] = 5 });

            Assert.NotEqual(true, result.IsError);
            Assert.True(result.StructuredContent.HasValue);

            var structured = result.StructuredContent.Value;
            Assert.Equal("off", structured.GetProperty("readPath").GetString());
            Assert.Equal(HSMServer.Model.ManagementApi.LogCatalog.LogCatalogGuide.Version, structured.GetProperty("guideVersion").GetString());
            Assert.Equal("each-store", structured.GetProperty("guide")[0].GetProperty("id").GetString());
            Assert.Equal(0, structured.GetProperty("totalFound").GetInt32());
            Assert.Equal(5, structured.GetProperty("limit").GetInt32());
        }


        [Fact]
        public async Task Wire_ChatSetupGuide_AnswersTheSteps_AndRefusesAnUnknownChannelUnderItsField()
        {
            // #1831: the guide through the real wire — the answer is structured content with the
            // person's steps, the bot's username in them and HSM's part as calls; an unknown channel
            // is the field-keyed refusal of the REST twin, flattened with its key.
            using var host = BuildHost();
            host.Start();

            await using var client = await ConnectAsync(host);

            var guide = await client.CallToolAsync("get_chat_setup_guide",
                new Dictionary<string, object> { ["channel"] = "telegram-chat" });

            Assert.NotEqual(true, guide.IsError);

            var structured = guide.StructuredContent!.Value;
            Assert.Equal("telegram-chat", structured.GetProperty("channel").GetString());
            Assert.Equal("hsm_alerts_bot", structured.GetProperty("botName").GetString());
            Assert.Equal(5, structured.GetProperty("steps").GetArrayLength());
            Assert.Contains("hsm_alerts_bot", structured.GetProperty("steps")[1].GetString());
            Assert.Equal("create_chat", structured.GetProperty("toolSteps")[0].GetProperty("tool").GetString());

            var unknown = await client.CallToolAsync("get_chat_setup_guide",
                new Dictionary<string, object> { ["channel"] = "sms" });

            // Relayed behind the SDK's own prefix, like every expected tool failure.
            Assert.True(unknown.IsError);
            Assert.Contains("channel: Unknown channel 'sms'. Channels: telegram-bot, telegram-chat, slack, mattermost.",
                Assert.IsType<TextContentBlock>(Assert.Single(unknown.Content)).Text);
        }

        [Fact]
        public async Task Wire_ChatSetupTools_PointAtTheGuide_AndNoDescriptionCarriesAStep()
        {
            // #1831: a tool description is static — the bot's username cannot be filled in — and
            // travels to the orchestrator in every tool listing. So it points at the guide tool in
            // one line and carries no step of the guide: the steps are read once, when they are due,
            // from the guide and from the next steps of the write answers.
            using var host = BuildHost();
            host.Start();

            await using var client = await ConnectAsync(host);

            var tools = (await client.ListToolsAsync()).ToDictionary(t => t.ProtocolTool.Name, t => t.ProtocolTool);

            foreach (var name in new[] { "get_telegram_bot", "update_telegram_bot", "create_chat", "update_chat", "create_chat_telegram_invitation", "send_chat_test_message" })
                Assert.Contains("get_chat_setup_guide", tools[name].Description);

            Assert.Contains("get_chat_setup_guide(channel: \"telegram-bot\")", tools["update_telegram_bot"].Description);
            Assert.Contains("get_chat_setup_guide(channel: \"telegram-chat\")", tools["create_chat_telegram_invitation"].Description);

            // No description, of a tool or of a parameter, carries the words of a step.
            foreach (var tool in tools.Values)
            {
                var text = string.Join("\n", new[] { tool.Description ?? string.Empty }.Concat(AllDescriptions(tool.InputSchema)));

                foreach (var words in WordsOfTheGuide())
                    Assert.DoesNotContain(words, text);
            }
        }

        [Fact]
        public async Task Wire_EveryWriteToolOfTheChatSetup_AnswersNextSteps()
        {
            // #1831: each write tool of the chats surface, the verification and the bot credential
            // carries its next-step text — the output schema shows `nextSteps` on every answer, the
            // delete envelope included, so an agent knows before its first call that the answer
            // says what comes next.
            using var host = BuildHost();
            host.Start();

            await using var client = await ConnectAsync(host);

            var tools = (await client.ListToolsAsync()).ToDictionary(t => t.ProtocolTool.Name, t => t.ProtocolTool);

            foreach (var name in new[] { "create_chat", "update_chat", "delete_chat", "send_chat_test_message", "create_chat_telegram_invitation", "update_telegram_bot" })
            {
                var properties = tools[name].OutputSchema!.Value.GetProperty("properties");

                Assert.True(properties.TryGetProperty("nextSteps", out var nextSteps), $"{name} answers no next steps");

                // An array — written `[array, null]` where the member is absent on some answers.
                var types = nextSteps.GetProperty("type");
                var typeNames = types.ValueKind == JsonValueKind.Array
                    ? types.EnumerateArray().Select(type => type.GetString())
                    : [types.GetString()];

                Assert.Contains("array", typeNames);
                Assert.NotEmpty(AllDescriptions(nextSteps));
            }
        }


        // The words of every step that are the step's own, long enough to be no accident.
        private static IEnumerable<string> WordsOfTheGuide() =>
            HSMServer.Notifications.Chats.ChatSetupGuide.TelegramBot
                .Concat(HSMServer.Notifications.Chats.ChatSetupGuide.Slack)
                .Concat(HSMServer.Notifications.Chats.ChatSetupGuide.Mattermost)
                .Concat(HSMServer.Notifications.Chats.ChatSetupGuide.TelegramGroup)
                .Concat(HSMServer.Notifications.Chats.ChatSetupGuide.TelegramDirect)
                .SelectMany(step => step.Parts)
                .Select(part => part switch
                {
                    HSMServer.Notifications.Chats.ChatSetupPart.Plain { Value: var words } => words.Trim(),
                    HSMServer.Notifications.Chats.ChatSetupPart.Code { Value: var name } => name,
                    _ => string.Empty,
                })
                .Where(words => words.Length >= 12);


        private static IEnumerable<string> AllDescriptions(System.Text.Json.JsonElement schema)
        {
            if (schema.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in schema.EnumerateObject())
                {
                    if (property.Name == "description" && property.Value.ValueKind == JsonValueKind.String)
                        yield return property.Value.GetString()!;
                    else
                        foreach (var description in AllDescriptions(property.Value))
                            yield return description;
                }
            }
            else if (schema.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in schema.EnumerateArray())
                    foreach (var description in AllDescriptions(item))
                        yield return description;
            }
        }


        [Fact]
        public async Task Wire_LegacyProtocol_ToolSchemasAndWriteResultsStayUnwrapped()
        {
            // #1605, the Claude Code reproduction: a client that negotiates a
            // pre-2026-07-28 protocol version (Claude Code 2.1.316 negotiates
            // one) gets the SDK's legacy-wire transform on tools/list — a
            // non-object natural schema is wrapped into
            // {"type":"object","properties":{"result":<schema>}}. The write
            // tools' former Task<object> exported the permissive `true`, so
            // the wrapped document carried "result": true — valid JSON
            // Schema, but Claude Code accepts only OBJECT sub-schemas and
            // discarded the whole tools/list (0 tools, silently). With the
            // concrete McpWriteResult envelopes every natural schema is
            // object-shaped, so the transform passes them through untouched:
            // pin that EVERY tool's wire schema — root and each property
            // schema under it — is a JSON object on the legacy protocol too,
            // and that a write tools/call renders the envelope at the ROOT of
            // structuredContent (the former object-typed results arrived as
            // {"result": {...}} there, unlike the read tools).
            using var host = BuildHost();
            host.Start();

            var client = await ConnectAsync(host, "2025-06-18");
            await using (client)
            {
                // The pin is only meaningful if the negotiation actually
                // landed on the legacy version — a server counter-offer would
                // otherwise silently turn this into the modern-path check.
                Assert.Equal("2025-06-18", client.NegotiatedProtocolVersion);

                var tools = await client.ListToolsAsync();

                Assert.Equal(86, tools.Count);

                foreach (var tool in tools)
                {
                    var schema = tool.ProtocolTool.OutputSchema;

                    Assert.True(schema.HasValue, tool.ProtocolTool.Name);
                    Assert.True(schema.Value.ValueKind == JsonValueKind.Object &&
                                schema.Value.TryGetProperty("type", out var type) &&
                                type.GetString() == "object", tool.ProtocolTool.Name);

                    if (schema.Value.TryGetProperty("properties", out var properties))
                    {
                        foreach (var property in properties.EnumerateObject())
                        {
                            Assert.True(property.Value.ValueKind == JsonValueKind.Object,
                                $"{tool.ProtocolTool.Name}.{property.Name}");
                        }
                    }
                }

                // The result half of the bug: an applied write answers the
                // envelope DIRECTLY — `value` at the root, no `result`
                // wrapper, exactly like the read tools' DTOs.
                var applied = await client.CallToolAsync("create_sensor_ttl_policy",
                    new Dictionary<string, object>
                    {
                        ["sensorId"] = _sensorA.Id,
                        ["policy"] = new Dictionary<string, object>
                        {
                            ["interval"] = "00:30:00",
                            ["notification"] = new Dictionary<string, object> { ["template"] = "wire [$product]$path" },
                            ["destination"] = new Dictionary<string, object> { ["mode"] = "FromParent" },
                        },
                    });

                Assert.NotEqual(true, applied.IsError);
                Assert.True(applied.StructuredContent.HasValue);

                var appliedContent = applied.StructuredContent.Value;

                Assert.False(appliedContent.TryGetProperty("result", out _), "the legacy {\"result\": …} wrapper is back");
                Assert.True(appliedContent.TryGetProperty("value", out var value));
                Assert.Equal("00:30:00", value.GetProperty("interval").GetString());
                Assert.False(appliedContent.TryGetProperty("preview", out _));

                // And the dry-run arm of the same envelope: `preview` at the
                // root, `value` absent, nothing applied to the sensor.
                var preview = await client.CallToolAsync("create_sensor_ttl_policy",
                    new Dictionary<string, object>
                    {
                        ["sensorId"] = _sensorA.Id,
                        ["dryRun"] = true,
                        ["policy"] = new Dictionary<string, object>
                        {
                            ["interval"] = "01:00:00",
                            ["notification"] = new Dictionary<string, object> { ["template"] = "wire [$product]$path" },
                            ["destination"] = new Dictionary<string, object> { ["mode"] = "FromParent" },
                        },
                    });

                Assert.NotEqual(true, preview.IsError);
                Assert.True(preview.StructuredContent.HasValue);

                var previewContent = preview.StructuredContent.Value;

                Assert.False(previewContent.TryGetProperty("result", out _), "the legacy {\"result\": …} wrapper is back");
                Assert.False(previewContent.TryGetProperty("value", out _));
                Assert.True(previewContent.TryGetProperty("preview", out var previewArm));
                Assert.True(previewArm.GetProperty("dryRun").GetBoolean());

                // Exactly one sensor update rode the whole scenario — the
                // APPLIED write's; the dry run persisted nothing. (The
                // nothing-applied semantics beyond this are the unit suites'
                // pin — PoliciesMcpToolsTests, against the same harness; this
                // wire fact owns the transport shape.)
                _cache.Verify(c => c.UpdateSensorAsync(It.IsAny<Core.Cache.UpdateEntities.SensorUpdate>()),
                    Times.Once);
            }
        }


        [Fact]
        public async Task Wire_WithoutCredential_TheTransportIsRejectedBeforeAnyTool()
        {
            using var host = BuildHost();
            host.Start();

            // No Authorization header: the RequireAuthorization policy challenges
            // with the plain 401 before the SDK handler, so even initialize fails.
            var client = host.GetTestClient();
            var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri(client.BaseAddress, HsmMcp.EndpointPath),
                TransportMode = HttpTransportMode.StreamableHttp,
            }, client, NullLoggerFactory.Instance, ownsHttpClient: false);

            await Assert.ThrowsAnyAsync<Exception>(() => McpClient.CreateAsync(transport));

            _cache.Verify(c => c.GetProducts(), Times.Never);
        }


        [Fact]
        public async Task Wire_ReadOnlyToken_CannotReachAnyTool_NotEvenInitialize()
        {
            // Every MCP message (initialize included) is a POST, and the
            // management policy's method backstop rejects a read-only token
            // on unsafe methods — so the write surface cannot even be listed,
            // let alone called, with a read-only credential. The loose mock's
            // GetToken default (null) passes the backstop, so the ReadOnly
            // flag must be stubbed explicitly here.
            _tokens.Setup(t => t.GetToken(It.IsAny<string>()))
                .Returns(new ApiTokenInfo { OwnerUserId = _ownerId, ReadOnly = true });

            using var host = BuildHost();
            host.Start();

            await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(host));

            _cache.Verify(c => c.GetProducts(), Times.Never);
        }


        [Fact]
        public async Task Wire_TemplateWriteValidationErrors_NameTheField_AfterArgumentBinding()
        {
            // #1607: out-of-range enum values used to die in the SDK's argument
            // binder (JsonException on the byte fields) and a malformed path
            // regex in an unhandled RegexParseException — both masked into the
            // bare "An error occurred invoking 'create_alert_template'." with
            // NO field name. The int-bound enum fields and the eagerly compiled
            // path pattern bring both into the field-keyed validator through
            // the REAL wire (initialize -> tools/call -> SDK binder -> tool).
            _cache.Setup(c => c.GetSensors(It.IsAny<string>(), It.IsAny<HSMCommon.Model.SensorType?>(), It.IsAny<Guid?>()))
                .Returns(new List<Core.Model.BaseSensorModel>());

            using var host = BuildHost();
            host.Start();

            await using var client = await ConnectAsync(host);

            // Out-of-range sensorType: the binder accepts it, the validator
            // answers the field-keyed text (pre-#1607: the bare masked error).
            var sensorType = await client.CallToolAsync("create_alert_template",
                new Dictionary<string, object>
                {
                    ["template"] = new Dictionary<string, object>
                    {
                        ["name"] = $"t-{Guid.NewGuid():N}",
                        ["folderId"] = Guid.NewGuid(),
                        ["sensorType"] = 999,
                        ["paths"] = new[] { "*/cpu" },
                    },
                });

            Assert.True(sensorType.IsError);
            Assert.Contains("sensorType: Unknown sensor type 999.",
                Assert.IsType<TextContentBlock>(Assert.Single(sensorType.Content)).Text);

            // Malformed path regex: same channel, keyed under `paths`.
            var regex = await client.CallToolAsync("create_alert_template",
                new Dictionary<string, object>
                {
                    ["template"] = new Dictionary<string, object>
                    {
                        ["name"] = $"t-{Guid.NewGuid():N}",
                        ["folderId"] = Guid.NewGuid(),
                        ["sensorType"] = 1,
                        ["paths"] = new[] { "HSM Server Monitoring/([" },
                    },
                });

            Assert.True(regex.IsError);
            Assert.Contains("paths: Invalid path template",
                Assert.IsType<TextContentBlock>(Assert.Single(regex.Content)).Text);

            // #1607's aggregation acceptance: several mistakes of ONE request
            // ride the same field-keyed error text together.
            var combined = await client.CallToolAsync("create_alert_template",
                new Dictionary<string, object>
                {
                    ["template"] = new Dictionary<string, object>
                    {
                        ["name"] = "",
                        ["folderId"] = Guid.NewGuid(),
                        ["sensorType"] = 999,
                        ["paths"] = Array.Empty<string>(),
                    },
                });

            Assert.True(combined.IsError);
            var combinedText = Assert.IsType<TextContentBlock>(Assert.Single(combined.Content)).Text;
            Assert.Contains("name: The name is required.", combinedText);
            Assert.Contains("paths: At least one path template is required.", combinedText);
            Assert.Contains("sensorType: Unknown sensor type 999.", combinedText);

            // Nothing reached the cache — every call died in validation.
            _cache.Verify(c => c.AddAlertTemplateAsync(It.IsAny<Core.Model.AlertTemplateModel>(), It.IsAny<Core.TableOfChanges.InitiatorInfo>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }


        [Fact]
        public async Task Wire_GetJournalRecord_TheFanoutPageRidesTheFanoutArguments()
        {
            // #1688 review: get_journal_record's fanoutOffset/fanoutLimit
            // arguments must bind and reach the service through the real
            // wire — a renamed or dropped argument (an SDK binding drift)
            // would silently answer the DEFAULT page (the first 10 images).
            // One call walks BOTH arguments at once over a seeded 12-image
            // fan-out: a limit of 5 at offset 3 must answer exactly images
            // 3..7 with the honest fanoutTotal.
            const int images = 12;

            var changeSetId = Guid.NewGuid();
            var record = new HSMServer.Core.Model.JournalRecordModel(Guid.NewGuid(),
                Core.TableOfChanges.InitiatorInfo.AsUser("wire-journal-writer"))
            {
                Enviroment = "Alert template",
                PropertyName = "AlertTemplate:Create",
                Path = "wire-template",
                Kind = HSMServer.Core.Journal.JournalKinds.AlertTemplate,
                ChangeSetId = changeSetId.ToString(),
            };

            _journalServiceMock.Setup(s => s.GetRecord(It.IsAny<JournalKey>()))
                .Returns(record);
            _journalMock.Setup(j => j.Get(changeSetId)).Returns(new HSMServer.Core.ChangeSets.ChangeSetModel
            {
                Id = changeSetId,
                Author = "wire-journal-writer",
                AuthorType = Core.TableOfChanges.InitiatorType.User,
                CreatedAtUtc = DateTime.UtcNow,
                Entries =
                [
                    new HSMServer.Core.ChangeSets.ChangeSetEntry
                    {
                        Kind = HSMServer.Core.ChangeSets.ChangeSetEntryKind.AlertTemplate,
                        Operation = HSMServer.Core.ChangeSets.ChangeSetOperation.Create,
                        EntityId = Guid.NewGuid(),
                        ParentId = Guid.NewGuid(),
                        Path = "wire-template",
                        Fanout = Enumerable.Range(0, images).Select(i =>
                            new HSMServer.Core.ChangeSets.NodePolicyImage
                            {
                                NodeKind = HSMServer.Core.ChangeSets.ChangeSetNodeKind.Sensor,
                                NodeId = Guid.NewGuid(),
                                RootProductId = _productA.Id,
                                Path = $"wire/s{i}",
                            }).ToList(),
                    },
                ],
            });

            using var host = BuildHost();
            host.Start();

            await using var client = await ConnectAsync(host);

            var result = await client.CallToolAsync("get_journal_record", new Dictionary<string, object>
            {
                ["recordId"] = HSMServer.Model.ManagementApi.Journal.JournalRecordId.Of(record),
                ["fanoutOffset"] = 3,
                ["fanoutLimit"] = 5,
            });

            Assert.NotEqual(true, result.IsError);
            Assert.True(result.StructuredContent.HasValue);

            var entry = result.StructuredContent.Value
                .GetProperty("changeSet").GetProperty("entries")[0];

            // The honest total survives the page; the page itself is exactly
            // the [3, 3+5) window of the seeded fan-out — the default page
            // (10 images from 0) or an unbound render would fail both.
            Assert.Equal(images, entry.GetProperty("fanoutTotal").GetInt32());

            var page = entry.GetProperty("fanout");

            Assert.Equal(5, page.GetArrayLength());
            Assert.Equal("wire/s3", page[0].GetProperty("path").GetString());
            Assert.Equal("wire/s7", page[4].GetProperty("path").GetString());
        }


        private IHost BuildHost(Microsoft.Extensions.Logging.ILoggerProvider logs = null, bool configurationAsksForTrace = false)
        {
            const string SdkServer = "ModelContextProtocol.Server.McpServer";

            return Host.CreateDefaultBuilder()
                // Configuration that asks for the SDK's server at Trace: for every provider, and for the capturing one.
                .ConfigureAppConfiguration(configuration =>
                {
                    if (configurationAsksForTrace)
                        configuration.AddInMemoryCollection(new Dictionary<string, string>
                        {
                            [$"Logging:LogLevel:{SdkServer}"] = "Trace",
                            [$"Logging:{nameof(CapturingLoggerProvider)}:LogLevel:{HsmMcpServiceCollectionExtensions.McpLogCategory}"] = "Trace",
                        });
                })
                // The server's own setting (Program.cs): every level is passed on, the filters decide.
                .ConfigureLogging(logging =>
                {
                    if (logs is null)
                        return;

                    logging.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Trace);
                    logging.AddProvider(logs);

                    if (configurationAsksForTrace)
                        logging.AddFilter(SdkServer, Microsoft.Extensions.Logging.LogLevel.Trace);
                })
                // Development turns on ValidateScopes + ValidateOnBuild: a
                // root-scope resolution of the scoped SensorTreeReadService (or
                // any missing registration) fails the host instead of silently
                // handing out a wrong-lifetime instance.
                .UseEnvironment(Environments.Development)
                .ConfigureWebHost(web =>
                {
                    web.UseTestServer();
                    web.ConfigureServices(services =>
                    {
                        services.AddRouting();

                        services.AddAuthentication()
                            .AddHsmApiTokenScheme();
                        services.AddHsmApiTokenAuthorization();

                        services.AddHsmMcpServer();
                        services.AddScoped<SensorTreeReadService>();
                        services.AddScoped<AlertReadService>();
                        services.AddScoped<HSMServer.Model.ManagementApi.Chats.ChatsReadService>();
                        services.AddScoped<HSMServer.Model.ManagementApi.Folders.FoldersReadService>();
                        services.AddScoped<HSMServer.Model.ManagementApi.AlertSchedules.AlertScheduleAdministrationService>();
                        services.AddScoped<HSMServer.Model.ManagementApi.AlertTemplates.AlertTemplateAdministrationService>();
                        services.AddSingleton<HSMServer.Model.ManagementApi.Alerts.PolicyAdministrationService>();
                        // #1570: the undo-journal collaborators of the write
                        // services — a no-op journal (this host has no DB) and
                        // the real recorder/engine over the mocked managers.
                        services.AddSingleton(_journalMock.Object);
                        services.AddSingleton(_journalServiceMock.Object);
                        services.AddSingleton(_ => new HSMServer.Model.ManagementApi.ChangeSets.ChangeSetRecorder(
                            _journalMock.Object, _journalServiceMock.Object,
                            Microsoft.Extensions.Logging.Abstractions.NullLogger<HSMServer.Model.ManagementApi.ChangeSets.ChangeSetRecorder>.Instance));
                        services.AddScoped<HSMServer.Model.ManagementApi.ChangeSets.IChangeSetAdministrationService,
                            HSMServer.Model.ManagementApi.ChangeSets.ChangeSetAdministrationService>();
                        services.AddScoped<HSMServer.Model.ManagementApi.Journal.JournalAdministrationService>();

                        services.AddSingleton(_cache.Object);
                        services.AddSingleton(_authorization.Object);
                        services.AddSingleton(_schedules.Object);
                        services.AddSingleton(_chats.Object);
                        services.AddSingleton(_foldersManager.Object);
                        services.AddSingleton(_tokens.Object);
                        services.AddSingleton(_users.Object);
                        services.AddSingleton(_securityEvents.Object);
                        // #1831: the setup guide and the stored bot credential it names. The chat tools
                        // are one class, so calling the guide's tool constructs its neighbours too —
                        // their services are registered beside it.
                        services.AddScoped<HSMServer.Model.ManagementApi.Chats.ChatSetupGuideService>();
                        services.AddScoped<HSMServer.Model.ManagementApi.Chats.ChatAdministrationService>();
                        services.AddScoped<HSMServer.Model.ManagementApi.Chats.ChatWriteService>();
                        services.AddScoped<HSMServer.Model.ManagementApi.Chats.ChatVerificationService>();
                        services.AddSingleton(_config.Object);
                        services.AddSingleton(new Mock<HSMServer.Model.ManagementApi.Chats.IChatDelivery>().Object);
                        services.AddSingleton(new Mock<HSMServer.Notifications.Chats.IChatSensorUsageCalculator>().Object);
                        services.AddSingleton(new ApiTokensConfig { Enabled = true });
                        services.AddSingleton<ApiTokenInvalidAttemptLimiter>();
                        // #2042: the log catalog's engine over a model with no stored rows and no store.
                        services.AddSingleton(_ => new HSMServer.Core.ProductLogs.ProductLogsService(EmptyLogsDatabase(), _cache.Object,
                            _journalServiceMock.Object, null));
                        services.AddScoped(sp => new HSMServer.Model.ManagementApi.LogCatalog.LogCatalogReadService(_cache.Object,
                            _authorization.Object, sp.GetRequiredService<HSMServer.Core.ProductLogs.ProductLogsService>(), null, null, null));
                        // #2043: the product-logs tools over the same model, without a store.
                        services.AddScoped(sp => new HSMServer.Model.ManagementApi.ProductLogs.ProductLogsAdministrationService(
                            sp.GetRequiredService<HSMServer.Core.ProductLogs.ProductLogsService>(), new HSMServer.Model.ManagementApi.ProductLogs.ProductLogsStoreNames(),
                            new HSMServer.Core.ProductLogs.UnconfiguredLogStore(), new HSMServer.Core.ProductLogs.UnconfiguredLogStore(), _foldersManager.Object,
                            _authorization.Object, _users.Object));
                    });
                    web.Configure(app =>
                    {
                        app.UseRouting();

                        app.UseMiddleware<McpEndpointGuardMiddleware>();
                        app.UseAuthentication();
                        app.UseAuthorization();

                        app.UseEndpoints(endpoints => endpoints
                            .MapMcp(HsmMcp.EndpointPath)
                            .RequireAuthorization(HsmApiTokenDefaults.ManagementPolicy));
                    });
                })
                .Build();
        }


        private static HSMServer.Core.DataLayer.IDatabaseCore EmptyLogsDatabase()
        {
            var database = new Mock<HSMServer.Core.DataLayer.IDatabaseCore>();

            database.Setup(d => d.GetAllProductLogs()).Returns(new HSMDatabase.AccessManager.DatabaseEntities.ProductLogs.ProductLogsRows<
                HSMDatabase.AccessManager.DatabaseEntities.ProductLogs.ProductLogsEntity>([], []));
            database.Setup(d => d.GetAllLogProductTypes()).Returns(new HSMDatabase.AccessManager.DatabaseEntities.ProductLogs.ProductLogsRows<
                HSMDatabase.AccessManager.DatabaseEntities.ProductLogs.LogProductTypeEntity>([], []));
            database.Setup(d => d.GetAllFolderLogTenants()).Returns(new HSMDatabase.AccessManager.DatabaseEntities.ProductLogs.ProductLogsRows<
                HSMDatabase.AccessManager.DatabaseEntities.ProductLogs.FolderLogTenantEntity>([], []));
            database.Setup(d => d.GetAllLogTypeSensors()).Returns(new HSMDatabase.AccessManager.DatabaseEntities.ProductLogs.ProductLogsRows<
                HSMDatabase.AccessManager.DatabaseEntities.ProductLogs.LogTypeSensorsEntity>([], []));
            database.Setup(d => d.GetAllLogTypeQueries()).Returns(new HSMDatabase.AccessManager.DatabaseEntities.ProductLogs.ProductLogsRows<
                HSMDatabase.AccessManager.DatabaseEntities.ProductLogs.LogTypeQueriesEntity>([], []));

            return database.Object;
        }


        private async Task<McpClient> ConnectAsync(IHost host, string protocolVersion = null)
        {
            var httpClient = host.GetTestClient();
            httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _credential);

            var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri(httpClient.BaseAddress, HsmMcp.EndpointPath),
                TransportMode = HttpTransportMode.StreamableHttp,
            }, httpClient, NullLoggerFactory.Instance, ownsHttpClient: false);

            return await McpClient.CreateAsync(transport,
                protocolVersion is null ? null : new McpClientOptions { ProtocolVersion = protocolVersion });
        }


    }
}
