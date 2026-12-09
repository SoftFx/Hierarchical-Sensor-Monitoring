using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using HSMServer.Mcp;
using HSMServer.Model.ManagementApi.SensorTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;
using Xunit;

namespace HSMServer.Core.Tests.Mcp
{
    // The MCP wiring itself (#1391): the registration must surface EXACTLY the
    // spec tools — the read-only set plus the phase-2 write tools (schemas built by the SDK — a bad tool
    // signature throws at registration, so this also proves the signatures are
    // constructible), the server identity, and the camelCase wire casing shared
    // with REST. The endpoint-level authorization (MapMcp + RequireAuthorization)
    // is routing configuration and stays a documented residual — see
    // aicontext/features/server/mcp/tests.md.
    public class HsmMcpServerRegistrationTests
    {
        [Fact]
        public void AddHsmMcpServer_RegistersExactlyTheSpecTools()
        {
            using var provider = new ServiceCollection().AddHsmMcpServer().BuildServiceProvider();

            var names = provider.GetRequiredService<IEnumerable<McpServerTool>>()
                .Select(tool => tool.ProtocolTool.Name)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToList();

            Assert.Equal(
            [
                "add_product_log_name",
                "create_access_key",
                "create_alert_schedule",
                "create_alert_template",
                "create_chat",
                "create_chat_telegram_invitation",
                "create_log_product_type",
                "create_product",
                "create_sensor_policy",
                "create_sensor_ttl_policy",
                "delete_access_key",
                "delete_alert_schedule",
                "delete_alert_template",
                "delete_chat",
                "delete_log_product_type",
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
                "get_folder_log_tenant",
                "get_journal_record",
                "get_large_file",
                "get_log_catalog",
                "get_log_masking_rules",
                "get_log_product_type",
                "get_log_product_type_queries",
                "get_log_product_type_sensors",
                "get_log_store",
                "get_log_volumes",
                "get_node",
                "get_product_log_host_rules",
                "get_product_log_hosts",
                "get_product_log_modules",
                "get_product_log_sensors",
                "get_product_logs",
                "get_sensor",
                "get_sensor_history",
                "get_telegram_bot",
                "list_access_keys",
                "list_alert_schedules",
                "list_alert_templates",
                "list_chats",
                "list_folders",
                "list_journal_records",
                "list_log_hosts",
                "list_log_names",
                "list_log_product_types",
                "list_products",
                "list_sensor_policies",
                "list_sensor_ttl_policies",
                "list_store_log_names",
                "move_sensors",
                "mute_sensor",
                "preview_log_deletion",
                "preview_log_product_type_rules",
                "release_orphaned_log_names",
                "remove_product_log_name",
                "remove_reported_product_log_module",
                "remove_sensor_alias",
                "rollback_journal_record",
                "send_chat_test_message",
                "set_folder_log_tenant",
                "set_log_masking_rules",
                "set_log_product_type_modules",
                "set_log_product_type_queries",
                "set_log_product_type_rules",
                "set_log_product_type_sensors",
                "set_log_product_type_sources",
                "set_product_log_modules",
                "set_product_log_sources",
                "set_product_log_type",
                "unmute_sensor",
                "update_access_key",
                "update_alert_schedule",
                "update_alert_template",
                "update_chat",
                "update_log_product_type",
                "update_sensor_policy",
                "update_sensor_ttl_policy",
                "update_telegram_bot",
            ], names);
        }

        [Fact]
        public void AddHsmMcpServer_IdentifiesTheServer()
        {
            using var provider = new ServiceCollection().AddHsmMcpServer().BuildServiceProvider();

            var serverInfo = provider.GetRequiredService<IOptions<ModelContextProtocol.Server.McpServerOptions>>()
                .Value.ServerInfo;

            Assert.Equal("HSMServer", serverInfo.Name);
            Assert.False(string.IsNullOrEmpty(serverInfo.Version));
        }

        [Fact]
        public void AddHsmMcpServer_PinsStatelessHttpTransport()
        {
            // The tools resolve the caller through the ambient HTTP context
            // (McpToolContext), which holds only while a tools/call executes
            // INLINE within its POST — the stateless mode. The SDK 2.2.0
            // default is stateless (since the 2026-07-28 protocol revision),
            // but an SDK default change would otherwise silently degrade every
            // tool call to the backstop error; pinned here like the camelCase
            // pin below, so SDK drift fails a test instead.
            using var provider = new ServiceCollection().AddHsmMcpServer().BuildServiceProvider();

            var transport = provider.GetRequiredService<IOptions<HttpServerTransportOptions>>().Value;

            Assert.True(transport.Stateless);
        }

