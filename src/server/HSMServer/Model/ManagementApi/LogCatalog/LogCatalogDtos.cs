using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Text.Json.Serialization;

namespace HSMServer.Model.ManagementApi.LogCatalog
{
    // The wire shapes of the log catalog (#2042): where the logs of a product are and how to query them, for people and
    // AI agents. Never a write address, a login, a secret file name, a source path, a mask or the text of a rule. The
    // contract is pinned by tests/contracts/product-logs/log-catalog.json.


    /// <summary>The REST answer: a page of product catalogs, with the guide and the state of the store.</summary>
    [Description("A page of product log catalogs with the guide for reading them.")]
    public sealed record LogCatalogDto
    {
        /// <summary>How readers reach the store: "store", "gate", "none" or "off".</summary>
        [Description("How readers reach the store: 'store' (straight to the store, under its own access), 'gate' (HSM's read gate), 'none' (not readable from outside yet), 'off' (no store configured).")]
        public string ReadPath { get; init; }

        [Description("Whether a log store is configured; without one no product has a store to query.")]
        public bool StoreConfigured { get; init; }

        [Description("When the store's streams were last read (UTC); the `observed` logs are from then. Null before the first read.")]
        public DateTime? ObservedAt { get; init; }

        [Description("The version of the guide; it changes whenever its text does.")]
        public string GuideVersion { get; init; }

        [Description("The rules for reading product logs. Read them before the first query.")]
        public List<LogCatalogGuideRuleDto> Guide { get; init; } = [];

        [Description("The product catalogs of the served page.")]
        public List<ProductLogCatalogDto> Items { get; init; } = [];

        /// <summary>1-based page number (a page request beyond the end returns the last page).</summary>
        public int Page { get; init; }

        /// <summary>Effective page size (1..200; default 50).</summary>
        public int PageSize { get; init; }

        /// <summary>Total item count across all pages.</summary>
        public int TotalCount { get; init; }

        /// <summary>Total page count (0 when the collection is empty).</summary>
        public int TotalPages { get; init; }
    }


    [Description("One rule of the guide.")]
    public sealed record LogCatalogGuideRuleDto
    {
        [Description("Stable id of the rule: each-store, native-api, narrow, truncation, untrusted, secrets, retention-duplicates, auth, parsed-fields.")]
        public string Id { get; init; }

        [Description("The rule.")]
        public string Text { get; init; }
    }


    /// <summary>The logs of one root product: names, stores, classes, logs and fields.</summary>
    [Description("The logs of one root product: its log names, the stores holding them with how to query each, its classes, logs and fields.")]
    public sealed record ProductLogCatalogDto
    {
        public Guid ProductId { get; init; }

        public string ProductName { get; init; }

        [Description("The product type: names the log format of its products; null when none.")]
        public string ProductType { get; init; }

        [Description("Whether the product's logs are in use (a type, a log name beyond its own, or a source). A product not in use has no lines yet.")]
        public bool LogsInUse { get; init; }

        [Description("The tenant (AccountID:ProjectID) of the product's folder, where its new lines are written.")]
        public string Tenant { get; init; }

        [Description("The log names of the product: lines whose name field holds one of them belong to it. Its own name first.")]
        public List<LogCatalogNameDto> Names { get; init; } = [];

        [Description("One entry per storage class and tenant holding one of the product's names. Query every one and merge by _time.")]
        public List<LogCatalogStoreDto> Stores { get; init; } = [];

        [Description("The product type's class routes: application and log globs to a storage class, first match wins.")]
        public List<LogCatalogClassRouteDto> ClassRoutes { get; init; } = [];

        [Description("The class of every application and log no route matches: the type's default class, else the store's.")]
        public string DefaultClass { get; init; }

        [Description("The applications and logs of the product: declared by its sources and observed in the store in the last 7 days.")]
        public List<LogCatalogLogDto> Logs { get; init; } = [];

        [Description("Observed applications and logs left out because their names are not plain (letters, digits, '.', '_', '-', at most 64).")]
        public int ObservedSkipped { get; init; }

        public LogCatalogFieldsDto Fields { get; init; }

        [Description("The saved queries of the product type: LogsQL queries written for every product of the type. Run links[].query on its store: the query limited to this product, as filter (query), the parentheses around the part before the first '|'.")]
        public List<LogCatalogSavedQueryDto> SavedQueries { get; init; } = [];

        [Description("The revision of the product type's rules; null without a type.")]
        public long? RulesRevision { get; init; }

        [Description("The stored rows this answer comes from that cannot be read: when not empty, the answer is partial.")]
        public List<string> UnreadableRows { get; init; } = [];
    }


    public sealed record LogCatalogNameDto
    {
        public string Name { get; init; }

        [Description("The tenant (AccountID:ProjectID) the lines under this name are in.")]
        public string Tenant { get; init; }
    }


    [Description("A saved query of the product type, and where it opens in the store's web UI.")]
    public sealed record LogCatalogSavedQueryDto
    {
        public string Name { get; init; }

        public string Description { get; init; }

        [Description("The query language: logsql.")]
        public string Language { get; init; }

        [Description("The query as the administrator saved it: not limited to this product. Run links[].query instead; composed by hand it is the store's filter (query), the parentheses around the part before the first '|' outside quotes, never the filter and the query side by side (an 'or' in the query would take in other products' lines).")]
        public string Query { get; init; }

        [Description("One per store of the product, in the order of stores: the query in the store's web UI, over the last hour.")]
        public List<LogCatalogQueryLinkDto> Links { get; init; } = [];
    }


