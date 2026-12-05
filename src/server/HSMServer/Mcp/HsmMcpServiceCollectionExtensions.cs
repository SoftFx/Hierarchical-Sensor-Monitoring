using HSMServer.ServerConfiguration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

namespace HSMServer.Mcp
{
    // The MCP server registration in one place (#1391), the
    // HsmApiTokenServiceCollectionExtensions pattern: the endpoint mapping and
    // the guards stay with Program.cs/ApplicationServiceExtensions, the server +
    // tool wiring lives here so the surface is unit-testable in isolation (see
    // HsmMcpServerRegistrationTests).
    public static class HsmMcpServiceCollectionExtensions
    {
        public const string McpLogCategory = "ModelContextProtocol";

        public static IServiceCollection AddHsmMcpServer(this IServiceCollection services)
        {
            // The tools resolve the caller through the ambient HTTP context
            // (McpToolContext), which holds only while every tools/call executes
            // INLINE within its POST — see the stateless pin below.
            services.AddHttpContextAccessor();

            // The SDK writes whole JSON-RPC messages (tool arguments and results: a rules preview's lines among them, #2043)
            // through its "...Sensitive" log variants whenever its logger is enabled at Trace, at any level the variant has.
            // Information and above only: its logger is then never enabled at Trace, and it writes the variants without them.
            services.AddLogging(logging => logging.AddFilter(McpLogCategory, LogLevel.Information));

            return services.AddMcpServer(options =>
                {
                    options.ServerInfo = new Implementation
                    {
                        Name = "HSMServer",
                        Title = "HSM monitoring server",
                        Version = ServerConfig.Version,
                    };
                })
                // Statelessly hosted Streamable HTTP: every tool call runs
                // inline in its own POST and holds no session state (read
                // tools render from the live managers; write tools delegate
                // to the same administration services as REST), so no
                // session affinity is needed. Set explicitly (the 2.2.0
                // default is stateless since the 2026-07-28 protocol
                // revision, but an SDK default change would otherwise
                // silently degrade every tool call); pinned by
                // HsmMcpServerRegistrationTests.
                .WithHttpTransport(options => options.Stateless = true)
                .WithTools<SensorTreeMcpTools>()
                .WithTools<ProductsMcpTools>()
                .WithTools<AccessKeysMcpTools>()
                .WithTools<AgentInstallerMcpTools>()
                .WithTools<AlertsMcpTools>()
                .WithTools<JournalMcpTools>()
                .WithTools<ChatsMcpTools>()
                .WithTools<FoldersMcpTools>()
                .WithTools<PoliciesMcpTools>()
                .WithTools<SensorMuteMcpTools>()
                .WithTools<SensorDeletionMcpTools>()
                .WithTools<SensorMoveMcpTools>()
                .WithTools<LargeFilesMcpTools>()
                .WithTools<TelegramBotMcpTools>()
                .WithTools<ProductLogsMcpTools>()
                .WithTools<LogCatalogMcpTools>()
                .Services;
        }
    }
}
