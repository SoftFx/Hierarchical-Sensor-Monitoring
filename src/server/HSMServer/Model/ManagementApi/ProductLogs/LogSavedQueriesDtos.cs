using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using HSMServer.Core.ProductLogs;

namespace HSMServer.Model.ManagementApi.ProductLogs
{
    // The wire shapes of the saved queries of a product type (#2043).


    /// <summary>The saved queries of a product type, replaced as a whole.</summary>
    public sealed record LogTypeQueriesDto
    {
        public string ProductType { get; init; }

        public IReadOnlyList<LogSavedQueryDto> Queries { get; init; }

        // Changes with every save; pass it as expectedRevision to refuse a change made over a newer one.
        public long Revision { get; init; }

        // In the answer of a save only: the queries the log store could not check in time (away, busy, slow), saved
        // unchecked. Absent when every query was checked.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<string> Unchecked { get; init; }
    }


    /// <summary>
    /// A saved query: a LogsQL query the readers of the type's products open from the log catalog. HSM never runs it on
    /// their behalf; the store checks it once when it is saved.
    /// </summary>
    public sealed record LogSavedQueryDto
    {
        // Given by the server when missing ("query-N").
        public string Id { get; init; }

        // 1 to 64 characters, no '/', '\' or control characters, not starting with '.'; unique ignoring case.
        public string Name { get; init; }

        public string Description { get; init; }

        // "logsql" (default).
        public string Language { get; init; }

        // A LogsQL query, pipes allowed, at most 4 KB, no SECRET[. The time range is the reader's.
        public string Query { get; init; }
    }


    public sealed record SetLogProductTypeQueriesRequestDto
    {
        public IReadOnlyList<LogSavedQueryDto> Queries { get; init; }

        // The revision the queries were read at; a newer stored one answers 409. Null: no check.
        public long? ExpectedRevision { get; init; }
    }


    /// <summary>
    /// The saved queries of a product's type as the product's readers get them in the log catalog, for the admin page
    /// (#2043): each with the query to run on each store of the product.
    /// </summary>
    public sealed record ProductQueryLinksDto
    {
        public System.Guid ProductId { get; init; }

        // Null: the product has no type, and so no saved queries.
        public string ProductType { get; init; }

        public IReadOnlyList<ProductQueryLinksItemDto> Queries { get; init; } = [];

        // The stored rows the answer comes from that cannot be read (the type's, its saved queries'): the answer is partial.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<string> UnreadableRows { get; init; }
    }


    public sealed record ProductQueryLinksItemDto
    {
        public string Id { get; init; }

        public string Name { get; init; }

        // One per store of the product, in the catalog's order.
        public IReadOnlyList<ProductQueryLinkDto> Links { get; init; } = [];
    }


    public sealed record ProductQueryLinkDto
    {
        public string Class { get; init; }

        public string Tenant { get; init; }

        // The query to run on this store: limited to the product (scope "product") or as written ("type").
        public string Query { get; init; }

        // "product" or "type" (LogCatalogQueryLinkDto.Scope).
        public string Scope { get; init; }

        // vmui of the bundled store with the query, as a path on HSM's own origin (/logs/<class>/select/vmui/#/?query=..),
        // over the last hour; null for any other store.
        public string Path { get; init; }
    }


    internal static class LogSavedQueriesDtoMapper
    {
        // The catalog's link with its vmui address made a path on HSM's own origin, the way the product pages link vmui: the
        // page opens it through the read gate at the address the administrator is on.
        public static ProductQueryLinkDto ToPageLink(LogCatalog.LogCatalogQueryLinkDto link) => new()
        {
            Class = link.Class,
            Tenant = link.Tenant,
            Query = link.Query,
            Scope = link.Scope,
            Path = link.Url is not null && !string.IsNullOrEmpty(link.Query) && HSMServer.Core.ProductLogs.LogTenant.TryParse(link.Tenant, out var tenant)
                ? HSMServer.LogStore.LogsUiLinks.Build(link.Class, link.Query, tenant, null, LogCatalog.LogCatalogBuilder.LinkRange)
                : null,
        };

        public static LogTypeQueriesDto ToDto(LogTypeQueries queries) => new()
        {
            ProductType = queries.TypeName,
            Revision = queries.Revision,
            Queries = [.. queries.Queries.Select(ToDto)],
        };

        public static LogSavedQueryDto ToDto(LogSavedQuery query) => new()
        {
            Id = query.Id,
            Name = query.Name,
            Description = query.Description,
            Language = query.Language,
            Query = query.Query,
        };

        // A missing item stays missing: the validator reports it under its index.
        public static IReadOnlyList<LogSavedQuery> ToModel(IReadOnlyList<LogSavedQueryDto> queries) =>
            [.. (queries ?? []).Select(q => q is null ? null : new LogSavedQuery
            {
                Id = q.Id,
                Name = q.Name,
                Description = q.Description,
                Language = q.Language,
                Query = q.Query,
            })];
    }
}
