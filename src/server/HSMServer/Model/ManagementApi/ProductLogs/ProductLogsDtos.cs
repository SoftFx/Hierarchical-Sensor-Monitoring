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

        // What the product's hosts read: its own sources, its type's (unless switched off) and the conventional ones.
        public IReadOnlyList<EffectiveLogSourceDto> EffectiveSources { get; init; }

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
        // Generated from the kind and the application and log when omitted; "convention:root" and
        // "convention:containers" change or switch off the conventional sources.
        public string Id { get; init; }

        // "folder", "windowsEventLog", "journal", "containers".
        public string Kind { get; init; }

        // "administrator", "convention", "collector"; answered, ignored on writes.
        public string Origin { get; init; }

        public bool? Enabled { get; init; }

        public string Application { get; init; }

        public string Log { get; init; }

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

        public long Revision { get; init; }

        public IReadOnlyList<Guid> ProductIds { get; init; }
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

        // Globs over the application and log of a line (* and ?); default "*".
        public string Application { get; init; }

        public string Log { get; init; }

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
        public string Application { get; init; }

        public string Log { get; init; }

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
    /// host reports. The write logins are not shown.
    /// </summary>
    public sealed record ProductLogHostsDto
    {
        public Guid ProductId { get; init; }

        // linux, then windows (#2040, part W2).
        public IReadOnlyList<ProductLogHostPlatformDto> Platforms { get; init; } = [];

        // Since the server started.
        public IReadOnlyList<ProductLogHostDeliveryDto> Deliveries { get; init; } = [];

        public IReadOnlyList<ProductLogHostStateDto> Hosts { get; init; } = [];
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

        public string Version { get; init; }

        public DateTime At { get; init; }

        public string From { get; init; }
    }

    public sealed record ProductLogHostStateDto
    {
        // The path of the agent's sensors under the product.
        public string Host { get; init; }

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
