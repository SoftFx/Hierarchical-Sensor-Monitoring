using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HSMServer.Core.LogStore
{
    // The read client of a VictoriaLogs store (#2036): the HTTP query API with the tenant in the AccountID/ProjectID
    // headers and the read login as basic auth. The HttpClient comes from the factory; its own timeout is not used, each
    // call has its own.
    public sealed class VictoriaLogsClient : ILogStoreClient, ILogStoreDeleteClient
    {
        public static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(5);

        public static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(30);

        // A field_values answer for a limit in the thousands is tens of kilobytes; anything far larger is not one.
        public const int MaxResponseBytes = 8 << 20;

        public const int MaxLimit = 100_000;

        private const int MaxErrorBodyChars = 300;

        private readonly HttpClient _http;
        private readonly ILogStoreSecrets _secrets;


        public VictoriaLogsClient(HttpClient http, ILogStoreSecrets secrets)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        }


        public async Task<LogStoreResult<LogStoreHealth>> GetHealthAsync(LogStoreTarget target, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(target);

            var watch = Stopwatch.StartNew();

            if (target.IsBundled)
            {
                var health = await SendAsync(target, null, "/health", HealthTimeout, token);

                if (!health.IsOk)
                    return LogStoreResult<LogStoreHealth>.Fail(health.Status, health.Message);
            }

            // A read of the last minute's field names checks the address, the login and the tenant together.
            var now = DateTime.UtcNow;
            var read = await SendAsync(target, target.Read, "/select/logsql/field_names", HealthTimeout, token,
                                       ("query", "*"), ("start", Unix(now.AddMinutes(-1))), ("end", Unix(now)));

            if (!read.IsOk)
                return LogStoreResult<LogStoreHealth>.Fail(read.Status, read.Message);

            var parsed = ParseValues(read.Value, out _);

            return parsed is null
                ? LogStoreResult<LogStoreHealth>.Fail(LogStoreCallStatus.InvalidResponse, $"{target}: field_names answered something that is not a value list.")
                : LogStoreResult<LogStoreHealth>.Ok(new LogStoreHealth(watch.Elapsed));
        }

        public async Task<LogStoreResult<LogStoreFieldValues>> GetFieldValuesAsync(LogStoreTarget target, string field, DateTime fromUtc, DateTime toUtc,
                                                                                   int limit, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(target);
            ArgumentException.ThrowIfNullOrWhiteSpace(field);

            if (limit < 1 || limit > MaxLimit)
                throw new ArgumentOutOfRangeException(nameof(limit), limit, $"Expected 1..{MaxLimit}.");

            if (toUtc < fromUtc)
                throw new ArgumentException($"The end ({toUtc:O}) is before the start ({fromUtc:O}).", nameof(toUtc));

            var path = target.StreamFields.Contains(field, StringComparer.Ordinal)
                ? "/select/logsql/stream_field_values"
                : "/select/logsql/field_values";

            var answer = await SendAsync(target, target.Read, path, QueryTimeout, token,
                                         ("query", "*"), ("field", field), ("start", Unix(fromUtc)), ("end", Unix(toUtc)),
                                         ("limit", limit.ToString(CultureInfo.InvariantCulture)));

            if (!answer.IsOk)
                return LogStoreResult<LogStoreFieldValues>.Fail(answer.Status, answer.Message);

            var values = ParseValues(answer.Value, out var error);

            return values is null
                ? LogStoreResult<LogStoreFieldValues>.Fail(LogStoreCallStatus.InvalidResponse, $"{target}: {path} answered something that is not a value list: {error}")
                : LogStoreResult<LogStoreFieldValues>.Ok(new LogStoreFieldValues(values, values.Count >= limit));
        }


        public async Task<LogStoreResult<LogStoreStreams>> GetStreamsAsync(LogStoreTarget target, DateTime fromUtc, DateTime toUtc, int limit,
                                                                           CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(target);

            if (limit < 1 || limit > MaxLimit)
                throw new ArgumentOutOfRangeException(nameof(limit), limit, $"Expected 1..{MaxLimit}.");

            if (toUtc < fromUtc)
                throw new ArgumentException($"The end ({toUtc:O}) is before the start ({fromUtc:O}).", nameof(toUtc));

            const string path = "/select/logsql/streams";

            var answer = await SendAsync(target, target.Read, path, QueryTimeout, token,
                                         ("query", "*"), ("start", Unix(fromUtc)), ("end", Unix(toUtc)),
                                         ("limit", limit.ToString(CultureInfo.InvariantCulture)));

            if (!answer.IsOk)
                return LogStoreResult<LogStoreStreams>.Fail(answer.Status, answer.Message);

            var values = ParseValues(answer.Value, out var error);

            if (values is null)
                return LogStoreResult<LogStoreStreams>.Fail(LogStoreCallStatus.InvalidResponse, $"{target}: {path} answered something that is not a value list: {error}");

            var streams = new List<LogStoreStream>(values.Count);

            foreach (var value in values)
            {
                if (!TryParseStream(value.Value, out var fields))
                    return LogStoreResult<LogStoreStreams>.Fail(LogStoreCallStatus.InvalidResponse, $"{target}: {path} answered a value that is not a stream.");

                streams.Add(new LogStoreStream(fields, value.Hits));
            }

            return LogStoreResult<LogStoreStreams>.Ok(new LogStoreStreams(streams, values.Count >= limit));
        }


        public async Task<LogStoreResult<LogStoreRows>> QueryAsync(LogStoreTarget target, string query, LogStoreScope scope, int maxRows,
                                                                   TimeSpan timeout, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(target);
            ArgumentException.ThrowIfNullOrWhiteSpace(query);

            if (maxRows < 1 || maxRows > MaxLimit)
                throw new ArgumentOutOfRangeException(nameof(maxRows), maxRows, $"Expected 1..{MaxLimit}.");

            const string path = "/select/logsql/query";

            var form = new List<KeyValuePair<string, string>> { new("query", query) };

            if (!string.IsNullOrEmpty(scope?.ExtraFilters))
                form.Add(new("extra_filters", scope.ExtraFilters));

            if (!string.IsNullOrEmpty(scope?.ExtraStreamFilters))
                form.Add(new("extra_stream_filters", scope.ExtraStreamFilters));

            if (scope?.Start is DateTime start)
                form.Add(new("start", FormatTime(start)));

            if (scope?.End is DateTime end)
                form.Add(new("end", FormatTime(end)));

            var answer = await SendAsync(target, target.Read, path, timeout, token, new FormUrlEncodedContent(form));

            if (!answer.IsOk)
                return LogStoreResult<LogStoreRows>.Fail(answer.Status, answer.Message);

            var rows = ParseRows(answer.Value, maxRows, out var truncated, out var error);

            return rows is null
                ? LogStoreResult<LogStoreRows>.Fail(LogStoreCallStatus.InvalidResponse, $"{target}: {path} answered something that is not NDJSON: {error}")
                : LogStoreResult<LogStoreRows>.Ok(new LogStoreRows(rows, truncated));
        }

        // One JSON object per line; empty lines are skipped. Values as text: a string as it is, anything else as its JSON.
        internal static List<IReadOnlyDictionary<string, string>> ParseRows(byte[] body, int maxRows, out bool truncated, out string error)
        {
            truncated = false;
            error = null;

            var rows = new List<IReadOnlyDictionary<string, string>>();
            var start = 0;

            while (start < body.Length)
            {
                var end = Array.IndexOf(body, (byte)'\n', start);

                if (end < 0)
                    end = body.Length;

                var line = new ReadOnlySpan<byte>(body, start, end - start);
                start = end + 1;

                if (line.Trim((byte)'\r').Trim((byte)' ').IsEmpty)
                    continue;

                if (rows.Count == maxRows)
                {
                    truncated = true;
                    break;
                }

                try
                {
                    using var document = JsonDocument.Parse(line.ToArray());

                    if (document.RootElement.ValueKind != JsonValueKind.Object)
                    {
                        error = "a line that is not an object";
                        return null;
                    }

                    var row = new Dictionary<string, string>(StringComparer.Ordinal);

                    foreach (var property in document.RootElement.EnumerateObject())
                        row[property.Name] = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : property.Value.GetRawText();

                    rows.Add(row);
                }
                catch (JsonException ex)
                {
                    error = ex.Message;
                    return null;
                }
            }

            return rows;
        }


        // A stream as VictoriaLogs writes it: {name="value",name2="value2"}, the values quoted as Go quotes them
        // (strconv.Quote: \", \\, \n, \xNN, \uNNNN, \UNNNNNNNN, ...). Names are taken as they are, up to the '='.
        internal static bool TryParseStream(string text, out IReadOnlyDictionary<string, string> fields)
        {
            fields = null;

            if (text is null || text.Length < 2 || text[0] != '{' || text[^1] != '}')
                return false;

            var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var i = 1;

            while (i < text.Length - 1)
            {
                var equals = text.IndexOf('=', i);

                if (equals <= i || equals + 1 >= text.Length || text[equals + 1] != '"')
                    return false;

                var name = text[i..equals];

                if (!TryUnquoteGo(text, equals + 1, out var value, out var end))
                    return false;

                result[name] = value;
                i = end;

                if (text[i] == ',')
                    i++;
                else if (i != text.Length - 1)
                    return false;
            }

            fields = result;
            return true;
        }

        // A Go double-quoted string starting at start (the opening quote): the text, and the index after the closing quote.
        private static bool TryUnquoteGo(string text, int start, out string value, out int end)
        {
            value = null;
            end = start;

            var bytes = new List<byte>();
            var i = start + 1;

            while (i < text.Length)
            {
                var c = text[i];

                if (c == '"')
                {
                    value = Encoding.UTF8.GetString([.. bytes]);
                    end = i + 1;
                    return true;
                }

                if (c != '\\')
                {
                    var length = char.IsHighSurrogate(c) && i + 1 < text.Length ? 2 : 1;
                    bytes.AddRange(Encoding.UTF8.GetBytes(text.Substring(i, length)));
                    i += length;
                    continue;
                }

                if (++i >= text.Length)
                    return false;

                var escape = text[i++];

                switch (escape)
                {
                    case 'a': bytes.Add(7); break;
                    case 'b': bytes.Add(8); break;
                    case 'f': bytes.Add(12); break;
                    case 'n': bytes.Add(10); break;
                    case 'r': bytes.Add(13); break;
                    case 't': bytes.Add(9); break;
                    case 'v': bytes.Add(11); break;
                    case '\\' or '"' or '\'':
                        bytes.Add((byte)escape);
                        break;
                    case 'x' or 'u' or 'U':
                    {
                        var digits = escape == 'x' ? 2 : escape == 'u' ? 4 : 8;

                        if (i + digits > text.Length || !uint.TryParse(text.AsSpan(i, digits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code))
                            return false;

                        i += digits;

                        if (escape == 'x')
                            bytes.Add((byte)code);
                        else if (code > 0x10FFFF || code is >= 0xD800 and <= 0xDFFF)
                            return false;
                        else
                            bytes.AddRange(Encoding.UTF8.GetBytes(char.ConvertFromUtf32((int)code)));
                        break;
                    }
                    case >= '0' and <= '7':
                    {
                        if (i + 2 > text.Length || !TryOctal(text, i - 1, out var octal))
                            return false;

                        i += 2;
                        bytes.Add(octal);
                        break;
                    }
                    default:
                        return false;
                }
            }

            return false;
        }

        private static bool TryOctal(string text, int start, out byte value)
        {
            value = 0;
            var code = 0;

            for (var j = start; j < start + 3; j++)
            {
                if (text[j] is < '0' or > '7')
                    return false;

                code = code * 8 + (text[j] - '0');
            }

            if (code > 255)
                return false;

            value = (byte)code;
            return true;
        }


        public async Task<LogStoreResult<LogStoreDropCounters>> GetDropCountersAsync(LogStoreTarget target, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(target);

            var answer = await SendAsync(target, target.Read, "/metrics", QueryTimeout, token);

            return answer.IsOk
                ? LogStoreResult<LogStoreDropCounters>.Ok(ParseDropCounters(Encoding.UTF8.GetString(answer.Value)))
                : LogStoreResult<LogStoreDropCounters>.Fail(answer.Status, answer.Message);
        }


        // The Prometheus text format: "vl_rows_dropped_total{reason="too_many_fields"} 3" and
        // "vl_too_long_lines_skipped_total 0". Series of one reason with other labels are added up.
        internal static LogStoreDropCounters ParseDropCounters(string text)
        {
            const string dropped = "vl_rows_dropped_total";
            const string tooLong = "vl_too_long_lines_skipped_total";

            const string freeDisk = "vl_free_disk_space_bytes";
            const string totalDisk = "vl_total_disk_space_bytes";
            const string dataSize = "vl_data_size_bytes";
            const string readOnly = "vl_storage_is_read_only";

            var byReason = new SortedDictionary<string, long>(StringComparer.Ordinal);
            long skipped = 0;
            var found = false;
            long? free = null, total = null, stored = null;
            var isReadOnly = false;

            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();

                if (line.Length == 0 || line[0] == '#')
                    continue;

                var nameEnd = line.IndexOfAny(['{', ' ']);

                if (nameEnd <= 0)
                    continue;

                var name = line[..nameEnd];

                if (name is not (dropped or tooLong or freeDisk or totalDisk or dataSize or readOnly))
                    continue;

                var labelsEnd = line[nameEnd] == '{' ? line.IndexOf('}', nameEnd) : nameEnd - 1;

                if (labelsEnd < 0)
                    continue;

                var valueText = line[(labelsEnd + 1)..].Trim().Split(' ')[0];

                if (!double.TryParse(valueText, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                    continue;

                // One data volume per instance; series of several paths or types are added up.
                switch (name)
                {
                    case freeDisk:
                        free = (free ?? 0) + (long)value;
                        continue;
                    case totalDisk:
                        total = (total ?? 0) + (long)value;
                        continue;
                    case dataSize:
                        stored = (stored ?? 0) + (long)value;
                        continue;
                    case readOnly:
                        isReadOnly |= value > 0;
                        continue;
                }

                found = true;

                if (name == tooLong)
                {
                    skipped += (long)value;
                    continue;
                }

                var labels = line[nameEnd] == '{' ? line[(nameEnd + 1)..labelsEnd] : string.Empty;
                var reason = LabelValue(labels, "reason") ?? string.Empty;

                byReason[reason] = (byReason.TryGetValue(reason, out var sum) ? sum : 0) + (long)value;
            }

            return new LogStoreDropCounters(byReason, skipped, found)
            {
                FreeDiskBytes = free,
                TotalDiskBytes = total,
                StoredBytes = stored,
                ReadOnly = isReadOnly,
            };
        }

        private static string LabelValue(string labels, string name)
        {
            var key = name + "=\"";
            var start = labels.IndexOf(key, StringComparison.Ordinal);

            while (start > 0 && labels[start - 1] != ',' && labels[start - 1] != ' ')
                start = labels.IndexOf(key, start + 1, StringComparison.Ordinal);

            if (start < 0)
                return null;

            start += key.Length;
            var end = labels.IndexOf('"', start);

            return end < 0 ? null : labels[start..end];
        }


        // === Deletion by filter (#2043, step 8.7): the target's delete login, never its read login ===

        public async Task<LogStoreResult<string>> StartDeleteAsync(LogStoreTarget target, string filter, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(target);
            ArgumentException.ThrowIfNullOrWhiteSpace(filter);

            const string path = "/delete/run_task";

            var answer = await SendAsync(target, target.Delete, path, QueryTimeout, token,
                                         new FormUrlEncodedContent([new KeyValuePair<string, string>("filter", filter)]));

            if (!answer.IsOk)
                return LogStoreResult<string>.Fail(answer.Status, answer.Message);

            var id = ParseTaskId(answer.Value);

            return id is null
                ? LogStoreResult<string>.Fail(LogStoreCallStatus.InvalidResponse, $"{target}: {path} answered without a task id.")
                : LogStoreResult<string>.Ok(id);
        }

        public async Task<LogStoreResult<IReadOnlyList<LogStoreDeleteTask>>> GetDeleteTasksAsync(LogStoreTarget target, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(target);

            const string path = "/delete/active_tasks";

            var answer = await SendAsync(target, target.Delete, path, QueryTimeout, token);

            if (!answer.IsOk)
                return LogStoreResult<IReadOnlyList<LogStoreDeleteTask>>.Fail(answer.Status, answer.Message);

            var tasks = ParseDeleteTasks(answer.Value);

            return tasks is null
                ? LogStoreResult<IReadOnlyList<LogStoreDeleteTask>>.Fail(LogStoreCallStatus.InvalidResponse, $"{target}: {path} answered something that is not a task list.")
                : LogStoreResult<IReadOnlyList<LogStoreDeleteTask>>.Ok(tasks);
        }

        public async Task<LogStoreResult<bool>> StopDeleteAsync(LogStoreTarget target, string taskId, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(target);

            if (!IsTaskId(taskId))
                throw new ArgumentException("Not a task id.", nameof(taskId));

            var answer = await SendAsync(target, target.Delete, "/delete/stop_task", QueryTimeout, token,
                                         new FormUrlEncodedContent([]), ("task_id", taskId));

            return answer.IsOk ? LogStoreResult<bool>.Ok(true) : LogStoreResult<bool>.Fail(answer.Status, answer.Message);
        }

        // A task id as the store makes them: digits.
        public static bool IsTaskId(string text) =>
            !string.IsNullOrEmpty(text) && text.Length <= 32 && text.All(c => c is >= '0' and <= '9');

        // {"task_id":"1796519614856303368"}; a number is taken too. Null when there is none or it is not a plain id.
        internal static string ParseTaskId(byte[] body)
        {
            try
            {
                using var document = JsonDocument.Parse(body);

                if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("task_id", out var id))
                    return null;

                var text = id.ValueKind switch
                {
                    JsonValueKind.String => id.GetString(),
                    JsonValueKind.Number => id.GetRawText(),
                    _ => null,
                };

                return IsTaskId(text) ? text : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        // [{"task_id":"...","tenant_ids":[{"account_id":0,"project_id":0}],"filter":"...","start_time":"2026-12-06T01:25:03.6Z"}]
        internal static List<LogStoreDeleteTask> ParseDeleteTasks(byte[] body)
        {
            try
            {
                using var document = JsonDocument.Parse(body);

                if (document.RootElement.ValueKind != JsonValueKind.Array)
                    return null;

                var tasks = new List<LogStoreDeleteTask>();

                foreach (var item in document.RootElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("task_id", out var idElement))
                        return null;

                    var id = idElement.ValueKind == JsonValueKind.String ? idElement.GetString() : idElement.GetRawText();

                    if (!IsTaskId(id))
                        return null;

                    var tenants = new List<HSMServer.Core.ProductLogs.LogTenant>();

                    if (item.TryGetProperty("tenant_ids", out var tenantIds) && tenantIds.ValueKind == JsonValueKind.Array)
                        foreach (var tenant in tenantIds.EnumerateArray())
                        {
                            if (tenant.ValueKind != JsonValueKind.Object
                                || !tenant.TryGetProperty("account_id", out var account) || !account.TryGetUInt32(out var accountId)
                                || !tenant.TryGetProperty("project_id", out var project) || !project.TryGetUInt32(out var projectId))
                                return null;

                            tenants.Add(new HSMServer.Core.ProductLogs.LogTenant(accountId, projectId));
                        }

                    var filter = item.TryGetProperty("filter", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
                    DateTime? started = item.TryGetProperty("start_time", out var s) && s.ValueKind == JsonValueKind.String
                        && DateTime.TryParse(s.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time)
                        ? DateTime.SpecifyKind(time, DateTimeKind.Utc)
                        : null;

                    tasks.Add(new LogStoreDeleteTask(id, tenants, filter, started));
                }

                return tasks;
            }
            catch (JsonException)
            {
                return null;
            }
        }


        private Task<LogStoreResult<byte[]>> SendAsync(LogStoreTarget target, LogStoreLogin login, string path, TimeSpan timeout,
                                                       CancellationToken token, params (string Name, string Value)[] query) =>
            SendAsync(target, login, path, timeout, token, null, query);

        // content: a POST of it; null: a GET.
        private async Task<LogStoreResult<byte[]>> SendAsync(LogStoreTarget target, LogStoreLogin login, string path, TimeSpan timeout,
                                                             CancellationToken token, HttpContent content, params (string Name, string Value)[] query)
        {
            var uri = BuildUri(target.ReadUri, path, query);

            using var request = new HttpRequestMessage(content is null ? HttpMethod.Get : HttpMethod.Post, uri) { Content = content };

            request.Headers.Add("AccountID", target.AccountId.ToString(CultureInfo.InvariantCulture));
            request.Headers.Add("ProjectID", target.ProjectId.ToString(CultureInfo.InvariantCulture));

            if (login is not null && !string.IsNullOrEmpty(login.User))
            {
                if (!_secrets.TryRead(login.PasswordSecret, out var password))
                    return LogStoreResult<byte[]>.Fail(LogStoreCallStatus.MissingSecret,
                                                       $"{target}: the password of the login '{login.User}' is not in the secret file '{login.PasswordSecret}'.");

                request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes($"{login.User}:{password}")));
            }

            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeoutSource.CancelAfter(timeout);

            try
            {
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutSource.Token);

                var body = await ReadLimitedAsync(response.Content, timeoutSource.Token);

                if (body is null)
                    return LogStoreResult<byte[]>.Fail(LogStoreCallStatus.InvalidResponse,
                                                       $"{target}: {path} answered more than {MaxResponseBytes} bytes.");

                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    return LogStoreResult<byte[]>.Fail(LogStoreCallStatus.Unauthorized,
                                                       $"{target}: {path} answered {(int)response.StatusCode} for {(login is null ? "no login" : $"the user '{login.User}'")}.");

                if (!response.IsSuccessStatusCode)
                    return LogStoreResult<byte[]>.Fail(StatusOf(response.StatusCode),
                                                       $"{target}: {path} answered {(int)response.StatusCode}: {Excerpt(body)}");

                return LogStoreResult<byte[]>.Ok(body);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return LogStoreResult<byte[]>.Fail(LogStoreCallStatus.Timeout, $"{target}: {path} did not answer within {timeout.TotalSeconds:0} s.");
            }
            catch (HttpRequestException ex)
            {
                return LogStoreResult<byte[]>.Fail(LogStoreCallStatus.Unreachable, $"{target}: {ex.Message}");
            }
            catch (IOException ex)
            {
                return LogStoreResult<byte[]>.Fail(LogStoreCallStatus.Unreachable, $"{target}: {ex.Message}");
            }
        }

        // 401 and 403 are answered before this.
        internal static LogStoreCallStatus StatusOf(HttpStatusCode status) => status switch
        {
            HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => LogStoreCallStatus.Busy,
            >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError => LogStoreCallStatus.Refused,
            _ => LogStoreCallStatus.BadStatus,
        };

        internal static Uri BuildUri(Uri baseUri, string path, IEnumerable<(string Name, string Value)> query)
        {
            var builder = new StringBuilder(baseUri.GetLeftPart(UriPartial.Path).TrimEnd('/')).Append(path);
            var separator = '?';

            foreach (var (name, value) in query)
            {
                builder.Append(separator).Append(name).Append('=').Append(Uri.EscapeDataString(value));
                separator = '&';
            }

            return new Uri(builder.ToString());
        }

        private static async Task<byte[]> ReadLimitedAsync(HttpContent content, CancellationToken token)
        {
            if (content.Headers.ContentLength > MaxResponseBytes)
                return null;

            await using var stream = await content.ReadAsStreamAsync(token);
            using var buffer = new MemoryStream();

            var chunk = new byte[81920];
            int read;

            while ((read = await stream.ReadAsync(chunk, token)) > 0)
            {
                if (buffer.Length + read > MaxResponseBytes)
                    return null;

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }

        // {"values":[{"value":"x","hits":12}, ...]}: the shape of field_names, field_values and stream_field_values.
        internal static List<LogStoreFieldValue> ParseValues(byte[] body, out string error)
        {
            error = null;

            try
            {
                using var document = JsonDocument.Parse(body);

                if (document.RootElement.ValueKind != JsonValueKind.Object
                    || !document.RootElement.TryGetProperty("values", out var values)
                    || values.ValueKind != JsonValueKind.Array)
                {
                    error = "no \"values\" array";
                    return null;
                }

                var result = new List<LogStoreFieldValue>(values.GetArrayLength());

                foreach (var item in values.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.String)
                    {
                        error = "an item without a string \"value\"";
                        return null;
                    }

                    var hits = item.TryGetProperty("hits", out var h) && h.ValueKind == JsonValueKind.Number && h.TryGetInt64(out var n) ? n : 0;

                    result.Add(new LogStoreFieldValue(value.GetString(), hits));
                }

                return result;
            }
            catch (JsonException ex)
            {
                error = ex.Message;
                return null;
            }
        }

        private static string Unix(DateTime utc) =>
            new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

        // RFC 3339 in UTC, to the tick; trailing zeros of the fraction (and its dot) are dropped.
        private static string FormatTime(DateTime utc) =>
            DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);

        private static string Excerpt(byte[] body)
        {
            var text = Encoding.UTF8.GetString(body, 0, Math.Min(body.Length, MaxErrorBodyChars * 4)).Trim();

            return text.Length <= MaxErrorBodyChars ? text : text[..MaxErrorBodyChars] + "...";
        }
    }
}