    public sealed record LogCatalogQueryLinkDto
    {
        public string Class { get; init; }

        public string Tenant { get; init; }

        public const string ProductScope = "product";
        public const string TypeScope = "type";

        [Description("The saved query to run on this store: its filter (query), the parentheses around the part before the first '|' outside quotes, so it reads only this product's lines (scope 'product'). As written when it cannot be limited (scope 'type').")]
        public string Query { get; init; }

        [Description("'product': query reads only this product's lines. 'type': the query has a comment before its first '|', parentheses that do not pair, or a union or join pipe, so it is given as written and its results can hold other products' lines.")]
        public string Scope { get; init; }

        [Description("The store's web UI (vmui) with the query, behind HSM's read gate; null when the store is not HSM's bundled one.")]
        public string Url { get; init; }
    }


    [Description("One storage class in one tenant, and how to query the product's lines in it.")]
    public sealed record LogCatalogStoreDto
    {
        public string Class { get; init; }

        public string Tenant { get; init; }

        [Description("How long the store keeps lines, in days; null when unknown.")]
        public double? RetentionDays { get; init; }

        public LogCatalogQueryDto Query { get; init; }

        [Description("The field that holds the log name in this store.")]
        public string NameField { get; init; }

        [Description("The stream fields of the tenant's lines.")]
        public List<string> StreamFields { get; init; } = [];

        [Description("The LogsQL filter of the product's names in this tenant: put it first in every query.")]
        public string Filter { get; init; }

        [Description("When HSM last read this store's streams (UTC), the source of `logs[].observed`; null before the first read.")]
        public DateTime? ObservedAt { get; init; }

        [Description("Whether that read was cut off at its limit: a log not marked observed may still have lines here.")]
        public bool ObservedTruncated { get; init; }

        [Description("Why the streams of this store cannot be read; null when they can. Its logs are then never marked observed.")]
        public string ObservedUnavailable { get; init; }
    }


    [Description("Where and how to query a store.")]
    public sealed record LogCatalogQueryDto
    {
        [Description("'store' (straight to the store), 'gate' (HSM's read gate) or 'none' (not readable from outside; see unavailable).")]
        public string Via { get; init; }

        [Description("The base address; append the API's paths (/select/logsql/query). Null when it cannot be queried.")]
        public string Url { get; init; }

        [Description("The store's web UI for a person; null when none.")]
        public string Ui { get; init; }

        [Description("The query API: 'victorialogs'.")]
        public string Api { get; init; }

        [Description("The query language: 'logsql'.")]
        public string Language { get; init; }

        [Description("How to authenticate: 'storeLogin' (a read login of the store, from its operator), 'hsmToken' (an HSM token at the gate) or 'none'.")]
        public string Auth { get; init; }

        [Description("The headers that select the tenant; send them with every request.")]
        public LogCatalogTenantHeadersDto Headers { get; init; }

        [Description("Why the store cannot be queried; null when it can.")]
        public string Unavailable { get; init; }
    }


    public sealed record LogCatalogTenantHeadersDto
    {
        [JsonPropertyName("AccountID")]
        public string AccountId { get; init; }

        [JsonPropertyName("ProjectID")]
        public string ProjectId { get; init; }
    }


    public sealed record LogCatalogClassRouteDto
    {
        public string Application { get; init; }

        public string Log { get; init; }

        public string Class { get; init; }
    }


    [Description("An application and log of the product in one class and tenant.")]
    public sealed record LogCatalogLogDto
    {
        public string Application { get; init; }

        public string Log { get; init; }

        public string Class { get; init; }

        public string Tenant { get; init; }

        [Description("Named by a source of the product in HSM.")]
        public bool Declared { get; init; }

        [Description("Found in the store in the last 7 days.")]
        public bool Observed { get; init; }

        [Description("Lines found in the store in the last 7 days; 0 when not observed.")]
        public long Lines { get; init; }
    }


    [Description("The fields of the product's lines that can be filtered on.")]
    public sealed record LogCatalogFieldsDto
    {
        [Description("The store's own fields: _time, _msg, _stream, _stream_id.")]
        public List<string> Store { get; init; } = [];

        [Description("The fields HSM's host configuration sets on every line: the name field, product_type, host, application, log.")]
        public List<string> Stamped { get; init; } = [];

        [Description("Fields set only on lines that were cut, re-timed or failed a masking or parsing rule.")]
        public List<string> Markers { get; init; } = [];

        [Description("Fields the product type's rules add for the applications and logs their globs match.")]
        public List<LogCatalogParsedFieldDto> Parsed { get; init; } = [];

        [Description("Where a parser adds whatever fields a line holds (json, logfmt, keyValue).")]
        public List<LogCatalogDynamicFieldsDto> Dynamic { get; init; } = [];
    }


    public sealed record LogCatalogParsedFieldDto
    {
        public string Name { get; init; }

        [Description("Glob of the applications the rule runs on.")]
        public string Application { get; init; }

        [Description("Glob of the logs the rule runs on.")]
        public string Log { get; init; }

        [Description("The step that adds it: 'regex', 'set', 'rename' or 'convert'.")]
        public string Step { get; init; }
    }


    public sealed record LogCatalogDynamicFieldsDto
    {
        public string Application { get; init; }

        public string Log { get; init; }

        [Description("'json', 'logfmt' or 'keyValue'.")]
        public string Parser { get; init; }
    }
}
