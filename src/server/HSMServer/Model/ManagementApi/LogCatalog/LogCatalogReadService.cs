using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using HSMServer.Authentication;
using HSMServer.Core.Cache;
using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;

namespace HSMServer.Model.ManagementApi.LogCatalog
{
    /// <summary>
    /// The one engine of the log catalog (#2042), shared by <c>GET /api/v1/logs/catalog</c> and the MCP tool
    /// <c>get_log_catalog</c>: where the logs of the products a token's owner may see are and how to query them. Viewers
    /// read it with the same rights as reading the product (decision 5); it is not an administrator surface.
    /// </summary>
    // Authorization follows SensorTreeReadService: IsVisible (silent) for the list, AuthorizeRead for one product, an
    // unknown id answered before the evaluator so that a random id records no security event, and an invisible one the
    // same 404. Reads are never forbidden: a read-only token reads.
    public sealed class LogCatalogReadService
    {
        private readonly ITreeValuesCache _cache;
        private readonly IApiTokenAuthorizationService _authorization;
        private readonly ProductLogsService _model;
        private readonly LogStoreOptions _store;
        private readonly ILogQueryAddresses _addresses;
        private readonly LogStreamInventory _inventory;


        public LogCatalogReadService(ITreeValuesCache cache, IApiTokenAuthorizationService authorization, ProductLogsService model,
            LogStoreOptions store, ILogQueryAddresses addresses, LogStreamInventory inventory)
        {
            _cache = cache;
            _authorization = authorization;
            _model = model;
            _store = store ?? LogStoreOptions.Off;
            _addresses = addresses ?? new StoreQueryAddresses(_store);
            _inventory = inventory ?? new LogStreamInventory();
        }


        /// <summary>
        /// Without a product: a page of the visible root products whose logs are in use, ordered by name then id; an owner
        /// who sees none gets an empty page. With one: that root product, also when its logs are not in use; an unknown,
        /// invisible or non-root id is the same NotFound.
        /// </summary>
        public ManagementReadResult<LogCatalogDto> Read(Guid? productId, ClaimsPrincipal user, int page, int pageSize, CancellationToken cancellation)
        {
            (page, pageSize) = ApiPagination.Normalize(page, pageSize);

            var observed = _inventory.Last;

            if (productId is { } id)
            {
                // Unknown (or a folder): the plain 404, before the evaluator, so a random id records no security event.
                if (!_cache.TryGetProduct(id, out var node) || node is not { IsRoot: true })
                    return ManagementReadResult<LogCatalogDto>.Fail(ManagementReadOutcome.NotFound);

                if (_authorization.AuthorizeRead(user, ApiTokenResource.Product(id)) != ApiTokenAuthorization.Allowed)
                    return ManagementReadResult<LogCatalogDto>.Fail(ManagementReadOutcome.NotFound);

                var view = _model.GetProduct(id);

                if (!view.Success)
                    return ManagementReadResult<LogCatalogDto>.Fail(ManagementReadOutcome.NotFound);

                return ManagementReadResult<LogCatalogDto>.Ok(
                    LogCatalogBuilder.Page([Build(view.Value, observed)], 1, pageSize, 1, 1, _store, _addresses, observed));
            }

            var all = new List<ProductLogsView>();

            foreach (var product in _cache.GetProducts())
            {
                // A disconnected caller must not keep the per-item evaluator pass running.
                cancellation.ThrowIfCancellationRequested();

                // Sight first (silent): an invisible product's view is never built.
                if (!product.IsRoot || !_authorization.IsVisible(user, ApiTokenResource.Product(product.Id)))
                    continue;

                if (_model.GetProduct(product.Id) is { Success: true, Value: { Model.HasLogs: true } view })
                    all.Add(view);
            }

            all = [.. all.OrderBy(v => v.ProductName, StringComparer.OrdinalIgnoreCase).ThenBy(v => v.ProductId)];

            var totalPages = ApiPagination.TotalPagesOf(all.Count, pageSize);
            page = ApiPagination.ClampPage(page, totalPages);

            var items = all.Skip((page - 1) * pageSize).Take(pageSize).Select(v => Build(v, observed)).ToList();

            return ManagementReadResult<LogCatalogDto>.Ok(LogCatalogBuilder.Page(items, page, pageSize, all.Count, totalPages, _store, _addresses, observed));
        }


        private ProductLogCatalogDto Build(ProductLogsView view, LogStreamInventory.Snapshot observed)
        {
            LogProductType type = null;
            LogTypeQueries queries = null;
            var typeUnreadable = false;
            var queriesUnreadable = false;

            if (view.Model.ProductType is { } name)
            {
                var found = _model.GetProductType(name);

                type = found.Success ? found.Value : null;
                typeUnreadable = !found.Success;

                // The saved queries of the type (#2043): their own row may be the one that cannot be read.
                var saved = _model.GetTypeQueries(name);

                queries = saved.Success ? saved.Value : null;
                queriesUnreadable = _model.IsRowUnreadable(ProductLogsService.TypeQueriesRowKey(name));
            }

            return LogCatalogBuilder.Build(view, type, typeUnreadable, _store, _addresses, observed, queries, queriesUnreadable);
        }
    }
}
