using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace HSMServer.Core.ProductLogs.LogsQl
{
    /// <summary>
    /// The one builder of the LogsQL filter that selects the lines of a set of log names (#2042): the read gate puts
    /// it into every query as a mandatory filter (step 4, sent in an HTTP header), and the sensors from logs start their
    /// queries with it (step 6). Its output is printable ASCII and the same for the same input, whatever the order of the
    /// names.
    /// </summary>
    public static partial class LogsQlFilter
    {
        /// <summary>
        /// The lines that are errors: the level <c>error</c>, <c>critical</c> or <c>fatal</c>, in any case (a parsing rule of
        /// a template may keep the application's own spelling). A warning is none.
        /// </summary>
        public const string Errors = "level:~\"(?i)^(error|critical|fatal)$\"";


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
