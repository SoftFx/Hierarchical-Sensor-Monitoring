using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace HSMServer.Core.LogStore
{
    // The reads the server makes from the log store with a class's read login (ADR-0026, point 20; #2036). Expected
    // failures are answered as a status, never thrown: the callers are background services that report a state, and a
    // store that is away is an ordinary state.
    public interface ILogStoreClient
    {
        // Bundled: the instance's /health, then a read. Existing: a read with the read login (its proxy may not route
        // /health). The write login is not checked here: only the hosts write.
        Task<LogStoreResult<LogStoreHealth>> GetHealthAsync(LogStoreTarget target, CancellationToken token);

        // The values of a field in the tenant's lines between from and to, with their line counts, at most limit of
        // them (VictoriaLogs field_values; stream_field_values when the field is a stream field of the tenant, which is
        // cheaper).
        Task<LogStoreResult<LogStoreFieldValues>> GetFieldValuesAsync(LogStoreTarget target, string field, DateTime fromUtc, DateTime toUtc,
                                                                      int limit, CancellationToken token);

        // The store's counters of lines it answered 200 for and then dropped (/metrics of the class's instance: one
        // per instance, not per tenant). An existing store's proxy must let the read login reach /metrics.
        Task<LogStoreResult<LogStoreDropCounters>> GetDropCountersAsync(LogStoreTarget target, CancellationToken token);

        // The streams of the tenant's lines between from and to, each with its stream fields and line count, at most limit
        // of them (VictoriaLogs /select/logsql/streams over every line). The observed stream inventory (#2042) reads them.
        Task<LogStoreResult<LogStoreStreams>> GetStreamsAsync(LogStoreTarget target, DateTime fromUtc, DateTime toUtc, int limit,
                                                              CancellationToken token);

        // A LogsQL query of the tenant's lines (the sensors from logs, #2041): POSTed as a form to /select/logsql/query
        // (no URL length limit, so long name lists fit), answered as NDJSON, one object per row. At most maxRows rows are
        // kept; one more makes the answer Truncated. The scope's filters go as extra_filters and extra_stream_filters,
        // which the store applies to every part of the query; its Start and End go as start and end, which bound the query
        // whatever its text says. The query has its own time range too. The server sends statistics queries, except the
        // administrators' rules preview (ADR-0026 point 4, D1), which reads at most 50 recent lines and keeps none.
        Task<LogStoreResult<LogStoreRows>> QueryAsync(LogStoreTarget target, string query, LogStoreScope scope, int maxRows, TimeSpan timeout,
                                                      CancellationToken token);
    }


    public static class LogStoreClientExtensions
    {
        // The log names found in the tenant: the values of its name field. Step 2 attaches them to products.
        public static Task<LogStoreResult<LogStoreFieldValues>> GetNameValuesAsync(this ILogStoreClient client, LogStoreTarget target,
                                                                                    DateTime fromUtc, DateTime toUtc, int limit, CancellationToken token) =>
            client.GetFieldValuesAsync(target, target.NameField, fromUtc, toUtc, limit, token);

        // The log names found in a tenant over every class written in it, the line counts added up: what the log model's
        // store listing (ILogStoreNameSource of #2037) asks for. A class that cannot be read fails the whole answer, so a
        // name is never reported as gone because its class was away.
        public static async Task<LogStoreResult<LogStoreFieldValues>> GetTenantNameValuesAsync(this ILogStoreClient client, LogStoreOptions options,
                                                                                                uint accountId, uint projectId, DateTime fromUtc,
                                                                                                DateTime toUtc, int limit, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(options);

            var lines = new Dictionary<string, long>(StringComparer.Ordinal);
            var truncated = false;

            foreach (var target in options.TargetsOf(accountId, projectId))
            {
                var answer = await client.GetNameValuesAsync(target, fromUtc, toUtc, limit, token);

                if (!answer.IsOk)
                    return LogStoreResult<LogStoreFieldValues>.Fail(answer.Status, answer.Message);

                truncated |= answer.Value.Truncated;

                foreach (var value in answer.Value.Values)
                    lines[value.Value] = lines.GetValueOrDefault(value.Value) + value.Hits;
            }

            var values = new List<LogStoreFieldValue>(lines.Count);

            foreach (var (name, hits) in lines)
                values.Add(new LogStoreFieldValue(name, hits));

            values.Sort((a, b) => string.CompareOrdinal(a.Value, b.Value));

            return LogStoreResult<LogStoreFieldValues>.Ok(new LogStoreFieldValues(values, truncated));
        }
    }


    public enum LogStoreCallStatus
    {
        Ok,
        // The login names a secret file that is missing or empty.
        MissingSecret,
        // Name resolution, connection or TLS failed.
        Unreachable,
        Timeout,
        // 401 or 403: the login is wrong or may not read this tenant or path.
        Unauthorized,
        // Any other non-2xx answer (5xx but 503, a redirect).
        BadStatus,
        // A 4xx other than 401, 403 and 429: the store refused the request itself (for a query: it does not parse or a
        // field does not fit). Asking again changes nothing until the request changes.
        Refused,
        // 429 or 503: the store is overloaded or starting; asking again later is expected to work.
        Busy,
        // A 2xx answer that is not what the endpoint returns, or larger than the client reads.
        InvalidResponse,
    }


    public sealed record LogStoreResult<T>(LogStoreCallStatus Status, T Value, string Message)
    {
        public bool IsOk => Status == LogStoreCallStatus.Ok;

        public static LogStoreResult<T> Ok(T value) => new(LogStoreCallStatus.Ok, value, string.Empty);

        public static LogStoreResult<T> Fail(LogStoreCallStatus status, string message) => new(status, default, message);
    }


    public sealed record LogStoreHealth(TimeSpan Latency);


    public sealed record LogStoreFieldValue(string Value, long Hits);


    // Truncated: the store returned as many values as were asked for, so there may be more.
    public sealed record LogStoreFieldValues(IReadOnlyList<LogStoreFieldValue> Values, bool Truncated);


    // One stream: its stream fields by name, and how many lines it has in the window.
    public sealed record LogStoreStream(IReadOnlyDictionary<string, string> Fields, long Hits);


    // Truncated: the store returned as many streams as were asked for, so there may be more.
    public sealed record LogStoreStreams(IReadOnlyList<LogStoreStream> Streams, bool Truncated);


    // Filters the store adds to every part of a query (VictoriaLogs extra_filters and extra_stream_filters): the scope a
    // caller limits a query to, for example the lines of a set of log names. Null or empty: none.
    public sealed record LogStoreScope(string ExtraFilters, string ExtraStreamFilters)
    {
        public static LogStoreScope None { get; } = new(null, null);

        // The time range the store limits the query to (its start and end arguments), whatever the query's text says: a
        // guard beside the query's own _time filter. Null: none.
        public DateTime? Start { get; init; }

        public DateTime? End { get; init; }
    }


    // The rows of a query: each the fields of one NDJSON object, values as text. Truncated: the store answered more than
    // the rows asked for; only the first are here.
    public sealed record LogStoreRows(IReadOnlyList<IReadOnlyDictionary<string, string>> Rows, bool Truncated);


    // vl_rows_dropped_total by reason (too_big_timestamp, too_small_timestamp, too_many_fields, debug, ...) and
    // vl_too_long_lines_skipped_total, as counted since the instance started. Found: the answer held at least one of
    // them (false means /metrics of something that is not VictoriaLogs, or of a version without them).
    // The same answer also gives the instance's disk (#2038): the free and total space of its data volume
    // (vl_free_disk_space_bytes, vl_total_disk_space_bytes), what its data takes (vl_data_size_bytes, storage and
    // indexdb added up), and whether the storage turned read-only (vl_storage_is_read_only, a full disk: the store then
    // answers 429 to every write). Null when the answer does not have it.
    public sealed record LogStoreDropCounters(IReadOnlyDictionary<string, long> RowsDroppedByReason, long TooLongLinesSkipped, bool Found)
    {
        public long? FreeDiskBytes { get; init; }

        public long? TotalDiskBytes { get; init; }

        public long? StoredBytes { get; init; }

        public bool ReadOnly { get; init; }


        public long Total
        {
            get
            {
                var total = TooLongLinesSkipped;

                foreach (var value in RowsDroppedByReason.Values)
                    total += value;

                return total;
            }
        }
    }
}
