using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;

namespace HSMServer.Core.ProductLogs
{
    /// <summary>
    /// A VictoriaLogs tenant: the pair AccountID:ProjectID, written <c>0:0</c>. A query addresses one tenant; logs cannot
    /// be moved between tenants after they were written (ADR-0026).
    /// </summary>
    public readonly record struct LogTenant(uint AccountId, uint ProjectId)
    {
        public static LogTenant Default { get; } = new(0, 0);


        public override string ToString() => $"{AccountId.ToString(CultureInfo.InvariantCulture)}:{ProjectId.ToString(CultureInfo.InvariantCulture)}";

        public static bool TryParse(string text, out LogTenant tenant)
        {
            tenant = default;

            if (string.IsNullOrEmpty(text))
                return false;

            var colon = text.IndexOf(':');

            if (colon <= 0 || colon == text.Length - 1)
                return false;

            if (!uint.TryParse(text.AsSpan(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out var account) ||
                !uint.TryParse(text.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var project))
                return false;

            tenant = new LogTenant(account, project);
            return true;
        }
    }


    /// <summary>Where a log name of a product beyond its own name came from.</summary>
    public enum LogNameOrigin : byte
    {
        // Added by an administrator.
        Administrator = 0,

        // A name the product had before a rename: its stored lines still carry it.
        FormerName = 1,

        // Found in the name field of an existing store, equal to the product's name: attached by the server itself. One an
        // administrator attaches from the list of unattached names is an administrator's.
        Store = 2,

        // The product's own name in a tenant it no longer writes to (its folder moved to another tenant).
        FormerTenant = 3,
    }


    /// <summary>
    /// A log name of a product beyond the first one (its own name, which is never stored): the name and the tenant where
    /// lines carry it; a null tenant is the tenant of the product's folder.
    /// </summary>
    public sealed record LogNameEntry(string Name, LogTenant? Tenant, LogNameOrigin Origin, DateTime AddedAt, string AddedBy);


    public enum LogSourceKind : byte
    {
        Folder = 0,
        WindowsEventLog = 1,
        Journal = 2,
        Containers = 3,
    }


    public enum LogSourceOrigin : byte
    {
        // Set by an HSM administrator.
        Administrator = 0,

        // The conventional root or the output of all containers: present on every host without being listed; a listed
        // entry with the convention's id changes or switches it off.
        Convention = 1,

        // Reported by a collector: a module's log folder (#2118, part 4).
        Collector = 2,
    }


    /// <summary>
    /// One thing a host reads logs from. The kind decides which of the kind-specific members are set; the others are null.
    /// <see cref="Module"/> and <see cref="LogKind"/> are the values of the fields <c>module</c> and <c>kind</c> of the lines of a
    /// source outside the conventional root (the root derives them from the path). The source's own <see cref="Kind"/> says
    /// what it reads (a folder, containers, ...).
    /// </summary>
    public sealed record LogSource
    {
        public const string ConventionRootId = "convention:root";
        public const string ConventionContainersId = "convention:containers";


        public string Id { get; init; }

        public LogSourceKind Kind { get; init; }

        public LogSourceOrigin Origin { get; init; }

        public bool Enabled { get; init; } = true;

        public string Module { get; init; }

        public string LogKind { get; init; }

        // Folder.
        public string Path { get; init; }

        public IReadOnlyList<string> Include { get; init; }

        public IReadOnlyList<string> Exclude { get; init; }

        // Whether the agent may delete an uploaded file (ADR-0026 point 10); off unless switched on (open decision 11).
        public bool DeleteUploaded { get; init; }

        public int? FingerprintLines { get; init; }

        public int? SkipHeaderLines { get; init; }

        // Windows Event Log: a channel may be in one source only.
        public IReadOnlyList<string> Channels { get; init; }

        public string EventFilter { get; init; }

        // System journal.
        public IReadOnlyList<string> Units { get; init; }

        // Containers.
        public IReadOnlyList<string> IncludeNames { get; init; }

        public IReadOnlyList<string> ExcludeNames { get; init; }

        public IReadOnlyList<string> IncludeImages { get; init; }

        public IReadOnlyList<string> ExcludeImages { get; init; }

        public IReadOnlyList<string> IncludeLabels { get; init; }

        public IReadOnlyList<string> ExcludeLabels { get; init; }


        public static bool IsConventionId(string id) => id == ConventionRootId || id == ConventionContainersId;


        // The id of a source of the module-folder path (#2118): one per module and kind, generated from a product's module
        // folder and its type's kind. The '/' keeps it out of the ids an administrator can write (SourceIdRegex has none).
        // The id names the source only: the composer knows these sources by how they were made
        // (EffectiveLogSource.ModuleFolder), never by the shape of an id. A folder a collector reported for one host
        // (part 4) puts the host, in lower case, after an '@', which no module name has (ModuleNameRegex); one reported
        // for every host has the id of an administrator's row, which it never meets (the administrator's row wins).
        public static string ModuleSourceId(string module, string kind, string host = null) =>
            host is null ? $"module:{module}/{kind}" : $"module:{module}@{host.ToLowerInvariant()}/{kind}";

        // The id of the source that reads a module's containers through its type's container category (#2118, server
        // 3.46.19): one per module of a product, generated from the product's module containers and the category. Its own
        // prefix, not module:, because a module may also declare a file kind of the category's name (a declared kind is not
        // overridden by a container category), whose source has the id module:<module>/<kind>. The '/' keeps it out of the
        // ids an administrator can write, as ModuleSourceId's. Vector's docker_logs source keeps no read position, so a
        // renamed module or category changes the id, component and state sensor, and nothing is read twice.
        public static string ModuleContainerSourceId(string module, string kind) => $"container:{module}/{kind}";

        // The id of the source that reads the computer's own log for a module: the same on every platform, so one state sensor.
        public static string SystemLogSourceId(string module, string kind) => $"system:{module}/{kind}";
    }


    /// <summary>
    /// A row of a product's module table (#2118): where a module of the product keeps its logs. An administrator's row
    /// (<see cref="LogSourceOrigin.Administrator"/>, part 2) is the folder on every host of the product, one per module. A
    /// collector's row (<see cref="LogSourceOrigin.Collector"/>, part 4) is the folder a module reported from
    /// <see cref="Host"/>, one per module and host; without a host (the collector has no computer name) it is the folder
    /// on every host. An administrator's row of a module is the folder read instead of every one its collectors reported; the
    /// kinds they declared are read in it. Which hosts read it: <see cref="OfReportingHosts"/>.
    /// </summary>
    public sealed record LogModuleFolder
    {
        public string Module { get; init; }

        public string Folder { get; init; }

        public LogSourceOrigin Origin { get; init; }

        // The host a collector reported the folder from (its computer name, as it sent it); null on an administrator's
        // row and on a collector's row for every host.
        public string Host { get; init; }

        // The kinds the module declared with its latest report (#2118 part 5a), those the server took; empty on an
        // administrator's row and after a report past a cap. Read from part 5c, each as a kind of the type's tree is, unless
        // the type has a kind of the same name in the module (ProductLogsService.KindsOfRow).
        public IReadOnlyList<LogDeclaredKind> DeclaredKinds { get; init; } = [];

        // On an administrator's row (#2118, server 3.46.21): it was first entered for a module that reported from named hosts,
        // so it moves only the place. The hosts that report the module read it, each under the source ids its reported folder
        // has, so no host reads a file again (ProductLogsService.HostsReading). Decided by the server when the row is added
        // and kept while it stays; false on a row stored before and on one of a module that had reported nothing, or only for
        // every host: read on every host, under the ids without a host.
        public bool OfReportingHosts { get; init; }

        // A row made from the folder of a module of the product's template (#2118, mockup v4): never stored, only in the
        // product's effective model (ProductLogsService.WithTemplateFolders).
        [JsonIgnore]
        public bool FromType { get; init; }

        public bool IsReported => Origin == LogSourceOrigin.Collector;


        // Value equality over the declared kinds too (a record compares a list by reference): the same report again is the
        // same row, and changes nothing.
        public bool Equals(LogModuleFolder other) =>
            other is not null && Module == other.Module && Folder == other.Folder && Origin == other.Origin && Host == other.Host &&
            OfReportingHosts == other.OfReportingHosts && (DeclaredKinds ?? []).SequenceEqual(other.DeclaredKinds ?? []);

        public override int GetHashCode() => HashCode.Combine(Module, Folder, Origin, Host, (DeclaredKinds ?? []).Count);
    }


    /// <summary>
    /// A container of a product's module (#2118, a "module container"): the module, the container's name, whether the entry
    /// names one container (<see cref="Prefix"/> false, the default) or every container whose name starts with
    /// <see cref="Name"/>, and when the product first listed the name (UTC). A module may list several. Entered by an
    /// administrator on the product, as a module's log folder is; the type says only which category of the module reads
    /// them (<see cref="LogKindReadsFrom.Container"/>). <see cref="EnteredAt"/> is set by the server when the name is added
    /// or changed and kept by every other write (switching <see cref="Prefix"/> alone included); it decides, later, which of
    /// two products listing one container reads it. Stored and written from server 3.46.18; read from 3.46.19 through the
    /// type's container category of the module (<see cref="ProductLogsService.ModuleContainerSources"/>).
    /// </summary>
    public sealed record LogModuleContainer
    {
        public string Module { get; init; }

        public string Name { get; init; }

        public bool Prefix { get; init; }

        public DateTime EnteredAt { get; init; }

        // An entry made from the type's default container of the module (#2118, server 3.46.20): never stored, only in the
        // product's effective model (ProductLogsService.EffectiveModel), where EnteredAt is the time the product has used
        // the default since (ProductLogsService.UsingDefaultSince).
        public bool FromType { get; init; }


        /// <summary>Whether this entry matches the container <paramref name="name"/>: equal, or, for a prefix entry, starting with it.</summary>
        public bool Matches(string name) =>
            name is not null && Name is not null && (Prefix ? name.StartsWith(Name, StringComparison.Ordinal) : name == Name);

        /// <summary>Whether this entry and <paramref name="other"/> name a container in common (#2207's rule): the same name, or a prefix of one covers the other's name.</summary>
        public bool Overlaps(LogModuleContainer other) => other is not null && (Matches(other.Name) || other.Matches(Name));
    }


    /// <summary>
    /// The default container of a module of a product type (#2118, server 3.46.20, a "default container"): the container a
    /// product of the type reads for the module when it lists none of its own (<see cref="LogModuleContainer"/>), as
    /// <see cref="Name"/> exactly or, with <see cref="Prefix"/>, every container whose name starts with it. Only a module with
    /// a container category has one. <see cref="EnteredAt"/> (UTC) is the server's: set when the name is added or changed,
    /// kept by every other write of the tree (switching <see cref="Prefix"/> alone included), as a product's entry's is.
    /// </summary>
    public sealed record LogDefaultContainer
    {
        public string Name { get; init; }

        public bool Prefix { get; init; }

        // Left out of the journal's text of the tree: the server's, and it changes only with the name.
        [JsonIgnore]
        public DateTime EnteredAt { get; init; }
    }


    /// <summary>
    /// Since when a product has read a module's default container (#2118, server 3.46.20): the time the type's default of
    /// <see cref="Module"/> became the product's effective entry, by the product getting the type or removing its own entries
    /// of a module that has a default ("Reset to default"). Stored on the product's row only for a module with a default; the
    /// default's own <see cref="LogDefaultContainer.EnteredAt"/> may be later.
    /// </summary>
    public sealed record LogModuleSince
    {
        public string Module { get; init; }

        public DateTime Since { get; init; }
    }


    /// <summary>
    /// A kind a module declared for its logs through its collector (#2118 part 5a, a "declared kind"): the shape of a kind of
    /// a type's tree with its parsing inline. <see cref="Name"/> is the value of the field <c>kind</c> of its lines,
    /// <see cref="Mask"/> the files under the module's folder, <see cref="StartPattern"/> and <see cref="Vrl"/> its parsing
    /// (null: none). Checked as an administrator's kind and parsing are (<see cref="ProductLogsValidator.CheckDeclaredKinds"/>).
    /// </summary>
    public sealed record LogDeclaredKind
    {
        public string Name { get; init; }

        public string Mask { get; init; }

        public string StartPattern { get; init; }

        public string Vrl { get; init; }
    }


    /// <summary>
    /// A parsing of a product type (#2118): a name, the pattern a record starts with (part 3: the <c>startPattern</c> of the
    /// sources of the kinds that choose it, which the agents render as Vector's multiline, so a stack trace is one record)
    /// and VRL, which runs where the generated parse stage is on the lines of the kinds that choose it.
    /// </summary>
    public sealed record LogParsing
    {
        public string Name { get; init; }

        public string StartPattern { get; init; }

        public string Vrl { get; init; }
    }


    /// <summary>
    /// What a category of a type's tree reads (#2118): files under the module's folder, the module's containers, or the
    /// computer's own log.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum LogKindReadsFrom : byte
    {
        // The files its mask picks under the module's folder (a product's module table).
        Files = 0,

        // The output of the module's containers, whose names each product of the type lists (LogModuleContainer).
        Container = 1,

        // The computer's own log: the whole system journal on a Linux host, the Event Log channels System and Application on
        // a Windows one. Nothing else to say of it, so such a category has no mask and no parsing; a type has at most one.
        SystemLog = 2,
    }


    /// <summary>
    /// A kind of a module's logs (#2118, a "category" on the pages): what it reads (<see cref="ReadsFrom"/>), the value of
    /// the field <c>kind</c> of its lines, and the parsing it chose by name (null: none). A file category reads the files
    /// under the module's folder its mask picks (relative to the folder). A container category (a "container category")
    /// reads the module's containers named on each product (<see cref="LogModuleContainer"/>) and has no mask; a module has
    /// at most one. Stored and written from server 3.46.18; read from 3.46.19 (one <c>docker_logs</c> source per module of a
    /// product that lists containers for it, <see cref="ProductLogsService.ModuleContainerSources"/>).
    /// </summary>
    public sealed record LogTypeKind
    {
        public string Name { get; init; }

        public string Mask { get; init; }

        public string Parsing { get; init; }

        // Left out of the journal's text while it is Files, so a tree of file categories is journaled as before.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public LogKindReadsFrom ReadsFrom { get; init; }

        [JsonIgnore]
        public bool ReadsFiles => ReadsFrom == LogKindReadsFrom.Files;

        [JsonIgnore]
        public bool ReadsContainer => ReadsFrom == LogKindReadsFrom.Container;

        [JsonIgnore]
        public bool ReadsSystemLog => ReadsFrom == LogKindReadsFrom.SystemLog;
    }


    /// <summary>
    /// A kind the modules declare, switched off on a product type (#2118 part 5e): the module and the kind name (names
    /// compared ordinally). The declared kind of that module and name is read on no product of the type. A pair may name a
    /// kind no product declares now: it is kept, for a module that declares it later. A kind of the type's own tree of that
    /// module and name is not affected: it wins over the declared one anyway (part 5c).
    /// </summary>
    public sealed record LogSwitchedOffKind
    {
        public string Module { get; init; }

        public string Kind { get; init; }
    }


    /// <summary>A module of a product type's tree (#2118): its kinds. A module with no kind is shown and not read.</summary>
    public sealed record LogTypeModule
    {
        public string Name { get; init; }

        public IReadOnlyList<LogTypeKind> Kinds { get; init; } = [];

        // The module's default container (#2118, server 3.46.20): only beside a container category; null: none. Left out of
        // the journal's text while null, so a tree without defaults is journaled as before.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public LogDefaultContainer DefaultContainer { get; init; }

        // The folder of a module that reads files (#2118, owner decision 2026-12-18): relative to the folder the module
        // reports through its collector ("logs", "logs/app"), never absolute; null is the reported folder itself. Read on every
        // product of the template (ProductLogsService.WithTemplateFolders); a product's own administrator's row of the module
        // wins. Left out of the journal's text while null.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string Folder { get; init; }
    }


    /// <summary>The log model of one root product (#2037). Immutable: a change publishes a new instance.</summary>
    public sealed record ProductLogs
    {
        public Guid ProductId { get; init; }

        public string ProductType { get; init; }

        public string LastSeenOwnName { get; init; }

        public DateTime? OrphanedAt { get; init; }

        public IReadOnlyList<LogNameEntry> Names { get; init; } = [];

        public IReadOnlyList<LogSource> Sources { get; init; } = [];

        public IReadOnlyList<string> DisabledTypeSourceIds { get; init; } = [];

        // The module table (#2118): module to log folder.
        public IReadOnlyList<LogModuleFolder> ModuleFolders { get; init; } = [];

        // The containers of the product's modules (#2118), entered by an administrator, beside the module table.
        public IReadOnlyList<LogModuleContainer> ModuleContainers { get; init; } = [];

        // Since when the product has used its type's default container of a module (#2118, server 3.46.20): one entry per
        // module whose default became the product's effective entry by the product getting the type or removing its own
        // entries of the module; only for modules of its type with a default that the product lists no containers for.
        public IReadOnlyList<LogModuleSince> DefaultContainersSince { get; init; } = [];

        // The product's agent has reported its own log folder once: whether the product takes the agent's template was
        // decided then (ProductLogsService.TakesAgentTemplate) and is not decided again.
        public bool AgentTemplateDecided { get; init; }

        public long Revision { get; init; }


        /// <summary>
        /// Whether the product's logs are in use: it has a type, a name beyond its own, a source or a module folder. Its
        /// module containers need not count (#2118, server 3.46.19): they are read only through a container category of the
        /// product's type, and a product with a type has its logs in use already; a product without a type reads none of
        /// them, so with containers alone it has no host configuration, as before them.
        /// It says that lines of the product exist or may come (its names, tenant, orphans, sensors and links go by it), not
        /// that its hosts collect anything: <see cref="CollectsLogs"/>.
        /// </summary>
        public bool HasLogs => ProductType is not null || Names.Count > 0 || Sources.Count > 0 || ModuleFolders.Count > 0;

        /// <summary>
        /// Whether someone set up the collection of the product's logs: a type, a source, a module folder, or a log name an
        /// administrator added. Only then do its hosts get a configuration, the implicit conventional root included. A name
        /// the server added itself (found in a store, the name before a rename, the tenant before a move) says that lines
        /// exist, so <see cref="HasLogs"/> holds, and starts nothing: without this, the old lines of a product whose type and
        /// sources were removed would start its agents again.
        /// </summary>
        public bool CollectsLogs => ProductType is not null || Sources.Count > 0 || ModuleFolders.Count > 0 ||
            Names.Any(n => n.Origin == LogNameOrigin.Administrator);
    }


    public enum LogRuleStepKind : byte
    {
        // Parse a field (the message by default) with a parser; the fields it yields are added to the line.
        Parse = 0,

        // Set a field: to a constant, from another field, or by a lookup table keyed by another field.
        Set = 1,

        Rename = 2,

        // Convert a field: upper, lower, integer, float, boolean.
        Convert = 3,

        // Parse a field into the line's time.
        Timestamp = 4,

        // Do not keep the line when a field holds one of the values.
        Drop = 5,
    }


    public enum LogParser : byte
    {
        Regex = 0,
        Json = 1,
        Logfmt = 2,
        KeyValue = 3,
    }


    /// <summary>
    /// One step of a parsing rule. Which members a step uses depends on its kind:
    /// Parse: Parser, Source (default the message), Pattern (Regex);
    /// Set: Field and exactly one of Value, Source, or Source + Table (with Value as the default of the lookup);
    /// Rename: Source → Field; Convert: Field, To; Timestamp: Source, Format; Drop: Field, Values.
    /// </summary>
    public sealed record LogRuleStep
    {
        public LogRuleStepKind Kind { get; init; }

        public LogParser Parser { get; init; }

        public string Field { get; init; }

        public string Source { get; init; }

        public string Value { get; init; }

        public string Pattern { get; init; }

        public string Format { get; init; }

        public string To { get; init; }

        public IReadOnlyList<string> Values { get; init; }

        public IReadOnlyDictionary<string, string> Table { get; init; }
    }


    /// <summary>A parsing rule of a product type: its steps run on the lines of the modules and kinds it matches.</summary>
    public sealed record LogParsingRule
    {
        public string Id { get; init; }

        // Globs over the module and the kind of a line (* and ?); "*" matches every one.
        public string Module { get; init; } = "*";

        public string Kind { get; init; } = "*";

        public IReadOnlyList<LogRuleStep> Steps { get; init; } = [];
    }


    public enum LogMaskingKind : byte
    {
        // The values of FIX tags (554 password, 925 new password, ...): `tag=value` up to the next SOH or |.
        FixTags = 0,

        // The string values of JSON keys (apiKey, signature, secret, token, password, ...), at any depth of the text.
        JsonKeys = 1,

        // A pattern and its replacement (capture groups as ${1}).
        Regex = 2,
    }


    /// <summary>A masking rule: replaces credentials in the message before it is parsed and stored (decision 20).</summary>
    public sealed record LogMaskingRule
    {
        public string Id { get; init; }

        public LogMaskingKind Kind { get; init; }

        public IReadOnlyList<int> Tags { get; init; }

        public IReadOnlyList<string> Keys { get; init; }

        public string Pattern { get; init; }

        public string Replacement { get; init; }
    }


    /// <summary>Which storage class keeps the lines of the modules and kinds a route matches; the first match wins.</summary>
    public sealed record LogClassRoute(string Module, string Kind, string Class);


    /// <summary>A product type: names the log format of its products; carries their shared sources and rules.</summary>
    public sealed record LogProductType
    {
        public string Name { get; init; }

        public string Description { get; init; }

        public IReadOnlyList<LogSource> Sources { get; init; } = [];

        public IReadOnlyList<LogParsingRule> ParsingRules { get; init; } = [];

        public IReadOnlyList<LogMaskingRule> MaskingRules { get; init; } = [];

        public IReadOnlyList<LogClassRoute> ClassRoutes { get; init; } = [];

        public string DefaultClass { get; init; }

        // The tree module -> kind -> parsing (#2118), and the parsings its kinds choose.
        public IReadOnlyList<LogTypeModule> Modules { get; init; } = [];

        public IReadOnlyList<LogParsing> Parsings { get; init; } = [];

        // The declared kinds switched off on the type (#2118 part 5e), written with the tree.
        public IReadOnlyList<LogSwitchedOffKind> SwitchedOffKinds { get; init; } = [];

        public long Revision { get; init; }
    }


    /// <summary>The rule set of a product type, replaced as a whole.</summary>
    public sealed record LogTypeRules
    {
        public IReadOnlyList<LogParsingRule> ParsingRules { get; init; } = [];

        public IReadOnlyList<LogMaskingRule> MaskingRules { get; init; } = [];

        public IReadOnlyList<LogClassRoute> ClassRoutes { get; init; } = [];

        public string DefaultClass { get; init; }
    }
}
