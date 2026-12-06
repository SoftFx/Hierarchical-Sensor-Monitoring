using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HSMServer.Core.LogSensors;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.LogsQl;
using NLog;

namespace HSMServer.Core.LogStore
{
    /// <summary>The windows the volumes are counted over (<c>?window=1h|24h|7d</c>).</summary>
    public enum LogVolumeWindow : byte
    {
        Hour = 0,
        Day = 1,
        Week = 2,
    }


    /// <summary>How a read of the store's usage went, per class.</summary>
    public enum LogUsageStatus : byte
    {
        // Every tenant of the class answered.
        Ok = 0,
        // No store is configured, or the server has no client for it.
        Off = 1,
        // Some tenants answered, some did not.
        Partial = 2,
        // No tenant answered.
        Unavailable = 3,
        // The read's deadline passed before every tenant answered.
        Timeout = 4,
    }


    /// <summary>
    /// The last sample of a class's instance (<c>LogStoreSensorsService</c>, every 5 minutes): whether it answered, how its
    /// call failed (a status, never the store's message), and its disk as its /metrics gives it.
    /// </summary>
    public sealed record LogStoreDiskSample(DateTime At, bool Available, LogStoreCallStatus Status, long? FreeBytes, long? TotalBytes, long? StoredBytes,
        bool ReadOnly);


    public sealed record LogStoreDayHits(DateTime Day, long Lines);


    /// <summary>
    /// The lines a class holds per UTC day over its retention (at most <see cref="LogStoreUsage.MaxHitsDays"/> days), every
    /// tenant added up. Failures: "tenant: status" of the tenants that did not answer, never the store's message.
    /// </summary>
    public sealed record LogStoreClassHits(string ClassName, LogUsageStatus Status, DateTime FromUtc, DateTime ToUtc, IReadOnlyList<LogStoreDayHits> Days,
        IReadOnlyList<string> Failures, DateTime ComputedAt)
    {
        // The oldest day the class still holds a line of; null when none.
        public DateTime? OldestDay => Days.FirstOrDefault(d => d.Lines > 0)?.Day;
    }


    public sealed record LogStoreVolume(LogTenant Tenant, string Name, string Application, string Log, long Lines, long Bytes);


    /// <summary>
    /// The lines and bytes of <c>_msg</c> per log name, application and log of a class over a window, largest first, at most
    /// <see cref="LogStoreUsage.MaxVolumeRows"/> per tenant (Truncated: a tenant had more).
    /// </summary>
    public sealed record LogStoreClassVolumes(string ClassName, LogVolumeWindow Window, LogUsageStatus Status, DateTime FromUtc, DateTime ToUtc,
        IReadOnlyList<LogStoreVolume> Volumes, bool Truncated, IReadOnlyList<string> Failures, DateTime ComputedAt);


    /// <summary>
    /// What the store holds, for the admin page's Store tab (#2043, step 8.6): the last disk sample of each class, its lines
    /// per day and the oldest day it keeps, and the volumes per log name, application and log over a window (D5: on demand
    /// only). The queries are the server's own (no text of a request reaches them), sent with each class's read login.
    /// <list type="bullet">
    /// <item>An answer is kept for <see cref="CacheFor"/>; a failed or partial one is not kept.</item>
    /// <item>One query of a class runs at a time: the reads of one class wait for each other, and callers asking for the same
    /// read while it runs share it (no stampede).</item>
    /// <item>A read has its own deadline (<see cref="Deadline"/>, the wait for the class included), not the caller's: a caller
    /// that gives up does not cancel what others share. Each query has <see cref="QueryTimeout"/>.</item>
    /// <item>A store failure is answered by its status alone and logged with the store's message.</item>
    /// </list>
    /// </summary>
    public sealed class LogStoreUsage
    {
        public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(10);

        public static readonly TimeSpan DefaultDeadline = TimeSpan.FromSeconds(30);

        public static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(20);

        // The rows of one tenant's volumes query; one more marks the answer truncated.
        public const int MaxVolumeRows = 1000;

