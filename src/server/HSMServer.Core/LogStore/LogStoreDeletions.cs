using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HSMServer.Core.LogSensors;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.LogsQl;
using NLog;

namespace HSMServer.Core.LogStore
{
    /// <summary>What an administrator asks to delete. The names are always given (D4): a product's or one store name.</summary>
    public sealed record LogDeletionRequest
    {
        // The names whose lines go, per tenant: a product's log names, or one value of the name field.
        public required IReadOnlyDictionary<LogTenant, IReadOnlyList<string>> Names { get; init; }

        // One storage class; null: every class.
        public string StorageClass { get; init; }

        // Exact values of the stream's application and log; null or empty: any.
        public string Application { get; init; }

        public string Log { get; init; }

        // The window [From, To), rounded down to whole seconds. From null: the oldest line; To null: now, and never later.
        public DateTime? From { get; init; }

        public DateTime? To { get; init; }

        // A LogsQL filter ANDed in parentheses: at most 4 KB, no '|' even inside quotes, no SECRET[, no _time, no comment,
        // quotes and parentheses balanced.
        public string Extra { get; init; }
    }


    public enum LogDeletionOutcome
    {
        Ok,
        // A field of the request is wrong: Errors maps it to its messages.
        Invalid,
        // The request is well formed but cannot be done now: no store, no deletion in a class, a store that did not answer.
        Conflict,
        NotFound,
    }


    public sealed record LogDeletionResult<T>(LogDeletionOutcome Outcome, T Value, IReadOnlyDictionary<string, string[]> Errors, string Message)
    {
        public bool Success => Outcome == LogDeletionOutcome.Ok;

        public static LogDeletionResult<T> Ok(T value) => new(LogDeletionOutcome.Ok, value, null, null);

        public static LogDeletionResult<T> Invalid(string key, string message) =>
            new(LogDeletionOutcome.Invalid, default, new Dictionary<string, string[]> { [key] = [message] }, null);

        public static LogDeletionResult<T> Conflict(string message) => new(LogDeletionOutcome.Conflict, default, null, message);

        public static LogDeletionResult<T> NotFound() => new(LogDeletionOutcome.NotFound, default, null, null);
    }


    /// <summary>One store call of a deletion: a class in a tenant and the filter the server built for it.</summary>
    public sealed record LogDeletionTask(LogStoreTarget Target, string Filter)
    {
        public string ClassName => Target.ClassName;

        public LogTenant Tenant => new(Target.AccountId, Target.ProjectId);
    }


    /// <summary>The window, rounded, and one task per class and tenant the names are in, in the order of the settings.</summary>
    public sealed record LogDeletionPlan(DateTime From, DateTime To, IReadOnlyList<LogDeletionTask> Tasks);


    public sealed record LogDeletionGroup(string Name, string Application, string Log, long Lines);


    /// <summary>
    /// The lines a task's filter selects: the total and the largest groups by name, application and log (at most
    /// <see cref="LogStoreDeletions.MaxGroups"/>; Truncated: there are more). Status: how the read went, never the store's message.
    /// </summary>
    public sealed record LogDeletionCount(LogDeletionTask Task, LogStoreCallStatus Status, long Lines, IReadOnlyList<LogDeletionGroup> Groups, bool Truncated);


    /// <summary>
    /// The preview: the counts of each task and, when every task was counted and there is a line to delete, the token that
    /// confirms exactly this deletion for this caller until ExpiresAt, once.
    /// </summary>
    public sealed record LogDeletionPreview(DateTime From, DateTime To, IReadOnlyList<LogDeletionCount> Counts, string Token, DateTime? ExpiresAt)
    {
        public long Lines => Counts.Sum(c => c.Lines);
    }


    /// <summary>A task of a run: the store's task id when it started, else the status of the failed call. Lines: counted at the preview.</summary>
    public sealed record LogDeletionStarted(LogDeletionTask Task, long Lines, string TaskId, LogStoreCallStatus Status)
    {
        public bool Started => TaskId is not null;
    }


    public sealed record LogDeletionRun(IReadOnlyList<LogDeletionStarted> Tasks);


