using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HSMDatabase.AccessManager.DatabaseEntities.ProductLogs;
using HSMSensorDataObjects.SensorValueRequests;
using HSMServer.Core.Cache;
using HSMServer.Core.LogStore;
using NLog;

namespace HSMServer.Core.LogSensors
{
    /// <summary>The persisted state of the sensors from logs: one row of the configuration database.</summary>
    public interface ILogSensorStateStore
    {
        LogSensorStateEntity Read();

        void Write(LogSensorStateEntity entity);
    }


    /// <summary>
    /// What the scheduler counted since it was last asked (failed queries, windows skipped beyond the catch-up horizon,
    /// values the products' queues did not add, streams and postings forgotten to keep the state row within its size, saves
    /// of a state row the cursors of live jobs alone keep over its size, values for sensors a user blocked: not lost), and how
    /// far its slowest job is behind.
    /// </summary>
    public sealed record LogSensorCounters(long FailedQueries, long SkippedWindows, long ValuesNotPosted, TimeSpan Lag, long StreamsForgotten = 0,
        long StateOverLimit = 0, long ValuesBlocked = 0);


    /// <summary>How one class and tenant of the store answered the sensors from logs.</summary>
    public sealed record LogSensorTargetStatus(string Class, string Tenant, DateTime? LastSuccess, string LastError, DateTime? NextAttempt);


    /// <summary>
    /// A job of the sensors from logs that reads a product's logs: its class and tenant, the definition it runs (none for the
    /// streams and the credentials check), the product's names it reads, the end of the last window it posted, and the last
    /// error of the job or of its class and tenant with the time of the next attempt (none while it runs).
    /// </summary>
    public sealed record LogSensorJobStatus(string Key, LogSensorJobKind Kind, string Class, string Tenant, string ProductType, string DefinitionId,
        IReadOnlyList<string> Names, DateTime? PostedUpTo, string LastError, DateTime? NextAttempt);


    /// <summary>
    /// Runs the sensors from logs (#2041): at each tick, the jobs of the log model (<see cref="LogSensorPlanner"/>) over
    /// their due windows, statistics queries only, at most a few at a time and one per class, each window's rows turned into
    /// values (<see cref="LogSensorResults"/>) and posted through the products' bounded lanes. A job's cursor advances once
    /// the values of its window were handed to the products' queues; the cursors and the streams are kept in the database,
    /// so a restart catches up its downtime. A class and tenant that fails backs off (30 s up to 15 min); a busy store is
    /// asked again at the next tick; a query the store refuses backs off only its job. A tick never throws into its host.
    /// </summary>
    public sealed class LogSensorScheduler
    {
        public static readonly IReadOnlyList<TimeSpan> Backoff =
            [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(8), TimeSpan.FromMinutes(15)];

        public const string DiagnosticDescription =
            "Whether the sensors from logs of this product ran: false while a class or tenant of the store its logs are in cannot be read, its " +
            "product type's sensors cannot be read, it has more streams than are posted, or a path of its sensors holds something else (a sensor " +
            "of another type, a table sensor, an alias) so their values are not added. The comment says what is wrong and where.";

        private static readonly Logger _logger = LogManager.GetLogger("LogSensors");

        private readonly LogStoreOptions _store;
        private readonly ILogStoreClient _client;
        private readonly ILogQueryAddresses _addresses;
        private readonly Func<LogSensorInputs> _inputs;
        private readonly ILogSensorStateStore _stateStore;
        private readonly LogSensorOptions _options;
        private readonly Func<DateTime> _clock;
        private readonly ServerValueLanes _lanes;

        private readonly object _lock = new();
        private readonly Dictionary<string, TargetState> _targets = new(StringComparer.Ordinal);
        private readonly Dictionary<string, JobState> _jobs = new(StringComparer.Ordinal);
        private readonly Dictionary<Guid, (bool Ok, string Comment, DateTime Posted)> _diagnostics = [];
        private readonly HashSet<string> _logged = new(StringComparer.Ordinal);

