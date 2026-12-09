using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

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

        // The module table (#2118): added to the row; a server before it ignores the field and drops it on its next write
        // of the row.
        public List<LogModuleFolderEntity> ModuleFolders { get; set; }

        public long Revision { get; set; }


        public override string ToString() => $"log model of product {ProductId}";
    }


    /// <summary>A row of a product's module table (#2118): a module and its log folder.</summary>
    public sealed class LogModuleFolderEntity
    {
        public string Module { get; set; }

        public string Folder { get; set; }

        public byte Origin { get; set; }

        // The host a collector reported the folder from (#2118, part 4); null on an administrator's row and on a collector's
        // row for every host. Added to the row: a server before it ignores the field.
        public string Host { get; set; }

        // The kinds the module declared with its report (#2118 part 5a); null when it declared none, so a row without them
        // is stored as before. A server before it ignores the field and drops it at its next write of the row.
        public List<LogDeclaredKindEntity> Kinds { get; set; }
    }


    /// <summary>A kind a module declared through its collector (#2118 part 5a): the kind with its parsing inline.</summary>
    public sealed class LogDeclaredKindEntity
    {
        public string Name { get; set; }

        public string Mask { get; set; }

        public string StartPattern { get; set; }

        public string Vrl { get; set; }
    }


    /// <summary>A module of a product type's tree (#2118) and its kinds.</summary>
    public sealed class LogTypeModuleEntity
    {
        public string Name { get; set; }

        public List<LogTypeKindEntity> Kinds { get; set; } = [];
    }


    public sealed class LogTypeKindEntity
    {
        public string Name { get; set; }

        public string Mask { get; set; }

        // The name of the type's parsing the kind chose; null: none.
        public string Parsing { get; set; }
    }


    /// <summary>A declared kind switched off on a product type (#2118 part 5e): the module and the kind name.</summary>
    public sealed class LogSwitchedOffKindEntity
    {
        public string Module { get; set; }

        public string Kind { get; set; }
    }


    /// <summary>A parsing of a product type (#2118): its name, the start of a record and VRL.</summary>
    public sealed class LogParsingEntity
    {
        public string Name { get; set; }

        public string StartPattern { get; set; }

        public string Vrl { get; set; }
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

        // Stored under the fields' first names (application, log) of #2037; #2118 renamed the fields to module and kind.
        [JsonPropertyName("Application")]
        public string Module { get; set; }

        [JsonPropertyName("Log")]
        public string LogKind { get; set; }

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

        // The tree module -> kind -> parsing (#2118): added to the row, as the module table is to a product's.
        public List<LogTypeModuleEntity> Modules { get; set; }

        public List<LogParsingEntity> Parsings { get; set; }

        // The declared kinds switched off on the type (#2118 part 5e); null when there are none, so a row without them is
        // stored as before and a row stored before reads as one without them.
        public List<LogSwitchedOffKindEntity> SwitchedOffKinds { get; set; }

        public long Revision { get; set; }


        public override string ToString() => $"log product type {Name}";
    }


    public sealed class LogParsingRuleEntity
    {
        public string Id { get; set; }

        // Stored under the fields' first names (application, log) of #2037; #2118 renamed the fields to module and kind.
        [JsonPropertyName("Application")]
        public string Module { get; set; }

        [JsonPropertyName("Log")]
        public string Kind { get; set; }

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
        // Stored under the fields' first names (application, log) of #2037; #2118 renamed the fields to module and kind.
        [JsonPropertyName("Application")]
        public string Module { get; set; }

        [JsonPropertyName("Log")]
        public string Kind { get; set; }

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
    /// The log-based sensors of a product type (#2041): structured statistics queries, in a row of their own beside the
    /// type's row (saving them changes nothing a host configuration is made from).
    /// </summary>
    public sealed class LogTypeSensorsEntity
    {
        public string TypeName { get; set; }

        public List<LogSensorDefinitionEntity> Definitions { get; set; } = [];

        public long Revision { get; set; }


        public override string ToString() => $"log-based sensors of product type {TypeName}";
    }


    public sealed class LogSensorDefinitionEntity
    {
        public string Id { get; set; }

        public string Name { get; set; }

        public string Description { get; set; }

        public string Filter { get; set; }

        public byte Stat { get; set; }

        public string Field { get; set; }

        public byte Group { get; set; }

        public int PeriodMinutes { get; set; }

        public int WindowMinutes { get; set; }

        public int? Unit { get; set; }

        // Both set, or neither: the condition of the Error status.
        public byte? AlertOperation { get; set; }

        public double? AlertTarget { get; set; }
    }


    /// <summary>
    /// The saved queries of a product type (#2043): LogsQL queries readers open from the log catalog, in a row of their own
    /// beside the type's row (saving them changes nothing a host configuration is made from).
    /// </summary>
    public sealed class LogTypeQueriesEntity
    {
        public string TypeName { get; set; }

        public List<LogSavedQueryEntity> Queries { get; set; } = [];

        public long Revision { get; set; }


        public override string ToString() => $"saved queries of product type {TypeName}";
    }


    public sealed class LogSavedQueryEntity
    {
        public string Id { get; set; }

        public string Name { get; set; }

        public string Description { get; set; }

        // The query language: "logsql".
        public string Language { get; set; }

        public string Query { get; set; }
    }


    /// <summary>
    /// Where the sensors from logs (#2041) stopped, so that a restart catches up its downtime: the end of the last window
    /// each job posted, and the streams seen with what is posted for them.
    /// </summary>
    public sealed class LogSensorStateEntity
    {
        public List<LogSensorCursorEntity> Cursors { get; set; } = [];

        public List<LogSensorStreamEntity> Streams { get; set; } = [];

        // Product-level sensors posted every window once created: product id and the definition's key.
        public List<LogSensorPostingEntity> Products { get; set; } = [];
    }


    public sealed class LogSensorCursorEntity
    {
        // The job: its kind, class, tenant (and product type and definition).
        public string Job { get; set; }

        // UTC ticks of the end of the last window handed to the products.
        public long EndTicks { get; set; }
    }


    public sealed class LogSensorStreamEntity
    {
        public Guid ProductId { get; set; }

        // Stored under the fields' first names (application, log) of #2037; #2118 renamed the fields to module and kind.
        [JsonPropertyName("Application")]
        public string Module { get; set; }

        [JsonPropertyName("Log")]
        public string Kind { get; set; }

        // The class and tenant (AccountID:ProjectID) the stream was last seen in.
        public string Class { get; set; }

        public string Tenant { get; set; }

        // UTC ticks: the end of the last window with lines, and the time of the last line.
        public long SeenTicks { get; set; }

        public long LastLineTicks { get; set; }

        // What is posted every window once created: "credentials" and the keys of definitions.
        public List<string> Posting { get; set; } = [];
    }


    public sealed class LogSensorPostingEntity
    {
        public Guid ProductId { get; set; }

        public string Key { get; set; }
    }


    /// <summary>
    /// The rows of one kind as a read found them: those it could parse, and the keys of those it could not (kept as they
    /// are; never taken for an absent row and overwritten).
    /// </summary>
    public sealed record ProductLogsRows<T>(List<T> Rows, List<string> UnreadableKeys);
}
