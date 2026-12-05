using HSMServer.Core.ProductLogs;
using NLog;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace HSMServer.Core.LogStore
{
    /// <summary>The lines of one (name, application, log) in one class and tenant over the window, every host added up.</summary>
    public sealed record ObservedLog(string Class, LogTenant Tenant, string Name, string Application, string Log, long Lines);


    /// <summary>
    /// What one class and tenant held at its last read: its logs, or why it cannot be listed. Truncated: the store had
    /// more streams than were asked for, so some logs are missing.
    /// </summary>
    public sealed record ObservedTarget(string Class, LogTenant Tenant, DateTime? ObservedAt, string Unavailable, bool Truncated,
        IReadOnlyList<ObservedLog> Logs);


    /// <summary>
    /// The logs that exist in the store (#2042, decision D3): the streams of the last 7 days of every class and tenant,
    /// grouped by (name, application, log) with their line counts added up over the hosts. Read every hour by a hosted
    /// service; the log catalog (step 7) and the sensors from logs (step 6) read the last snapshot. A class and tenant that
    /// cannot be read keeps what its last read found, and the failure is logged; one whose stream fields lack the name
    /// field, <c>application</c> or <c>log</c> cannot be grouped and is marked unavailable without a request.
    /// </summary>
    public sealed class LogStreamInventory
    {
        public const int StreamLimit = 10_000;

        public static readonly TimeSpan Window = TimeSpan.FromDays(7);

        private static readonly Logger _logger = LogManager.GetLogger("LogStore");

        private volatile Snapshot _last = Snapshot.Empty;


        public sealed class Snapshot
        {
            public static Snapshot Empty { get; } = new(null, []);

            private readonly Dictionary<(LogTenant Tenant, string Name), List<ObservedLog>> _byName = [];


            public Snapshot(DateTime? observedAt, IReadOnlyList<ObservedTarget> targets)
            {
                ObservedAt = observedAt;
                Targets = targets ?? [];

                foreach (var log in Targets.SelectMany(t => t.Logs))
                {
                    if (!_byName.TryGetValue((log.Tenant, log.Name), out var list))
                        _byName[(log.Tenant, log.Name)] = list = [];

                    list.Add(log);
                }
            }


            // The last read in which at least one class and tenant answered; null before the first.
            public DateTime? ObservedAt { get; }

            public IReadOnlyList<ObservedTarget> Targets { get; }


            /// <summary>The logs found under a name in a tenant, over every class written in it.</summary>
            public IReadOnlyList<ObservedLog> Of(LogTenant tenant, string name) =>
                _byName.TryGetValue((tenant, name), out var list) ? list : [];

            public ObservedTarget TargetOf(string storageClass, LogTenant tenant) =>
                Targets.FirstOrDefault(t => t.Class == storageClass && t.Tenant == tenant);
        }


        public Snapshot Last => _last;


        /// <summary>
        /// Reads the streams of every class and tenant and publishes a new snapshot. A class and tenant that fails keeps
        /// what it had; when none answered, the snapshot stays the same instance.
        /// </summary>
        public async Task RefreshAsync(LogStoreOptions options, ILogStoreClient client, CancellationToken token, DateTime? now = null)
        {
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(client);

            var to = now ?? DateTime.UtcNow;
            var last = _last;
            var targets = new List<ObservedTarget>(options.Targets.Count);
            var answered = false;

            foreach (var target in options.Targets)
            {
                var tenant = new LogTenant(target.AccountId, target.ProjectId);
                var previous = last.TargetOf(target.ClassName, tenant);

                if (MissingFields(target) is { } missing)
                {
                    targets.Add(new ObservedTarget(target.ClassName, tenant, null,
                        $"the stream fields of the tenant lack {missing}: its streams cannot be told apart by log", false, []));
                    continue;
                }

                LogStoreResult<LogStoreStreams> answer;

                try
                {
                    answer = await client.GetStreamsAsync(target, to - Window, to, StreamLimit, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    answer = LogStoreResult<LogStoreStreams>.Fail(LogStoreCallStatus.Unreachable, $"{target}: {ex.Message}");
                }

                if (!answer.IsOk)
                {
                    _logger.Error($"Product logs: the streams of {target} could not be read ({answer.Status}): {answer.Message}. The last inventory of it is kept.");

                    // Without an earlier read the target is still listed, so the catalog tells "never read" apart from "the
                    // store refuses the read". The status only: the message may hold an address.
                    targets.Add(previous ?? new ObservedTarget(target.ClassName, tenant, null, $"the streams could not be read ({answer.Status})", false, []));

                    continue;
                }

                if (answer.Value.Truncated)
                    _logger.Warn($"Product logs: {target} has more than {StreamLimit} streams in {Window.TotalDays:0} days; the inventory holds the first {StreamLimit}.");

                answered = true;
                targets.Add(new ObservedTarget(target.ClassName, tenant, to, null, answer.Value.Truncated, Group(target, tenant, answer.Value.Streams)));
            }

            // Nothing answered: what was read before stays as it is.
            if (!answered && last.Targets.Count > 0)
                return;

            _last = new Snapshot(answered ? to : last.ObservedAt, targets);
        }


        // The fields a stream must have to be told apart by log: the name field, application and log.
        private static string MissingFields(LogStoreTarget target)
        {
            var missing = new[] { target.NameField, "application", "log" }
                .Distinct(StringComparer.Ordinal)
                .Where(f => !target.StreamFields.Contains(f, StringComparer.Ordinal))
                .ToList();

            return missing.Count == 0 ? null : string.Join(", ", missing);
        }

        private static List<ObservedLog> Group(LogStoreTarget target, LogTenant tenant, IReadOnlyList<LogStoreStream> streams)
        {
            var lines = new Dictionary<(string Name, string Application, string Log), long>();

            foreach (var stream in streams)
            {
                // The streams endpoint answers every stream field; one the line did not carry is absent (empty).
                var key = (Value(stream, target.NameField), Value(stream, "application"), Value(stream, "log"));

                lines[key] = lines.GetValueOrDefault(key) + stream.Hits;
            }

            return [.. lines.Select(p => new ObservedLog(target.ClassName, tenant, p.Key.Name, p.Key.Application, p.Key.Log, p.Value))
                            .OrderBy(l => l.Name, StringComparer.Ordinal)
                            .ThenBy(l => l.Application, StringComparer.Ordinal)
                            .ThenBy(l => l.Log, StringComparer.Ordinal)];
        }

        private static string Value(LogStoreStream stream, string field) =>
            stream.Fields.TryGetValue(field, out var value) ? value : string.Empty;
    }
}
