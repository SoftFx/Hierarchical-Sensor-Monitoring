using System.Collections.Generic;
using System.Linq;
using HSMDatabase.AccessManager.DatabaseEntities.ProductLogs;
using HSMServer.Core.Model;
using HSMServer.Core.TableOfChanges;

namespace HSMServer.Core.ProductLogs
{
    /// <summary>
    /// The template of the agents' own logs (#2034): every server has it without anybody creating it, and a product whose
    /// agent reports its log folder gets it when nothing else says how the product's logs are read. An ordinary template
    /// otherwise: edited, copied and deleted like any other, never written again by the server.
    /// </summary>
    public sealed partial class ProductLogsService
    {
        public const string AgentTemplateName = "HSM Agent" + ProductLogsValidator.TemplateSuffix;

        /// <summary>The module both agents report their own log folder under (agent_runtime.cpp, probe.rs).</summary>
        public const string AgentModuleName = "agent";

        /// <summary>The module of the computer's own log in the agents' template.</summary>
        public const string SystemModuleName = "system";

        private const string AgentLogStart = @"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}(\|| \[)";

        // The Windows agent writes the computer's local time without a zone: Vector reads it in that computer's zone.
        private const string AgentLogVrl =
            """
            # Linux agent:   2026-12-20 10:00:00|INFO| text    (UTC)
            # Windows agent: 2026-12-20 10:00:00 [INFO] text   (the computer's time)
            text = string(.message) ?? ""
            line = parse_regex(text, r'(?s)^(?P<time>.{19})(?:\|| \[)(?P<level>[A-Z]+)(?:\||\]) ?(?P<text>.*)$') ?? {}
            if line.level != null {
              time = string(line.time) ?? ""
              .timestamp = if match(text, r'^.{19}\|') {
                parse_timestamp(time + " +0000", "%Y-%m-%d %H:%M:%S %z") ?? .timestamp
              } else {
                parse_timestamp(time, "%Y-%m-%d %H:%M:%S") ?? .timestamp
              }
              .level = downcase(string(line.level) ?? "")
              .message = line.text
            }
            """;

        private bool _agentTemplateCreated;


        /// <summary>
        /// The template as a server first creates it: the module "agent" read from the folder it reports, and the module
        /// "system", the computer's own log.
        /// </summary>
        public static LogProductType AgentTemplate()
        {
            var module = new LogTemplateModule(AgentModuleName, false, null, [new LogTemplateSource(null, "log", "*.log", AgentLogStart, AgentLogVrl)]);

            var template = WithModule(new LogProductType { Name = AgentTemplateName, Description = "The HSM agent's own log and the computer's" }, null, module).Value;

            return WithModule(template, null, new LogTemplateModule(SystemModuleName, false, null, [], true)).Value;
        }

        // Once for a server, when it first starts with this feature: a template an administrator changed or deleted later
        // stays as they left it. A template of that name they made before is theirs.
        private void CreateAgentTemplate()
        {
            if (_agentTemplateCreated || _unreadableRows.Contains(LogSettingsRowKey) || _unreadableRows.Contains(TypeRowKey(AgentTemplateName)))
                return;

            if (!_types.ContainsKey(AgentTemplateName))
            {
                if (!SaveType(AgentTemplate(), InitiatorInfo.AsSystemInfo("built-in template"), [new("Product type", "", AgentTemplateName)]).Success)
                    return;
            }

            _agentTemplateCreated = TryWrite(() => _database.PutLogSettings(LogSettings(_globalMasking, _globalMaskingRevision, true, _serverTemplateCreated)),
                "The creation of the agent's template could not be recorded");
        }

        private static LogSettingsEntity LogSettings(IReadOnlyList<LogMaskingRule> masking, long revision, bool agentTemplateCreated, bool serverTemplateCreated) => new()
        {
            MaskingRules = [.. masking.Select(ProductLogsEntityMapper.ToEntity)],
            Revision = revision,
            AgentTemplateCreated = agentTemplateCreated,
            ServerTemplateCreated = serverTemplateCreated,
        };

        // Whether the first report of the product's agent gives the product the agent's template: it has none, and no other
        // module of it is read. Decided by that report once (ProductLogs.AgentTemplateDecided), so it does not change when
        // a module appears later, and whatever an administrator chooses afterwards stays.
        private static bool TakesAgentTemplate(ProductLogs model) =>
            model.ProductType is null && model.ModuleContainers.Count == 0 && model.ModuleFolders.All(row => row.Module == AgentModuleName);

        private void GiveAgentTemplate(ProductModel product)
        {
            if (!_types.ContainsKey(AgentTemplateName))
                return;

            var given = SetProductType(product.Id, AgentTemplateName, InitiatorInfo.AsSystemInfo("the agent reports its logs"));

            if (!given.Success)
                _logger.Warn($"The product '{product.DisplayName}' did not get the template '{AgentTemplateName}': " +
                             (given.Message ?? string.Join(" ", (given.Errors ?? new Dictionary<string, string[]>()).SelectMany(e => e.Value))));
        }
    }
}
