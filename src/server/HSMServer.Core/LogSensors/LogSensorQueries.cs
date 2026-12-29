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
    /// The LogsQL the sensors from logs send (#2041): statistics only, over one absolute half-open window
    /// <c>_time:[S,E)</c>, grouped by the name field and the stream's module and kind, capped at
    /// <see cref="RowLimit"/> rows plus one to tell a cut answer. The lines of the products in scope are selected by the
    /// shared name filter (<see cref="LogsQlFilter"/>), sent beside the query as extra filters (<see cref="Scopes"/>).
    /// Every string from outside (a name, a module) is a LogsQL quoted string: <c>\</c> doubled, <c>"</c>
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
        public const string Errors = "errors";

        public const string Module = "module";
        public const string Kind = "kind";

        /// <summary>The longest link the comment of a value carries.</summary>
        public const int MaxLinkLength = 2048;


        public static string TimeFilter(DateTime fromUtc, DateTime toUtc) => $"_time:[{Iso(fromUtc)},{Iso(toUtc)})";

        /// <summary>
        /// Lines, the bytes of their messages (<c>_msg</c>, as stored before compression), the time of the last, and the
        /// lines a rule or the masking failed on, per name, module and kind.
        /// </summary>
        public static string Streams(string nameField, DateTime fromUtc, DateTime toUtc) =>
            $"{TimeFilter(fromUtc, toUtc)} | stats by ({LogsQlFilter.Quote(nameField)}, {Module}, {Kind}) count() {Lines}, sum_len(_msg) {Bytes}, max(_time) {Last}, " +
            $"count() if ({LogVrlOptions.DefaultFailureField}:*) {RuleFailed}, count() if ({LogVrlOptions.DefaultMaskingFailedField}:true) {MaskingFailed}" +
            $" | limit {RowLimit + 1}";

        // === What the product logs page shows (#2034): the last period up to now, by the store's clock ===

        /// <summary>The errors (<see cref="LogsQlFilter.Errors"/>) per name.</summary>
        public static string ErrorsOfNames(string nameField, TimeSpan period) =>
            $"{Recent(period)} {LogsQlFilter.Errors} | stats by ({LogsQlFilter.Quote(nameField)}) count() {Errors} | limit {RowLimit + 1}";

        /// <summary>The errors and the time of the last line per module.</summary>
        public static string ErrorsAndLastOfModules(TimeSpan period) =>
            $"{Recent(period)} | stats by ({Module}) count() if ({LogsQlFilter.Errors}) {Errors}, max(_time) {Last} | limit {RowLimit + 1}";

        /// <summary>The time of the last line of each of the modules, however old.</summary>
        public static string LastOfModules(IReadOnlyCollection<string> streamFields, IEnumerable<string> modules) =>
            $"{LogsQlFilter.NameFilter(Module, streamFields, modules)} | stats by ({Module}) max(_time) {Last} | limit {RowLimit + 1}";

        /// <summary>
        /// The newest lines that fit all that is given (null: not asked for), with every field. Beside the statistics, for
        /// the few lines an administrator looks at while writing a module's script.
        /// </summary>
        public static string NewestLines(TimeSpan period, string module, string kind, string host, bool errorsOnly, string text, int limit)
        {
            var query = new StringBuilder(Recent(period));

            foreach (var (field, value) in new[] { (Module, module), (Kind, kind), ("host", host) })
                if (!string.IsNullOrEmpty(value))
                    query.Append($" {field}:={LogsQlFilter.Quote(value)}");

            if (errorsOnly)
                query.Append(' ').Append(LogsQlFilter.Errors);

            if (!string.IsNullOrWhiteSpace(text))
                query.Append(' ').Append(LogsQlFilter.Quote(text));

            return query.Append($" | sort by (_time desc) limit {limit}").ToString();
        }

        private static string Recent(TimeSpan period) => $"_time:{(long)period.TotalHours}h";


        /// <summary>
        /// The names of a tenant as scopes of at most <paramref name="maxFilterBytes"/> each (a name longer than that has
        /// one of its own): the stream form as extra_stream_filters when the name field is a stream field, the field form as
        /// extra_filters otherwise. In ordinal order, each name once; none for no names.
        /// </summary>
        public static IReadOnlyList<LogStoreScope> Scopes(LogStoreTarget target, IEnumerable<string> names, int maxFilterBytes) =>
            [.. EnumerateScopes(target, (names ?? []).Where(n => n is not null).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal), maxFilterBytes)];

        private static IEnumerable<LogStoreScope> EnumerateScopes(LogStoreTarget target, IEnumerable<string> ordered, int maxFilterBytes)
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

        private static LogStoreScope ScopeOf(string filter) =>
            filter.StartsWith('{') ? new LogStoreScope(null, filter) : new LogStoreScope(filter, null);

        /// <summary>
        /// A link to the lines of a window in the store's web UI (vmui): the query (the product's names, the stream's
        /// module and kind when given, the filter when given), the window and the tenant. Without the filter when the
        /// link would be longer than <see cref="MaxLinkLength"/>; null when even that is too long or there is no UI. Never a
        /// value from the logs but the stream's module and kind, which are in the sensor's path anyway.
        /// </summary>
        public static string Link(string ui, LogTenant tenant, string nameFilter, string module, string kind, string filter,
            DateTime fromUtc, DateTime toUtc)
        {
            if (string.IsNullOrEmpty(ui) || string.IsNullOrEmpty(nameFilter))
                return null;

            var scope = nameFilter;

            if (module is not null)
                scope += $" {Module}:={LogsQlFilter.Quote(module)} {Kind}:={LogsQlFilter.Quote(kind ?? string.Empty)}";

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
    }
}