        [Fact]
        public void AddHsmMcpServer_OptsEveryToolIntoStructuredContent()
        {
            // #1553: the read-DTO documentation reaches agents only through
            // the tools/list OUTPUT schemas, which the SDK emits solely for
            // tools with UseStructuredContent — a dropped flag on any one
            // tool silently returns that tool's agent-facing docs to
            // Swagger/IDE only. Pin the opt-in on the registration itself (no
            // host needed): every spec tool carries an output schema, and
            // each is a plain type:"object" document (every return type is a
            // non-nullable record/class), so the legacy-wire {"result": ...}
            // wrapping never applies whatever protocol version a client
            // negotiates. The wire twin (HsmMcpWireTests) pins the same on
            // the tools/list response and the documentation riding it.
            //
            // #1605: the strictness itself is load-bearing now. The write
            // tools used to return Task<object>, whose permissive `true`
            // schema the SDK's legacy-wire compatibility wrapped into
            // {"type":"object","properties":{"result":true},"required":...}
            // — valid JSON Schema, but Claude Code accepts only OBJECT
            // sub-schemas under properties and discards the whole tools/list
            // (0 tools, the connection still reports "connected"). The write
            // tools return the concrete McpWriteResult<T> envelope since, so
            // this regression walk demands: every schema root is a plain
            // type:"object" document AND every property schema inside it is
            // an object — a boolean (or otherwise non-object) sub-schema
            // anywhere fails with the tool and property named.
            using var provider = new ServiceCollection().AddHsmMcpServer().BuildServiceProvider();

            var tools = provider.GetRequiredService<IEnumerable<McpServerTool>>().ToList();

            Assert.Equal(86, tools.Count);
            Assert.All(tools, tool =>
            {
                var schema = tool.ProtocolTool.OutputSchema;

                Assert.True(schema.HasValue, tool.ProtocolTool.Name);
                Assert.True(schema.Value.ValueKind == JsonValueKind.Object &&
                            schema.Value.TryGetProperty("type", out var type) &&
                            type.ValueKind == JsonValueKind.String &&
                            type.GetString() == "object", tool.ProtocolTool.Name);

                if (schema.Value.TryGetProperty("properties", out var properties))
                {
                    foreach (var property in properties.EnumerateObject())
                    {
                        Assert.True(property.Value.ValueKind == JsonValueKind.Object,
                            $"{tool.ProtocolTool.Name}.{property.Name}");
                    }
                }
            });
        }

        [Fact]
        public void ToolResults_RenderCamelCase_UnderTheSdkDefaultOptions()
        {
            // The SDK's documented default enables JsonSerializerDefaults.Web;
            // this pins that the tool result records — and hence the shared REST
            // DTOs — render camelCase under it, keeping the two transports'
            // JSON keys identical (an SDK default change fails here instead of
            // silently diverging the surfaces).
            var summary = JsonSerializer.Serialize(new McpSensorSummary
            {
                Id = Guid.NewGuid(),
                Path = "alpha/eth0",
                Type = "Double",
                Status = "Ok",
                Unit = "%",
            }, McpJsonUtilities.DefaultOptions);

            Assert.Contains("\"id\"", summary);
            Assert.Contains("\"path\"", summary);
            Assert.DoesNotContain("\"Path\"", summary);

            var envelope = JsonSerializer.Serialize(new McpSensorsResult
            {
                Sensors = [],
                TotalFound = 3,
            }, McpJsonUtilities.DefaultOptions);

            Assert.Contains("\"sensors\"", envelope);
            Assert.Contains("\"totalFound\"", envelope);
            Assert.DoesNotContain("\"TotalFound\"", envelope);

            var chats = JsonSerializer.Serialize(new McpChatsResult
            {
                Chats = [],
                TotalFound = 1,
            }, McpJsonUtilities.DefaultOptions);

            Assert.Contains("\"chats\"", chats);
            Assert.Contains("\"totalFound\"", chats);
            Assert.DoesNotContain("\"TotalFound\"", chats);

            var deleted = JsonSerializer.Serialize(new McpDeletedResult { Id = Guid.NewGuid() },
                McpJsonUtilities.DefaultOptions);

            Assert.Contains("\"id\"", deleted);
            Assert.DoesNotContain("\"Id\"", deleted);
        }

        [Fact]
        public void ItemDtos_RenderTheSamePropertyKeys_OnMcpAndMvcJsonOptions()
        {
            // The parity claim needs pinning beyond CASING: DefaultIgnoreCondition
            // decides whether a null lastValue/unit/status/parent appears as null
            // or is OMITTED. Writing this pin (#1392 review, round 5) exposed the
            // actual contract: the SDK's McpJsonUtilities.DefaultOptions set
            // WhenWritingNull, MVC's Web defaults write explicit nulls — so an
            // item DTO's null members are ABSENT on MCP and PRESENT-as-null on
            // REST (absent ≡ null for any JSON consumer; the two options cannot
            // be aligned without mutating the SDK-owned options the protocol
            // envelope itself serializes through, or changing the shipped REST
            // wire). Pin both key sets EXACTLY: an SDK default change, a DTO
            // edit, or an MVC options change that shifts either shape fails
            // here instead of silently diverging the surfaces.
            var mvcOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                NumberHandling = JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.AllowNamedFloatingPointLiterals,
            };

            var sensor = new SensorDto { Id = Guid.NewGuid(), Path = "alpha/eth0" };

            var mcpKeys = KeysOf(JsonSerializer.Serialize(sensor, McpJsonUtilities.DefaultOptions));
            var mvcKeys = KeysOf(JsonSerializer.Serialize(sensor, mvcOptions));

            // MCP: only the non-null members travel (WhenWritingNull).
            Assert.Equal(["creationDate", "id", "path"], [.. mcpKeys.Order()]);

            // REST: the full shape, null members included.
            Assert.Equal(
            [
                "aliases", "creationDate", "description", "endOfMuting", "enumOptions", "id", "lastUpdate",
                "lastValue", "name", "parent", "path", "product", "state", "status", "type", "unit",
            ], [.. mvcKeys.Order()]);
        }

        private static List<string> KeysOf(string json)
        {
            using var document = JsonDocument.Parse(json);

            return [.. document.RootElement.EnumerateObject().Select(property => property.Name)];
        }
    }
}