        private LogSensorState _state;
        private bool _dirty;
        private long _failedQueries, _skippedWindows, _valuesNotPosted, _streamsForgotten, _stateOverLimit, _valuesBlocked;

        // Per product, the paths whose values were refused because the path holds something else (another type, a table
        // sensor, an alias), with the answer and when: named by the product's diagnostic until a value is added there again,
        // or none was refused there for ConflictForgetAfter (the sensor is no longer posted).
        private readonly Dictionary<Guid, Dictionary<string, (string Reason, DateTime Seen)>> _conflicts = [];
        private const int MaxConflictsPerProduct = 20;
        private static readonly TimeSpan ConflictForgetAfter = TimeSpan.FromHours(6);
        private bool _overLogged;

        // The jobs of the last tick: a cursor of another job may be forgotten to keep the state row within its size.
        private HashSet<string> _liveJobs;
        private TimeSpan _lag;


        public LogSensorScheduler(LogStoreOptions store, ILogStoreClient client, ILogQueryAddresses addresses, Func<LogSensorInputs> inputs,
            IServerSensorValues values, ILogSensorStateStore stateStore, LogSensorOptions options = null, Func<DateTime> clock = null)
        {
            _store = store ?? LogStoreOptions.Off;
            _client = client;
            _addresses = addresses ?? new StoreQueryAddresses(_store);
            _inputs = inputs;
            _stateStore = stateStore;
            _options = options ?? LogSensorOptions.Default;
            _clock = clock ?? (() => DateTime.UtcNow);
            _lanes = new ServerValueLanes(values, "Sensors from logs", _options.MaxPendingBatches, _logger);
        }


        public LogSensorOptions Options => _options;


        /// <summary>One tick: every due window of every job, within the tick's budget. Never throws (but a cancellation).</summary>
        public async Task TickAsync(CancellationToken token = default)
        {
            var started = _clock();

            try
            {
                LoadState();

                var inputs = _inputs?.Invoke() ?? LogSensorInputs.Empty;
                var jobs = LogSensorPlanner.Jobs(inputs, _store, _options);
                var patterns = CredentialPatterns.From(inputs.MaskingRules);
                LogSensorResults results;

                lock (_lock)
                {
                    if (_state.Forget(started - _options.StreamForgetAfter) > 0)
                        _dirty = true;

                    if (_state.Prune(inputs.Products, inputs.TypeSensors, inputs.UnreadableTypes) > 0)
                        _dirty = true;

                    ForgetCursors(jobs, started);
                    ForgetRuntime(inputs, jobs);
                    _liveJobs = jobs.Select(j => j.Key).ToHashSet(StringComparer.Ordinal);
                    results = new LogSensorResults(_state, _options, inputs.TypeSensors);
                }

                using var all = new SemaphoreSlim(_options.MaxConcurrentQueries);
                var perClass = jobs.Select(j => j.Target.ClassName).Distinct(StringComparer.Ordinal)
                                   .ToDictionary(c => c, _ => new SemaphoreSlim(_options.MaxConcurrentQueriesPerClass), StringComparer.Ordinal);

                try
                {
                    // Streams first in each class: the other jobs read the streams they find.
                    var ordered = jobs.OrderBy(j => j.Kind).ToList();
                    await Task.WhenAll(ordered.Select(job => RunJobAsync(job, patterns, results, started, all, perClass[job.Target.ClassName], token)));
                }
                finally
                {
                    foreach (var semaphore in perClass.Values)
                        semaphore.Dispose();
                }

                PostDiagnostics(inputs, jobs, results, started, token);

                // The posts of this tick, waited for within what is left of the budget, so their cursors are saved now.
                var left = _options.TickBudget - (_clock() - started);

                if (left > TimeSpan.Zero)
                    await Task.WhenAny(_lanes.WhenIdle(), Task.Delay(left, token));

                lock (_lock)
                    _lag = Lag(jobs, _clock());

                SaveState();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Sensors from logs: a tick failed; the next tick goes on from the saved cursors");
            }
        }

