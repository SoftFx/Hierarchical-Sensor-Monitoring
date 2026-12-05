using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HSMServer.Core.ProductLogs.Host
{
    /// <summary>
    /// The host configuration of one agent, as the Linux agent's root helper takes it in (<c>host_config.rs</c>,
    /// <c>/var/lib/hsm-linux-probe/product-logs/host-configuration.json</c>): <c>{version, files: [{name, version, spec}],
    /// secrets}</c>. Each <c>spec</c> is the structure of <c>schema::FileSpec</c>, never Vector configuration: the helper
    /// renders Vector's files from it. <see cref="Secrets"/> are the store's write logins for Vector's <c>file</c> secret
    /// backend; they never appear in <see cref="ToString"/>.
    /// </summary>
    public sealed class HostConfiguration
    {
        private static readonly JsonSerializerOptions Compact = new() { WriteIndented = false };


        public required string Version { get; init; }

        public required IReadOnlyList<HostConfigurationFile> Files { get; init; }

        public required IReadOnlyDictionary<string, string> Secrets { get; init; }


        /// <summary>The JSON the agent receives (camelCase), files in their order and secrets sorted by key.</summary>
        public JsonObject ToJsonObject() => new()
        {
            ["version"] = Version,
            ["files"] = new JsonArray([.. Files.Select(f => (JsonNode)new JsonObject
            {
                ["name"] = f.Name,
                ["version"] = f.Version,
                ["spec"] = f.Spec.DeepClone(),
            })]),
            ["secrets"] = new JsonObject(Secrets.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, (JsonNode)p.Value))),
        };

        public string ToJson() => ToJsonObject().ToJsonString(Compact);

        // Never the secret values.
        public override string ToString() => $"host configuration {Version}: {string.Join(", ", Files.Select(f => f.Name))}; secrets {string.Join(", ", Secrets.Keys.Order(StringComparer.Ordinal))}";
    }


    /// <summary>One file of the host configuration: its name (<c>&lt;name&gt;.json</c>), the version it was generated with, and its spec.</summary>
    public sealed record HostConfigurationFile(string Name, string Version, JsonObject Spec);


    /// <summary>What became of one log source of the product in the host configuration.</summary>
    public sealed record HostSourceEntry(string SourceId, LogSourceKind Kind, bool FromProductType, string ComponentId, string FileName, string Skipped)
    {
        public bool Included => Skipped is null;
    }


    public enum HostCompositionOutcome : byte
    {
        Composed = 0,

        // The store is off: no host configuration exists (the agents are told nothing).
        StoreOff = 1,

        // Nothing to send: the product's logs are not in use (no type, log name or source of its own).
        NothingToSend = 2,

        // A row or a login it needs cannot be read, or the result would be refused by the agent: the agents keep what they
        // have and the reason is shown.
        Refused = 3,
    }


    /// <summary>The composition of one product's host configuration: the configuration, or why there is none.</summary>
    public sealed record HostComposition(HostCompositionOutcome Outcome, HostConfiguration Configuration, string Reason, IReadOnlyList<HostSourceEntry> Sources)
    {
        public static HostComposition StoreOff { get; } = new(HostCompositionOutcome.StoreOff, null, "No log store is configured.", []);

        public static HostComposition Refuse(string reason, IReadOnlyList<HostSourceEntry> sources = null) =>
            new(HostCompositionOutcome.Refused, null, reason, sources ?? []);

        public static HostComposition Nothing(string reason) => new(HostCompositionOutcome.NothingToSend, null, reason, []);

        public string Version => Configuration?.Version;
    }
}