        // How far back the lines per day are counted when a class's retention is unknown or longer.
        public const int MaxHitsDays = 400;

        public const string Lines = "lines";
        public const string Bytes = "bytes";

        private static readonly Logger _logger = LogManager.GetLogger("LogStore");

        private readonly LogStoreOptions _options;
        private readonly ILogStoreClient _client;
        private readonly Func<DateTime> _clock;
        private readonly TimeSpan _deadline;
        private readonly TimeSpan _cacheFor;

        private readonly object _lock = new();
        private readonly Dictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Task> _running = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (object Value, DateTime At)> _cache = new(StringComparer.Ordinal);
        private readonly Dictionary<string, LogStoreDiskSample> _disk = new(StringComparer.Ordinal);


        public LogStoreUsage(LogStoreOptions options, ILogStoreClient client, Func<DateTime> clock = null, TimeSpan? deadline = null, TimeSpan? cacheFor = null)
        {
            _options = options ?? LogStoreOptions.Off;
            _client = client;
            _clock = clock ?? (() => DateTime.UtcNow);
            _deadline = deadline ?? DefaultDeadline;
            _cacheFor = cacheFor ?? CacheFor;
        }


        public bool IsOn => _options.IsOn && _client is not null && _options.Targets.Count > 0;


        // === The disk, from the store's sample ===

        /// <summary>Keeps a class's sample (its health and /metrics, null when the health failed) for the Store tab.</summary>
        public void RecordSample(string className, LogStoreResult<LogStoreHealth> health, LogStoreResult<LogStoreDropCounters> metrics)
        {
            if (className is null || health is null)
                return;

            var counters = metrics is { IsOk: true } ? metrics.Value : null;
            var status = !health.IsOk ? health.Status : metrics is null ? LogStoreCallStatus.Ok : metrics.Status;

            var sample = new LogStoreDiskSample(_clock(), health.IsOk, status, counters?.FreeDiskBytes, counters?.TotalDiskBytes, counters?.StoredBytes,
                counters?.ReadOnly ?? false);

            lock (_lock)
                _disk[className] = sample;
        }

        /// <summary>The last sample of a class; null before the first.</summary>
        public LogStoreDiskSample DiskOf(string className)
        {
            lock (_lock)
                return className is not null && _disk.TryGetValue(className, out var sample) ? sample : null;
        }


        // === Lines per day ===

        /// <summary>The query of one tenant's lines per UTC day between from and to.</summary>
        public static string HitsQuery(DateTime fromUtc, DateTime toUtc) =>
            $"{LogSensorQueries.TimeFilter(fromUtc, toUtc)} | stats by (_time:1d) count() {Lines} | sort by (_time)";

        public Task<LogStoreClassHits> GetHitsAsync(string className, CancellationToken token)
        {
            if (!IsOn || !_options.Classes.Contains(className, StringComparer.Ordinal))
            {
                var now = _clock();
                return Task.FromResult(new LogStoreClassHits(className, LogUsageStatus.Off, now, now, [], [], now));
            }

            return SharedAsync($"hits\n{className}", className, h => h.Status == LogUsageStatus.Ok, ReadHitsAsync,
                () => HitsTimedOut(className), token);
        }

        private async Task<LogStoreClassHits> ReadHitsAsync(string className, CancellationToken deadline)
        {
            var to = _clock();
            var days = Math.Min(MaxHitsDays, (int)Math.Ceiling((_options.RetentionOf(className) ?? TimeSpan.FromDays(MaxHitsDays)).TotalDays) + 1);
            var from = to.Date.AddDays(-days);
            var lines = new SortedDictionary<DateTime, long>();
            var failures = new List<string>();
            var answered = 0;

            foreach (var target in TargetsOf(className))
            {
                var answer = await QueryAsync(target, HitsQuery(from, to), from, to, MaxHitsDays + 2, failures, deadline);

                if (answer is null)
                    continue;

                answered++;

                foreach (var row in answer.Rows)
                    if (TryDay(row.GetValueOrDefault("_time"), out var day))
                        lines[day] = lines.GetValueOrDefault(day) + Number(row.GetValueOrDefault(Lines));
            }

            return new LogStoreClassHits(className, StatusOf(answered, failures), from, to, [.. lines.Select(p => new LogStoreDayHits(p.Key, p.Value))],
                failures, _clock());
        }

