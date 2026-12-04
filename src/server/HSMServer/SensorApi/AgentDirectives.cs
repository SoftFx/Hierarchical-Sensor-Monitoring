using HSMServer.Core.Model;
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

        // In the order they are sent.
        private static readonly string[] _knownSensorGroups = ["computer", "system", "disk", "network", "module", "process"];


        // The directives for an agent that stated `agentVersion`, whose key belongs to `product`
        // (null when the caller is not known), in the order they are sent. Empty for a client that
        // stated no version or is not known.
        public List<string> For(string agentVersion, ProductModel product)
        {
            if (string.IsNullOrEmpty(agentVersion) || product is null)
                return [];

            var directives = new List<string>(_knownSensorGroups.Length);

            foreach (var group in _knownSensorGroups)
                directives.Add($"{(product.DisabledSensorGroups.Contains(group) ? "sensor-disable" : "sensor-enable")}:{group}");

            return directives;
        }
    }
}
