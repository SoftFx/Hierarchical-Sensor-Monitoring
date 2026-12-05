using System;
using System.Collections.Generic;

namespace HSMDatabase.AccessManager.DatabaseEntities.ProductLogs
{
    // The log model of product logs (#2037, ADR-0026) is stored in rows of its own in the configuration database, never in
    // ProductEntity or FolderEntity: a server that predates it rebuilds those two entities from its own model on every
    // edit and would drop any field it does not know. Rows under their own key prefixes are never read nor written by
    // such a server, so a downgrade leaves them as they are. No row is stored under a bare guid key: the sensor-type walk
    // of the database reads those as sensors.
    //
    // Classes, not records, serialized with the parameterless JsonSerializer overload (as the dump password rows): an
    // optional value that equals its type's default is still written.


    /// <summary>The log model of one root product: its type, extra log names and log sources.</summary>
    public sealed class ProductLogsEntity
    {
        public Guid ProductId { get; set; }

        public string ProductType { get; set; }

        // The product's name as this model last saw it: a rename made while the model was not running (a downgraded
        // server) is found at load and the old name kept.
        public string LastSeenOwnName { get; set; }

        // UTC ticks of the product's deletion; null while the product exists. The names of a deleted product stay
        // reserved, listed as orphaned, until an administrator releases them.
        public long? OrphanedTicks { get; set; }

        public List<LogNameEntity> Names { get; set; } = [];

        public List<LogSourceEntity> Sources { get; set; } = [];

        public List<string> DisabledTypeSourceIds { get; set; } = [];

        public long Revision { get; set; }


        public override string ToString() => $"log model of product {ProductId}";
    }


    public sealed class LogNameEntity
    {
        public string Name { get; set; }

        // AccountID:ProjectID; null: the tenant of the product's folder.
        public string Tenant { get; set; }

        public byte Origin { get; set; }

        public long AddedTicks { get; set; }

        public string AddedBy { get; set; }
    }


    public sealed class LogSourceEntity
    {
        public string Id { get; set; }

        public byte Kind { get; set; }

        public byte Origin { get; set; }

        public bool Enabled { get; set; } = true;

        public string Application { get; set; }

        public string Log { get; set; }

        // Folder.
        public string Path { get; set; }

        public List<string> Include { get; set; }

        public List<string> Exclude { get; set; }

        public bool DeleteUploaded { get; set; }

        public int? FingerprintLines { get; set; }

        public int? SkipHeaderLines { get; set; }

        // Windows Event Log.
        public List<string> Channels { get; set; }

        public string EventFilter { get; set; }

        // System journal.
        public List<string> Units { get; set; }

        // Containers.
        public List<string> IncludeNames { get; set; }

        public List<string> ExcludeNames { get; set; }

        public List<string> IncludeImages { get; set; }

        public List<string> ExcludeImages { get; set; }

        public List<string> IncludeLabels { get; set; }

        public List<string> ExcludeLabels { get; set; }
    }


    /// <summary>A product type: the log format of its products, with their shared sources and rules.</summary>
    public sealed class LogProductTypeEntity
    {
        public string Name { get; set; }

        public string Description { get; set; }

        public List<LogSourceEntity> Sources { get; set; } = [];

        public List<LogParsingRuleEntity> ParsingRules { get; set; } = [];

        public List<LogMaskingRuleEntity> MaskingRules { get; set; } = [];

        public List<LogClassRouteEntity> ClassRoutes { get; set; } = [];

        public string DefaultClass { get; set; }

        public long Revision { get; set; }


        public override string ToString() => $"log product type {Name}";
    }


    public sealed class LogParsingRuleEntity
    {
        public string Id { get; set; }

        public string Application { get; set; }

        public string Log { get; set; }

        public List<LogRuleStepEntity> Steps { get; set; } = [];
    }


    public sealed class LogRuleStepEntity
    {
        public byte Kind { get; set; }

        // The parser of a parse step (regex, json, logfmt, keyValue).
        public byte Parser { get; set; }

        public string Field { get; set; }

        public string Source { get; set; }

        public string Value { get; set; }

        public string Pattern { get; set; }

        public string Format { get; set; }

        public string To { get; set; }

        public List<string> Values { get; set; }

        public Dictionary<string, string> Table { get; set; }
    }


    public sealed class LogMaskingRuleEntity
    {
        public string Id { get; set; }

        public byte Kind { get; set; }

        public List<int> Tags { get; set; }

        public List<string> Keys { get; set; }

        public string Pattern { get; set; }

        public string Replacement { get; set; }
    }


    public sealed class LogClassRouteEntity
    {
        public string Application { get; set; }

        public string Log { get; set; }

        public string Class { get; set; }
    }


    /// <summary>The settings of product logs that belong to no product or type: the masking rules of all types.</summary>
    public sealed class LogSettingsEntity
    {
        public List<LogMaskingRuleEntity> MaskingRules { get; set; } = [];

        public long Revision { get; set; }
    }


    /// <summary>The tenant of a folder's products in the log store; no row: the shared default tenant.</summary>
    public sealed class FolderLogTenantEntity
    {
        public Guid FolderId { get; set; }

        public string Tenant { get; set; }
    }


    /// <summary>
    /// The rows of one kind as a read found them: those it could parse, and the keys of those it could not (kept as they
    /// are; never taken for an absent row and overwritten).
    /// </summary>
    public sealed record ProductLogsRows<T>(List<T> Rows, List<string> UnreadableKeys);
}
