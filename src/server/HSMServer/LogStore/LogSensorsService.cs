using System;
using System.Threading;
using System.Threading.Tasks;
using HSMServer.BackgroundServices;
using HSMServer.Core.LogSensors;

namespace HSMServer.LogStore
{
    /// <summary>
    /// Runs the sensors from logs (#2041) every minute: one tick of the scheduler, then its counters into the
    /// self-monitoring sensors <c>Log store/Sensors from logs</c>. Registered only while a store is configured. Never
    /// throws into the host: a failed tick or post is logged and the next minute goes on.
    /// </summary>
    internal sealed class LogSensorsService : BaseDelayedBackgroundService
    {
        private readonly LogSensorScheduler _scheduler;
        private readonly LogSensorsSelfSensors _sensors;


        public override TimeSpan Delay { get; } = TimeSpan.FromMinutes(1);

        public override TimeSpan StartDelay { get; } = TimeSpan.FromMinutes(1);


        public LogSensorsService(LogSensorScheduler scheduler, DataCollectorWrapper collector)
            : this(scheduler, collector.LogSensorsSelfSensors) { }

        internal LogSensorsService(LogSensorScheduler scheduler, LogSensorsSelfSensors sensors)
        {
            _scheduler = scheduler;
            _sensors = sensors;
        }


        protected override Task ServiceActionAsync(CancellationToken token = default) => RunAsync(token);

        internal async Task RunAsync(CancellationToken token = default)
        {
            try
            {
                await _scheduler.TickAsync(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Sensors from logs: a tick failed");
            }

            try
            {
                _sensors.Post(_scheduler.TakeCounters(), _scheduler.Targets());
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Sensors from logs: the self-monitoring sensors could not be posted");
            }
        }
    }
}