    /// <summary>A deletion this server started since it started (the store keeps no history; the journal does).</summary>
    public sealed record LogDeletionRecord(DateTime At, string By, string ClassName, LogTenant Tenant, string TaskId, long Lines, string Filter);


    /// <summary>The running tasks of a class, of its own tenants only; Failures: "tenant: status" of the listings that failed.</summary>
    public sealed record LogDeletionClassTasks(string ClassName, bool DeletionAvailable, IReadOnlyList<LogStoreDeleteTask> Tasks, IReadOnlyList<string> Failures);


    /// <summary>
    /// Deletion of stored lines by filter (#2043, step 8.7, decision D4). The server builds the filter itself: the names
    /// (always: a product's or one store name) AND the application AND the log AND the window AND (the extra filter), per
    /// class and tenant. A deletion is two steps:
    /// <list type="number">
    /// <item><see cref="PreviewAsync"/> counts the lines each task's filter selects with the class's read login and answers
    /// a token: an HMAC over the caller, the tasks and their filters, the counts and the expiry (10 minutes), with a key
    /// of this process.</item>
    /// <item><see cref="RunAsync"/> builds the tasks again from the same request and starts them only if the token is this
    /// caller's for exactly these tasks, has not expired and was not used (a token runs once).</item>
    /// </list>
    /// Running tasks are listed per class (<see cref="ListAsync"/>) and stopped by id (<see cref="StopAsync"/>) only when the
    /// id is among the class's running tasks in one of its tenants: the store lists and stops across tenants. Store
    /// failures are answered and logged by tenant and status only: the store's messages quote the filter.
    /// </summary>
    public sealed class LogStoreDeletions
    {
        public static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(10);

        public static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(20);

        // The groups a task's preview shows, largest first.
        public const int MaxGroups = 100;

        // The deletions kept for the list (since the server started).
        public const int MaxRecords = 50;

        public const int MaxNameLength = 1024;

        public const string Lines = "lines";

        public const string SecretMarker = "SECRET[";

        private const string TokenVersion = "v1";

        private static readonly Logger _logger = LogManager.GetLogger("LogStore");

        private readonly LogStoreOptions _options;
        private readonly ILogStoreClient _reader;
        private readonly ILogStoreDeleteClient _deleter;
        private readonly Func<DateTime> _clock;
        private readonly byte[] _key;

        private readonly object _lock = new();
        private readonly Dictionary<string, DateTime> _usedTokens = new(StringComparer.Ordinal);
        private readonly LinkedList<LogDeletionRecord> _records = new();


        public LogStoreDeletions(LogStoreOptions options, ILogStoreClient reader, ILogStoreDeleteClient deleter, Func<DateTime> clock = null, byte[] key = null)
        {
            _options = options ?? LogStoreOptions.Off;
            _reader = reader;
            _deleter = deleter;
            _clock = clock ?? (() => DateTime.UtcNow);
            _key = key ?? RandomNumberGenerator.GetBytes(32);
        }


        public bool IsOn => _options.IsOn && _reader is not null && _deleter is not null && _options.Targets.Count > 0;

        public bool IsAvailable(string className) => IsOn && _options.Targets.Any(t => t.ClassName == className && t.CanDelete);


        // === The filter ===

        /// <summary>
        /// The extra filter's problem, or null when it may go into a deletion: on top of a sensor filter's checks
        /// (<see cref="LogSensorValidator.CheckFilter"/>: 4 KB, no control character, quotes closed, no pipe, no _time, no
        /// comment, parentheses that never close the server's own), no '|' even inside quotes and no SECRET[ (D4).
        /// </summary>
        public static string CheckExtra(string extra)
        {
            if (string.IsNullOrWhiteSpace(extra))
                return null;

            if (extra.Contains('|'))
                return "No '|', not even inside quotes: a deletion takes a filter only.";

            if (extra.Contains(SecretMarker, StringComparison.OrdinalIgnoreCase))
                return $"No {SecretMarker}: a masked value is not a filter of what was stored.";

            return LogSensorValidator.CheckFilter(extra);
        }

