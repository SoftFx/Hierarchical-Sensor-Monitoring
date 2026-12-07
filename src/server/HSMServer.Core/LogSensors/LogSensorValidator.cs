using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using HSMServer.Core.ProductLogs;

namespace HSMServer.Core.LogSensors
{
    /// <summary>
    /// The checks of the log-based sensors of a product type (#2041, owner decision 3) before they are saved. A filter is a
    /// LogsQL filter only: no pipe and no time filter outside quotes (the server adds the window), at most 4 KB. Names are
    /// path segments of the sensors: unique, none of the server's own, no separators. Ids are given where missing.
    /// </summary>
    public static partial class LogSensorValidator
    {
        public const int MaxDefinitions = 20;
        public const int MaxFilterBytes = 4096;
        public const int MaxNameLength = 64;
        public const int MaxDescriptionLength = 1000;
        public const int MaxIdLength = 64;
        public const int MinPeriodMinutes = 1;
        public const int MaxPeriodMinutes = 60;
        public const int MaxWindowMinutes = 1440;

        /// <summary>The names the server posts itself under a stream or the product; a definition may not take them.</summary>
        public static readonly IReadOnlyList<string> ReservedNames =
            [LogSensorPaths.LinesName, LogSensorPaths.BytesName, LogSensorPaths.LastLineName, LogSensorPaths.CredentialsName, LogSensorPaths.RuleFailuresName, LogSensorPaths.DiagnosticName];


