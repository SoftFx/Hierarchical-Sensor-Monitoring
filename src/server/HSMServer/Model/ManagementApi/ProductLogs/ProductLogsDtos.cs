using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace HSMServer.Model.ManagementApi.ProductLogs
{
    // The wire shapes of the product-logs surface (#2037). Kinds are camelCase strings; a tenant is "AccountID:ProjectID".


    /// <summary>The log model of a product as it is in effect.</summary>
    public sealed record ProductLogsDto
    {
        public Guid ProductId { get; init; }

        public string ProductName { get; init; }

        // The tenant of the product's folder, where its new lines are written.
        public string Tenant { get; init; }

        public string ProductType { get; init; }

        // The product's own name first, then the names it was given or kept.
        public IReadOnlyList<LogNameDto> Names { get; init; }

        // The product's own sources, as set.
        public IReadOnlyList<LogSourceDto> Sources { get; init; }

        public IReadOnlyList<string> DisabledTypeSourceIds { get; init; }

        // What the product's hosts read: its own sources, its type's (unless switched off), the conventional ones, one per
        // module folder and kind, and one per module whose containers its type's container category reads (#2118).
        public IReadOnlyList<EffectiveLogSourceDto> EffectiveSources { get; init; }

        // The module table (#2118): module to log folder.
        public IReadOnlyList<LogModuleFolderDto> ModuleFolders { get; init; }

        // The containers of the product's modules (#2118, server 3.46.18), read from 3.46.19 through the container category
        // of their module in the product's type.
        public IReadOnlyList<LogModuleContainerDto> ModuleContainers { get; init; }

        public long Revision { get; init; }

        // The revision of the product's type (LogProductTypeDto.Revision) this answer was made with; null without a type
        // or when its row cannot be read. Pass it back as expectedTypeRevision with the product's sources (#2043).
        public long? ProductTypeRevision { get; init; }

        // The keys of the stored rows this answer comes from that cannot be read (the product's own, its folder's tenant,
        // its type): what is shown in their place is not what is stored, and a change to them is refused (409). Absent when
        // every row reads.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<string> UnreadableRows { get; init; }
    }


    /// <summary>A root product as the admin page's picker lists it (#2043).</summary>
    public sealed record ProductLogsListItemDto
    {
        public Guid ProductId { get; init; }

        public string ProductName { get; init; }

        // Null: the product is in no folder.
        public Guid? FolderId { get; init; }

        public string FolderName { get; init; }

        public string ProductType { get; init; }

        // A type, a name beyond its own, or a source.
        public bool LogsInUse { get; init; }

        // The product's stored row cannot be read: the type and the use shown are not what is stored.
        public bool Unreadable { get; init; }
    }


    public sealed record LogNameDto
    {
        public string Name { get; init; }

        // Null: the tenant of the product's folder.
        public string Tenant { get; init; }

        // "ownName", "administrator", "formerName", "store", "formerTenant".
        public string Origin { get; init; }

        public DateTime? AddedAt { get; init; }

        public string AddedBy { get; init; }
    }


    /// <summary>One thing a host reads logs from. The kind decides which of the kind-specific fields apply.</summary>
    public sealed record LogSourceDto
    {
        // Generated from the kind, the module and the log kind when omitted; "convention:root" and
        // "convention:containers" change or switch off the conventional sources.
        public string Id { get; init; }

        // "folder", "windowsEventLog", "journal", "containers".
        public string Kind { get; init; }

        // "administrator", "convention", "collector"; answered, ignored on writes.
        public string Origin { get; init; }

        public bool? Enabled { get; init; }

        public string Module { get; init; }

        public string LogKind { get; init; }

        public string Path { get; init; }

        public IReadOnlyList<string> Include { get; init; }

        public IReadOnlyList<string> Exclude { get; init; }

        public bool? DeleteUploaded { get; init; }

        public int? FingerprintLines { get; init; }

        public int? SkipHeaderLines { get; init; }

        public IReadOnlyList<string> Channels { get; init; }

        public string EventFilter { get; init; }

        public IReadOnlyList<string> Units { get; init; }

        public IReadOnlyList<string> IncludeNames { get; init; }

        public IReadOnlyList<string> ExcludeNames { get; init; }

        public IReadOnlyList<string> IncludeImages { get; init; }

        public IReadOnlyList<string> ExcludeImages { get; init; }

        public IReadOnlyList<string> IncludeLabels { get; init; }

        public IReadOnlyList<string> ExcludeLabels { get; init; }
    }


    public sealed record EffectiveLogSourceDto
    {
        public LogSourceDto Source { get; init; }

        public bool FromProductType { get; init; }

        // A conventional source present without being listed.
        public bool Implicit { get; init; }
    }


    public sealed record SetProductLogTypeRequestDto
    {
        // Null or empty: the product has no type.
        public string ProductType { get; init; }
    }


    public sealed record AddLogNameRequestDto
    {
        public string Name { get; init; }

        // Null: the tenant of the product's folder.
        public string Tenant { get; init; }
    }


    public sealed record SetProductLogSourcesRequestDto
    {
        public IReadOnlyList<LogSourceDto> Sources { get; init; }

        // Ids of sources of the product's type this product does not read.
        public IReadOnlyList<string> DisabledTypeSourceIds { get; init; }

        // The revision of the product's log model (ProductLogsDto.Revision) the change was made against; a newer stored
        // one answers 409. The revision counts every change of the model (type, names, sources). Null: no check.
        public long? ExpectedRevision { get; init; }

        // The revision of the product's type (ProductLogsDto.ProductTypeRevision) the disabled ids were chosen against: a
        // change of the type since (its sources, rules or description) answers 409, and so does a value for a product
        // without a type. Null: no check.
        public long? ExpectedTypeRevision { get; init; }
    }


    /// <summary>Moves a product's own sources into its product type, under the same ids (#2118).</summary>
    public sealed record MoveProductLogSourcesToTypeRequestDto
    {
        // The revision of the product's log model (ProductLogsDto.Revision) read; a newer stored one answers 409. Null: no check.
        public long? ExpectedRevision { get; init; }

        // The revision of the product's type (ProductLogsDto.ProductTypeRevision) read; a newer one answers 409. Null: no check.
        public long? ExpectedTypeRevision { get; init; }
    }


    /// <summary>Makes a product type from a product without one: the type takes the product's own sources (#2118).</summary>
    public sealed record MakeLogProductTypeRequestDto
    {
        // The new type's name, "<name> template": always ends with " template"; before it letters of any alphabet, digits, spaces and - _ . , ( ); up to 64 in all (server 3.46.23).
        public string Name { get; init; }

        public string Description { get; init; }

        // The revision of the product's log model (ProductLogsDto.Revision) read; a newer stored one answers 409. Null: no check.
        public long? ExpectedRevision { get; init; }
    }


    /// <summary>A product type: the log format of its products, with their shared sources and rules.</summary>
    public sealed record LogProductTypeDto
    {
        public string Name { get; init; }

        public string Description { get; init; }

        public IReadOnlyList<LogSourceDto> Sources { get; init; }

        public IReadOnlyList<LogParsingRuleDto> ParsingRules { get; init; }

        public IReadOnlyList<LogMaskingRuleDto> MaskingRules { get; init; }

        public IReadOnlyList<LogClassRouteDto> ClassRoutes { get; init; }

        public string DefaultClass { get; init; }

        // The tree module -> kind -> parsing (#2118) and its parsings.
        public IReadOnlyList<LogTypeModuleDto> Modules { get; init; }

        public IReadOnlyList<LogParsingDto> Parsings { get; init; }

        // The kinds the modules declare that are switched off on the type (#2118 part 5e): read on no product of the type.
        public IReadOnlyList<LogSwitchedOffKindDto> SwitchedOffKinds { get; init; }

        public long Revision { get; init; }

        public IReadOnlyList<Guid> ProductIds { get; init; }
    }


    /// <summary>
    /// A kind the modules declare, switched off on a product type (#2118 part 5e): the module and the kind name. A kind of
    /// the type's own tree of that module and name is not affected (it wins over the declared one anyway).
    /// </summary>
    public sealed record LogSwitchedOffKindDto
    {
        public string Module { get; init; }

        public string Kind { get; init; }
    }


    /// <summary>A module of a product type's tree (#2118) with its kinds.</summary>
    public sealed record LogTypeModuleDto
    {
        public string Name { get; init; }

        public IReadOnlyList<LogTypeKindDto> Kinds { get; init; }

        // The container a product of the type reads for the module when it lists none of its own (#2118, server 3.46.20);
        // only beside a container category. Null or left out: the module keeps the default it has (a client that predates
        // it); {} or a null name: the module has none.
        public LogDefaultContainerDto DefaultContainer { get; init; }

        // The folder the module's files are read in, inside the one the module reports through its collector ("logs",
        // "logs/app"; never absolute; #2118, server 3.46.23); not beside a container category. With one, the kinds the module
        // declares are not read. Null or left out: the module keeps the folder it has (a client that predates it); an empty
        // text: none, the reported folder itself. Answered null when the module has none.
        public string Folder { get; init; }
    }


    /// <summary>The default container of a module of a product type (#2118, server 3.46.20).</summary>
    public sealed record LogDefaultContainerDto
    {
        // A container name (or, with prefix, a name prefix), as a product's module container's. Null: no default (removes it).
        public string Name { get; init; }

        // True: every container whose name starts with name; false or left out: the container of that name.
        public bool? Prefix { get; init; }

        // When the type gave the default its name (UTC): set by the server when the name is added or changed, kept by every
        // other write (switching prefix alone included). Answered only.
        public DateTime? EnteredAt { get; init; }
    }


    /// <summary>
    /// A kind of a module's logs (a category): its name (the field kind), what it reads, a file mask under the module's
    /// folder (files only), its parsing.
    /// </summary>
    public sealed record LogTypeKindDto
    {
        public string Name { get; init; }

        // A file category's mask; null on a container category (one sent with it is not read nor kept).
        public string Mask { get; init; }

        // The name of a parsing of the type; null: the lines are kept as text.
        public string Parsing { get; init; }

        // "files" (the default: null or left out reads as it) or "container" (#2118, server 3.46.18): the module's
        // containers, named on each product (LogModuleContainerDto); at most one per module, listed after its file
        // categories. Read from server 3.46.19: one docker_logs source per product that lists containers for the module.
        // "systemLog" (#2034, server 3.46.27): the computer's own log (the whole journal on Linux, the Event Log channels
        // System and Application on Windows), no mask; the module's only category, one module of a type, no folder.
        public string ReadsFrom { get; init; }
    }


    /// <summary>A parsing of a product type (#2118): name, the regex a record starts with (the lines up to the next match are one record), VRL.</summary>
    public sealed record LogParsingDto
    {
        public string Name { get; init; }

        public string StartPattern { get; init; }

        public string Vrl { get; init; }
    }


    /// <summary>The tree of a product type, replaced as a whole (#2118).</summary>
    public sealed record SetLogProductTypeModulesRequestDto
    {
        public IReadOnlyList<LogTypeModuleDto> Modules { get; init; }

        public IReadOnlyList<LogParsingDto> Parsings { get; init; }

        // The declared kinds switched off on the type (#2118 part 5e), replaced as a whole; null (or left out) keeps them as
        // they are, an empty list switches every one on again.
        public IReadOnlyList<LogSwitchedOffKindDto> SwitchedOffKinds { get; init; }

        // The revision of the type the change was made against; a newer stored one answers 409. Null: no check.
        public long? ExpectedRevision { get; init; }
    }


    /// <summary>A row of a product's module table (#2118).</summary>
    public sealed record LogModuleFolderDto
    {
        public string Module { get; init; }

        public string Folder { get; init; }

        // "administrator" (entered on the product, the folder on every host) or "collector" (reported by the module's
        // collector, #2118 part 4; answered only: a row sent back with it is left out of a write, and stays as it is).
        public string Origin { get; init; }

        // The host a collector reported the folder from; null on an administrator's row and on a collector's row that is
        // the folder on every host (the collector had no computer name). Answered only.
        public string Host { get; init; }
    }


    /// <summary>
    /// A container of a product's module (#2118, server 3.46.18): the module, the container's name, and whether it names
    /// every container whose name starts with it. One container is read for one module of a product.
    /// </summary>
    public sealed record LogModuleContainerDto
    {
        public string Module { get; init; }

        // A container name (or, with prefix, a name prefix): letters, digits, '_', '.' or '-', starting with a letter or
        // digit, up to 128, not only the digits and letters a-f.
        public string Name { get; init; }

        // True: every container whose name starts with name; false or left out: the container of that name.
        public bool? Prefix { get; init; }

        // When the product first listed the name (UTC): set by the server when the name is added or changed, kept by
        // every other write (switching prefix alone included). Answered only.
        public DateTime? EnteredAt { get; init; }
    }


    /// <summary>The module table of a product, replaced as a whole (#2118).</summary>
    public sealed record SetProductLogModulesRequestDto
    {
        public IReadOnlyList<LogModuleFolderDto> Modules { get; init; }

        // The containers of the product's modules (#2118, server 3.46.18), replaced as a whole; null (or left out) keeps
        // them as they are, an empty list removes every one.
        public IReadOnlyList<LogModuleContainerDto> Containers { get; init; }

        // The revision of the product's log model (ProductLogsDto.Revision); a newer stored one answers 409. Null: no check.
        public long? ExpectedRevision { get; init; }
    }


    /// <summary>A row a module's collector reported, to remove (#2118): it comes back if the module reports again.</summary>
    public sealed record RemoveReportedModuleFolderRequestDto
    {
        public string Module { get; init; }

        // The host the row was reported from (any case); null or empty: the module's row for every host.
        public string Host { get; init; }

        // The revision of the product's log model; a newer stored one answers 409. Null: no check.
        public long? ExpectedRevision { get; init; }
    }


    /// <summary>
    /// The product's logs page (#2118): each module of its table with its folder, who set it, its state, and each kind of
    /// it the product's type has, with what its hosts report.
    /// </summary>
    public sealed record ProductModuleLogsDto
    {
        public Guid ProductId { get; init; }

        public string ProductName { get; init; }

        public string ProductType { get; init; }

        public long Revision { get; init; }

        public IReadOnlyList<ProductModuleLogDto> Modules { get; init; }

        // The containers of the product's modules (#2118, server 3.46.18), as stored.
        public IReadOnlyList<LogModuleContainerDto> Containers { get; init; }

        // Each module that reads containers (#2118, server 3.46.19) with its state: the modules of the type with a container
        // category, then those the product lists containers for without one.
        public IReadOnlyList<ProductModuleContainersDto> ContainerModules { get; init; }
    }


    /// <summary>
    /// A module that reads containers (#2118, server 3.46.19): the containers the product lists for it and its container
    /// category, read through one docker_logs source on the Linux hosts.
    /// </summary>
    public sealed record ProductModuleContainersDto
    {
        public string Module { get; init; }

        // The containers read for the module: the product lists them, or (server 3.46.20) the type's default container when
        // the product lists none (SetBy "type").
        public IReadOnlyList<LogModuleContainerDto> Containers { get; init; }

        // "product", "type" (the default from the type) or null (no containers) (#2118, server 3.46.20).
        public string SetBy { get; init; }

        // The type's default container of the module; null when none (#2118, server 3.46.20).
        public LogDefaultContainerDto Default { get; init; }

        // The values of a module row's state: notSent (the type has no container category of the module, the product lists
        // no containers for it, every host is a Windows host, or the server sends it to no host), problem (a host refuses
        // it or reports another state than ok), waiting (no host reports it yet), read.
        public string State { get; init; }

        public string Detail { get; init; }

        // The module's container category (one, or none when the type has none), with its source and what each host reports.
        public IReadOnlyList<ProductModuleKindDto> Kinds { get; init; }
    }


    public sealed record ProductModuleLogDto
    {
        public string Module { get; init; }

        public string Folder { get; init; }

        // "administrator": entered on the product; "collector": reported by the module's collector (#2118, part 4), shown
        // read-only. An administrator's row of a module is read instead of the folders its collectors reported, through the
        // type's kinds and those the module declared, on the hosts ReadOnHosts names.
        public string Origin { get; init; }

        // The host a collector reported the folder from; null on an administrator's row and on a collector's row for every host.
        public string Host { get; init; }

        // On an administrator's row (server 3.46.21), the hosts that alone read its folder: those that report the module, when
        // it reported from named hosts as the row was first added (the server decides it then; a write neither sends nor needs
        // it). Null: every host reads it; on a collector's row, Host says it.
        public IReadOnlyList<string> ReadOnHosts { get; init; }

        // noKinds (the type names no kind of the module: not read), notAllowed (a host refuses its folder: not under the
        // host's readRoots), problem (a host refuses it for another reason), notSent (the server sends it to no host), read
        // (every host that reports it reads it), waiting (no host reports it yet), refused (a collector may not report this
        // folder: the conventional log folder, one above it or one in it; sent to no host).
        public string State { get; init; }

        // The host's or the server's text for a state other than read.
        public string Detail { get; init; }

        public IReadOnlyList<ProductModuleKindDto> Kinds { get; init; }

        // The kinds the module declared through its collector with this row's latest report (#2118 part 5a); empty on an
        // administrator's row. Read from part 5c: each one the type does not override is also in Kinds (origin
        // "application"), with its source and state: of this row, or, when an administrator entered a folder for the module,
        // of the administrator's row (ReadOnHost: this row's host), where it is read; one the type overrides is marked OverriddenByType and is not read, one
        // the type switched off (part 5e) is marked SwitchedOffByType and is not read either.
        public IReadOnlyList<DeclaredLogKindDto> DeclaredKinds { get; init; }
    }


    /// <summary>A kind a module declared through its collector (#2118 part 5a): the shape of a type's kind with its parsing inline.</summary>
    public sealed record DeclaredLogKindDto
    {
        // The value of the field kind of its lines.
        public string Name { get; init; }

        // The files it names under the module's folder.
        public string Mask { get; init; }

        // The regular expression a record starts with; null: each line is a record.
        public string StartPattern { get; init; }

        // Its VRL; null: none.
        public string Vrl { get; init; }

        // The product's type has a kind of the same name in the module (#2118 part 5c): the type's kind is read instead.
        public bool OverriddenByType { get; init; }

        // The product's type switched this kind off (#2118 part 5e): it is read on no product of the type. Never with
        // OverriddenByType: where the type has a kind of the name, that kind wins anyway.
        public bool SwitchedOffByType { get; init; }
    }


    public sealed record ProductModuleKindDto
    {
        public string Kind { get; init; }

        public string SourceId { get; init; }

        // The component id the hosts report it by (src-<key>); null while no configuration is composed.
        public string ComponentId { get; init; }

        // Why the server left it out of a platform's configuration; null when it is in.
        public string Skipped { get; init; }

        // What each host reports for it.
        public IReadOnlyList<ProductModuleKindHostDto> Hosts { get; init; }

        // "type": a kind of the type's tree; "application": a kind the module declared through its collector (#2118 part 5c).
        public string Origin { get; init; }

        // On an administrator's row, the host that alone reads the kind: the one a kind of origin "application" was declared
        // from, or, where the row has ReadOnHosts, one of them (a kind of origin "type" is then listed once per host).
        // Null: every host reads it; on a collector's row, the row's Host says it.
        public string ReadOnHost { get; init; }

        // The kind's own state (the values of the row's state) and its detail: the row's state is the worst of its kinds'.
        public string State { get; init; }

        public string Detail { get; init; }
    }


    public sealed record ProductModuleKindHostDto
    {
        public string Host { get; init; }

        // The host's state of the source (ok, not applied, error, ...).
        public string State { get; init; }

        public string Detail { get; init; }
    }


    public sealed record CreateLogProductTypeRequestDto
    {
        public string Name { get; init; }

        public string Description { get; init; }
    }


    public sealed record UpdateLogProductTypeRequestDto
    {
        public string Description { get; init; }
    }


    public sealed record SetLogProductTypeSourcesRequestDto
    {
        public IReadOnlyList<LogSourceDto> Sources { get; init; }

        // The revision of the type (LogProductTypeDto.Revision) the change was made against; a newer stored one answers
        // 409. Null: no check.
        public long? ExpectedRevision { get; init; }
    }


    /// <summary>The rule set of a product type, replaced as a whole.</summary>
    public sealed record SetLogProductTypeRulesRequestDto
    {
        public IReadOnlyList<LogParsingRuleDto> ParsingRules { get; init; }

        public IReadOnlyList<LogMaskingRuleDto> MaskingRules { get; init; }

        public IReadOnlyList<LogClassRouteDto> ClassRoutes { get; init; }

        public string DefaultClass { get; init; }

        // The revision the change was made against; a newer stored one answers 409. Null: no check.
        public long? ExpectedRevision { get; init; }
    }


    public sealed record LogParsingRuleDto
    {
        public string Id { get; init; }

        // Globs over the module and kind of a line (* and ?); default "*".
        public string Module { get; init; }

        public string Kind { get; init; }

        public IReadOnlyList<LogRuleStepDto> Steps { get; init; }
    }


    public sealed record LogRuleStepDto
    {
        // "parse", "set", "rename", "convert", "timestamp", "drop".
        public string Kind { get; init; }

        // Of a parse step: "regex", "json", "logfmt", "keyValue".
        public string Parser { get; init; }

        public string Field { get; init; }

        public string Source { get; init; }

        public string Value { get; init; }

        public string Pattern { get; init; }

        public string Format { get; init; }

        // Of a convert step: "upper", "lower", "integer", "float", "boolean".
        public string To { get; init; }

        public IReadOnlyList<string> Values { get; init; }

        public IReadOnlyDictionary<string, string> Table { get; init; }
    }


    public sealed record LogMaskingRuleDto
    {
        public string Id { get; init; }

        // "fixTags", "jsonKeys", "regex".
        public string Kind { get; init; }

        public IReadOnlyList<int> Tags { get; init; }

        public IReadOnlyList<string> Keys { get; init; }

        public string Pattern { get; init; }

        public string Replacement { get; init; }
    }


    public sealed record LogClassRouteDto
    {
        public string Module { get; init; }

        public string Kind { get; init; }

        public string Class { get; init; }
    }


    public sealed record LogMaskingRulesDto
    {
        public IReadOnlyList<LogMaskingRuleDto> Rules { get; init; }

        public long Revision { get; init; }

        // The stored masking rules cannot be read: Rules is empty in their place, no product gets its host rules, and a
        // change is refused (409) until the row is repaired. Absent when the row reads.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<string> UnreadableRows { get; init; }
    }


    public sealed record SetLogMaskingRulesRequestDto
    {
        public IReadOnlyList<LogMaskingRuleDto> Rules { get; init; }

        // The revision of the masking rules (LogMaskingRulesDto.Revision) the change was made against; a newer stored one
        // answers 409. Null: no check.
        public long? ExpectedRevision { get; init; }
    }


    /// <summary>A log name of any product: its own name, an extra one, or one a deleted product left.</summary>
    public sealed record LogNameListItemDto
    {
        public string Name { get; init; }

        public string Tenant { get; init; }

        public Guid ProductId { get; init; }

        public string ProductName { get; init; }

        public string Origin { get; init; }

        // The product was deleted: the name stays reserved until released.
        public bool Orphaned { get; init; }
    }


    public sealed record ReleasedLogNamesDto
    {
        public Guid ProductId { get; init; }

        public IReadOnlyList<string> Released { get; init; }
    }


    /// <summary>The values of the name field the last listing of the store found.</summary>
    public sealed record StoreLogNamesDto
    {
        public bool IsConfigured { get; init; }

        // Null: not listed yet.
        public DateTime? ListedAt { get; init; }

        public IReadOnlyList<StoreLogNameDto> Names { get; init; }
    }


    public sealed record StoreLogNameDto
    {
        public string Tenant { get; init; }

        public string Name { get; init; }

        public long Lines { get; init; }

        // Null: attached to no product.
        public Guid? ProductId { get; init; }
    }


    public sealed record FolderLogTenantDto
    {
        public Guid FolderId { get; init; }

        public string Tenant { get; init; }

        // No tenant of its own: the shared default.
        public bool IsDefault { get; init; }

        // The stored tenant cannot be read: Tenant is null, and a change is refused (409) until the row is repaired.
        // Absent when the row reads.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<string> UnreadableRows { get; init; }
    }


    public sealed record SetFolderLogTenantRequestDto
    {
        // Null or empty: the shared default tenant.
        public string Tenant { get; init; }
    }


    /// <summary>
    /// The transforms of the host Vector configuration the product's rules make (masking, parsing, class routes), with
    /// their revision: what step 3 puts into each host configuration of the product.
    /// </summary>
    public sealed record ProductLogHostRulesDto
    {
        public Guid ProductId { get; init; }

        public string Revision { get; init; }

        public JsonObject Transforms { get; init; }
    }


    /// <summary>
    /// The host configuration of the product's agents (#2038) and what the agents do with it: for each platform its state
    /// and version, the files with their versions and what became of each source; the keys that fetched it, and what each
    /// host reports. The write logins are not shown. <see cref="ShippingHosts"/> is the same in plain words, with the hosts
    /// whose agent belongs to another product and ships this one too (#2118 part 6d).
    /// </summary>
    public sealed record ProductLogHostsDto
    {
        public Guid ProductId { get; init; }

        // linux, then windows (#2040, part W2).
        public IReadOnlyList<ProductLogHostPlatformDto> Platforms { get; init; } = [];

        // Since the server started.
        public IReadOnlyList<ProductLogHostDeliveryDto> Deliveries { get; init; } = [];

        public IReadOnlyList<ProductLogHostStateDto> Hosts { get; init; } = [];

        // By host name; a host without one last.
        public IReadOnlyList<ProductLogShippingHostDto> ShippingHosts { get; init; } = [];
    }

    /// <summary>
    /// A host that ships the product's logs, through an agent of this product or of another one (#2118 part 6d). Nothing in
    /// it tells which, nor what else the agent ships.
    /// </summary>
    public sealed record ProductLogShippingHostDto
    {
        // The host's name; null when the agent does not say it.
        public string Host { get; init; }

        // applied, waiting or refused.
        public string State { get; init; }

        // What the state means here, in plain words: why the host refused, or what it waits for.
        public string Text { get; init; }

        public DateTime? LastReport { get; init; }

        // Nothing heard from the agent for over 10 minutes (it reports every minute).
        public bool Silent { get; init; }
    }

    /// <summary>The host configuration of one platform.</summary>
    public sealed record ProductLogHostPlatformDto
    {
        // linux or windows.
        public string Platform { get; init; }

        // composed, storeOff, nothingToSend or refused.
        public string State { get; init; }

        public string Version { get; init; }

        // Why it is not composed.
        public string Reason { get; init; }

        public IReadOnlyList<ProductLogHostFileDto> Files { get; init; } = [];

        public IReadOnlyList<ProductLogHostSourceDto> Sources { get; init; } = [];

        // The configuration served instead to the agents that take module containers (#2118, server 3.46.19: Linux agents
        // from 0.18.18), with its own state, version, files and sources; null when the product has none or the platform is
        // not Linux. The fields above are what every other agent gets.
        public ProductLogHostPlatformDto ModuleContainers { get; init; }

        // The configuration served to the agents that read the computer's own log (server 3.46.27: Linux agents from
        // 0.21.0, Windows agents from 0.11.0), with its own state, version, files and sources; a source it leaves out says
        // why; null where none is composed (an additional product). The fields above are what an older agent gets.
        public ProductLogHostPlatformDto WithSystemLog { get; init; }
    }

    public sealed record ProductLogHostFileDto
    {
        public string Name { get; init; }

        public string Version { get; init; }
    }

    public sealed record ProductLogHostSourceDto
    {
        public string SourceId { get; init; }

        public string Kind { get; init; }

        public bool FromProductType { get; init; }

        public string ComponentId { get; init; }

        public string File { get; init; }

        // Why the source is not in the configuration.
        public string Skipped { get; init; }
    }

    public sealed record ProductLogHostDeliveryDto
    {
        public string KeyName { get; init; }

        // The platform whose configuration the key fetched.
        public string Platform { get; init; }

        // own, or additional: fetched by an agent of another product to run beside its own (#2118 part 6b).
        public string As { get; init; }

        public string Version { get; init; }

        public DateTime At { get; init; }

        public string From { get; init; }
    }

    public sealed record ProductLogHostStateDto
    {
        // The path of the agent's sensors under the product.
        public string Host { get; init; }

        // How a person knows the host (#2118): its name, else the path above when the agent does not say its name.
        public string Name { get; init; }

        // The platform whose configuration has the reported version; null when none has it.
        public string Platform { get; init; }

        public string Version { get; init; }

        public bool Applied { get; init; }

        // The version is the one the server composes now for the host's platform.
        public bool Current { get; init; }

        public string Problem { get; init; }

        public string Status { get; init; }

        public DateTime At { get; init; }

        public IReadOnlyList<ProductLogHostSourceStateDto> Sources { get; init; } = [];
    }

    public sealed record ProductLogHostSourceStateDto
    {
        public string ComponentId { get; init; }

        public string SourceId { get; init; }

        public string State { get; init; }

        public string Detail { get; init; }

        public DateTime At { get; init; }
    }
}
