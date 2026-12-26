using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HSMServer.BackgroundServices;
using HSMServer.Core.LogStore;

namespace HSMServer.LogStore
{
    /// <summary>
    /// Samples the log store every 5 minutes into the self-monitoring sensors <c>Log store/&lt;class&gt;</c> (#2038): each
    /// class's instance once, through the first configured tenant of the class (/health and /metrics are the instance's),
    /// with that tenant's read login. Registered only while a store is configured. A sample never throws into the host:
    /// a class that fails is logged and the next class goes on.
    /// </summary>
    internal sealed class LogStoreSensorsService : BaseDelayedBackgroundService
    {
        private readonly LogStoreOptions _options;
        private readonly ILogStoreClient _client;
        private readonly LogStoreSensors _sensors;


        public override TimeSpan Delay { get; } = TimeSpan.FromMinutes(5);

        public override TimeSpan StartDelay { get; } = TimeSpan.FromMinutes(1);


        public LogStoreSensorsService(LogStoreOptions options, ILogStoreClient client, DataCollectorWrapper collector)
            : this(options, client, collector.LogStoreSensors) { }

        internal LogStoreSensorsService(LogStoreOptions options, ILogStoreClient client, LogStoreSensors sensors)
        {
            _options = options;
            _client = client;
            _sensors = sensors;
        }


        protected override Task ServiceActionAsync(CancellationToken token = default) => SampleAsync(token);

        internal async Task SampleAsync(CancellationToken token = default)
        {
            if (!_options.IsOn)
                return;

            foreach (var target in _options.Targets.GroupBy(t => t.ClassName, StringComparer.Ordinal).Select(g => g.First()))
            {
                try
                {
                    var health = await _client.GetHealthAsync(target, token);
                    var metrics = health.IsOk ? await _client.GetDropCountersAsync(target, token) : null;

                    _sensors.Post(target.ClassName, health, metrics);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, $"Product logs: the sample of the store of class '{target.ClassName}' failed");
                }
            }
        }
    }
}