        [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$")]
        public static partial Regex FieldRegex();

        [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$")]
        private static partial Regex IdRegex();

        // A time filter written into a filter: the server's window would no longer be the only one.
        [GeneratedRegex(@"(?<![A-Za-z0-9_.@-])_time\s*:", RegexOptions.CultureInvariant)]
        private static partial Regex TimeFilterRegex();


        /// <summary>The definitions with an id each (sensor-N where missing), checked; the problems are keyed sensors[i].field.</summary>
        public static IReadOnlyList<LogSensorDefinition> Normalize(IReadOnlyList<LogSensorDefinition> definitions, ProductLogsValidator.Errors errors)
        {
            definitions ??= [];

            if (definitions.Count > MaxDefinitions)
            {
                errors.Add("sensors", $"At most {MaxDefinitions} log-based sensors per product type.");
                return definitions;
            }

            var used = new HashSet<string>(definitions.Where(d => d?.Id is not null).Select(d => d.Id), StringComparer.Ordinal);
            var next = 1;
            var result = new List<LogSensorDefinition>(definitions.Count);

            foreach (var definition in definitions)
            {
                if (definition is null || definition.Id is not null)
                {
                    result.Add(definition);
                    continue;
                }

                string id;
                while (!used.Add(id = $"sensor-{next++}")) { }

                result.Add(definition with { Id = id });
            }

            Check(result, errors);
            return result;
        }

        /// <summary>
        /// Against the type's current definitions: a sensor that keeps its name keeps its kind of value. A count posts integers
        /// and every other statistic decimals, to the same path; the sensors already created there keep their type and would
        /// refuse every value of the other kind, so such a change is refused under <c>sensors[i].stat</c> and the sensor must
        /// be renamed (a new name makes new sensors). Whether the id stays or changes.
        /// </summary>
        public static void CheckValueKinds(IReadOnlyList<LogSensorDefinition> current, IReadOnlyList<LogSensorDefinition> definitions,
            ProductLogsValidator.Errors errors)
        {
            var kinds = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

            foreach (var definition in current ?? [])
                if (definition?.Name is not null)
                    kinds.TryAdd(definition.Name, definition.IsInteger);

            for (var i = 0; i < (definitions?.Count ?? 0); i++)
                if (definitions[i] is { Name: not null } definition && kinds.TryGetValue(definition.Name, out var integer) && integer != definition.IsInteger)
                    errors.Add($"sensors[{i}].stat",
                        $"The sensor '{definition.Name}' posts {Kind(integer)} values and would now post {Kind(definition.IsInteger)} ones; its sensors " +
                        "keep their type and would refuse them. Rename it: a new name makes new sensors.");
        }

        private static string Kind(bool integer) => integer ? "integer (count)" : "decimal";

        public static void Check(IReadOnlyList<LogSensorDefinition> definitions, ProductLogsValidator.Errors errors)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < definitions.Count; i++)
            {
                var key = $"sensors[{i}]";
                var definition = definitions[i];

                if (definition is null)
                {
                    errors.Add(key, "A log-based sensor is required.");
                    continue;
                }

                if (definition.Id is null || definition.Id.Length > MaxIdLength || !IdRegex().IsMatch(definition.Id))
                    errors.Add($"{key}.id", "Letters, digits, '_', '.' and '-', starting with a letter or digit, at most 64.");
                else if (!ids.Add(definition.Id))
                    errors.Add($"{key}.id", $"The id '{definition.Id}' is used twice.");

                if (CheckName(definition.Name) is { } nameProblem)
                    errors.Add($"{key}.name", nameProblem);
                else if (!names.Add(definition.Name))
                    errors.Add($"{key}.name", $"The name '{definition.Name}' is used twice (names are compared ignoring case).");

                if (definition.Description is { } description &&
                    (description.Length > MaxDescriptionLength || description.Any(c => char.IsControl(c) && c is not '\n' and not '\r' and not '\t')))
                    errors.Add($"{key}.description", $"At most {MaxDescriptionLength} characters, no control characters.");

                if (CheckFilter(definition.Filter) is { } filterProblem)
                    errors.Add($"{key}.filter", filterProblem);

                if (!Enum.IsDefined(definition.Stat))
                    errors.Add($"{key}.stat", "One of count, sum, min, max, avg, rate.");
                else if (definition.Stat == LogSensorStat.Count && definition.Field is not null)
                    errors.Add($"{key}.field", "A count takes no field: it counts the lines its filter selects.");
                else if (definition.Stat is LogSensorStat.Sum or LogSensorStat.Min or LogSensorStat.Max or LogSensorStat.Avg && definition.Field is null)
                    errors.Add($"{key}.field", $"A {definition.Stat.ToString().ToLowerInvariant()} needs the numeric field it is taken of.");

                if (definition.Field is not null && !FieldRegex().IsMatch(definition.Field))
                    errors.Add($"{key}.field", "A field name: letters, digits, '_', '.' and '-', starting with a letter or digit, at most 64.");

                if (!Enum.IsDefined(definition.Group))
                    errors.Add($"{key}.group", "One of stream, product.");

                if (definition.PeriodMinutes is < MinPeriodMinutes or > MaxPeriodMinutes)
                    errors.Add($"{key}.periodMinutes", $"From {MinPeriodMinutes} to {MaxPeriodMinutes} minutes.");
                else if (definition.WindowMinutes < definition.PeriodMinutes || definition.WindowMinutes > MaxWindowMinutes)
                    errors.Add($"{key}.windowMinutes", $"From the period ({definition.PeriodMinutes}) to {MaxWindowMinutes} minutes.");

                if (definition.Unit is { } unit && !Enum.IsDefined(unit))
                    errors.Add($"{key}.unit", "An HSM sensor unit.");

                if (definition.Alert is { } alert && (!Enum.IsDefined(alert.Operation) || !double.IsFinite(alert.Target)))
                    errors.Add($"{key}.alert", "An operation (>, >=, <, <=, =, !=) and a finite target.");
            }
        }

        /// <summary>A name: a path segment of 1 to 64 characters, no '/', '\' or control character, not one of the server's own.</summary>
        public static string CheckName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > MaxNameLength || name != name.Trim())
                return $"1 to {MaxNameLength} characters, no surrounding spaces.";

            if (name.Any(c => c is '/' or '\\' || char.IsControl(c)))
                return "No '/', '\\' or control characters: the name is a segment of the sensor's path.";