        /// <summary>The filter of one class and tenant: names AND application AND log AND window AND (extra).</summary>
        public static string Filter(LogStoreTarget target, IReadOnlyCollection<string> names, string application, string log, DateTime fromUtc, DateTime toUtc,
            string extra)
        {
            var parts = new List<string> { LogsQlFilter.NameFilter(target.NameField, target.StreamFields, names) };

            if (!string.IsNullOrEmpty(application))
                parts.Add($"{LogSensorQueries.Application}:={LogsQlFilter.Quote(application)}");

            if (!string.IsNullOrEmpty(log))
                parts.Add($"{LogSensorQueries.Log}:={LogsQlFilter.Quote(log)}");

            parts.Add(LogSensorQueries.TimeFilter(fromUtc, toUtc));

            if (!string.IsNullOrWhiteSpace(extra))
                parts.Add($"({extra.Trim()})");

            return string.Join(" AND ", parts);
        }

        /// <summary>The tasks of a request, or why there are none. Nothing is asked of the store.</summary>
        public LogDeletionResult<LogDeletionPlan> Plan(LogDeletionRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);

            if (!IsOn)
                return LogDeletionResult<LogDeletionPlan>.Conflict("No log store is configured: there is nothing to delete.");

            var names = (request.Names ?? new Dictionary<LogTenant, IReadOnlyList<string>>())
                .Where(p => p.Value is { Count: > 0 })
                .ToDictionary(p => p.Key, p => p.Value);

            if (names.Count == 0)
                return LogDeletionResult<LogDeletionPlan>.Invalid("name", "A product or a store name is required.");

            if (names.Values.SelectMany(n => n).Any(n => string.IsNullOrEmpty(n) || n.Length > MaxNameLength))
                return LogDeletionResult<LogDeletionPlan>.Invalid("name", $"A name is 1 to {MaxNameLength} characters.");

            if (request.StorageClass is not null && !_options.Classes.Contains(request.StorageClass, StringComparer.Ordinal))
                return LogDeletionResult<LogDeletionPlan>.Invalid("storageClass", $"One of {string.Join(", ", _options.Classes)}, or none for every class.");

            if (request.Application is { Length: > MaxNameLength })
                return LogDeletionResult<LogDeletionPlan>.Invalid("application", $"At most {MaxNameLength} characters.");

            if (request.Log is { Length: > MaxNameLength })
                return LogDeletionResult<LogDeletionPlan>.Invalid("log", $"At most {MaxNameLength} characters.");

            if (CheckExtra(request.Extra) is { } problem)
                return LogDeletionResult<LogDeletionPlan>.Invalid("extra", problem);

            var now = Seconds(_clock());
            var to = request.To is { } requestedTo ? Seconds(Utc(requestedTo)) : now;
            var from = request.From is { } requestedFrom ? Seconds(Utc(requestedFrom)) : DateTime.UnixEpoch;

            if (to > now)
                to = now;

            if (from >= to)
                return LogDeletionResult<LogDeletionPlan>.Invalid("from", "The window is empty: from must be before to (and to is never after now).");

            var tasks = new List<LogDeletionTask>();

            foreach (var target in _options.Targets)
            {
                if (request.StorageClass is not null && target.ClassName != request.StorageClass)
                    continue;

                if (!names.TryGetValue(new LogTenant(target.AccountId, target.ProjectId), out var tenantNames))
                    continue;

                if (!target.CanDelete)
                    return LogDeletionResult<LogDeletionPlan>.Conflict(
                        $"Lines of class {target.ClassName} in tenant {target.Tenant} cannot be deleted: the store has no delete login for them.");

                tasks.Add(new LogDeletionTask(target, Filter(target, tenantNames, request.Application, request.Log, from, to, request.Extra)));
            }

            if (tasks.Count == 0)
                return LogDeletionResult<LogDeletionPlan>.Conflict("No storage class holds lines in the tenants of these names.");

            return LogDeletionResult<LogDeletionPlan>.Ok(new LogDeletionPlan(from, to, tasks));
        }


        // === Step 1: the preview ===

        public static string CountQuery(string filter) => $"{filter} | stats count() {Lines}";

        public static string GroupsQuery(string nameField, string filter) =>
            $"{filter} | stats by ({LogsQlFilter.Quote(nameField)}, {LogSensorQueries.Application}, {LogSensorQueries.Log}) count() {Lines} " +
            $"| sort by ({Lines} desc) | limit {MaxGroups + 1}";

