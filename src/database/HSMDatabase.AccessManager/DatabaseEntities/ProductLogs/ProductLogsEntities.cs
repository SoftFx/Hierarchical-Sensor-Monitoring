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

        // The containers of the product's modules (#2118, server 3.46.18). Not written while there are none, so a row
        // without them is stored byte for byte as before; a server before it ignores the field and drops it on its next
        // write of the row.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<LogModuleContainerEntity> ModuleContainers { get; set; }

        // Since when the product has used its type's default container of a module (#2118, server 3.46.20). Not written
        // while there are none, so a row without them is stored byte for byte as before; a server before it ignores the
        // field and drops it on its next write of the row.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<LogModuleSinceEntity> DefaultContainersSince { get; set; }

        // The product's agent has reported its own log folder once, and whether the product takes the agent's template was
        // decided then (server 3.46.26). Not written while false, so a row without it is stored byte for byte as before; a
        // server before it ignores the field and drops it on its next write of the row.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool AgentTemplateDecided { get; set; }

        public long Revision { get; set; }


        public override string ToString() => $"log model of product {ProductId}";
    }


    /// <summary>A container of a product's module (#2118): the module, the name or name prefix, and when it was entered.</summary>
    public sealed class LogModuleContainerEntity
    {
        public string Module { get; set; }

        public string Name { get; set; }

        // True: every container whose name starts with Name; false: the container of that name.
        public bool Prefix { get; set; }

        // UTC ticks of when the product listed the name.
        public long EnteredTicks { get; set; }
    }


    /// <summary>Since when a product has used its type's default container of a module (#2118, server 3.46.20).</summary>
    public sealed class LogModuleSinceEntity
    {
        public string Module { get; set; }

        // UTC ticks.
        public long SinceTicks { get; set; }
    }


    /// <summary>The default container of a module of a product type (#2118, server 3.46.20).</summary>
    public sealed class LogDefaultContainerEntity
    {
        public string Name { get; set; }

        // True: every container whose name starts with Name; false: the container of that name.
        public bool Prefix { get; set; }

        // UTC ticks of when the type got the name.
        public long EnteredTicks { get; set; }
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

        // An administrator's row that took the place of folders named hosts had reported (#2118, server 3.46.21): those hosts
        // read it, under their own source ids. Not written while false, so every other row is stored byte for byte as
        // before; a server before it ignores the field and drops it at its next write of the row.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool OfReportingHosts { get; set; }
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

        // The module's file categories.
        public List<LogTypeKindEntity> Kinds { get; set; } = [];

        // The module's container category (#2118, server 3.46.18), its mask always null; a list of at most one. Kept apart
        // from Kinds so that a server before it, which would read it as a file category without a mask, ignores it (and drops
        // it on its next write of the row). Not written while the module has none, so such a row is stored as before.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<LogTypeKindEntity> ContainerKinds { get; set; }

        // The name of the category that reads the computer's own log (server 3.46.27); it has nothing but a name. Not written
        // while the module has none; a server before it ignores it and drops it on its next write of the row.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string SystemLogKind { get; set; }

        // The module's default container (#2118, server 3.46.20). Not written while the module has none, so such a row is
        // stored as before; a server before it ignores it and drops it on its next write of the row.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public LogDefaultContainerEntity DefaultContainer { get; set; }

        // The folder of a module that reads files (#2118, mockup v4). Not written while the module has none.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string Folder { get; set; }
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

        // The template of the agents' own logs was created once (server 3.46.26): not again when an administrator deletes it.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool AgentTemplateCreated { get; set; }

        // The same of the template of the server's own log (server 3.46.34).
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool ServerTemplateCreated { get; set; }
    }


    /// <summary>The tenant of a folder's products in the log store; no row: the shared default tenant.</summary>
    public sealed class FolderLogTenantEntity
    {
        public Guid FolderId { get; set; }

        public string Tenant { get; set; }
    }


    /// <summary>
    /// Where the sensors from logs (#2041) stopped, so that a restart catches up its downtime: the end of the last window
    /// each job posted, and the streams seen. A row of an earlier build has two more fields, a stream's "Posting" and
    /// "Products": they are not read, and the next write leaves them out; do not use the names for anything else.
    /// </summary>
    public sealed class LogSensorStateEntity
    {
        public List<LogSensorCursorEntity> Cursors { get; set; } = [];

        public List<LogSensorStreamEntity> Streams { get; set; } = [];
    }


    public sealed class LogSensorCursorEntity
    {
        // The job: its kind, class and tenant.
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
    }


    /// <summary>
    /// The rows of one kind as a read found them: those it could parse, and the keys of those it could not (kept as they
    /// are; never taken for an absent row and overwritten).
    /// </summary>
    public sealed record ProductLogsRows<T>(List<T> Rows, List<string> UnreadableKeys);
}
