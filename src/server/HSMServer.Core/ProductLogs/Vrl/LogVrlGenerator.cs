using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HSMServer.Core.ProductLogs.Vrl
{
    /// <summary>The names the generated transforms read and write. The defaults suit Vector's legacy log namespace.</summary>
    public sealed record LogVrlOptions
    {
        public const string DefaultMessageField = "message";
        public const string DefaultTimeField = "timestamp";
        public const string DefaultFailureField = "hsm_rule_failed";


        // The field of the raw line: masked by the masking rules, parsed by default, never written by a rule.
        public string MessageField { get; init; } = DefaultMessageField;

        // The field a Timestamp step writes the parsed time to.
        public string TimeField { get; init; } = DefaultTimeField;

        // The field a line gets (the rule's id) when a step of a rule failed on it: the line is kept as text, and counted.
        public string FailureField { get; init; } = DefaultFailureField;

        public string IdPrefix { get; init; } = "hsm_logs_";

        // The storage class of a line no class route of its type picked and whose type names no default class (the store's
        // default class). Null: such a line leaves the class router by its unmatched output.
        public string DefaultClass { get; init; }
    }


    /// <summary>One Vector component: its id and its definition, as the JSON of a Vector configuration file holds it.</summary>
    public sealed record VectorComponent(string Id, JsonObject Definition);


    /// <summary>
    /// The components of one stage and the id of the last one, which the next stage takes as its input.
    /// </summary>
    public sealed record VrlStage(IReadOnlyList<VectorComponent> Components, string OutputId);


    /// <summary>Everything the transforms are generated from: the masking rules of all types and every product type.</summary>
    public sealed record LogRuleSet(IReadOnlyList<LogMaskingRule> GlobalMasking, IReadOnlyList<LogProductType> Types);


    /// <summary>
    /// Turns the structured rules of product logs into the transforms of the host's Vector configuration (#2037): Vector on
    /// each host reads the logs, masks, parses, picks the storage class and sends straight to the store; HSM is not in the
    /// data path, it only writes the configuration the agent delivers. A pure function: the input is passed in, each stage
    /// names its output, and nothing here assumes the ids of the sources or sinks around it.
    ///
    /// The host configuration runs: the source of a log (step 5, #2040), which stamps the fields that say whose line it
    /// is (<see cref="ProductLogsValidator.StampedFields"/>); then the stages here, each taking the previous one's output:
    /// masking (snapshot of the stamped fields, then the masking rules of all types and of the line's type), parsing (the
    /// parsing rules of the line's type, then the stamped fields set again from the snapshot), class routes (the storage
    /// class into the metadata <c>%hsm_class</c>), and the class router, whose output per class feeds that class's sink.
    ///
    /// Masking comes first and nothing but the masking stage may take the source as its input: no buffer and no sink
    /// sees a line before it is masked. The masking stage drops a line it fails on (it cannot fail on a string message;
    /// a message that is not a string is masked as its JSON text) rather than pass it on unmasked.
    ///
    /// The three guards that keep a rule from setting the fields that say whose line it is:
    /// 1. the validator refuses a step that writes one of them, a regex group named after one included;
    /// 2. the dynamic parsers (json, logfmt, key-value) drop those keys before their fields join the line;
    /// 3. the last component of the parsing stage sets them again from the snapshot the first stage took.
    /// Every value an administrator wrote reaches the program as an escaped string literal or a regex literal, never as
    /// code; rules cannot write metadata at all, which is where the snapshot and the class live.
    /// </summary>
    public static class LogVrlGenerator
    {
        public const string StampMetadata = "%hsm_stamp";
        public const string ClassMetadata = "%hsm_class";


        public static VrlStage Masking(LogRuleSet rules, string inputId, LogVrlOptions options = null)
        {
            options ??= new();

            var vrl = new StringBuilder();

            // The snapshot: the stamped fields as the line arrived with them.
            vrl.Append(StampMetadata).Append(" = {");
            vrl.Append(string.Join(", ", ProductLogsValidator.StampedFields.Order(StringComparer.Ordinal).Select(f => $"{Str(f)}: {Path(f)}")));
            vrl.AppendLine("}");

            var message = Path(options.MessageField);

            vrl.AppendLine($"if exists({message}) {{");
            vrl.AppendLine($"  msg = if is_string({message}) {{ string!({message}) }} else {{ encode_json({message}) }}");

            foreach (var rule in rules.GlobalMasking ?? [])
                AppendMasking(vrl, rule, "  ");

            AppendTypeDispatch(vrl, rules.Types.Where(t => t.MaskingRules.Count > 0), "  ", (type, indent) =>
            {
                foreach (var rule in type.MaskingRules)
                    AppendMasking(vrl, rule, indent);
            });

            vrl.AppendLine($"  {message} = msg");
            vrl.AppendLine("}");

            var id = options.IdPrefix + "mask";

            // A line the masking failed on is dropped, never passed on as it came: an unmasked credential does not leave the host.
            return new VrlStage([Remap(id, inputId, vrl.ToString(), dropOnAbort: true, dropOnError: true)], id);
        }

        public static VrlStage Parsing(LogRuleSet rules, string inputId, LogVrlOptions options = null)
        {
            options ??= new();

            var vrl = new StringBuilder();

            vrl.AppendLine($"hsm_app = string({Path("application")}) ?? \"\"");
            vrl.AppendLine($"hsm_log = string({Path("log")}) ?? \"\"");

            AppendTypeDispatch(vrl, rules.Types.Where(t => t.ParsingRules.Count > 0), "", (type, indent) =>
            {
                foreach (var rule in type.ParsingRules)
                {
                    vrl.AppendLine($"{indent}if {GlobMatch("hsm_app", rule.Application)} && {GlobMatch("hsm_log", rule.Log)} {{");

                    foreach (var step in rule.Steps)
                        AppendStep(vrl, step, rule.Id ?? "", indent + "  ", options);

                    vrl.AppendLine($"{indent}}}");
                }
            });

            var parseId = options.IdPrefix + "parse";

            // The stamped fields once more, from the snapshot: whatever the steps above did, they leave the transform as
            // they came in.
            var restamp = new StringBuilder();

            foreach (var field in ProductLogsValidator.StampedFields.Order(StringComparer.Ordinal))
                restamp.AppendLine($"if {StampMetadata}.{field} != null {{ {Path(field)} = {StampMetadata}.{field} }} else {{ del({Path(field)}) }}");

            var restampId = options.IdPrefix + "restamp";

            return new VrlStage(
            [
                Remap(parseId, inputId, vrl.ToString(), dropOnAbort: true),
                Remap(restampId, parseId, restamp.ToString(), dropOnAbort: false),
            ], restampId);
        }

        public static VrlStage ClassRoutes(LogRuleSet rules, string inputId, LogVrlOptions options = null)
        {
            options ??= new();

            var vrl = new StringBuilder();

            vrl.AppendLine($"hsm_app = string({Path("application")}) ?? \"\"");
            vrl.AppendLine($"hsm_log = string({Path("log")}) ?? \"\"");

            AppendTypeDispatch(vrl, rules.Types.Where(t => t.ClassRoutes.Count > 0 || t.DefaultClass is not null), "", (type, indent) =>
            {
                var first = true;

                foreach (var route in type.ClassRoutes)
                {
                    vrl.Append(first ? indent : " else ");
                    vrl.Append($"if {GlobMatch("hsm_app", route.Application)} && {GlobMatch("hsm_log", route.Log)} {{ {ClassMetadata} = {Str(route.Class)} }}");
                    first = false;
                }

                if (type.DefaultClass is not null)
                    vrl.Append(first ? $"{indent}{ClassMetadata} = {Str(type.DefaultClass)}" : $" else {{ {ClassMetadata} = {Str(type.DefaultClass)} }}");

                vrl.AppendLine();
            });

            if (options.DefaultClass is not null)
                vrl.AppendLine($"if {ClassMetadata} == null {{ {ClassMetadata} = {Str(options.DefaultClass)} }}");

            var id = options.IdPrefix + "route";

            return new VrlStage([Remap(id, inputId, vrl.ToString(), dropOnAbort: false)], id);
        }

        /// <summary>
        /// A Vector <c>route</c> transform with one output per storage class: the sink of a class takes
        /// <c>{OutputId}.{class}</c> as its input (<see cref="ClassOutput"/>), and a line of no listed class leaves by
        /// <c>{OutputId}._unmatched</c>. The classes are those of the store; the stage's output is the router itself.
        /// </summary>
        public static VrlStage ClassRouter(IEnumerable<string> classes, string inputId, LogVrlOptions options = null)
        {
            options ??= new();

            var routes = new JsonObject();

            foreach (var storageClass in classes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                if (!ProductLogsValidator.ClassNameRegex().IsMatch(storageClass))
                    throw new ArgumentException($"Not a storage class name: '{storageClass}'", nameof(classes));

                routes[storageClass] = ClassCondition(storageClass);
            }

            var id = options.IdPrefix + "class";

            return new VrlStage([new VectorComponent(id, new JsonObject
            {
                ["type"] = "route",
                ["inputs"] = new JsonArray(inputId),
                ["route"] = routes,
            })], id);
        }

        /// <summary>The VRL condition that holds for a line of the storage class.</summary>
        public static string ClassCondition(string storageClass) => $"{ClassMetadata} == {Str(storageClass)}";

        /// <summary>The output of the class router a sink of the storage class takes as its input.</summary>
        public static string ClassOutput(VrlStage router, string storageClass) => $"{router.OutputId}.{storageClass}";

        /// <summary>The three rule stages chained from the input, in their order (the class router is not part of it).</summary>
        public static VrlStage All(LogRuleSet rules, string inputId, LogVrlOptions options = null)
        {
            var masking = Masking(rules, inputId, options);
            var parsing = Parsing(rules, masking.OutputId, options);
            var routes = ClassRoutes(rules, parsing.OutputId, options);

            return new VrlStage([.. masking.Components, .. parsing.Components, .. routes.Components], routes.OutputId);
        }

        /// <summary>The revision of a generation: a hash of its components, the same for the same rules.</summary>
        public static string Revision(VrlStage stage)
        {
            var json = new JsonObject();

            foreach (var component in stage.Components)
                json[component.Id] = component.Definition.DeepClone();

            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json.ToJsonString()))).ToLowerInvariant()[..16];
        }

        /// <summary>The components as the "transforms" table of a Vector configuration file.</summary>
        public static JsonObject ToTransforms(VrlStage stage)
        {
            var transforms = new JsonObject();

            foreach (var component in stage.Components)
                transforms[component.Id] = component.Definition.DeepClone();

            return transforms;
        }


        private static void AppendTypeDispatch(StringBuilder vrl, IEnumerable<LogProductType> types, string indent,
            Action<LogProductType, string> body)
        {
            var list = types.OrderBy(t => t.Name, StringComparer.Ordinal).ToList();

            if (list.Count == 0)
                return;

            vrl.AppendLine($"{indent}hsm_type = {StampMetadata}.product_type");

            for (var i = 0; i < list.Count; i++)
            {
                vrl.AppendLine($"{indent}{(i == 0 ? "if" : "} else if")} hsm_type == {Str(list[i].Name)} {{");
                body(list[i], indent + "  ");
            }

            vrl.AppendLine($"{indent}}}");
        }

        private static void AppendMasking(StringBuilder vrl, LogMaskingRule rule, string indent)
        {
            var (pattern, replacement) = rule.Kind switch
            {
                LogMaskingKind.FixTags => ($@"(^|[\x01|])({string.Join("|", rule.Tags)})=[^\x01|]*", "${1}${2}=***"),
                LogMaskingKind.JsonKeys => ($@"(""(?i:{string.Join("|", rule.Keys.Select(EscapeRegexLiteral))})""\s*:\s*"")(?:[^""\\]|\\.)*("")", "${1}***${2}"),
                LogMaskingKind.Regex => (rule.Pattern, rule.Replacement),
                _ => throw new ArgumentOutOfRangeException(nameof(rule), $"Unknown masking kind {rule.Kind}"),
            };

            vrl.AppendLine($"{indent}msg = replace(msg, {Regex(pattern)}, {Str(replacement)})");
        }

        private static void AppendStep(StringBuilder vrl, LogRuleStep step, string ruleId, string indent, LogVrlOptions options)
        {
            var fail = $"{Path(options.FailureField)} = {Str(ruleId)}";

            switch (step.Kind)
            {
                case LogRuleStepKind.Parse:
                    var source = $"string({Path(step.Source ?? options.MessageField)}) ?? \"\"";

                    if (step.Parser == LogParser.Regex)
                    {
                        vrl.AppendLine($"{indent}hsm_p, hsm_err = parse_regex({source}, {Regex(step.Pattern)})");
                        vrl.AppendLine($"{indent}if hsm_err == null {{");

                        foreach (var group in RegexGroups(step.Pattern))
                            vrl.AppendLine($"{indent}  if hsm_p.{group} != null {{ {Path(group)} = hsm_p.{group} }}");

                        vrl.AppendLine($"{indent}}} else {{ {fail} }}");
                    }
                    else
                    {
                        var parse = step.Parser switch
                        {
                            LogParser.Json => $"parse_json({source})",
                            LogParser.Logfmt => $"parse_logfmt({source})",
                            LogParser.KeyValue => $"parse_key_value({source})",
                            _ => throw new ArgumentOutOfRangeException(nameof(step), $"Unknown parser {step.Parser}"),
                        };

                        var reserved = string.Join(", ", ProductLogsValidator.ReservedFields
                            .Concat([options.MessageField, options.TimeField, options.FailureField])
                            .Distinct().Order(StringComparer.Ordinal).Select(Str));

                        vrl.AppendLine($"{indent}hsm_p, hsm_err = {parse}");
                        vrl.AppendLine($"{indent}if hsm_err == null && is_object(hsm_p) {{");
                        vrl.AppendLine($"{indent}  hsm_o = object(hsm_p) ?? {{}}");
                        vrl.AppendLine($"{indent}  hsm_o = filter(hsm_o) -> |hsm_k, _hsm_v| {{ !includes([{reserved}], hsm_k) }}");
                        vrl.AppendLine($"{indent}  . = merge(., hsm_o)");
                        vrl.AppendLine($"{indent}}} else {{ {fail} }}");
                    }
                    break;

                case LogRuleStepKind.Set:
                    if (step.Table is not null)
                    {
                        var table = string.Join(", ", step.Table.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{Str(p.Key)}: {Str(p.Value)}"));

                        vrl.AppendLine($"{indent}hsm_t = {{{table}}}");
                        vrl.AppendLine($"{indent}hsm_v = get(hsm_t, [string({Path(step.Source)}) ?? \"\"]) ?? null");
                        vrl.AppendLine(step.Value is null
                            ? $"{indent}if hsm_v != null {{ {Path(step.Field)} = hsm_v }}"
                            : $"{indent}if hsm_v != null {{ {Path(step.Field)} = hsm_v }} else {{ {Path(step.Field)} = {Str(step.Value)} }}");
                    }
                    else if (step.Value is not null)
                        vrl.AppendLine($"{indent}{Path(step.Field)} = {Str(step.Value)}");
                    else
                        vrl.AppendLine($"{indent}if exists({Path(step.Source)}) {{ {Path(step.Field)} = {Path(step.Source)} }}");
                    break;

                case LogRuleStepKind.Rename:
                    vrl.AppendLine($"{indent}if exists({Path(step.Source)}) {{ {Path(step.Field)} = del({Path(step.Source)}) }}");
                    break;

                case LogRuleStepKind.Convert:
                    var field = Path(step.Field);

                    switch (step.To)
                    {
                        case "upper":
                        case "lower":
                            vrl.AppendLine($"{indent}if is_string({field}) {{ {field} = {(step.To == "upper" ? "upcase" : "downcase")}(string!({field})) }}");
                            break;

                        default:
                            var function = step.To switch { "integer" => "to_int", "float" => "to_float", _ => "to_bool" };

                            vrl.AppendLine($"{indent}if exists({field}) {{");
                            vrl.AppendLine($"{indent}  hsm_c, hsm_err = {function}({field})");
                            vrl.AppendLine($"{indent}  if hsm_err == null {{ {field} = hsm_c }} else {{ {fail} }}");
                            vrl.AppendLine($"{indent}}}");
                            break;
                    }
                    break;

                case LogRuleStepKind.Timestamp:
                    vrl.AppendLine($"{indent}if exists({Path(step.Source)}) {{");
                    vrl.AppendLine($"{indent}  hsm_ts, hsm_err = parse_timestamp(string({Path(step.Source)}) ?? \"\", {Str(step.Format)})");
                    vrl.AppendLine($"{indent}  if hsm_err == null {{ {Path(options.TimeField)} = hsm_ts }} else {{ {fail} }}");
                    vrl.AppendLine($"{indent}}}");
                    break;

                case LogRuleStepKind.Drop:
                    vrl.AppendLine($"{indent}if includes([{string.Join(", ", step.Values.Select(Str))}], {Path(step.Field)}) {{ abort }}");
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(step), $"Unknown step kind {step.Kind}");
            }
        }

        private static VectorComponent Remap(string id, string inputId, string source, bool dropOnAbort, bool dropOnError = false) =>
            new(id, new JsonObject
            {
                ["type"] = "remap",
                ["inputs"] = new JsonArray(inputId),
                // The same text on every platform, so a revision does not depend on where the server runs.
                ["source"] = source.Replace("\r\n", "\n"),
                ["drop_on_abort"] = dropOnAbort,
                ["drop_on_error"] = dropOnError,
            });

        // A field of the line: validated names only (letters, digits, '_'), so the path is the name itself.
        private static string Path(string field)
        {
            if (!ProductLogsValidator.FieldNameRegex().IsMatch(field))
                throw new ArgumentException($"Not a field name: '{field}'", nameof(field));

            return "." + field;
        }

        internal static IReadOnlyList<string> RegexGroups(string pattern)
        {
            var groups = new List<string>();

            foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(pattern, @"\(\?P?<([A-Za-z_][A-Za-z0-9_]*)>"))
                if (!groups.Contains(match.Groups[1].Value))
                    groups.Add(match.Groups[1].Value);

            return groups;
        }

        private static string GlobMatch(string variable, string glob)
        {
            if (glob == "*")
                return "true";

            var regex = new StringBuilder("^");

            foreach (var c in glob)
                regex.Append(c switch
                {
                    '*' => ".*",
                    '?' => ".",
                    '.' => "\\.",
                    '-' => "\\-",
                    _ => c.ToString(),
                });

            regex.Append('$');

            return $"match({variable}, {Regex(regex.ToString())})";
        }

        private static string EscapeRegexLiteral(string text) =>
            string.Concat(text.Select(c => char.IsAsciiLetterOrDigit(c) || c == '_' ? c.ToString() : "\\" + c));

        /// <summary>
        /// A VRL string literal holding exactly the text: a double-quoted VRL string is a template, so besides the
        /// backslash and the quote the opening brace is escaped too (otherwise <c>{{ .field }}</c> would read a field).
        /// </summary>
        internal static string Str(string text)
        {
            var literal = new StringBuilder("\"");

            foreach (var c in text)
                literal.Append(c switch
                {
                    '\\' => "\\\\",
                    '"' => "\\\"",
                    '{' => "\\{",
                    '\n' => "\\n",
                    '\r' => "\\r",
                    '\t' => "\\t",
                    _ when char.IsControl(c) => throw new ArgumentException("Control characters are refused before generation.", nameof(text)),
                    _ => c.ToString(),
                });

            return literal.Append('"').ToString();
        }

        /// <summary>
        /// A VRL regex literal: the pattern as written, with a single quote escaped (in the pattern <c>\'</c> matches a
        /// quote, so the meaning does not change). A backslash before the quote is part of an escape pair the lexer skips.
        /// </summary>
        internal static string Regex(string pattern)
        {
            if (pattern.Any(char.IsControl))
                throw new ArgumentException("Control characters are refused before generation.", nameof(pattern));

            var literal = new StringBuilder("r'");

            for (var i = 0; i < pattern.Length; i++)
            {
                var c = pattern[i];

                if (c == '\\' && i + 1 < pattern.Length)
                {
                    literal.Append(c).Append(pattern[++i]);
                    continue;
                }

                if (c == '\\')
                    literal.Append("\\\\");
                else if (c == '\'')
                    literal.Append("\\'");
                else
                    literal.Append(c);
            }

            return literal.Append('\'').ToString();
        }


        internal static string ToJson(VrlStage stage) =>
            ToTransforms(stage).ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}