        /// <summary>
        /// Counts the lines of each task with the class's read login. A token only when every task was counted and there is
        /// a line to delete. Nothing is deleted.
        /// </summary>
        public async Task<LogDeletionResult<LogDeletionPreview>> PreviewAsync(LogDeletionRequest request, string caller, CancellationToken token)
        {
            ArgumentException.ThrowIfNullOrEmpty(caller);

            var plan = Plan(request);

            if (!plan.Success)
                return new(plan.Outcome, null, plan.Errors, plan.Message);

            var (from, to, tasks) = plan.Value;
            var counts = new List<LogDeletionCount>(tasks.Count);

            foreach (var task in tasks)
                counts.Add(await CountAsync(task, from, to, token));

            if (counts.Any(c => c.Status != LogStoreCallStatus.Ok) || counts.Sum(c => c.Lines) == 0)
                return LogDeletionResult<LogDeletionPreview>.Ok(new LogDeletionPreview(from, to, counts, null, null));

            var expires = Seconds(_clock()) + TokenLifetime;

            return LogDeletionResult<LogDeletionPreview>.Ok(new LogDeletionPreview(from, to, counts,
                Token(caller, tasks, counts.Select(c => c.Lines).ToList(), expires), expires));
        }

        private async Task<LogDeletionCount> CountAsync(LogDeletionTask task, DateTime from, DateTime to, CancellationToken token)
        {
            var scope = LogStoreScope.None with { Start = from, End = to };
            var total = await _reader.QueryAsync(task.Target, CountQuery(task.Filter), scope, 2, QueryTimeout, token);

            if (!total.IsOk)
                return Failed(task, total.Status, "counted");

            var groups = await _reader.QueryAsync(task.Target, GroupsQuery(task.Target.NameField, task.Filter), scope, MaxGroups, QueryTimeout, token);

            if (!groups.IsOk)
                return Failed(task, groups.Status, "counted");

            var lines = total.Value.Rows.Sum(r => Number(r.GetValueOrDefault(Lines)));

            return new LogDeletionCount(task, LogStoreCallStatus.Ok, lines, [.. groups.Value.Rows.Select(r => new LogDeletionGroup(
                r.GetValueOrDefault(task.Target.NameField) ?? string.Empty, r.GetValueOrDefault(LogSensorQueries.Application) ?? string.Empty,
                r.GetValueOrDefault(LogSensorQueries.Log) ?? string.Empty, Number(r.GetValueOrDefault(Lines))))], groups.Value.Truncated);
        }

        private static LogDeletionCount Failed(LogDeletionTask task, LogStoreCallStatus status, string what)
        {
            // The status only: the store's message can quote the filter and what it read.
            _logger.Warn($"Product logs: the lines of a deletion in {task.Target} could not be {what} ({status})");
            return new LogDeletionCount(task, status, 0, [], false);
        }


        // === Step 2: the run ===

        /// <summary>
        /// Starts the tasks of the request when the token confirms exactly them for this caller, has not expired and was not
        /// used. The token is spent before the store is asked, so a second submission of it is refused. A task the store
        /// refused is answered by its status; the others run.
        /// </summary>
        public async Task<LogDeletionResult<LogDeletionRun>> RunAsync(LogDeletionRequest request, string caller, string confirmationToken, string by,
            CancellationToken token)
        {
            ArgumentException.ThrowIfNullOrEmpty(caller);

            if (string.IsNullOrWhiteSpace(confirmationToken))
                return LogDeletionResult<LogDeletionRun>.Invalid("confirmationToken", "Preview the deletion first: its confirmation token is required.");

            var plan = Plan(request);

            if (!plan.Success)
                return new(plan.Outcome, null, plan.Errors, plan.Message);

            var tasks = plan.Value.Tasks;

            if (Verify(confirmationToken, caller, tasks, out var counts) is { } refused)
                return LogDeletionResult<LogDeletionRun>.Invalid("confirmationToken", refused);

            var started = new List<LogDeletionStarted>(tasks.Count);

            for (var i = 0; i < tasks.Count; i++)
            {
                var task = tasks[i];
                var answer = await _deleter.StartDeleteAsync(task.Target, task.Filter, token);

                if (answer.IsOk)
                {
                    started.Add(new LogDeletionStarted(task, counts[i], answer.Value, LogStoreCallStatus.Ok));
                    Remember(new LogDeletionRecord(_clock(), by, task.ClassName, task.Tenant, answer.Value, counts[i], task.Filter));
                }
                else
                {
                    _logger.Warn($"Product logs: a deletion in {task.Target} could not be started ({answer.Status})");
                    started.Add(new LogDeletionStarted(task, counts[i], null, answer.Status));
                }
            }

            return LogDeletionResult<LogDeletionRun>.Ok(new LogDeletionRun(started));
        }

