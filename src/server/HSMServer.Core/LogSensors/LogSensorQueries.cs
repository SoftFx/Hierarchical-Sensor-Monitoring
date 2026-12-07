using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.LogsQl;
using HSMServer.Core.ProductLogs.Vrl;

namespace HSMServer.Core.LogSensors
{
    /// <summary>
    /// The LogsQL the sensors from logs send (#2041): statistics only, each over one absolute half-open window
    /// <c>_time:[S,E)</c>, grouped by the name field (and the stream's application and log), capped at
    /// <see cref="RowLimit"/> rows plus one to tell a cut answer. The lines of the products in scope are selected by the
    /// shared name filter (<see cref="LogsQlFilter"/>), sent beside the query as extra filters (<see cref="Scopes"/>).
    /// Every string from outside (a name, a pattern, an application) is a LogsQL quoted string: <c>\</c> doubled, <c>"</c>
    /// escaped.
    /// </summary>
    public static class LogSensorQueries
    {
        public const int RowLimit = 10_000;

        // The result columns.
        public const string Lines = "lines";
        public const string Bytes = "bytes";
        public const string Last = "last";
        public const string RuleFailed = "rule_failed";
        public const string MaskingFailed = "masking_failed";
        public const string Value = "v";

        public const string Application = "application";
        public const string Log = "log";

        /// <summary>The longest link the comment of a value carries.</summary>
        public const int MaxLinkLength = 2048;


        public static string TimeFilter(DateTime fromUtc, DateTime toUtc) => $"_time:[{Iso(fromUtc)},{Iso(toUtc)})";

        /// <summary>
        /// Lines, the bytes of their messages (<c>_msg</c>, as stored before compression), the time of the last, and the
        /// lines a rule or the masking failed on, per name, application and log.
        /// </summary>
        public static string Streams(string nameField, DateTime fromUtc, DateTime toUtc) =>
            $"{TimeFilter(fromUtc, toUtc)} | stats by ({By(nameField, true)}) count() {Lines}, sum_len(_msg) {Bytes}, max(_time) {Last}, " +
            $"count() if ({LogVrlOptions.DefaultFailureField}:*) {RuleFailed}, count() if ({LogVrlOptions.DefaultMaskingFailedField}:true) {MaskingFailed}" +
            $" | limit {RowLimit + 1}";

        /// <summary>
        /// The lines that still look like they hold a credential (<see cref="CredentialPatterns"/>), per name, application
        /// and log. The candidates are selected by the patterns first (cheap), the captured value is then checked against
        /// the placeholders, and a FIX tag counts only in a logon message.
        /// </summary>
        public static string Credentials(string nameField, CredentialPatterns patterns, DateTime fromUtc, DateTime toUtc)
        {
            var json = LogsQlFilter.Quote(patterns.Json);
            var context = LogsQlFilter.Quote(patterns.FixContext);
            var fix = LogsQlFilter.Quote(patterns.Fix);

            return $"{TimeFilter(fromUtc, toUtc)} (_msg:~{json} OR (_msg:~{context} _msg:~{fix}))" +
                   $" | extract_regexp {json} from _msg | extract_regexp {fix} from _msg" +
                   $" | filter ({CredentialPatterns.FixField}:~\".\" _msg:~{context}) OR " +
                   $"({CredentialPatterns.CredentialField}:~\".\" NOT {CredentialPatterns.CredentialField}:~{LogsQlFilter.Quote(patterns.Placeholder)})" +
                   $" | stats by ({By(nameField, true)}) count() {Lines} | limit {RowLimit + 1}";
        }

        /// <summary>The statistic of a log-based sensor over the lines its filter selects, per name (and application and log).</summary>
        public static string Definition(string nameField, LogSensorDefinition definition, DateTime fromUtc, DateTime toUtc)
        {
            ArgumentNullException.ThrowIfNull(definition);

            var filters = new List<string>();

            if (!string.IsNullOrWhiteSpace(definition.Filter))
                filters.Add($"({definition.Filter})");

            // A statistic of a field is taken over the lines that carry it: min and max of a line without it would be empty.
            if (definition.Stat != LogSensorStat.Count && !string.IsNullOrEmpty(definition.Field))
                filters.Add($"{LogsQlFilter.Quote(definition.Field)}:*");

            var where = filters.Count == 0 ? string.Empty : " " + string.Join(" ", filters);

            return $"{TimeFilter(fromUtc, toUtc)}{where} | stats by ({By(nameField, definition.Group == LogSensorGroup.Stream)}) " +
                   $"{Statistic(definition)} {Value} | limit {RowLimit + 1}";
        }

