using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HSMServer.Core.LogStore;
using NLog;

namespace HSMServer.Core.LogSensors
{
    /// <summary>
    /// The store's own check of the log-based sensors of a type before they are saved (#2041): each definition's query is
    /// sent once over the last minute, scoped to a name no product has, so the store parses it and reads next to nothing.
    /// A query the store refuses (400: a filter it cannot parse, a field it cannot take a statistic of) makes the save a
    /// 422 under <c>sensors[i].filter</c>. Any other failure (the store away, busy, slow) does not block the save: the
    /// sensor's runs report it then.
    /// </summary>
    public sealed class LogSensorDryRun
    {
        // A log name no product has in practice: the scope reads no line.
        internal const string NoProductName = "hsm-sensor-dry-run-2041-7f3c0e2a";

        public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        private static readonly Logger _logger = LogManager.GetCurrentClassLogger();

        private readonly LogStoreOptions _options;
        private readonly ILogStoreClient _client;
        private readonly Func<DateTime> _clock;


        public LogSensorDryRun(LogStoreOptions options, ILogStoreClient client, Func<DateTime> clock = null)
        {
            _options = options ?? LogStoreOptions.Off;
            _client = client;
            _clock = clock ?? (() => DateTime.UtcNow);
        }


        /// <summary>The problems keyed sensors[i].filter; none when every query was accepted or could not be checked.</summary>
        public async Task<IDictionary<string, string[]>> CheckAsync(IReadOnlyList<LogSensorDefinition> definitions, CancellationToken token)
        {
            var problems = new Dictionary<string, string[]>(StringComparer.Ordinal);

            if (!_options.IsOn || _client is null || _options.Targets.Count == 0 || definitions is null)
                return problems;

            var target = _options.Targets[0];
            var scope = LogSensorQueries.Scopes(target, [NoProductName], int.MaxValue)[0];
            var to = _clock();
            to = new DateTime(to.Ticks - to.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc);
            var from = to.AddMinutes(-1);

            for (var i = 0; i < definitions.Count; i++)
            {
                if (definitions[i] is not { } definition)
                    continue;

                LogStoreResult<LogStoreRows> answer;

                try
                {
                    answer = await _client.QueryAsync(target, LogSensorQueries.Definition(target.NameField, definition, from, to),
                                                       scope with { Start = from, End = to }, 1, Timeout, token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    _logger.Warn(ex, $"Sensors from logs: the check of the log-based sensor '{definition.Name}' failed; it is saved unchecked");
                    continue;
                }

                if (answer.Status == LogStoreCallStatus.Refused)
                    problems[$"sensors[{i}].filter"] = [$"The log store refused the query of this sensor: {answer.Message}"];
                else if (!answer.IsOk)
                    _logger.Warn($"Sensors from logs: the log-based sensor '{definition.Name}' could not be checked ({answer.Status}: {answer.Message}); it is saved unchecked");
            }

            return problems;
        }
    }
}
