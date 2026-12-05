using System;
using System.Collections.Generic;
using System.Linq;
using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;

namespace HSMServer.Core.LogSensors
{
    public enum LogSensorJobKind : byte
    {
        Streams,
        Credentials,
        Definition,
    }


    /// <summary>
    /// One query the sensors from logs run on a schedule (#2041), for one class and tenant of the store: the streams of the
    /// products in scope, their credentials check, or a log-based sensor of a product type over its products. The scope is
    /// the log names of the products in the tenant, each name owned by one product.
    /// </summary>
    public sealed record LogSensorJob(
        string Key,
        LogSensorJobKind Kind,
        LogStoreTarget Target,
        LogTenant Tenant,
        TimeSpan Period,
        TimeSpan Window,
        IReadOnlyDictionary<string, LogSensorProduct> Owners,
        string ProductType = null,
        LogSensorDefinition Definition = null)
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
    /// options and the clock. Windows are absolute, half-open and on the job's period grid (from the Unix epoch), and end at
    /// least the settle time before now; a job catches up its oldest windows first, a few per tick, back to its horizon.
    /// </summary>
    public static class LogSensorPlanner
    {
        public static string StreamsKey(string storageClass, LogTenant tenant) => $"streams|{storageClass}|{tenant}";

        public static string CredentialsKey(string storageClass, LogTenant tenant) => $"credentials|{storageClass}|{tenant}";

        public static string DefinitionKey(string storageClass, LogTenant tenant, string type, string id) => $"definition|{storageClass}|{tenant}|{type}|{id}";


        /// <summary>
        /// The jobs of a tick: per class and tenant that holds a log name of a product in use, its streams and its
        /// credentials check, and each log-based sensor of a product type whose products have a name there. A name held by
        /// two products in a tenant (which the model refuses) goes to the first. No jobs while the store is off.
        /// </summary>
        public static IReadOnlyList<LogSensorJob> Jobs(LogSensorInputs inputs, LogStoreOptions store, LogSensorOptions options)
        {
            var jobs = new List<LogSensorJob>();

            if (inputs is null || store is null || !store.IsOn)
                return jobs;

            var unreadable = inputs.UnreadableTypes.ToHashSet(StringComparer.Ordinal);
            var owners = new Dictionary<LogTenant, Dictionary<string, LogSensorProduct>>();

            foreach (var product in inputs.Products)
                foreach (var (name, tenant) in product.LogNames)
                {
                    if (!owners.TryGetValue(tenant, out var names))
                        owners[tenant] = names = new Dictionary<string, LogSensorProduct>(StringComparer.Ordinal);

                    names.TryAdd(name, product);
                }

            foreach (var (tenant, names) in owners.OrderBy(o => o.Key.AccountId).ThenBy(o => o.Key.ProjectId))
                foreach (var target in store.TargetsOf(tenant.AccountId, tenant.ProjectId))
                {
                    jobs.Add(new LogSensorJob(StreamsKey(target.ClassName, tenant), LogSensorJobKind.Streams, target, tenant,
                        options.StreamPeriod, options.StreamPeriod, names));
                    jobs.Add(new LogSensorJob(CredentialsKey(target.ClassName, tenant), LogSensorJobKind.Credentials, target, tenant,
                        options.CredentialsPeriod, options.CredentialsWindow, names));

                    foreach (var (type, sensors) in inputs.TypeSensors.OrderBy(t => t.Key, StringComparer.Ordinal))
                    {
                        if (unreadable.Contains(type) || sensors.Definitions.Count == 0)
                            continue;

                        var typed = names.Where(n => n.Value.ProductType == type).ToDictionary(n => n.Key, n => n.Value, StringComparer.Ordinal);

                        if (typed.Count == 0)
                            continue;

                        foreach (var definition in sensors.Definitions)
                            jobs.Add(new LogSensorJob(DefinitionKey(target.ClassName, tenant, type, definition.Id), LogSensorJobKind.Definition, target, tenant,
                                TimeSpan.FromMinutes(definition.PeriodMinutes), TimeSpan.FromMinutes(definition.WindowMinutes), typed, type, definition));
                    }
                }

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
        public static IReadOnlyList<LogSensorWindow> Windows(DateTime? cursor, DateTime now, TimeSpan period, TimeSpan window, TimeSpan settle,
            TimeSpan horizon, int max, out long skipped, out DateTime? skippedTo)
        {
            skipped = 0;
            skippedTo = null;

            var latest = LatestEnd(now, period, settle);
            var windows = new List<LogSensorWindow>();

            if (cursor is null)
            {
                windows.Add(new LogSensorWindow(latest - window, latest));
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
                windows.Add(new LogSensorWindow(end - window, end));

            return windows;
        }
    }
}