        public static string Statistic(LogSensorDefinition definition)
        {
            var field = string.IsNullOrEmpty(definition.Field) ? null : LogsQlFilter.Quote(definition.Field);

            return definition.Stat switch
            {
                LogSensorStat.Count => "count()",
                LogSensorStat.Sum => $"sum({field})",
                LogSensorStat.Min => $"min({field})",
                LogSensorStat.Max => $"max({field})",
                LogSensorStat.Avg => $"avg({field})",
                _ => field is null ? "rate()" : $"rate_sum({field})",
            };
        }

        /// <summary>
        /// The names of a tenant as scopes of at most <paramref name="maxFilterBytes"/> each (a name longer than that has
        /// one of its own): the stream form as extra_stream_filters when the name field is a stream field, the field form as
        /// extra_filters otherwise. In ordinal order, each name once; none for no names.
        /// </summary>
        public static IReadOnlyList<LogStoreScope> Scopes(LogStoreTarget target, IEnumerable<string> names, int maxFilterBytes) =>
            [.. EnumerateScopes(target, names, maxFilterBytes)];

        /// <summary>
        /// <see cref="Scopes"/> one at a time: a scope is built only when it is asked for, so a caller that stops early
        /// builds no more filters than it reads.
        /// </summary>
        public static IEnumerable<LogStoreScope> EnumerateScopes(LogStoreTarget target, IEnumerable<string> names, int maxFilterBytes)
        {
            ArgumentNullException.ThrowIfNull(target);

            return Enumerate(target, (names ?? []).Where(n => n is not null).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal), maxFilterBytes);

            static IEnumerable<LogStoreScope> Enumerate(LogStoreTarget target, IEnumerable<string> ordered, int maxFilterBytes)
            {
                var chunk = new List<string>();
                string last = null;

                foreach (var name in ordered)
                {
                    chunk.Add(name);
                    var filter = LogsQlFilter.NameFilter(target.NameField, target.StreamFields, chunk);

                    if (Encoding.UTF8.GetByteCount(filter) > maxFilterBytes && chunk.Count > 1)
                    {
                        yield return ScopeOf(last);
                        chunk = [name];
                        filter = LogsQlFilter.NameFilter(target.NameField, target.StreamFields, chunk);
                    }

                    last = filter;
                }

                if (last is not null)
                    yield return ScopeOf(last);
            }
        }

        private static LogStoreScope ScopeOf(string filter) =>
            filter.StartsWith('{') ? new LogStoreScope(null, filter) : new LogStoreScope(filter, null);

        /// <summary>
        /// A link to the lines of a window in the store's web UI (vmui): the query (the product's names, the stream's
        /// application and log when given, the filter when given), the window and the tenant. Without the filter when the
        /// link would be longer than <see cref="MaxLinkLength"/>; null when even that is too long or there is no UI. Never a
        /// value from the logs but the stream's application and log, which are in the sensor's path anyway.
        /// </summary>
        public static string Link(string ui, LogTenant tenant, string nameFilter, string application, string log, string filter,
            DateTime fromUtc, DateTime toUtc)
        {
            if (string.IsNullOrEmpty(ui) || string.IsNullOrEmpty(nameFilter))
                return null;

            var scope = nameFilter;

            if (application is not null)
                scope += $" {Application}:={LogsQlFilter.Quote(application)} {Log}:={LogsQlFilter.Quote(log ?? string.Empty)}";

            var link = filter is null ? null : Build(ui, tenant, $"{scope} ({filter})", fromUtc, toUtc);

            if (link is null || link.Length > MaxLinkLength)
                link = Build(ui, tenant, scope, fromUtc, toUtc);

            return link.Length > MaxLinkLength ? null : link;
        }

        private static string Build(string ui, LogTenant tenant, string query, DateTime fromUtc, DateTime toUtc)
        {
            var minutes = Math.Max(1, (int)Math.Ceiling((toUtc - fromUtc).TotalMinutes));

            return $"{ui.TrimEnd('/')}/#/?query={Uri.EscapeDataString(query)}&g0.range_input={minutes}m&g0.end_input={Uri.EscapeDataString(Iso(toUtc))}" +
                   $"&g0.relative_time=none&accountID={tenant.AccountId}&projectID={tenant.ProjectId}";
        }

        public static string Iso(DateTime utc) =>
            DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        private static string By(string nameField, bool stream) =>
            stream ? $"{LogsQlFilter.Quote(nameField)}, {Application}, {Log}" : LogsQlFilter.Quote(nameField);
    }
}