        /// <summary>The posts of every product: done when they hold nothing. For tests.</summary>
        public Task WhenPosted() => _lanes.WhenIdle();

        /// <summary>The counters since the last call, and the lag of the slowest job at the last tick.</summary>
        public LogSensorCounters TakeCounters()
        {
            lock (_lock)
            {
                var counters = new LogSensorCounters(_failedQueries, _skippedWindows, _valuesNotPosted, _lag, _streamsForgotten, _stateOverLimit, _valuesBlocked);
                _failedQueries = _skippedWindows = _valuesNotPosted = _streamsForgotten = _stateOverLimit = _valuesBlocked = 0;
                return counters;
            }
        }

        /// <summary>How every class and tenant the sensors from logs asked answered.</summary>
        public IReadOnlyList<LogSensorTargetStatus> Targets()
        {
            lock (_lock)
                return [.. _targets.OrderBy(t => t.Key, StringComparer.Ordinal)
                    .Select(t => new LogSensorTargetStatus(t.Value.Class, t.Value.Tenant, t.Value.LastSuccess, t.Value.LastError, t.Value.NextAttempt))];
        }

        /// <summary>The streams of a product as the sensors from logs know them.</summary>
        public IReadOnlyList<(string Application, string Log, string Class, string Tenant, DateTime Seen, DateTime? LastLine)> StreamsOf(Guid productId)
        {
            lock (_lock)
            {
                LoadState();

                return [.. _state.Streams.Where(s => s.Key.Product == productId)
                    .OrderBy(s => s.Key.Application, StringComparer.Ordinal).ThenBy(s => s.Key.Log, StringComparer.Ordinal)
                    .Select(s => (s.Value.Application, s.Value.Log, s.Value.Class, s.Value.Tenant, s.Value.Seen,
                        s.Value.LastLine == DateTime.MinValue ? (DateTime?)null : s.Value.LastLine))];
            }
        }

        /// <summary>The jobs that read a product's logs now (from the current log model), with how they ran so far.</summary>
        public IReadOnlyList<LogSensorJobStatus> JobsOf(Guid productId)
        {
            var jobs = LogSensorPlanner.Jobs(_inputs?.Invoke() ?? LogSensorInputs.Empty, _store, _options);

            lock (_lock)
            {
                LoadState();

                return [.. jobs.Where(j => j.Owners.Values.Any(o => o.ProductId == productId)).Select(job =>
                {
                    _jobs.TryGetValue(job.Key, out var state);
                    _targets.TryGetValue(job.TargetKey, out var target);

                    var error = target?.LastError ?? state?.LastError;
                    var next = new[] { state?.NextAttempt, target?.NextAttempt }.Max();

                    return new LogSensorJobStatus(job.Key, job.Kind, job.Target.ClassName, job.Tenant.ToString(), job.ProductType, job.Definition?.Id,
                        job.NamesOf(productId), _state.Cursors.TryGetValue(job.Key, out var end) ? end : null, error,
                        error is not null && next > DateTime.MinValue ? next : null);
                })];
            }
        }

        /// <summary>The end of the last window a job posted; null before its first.</summary>
        public DateTime? CursorOf(string jobKey)
        {
            lock (_lock)
            {
                LoadState();
                return _state.Cursors.TryGetValue(jobKey, out var end) ? end : null;
            }
        }


        // === A job ===

