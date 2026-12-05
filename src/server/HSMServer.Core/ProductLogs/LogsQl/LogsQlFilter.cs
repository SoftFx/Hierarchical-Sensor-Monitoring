using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace HSMServer.Core.ProductLogs.LogsQl
{
    /// <summary>
    /// The one builder of the LogsQL filter that selects the lines of a set of log names (#2042): the log catalog gives it
    /// per store (step 7), the read gate puts it into every query as a mandatory filter (step 4, sent in an HTTP header),
    /// and the sensors from logs start their queries with it (step 6). Its output is printable ASCII and the same for the
    /// same input, whatever the order of the names.
    /// </summary>
    public static partial class LogsQlFilter
    {
        // A field name LogsQL takes unquoted inside a stream filter: no '.', '-' or leading digit.
        [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
        private static partial Regex PlainIdentifierRegex();


        /// <summary>
        /// The lines whose <paramref name="field"/> holds one of <paramref name="names"/>. The stream form
        /// <c>{field in ("a","b")}</c>, which the store answers from its stream index, when the field is one of the
        /// tenant's <paramref name="streamFields"/> and a plain identifier; otherwise the field form
        /// <c>"field":in("a","b")</c>. The names are ordered ordinally, each once. An empty list is refused: a filter of
        /// no name would select nothing in one form and could be dropped by a careless caller in another.
        /// </summary>
        public static string NameFilter(string field, IReadOnlyCollection<string> streamFields, IEnumerable<string> names)
        {
            ArgumentException.ThrowIfNullOrEmpty(field);
            ArgumentNullException.ThrowIfNull(names);

            var values = names.ToList();

            if (values.Count == 0)
                throw new ArgumentException("A filter needs at least one name.", nameof(names));

            if (values.Any(v => v is null))
                throw new ArgumentException("A name must not be null.", nameof(names));

            var list = string.Join(",", values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(Quote));

            return streamFields is not null && streamFields.Contains(field) && PlainIdentifierRegex().IsMatch(field)
                ? $"{{{field} in ({list})}}"
                : $"{Quote(field)}:in({list})";
        }

        /// <summary>
        /// A query limited to the lines <paramref name="filter"/> selects (a saved query of a product type, #2043):
        /// <c>filter (head) | pipes</c>, the head being the part of the query before its first pipe outside quotes (all of
        /// it without a pipe). The parentheses keep a top-level <c>or</c> of the query inside the filter's AND. Null when
        /// that cannot be done safely: a quoted string not closed, a comment ('#') before the first pipe (it could hide the
        /// closing parenthesis), parentheses in the head that would close the scope early or never close, or a
        /// <c>union</c> or <c>join</c> pipe (it brings in the lines of a query of its own). A time filter in the query stays:
        /// it narrows the reader's range.
        /// </summary>
        public static string ScopeQuery(string filter, string query)
        {
            ArgumentException.ThrowIfNullOrEmpty(filter);

            if (string.IsNullOrWhiteSpace(query))
                return null;

            var index = new List<int>(query.Length);
            var outside = HSMServer.Core.LogSensors.LogSensorValidator.OutsideQuotes(query, index);

            if (outside is null)
                return null;

            var pipe = outside.IndexOf('|');
            var headOutside = pipe < 0 ? outside : outside[..pipe];

            if (headOutside.Contains('#') || HSMServer.Core.LogSensors.LogSensorValidator.CheckParentheses(headOutside) is not null)
                return null;

            if (pipe >= 0 && OtherQueryPipeRegex().IsMatch(outside[pipe..]))
                return null;

            var head = (pipe < 0 ? query : query[..index[pipe]]).Trim();
            var pipes = pipe < 0 ? null : query[index[pipe]..].TrimEnd();

            if (head.Length == 0)
                return pipes is null ? null : $"{filter} {pipes}";

            return pipes is null ? $"{filter} ({head})" : $"{filter} ({head}) {pipes}";
        }

        // A pipe that reads the lines of a query of its own, outside the scope: '| union (...)', '| join by (...) (...)'.
        [GeneratedRegex(@"\|\s*(union|join)(?![A-Za-z0-9_.-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex OtherQueryPipeRegex();

        /// <summary>
        /// A LogsQL double-quoted string holding exactly the text, in printable ASCII: <c>"</c> and <c>\</c> escaped with a
        /// backslash, every other character outside 0x20..0x7E as <c>\uXXXX</c>, and one outside the basic plane as
        /// <c>\UXXXXXXXX</c>. LogsQL unquotes like Go, which refuses the two halves of a surrogate pair written as two
        /// <c>\u</c> escapes; a lone surrogate (no character at all) becomes U+FFFD, as UTF-8 encoding would make it.
        /// </summary>
        public static string Quote(string value)
        {
            ArgumentNullException.ThrowIfNull(value);

            var quoted = new StringBuilder(value.Length + 2).Append('"');

            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];

                if (c is '"' or '\\')
                    quoted.Append('\\').Append(c);
                else if (c is >= ' ' and <= '~')
                    quoted.Append(c);
                else if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                    quoted.Append("\\U").Append(char.ConvertToUtf32(c, value[++i]).ToString("x8", CultureInfo.InvariantCulture));
                else
                    quoted.Append("\\u").Append(((int)(char.IsSurrogate(c) ? '�' : c)).ToString("x4", CultureInfo.InvariantCulture));
            }

            return quoted.Append('"').ToString();
        }
    }
}
