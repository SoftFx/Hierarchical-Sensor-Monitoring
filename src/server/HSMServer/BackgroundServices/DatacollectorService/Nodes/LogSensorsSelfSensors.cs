using System;
using System.Collections.Generic;
using System.Linq;
using HSMDataCollector.Alerts;
using HSMDataCollector.Core;
using HSMDataCollector.Options;
using HSMDataCollector.PublicInterface;
using HSMSensorDataObjects;
using HSMSensorDataObjects.SensorRequests;
using HSMServer.Core.LogSensors;

namespace HSMServer.BackgroundServices
{
    /// <summary>
    /// Self-monitoring of the sensors from logs (#2041), under <c>Log store/Sensors from logs</c>, posted after every tick:
    /// how far the slowest job is behind (Error above 30 minutes), the queries that failed, the windows skipped beyond the
    /// catch-up horizon and the values the products' queues did not add (each Error above 0: values that are lost). Created
    /// on the first post.
    /// </summary>
    public sealed class LogSensorsSelfSensors
    {
        internal const string NodeName = $"{LogStoreSensors.NodeName}/Sensors from logs";
        internal const string LagName = "Lag";
        internal const string FailedQueriesName = "Failed queries";
        internal const string SkippedWindowsName = "Skipped windows";
        internal const string ValuesNotPostedName = "Values not posted";

        internal static readonly TimeSpan LagLimit = TimeSpan.FromMinutes(30);

        internal const string LagAlert = "[$product]$path: the sensors from logs are $value behind: $comment";
        internal const string LostAlert = "[$product]$path: the sensors from logs lost values ($value): $comment";

        // The comment of the failed queries names the classes and tenants that fail; their errors are cut to this length.
        private const int MaxErrorLength = 300;

        private readonly IDataCollector _collector;
        private readonly object _lock = new();

        private IInstantValueSensor<TimeSpan> _lag;
        private IInstantValueSensor<int> _failed, _skipped, _notPosted;


        public LogSensorsSelfSensors(IDataCollector collector)
        {
            _collector = collector;
        }


        /// <summary>The counters of one tick, and how every class and tenant answered (the comment of the failed queries).</summary>
        internal void Post(LogSensorCounters counters, IReadOnlyList<LogSensorTargetStatus> targets)
        {
            lock (_lock)
            {
                Create();

                var lagging = counters.Lag > LagLimit;
                _lag.AddValue(counters.Lag, lagging ? SensorStatus.Error : SensorStatus.Ok,
                    lagging ? "a job of the sensors from logs did not post its windows; the Failed queries sensor says which store does not answer" : string.Empty);

                _failed.AddValue(Count(counters.FailedQueries), SensorStatus.Ok, FailingTargets(targets));

                _skipped.AddValue(Count(counters.SkippedWindows), counters.SkippedWindows > 0 ? SensorStatus.Error : SensorStatus.Ok,
                    counters.SkippedWindows > 0 ? "windows older than the catch-up horizon were not read: their values are not posted" : string.Empty);

                _notPosted.AddValue(Count(counters.ValuesNotPosted), counters.ValuesNotPosted > 0 || counters.StreamsForgotten > 0 || counters.StateOverLimit > 0 ? SensorStatus.Error : SensorStatus.Ok,
                    NotPostedComment(counters));
            }
        }

        internal static string NotPostedComment(LogSensorCounters counters)
        {
            var parts = new List<string>(4);

            if (counters.ValuesNotPosted > 0)
                parts.Add("a product's queue did not add them, or its lane was full; the server log names the sensors");

            if (counters.StreamsForgotten > 0)
                parts.Add($"{counters.StreamsForgotten} streams or postings were forgotten: the state row reached its size limit, " +
                          "their sensors are posted again once their lines are seen");

            if (counters.ValuesBlocked > 0)
                parts.Add($"{counters.ValuesBlocked} values went to sensors a user blocked: not lost, and not counted");

            if (counters.StateOverLimit > 0)
                parts.Add("the state row is over its size limit with only the cursors of live jobs left: it is written whole, the server log " +
                          "gives its size");

            return string.Join("; ", parts);
        }

        // "standard 0:0: Timeout: ...; long 0:0: Unreachable: ...": the classes and tenants whose last query failed.
        internal static string FailingTargets(IReadOnlyList<LogSensorTargetStatus> targets) =>
            string.Join("; ", (targets ?? []).Where(t => t.LastError is not null)
                                             .Select(t => $"{t.Class} {t.Tenant}: {Cut(t.LastError)}"));

        private static string Cut(string text) => text.Length <= MaxErrorLength ? text : text[..MaxErrorLength] + "...";

        private static int Count(long value) => (int)Math.Min(value, int.MaxValue);

        private void Create()
        {
            if (_lag is not null)
                return;

            _lag = _collector.CreateTimeSensor($"{NodeName}/{LagName}", Options(
                "How far the slowest job of the sensors from logs is behind: the time from the end of the last window it posted to the " +
                "end of the latest window it could read. Error, with an alert, above 30 minutes (a store that does not answer, or more " +
                "windows than a tick reads).", LagAlert));
            _failed = _collector.CreateIntSensor($"{NodeName}/{FailedQueriesName}", Options(
                "The queries of the sensors from logs that failed in the last tick (the store did not answer, refused the login or the " +
                "query, or timed out); the comment names the classes and tenants whose last query failed. Their jobs back off and " +
                "read the missed windows later.", null, Unit.Count));
            _skipped = _collector.CreateIntSensor($"{NodeName}/{SkippedWindowsName}", Options(
                "The windows the sensors from logs skipped in the last tick because they were older than the catch-up horizon (a day, " +
                "or half the retention of the class): their values are never posted. Error, with an alert, above 0.", LostAlert, Unit.Count));
            _notPosted = _collector.CreateIntSensor($"{NodeName}/{ValuesNotPostedName}", Options(
                "The values of the sensors from logs that a product's queue did not add in the last tick, or that its lane dropped while " +
                "full; values for sensors a user blocked are not counted (the comment says how many), nor values at a path that holds a sensor " +
                "of another type (the product's .logs/Log sensors names it). Error, with an alert, above 0, and also when streams were forgotten because the state row reached its size limit, " +
                "or when the cursors of live jobs alone keep it over that limit (the comment says which).", LostAlert, Unit.Count));
        }

        private static InstantSensorOptions Options(string description, string alert, Unit? unit = null) => new()
        {
            Alerts = alert is null
                ? []
                : [AlertsFactory.IfStatus(AlertOperation.IsChangedToError).ThenSendNotification(alert).AndSetIcon(AlertIcon.Error).Build()],
            TTL = TimeSpan.MaxValue,
            EnableForGrafana = true,
            SensorUnit = unit,
            Description = description + " See the log sensors feature documentation (#2041).",
        };
    }
}