        private async Task RunJobAsync(LogSensorJob job, CredentialPatterns patterns, LogSensorResults results, DateTime started,
            SemaphoreSlim all, SemaphoreSlim perClass, CancellationToken token)
        {
            IReadOnlyList<LogSensorWindow> windows;
            TargetState target;
            JobState state;

            lock (_lock)
            {
                target = TargetOf(job);
                state = JobOf(job);

                if (target.NextAttempt > started || state.NextAttempt > started)
                    return;

                // The later of the last window in flight and the saved cursor: a skip moves the cursor past windows still in flight.
                DateTime? cursor = _state.Cursors.TryGetValue(job.Key, out var end) ? end : null;

                if (state.InFlight.Count > 0 && (cursor is null || state.InFlight[^1].End > cursor))
                    cursor = state.InFlight[^1].End;

                windows = LogSensorPlanner.Windows(cursor, started, job.Period, job.Window, _options.Settle, LogSensorPlanner.Horizon(job.Target, _options),
                    _options.MaxWindowsPerJobPerTick, out var skipped, out var skippedTo);

                if (skipped > 0)
                {
                    _skippedWindows += skipped;
                    _state.Cursors[job.Key] = skippedTo.Value;
                    _dirty = true;
                    _logger.Error($"Sensors from logs: {job.Key} skipped {skipped} windows up to {skippedTo:O}: they are beyond the catch-up horizon " +
                                  $"({LogSensorPlanner.Horizon(job.Target, _options).TotalHours:0.#} h); their values are not posted");
                }
            }

            var ui = _addresses.Of(job.Target)?.Ui;
            var scopes = LogSensorQueries.Scopes(job.Target, job.Owners.Keys, _options.MaxScopeBytes);

            foreach (var window in windows)
            {
                if (_clock() - started > _options.TickBudget || token.IsCancellationRequested)
                    return;

                // Another job of the class and tenant failed meanwhile: its backoff holds this one too.
                lock (_lock)
                    if (target.NextAttempt > started)
                        return;

                var query = job.Kind switch
                {
                    LogSensorJobKind.Streams => LogSensorQueries.Streams(job.Target.NameField, window.From, window.To),
                    LogSensorJobKind.Credentials => LogSensorQueries.Credentials(job.Target.NameField, patterns, window.From, window.To),
                    _ => LogSensorQueries.Definition(job.Target.NameField, job.Definition, window.From, window.To),
                };

                var rows = new List<IReadOnlyDictionary<string, string>>();

                foreach (var scope in scopes)
                {
                    // The store bounds the query to the window too, whatever the filter says.
                    var answer = await QueryAsync(job, query, scope with { Start = window.From, End = window.To }, all, perClass, started, token);

                    if (answer is null)
                        return;

                    if (!answer.IsOk)
                    {
                        Failed(job, target, state, answer.Status, answer.Message);
                        return;
                    }

                    if (answer.Value.Truncated)
                    {
                        lock (_lock)
                            _valuesNotPosted++;

                        LogOnce($"truncated|{job.Key}", $"Sensors from logs: {job.Key} answered more than {LogSensorQueries.RowLimit} rows for the window ending " +
                                                         $"{window.To:O}; the rest are not posted (logged once per job)");
                    }

                    rows.AddRange(answer.Value.Rows);
                }

                Dictionary<Guid, List<ServerSensorValue>> values;
                Pending pending;
                int bytesMissing;

                lock (_lock)
                {
                    Succeeded(job, target, state);

                    bytesMissing = results.BytesMissing;
                    values = job.Kind switch
                    {
                        LogSensorJobKind.Streams => results.Streams(job, window, rows, ui),
                        LogSensorJobKind.Credentials => results.Credentials(job, window, rows, ui),
                        _ => results.Definition(job, window, rows, ui),
                    };

                    // A Bytes value without its column is lost, though its Lines is posted.
                    bytesMissing = results.BytesMissing - bytesMissing;
                    _valuesNotPosted += bytesMissing;

                    _dirty = true;
                    pending = new Pending(window.To, values.Count);
                    state.InFlight.Add(pending);

                    if (values.Count == 0)
                        Commit(job.Key, state);
                }

                if (bytesMissing > 0)
                    LogOnce($"bytes|{job.Key}", $"Sensors from logs: {job.Key} answered rows without a readable '{LogSensorQueries.Bytes}' for the window ending " +
                                                $"{window.To:O}; {bytesMissing} Bytes values are not posted, their Lines are (logged once per job)");

                foreach (var (productId, list) in values)
                    _lanes.Enqueue(productId, new ServerValuesBatch(window.To, list, outcome => Posted(job.Key, productId, state, pending, list, outcome)), token);
            }
        }