        private LogStoreClassHits HitsTimedOut(string className)
        {
            var now = _clock();
            return new LogStoreClassHits(className, LogUsageStatus.Timeout, now, now, [], [TimedOutText], now);
        }


        // === Volumes (D5: on demand) ===

        public static TimeSpan LengthOf(LogVolumeWindow window) => window switch
        {
            LogVolumeWindow.Hour => TimeSpan.FromHours(1),
            LogVolumeWindow.Week => TimeSpan.FromDays(7),
            _ => TimeSpan.FromHours(24),
        };

        public static string NameOf(LogVolumeWindow window) => window switch
        {
            LogVolumeWindow.Hour => "1h",
            LogVolumeWindow.Week => "7d",
            _ => "24h",
        };

        public static bool TryParseWindow(string text, out LogVolumeWindow window)
        {
            window = LogVolumeWindow.Day;

            switch (text)
            {
                case "1h":
                    window = LogVolumeWindow.Hour;
                    return true;
                case "24h":
                    window = LogVolumeWindow.Day;
                    return true;
                case "7d":
                    window = LogVolumeWindow.Week;
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// The query of one tenant's volumes: lines and bytes of <c>_msg</c> by the name field, application and log, largest
        /// first, at most <see cref="MaxVolumeRows"/> + 1 rows (the one more marks the answer truncated).
        /// </summary>
        public static string VolumesQuery(string nameField, DateTime fromUtc, DateTime toUtc) =>
            $"{LogSensorQueries.TimeFilter(fromUtc, toUtc)} | stats by ({LogsQlFilter.Quote(nameField)}, {LogSensorQueries.Application}, {LogSensorQueries.Log}) " +
            $"count() {Lines}, sum_len(_msg) {Bytes} | sort by ({Bytes} desc) | limit {MaxVolumeRows + 1}";

        public Task<LogStoreClassVolumes> GetVolumesAsync(string className, LogVolumeWindow window, CancellationToken token)
        {
            if (!IsOn || !_options.Classes.Contains(className, StringComparer.Ordinal))
            {
                var now = _clock();
                return Task.FromResult(new LogStoreClassVolumes(className, window, LogUsageStatus.Off, now - LengthOf(window), now, [], false, [], now));
            }

            return SharedAsync($"volumes\n{className}\n{NameOf(window)}", className, v => v.Status == LogUsageStatus.Ok,
                (name, deadline) => ReadVolumesAsync(name, window, deadline), () => VolumesTimedOut(className, window), token);
        }

        private async Task<LogStoreClassVolumes> ReadVolumesAsync(string className, LogVolumeWindow window, CancellationToken deadline)
        {
            var to = _clock();
            var from = to - LengthOf(window);
            var volumes = new List<LogStoreVolume>();
            var failures = new List<string>();
            var truncated = false;
            var answered = 0;

            foreach (var target in TargetsOf(className))
            {
                var answer = await QueryAsync(target, VolumesQuery(target.NameField, from, to), from, to, MaxVolumeRows, failures, deadline);

                if (answer is null)
                    continue;

                answered++;
                truncated |= answer.Truncated;

                var tenant = new LogTenant(target.AccountId, target.ProjectId);

                foreach (var row in answer.Rows)
                    volumes.Add(new LogStoreVolume(tenant, row.GetValueOrDefault(target.NameField) ?? string.Empty,
                        row.GetValueOrDefault(LogSensorQueries.Application) ?? string.Empty, row.GetValueOrDefault(LogSensorQueries.Log) ?? string.Empty,
                        Number(row.GetValueOrDefault(Lines)), Number(row.GetValueOrDefault(Bytes))));
            }

            volumes.Sort((a, b) => b.Bytes != a.Bytes ? b.Bytes.CompareTo(a.Bytes) : b.Lines.CompareTo(a.Lines));

            return new LogStoreClassVolumes(className, window, StatusOf(answered, failures), from, to, volumes, truncated, failures, _clock());
        }

        private LogStoreClassVolumes VolumesTimedOut(string className, LogVolumeWindow window)
        {
            var now = _clock();
            return new LogStoreClassVolumes(className, window, LogUsageStatus.Timeout, now - LengthOf(window), now, [], false,
                [TimedOutText], now);
        }

        private string TimedOutText => $"not read within {_deadline.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)} s";


        // === One read of a class at a time, shared and kept ===

        // The answer kept under key while it is fresh; else the read running under key; else a new one, which waits for the
        // class's gate. The read runs on the pool with its own deadline, so a caller that gives up (token) only stops waiting.
        private Task<T> SharedAsync<T>(string key, string className, Func<T, bool> keep, Func<string, CancellationToken, Task<T>> read, Func<T> timedOut,
            CancellationToken token) where T : class
        {
            Task<T> running;

            lock (_lock)
            {
                if (_cache.TryGetValue(key, out var kept) && _clock() - kept.At < _cacheFor)
                    return Task.FromResult((T)kept.Value);

                if (_running.TryGetValue(key, out var shared))
                    running = (Task<T>)shared;
                else
                {
                    if (!_gates.TryGetValue(className, out var gate))
                        _gates[className] = gate = new SemaphoreSlim(1, 1);

                    // Task.Run: the read never starts inside this lock, so it cannot finish (and leave _running) before it is in it.
                    running = Task.Run(() => RunAsync(key, gate, className, keep, read, timedOut));
                    _running[key] = running;
                }
            }

            return running.WaitAsync(token);
        }

        private async Task<T> RunAsync<T>(string key, SemaphoreSlim gate, string className, Func<T, bool> keep, Func<string, CancellationToken, Task<T>> read,
            Func<T> timedOut) where T : class
        {
            T result;

            try
            {
                using var deadline = new CancellationTokenSource(_deadline);

                try
                {
                    await gate.WaitAsync(deadline.Token);

                    try
                    {
                        result = await read(className, deadline.Token);
                    }
                    finally
                    {
                        gate.Release();
                    }
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                {
                    result = timedOut();
                }
            }
            catch (Exception ex)
            {
                _logger.Error(ex, $"Product logs: the usage read {key.Replace('\n', ' ')} of the store failed");
                result = null;
            }

            lock (_lock)
            {
                _running.Remove(key);

                if (result is not null && keep(result))
                    _cache[key] = (result, _clock());
            }

            return result ?? timedOut();
        }

        // One query; null when it failed, which is added to failures as "tenant: status" (the store's message, which can
        // quote what it read, only goes to the server log).
        private async Task<LogStoreRows> QueryAsync(LogStoreTarget target, string query, DateTime from, DateTime to, int maxRows, List<string> failures,
            CancellationToken deadline)
        {
            // The deadline cancels the whole read (RunAsync answers it as a timeout).
            var answer = await _client.QueryAsync(target, query, LogStoreScope.None with { Start = from, End = to }, maxRows, QueryTimeout, deadline);

            if (answer.IsOk)
                return answer.Value;

            _logger.Warn($"Product logs: the usage of {target} could not be read ({answer.Status}): {answer.Message}");
            failures.Add($"{target.Tenant}: {answer.Status}");

            return null;
        }

        private IEnumerable<LogStoreTarget> TargetsOf(string className) => _options.Targets.Where(t => t.ClassName == className);

        private static LogUsageStatus StatusOf(int answered, IReadOnlyCollection<string> failures) =>
            answered == 0 ? LogUsageStatus.Unavailable : failures.Count > 0 ? LogUsageStatus.Partial : LogUsageStatus.Ok;

        private static long Number(string text) =>
            long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value
            : double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? (long)number
            : 0;

        private static bool TryDay(string text, out DateTime day)
        {
            day = default;

            if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time))
                return false;

            day = DateTime.SpecifyKind(time.Date, DateTimeKind.Utc);
            return true;
        }
    }
}
