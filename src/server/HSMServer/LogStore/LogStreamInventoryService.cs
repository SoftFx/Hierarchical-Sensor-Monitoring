using HSMServer.Core.LogStore;
using Microsoft.Extensions.Hosting;
using NLog;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace HSMServer.LogStore
{
    /// <summary>
    /// Reads the streams of the store every hour, the first time a minute after the start, into the observed stream
    /// inventory (#2042, decision D3), the way <c>ProductLogsStoreNamesService</c> lists the names. Registered only while a
    /// store is configured. A failure is logged and the last inventory stays.
    /// </summary>
    public sealed class LogStreamInventoryService : BackgroundService
    {
        internal static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(1);

        internal static readonly TimeSpan Period = TimeSpan.FromHours(1);

        private static readonly Logger _logger = LogManager.GetLogger("LogStore");

        private readonly LogStoreOptions _options;
        private readonly ILogStoreClient _client;
        private readonly LogStreamInventory _inventory;


        public LogStreamInventoryService(LogStoreOptions options, ILogStoreClient client, LogStreamInventory inventory)
        {
            _options = options;
            _client = client;
            _inventory = inventory;
        }


        protected override async Task ExecuteAsync(CancellationToken token)
        {
            try
            {
                await Task.Delay(FirstDelay, token);

                using var timer = new PeriodicTimer(Period);

                do
                {
                    await RefreshOnceAsync(token);
                }
                while (await timer.WaitForNextTickAsync(token));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
        }

        internal async Task RefreshOnceAsync(CancellationToken token)
        {
            if (!_options.IsOn)
                return;

            try
            {
                await _inventory.RefreshAsync(_options, _client, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Product logs: the stream inventory of the store could not be read; the last one is kept.");
            }
        }
    }
}