        // The answer of one query; null when the tick's budget ran out before it could start.
        private async Task<LogStoreResult<LogStoreRows>> QueryAsync(LogSensorJob job, string query, LogStoreScope scope, SemaphoreSlim all,
            SemaphoreSlim perClass, DateTime started, CancellationToken token)
        {
            await perClass.WaitAsync(token);

            try
            {
                await all.WaitAsync(token);

                try
                {
                    if (_clock() - started > _options.TickBudget)
                        return null;

                    return await _client.QueryAsync(job.Target, query, scope, LogSensorQueries.RowLimit, _options.QueryTimeout, token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    return LogStoreResult<LogStoreRows>.Fail(LogStoreCallStatus.Unreachable, $"{job.Target}: {ex.Message}");
                }
                finally
                {
                    all.Release();
                }
            }
            finally
            {
                perClass.Release();
            }
        }

        // A value refused for a sensor a user blocked is deliberate, not lost: counted apart. One refused because its path holds
        // something else is a configuration to fix there: named by the product's diagnostic, not counted as lost either. Any
        // other value not added (a whole batch that failed or was dropped included) is lost.
        private void Posted(string jobKey, Guid productId, JobState state, Pending pending, List<ServerSensorValue> values, ServerValuesOutcome outcome)
        {
            var lost = new List<(string Path, string Reason)>();
            var blocked = 0;
            var conflicts = new List<(string Path, string Reason)>();
            var added = new List<string>();

            foreach (var value in values)
            {
                var path = value.Value.Path;

                switch (outcome.ErrorOf(path))
                {
                    case null:
                        added.Add(path);
                        break;
                    case var reason when outcome.Failure is null && ServerValueAnswers.IsBlocked(reason):
                        blocked++;
                        break;
                    case var reason when outcome.Failure is null && ServerValueAnswers.IsPathConflict(reason):
                        conflicts.Add((path, reason));
                        break;
                    case var reason:
                        lost.Add((path, reason));
                        break;
                }
            }

            if (lost.Count > 0)
                LogOnce($"posted|{jobKey}|{outcome.Failure ?? lost[0].Reason}",
                        $"Sensors from logs: {lost.Count} values of {jobKey} for the window ending {pending.End:O} were not added: " +
                        $"{outcome.Failure ?? string.Join("; ", lost.Take(3).Select(p => $"{p.Path}: {p.Reason}"))} (logged once per reason)");

            foreach (var (path, reason) in conflicts)
                LogOnce($"conflict|{productId}|{path}|{reason}",
                        $"Sensors from logs: the values of {path} of product {productId} are not added: {reason} Rename the log-based sensor, " +
                        "or move or remove what holds the path (logged once per path and reason)");

            lock (_lock)
            {
                _valuesNotPosted += lost.Count;
                _valuesBlocked += blocked;

                if (conflicts.Count > 0 || (added.Count > 0 && _conflicts.ContainsKey(productId)))
                {
                    if (!_conflicts.TryGetValue(productId, out var paths))
                        _conflicts[productId] = paths = new Dictionary<string, (string, DateTime)>(StringComparer.Ordinal);

                    foreach (var path in added)
                        paths.Remove(path);

                    var now = _clock();

                    foreach (var (path, reason) in conflicts)
                        if (paths.Count < MaxConflictsPerProduct || paths.ContainsKey(path))
                            paths[path] = (reason, now);

                    if (paths.Count == 0)
                        _conflicts.Remove(productId);
                }

                pending.Remaining--;
                Commit(jobKey, state);
            }
        }

        // Under the lock: the cursor moves over the windows at the head whose values were all handed over; never backwards,
        // past a skip beyond the catch-up horizon made while they were in flight.
        private void Commit(string jobKey, JobState state)
        {
            while (state.InFlight.Count > 0 && state.InFlight[0].Remaining <= 0)
            {
                var end = state.InFlight[0].End;
                state.InFlight.RemoveAt(0);

                if (_state.Cursors.TryGetValue(jobKey, out var current) && current >= end)
                    continue;

                _state.Cursors[jobKey] = end;
                _dirty = true;
            }
        }


        // === Failures and backoff ===

        private void Failed(LogSensorJob job, TargetState target, JobState state, LogStoreCallStatus status, string message)
        {
            var now = _clock();

            lock (_lock)
            {
                _failedQueries++;

                switch (status)
                {
                    case LogStoreCallStatus.Busy:
                        target.LastError = $"{status}: {message}";
                        break;

                    case LogStoreCallStatus.Refused:
                        state.Failures++;
                        state.NextAttempt = now + Backoff[Math.Min(state.Failures - 1, Backoff.Count - 1)];
                        state.LastError = $"{status}: {message}";
                        break;

                    case LogStoreCallStatus.MissingSecret or LogStoreCallStatus.Unauthorized:
                        target.Failures++;
                        target.NextAttempt = now + Backoff[^1];
                        target.LastError = $"{status}: {message}";
                        break;

                    default:
                        target.Failures++;
                        target.NextAttempt = now + Backoff[Math.Min(target.Failures - 1, Backoff.Count - 1)];
                        target.LastError = $"{status}: {message}";
                        break;
                }
            }

            if (status == LogStoreCallStatus.Refused)
                LogOnce($"refused|{job.Key}", $"Sensors from logs: the store refused the query of {job.Key}: {message} (logged once until it is accepted)");
            else
                LogOnce($"target|{job.TargetKey}", $"Sensors from logs: class {job.Target.ClassName} tenant {job.Tenant} cannot be read ({status}): {message} " +
                                                   "(logged once until it answers again)");
        }

        // Under the lock.
        private void Succeeded(LogSensorJob job, TargetState target, JobState state)
        {
            if (target.LastError is not null && _logged.Remove($"target|{job.TargetKey}"))
                _logger.Info($"Sensors from logs: class {job.Target.ClassName} tenant {job.Tenant} answers again");

            if (state.LastError is not null)
                _logged.Remove($"refused|{job.Key}");

            target.Failures = 0;
            target.NextAttempt = DateTime.MinValue;
            target.LastError = null;
            target.LastSuccess = _clock();
            state.Failures = 0;
            state.NextAttempt = DateTime.MinValue;
            state.LastError = null;
        }

        private void LogOnce(string key, string message)
        {
            lock (_lock)
            {
                if (_logged.Count > 10_000)
                    _logged.Clear();

                if (!_logged.Add(key))
                    return;
            }

            _logger.Error(message);
        }

        private TargetState TargetOf(LogSensorJob job)
        {
            if (!_targets.TryGetValue(job.TargetKey, out var target))
                _targets[job.TargetKey] = target = new TargetState { Class = job.Target.ClassName, Tenant = job.Tenant.ToString() };

            return target;
        }

        private JobState JobOf(LogSensorJob job)
        {
            if (!_jobs.TryGetValue(job.Key, out var state))
                _jobs[job.Key] = state = new JobState();

            return state;
        }


        // === The per-product diagnostic ===

        // `.logs/Log sensors` of every product in use: posted when it changes, and again every DiagnosticRepeat.
        private void PostDiagnostics(LogSensorInputs inputs, IReadOnlyList<LogSensorJob> jobs, LogSensorResults results, DateTime now, CancellationToken token)
        {
            var unreadable = inputs.UnreadableTypes.ToHashSet(StringComparer.Ordinal);

            foreach (var product in inputs.Products)
            {
                var problems = new List<string>();

                lock (_lock)
                {
                    foreach (var job in jobs.Where(j => j.Kind == LogSensorJobKind.Streams && j.Owners.Values.Any(p => p.ProductId == product.ProductId)))
                        if (_targets.TryGetValue(job.TargetKey, out var target) && target.LastError is not null)
                            problems.Add($"class {target.Class} tenant {target.Tenant} cannot be read: {target.LastError}");

                    foreach (var job in jobs.Where(j => j.Kind == LogSensorJobKind.Definition && j.Owners.Values.Any(p => p.ProductId == product.ProductId)))
                        if (_jobs.TryGetValue(job.Key, out var state) && state.LastError is not null)
                            problems.Add($"the store refuses the query of the log-based sensor '{job.Definition.Name}': {state.LastError}");

                    if (_conflicts.TryGetValue(product.ProductId, out var conflicts))
                        foreach (var (path, conflict) in conflicts.OrderBy(c => c.Key, StringComparer.Ordinal).Take(3))
                            problems.Add($"{path} is not posted: {conflict.Reason.TrimEnd('.')}; rename the log-based sensor, or move or remove what holds the path");

                    if (conflicts?.Count > 3)
                        problems.Add($"{conflicts.Count - 3} more paths are not posted for the same reason (the server log names them)");

                    if (results.Excess.TryGetValue(product.ProductId, out var excess))
                        problems.Add($"{excess} streams are not posted: the product has the most streams it may have ({_options.MaxStreamsPerProduct})");
                }

                if (product.ProductType is { } type && unreadable.Contains(type))
                    problems.Add($"the log-based sensors of the product type {type} cannot be read");

                var ok = problems.Count == 0;
                var comment = ok ? "The sensors from logs run." : string.Join("; ", problems.Distinct()) + ".";

                if (comment.Length > 1000)
                    comment = comment[..999] + "…";

                lock (_lock)
                {
                    if (_diagnostics.TryGetValue(product.ProductId, out var last) && last.Ok == ok && last.Comment == comment && now - last.Posted < _options.DiagnosticRepeat)
                        continue;

                    _diagnostics[product.ProductId] = (ok, comment, now);
                }

                _lanes.Enqueue(product.ProductId, new ServerValuesBatch(now,
                [
                    new ServerSensorValue(new BoolSensorValue { Path = LogSensorPaths.Product(LogSensorPaths.DiagnosticName), Value = ok, Time = now, Comment = comment },
                        DiagnosticDescription, null, LogSensorResults.Initiator) { Defaults = new ServerSensorDefaults { DisableTtl = true } },
                ]), token);
            }
        }


        // === State ===

        private void LoadState()
        {
            lock (_lock)
            {
                if (_state is not null)
                    return;

                try
                {
                    _state = LogSensorState.FromEntity(_stateStore?.Read());
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "Sensors from logs: the saved cursors cannot be read; the jobs start from now, the downtime is not caught up");
                    _state = new LogSensorState();
                }
            }
        }

