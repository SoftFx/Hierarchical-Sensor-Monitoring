using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HSMServer.Core.LogStore;
using NLog;

namespace HSMServer.Core.LogSensors
{
    /// <summary>
    /// What the store's check of the log-based sensors (or the saved queries) found: the queries it refused (keyed
    /// <c>sensors[i].filter</c>, or <c>queries[i].query</c>), and the names of those it could not check (the store away, busy
    /// or slow, or past the check's deadline), saved unchecked.
    /// </summary>
    public sealed record LogSensorDryRunResult(IDictionary<string, string[]> Refused, IReadOnlyList<string> Unchecked);


    /// <summary>
    /// The store's own check of the log-based sensors of a type before they are saved (#2041): each definition's query is
    /// sent once over the last minute, scoped to a name no product has, so the store parses it and reads next to nothing.
    /// At most <see cref="Parallel"/> queries run at a time, each within <see cref="Timeout"/>, all within one
    /// <see cref="Deadline"/>, so a slow store holds the save for that long at most. A query the store refuses (400: a filter
    /// it cannot parse, a field it cannot take a statistic of) makes the save a 422 under <c>sensors[i].filter</c>. Any other
    /// failure, or no answer by the deadline, does not block the save: the sensor is saved unchecked, the answer names it, and
    /// its runs report the store's answer then. The saved queries of a type (#2043) take the same check
    /// (<see cref="CheckQueriesAsync"/>).
    /// </summary>
    public sealed class LogSensorDryRun
    {
        // A log name no product has in practice: the scope reads no line.
        internal const string NoProductName = "hsm-sensor-dry-run-2041-7f3c0e2a";

        public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        public static readonly TimeSpan DefaultDeadline = TimeSpan.FromSeconds(15);

        public const int Parallel = 4;

        private static readonly Logger _logger = LogManager.GetCurrentClassLogger();

        private readonly LogStoreOptions _options;
        private readonly ILogStoreClient _client;
        private readonly Func<DateTime> _clock;


        public LogSensorDryRun(LogStoreOptions options, ILogStoreClient client, Func<DateTime> clock = null, TimeSpan? deadline = null)
        {
            _options = options ?? LogStoreOptions.Off;
            _client = client;
            _clock = clock ?? (() => DateTime.UtcNow);
            Deadline = deadline ?? DefaultDeadline;
        }


        public TimeSpan Deadline { get; }


        /// <summary>The refused queries and the sensors not checked; both empty when every query was accepted.</summary>
        public Task<LogSensorDryRunResult> CheckAsync(IReadOnlyList<LogSensorDefinition> definitions, CancellationToken token) =>
            RunAsync(definitions, d => d.Name, (target, d, from, to) => LogSensorQueries.Definition(target.NameField, d, from, to),
                     i => $"sensors[{i}].filter", "The log store refused the query of this sensor: ", "log-based sensor", "Sensors from logs", token);

        /// <summary>
        /// The same check of the saved queries of a type (#2043), under the same scope, window, parallel limit and deadline:
        /// each query is sent as written with one row at most (<see cref="SavedQueryProbe"/>); a query the store refuses is
        /// keyed <c>queries[i].query</c>, and the names of those it could not check are in <c>Unchecked</c>.
        /// </summary>
        public Task<LogSensorDryRunResult> CheckQueriesAsync(IReadOnlyList<HSMServer.Core.ProductLogs.LogSavedQuery> queries, CancellationToken token) =>
            RunAsync(queries, q => q.Name, (_, q, _, _) => SavedQueryProbe(q.Query),
                     i => $"queries[{i}].query", "The log store refused this query: ", "saved query", "Product logs", token);

        /// <summary>
        /// A saved query as the check sends it: as written, then <c>| limit 1</c> on a line of its own (a comment on the
        /// query's last line ends there), so that even a query that returns lines returns one at most; the scope reads none.
        /// </summary>
        public static string SavedQueryProbe(string query) => query + "\n| limit 1";


        private async Task<LogSensorDryRunResult> RunAsync<T>(IReadOnlyList<T> items, Func<T, string> nameOf,
            Func<LogStoreTarget, T, DateTime, DateTime, string> queryOf, Func<int, string> keyOf, string refusedPrefix, string what,
            string logPrefix, CancellationToken token) where T : class
        {
            if (!_options.IsOn || _client is null || _options.Targets.Count == 0 || items is null)
                return new LogSensorDryRunResult(new Dictionary<string, string[]>(), []);

            var target = _options.Targets[0];
            var scope = LogSensorQueries.Scopes(target, [NoProductName], int.MaxValue)[0];
            var to = _clock();
            to = new DateTime(to.Ticks - to.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc);
            var from = to.AddMinutes(-1);

            // The indexes whose query the store answered: null when it accepted it, its message when it refused it. One write
            // per index, so a check that ends after the deadline is either all in the snapshot below or not in it at all.
            var answered = new ConcurrentDictionary<int, string>();

            // Neither is disposed while a check may still run past the deadline (a client that does not stop when asked).
            var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(Deadline);
            var slots = new SemaphoreSlim(Parallel);

            async Task CheckOneAsync(int i, T item)
            {
                try
                {
                    await slots.WaitAsync(deadline.Token);

                    try
                    {
                        var answer = await _client.QueryAsync(target, queryOf(target, item, from, to),
                                                              scope with { Start = from, End = to }, 1, Timeout, deadline.Token);

                        if (answer.Status == LogStoreCallStatus.Refused)
                            answered[i] = answer.Message ?? string.Empty;
                        else if (answer.IsOk)
                            answered[i] = null;
                        else
                            _logger.Warn($"{logPrefix}: the {what} '{nameOf(item)}' could not be checked ({answer.Status}: {answer.Message}); it is saved unchecked");
                    }
                    finally
                    {
                        slots.Release();
                    }
                }
                catch (Exception ex)
                {
                    // Never thrown out of a check: one past the deadline is not awaited.
                    if (ex is not OperationCanceledException)
                        _logger.Warn(ex, $"{logPrefix}: the check of the {what} '{nameOf(item)}' failed; it is saved unchecked");
                }
            }

            var checks = new List<Task>();

            for (var i = 0; i < items.Count; i++)
                if (items[i] is { } item)
                    checks.Add(CheckOneAsync(i, item));

            // The deadline holds even for a client that does not stop when asked to.
            var all = Task.WhenAll(checks);
            await Task.WhenAny(all, Task.Delay(Deadline, token));
            token.ThrowIfCancellationRequested();
            deadline.Cancel();

            if (all.IsCompleted)
                deadline.Dispose();

            var snapshot = answered.ToArray().ToDictionary(a => a.Key, a => a.Value);
            var refused = new Dictionary<string, string[]>(StringComparer.Ordinal);
            var notChecked = new List<string>();

            for (var i = 0; i < items.Count; i++)
            {
                if (items[i] is not { } item)
                    continue;

                if (!snapshot.TryGetValue(i, out var message))
                    notChecked.Add(nameOf(item));
                else if (message is not null)
                    refused[keyOf(i)] = [refusedPrefix + message];
            }

            if (!all.IsCompleted)
                _logger.Warn($"{logPrefix}: the store did not answer the check of {notChecked.Count} {what}s within {Deadline.TotalSeconds:0} s; they are saved unchecked");

            return new LogSensorDryRunResult(refused, notChecked);
        }
    }
}
