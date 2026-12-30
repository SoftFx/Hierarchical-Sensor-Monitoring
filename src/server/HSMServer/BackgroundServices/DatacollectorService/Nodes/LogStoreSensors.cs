using System;
using System.Collections.Generic;
using System.Linq;
using HSMDataCollector.Alerts;
using HSMDataCollector.Core;
using HSMDataCollector.Options;
using HSMDataCollector.PublicInterface;
using HSMSensorDataObjects;
using HSMSensorDataObjects.SensorRequests;
using HSMServer.Core.LogStore;

namespace HSMServer.BackgroundServices
{
    /// <summary>
    /// Self-monitoring of the log store (#2038), under <c>Log store/&lt;class&gt;</c>, read by HSM with the class's read
    /// login (ADR-0026, point 20): whether the class's instance answers and its drop counters can be read, the lines it
    /// answered 200 for and then dropped (with an alert), its free disk and what its data takes. One instance per class:
    /// /health and /metrics are the instance's, not a tenant's. Created on the first sample of a class.
    /// </summary>
    public sealed class LogStoreSensors
    {
        internal const string NodeName = "Log store";
        internal const string AvailableName = "Available";
        internal const string DroppedName = "Dropped lines";
        internal const string FreeDiskName = "Free disk";
        internal const string StoredName = "Stored";

        internal const string UnavailableAlert = "[$product]$path: the log store cannot be read: $comment";
        internal const string DroppedAlert = "[$product]$path: the log store dropped lines it had accepted ($value since it started): $comment";

        private const double BytesInGb = 1024d * 1024 * 1024;

        private readonly IDataCollector _collector;
        private readonly object _lock = new();
        private readonly Dictionary<string, ClassSensors> _classes = new(StringComparer.Ordinal);


        public LogStoreSensors(IDataCollector collector)
        {
            _collector = collector;
        }


        /// <summary>
        /// One sample of a class: its health, and its /metrics (null when the health already failed). Available is Error
        /// while the instance does not answer, its drop counters cannot be read (drops would be silent), or its storage is
        /// read-only. Dropped lines is Error, with an alert, in the sample in which the counters grew (or, after the store
        /// restarted, are below the last sample but above 0); the first sample after the server started is the baseline, Ok.
        /// </summary>
        internal void Post(string storageClass, LogStoreResult<LogStoreHealth> health, LogStoreResult<LogStoreDropCounters> metrics)
        {
            lock (_lock)
            {
                var sensors = Sensors(storageClass);
                var counters = metrics is { IsOk: true } ? metrics.Value : null;

                var problem = !health.IsOk ? $"{health.Status}: {health.Message}"
                    : metrics is null || !metrics.IsOk ? $"its drop counters cannot be read ({metrics?.Status}): {metrics?.Message}"
                    : !counters.Found ? "its /metrics has no drop counters (not VictoriaLogs, or a version without them)"
                    : counters.ReadOnly ? "its storage is read-only (a full disk): every write is refused, the hosts keep their lines"
                    : null;

                sensors.Available.AddValue(problem is null, problem is null ? SensorStatus.Ok : SensorStatus.Error,
                    problem ?? $"answers in {health.Value.Latency.TotalMilliseconds:0} ms");

                if (counters is not { Found: true })
                    return;

                // The first sample is the baseline. A count below the last one is a restarted store, which counts from 0:
                // what it counts now was dropped since.
                var total = counters.Total;
                var grown = sensors.PostedDropped is { } posted && (total > posted || total < posted && total > 0);

                sensors.PostedDropped = total;
                sensors.Dropped.AddValue((int)Math.Min(total, int.MaxValue), grown ? SensorStatus.Error : SensorStatus.Ok, DropComment(counters));

                if (counters.FreeDiskBytes is { } free)
                    sensors.FreeDisk.AddValue(Math.Round(free / BytesInGb, 2), SensorStatus.Ok,
                        counters.TotalDiskBytes is { } size ? $"of {size / BytesInGb:0.##} GB" : string.Empty);

                if (counters.StoredBytes is { } stored)
                    sensors.Stored.AddValue(Math.Round(stored / BytesInGb, 2));
            }
        }


        // "too_small_timestamp: 3, too long lines: 1": the reasons above 0.
        internal static string DropComment(LogStoreDropCounters counters)
        {
            var parts = counters.RowsDroppedByReason.Where(r => r.Value > 0).Select(r => $"{r.Key}: {r.Value}").ToList();

            if (counters.TooLongLinesSkipped > 0)
                parts.Add($"too long lines: {counters.TooLongLinesSkipped}");

            return string.Join(", ", parts);
        }

        private ClassSensors Sensors(string storageClass)
        {
            if (_classes.TryGetValue(storageClass, out var sensors))
                return sensors;

            var node = $"{NodeName}/{storageClass}";

            sensors = new ClassSensors
            {
                Available = _collector.CreateBoolSensor($"{node}/{AvailableName}", Options(
                    "Whether HSM reads this class's store with its read login: it answers, its drop counters (/metrics) can be read and " +
                    "its storage is not read-only. False and Error otherwise, the comment says why; the hosts keep their lines while " +
                    "the store is away. Sampled every 5 minutes.",
                    UnavailableAlert)),
                Dropped = _collector.CreateIntSensor($"{node}/{DroppedName}", Options(
                    "Lines the store answered 200 for and then dropped, since the store started: vl_rows_dropped_total of every reason " +
                    "and vl_too_long_lines_skipped_total; the comment names the reasons. The host guard keeps lines storable, so this " +
                    "stays 0 unless a host does not run the guard. Error, with an alert, in the sample in which it grew.",
                    DroppedAlert, Unit.Count)),
                FreeDisk = _collector.CreateDoubleSensor($"{node}/{FreeDiskName}", Options(
                    "Free space of the store's data volume (vl_free_disk_space_bytes); the comment gives the volume's size. When it runs " +
                    "out the storage turns read-only and Available turns Error.", null, Unit.GB)),
                Stored = _collector.CreateDoubleSensor($"{node}/{StoredName}", Options(
                    "What the store's data takes on its volume (vl_data_size_bytes, storage and index).", null, Unit.GB)),
            };

            _classes[storageClass] = sensors;

            return sensors;
        }

        private static InstantSensorOptions Options(string description, string alert, Unit? unit = null) => new()
        {
            Alerts = alert is null
                ? []
                : [AlertsFactory.IfStatus(AlertOperation.IsChangedToError).ThenSendNotification(alert).AndSetIcon(AlertIcon.Error).Build()],
            TTL = TimeSpan.MaxValue,
            EnableForGrafana = true,
            SensorUnit = unit,
            Description = description + " See the log store feature documentation (#2036, #2038).",
        };


        private sealed class ClassSensors
        {
            public IInstantValueSensor<bool> Available { get; init; }

            public IInstantValueSensor<int> Dropped { get; init; }

            public IInstantValueSensor<double> FreeDisk { get; init; }

            public IInstantValueSensor<double> Stored { get; init; }

            public long? PostedDropped { get; set; }
        }
    }
}