        private void SaveState()
        {
            LogSensorStateEntity entity;

            lock (_lock)
            {
                if (!_dirty || _stateStore is null)
                    return;

                var fit = _state.Fit(_options.MaxStateBytes, _liveJobs);
                entity = fit.Entity;
                _dirty = false;

                if (fit.Streams + fit.Postings + fit.Cursors > 0)
                {
                    _streamsForgotten += fit.Streams + fit.Postings;
                    _logger.Error($"Sensors from logs: the state row reached its limit of {_options.MaxStateBytes} bytes; {fit.Streams} streams seen longest ago, " +
                                  $"{fit.Postings} product-level postings and {fit.Cursors} cursors of jobs that no longer exist are forgotten (the sensors " +
                                  "are posted again once their lines are seen)");
                }

                // Written whole all the same: dropping a live job's cursor would post its windows again after a restart.
                if (fit.Over)
                {
                    _stateOverLimit++;

                    if (!_overLogged)
                    {
                        _overLogged = true;
                        _logger.Error($"Sensors from logs: the state row is {fit.Bytes} bytes, over its limit of {_options.MaxStateBytes}, with only the cursors " +
                                      $"of the {_state.Cursors.Count} live jobs left; it is written whole (logged once until it fits again)");
                    }
                }
                else
                {
                    _overLogged = false;
                }
            }

            try
            {
                _stateStore.Write(entity);
            }
            catch (Exception ex)
            {
                lock (_lock)
                    _dirty = true;

                _logger.Error(ex, "Sensors from logs: the cursors could not be saved; a restart now would post some windows again");
            }
        }

