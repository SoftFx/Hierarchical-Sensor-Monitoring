using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HSMDataCollector.Core;
using HSMDataCollector.Logging;
using HSMDataCollector.SyncQueue.Data;
using HSMSensorDataObjects;
using HSMSensorDataObjects.SensorValueRequests;
using HSMServer.BackgroundServices;
using Xunit;

namespace HSMServer.Core.Tests.BackgroundServices
{
    // #2099: the server's stop saves the last state of every product through its update
    // queue (TreeSnapshotService on ApplicationStopping) while DataCollectorService stops the
    // server's own collector. Each processed request reaches TreeValueChacheStatistics, which
    // registered the per-product "Cache/Update Queues/<product>/..." sensors on the stopping
    // collector: an ERROR per sensor per product at every normal stop. The real collector is
    // used, held in Stopping with its public Stop(Task) overload.
    public class TreeValueCacheStatisticsTests
    {
        private static readonly string[] Products = ["Product A", "Product B", "Product C"];


        [Fact]
        public async Task RequestsProcessedWhileCollectorStops_RegisterNoSensorAndLogNoError()
        {
            var logger = new CapturingLogger();

            using var collector = CreateCollector(logger);
            var statistics = new TreeValueChacheStatistics(collector);

            await collector.Start();

            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stopTask = collector.Stop(release.Task);

            Assert.Equal(CollectorStatus.Stopping, collector.Status);

            foreach (var product in Products)
                statistics.AddRequestProcessed(product, 0, 1);

            release.SetResult(true);
            await stopTask;

            Assert.DoesNotContain(logger.Errors, error => error.Contains("Cannot register"));
            Assert.DoesNotContain(collector.DefaultSensors, s => s.SensorPath.Contains("Update Queues"));
        }

        [Fact]
        public async Task QueueSkippedDuringStop_GetsItsSensorsOnItsNextRequest()
        {
            var logger = new CapturingLogger();

            using var collector = CreateCollector(logger);
            var statistics = new TreeValueChacheStatistics(collector);

            await collector.Start();

            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stopTask = collector.Stop(release.Task);
            statistics.AddRequestProcessed(Products[0], 0, 1);
            release.SetResult(true);
            await stopTask;

            // Stopped again: registrations are queued for the next start.
            statistics.AddRequestProcessed(Products[0], 0, 1);

            Assert.DoesNotContain(logger.Errors, error => error.Contains("Cannot register"));
            Assert.Equal(3, collector.DefaultSensors.Count(s => s.SensorPath.Contains($"Update Queues/{Products[0]}/")));
        }

        [Fact]
        public async Task QueueKnownBeforeStop_KeepsItsSensors()
        {
            var logger = new CapturingLogger();

            using var collector = CreateCollector(logger);
            var statistics = new TreeValueChacheStatistics(collector);

            await collector.Start();

            statistics.AddRequestProcessed(Products[0], 0, 1);

            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stopTask = collector.Stop(release.Task);
            statistics.AddRequestProcessed(Products[0], 0, 1);
            release.SetResult(true);
            await stopTask;

            Assert.DoesNotContain(logger.Errors, error => error.Contains("Cannot register"));
            Assert.Equal(3, collector.DefaultSensors.Count(s => s.SensorPath.Contains($"Update Queues/{Products[0]}/")));
        }


        private static DataCollector CreateCollector(ICollectorLogger logger)
        {
            var collector = new DataCollector(new CollectorOptions
            {
                AccessKey = "tree-value-cache-statistics-key",
                ClientName = "Self monitoring",
                DataSender = new NullSender(),
                PackageCollectPeriod = TimeSpan.FromMilliseconds(50),
            });

            collector.AddCustomLogger(logger);

            return collector;
        }


        private sealed class CapturingLogger : ICollectorLogger
        {
            private readonly ConcurrentQueue<string> _errors = new();

            public IReadOnlyCollection<string> Errors => _errors.ToArray();

            public void Debug(string message) { }

            public void Info(string message) { }

            public void Error(string message) => _errors.Enqueue(message);

            public void Error(Exception ex) => _errors.Enqueue(ex.ToString());
        }

        private sealed class NullSender : IDataSender
        {
            public void Dispose() { }

            public ValueTask<ConnectionResult> TestConnectionAsync() => ValueTask.FromResult(ConnectionResult.Ok);

            public ValueTask<PackageSendingInfo> SendDataAsync(IEnumerable<SensorValueBase> items, CancellationToken token) => ValueTask.FromResult(new PackageSendingInfo());

            public ValueTask<PackageSendingInfo> SendPriorityDataAsync(IEnumerable<SensorValueBase> items, CancellationToken token) => ValueTask.FromResult(new PackageSendingInfo());

            public ValueTask<PackageSendingInfo> SendCommandAsync(IEnumerable<CommandRequestBase> commands, CancellationToken token) => ValueTask.FromResult(new PackageSendingInfo());

            public ValueTask<PackageSendingInfo> SendFileAsync(FileSensorValue file, CancellationToken token) => ValueTask.FromResult(new PackageSendingInfo());
        }
    }
}