            if (name.StartsWith('.'))
                return "A name does not start with '.'.";

            if (ReservedNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                return $"'{name}' is a sensor the server posts itself ({string.Join(", ", ReservedNames)}).";

            return null;
        }

        /// <summary>
        /// A LogsQL filter as a definition carries it: null or empty (every line), at most 4 KB, no pipe, no time filter and no
        /// comment outside a quoted string ("...", '...' or `...`), quotes closed, parentheses that never close more than
        /// they opened and are all closed at the end. The server puts the filter in parentheses after the window
        /// (<c>_time:[S,E) (filter)</c>): a filter that closed them early, or a comment ('#' to the end of the line, which
        /// hides what follows it, a parenthesis included), could OR lines outside the window in. As VictoriaLogs reads it
        /// (checked on v1.55.0): "..." and '...' take backslash escapes, `...` none; '#' outside quotes starts a comment
        /// even inside a word; a backslash outside quotes escapes nothing.
        /// </summary>
        public static string CheckFilter(string filter)
        {
            if (string.IsNullOrEmpty(filter))
                return null;

            if (Encoding.UTF8.GetByteCount(filter) > MaxFilterBytes)
                return $"At most {MaxFilterBytes} bytes.";

            if (filter.Any(c => char.IsControl(c) && c is not '\n' and not '\r' and not '\t'))
                return "No control characters.";

            var text = OutsideQuotes(filter);

            if (text is null)
                return "A quoted string is not closed.";

            if (text.Contains('|'))
                return "A filter only: no pipe ('|') outside quotes. The server takes the statistic itself.";

            if (TimeFilterRegex().IsMatch(text))
                return "No _time filter: the server sets the window from the period and the window.";

            if (text.Contains('#'))
                return "No comment: '#' outside quotes starts one. Quote a value that holds '#'.";

            return CheckParentheses(text);
        }

        /// <summary>
        /// The text outside quoted strings, as VictoriaLogs reads them (see <see cref="CheckFilter"/>): each quoted string
        /// reads as one space. <paramref name="index"/>, when given, gets the position in the text of each character of the
        /// answer. Null when a quoted string is not closed.
        /// </summary>
        internal static string OutsideQuotes(string text, List<int> index = null)
        {
            var outside = new StringBuilder(text.Length);
            char quote = '\0';

            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];

                if (quote == '\0')
                {
                    if (c is '"' or '\'' or '`')
                    {
                        quote = c;
                        outside.Append(' ');
                    }
                    else
                        outside.Append(c);

                    index?.Add(i);
                    continue;
                }

                if (c == '\\' && quote != '`')
                    i++;
                else if (c == quote)
                    quote = '\0';
            }

            return quote == '\0' ? outside.ToString() : null;
        }

        // The parentheses outside quotes: never more closed than opened, all closed at the end. The bounds of a range filter
        // (range[1, 5), range(1, 5]) are one unit: they may pair a bracket with a parenthesis.
        internal static string CheckParentheses(string text)
        {
            var depth = 0;

            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];

                if (c is '(' or '[' && IsRangeBounds(text, i))
                {
                    var end = text.IndexOfAny([')', ']'], i + 1);

                    if (end < 0)
                        return "A range filter is not closed.";

                    i = end;
                    continue;
                }

                if (c == '(')
                    depth++;
                else if (c == ')' && --depth < 0)
                    return "A ')' outside quotes closes more than was opened: the filter must stay inside its own parentheses.";
            }

            return depth == 0 ? null : "A '(' outside quotes is not closed.";
        }

        // "range" as a word right before the bracket.
        private static bool IsRangeBounds(string text, int bracket)
        {
            const string range = "range";
            var start = bracket - range.Length;

            return start >= 0 && string.Compare(text, start, range, 0, range.Length, StringComparison.OrdinalIgnoreCase) == 0 &&
                   (start == 0 || !(char.IsLetterOrDigit(text[start - 1]) || text[start - 1] is '_' or '.' or '-'));
        }
    }
}
