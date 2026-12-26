using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HSMServer.Core.ProductLogs;
using Microsoft.Extensions.Hosting;

namespace HSMServer.Model.ManagementApi.ProductLogs
{
    /// <summary>
    /// The values of the store's name field the last listing found (#2037), with the product each is attached to. Read by
    /// the management surface; written by <see cref="ProductLogsStoreNamesService"/> only.
    /// </summary>
    public sealed class ProductLogsStoreNames
    {
        private volatile Snapshot _last = new(null, []);


        public sealed record Snapshot(DateTime? ListedAt, IReadOnlyList<StoreNameState> Names);


        public Snapshot Last => _last;

        internal void Update(DateTime listedAt, IReadOnlyList<StoreNameState> names) => _last = new Snapshot(listedAt, names);
    }


    /// <summary>
    /// Lists the values of the name field in the store every hour and attaches each value equal to a product's name to
    /// that product (#2037): with an existing store, the products find the lines it already holds. Does nothing while no
    /// store is configured. Holding the log model, it also makes the model load when the server starts, so the names it
    /// reserves are claimed before any product can be created or renamed.
    /// </summary>
    public sealed class ProductLogsStoreNamesService : BackgroundService
    {
        internal static readonly TimeSpan Period = TimeSpan.FromHours(1);

        // How far back the listing looks: a name that wrote nothing for longer is not listed.
        internal static readonly TimeSpan Window = TimeSpan.FromDays(7);

        private static readonly NLog.Logger _logger = NLog.LogManager.GetLogger(nameof(ProductLogsStoreNamesService));

        private readonly ProductLogsService _model;
        private readonly ILogStoreNameSource _store;
        private readonly ProductLogsStoreNames _names;


        public ProductLogsStoreNamesService(ProductLogsService model, ILogStoreNameSource store, ProductLogsStoreNames names)
        {
            _model = model;
            _store = store;
            _names = names;
        }


        protected override async Task ExecuteAsync(CancellationToken token)
        {
            using var timer = new PeriodicTimer(Period);

            do
            {
                await ListOnceAsync(token);
            }
            while (await timer.WaitForNextTickAsync(token));
        }

        internal async Task ListOnceAsync(CancellationToken token)
        {
            if (!_store.IsConfigured)
                return;

            try
            {
                var names = await _model.AttachStoreNamesAsync(_store, Window, token);

                _names.Update(DateTime.UtcNow, names);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "The log names of the store could not be listed");
            }
        }
    }
}
