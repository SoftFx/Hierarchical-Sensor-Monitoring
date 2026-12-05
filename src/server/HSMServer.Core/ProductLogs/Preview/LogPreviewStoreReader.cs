using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HSMServer.Core.LogSensors;
using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs.LogsQl;

namespace HSMServer.Core.ProductLogs.Preview
{
    /// <summary>How the read of recent lines for a preview went.</summary>
    public enum LogPreviewStoreStatus : byte
    {
        // Every class of every tenant answered.
        Ok = 0,
        // No store is configured, or the server has no client for it.
        Off = 1,
        // The type has no product whose logs are named: there is nothing to read.
        NoNames = 2,
        // Some classes answered and some did not (or the deadline came first): the lines are of those that answered.
        Partial = 3,
        // No class answered.
        Unavailable = 4,
    }


    /// <summary>
    /// The recent lines a preview read, newest first, at most <see cref="LogPreviewStoreReader.MaxLines"/>; Skipped: lines
    /// longer than <see cref="LogPreviewStoreReader.MaxLineBytes"/>, left out. Failures: the classes that did not answer,
    /// as "class (tenant): status" (never the store's own message, which may quote what it read), and at most one entry
    /// "N class(es) not read in full (why)" for the classes the query cap or the deadline cut.
    /// </summary>
    public sealed record LogPreviewStoreRead(LogPreviewStoreStatus Status, IReadOnlyList<LogPreviewInput> Lines, int Skipped,
        IReadOnlyList<string> Failures)
    {
        public override string ToString() => $"{nameof(LogPreviewStoreRead)} {{ Status = {Status}, Lines = {Lines.Count}, Skipped = {Skipped} }}";
    }


    /// <summary>
    /// Reads the most recent lines of a product type's products from the store for the rules preview (#2043, ADR-0026 point 4
    /// as amended by D1): at most <see cref="MaxLines"/> lines over the last <see cref="Window"/>, with each class's read login,
    /// every query within <see cref="QueryTimeout"/> and all of them within <see cref="Deadline"/>. The lines are held only
    /// for the request that asked for them: never stored, cached or logged (a failure is logged and answered by its status
    /// alone). The lines are the store's, so they are already masked by the rules in force when they were written.
    /// </summary>
    public sealed class LogPreviewStoreReader
    {
        public const int MaxLines = 50;

        public const int MaxLineBytes = 32 * 1024;

        // The longest name filter one query carries; more names make more queries.
        public const int MaxScopeBytes = 8 * 1024;

        // The most queries one read sends (tenants x classes x name chunks); the rest are neither built nor sent, and the read
        // is partial.
        public const int MaxQueries = 16;

        public static readonly TimeSpan Window = TimeSpan.FromHours(24);

        public static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(5);

        public static readonly TimeSpan DefaultDeadline = TimeSpan.FromSeconds(10);

        private const string Host = "host";

        private readonly LogStoreOptions _options;
        private readonly ILogStoreClient _client;
        private readonly Func<DateTime> _clock;


        public LogPreviewStoreReader(LogStoreOptions options, ILogStoreClient client, Func<DateTime> clock = null, TimeSpan? deadline = null)
        {
            _options = options ?? LogStoreOptions.Off;
            _client = client;
            _clock = clock ?? (() => DateTime.UtcNow);
            Deadline = deadline ?? DefaultDeadline;
        }


        public TimeSpan Deadline { get; }


        /// <summary>The query of one class: the window, newest first, at most <see cref="MaxLines"/> rows, only the fields the preview reads.</summary>
        public static string Query(string nameField, DateTime fromUtc, DateTime toUtc) =>
            $"{LogSensorQueries.TimeFilter(fromUtc, toUtc)} | sort by (_time desc) | limit {MaxLines} " +
            $"| fields _time, _msg, {LogSensorQueries.Application}, {LogSensorQueries.Log}, {Host}, {LogsQlFilter.Quote(nameField)}";


