using HSMServer.Core.Model;
using HSMServer.Core.ProductLogs.Host;
using System.Collections.Generic;

namespace HSMServer.SensorApi
{
    // The server directives an agent gets (#1198), computed in one place for both transports:
    // the HTTP routes put them into X-Hsm-Directive response headers, the collector session
    // pushes them as frames (#1660 step 5). A directive is one line, "name:argument".
    //
    // Who gets them: a client that states its agent version (X-Agent-Version), which is how a
    // directive-aware agent identifies itself. Ordinary collectors state none and get nothing.
    //
    // What they are: the full desired state, not events — the state of every known sensor group,
    // enabled or disabled, so that switching a group back on in the UI reaches the agent too. The
    // agent ignores a directive that changes nothing.
    public sealed class AgentDirectives
    {
        public const string Header = "X-Hsm-Directive";
        public const string AgentVersionHeader = "X-Agent-Version";

        // The system the agent runs on (#2040, part W2): "linux" or "windows"; missing means linux.
        // It picks the host log configuration whose version the log directive names.
        public const string AgentPlatformHeader = HostPlatforms.Header;

        // In the order they are sent.
        private static readonly string[] _knownSensorGroups = ["computer", "system", "disk", "network", "module", "process"];


        private readonly HostLogConfigurationService _logs;


        // `logs` is null where product logs are not registered: no log directive then.
        public AgentDirectives(HostLogConfigurationService logs = null)
        {
            _logs = logs;
        }


        // The directives for an agent that stated `agentVersion`, whose key belongs to `product`
        // (null when the caller is not known), in the order they are sent. Empty for a client that
        // stated no version or is not known. Given the caller's `key`, the last one names its host
        // log configuration (#2038): "log-configuration:<version>", or "log-configuration:none"
        // when it has nothing to ship; none at all while the store is off or the configuration is
        // refused, so that the agent keeps what it has. The version is the one of the configuration
        // for `agentPlatform` (the X-Agent-Platform header: missing or empty means linux); an agent
        // that states a platform the server does not know gets no log directive.
        public List<string> For(string agentVersion, ProductModel product, AccessKeyModel key = null, string agentPlatform = null)
        {
            if (string.IsNullOrEmpty(agentVersion) || product is null)
                return [];

            var directives = new List<string>(1 + _knownSensorGroups.Length);

            foreach (var group in _knownSensorGroups)
                directives.Add($"{(product.DisabledSensorGroups.Contains(group) ? "sensor-disable" : "sensor-enable")}:{group}");

            if (key is not null && HostPlatforms.TryParse(agentPlatform, out var platform) && _logs?.DirectiveFor(key, platform, agentVersion) is { } logConfiguration)
                directives.Add($"{HostLogConfigurationService.Directive}:{logConfiguration}");

            return directives;
        }
    }
}