        // Under the lock: the cursors of jobs that are gone and older than the catch-up horizon go too.
        private void ForgetCursors(IReadOnlyList<LogSensorJob> jobs, DateTime now)
        {
            var live = jobs.Select(j => j.Key).ToHashSet(StringComparer.Ordinal);

            foreach (var key in _state.Cursors.Where(c => !live.Contains(c.Key) && c.Value < now - _options.CatchUpHorizon).Select(c => c.Key).ToList())
            {
                _state.Cursors.Remove(key);
                _jobs.Remove(key);
                _dirty = true;
            }
        }

        // Under the lock: what the scheduler keeps in memory follows the log model, so a churn of products, types or
        // definitions does not grow it: the diagnostics of products not in use, the classes and tenants no job reads, and
        // the jobs that are gone with nothing in flight (a job with posts in flight goes at a later tick).
        private void ForgetRuntime(LogSensorInputs inputs, IReadOnlyList<LogSensorJob> jobs)
        {
            var products = inputs.Products.Select(p => p.ProductId).ToHashSet();
            var live = jobs.Select(j => j.Key).ToHashSet(StringComparer.Ordinal);
            var targets = jobs.Select(j => j.TargetKey).ToHashSet(StringComparer.Ordinal);

            foreach (var product in _diagnostics.Keys.Where(p => !products.Contains(p)).ToList())
                _diagnostics.Remove(product);

            var now = _clock();

            foreach (var (product, paths) in _conflicts.ToList())
            {
                foreach (var path in paths.Where(p => now - p.Value.Seen > ConflictForgetAfter).Select(p => p.Key).ToList())
                    paths.Remove(path);

                if (!products.Contains(product) || paths.Count == 0)
                    _conflicts.Remove(product);
            }

            foreach (var key in _targets.Keys.Where(k => !targets.Contains(k)).ToList())
                _targets.Remove(key);

            foreach (var key in _jobs.Where(j => !live.Contains(j.Key) && j.Value.InFlight.Count == 0).Select(j => j.Key).ToList())
                _jobs.Remove(key);
        }

