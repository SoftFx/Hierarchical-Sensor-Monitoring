using HSMDataCollector.Core;
using HSMDataCollector.Options;
using HSMDataCollector.SyncQueue.Data;
using HSMSensorDataObjects;
using HSMSensorDataObjects.SensorRequests;
using HSMSensorDataObjects.SensorValueRequests;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace HSMDataCollector.Tests
{
    /// <summary>
    /// #2020: the "Process time in GC" default sensor must get values from its own source with no
    /// help from another listener. On net8.0 that source is the runtime's time-in-gc EventCounter,
    /// which the runtime publishes only to a listener that asks for an interval; on net472 it is
    /// the ".NET CLR Memory/% Time in GC" performance counter. Linked into the integration project
    /// so the same test runs against both builds.
    /// </summary>
    public sealed class ProcessTimeInGcSensorTests
    {
        private const string SensorName = "Process time in GC";


        [Fact]
        public async Task Process_time_in_gc_sensor_gets_values_from_its_own_source()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            var sender = new RecordingDataSender();

            using (var collector = new DataCollector(new CollectorOptions
            {
                AccessKey = "time-in-gc-key",
                ServerAddress = "https://localhost",
                ClientName = "time-in-gc-client",
                ComputerName = "time-in-gc-host",
                Module = "time-in-gc-module",
                DataSender = sender,
                MaxQueueSize = 1000,
                MaxValuesInPackage = 10,
                PackageCollectPeriod = TimeSpan.FromMilliseconds(20),
                RequestTimeout = TimeSpan.FromSeconds(1),
            }))
            {
                collector.Windows.AddProcessTimeInGC(new BarSensorOptions
                {
                    BarTickPeriod = TimeSpan.FromSeconds(1),
                    PostDataPeriod = TimeSpan.FromSeconds(1),
                    BarPeriod = TimeSpan.FromMinutes(1),
                });

                await collector.Start().ConfigureAwait(false);

                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                {
                    var gcLoad = Task.Run(() => ForceCollections(cts.Token));

                    var received = await sender.WaitForAsync(HasTimeInGcSample, TimeSpan.FromSeconds(30)).ConfigureAwait(false);

                    cts.Cancel();
                    await gcLoad.ConfigureAwait(false);

                    Assert.True(received, $"'{SensorName}' got no sample in 30 s; bars seen: " +
                        string.Join(", ", sender.Values.Where(IsTimeInGc).Select(v => $"{v.GetType().Name} count={(v as BarSensorValueBase<double>)?.Count}")));
                }
            }
        }

        private static bool IsTimeInGc(SensorValueBase value) =>
            value.Path != null && value.Path.EndsWith(SensorName, StringComparison.Ordinal);

        private static bool HasTimeInGcSample(SensorValueBase value) =>
            value is BarSensorValueBase<double> bar && IsTimeInGc(bar) && bar.Count > 0;

        private static void ForceCollections(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                for (var i = 0; i < 1000; ++i)
                    GC.KeepAlive(new byte[1024]);

                GC.Collect();
                token.WaitHandle.WaitOne(50);
            }
        }


        private sealed class RecordingDataSender : IDataSender
        {
            private readonly List<SensorValueBase> _values = new List<SensorValueBase>();
            private readonly object _lock = new object();

            public IReadOnlyList<SensorValueBase> Values
            {
                get
                {
                    lock (_lock)
                        return _values.ToArray();
                }
            }

            public void Dispose() { }

            public ValueTask<ConnectionResult> TestConnectionAsync() => new ValueTask<ConnectionResult>(ConnectionResult.Ok);

            public ValueTask<PackageSendingInfo> SendDataAsync(IEnumerable<SensorValueBase> items, CancellationToken token)
            {
                lock (_lock)
                    _values.AddRange(items);

                return default;
            }

            public ValueTask<PackageSendingInfo> SendPriorityDataAsync(IEnumerable<SensorValueBase> items, CancellationToken token) =>
                SendDataAsync(items, token);

            public ValueTask<PackageSendingInfo> SendCommandAsync(IEnumerable<CommandRequestBase> commands, CancellationToken token) =>
                default;

            public ValueTask<PackageSendingInfo> SendFileAsync(FileSensorValue file, CancellationToken token) =>
                default;

            public async Task<bool> WaitForAsync(Func<SensorValueBase, bool> predicate, TimeSpan timeout)
            {
                var stopAt = DateTime.UtcNow + timeout;

                while (DateTime.UtcNow < stopAt)
                {
                    lock (_lock)
                    {
                        if (_values.Any(predicate))
                            return true;
                    }

                    await Task.Delay(50).ConfigureAwait(false);
                }

                return false;
            }
        }
    }
}
