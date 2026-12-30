using System;
using System.Collections.Generic;
using System.Linq;
using HSMCommon.Constants;
using HSMServer.Core.Model;
using HSMServer.Core.TableOfChanges;

namespace HSMServer.Core.ProductLogs
{
    /// <summary>
    /// The template of this server's own log (#2034, owner 2026-12-29): every server has it, and its self-monitoring product
    /// uses it, without anybody setting it up. An ordinary template otherwise, as the agents' one is.
    /// </summary>
    public sealed partial class ProductLogsService
    {
        public const string ServerTemplateName = "HSM Server" + ProductLogsValidator.TemplateSuffix;

        public const string ServerModuleName = "server";

        /// <summary>The container of the server in the compose files HSM ships.</summary>
        public const string ServerContainerName = "hsm-server";

        // One JSON object a line: the target "console" of the server's nlog.config, on with Logs__Console=true.
        private const string ServerLogVrl =
            """
            if strip_whitespace(string(.message) ?? "") == "" { abort }
            .level = "info"
            p = object(parse_json(string(.message) ?? "") ?? {}) ?? {}
            if p.message != null || p.exception != null {
              l = downcase(string(p.level) ?? "info")
              .level = if l == "warn" { "warning" } else if l == "fatal" { "critical" } else if l == "trace" { "debug" } else { l }
              .message = p.message || p.exception
              .logger = p.logger
              .exception = p.exception
              .trace_id = p.trace_id
              . = compact(.)
            } else if match(string(.message) ?? "", r'^(Unhandled exception|\s+at )') {
              # A crash of the runtime itself is plain text, and so is each line of its stack.
              .level = "critical"
            }
            # Docker's and the reader's own fields: the module says which container it was.
            del(.label)
            del(.container_id)
            del(.container_created_at)
            del(.image)
            del(.stream)
            del(.source_type)
            """;

        private const string ServerTemplateDescription = "The HSM server's own log";

        // The template was made and given (or the product had its own way): neither is done again.
        private bool _serverTemplateCreated;


        /// <summary>The template as a server first creates it: the module "server", read from the server's container.</summary>
        public static LogProductType ServerTemplate()
        {
            var type = WithModule(new LogProductType { Name = ServerTemplateName, Description = ServerTemplateDescription }, null,
                new LogTemplateModule(ServerModuleName, true, ServerContainerName, [new LogTemplateSource(null, null, null, null, ServerLogVrl)])).Value;

            return type with { Modules = [.. type.Modules.Select(m => m with { DefaultContainer = m.DefaultContainer with { EnteredAt = DateTime.UtcNow } })] };
        }

        // Once for a server, as the agents' template: what an administrator changes, deletes or chooses later stays.
        private void CreateServerTemplate()
        {
            if (_serverTemplateCreated || _unreadableRows.Contains(LogSettingsRowKey) || _unreadableRows.Contains(TypeRowKey(ServerTemplateName)))
                return;

            if (_types.TryGetValue(ServerTemplateName, out var existing))
            {
                // An administrator's template that had the name before: not this one, so nobody is given it.
                if (existing.Description != ServerTemplateDescription)
                    return;
            }
            else if (!SaveType(ServerTemplate(), InitiatorInfo.AsSystemInfo("built-in template"), [new("Product type", "", ServerTemplateName)]).Success)
                return;

            // Refused (the product's row cannot be read, say): tried again at the next start.
            if (_cache.GetProducts().FirstOrDefault(IsSelfMonitoring) is { } product && !GiveServerTemplate(product))
                return;

            _serverTemplateCreated = TryWrite(() => _database.PutLogSettings(LogSettings(_globalMasking, _globalMaskingRevision, _agentTemplateCreated, true)),
                "The creation of the server's template could not be recorded");
        }

        // The self-monitoring product gets the template when nothing else says how its logs are read. A new server makes
        // the product after this service has started: it gets the template then. False when the write was refused.
        private bool GiveServerTemplate(ProductModel product)
        {
            if (!_types.ContainsKey(ServerTemplateName) || ModelOf(product) is not { ProductType: null, Sources.Count: 0, ModuleFolders.Count: 0, ModuleContainers.Count: 0 })
                return true;

            var given = SetProductType(product.Id, ServerTemplateName, InitiatorInfo.AsSystemInfo("the server's own log"));

            if (!given.Success)
                _logger.Warn($"The product '{product.DisplayName}' did not get the template '{ServerTemplateName}': " +
                             (given.Message ?? string.Join(" ", (given.Errors ?? new Dictionary<string, string[]>()).SelectMany(e => e.Value))));

            return given.Success;
        }

        private static bool IsSelfMonitoring(ProductModel product) =>
            product.IsRoot && product.DisplayName == CommonConstants.SelfMonitoringProductName;
    }
}