        /// <summary>The sizes of what the scheduler keeps in memory. For tests.</summary>
        internal (int Targets, int Jobs, int Diagnostics, int Cursors, int Streams, int ProductPostings, int StreamPostings) Sizes()
        {
            lock (_lock)
                return (_targets.Count, _jobs.Count, _diagnostics.Count, _state?.Cursors.Count ?? 0, _state?.Streams.Count ?? 0,
                        _state?.ProductPosting.Count ?? 0, _state?.Streams.Values.Sum(s => s.Posting.Count) ?? 0);
        }

        private TimeSpan Lag(IReadOnlyList<LogSensorJob> jobs, DateTime now)
        {
            var lag = TimeSpan.Zero;

            foreach (var job in jobs)
                if (_state.Cursors.TryGetValue(job.Key, out var end))
                {
                    var behind = LogSensorPlanner.LatestEnd(now, job.Period, _options.Settle) - end;

                    if (behind > lag)
                        lag = behind;
                }

            return lag;
        }


        private sealed class TargetState
        {
            public string Class;
            public string Tenant;
            public int Failures;
            public DateTime NextAttempt = DateTime.MinValue;
            public string LastError;
            public DateTime? LastSuccess;
        }

        private sealed class JobState
        {
            public readonly List<Pending> InFlight = [];
            public int Failures;
            public DateTime NextAttempt = DateTime.MinValue;
            public string LastError;
        }

        private sealed class Pending(DateTime end, int remaining)
        {
            public DateTime End { get; } = end;

            public int Remaining { get; set; } = remaining;
        }
    }
}
