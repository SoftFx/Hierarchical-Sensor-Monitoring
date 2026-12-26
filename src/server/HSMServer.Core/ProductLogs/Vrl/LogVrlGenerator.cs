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
        public const string DefaultMaskingFailedField = "hsm_masking_failed";
        public const string DefaultMaskingFailedMessage = "[masking failed]";


        // The field of the raw line: masked by the masking rules, parsed by default, never written by a rule.
        public string MessageField { get; init; } = DefaultMessageField;

        // The field (true) and the message text a line gets when its masking failed: the raw text is replaced, never
        // passed on, and the line is still stored, so the failure is counted and seen.
        public string MaskingFailedField { get; init; } = DefaultMaskingFailedField;

        public string MaskingFailedMessage { get; init; } = DefaultMaskingFailedMessage;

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
    /// The components of one stage and the outputs the next stage takes as its inputs.
    /// </summary>
    public sealed record VrlStage(IReadOnlyList<VectorComponent> Components, IReadOnlyList<string> Outputs)
    {
        public VrlStage(IReadOnlyList<VectorComponent> components, string outputId) : this(components, [outputId]) { }


        /// <summary>The output of a stage that has one (every stage but masking, which has two).</summary>
        public string OutputId => Outputs.Count == 1 ? Outputs[0] : throw new InvalidOperationException("The stage has several outputs: take Outputs.");
    }


    /// <summary>Everything the transforms are generated from: the masking rules of all types and every product type.</summary>
    public sealed record LogRuleSet(IReadOnlyList<LogMaskingRule> GlobalMasking, IReadOnlyList<LogProductType> Types);


    /// <summary>
    /// Turns the structured rules of product logs into the transforms of the host's Vector configuration (#2037): Vector on
    /// each host reads the logs, masks, parses, picks the storage class and sends straight to the store; HSM is not in the
    /// data path, it only writes the configuration the agent delivers. A pure function: the input is passed in, each stage
    /// names its output, and nothing here assumes the ids of the sources or sinks around it.
    ///
    /// The host configuration (composed in step 3) runs: the source of a log, which stamps the fields that say whose line it
    /// is (<see cref="ProductLogsValidator.StampedFields"/>); then the stages here, each taking the previous one's output:
    /// masking (snapshot of the stamped fields, then the masking rules of all types and of the line's type), parsing (the
    /// parsing rules of the line's type, then the stamped fields set again from the snapshot), class routes (the storage
    /// class into the metadata <c>%hsm_class</c>), and the class router, whose output per class feeds that class's sink.
    ///
    /// Masking comes first and nothing but the masking stage may take the source as its input: no buffer and no sink
    /// sees a line before it is masked. A line the masking fails on (a message that is not a string is masked as its JSON
    /// text; a JSON-key rule refuses a line whose masked key holds a value nested deeper than its patterns read) leaves the masking remap by its <c>dropped</c> output into a second
    /// component, which replaces the message with a fixed marker and sets the marker field: the raw text never goes on,
    /// and the line is not silently lost either: it is stored, so the failure is counted and seen. Parsing skips it.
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

        // The module and kind of a line, as a glob of a rule reads them (an absent one is empty).
        private const string AppExpression = "(string(.module) ?? \"\")";
        private const string LogExpression = "(string(.kind) ?? \"\")";


        public static VrlStage Masking(LogRuleSet rules, string inputId, LogVrlOptions options = null) =>
            Masking(rules, [inputId], options);

        public static VrlStage Masking(LogRuleSet rules, IReadOnlyList<string> inputIds, LogVrlOptions options = null)
        {
            options ??= new();

            var vrl = new StringBuilder();

            // The snapshot: the stamped fields as the line arrived with them.
            AppendStampSnapshot(vrl);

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
            var failedId = options.IdPrefix + "mask_failed";

            // A line the masking failed on is never passed on as it came: the remap reroutes it, as it arrived, to its
            // "dropped" output, and the component after it replaces the message before anything else sees the line.
            var mask = Remap(id, inputIds, vrl.ToString(), dropOnAbort: true, dropOnError: true);
            mask.Definition["reroute_dropped"] = true;

            var failed = new StringBuilder();

            AppendStampSnapshot(failed);
            failed.AppendLine($"{message} = {Str(options.MaskingFailedMessage)}");
            failed.AppendLine($"{Path(options.MaskingFailedField)} = true");

            return new VrlStage([mask, Remap(failedId, [id + ".dropped"], failed.ToString(), dropOnAbort: false)], [id, failedId]);
        }

        public static VrlStage Parsing(LogRuleSet rules, string inputId, LogVrlOptions options = null) =>
            Parsing(rules, [inputId], options);

        public static VrlStage Parsing(LogRuleSet rules, IReadOnlyList<string> inputIds, LogVrlOptions options = null)
        {
            options ??= new();

            var vrl = new StringBuilder();


            var typed = rules.Types.Where(t => t.ParsingRules.Count > 0).ToList();

            // A line whose masking failed carries a marker, not its text: there is nothing to parse.
            if (typed.Count > 0)
                vrl.AppendLine($"if {Path(options.MaskingFailedField)} != true {{");

            AppendTypeDispatch(vrl, typed, "  ", (type, indent) =>
            {
                // The JSON keys the masking of all types and of this type name: a field a parser produces under one of
                // them is masked too, whatever its value.
                var keys = (rules.GlobalMasking ?? []).Concat(type.MaskingRules)
                    .Where(r => r.Kind == LogMaskingKind.JsonKeys).SelectMany(r => r.Keys)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

                foreach (var rule in type.ParsingRules)
                {
                    vrl.AppendLine($"{indent}if {GlobMatch(AppExpression, rule.Module)} && {GlobMatch(LogExpression, rule.Kind)} {{");

                    // A rule reads the message, the stamped fields and what its own steps produced (kept in hsm_r),
                    // never another field of the source: a dynamic parser may produce any name, so a name it did not
                    // produce reads as null instead of the source's field.
                    var scope = new RuleScope(rule.Steps.SelectMany(ProductLogsValidator.ReadsOf).Any(r => !IsLineField(r.Field, options)), options);

                    if (scope.Tracks)
                        vrl.AppendLine($"{indent}  hsm_r = {{}}");

                    foreach (var step in rule.Steps)
                        AppendStep(vrl, step, rule.Id ?? "", keys, scope, indent + "  ", options);

                    vrl.AppendLine($"{indent}}}");
                }
            });

            if (typed.Count > 0)
                vrl.AppendLine("}");

            var parseId = options.IdPrefix + "parse";

            // The stamped fields once more, from the snapshot: whatever the steps above did, they leave the transform as
            // they came in.
            var restamp = new StringBuilder();

            foreach (var field in ProductLogsValidator.StampedFields.Order(StringComparer.Ordinal))
                restamp.AppendLine($"if {StampMetadata}.{field} != null {{ {Path(field)} = {StampMetadata}.{field} }} else {{ del({Path(field)}) }}");

            var restampId = options.IdPrefix + "restamp";

            return new VrlStage(
            [
                Remap(parseId, inputIds, vrl.ToString(), dropOnAbort: true),
                Remap(restampId, [parseId], restamp.ToString(), dropOnAbort: false),
            ], restampId);
        }

        /// <summary>
        /// The program of one kind's parsing on the module-folder path (#2118), placed in the file of the kind's source
        /// between its stamp and the shared pipeline, so that it compiles alone: a parsing Vector refuses refuses that one
        /// file (that kind), and nothing it does reaches another kind's lines. In order:
        /// 1. the masking of the product (<see cref="Masking"/>, the pipeline's own program with this file's ids): the
        ///    parsing never sees a line unmasked;
        /// 2. the parsing's VRL as the administrator wrote it, in a remap of its own; <c>abort</c> drops the line, a runtime
        ///    error passes it on as it came in (unparsed); a line whose masking failed skips it;
        /// 3. whose line it is, set again from values written here, which the VRL cannot reach: product, product type, the
        ///    host's name (as every source's stamp sets it), the module; <c>kind</c> keeps a text of 1 to
        ///    <see cref="MaxParsedKindChars"/> characters the VRL set (else the kind's name); the metadata
        ///    the pipeline keeps its snapshot and storage class in is cleared, so nothing the VRL wrote there survives.
        /// The pipeline then masks the line again (anything the VRL wrote into the message included) and runs the rest of
        /// its stages as for every line.
        /// </summary>
        /// <summary>How the host's name is stamped on a line: by every source's stamp and again after a parsing (#2118).</summary>
        public const string HostStamp = ".host = get_hostname() ?? (string(.host) ?? \"\")";

        /// <summary>
        /// The longest <c>kind</c> a parsing may set, in characters (#2118): the limit of a kind's name in the type's tree. A
        /// longer or empty one, or one that is not text, becomes the kind's name: <c>kind</c> is a stream field, so each
        /// value is a stream of its own.
        /// </summary>
        public const int MaxParsedKindChars = 64;

        public static VrlStage ModuleParsing(LogRuleSet rules, string inputId, string idPrefix, string productName, string productType, string module,
            string kind, string parsingVrl)
        {
            var masking = Masking(rules, [inputId], new LogVrlOptions { IdPrefix = idPrefix });

            var parseId = idPrefix + "parse";
            var outId = idPrefix + "out";

            var stamp = new StringBuilder();
            stamp.AppendLine($".product = {Str(productName)}");
            stamp.AppendLine(productType is null ? "del(.product_type)" : $".product_type = {Str(productType)}");
            stamp.AppendLine(HostStamp);
            stamp.AppendLine($".module = {Str(module)}");
            stamp.AppendLine("hsm_kind = string(.kind) ?? \"\"");
            stamp.AppendLine($"if hsm_kind == \"\" || strlen(hsm_kind) > {MaxParsedKindChars} {{ .kind = {Str(kind)} }} else {{ .kind = hsm_kind }}");
            stamp.AppendLine($"{StampMetadata} = null");
            stamp.AppendLine($"{ClassMetadata} = null");

            return new VrlStage(
            [
                .. masking.Components,
                Remap(parseId, [masking.Outputs[0]], parsingVrl.Replace("\r\n", "\n"), dropOnAbort: true),
                Remap(outId, [parseId, masking.Outputs[1]], stamp.ToString(), dropOnAbort: false),
            ], outId);
        }

        public static VrlStage ClassRoutes(LogRuleSet rules, string inputId, LogVrlOptions options = null) =>
            ClassRoutes(rules, [inputId], options);

        public static VrlStage ClassRoutes(LogRuleSet rules, IReadOnlyList<string> inputIds, LogVrlOptions options = null)
        {
            options ??= new();

            var vrl = new StringBuilder();


            AppendTypeDispatch(vrl, rules.Types.Where(t => t.ClassRoutes.Count > 0 || t.DefaultClass is not null), "", (type, indent) =>
            {
                var first = true;

                foreach (var route in type.ClassRoutes)
                {
                    vrl.Append(first ? indent : " else ");
                    vrl.Append($"if {GlobMatch(AppExpression, route.Module)} && {GlobMatch(LogExpression, route.Kind)} {{ {ClassMetadata} = {Str(route.Class)} }}");
                    first = false;
                }

                if (type.DefaultClass is not null)
                    vrl.Append(first ? $"{indent}{ClassMetadata} = {Str(type.DefaultClass)}" : $" else {{ {ClassMetadata} = {Str(type.DefaultClass)} }}");

                vrl.AppendLine();
            });

            if (options.DefaultClass is not null)
                vrl.AppendLine($"if {ClassMetadata} == null {{ {ClassMetadata} = {Str(options.DefaultClass)} }}");

            var id = options.IdPrefix + "route";

            return new VrlStage([Remap(id, inputIds, vrl.ToString(), dropOnAbort: false)], id);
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
            var parsing = Parsing(rules, masking.Outputs, options);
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
            if (rule.Kind == LogMaskingKind.JsonKeys)
            {
                var patterns = JsonKeyPatterns(rule.Keys);

                // A key spelled with \u escapes, or written in JSON inside a JSON string, is read as written: a JSON
                // message that has an escape is masked in its canonical form, with the JSON written in its strings
                // decoded and masked too, down to JsonStringDepth strings deep.
                vrl.AppendLine($"{indent}if contains(msg, {Str("\\u")}) || contains(msg, {Str("\\\"")}) {{");
                vrl.AppendLine($"{indent}  hsm_j, hsm_je = parse_json(msg)");
                vrl.AppendLine($"{indent}  if hsm_je == null && (is_object(hsm_j) || is_array(hsm_j)) {{");
                vrl.AppendLine($"{indent}    hsm_w = {{\"v\": hsm_j}}");
                AppendJsonStringDecoding(vrl, "hsm_w", 1, patterns.Plain, indent + "    ");
                vrl.AppendLine($"{indent}    msg = encode_json(hsm_w.v)");
                vrl.AppendLine($"{indent}  }}");
                vrl.AppendLine($"{indent}}}");

                AppendJsonKeyMasking(vrl, "msg", rule.Keys, indent);

                // What the patterns could not mask is not stored (fail closed): a value nested deeper than they read, or
                // a masked key at any escape depth (\u escapes decoded) whose value is not "***". The line goes to the
                // masking-failed marker.
                vrl.AppendLine($"{indent}if match(msg, {Regex(patterns.Residual)}) {{ abort }}");
                AppendUnmaskedCheck(vrl, "msg", patterns, indent);
                vrl.AppendLine($"{indent}if hsm_unmasked {{ abort }}");
                return;
            }

            var (pattern, replacement) = rule.Kind switch
            {
                // A tag starts the text, follows a separator, or starts a line of a multi-line record; its value ends at
                // the next separator or line end.
                LogMaskingKind.FixTags => ($@"(^|[\x01|\r\n])({string.Join("|", rule.Tags)})=[^\x01|\r\n]*", "${1}${2}=***"),
                LogMaskingKind.Regex => (rule.Pattern, rule.Replacement),
                _ => throw new ArgumentOutOfRangeException(nameof(rule), $"Unknown masking kind {rule.Kind}"),
            };

            vrl.AppendLine($"{indent}msg = replace(msg, {Regex(pattern)}, {Str(replacement)})");
        }

        /// <summary>How many strings deep JSON written inside JSON strings is decoded and masked.</summary>
        public const int JsonStringDepth = 3;

        // Every string of the JSON in holder.v that is itself JSON (an object or an array) becomes its canonical text
        // with the keys masked, the JSON in its own strings first, down to JsonStringDepth levels.
        private static void AppendJsonStringDecoding(StringBuilder vrl, string holder, int level, string plain, string indent)
        {
            var v = $"hsm_v{level}";
            var s = $"hsm_s{level}";
            var w = $"hsm_w{level}";
            var t = $"hsm_t{level}";

            vrl.AppendLine($"{indent}{holder} = map_values({holder}, recursive: true) -> |{v}| {{");
            vrl.AppendLine($"{indent}  if is_string({v}) {{");
            vrl.AppendLine($"{indent}    {s}, hsm_e{level} = parse_json(string!({v}))");
            vrl.AppendLine($"{indent}    if hsm_e{level} == null && (is_object({s}) || is_array({s})) {{");
            vrl.AppendLine($"{indent}      {w} = {{\"v\": {s}}}");

            if (level < JsonStringDepth)
                AppendJsonStringDecoding(vrl, w, level + 1, plain, indent + "      ");

            vrl.AppendLine($"{indent}      {t} = encode_json({w}.v)");
            vrl.AppendLine($"{indent}      replace({t}, {Regex(plain)}, {Str("${1}\"***\"")})");
            vrl.AppendLine($"{indent}    }} else {{ {v} }}");
            vrl.AppendLine($"{indent}  }} else {{ {v} }}");
            vrl.AppendLine($"{indent}}}");
        }

        // Sets hsm_unmasked: whether the text, with its \u escapes decoded, still has a masked key (at any escape depth)
        // whose value is not "***".
        private static void AppendUnmaskedCheck(StringBuilder vrl, string variable, (string Plain, string Escaped, string Residual, string Safe, string Key, string Hex) patterns, string indent)
        {
            vrl.AppendLine($"{indent}hsm_d = decode_percent(replace({variable}, {Regex(patterns.Hex)}, {Str("%$1")}))");
            vrl.AppendLine($"{indent}hsm_d = replace(hsm_d, {Regex(patterns.Safe)}, \"\")");
            vrl.AppendLine($"{indent}hsm_unmasked = match(hsm_d, {Regex(patterns.Key)})");
        }

        private static void AppendJsonKeyMasking(StringBuilder vrl, string variable, IEnumerable<string> keys, string indent)
        {
            var patterns = JsonKeyPatterns(keys);

            vrl.AppendLine($"{indent}{variable} = replace({variable}, {Regex(patterns.Plain)}, {Str("${1}\"***\"")})");
            vrl.AppendLine($"{indent}{variable} = replace({variable}, {Regex(patterns.Escaped)}, {Str("${1}\\\"***\\\"")})");
        }

        /// <summary>
        /// Every regular expression a JSON-key masking rule with these keys compiles on the host, one entry per place
        /// it is written (the JSON in strings is masked at each of <see cref="JsonStringDepth"/> levels).
        /// </summary>
        public static IReadOnlyList<string> JsonKeyMaskingPatterns(IEnumerable<string> keys)
        {
            var patterns = JsonKeyPatterns(keys);

            return [.. Enumerable.Repeat(patterns.Plain, 1 + JsonStringDepth), patterns.Escaped, patterns.Residual, patterns.Safe, patterns.Key, patterns.Hex];
        }

        /// <summary>
        /// Every regular expression a json, logfmt or key-value parse step compiles on the host to mask the fields it
        /// produces under these keys (the JSON keys of the masking rules of all types and of its own type).
        /// </summary>
        public static IReadOnlyList<string> JsonKeyParsePatterns(IEnumerable<string> keys)
        {
            var patterns = JsonKeyPatterns(keys);

            return [patterns.Plain, patterns.Escaped, patterns.Residual, patterns.Safe, patterns.Key, patterns.Hex];
        }

        /// <summary>
        /// The patterns that mask the value of a JSON key (any case) in JSON text: <c>Plain</c> for a key of the text
        /// itself, <c>Escaped</c> for a key of JSON written inside a JSON string (<c>\"apiKey\":\"x\"</c>). A value is a
        /// string, a number, <c>true</c>, <c>false</c>, <c>null</c>, or an array or object nested at most three deep; it
        /// becomes <c>"***"</c>. <c>Residual</c> finds a masked key still followed by an array or object: one nested
        /// deeper than the patterns read. <c>Key</c> finds a masked key at any escape depth, <c>Safe</c> one whose value
        /// is <c>"***"</c>, and <c>Hex</c> a <c>\u00XX</c> escape at any escape depth (decoded before the check).
        /// </summary>
        internal static (string Plain, string Escaped, string Residual, string Safe, string Key, string Hex) JsonKeyPatterns(IEnumerable<string> keys)
        {
            var names = "(?i:" + string.Join("|", keys.Select(EscapeRegexLiteral)) + ")";

            const string scalar = @"-?[0-9][0-9.eE+\-]*|true|false|null";
            const string nested = @"[\[{](?:[^\[\]{}]|[\[{](?:[^\[\]{}]|[\[{][^\[\]{}]*[\]}])*[\]}])*[\]}]";
            const string space = @"(?:\s|\\+[nrt])*";

            var plain = @"(""" + names + @"""\s*:\s*)(?:""(?:[^""\\]|\\.)*""|" + scalar + "|" + nested + ")";

            // Inside a JSON string a quote of the inner text is \" and a quote of an inner string \\\"; an inner
            // backslash is \\\\; other escapes are \\n (inner) or \n (outer).
            var escapedString = @"\\""(?:[^""\\]|\\\\\\\\|\\\\\\""|\\\\[^""\\]|\\[^""\\])*\\""";
            var escaped = @"(\\""" + names + @"\\""" + space + ":" + space + ")(?:" + escapedString + "|" + scalar + "|" + nested + ")";

            // A key at any escape depth: JSON in a string in a string... quotes its keys with ever more backslashes.
            var key = @"\\*""" + names + @"\\*""" + space + ":" + space;
            var residual = key + @"[\[{]";
            var safe = key + @"\\*""\*\*\*\\*""";

            // A \u escape of an ASCII character at any escape depth, as a percent escape.
            const string hex = @"\\+u00([0-9a-fA-F]{2})";

            return (plain, escaped, residual, safe, key, hex);
        }

        // The event's root wherever a function takes it. A source that declares no schema for its events (Vector's
        // windows_event_log) can leave `.` typed `any` downstream, and a call that needs an object is then fallible
        // (`merge(., x)`: E103; `flatten(.)` as an argument: E630). Where such a source joins file sources the type
        // Vector infers varies from run to run, so a set passes `vector validate` only some of the time. A source that
        // declares one (file) types it as an object, where a fallback such as `object(.) ?? {}` is refused (E651).
        // `object!(.)` is accepted in both, and an event's root is always an object, so it never aborts.
        internal const string EventRoot = "object!(.)";

        private static void AppendStep(StringBuilder vrl, LogRuleStep step, string ruleId, IReadOnlyList<string> maskedKeys, RuleScope scope,
            string indent, LogVrlOptions options)
        {
            var fail = $"{Path(options.FailureField)} = {Str(ruleId)}";

            switch (step.Kind)
            {
                case LogRuleStepKind.Parse:
                    var source = $"string({scope.Read(step.Source ?? options.MessageField)}) ?? \"\"";

                    if (step.Parser == LogParser.Regex)
                    {
                        vrl.AppendLine($"{indent}hsm_p, hsm_err = parse_regex({source}, {Regex(step.Pattern)})");
                        vrl.AppendLine($"{indent}if hsm_err == null {{");

                        foreach (var group in RegexGroups(step.Pattern))
                            vrl.AppendLine($"{indent}  if hsm_p.{group} != null {{ {scope.Assign(group, $"hsm_p.{group}")} }}");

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

                        // Compared as the validator compares them: a key in another case or with spaces around is dropped too.
                        var reserved = string.Join(", ", ProductLogsValidator.ReservedFields
                            .Concat([options.MessageField, options.TimeField, options.FailureField, options.MaskingFailedField])
                            .Select(ProductLogsValidator.ReservedForm).Distinct().Order(StringComparer.Ordinal).Select(Str));

                        vrl.AppendLine($"{indent}hsm_p, hsm_err = {parse}");
                        vrl.AppendLine($"{indent}if hsm_err == null && is_object(hsm_p) {{");
                        // parse_json answers any type, so the object is taken with a fallback; logfmt and key-value
                        // answer an object, and Vector refuses a fallback that cannot happen (E651).
                        vrl.AppendLine(step.Parser == LogParser.Json ? $"{indent}  hsm_o = object(hsm_p) ?? {{}}" : $"{indent}  hsm_o = hsm_p");
                        vrl.AppendLine($"{indent}  hsm_o = filter(hsm_o) -> |hsm_k, _hsm_v| {{ !includes([{reserved}], downcase(strip_whitespace(hsm_k))) }}");

                        if (maskedKeys.Count > 0)
                        {
                            // The parsed fields are masked by key name too, at any depth and of any value: the masking
                            // stage saw the text, where a key can hide (an escape, JSON inside a string, a logfmt pair).
                            // Fields the patterns cannot mask are not merged: the rule fails on the line.
                            vrl.AppendLine($"{indent}  hsm_mt = encode_json(hsm_o)");
                            AppendJsonKeyMasking(vrl, "hsm_mt", maskedKeys, indent + "  ");
                            AppendUnmaskedCheck(vrl, "hsm_mt", JsonKeyPatterns(maskedKeys), indent + "  ");
                            vrl.AppendLine($"{indent}  hsm_m, hsm_me = parse_json(hsm_mt)");
                            vrl.AppendLine($"{indent}  if hsm_me == null && is_object(hsm_m) && !hsm_unmasked && !match(hsm_mt, {Regex(JsonKeyPatterns(maskedKeys).Residual)}) {{");
                            vrl.AppendLine($"{indent}    hsm_x = object(hsm_m) ?? {{}}");
                            vrl.AppendLine($"{indent}    . = merge({EventRoot}, hsm_x)");

                            if (scope.Tracks)
                                vrl.AppendLine($"{indent}    hsm_r = merge(hsm_r, hsm_x)");

                            vrl.AppendLine($"{indent}  }} else {{ {fail} }}");
                        }
                        else
                        {
                            vrl.AppendLine($"{indent}  . = merge({EventRoot}, hsm_o)");

                            if (scope.Tracks)
                                vrl.AppendLine($"{indent}  hsm_r = merge(hsm_r, hsm_o)");
                        }

                        vrl.AppendLine($"{indent}}} else {{ {fail} }}");
                    }
                    break;

                case LogRuleStepKind.Set:
                    if (step.Table is not null)
                    {
                        var table = string.Join(", ", step.Table.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{Str(p.Key)}: {Str(p.Value)}"));

                        vrl.AppendLine($"{indent}hsm_t = {{{table}}}");
                        vrl.AppendLine($"{indent}hsm_v = get(hsm_t, [string({scope.Read(step.Source)}) ?? \"\"]) ?? null");
                        vrl.AppendLine(step.Value is null
                            ? $"{indent}if hsm_v != null {{ {scope.Assign(step.Field, "hsm_v")} }}"
                            : $"{indent}if hsm_v != null {{ {scope.Assign(step.Field, "hsm_v")} }} else {{ {scope.Assign(step.Field, Str(step.Value))} }}");
                    }
                    else if (step.Value is not null)
                        vrl.AppendLine($"{indent}{scope.Assign(step.Field, Str(step.Value))}");
                    else
                        vrl.AppendLine($"{indent}if {scope.Exists(step.Source)} {{ {scope.Assign(step.Field, scope.Read(step.Source))} }}");
                    break;

                case LogRuleStepKind.Rename:
                    vrl.AppendLine($"{indent}if {scope.Exists(step.Source)} {{");
                    vrl.AppendLine($"{indent}  {scope.Assign(step.Field, scope.Read(step.Source))}");
                    vrl.AppendLine($"{indent}  del({Path(step.Source)})");

                    if (scope.Tracks)
                        vrl.AppendLine($"{indent}  hsm_r = filter(hsm_r) -> |hsm_k, _hsm_v| {{ hsm_k != {Str(step.Source)} }}");

                    vrl.AppendLine($"{indent}}}");
                    break;

                case LogRuleStepKind.Convert:
                    var field = scope.Read(step.Field);

                    switch (step.To)
                    {
                        case "upper":
                        case "lower":
                            vrl.AppendLine($"{indent}if is_string({field}) {{ {scope.Assign(step.Field, $"{(step.To == "upper" ? "upcase" : "downcase")}(string!({field}))")} }}");
                            break;

                        default:
                            var function = step.To switch { "integer" => "to_int", "float" => "to_float", _ => "to_bool" };

                            vrl.AppendLine($"{indent}if {scope.Exists(step.Field)} {{");
                            vrl.AppendLine($"{indent}  hsm_c, hsm_err = {function}({field})");
                            vrl.AppendLine($"{indent}  if hsm_err == null {{ {scope.Assign(step.Field, "hsm_c")} }} else {{ {fail} }}");
                            vrl.AppendLine($"{indent}}}");
                            break;
                    }
                    break;

                case LogRuleStepKind.Timestamp:
                    vrl.AppendLine($"{indent}if {scope.Exists(step.Source)} {{");
                    vrl.AppendLine($"{indent}  hsm_ts, hsm_err = parse_timestamp(string({scope.Read(step.Source)}) ?? \"\", {Str(step.Format)})");
                    vrl.AppendLine($"{indent}  if hsm_err == null {{ {Path(options.TimeField)} = hsm_ts }} else {{ {fail} }}");
                    vrl.AppendLine($"{indent}}}");
                    break;

                case LogRuleStepKind.Drop:
                    vrl.AppendLine($"{indent}if includes([{string.Join(", ", step.Values.Select(Str))}], {scope.Read(step.Field)}) {{ abort }}");
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(step), $"Unknown step kind {step.Kind}");
            }
        }

        private static bool IsLineField(string field, LogVrlOptions options) =>
            field == options.MessageField || ProductLogsValidator.StampedFields.Contains(field);

        /// <summary>
        /// How the steps of one rule read and write fields. A rule reads the message and the stamped fields from the line;
        /// any other field it reads comes from what its own steps produced, kept in the local <c>hsm_r</c> beside the line
        /// (only when the rule reads such a field), so a field of the source is never read through a rule.
        /// </summary>
        private sealed class RuleScope(bool tracks, LogVrlOptions options)
        {
            public bool Tracks => tracks;

            public string Read(string field) => !tracks || IsLineField(field, options) ? Path(field) : Local(field);

            // Present, as exists() reads the line: a field the rule produced with a null value is present.
            public string Exists(string field) => !tracks || IsLineField(field, options) ? $"exists({Path(field)})" : $"includes(keys(hsm_r), {Str(field)})";

            public string Assign(string field, string value) =>
                tracks ? $"{Path(field)} = {value}; {Local(field)} = {Path(field)}" : $"{Path(field)} = {value}";

            private static string Local(string field) => "hsm_r" + Path(field);
        }

        private static void AppendStampSnapshot(StringBuilder vrl)
        {
            vrl.Append(StampMetadata).Append(" = {");
            vrl.Append(string.Join(", ", ProductLogsValidator.StampedFields.Order(StringComparer.Ordinal).Select(f => $"{Str(f)}: {Path(f)}")));
            vrl.AppendLine("}");
        }

        private static VectorComponent Remap(string id, IReadOnlyList<string> inputIds, string source, bool dropOnAbort, bool dropOnError = false) =>
            new(id, new JsonObject
            {
                ["type"] = "remap",
                ["inputs"] = new JsonArray([.. inputIds.Select(i => (JsonNode)i)]),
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
            RefuseSecretReference(text, nameof(text));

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

            RefuseSecretReference(pattern, nameof(pattern));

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


        // The second guard after the validator: Vector would replace the reference with a secret of the host.
        private static void RefuseSecretReference(string text, string parameter)
        {
            if (ProductLogsValidator.HasSecretReference(text))
                throw new ArgumentException($"'{ProductLogsValidator.SecretReferenceMarker}' is refused before generation: Vector reads it as a reference to a secret of the host.", parameter);
        }

        internal static string ToJson(VrlStage stage) =>
            ToTransforms(stage).ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}
