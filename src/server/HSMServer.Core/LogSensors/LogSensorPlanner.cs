using System;
using System.Collections.Generic;
using System.Linq;
using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;

namespace HSMServer.Core.LogSensors
{
    /// <summary>
    /// The query the sensors from logs run on a schedule (#2041) for one class and tenant of the store: the streams of the
    /// products in scope. The scope is the log names of the products in the tenant, each name owned by one product.
    /// </summary>
    public sealed record LogSensorJob(
        string Key,
        LogStoreTarget Target,
        LogTenant Tenant,
        TimeSpan Period,
        IReadOnlyDictionary<string, LogSensorProduct> Owners)
    {
        public string TargetKey => TargetKeyOf(Target.ClassName, Tenant);

        public static string TargetKeyOf(string storageClass, LogTenant tenant) => $"{storageClass}|{tenant}";

        /// <summary>The log names of a product in this job's tenant.</summary>
        public IReadOnlyList<string> NamesOf(Guid productId) => [.. Owners.Where(o => o.Value.ProductId == productId).Select(o => o.Key).Order(StringComparer.Ordinal)];
    }


    /// <summary>A window of a job, half-open: [From, To).</summary>
    public readonly record struct LogSensorWindow(DateTime From, DateTime To);


    /// <summary>
    /// The jobs and windows of the sensors from logs (#2041), as pure functions of the log model, the store's targets, the
    /// options and the clock. Windows are absolute, half-open, one period long and on its grid (from the Unix epoch), and end at
    /// least the settle time before now; a job catches up its oldest windows first, a few per tick, back to its horizon.
    /// </summary>
    public static class LogSensorPlanner
    {
        /// <summary>
        /// The key of a job, under which its cursor is saved. "credentials|..." and "definition|..." are taken: earlier
        /// builds saved the cursors of two more kinds of jobs under them (#2041).
        /// </summary>
        public static string StreamsKey(string storageClass, LogTenant tenant) => $"streams|{storageClass}|{tenant}";


        /// <summary>
        /// The jobs of a tick: one per class and tenant that holds a log name of a product in use. A name held by two
        /// products in a tenant (which the model refuses) goes to the first. No jobs while the store is off.
        /// </summary>
        public static IReadOnlyList<LogSensorJob> Jobs(IReadOnlyList<LogSensorProduct> products, LogStoreOptions store, LogSensorOptions options)
        {
            var jobs = new List<LogSensorJob>();

            if (products is null || store is null || !store.IsOn)
                return jobs;

            var owners = new Dictionary<LogTenant, Dictionary<string, LogSensorProduct>>();

            foreach (var product in products)
                foreach (var (name, tenant) in product.LogNames)
                {
                    if (!owners.TryGetValue(tenant, out var names))
                        owners[tenant] = names = new Dictionary<string, LogSensorProduct>(StringComparer.Ordinal);

                    names.TryAdd(name, product);
                }

            foreach (var (tenant, names) in owners.OrderBy(o => o.Key.AccountId).ThenBy(o => o.Key.ProjectId))
                foreach (var target in store.TargetsOf(tenant.AccountId, tenant.ProjectId))
                    jobs.Add(new LogSensorJob(StreamsKey(target.ClassName, tenant), target, tenant, options.StreamPeriod, names));

            return jobs;
        }

        /// <summary>The last window end on the grid that is due at <paramref name="now"/>.</summary>
        public static DateTime LatestEnd(DateTime now, TimeSpan period, TimeSpan settle) => Floor(now - settle, period);

        public static DateTime Floor(DateTime time, TimeSpan period) =>
            new(time.Ticks - time.Ticks % period.Ticks, DateTimeKind.Utc);

        /// <summary>
        /// The horizon of a job: how far back it catches up, the catch-up option or half the retention of its class,
        /// whichever is shorter.
        /// </summary>
        public static TimeSpan Horizon(LogStoreTarget target, LogSensorOptions options) =>
            target?.Retention is { } retention && retention / 2 < options.CatchUpHorizon ? retention / 2 : options.CatchUpHorizon;

        /// <summary>
        /// The windows a job runs now, oldest first, at most <paramref name="max"/>: none while it is up to date; only the
        /// latest for a job without a cursor (a new job does not read the past); from the window after the cursor
        /// otherwise, the windows that end before the horizon skipped (<paramref name="skipped"/> says how many, and
        /// <paramref name="skippedTo"/> the end the cursor jumps to).
        /// </summary>
        public static IReadOnlyList<LogSensorWindow> Windows(DateTime? cursor, DateTime now, TimeSpan period, TimeSpan settle,
            TimeSpan horizon, int max, out long skipped, out DateTime? skippedTo)
        {
            skipped = 0;
            skippedTo = null;

            var latest = LatestEnd(now, period, settle);
            var windows = new List<LogSensorWindow>();

            if (cursor is null)
            {
                windows.Add(new LogSensorWindow(latest - period, latest));
                return windows;
            }

            var first = Floor(cursor.Value, period) + period;
            var earliest = latest - TimeSpan.FromTicks(horizon.Ticks - horizon.Ticks % period.Ticks);

            if (first < earliest)
            {
                skipped = (earliest - first).Ticks / period.Ticks;
                skippedTo = earliest - period;
                first = earliest;
            }

            for (var end = first; end <= latest && windows.Count < max; end += period)
                windows.Add(new LogSensorWindow(end - period, end));

            return windows;
        }
    }
}
