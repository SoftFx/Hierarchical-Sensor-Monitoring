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
    /// secrets, knownSources}</c>. Each <c>spec</c> is the structure of <c>schema::FileSpec</c>, never Vector configuration: the helper
    /// renders Vector's files from it. <see cref="Secrets"/> are the store's write logins for Vector's <c>file</c> secret
    /// backend; they never appear in <see cref="ToString"/>. <see cref="KnownSources"/> (#2102) are the component ids of
    /// the product's sources the host does not run now; the agent keeps their read positions.
    /// </summary>
    public sealed class HostConfiguration
    {
        private static readonly JsonSerializerOptions Compact = new() { WriteIndented = false };


        /// <summary>
        /// The version of the body without <c>knownSources</c>, for an older agent: of the file names and versions and the
        /// secrets, as before #2102.
        /// </summary>
        public required string Version { get; init; }

        /// <summary>
        /// The version of the body with <c>knownSources</c> (#2102): of the files, the known sources and the secrets, never
        /// <see cref="Version"/>. A directive names the version of the body the agent would be served, so an agent upgraded
        /// to one that takes the field, or downgraded from it, sees a version it has not applied and fetches again.
        /// </summary>
        public string KnownSourcesVersion { get; init; }

        public required IReadOnlyList<HostConfigurationFile> Files { get; init; }

        public required IReadOnlyDictionary<string, string> Secrets { get; init; }

        /// <summary>
        /// The component ids (<c>src-&lt;key&gt;</c>) of the product's sources that are stored but not in <see cref="Files"/>:
        /// switched off, switched off from the product type, or skipped for a reason (a retention, a check, the other
        /// platform's source). The agent removes the read positions of a source it neither runs nor finds here (#2102), so a
        /// source switched off and on again reads on where it stopped. Sorted, without duplicates.
        /// </summary>
        public IReadOnlyList<string> KnownSources { get; init; } = [];


        /// <summary>
        /// Whether the agent parses <c>knownSources</c>: the Linux agent from 0.18.3, the Windows agent from 0.9.3. An
        /// older agent refuses a host configuration with a field it does not know (<c>deny_unknown_fields</c>), so it is
        /// served without the field; an agent that sends no version, or one that does not parse, is taken as older.
        /// </summary>
        /// <summary>The version of the body with or without <c>knownSources</c>.</summary>
        public string VersionFor(bool knownSources) => knownSources ? KnownSourcesVersion ?? Version : Version;

        /// <summary>Whether a host that reports <paramref name="version"/> applied this configuration, with or without <c>knownSources</c>.</summary>
        public bool IsVersion(string version) => version is not null && (version == Version || version == KnownSourcesVersion);

        public static bool TakesKnownSources(HostPlatform platform, string agentVersion)
        {
            if (string.IsNullOrEmpty(agentVersion) || !System.Version.TryParse(agentVersion, out var version))
                return false;

            return version >= (platform == HostPlatform.Windows ? KnownSourcesSinceWindows : KnownSourcesSinceLinux);
        }

        /// <summary>
        /// Whether the agent gets the sources of a product's module containers (#2118, server 3.46.19): the Linux agent from
        /// <see cref="ModuleContainersSinceLinux"/>, the one that decides which product reads a container listed twice
        /// (first listed) and keeps exact names exact in its claims. An older agent, a Windows agent (no containers), and one
        /// that sends no version or one that does not parse get the configuration of 3.46.18, without them.
        /// </summary>
        public static bool TakesModuleContainers(HostPlatform platform, string agentVersion) =>
            platform == HostPlatform.Linux && ReleaseOf(agentVersion) is { } version && version >= ModuleContainersSinceLinux;

        /// <summary>
        /// The major.minor.patch of an agent's version, without what follows it; null when it does not parse. The agents send
        /// their plain version (<c>X-Agent-Version</c>: the Linux agent's Cargo <c>CARGO_PKG_VERSION</c>, the Windows agent's
        /// CMake version); <c>~ci</c> is only in a CI build's Debian package name. Dropping a Debian suffix
        /// (<c>0.18.18~ci</c>) or a pre-release (<c>0.18.18-rc</c>) is defensive, should one ever be sent.
        /// </summary>
        public static System.Version ReleaseOf(string agentVersion)
        {
            if (string.IsNullOrEmpty(agentVersion))
                return null;

            var end = agentVersion.IndexOfAny(['~', '-', '+']);

            return System.Version.TryParse(end < 0 ? agentVersion : agentVersion[..end], out var version) ? version : null;
        }

        /// <summary>The first Linux agent that gets the sources of module containers (<see cref="TakesModuleContainers"/>).</summary>
        public static readonly System.Version ModuleContainersSinceLinux = new(0, 18, 18);

        /// <summary>
        /// Whether the agent can read the computer's own log: the first that knows the whole journal as a source and the
        /// command that allows it on the host (<c>--allow-system-log</c>). Another agent gets the configuration without it.
        /// </summary>
        public static bool TakesSystemLog(HostPlatform platform, string agentVersion) =>
            ReleaseOf(agentVersion) is { } version && version >= SystemLogSince(platform);

        /// <summary>The first agent of the platform that can read the computer's own log (<see cref="TakesSystemLog"/>).</summary>
        public static System.Version SystemLogSince(HostPlatform platform) => platform == HostPlatform.Windows ? SystemLogSinceWindows : SystemLogSinceLinux;

        private static readonly System.Version SystemLogSinceLinux = new(0, 21, 0);
        private static readonly System.Version SystemLogSinceWindows = new(0, 11, 0);

        private static readonly System.Version KnownSourcesSinceLinux = new(0, 18, 3);
        private static readonly System.Version KnownSourcesSinceWindows = new(0, 9, 3);


        /// <summary>
        /// The JSON the agent receives (camelCase), files in their order and secrets sorted by key; with
        /// <c>knownSources</c> (an empty list too) only when <paramref name="knownSources"/>, for an agent that
        /// <see cref="TakesKnownSources">takes it</see>.
        /// </summary>
        public JsonObject ToJsonObject(bool knownSources = false)
        {
            var json = new JsonObject
            {
                ["version"] = VersionFor(knownSources),
                ["files"] = new JsonArray([.. Files.Select(f => (JsonNode)new JsonObject
                {
                    ["name"] = f.Name,
                    ["version"] = f.Version,
                    ["spec"] = f.Spec.DeepClone(),
                })]),
                ["secrets"] = new JsonObject(Secrets.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, (JsonNode)p.Value))),
            };

            if (knownSources)
                json["knownSources"] = new JsonArray([.. KnownSources.Select(id => (JsonNode)id)]);

            return json;
        }

        public string ToJson(bool knownSources = false) => ToJsonObject(knownSources).ToJsonString(Compact);

        // Never the secret values.
        public override string ToString() => $"host configuration {Version}: {string.Join(", ", Files.Select(f => f.Name))}; secrets {string.Join(", ", Secrets.Keys.Order(StringComparer.Ordinal))}";
    }


    /// <summary>One file of the host configuration: its name (<c>&lt;name&gt;.json</c>), the version it was generated with, and its spec.</summary>
    public sealed record HostConfigurationFile(string Name, string Version, JsonObject Spec);


    /// <summary>
    /// What became of one log source of the product in the host configuration. <see cref="ModuleFolder"/>: a source the
    /// server generated from a module's folder (#2118). <see cref="ModuleContainer"/>: one it generated from a module's
    /// containers and its type's container category (#2118, server 3.46.19).
    /// </summary>
    public sealed record HostSourceEntry(string SourceId, LogSourceKind Kind, bool FromProductType, string ComponentId, string FileName, string Skipped,
        bool ModuleFolder = false, bool ModuleContainer = false, bool SystemLog = false)
    {
        public bool Included => Skipped is null;
    }


    public enum HostCompositionOutcome : byte
    {
        Composed = 0,

        // The store is off: no host configuration exists (the agents are told nothing).
        StoreOff = 1,

        // Nothing to send: nobody set up the collection of the product's logs (ProductLogs.CollectsLogs).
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

        /// <summary>
        /// The composition for agents that take module containers (#2118, server 3.46.19,
        /// <see cref="HostConfiguration.TakesModuleContainers"/>), with the product's module container sources; null when the
        /// product has none or the platform is not Linux. This composition is what every other agent gets, as of 3.46.18.
        /// </summary>
        public HostComposition ModuleContainers { get; init; }

        /// <summary>
        /// The composition for agents that can read the computer's own log (<see cref="HostConfiguration.TakesSystemLog"/>),
        /// with it and everything the other two have; null when the product's type has no such module, and for an additional
        /// product: the log is stored once, in the product of the agent.
        /// </summary>
        public HostComposition WithSystemLog { get; init; }

        // The compositions for the newer agents, the newest first.
        private IEnumerable<HostComposition> Newer => new[] { WithSystemLog, ModuleContainers }.Where(c => c is not null);

        /// <summary>The composition an agent of the platform and version gets.</summary>
        public HostComposition For(HostPlatform platform, string agentVersion) =>
            WithSystemLog is { } all && HostConfiguration.TakesSystemLog(platform, agentVersion) ? all
                : ModuleContainers is { } taken && HostConfiguration.TakesModuleContainers(platform, agentVersion) ? taken : this;

        /// <summary>
        /// The composition whose configuration has <paramref name="version"/> (with or without knownSources), else this one (or,
        /// while this one sends nothing, the one of the newer agents that does).
        /// </summary>
        public HostComposition Of(string version) =>
            Newer.FirstOrDefault(c => c.Configuration?.IsVersion(version) == true) ??
            (Outcome == HostCompositionOutcome.NothingToSend ? Newer.FirstOrDefault(c => c.Outcome == HostCompositionOutcome.Composed) : null) ?? this;

        /// <summary>Whether <paramref name="version"/> is of this configuration or of one for the newer agents.</summary>
        public bool IsVersion(string version) => Configuration?.IsVersion(version) == true || IsNewerVersion(version);

        /// <summary>Whether <paramref name="version"/> is of a configuration for the newer agents, which read the module containers.</summary>
        public bool IsNewerVersion(string version) => Newer.Any(c => c.Configuration?.IsVersion(version) == true);

        /// <summary>The sources of every composition: those of this one, then what only the newer agents get.</summary>
        public IEnumerable<HostSourceEntry> AllSources => ModuleContainers is null && WithSystemLog is null ? Sources
            : Sources.Concat(Newer.SelectMany(c => c.Sources).Where(s => s.ModuleContainer || s.SystemLog).DistinctBy(s => s.SourceId));
    }
}