        private void Remember(LogDeletionRecord record)
        {
            lock (_lock)
            {
                _records.AddFirst(record);

                while (_records.Count > MaxRecords)
                    _records.RemoveLast();
            }
        }

        /// <summary>The deletions this server started since it started, newest first.</summary>
        public IReadOnlyList<LogDeletionRecord> Recent
        {
            get
            {
                lock (_lock)
                    return [.. _records];
            }
        }


        // === The token ===

        // v1.<expiry, unix seconds>.<lines of each task, '_'-separated>.<HMAC-SHA256, base64url>
        private string Token(string caller, IReadOnlyList<LogDeletionTask> tasks, IReadOnlyList<long> counts, DateTime expires)
        {
            var expiry = new DateTimeOffset(expires).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            var lines = string.Join("_", counts.Select(c => c.ToString(CultureInfo.InvariantCulture)));

            return $"{TokenVersion}.{expiry}.{lines}.{Base64Url(Mac(caller, tasks, expiry, lines))}";
        }

        // Null when the token confirms these tasks for this caller now (and spends it); else why not, without telling
        // which part did not match.
        private string Verify(string text, string caller, IReadOnlyList<LogDeletionTask> tasks, out IReadOnlyList<long> counts)
        {
            counts = null;

            const string mismatch = "The confirmation does not match this deletion (another filter, window, class or user): preview it again.";

            var parts = text.Split('.');

            if (parts.Length != 4 || parts[0] != TokenVersion || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var expiry))
                return mismatch;

            var lines = new List<long>();

            foreach (var part in parts[2].Split('_'))
            {
                if (!long.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                    return mismatch;

                lines.Add(value);
            }

            if (lines.Count != tasks.Count || !TryBase64Url(parts[3], out var mac))
                return mismatch;

            if (!CryptographicOperations.FixedTimeEquals(mac, Mac(caller, tasks, parts[1], parts[2])))
                return mismatch;

            var now = _clock();

            if (DateTimeOffset.FromUnixTimeSeconds(expiry).UtcDateTime <= now)
                return "The confirmation expired: preview the deletion again.";

            lock (_lock)
            {
                foreach (var used in _usedTokens.Where(p => p.Value <= now).Select(p => p.Key).ToList())
                    _usedTokens.Remove(used);

                if (!_usedTokens.TryAdd(parts[3], DateTimeOffset.FromUnixTimeSeconds(expiry).UtcDateTime))
                    return "The confirmation was already used: preview the deletion again.";
            }

            counts = lines;
            return null;
        }