        /// <param name="names">The log names to read, per tenant (<see cref="ProductLogsService.GetReadableNames"/>).</param>
        public async Task<LogPreviewStoreRead> ReadAsync(IReadOnlyDictionary<LogTenant, IReadOnlyList<string>> names, CancellationToken token)
        {
            if (!_options.IsOn || _client is null || _options.Targets.Count == 0)
                return new LogPreviewStoreRead(LogPreviewStoreStatus.Off, [], 0, []);

            // The classes to read; their name filters are built one at a time, and none past the cap.
            var classes = new List<(LogStoreTarget Target, IReadOnlyList<string> Names)>();

            foreach (var (tenant, tenantNames) in (names ?? new Dictionary<LogTenant, IReadOnlyList<string>>()).OrderBy(p => p.Key.AccountId).ThenBy(p => p.Key.ProjectId))
            {
                if (tenantNames is null || !tenantNames.Any(n => n is not null))
                    continue;

                foreach (var target in _options.TargetsOf(tenant.AccountId, tenant.ProjectId))
                    classes.Add((target, tenantNames));
            }

            if (classes.Count == 0)
                return new LogPreviewStoreRead(LogPreviewStoreStatus.NoNames, [], 0, []);

            var to = _clock();
            var from = to - Window;
            var failures = new List<string>();
            var rows = new List<(DateTime Time, LogPreviewInput Line)>();
            var skipped = 0;
            var answered = 0;

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(Deadline);

            var sent = 0;

            for (var c = 0; c < classes.Count; c++)
            {
                var (target, classNames) = classes[c];
                var where = $"{target.ClassName} ({target.AccountId}:{target.ProjectId})";
                string cut = null;

                foreach (var scope in LogSensorQueries.EnumerateScopes(target, classNames, MaxScopeBytes))
                {
                    if (sent == MaxQueries)
                        cut = $"at most {MaxQueries} queries per preview";
                    else if (deadline.IsCancellationRequested)
                    {
                        token.ThrowIfCancellationRequested();
                        cut = $"the preview's deadline of {Deadline.TotalSeconds:0} s passed";
                    }

                    if (cut is not null)
                        break;

                    sent++;
                    await ReadScopeAsync(target, scope, where);
                }

                // This class and every one after it are one entry with their count, never one per filter left.
                if (cut is not null)
                {
                    failures.Add($"{classes.Count - c} class(es) not read in full ({cut})");
                    break;
                }
            }

            var lines = rows.OrderByDescending(r => r.Time).Take(MaxLines).Select(r => r.Line).ToList();
            var status = answered == 0 ? LogPreviewStoreStatus.Unavailable
                       : failures.Count > 0 ? LogPreviewStoreStatus.Partial
                       : LogPreviewStoreStatus.Ok;

            return new LogPreviewStoreRead(status, lines, skipped, failures);


            async Task ReadScopeAsync(LogStoreTarget target, LogStoreScope scope, string where)
            {
                LogStoreResult<LogStoreRows> answer;

                try
                {
                    answer = await _client.QueryAsync(target, Query(target.NameField, from, to), scope with { Start = from, End = to },
                                                      MaxLines, QueryTimeout, deadline.Token);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    failures.Add($"{where}: not read (the preview's deadline of {Deadline.TotalSeconds:0} s passed)");
                    return;
                }

                if (!answer.IsOk)
                {
                    failures.Add($"{where}: {answer.Status}");
                    return;
                }

                answered++;

                foreach (var row in answer.Value.Rows)
                {
                    var message = row.GetValueOrDefault("_msg") ?? string.Empty;

                    if (Encoding.UTF8.GetByteCount(message) > MaxLineBytes)
                    {
                        skipped++;
                        continue;
                    }

                    rows.Add((TimeOf(row.GetValueOrDefault("_time")), new LogPreviewInput
                    {
                        Message = message,
                        Application = row.GetValueOrDefault(LogSensorQueries.Application),
                        Log = row.GetValueOrDefault(LogSensorQueries.Log),
                        Host = row.GetValueOrDefault(Host),
                        Product = row.GetValueOrDefault(target.NameField),
                    }));
                }
            }
        }


        private static DateTime TimeOf(string text) =>
            DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time)
                ? time
                : DateTime.MinValue;
    }
}