        private byte[] Mac(string caller, IReadOnlyList<LogDeletionTask> tasks, string expiry, string lines)
        {
            var payload = new StringBuilder()
                .Append(TokenVersion).Append('\n')
                .Append(caller.Length).Append(':').Append(caller).Append('\n')
                .Append(expiry).Append('\n')
                .Append(lines).Append('\n');

            foreach (var task in tasks)
                payload.Append(task.ClassName).Append('\n').Append(task.Target.Tenant).Append('\n')
                       .Append(task.Filter.Length).Append(':').Append(task.Filter).Append('\n');

            return HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(payload.ToString()));
        }

        private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static bool TryBase64Url(string text, out byte[] bytes)
        {
            bytes = null;

            if (string.IsNullOrEmpty(text) || text.Length > 64 || text.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
                return false;

            var padded = text.Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - padded.Length % 4) % 4);

            try
            {
                bytes = Convert.FromBase64String(padded);
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }


        // === Running tasks ===

        /// <summary>
        /// The running tasks of each class, of the class's own tenants only (the store lists every tenant's). A class whose
        /// lines cannot be deleted is listed without asking the store.
        /// </summary>
        public async Task<IReadOnlyList<LogDeletionClassTasks>> ListAsync(CancellationToken token)
        {
            var classes = new List<LogDeletionClassTasks>();

            if (!IsOn)
                return classes;

            foreach (var className in _options.Classes)
                classes.Add(await ListClassAsync(className, token));

            return classes;
        }

        private async Task<LogDeletionClassTasks> ListClassAsync(string className, CancellationToken token)
        {
            var targets = _options.Targets.Where(t => t.ClassName == className).ToList();

            if (!targets.Any(t => t.CanDelete))
                return new LogDeletionClassTasks(className, false, [], []);

            var tenants = targets.Select(t => new LogTenant(t.AccountId, t.ProjectId)).ToHashSet();
            var tasks = new Dictionary<string, LogStoreDeleteTask>(StringComparer.Ordinal);
            var failures = new List<string>();

            // One listing per address and login: the tenants of a bundled class share their instance.
            foreach (var target in targets.Where(t => t.CanDelete).DistinctBy(t => (t.ReadUri, t.Delete?.User, t.Delete?.PasswordSecret)))
            {
                var answer = await _deleter.GetDeleteTasksAsync(target, token);

                if (!answer.IsOk)
                {
                    _logger.Warn($"Product logs: the deletion tasks of {target} could not be listed ({answer.Status})");
                    failures.Add($"{target.Tenant}: {answer.Status}");
                    continue;
                }

                foreach (var task in answer.Value)
                    if (task.Tenants.Count > 0 && task.Tenants.All(tenants.Contains))
                        tasks.TryAdd(task.TaskId, task);
            }

            return new LogDeletionClassTasks(className, true, [.. tasks.Values.OrderBy(t => t.StartedAt).ThenBy(t => t.TaskId, StringComparer.Ordinal)], failures);
        }

        /// <summary>
        /// Stops a running task of a class. NotFound unless the id is among the class's running tasks in its own tenants:
        /// the store would stop any id of any tenant. A store that could not be asked is a conflict, not a NotFound.
        /// </summary>
        public async Task<LogDeletionResult<LogStoreDeleteTask>> StopAsync(string className, string taskId, CancellationToken token)
        {
            if (!IsOn || className is null || !_options.Classes.Contains(className, StringComparer.Ordinal) || !VictoriaLogsClient.IsTaskId(taskId))
                return LogDeletionResult<LogStoreDeleteTask>.NotFound();

            var listed = await ListClassAsync(className, token);
            var task = listed.Tasks.FirstOrDefault(t => t.TaskId == taskId);

            if (task is null)
                return listed.Failures.Count > 0
                    ? LogDeletionResult<LogStoreDeleteTask>.Conflict($"The tasks of class {className} could not be listed ({string.Join("; ", listed.Failures)}).")
                    : LogDeletionResult<LogStoreDeleteTask>.NotFound();

            var target = _options.Targets.First(t => t.ClassName == className && t.CanDelete && task.Tenants.Contains(new LogTenant(t.AccountId, t.ProjectId)));
            var answer = await _deleter.StopDeleteAsync(target, taskId, token);

            if (answer.IsOk)
                return LogDeletionResult<LogStoreDeleteTask>.Ok(task);

            _logger.Warn($"Product logs: the deletion task {taskId} of {target} could not be stopped ({answer.Status})");

            return LogDeletionResult<LogStoreDeleteTask>.Conflict($"The store did not stop the task: {target.Tenant}: {answer.Status}.");
        }


        private static DateTime Utc(DateTime time) => time.Kind switch
        {
            DateTimeKind.Local => time.ToUniversalTime(),
            DateTimeKind.Unspecified => DateTime.SpecifyKind(time, DateTimeKind.Utc),
            _ => time,
        };

        private static DateTime Seconds(DateTime utc) =>
            new(utc.Ticks - utc.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);

        private static long Number(string text) =>
            long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value
            : double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? (long)number
            : 0;
    }
}
