using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using HSMServer.Core.LogSensors;
using HSMServer.Core.ProductLogs.Vrl;

namespace HSMServer.Core.ProductLogs.Preview
{
    /// <summary>Where a rule of a preview comes from: the masking of all types, the type's saved rules, or the draft.</summary>
    public enum LogPreviewScope : byte
    {
        All = 0,
        Type = 1,
        Draft = 2,
    }


    /// <summary>One line to preview: its message and the application and log it would come from (the rules match on them).</summary>
    public sealed class LogPreviewInput
    {
        public string Message { get; init; }

        public string Application { get; init; }

        public string Log { get; init; }

        // The product's log name and the host, when the line came from the store; null for a pasted line.
        public string Product { get; init; }

        public string Host { get; init; }


        // Never the message: a line's text is not written anywhere by accident (a log, a debugger view, an exception).
        public override string ToString() => nameof(LogPreviewInput);
    }


    /// <summary>A rule that fired on a line: a masking rule with the number of values it replaced, or a parsing rule that ran (1).</summary>
    public sealed record LogPreviewRuleHit(string Kind, LogPreviewScope Scope, string Id, int Count);


    /// <summary>A rule the preview cannot evaluate as Vector would (a pattern .NET reads otherwise, a format it does not read).</summary>
    public sealed record LogPreviewRuleProblem(string Kind, LogPreviewScope Scope, string Id, string Problem);


    /// <summary>
    /// What the rules made of one line. Never the line as it came: the message is the masked one (with credentials redacted),
    /// the fields those the rules produced.
    /// </summary>
    public sealed class LogPreviewLine
    {
        public string Message { get; init; }

        public IReadOnlyDictionary<string, object> Fields { get; init; }

        public string RuleFailed { get; init; }

        public bool MaskingFailed { get; init; }

        public bool Dropped { get; init; }

        public string Class { get; init; }

        public IReadOnlyList<LogPreviewRuleHit> Rules { get; init; } = [];

        // Values the credentials check found after the masking and replaced (the preview's own, not the host's).
        public int Redactions { get; init; }

        public IReadOnlyList<string> Notes { get; init; } = [];

        public override string ToString() => nameof(LogPreviewLine);
    }


    /// <summary>
    /// The rules preview (#2043, D2): what a host's Vector would make of a line with these rules, computed in .NET by mirroring
    /// <see cref="LogVrlGenerator"/> step by step (no Vector in the server image, decision 14), and checked against Vector
    /// itself by the parity tests. The order is the host's: the masking of all types, then the type's (the saved ones, then a
    /// draft's), the credentials check of the log sensors (<see cref="CredentialPatterns"/>) redacting what still looks like a
    /// credential (the preview's own step: the host does not have it), the parsing on the masked text only, the restamp of
    /// the fields that say whose line it is, and the class routes. A line the masking fails on is answered with the marker
    /// instead of its text, as the host stores it.
    ///
    /// Approximate (the answer says so): patterns run in .NET's non-backtracking engine after <see cref="RustRegex"/>'s
    /// translation, which refuses what it cannot translate faithfully (answered per rule); timestamps without an offset read
    /// as UTC; upper and lower case follow .NET's invariant mapping. A pattern that runs past its timeout fails the masking
    /// of its line (closed) or the rule.
    /// </summary>
    public sealed class LogRulePreview
    {
        public const string Engine = "dotnet";

        // The patterns past their time limit a line may cost; at the next, the rest of its rules are not run.
        public const int MaxTimeoutsPerLine = 3;

        public const string MaskingKind = "masking";
        public const string ParsingKind = "parsing";
        public const string ClassRouteKind = "classRoute";

        private const string PlainMask = "${1}\"***\"";
        private const string EscapedMask = "${1}\\\"***\\\"";

        private readonly LogVrlOptions _options;
        private readonly TimeSpan _timeout;
        private readonly bool _redact;
        private readonly Dictionary<string, (RustRegex.Compiled Regex, string Problem)> _compiled = new(StringComparer.Ordinal);
        private readonly List<LogPreviewRuleProblem> _problems = [];
        private readonly List<Masking> _masking = [];
        private readonly List<Parsing> _parsing = [];
        private readonly List<(RustRegex.Compiled App, RustRegex.Compiled Log, string Class)> _routes = [];
        private readonly LogProductType _type;
        private readonly string _typeName;
        private readonly Credentials _credentials;
        private readonly LogPreviewScope _rulesScope;

        // The line being run: the request's budget and the patterns that ran past their limit on it.
        private System.Threading.CancellationToken _budget;
        private int _lineTimeouts;


        /// <param name="rules">The masking of all types and the type (with its masking: the saved rules, then the draft's).</param>
        /// <param name="typeName">The type the lines are of.</param>
        /// <param name="draftMaskingFrom">The index of the type's first masking rule that comes from the draft.</param>
        /// <param name="redactCredentials">Whether the credentials check redacts what still looks like a credential.</param>
        /// <param name="draftRules">Whether the type's parsing rules and class routes come from a draft (their scope in the answer).</param>
        public LogRulePreview(LogRuleSet rules, string typeName, LogVrlOptions options = null, int draftMaskingFrom = int.MaxValue,
            bool redactCredentials = true, TimeSpan? matchTimeout = null, bool draftRules = false)
        {
            _rulesScope = draftRules ? LogPreviewScope.Draft : LogPreviewScope.Type;
            ArgumentNullException.ThrowIfNull(rules);

            _options = options ?? new LogVrlOptions();
            _timeout = matchTimeout ?? RustRegex.DefaultMatchTimeout;
            _redact = redactCredentials;
            _typeName = typeName;
            _type = rules.Types?.FirstOrDefault(t => t.Name == typeName);

            foreach (var rule in rules.GlobalMasking ?? [])
                _masking.Add(MaskingOf(rule, LogPreviewScope.All));

            var typeMasking = _type?.MaskingRules ?? [];

            for (var i = 0; i < typeMasking.Count; i++)
                _masking.Add(MaskingOf(typeMasking[i], i >= draftMaskingFrom ? LogPreviewScope.Draft : LogPreviewScope.Type));

            if (_type is not null)
            {
                var keys = (rules.GlobalMasking ?? []).Concat(_type.MaskingRules)
                    .Where(r => r.Kind == LogMaskingKind.JsonKeys).SelectMany(r => r.Keys)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

                foreach (var rule in _type.ParsingRules)
                    _parsing.Add(ParsingOf(rule, keys));

                foreach (var route in _type.ClassRoutes)
                {
                    var app = Glob(route.Application, ClassRouteKind, _rulesScope, route.Class);
                    var log = Glob(route.Log, ClassRouteKind, _rulesScope, route.Class);

                    _routes.Add((app, log, route.Class));
                }
            }

            if (_redact)
                _credentials = Credentials.Of(CredentialPatterns.From((rules.GlobalMasking ?? []).Concat(typeMasking)), _timeout);
        }


        /// <summary>The rules the preview cannot evaluate as Vector would.</summary>
        public IReadOnlyList<LogPreviewRuleProblem> Problems => _problems;


        /// <summary>
        /// The line through the rules. Never throws for a line: a failure is in its notes. A line whose patterns run past
        /// their time limit <see cref="MaxTimeoutsPerLine"/> times is shown as its masking failed, with the rest of its rules
        /// not run. One line at a time: an instance previews one request's lines in turn.
        /// </summary>
        /// <param name="budget">The request's: checked before every masking rule, parsing rule, step, glob and class route.</param>
        /// <exception cref="OperationCanceledException">The budget ran out; the line is not previewed.</exception>
        public LogPreviewLine Run(LogPreviewInput input, System.Threading.CancellationToken budget = default)
        {
            ArgumentNullException.ThrowIfNull(input);

            budget.ThrowIfCancellationRequested();
            _budget = budget;
            _lineTimeouts = 0;

            var line = Line(input);
            var hits = new List<LogPreviewRuleHit>();
            var notes = new List<string>();

            try
            {
                return Evaluate(line, hits, notes);
            }
            catch (LineGaveUp)
            {
                notes.Add($"Patterns ran past their time limit {MaxTimeoutsPerLine} times on the line; the rest of its rules are not run, and it is shown as its masking failed.");
            }
            catch (RegexMatchTimeoutException)
            {
                // Never the exception's text: it may hold the line.
                notes.Add("A pattern ran past its time limit outside the masking and the rules; the line is not previewed.");
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException or OverflowException)
            {
                notes.Add("The preview could not evaluate the line.");
            }

            return new LogPreviewLine { MaskingFailed = true, Message = _options.MaskingFailedMessage, Fields = Vrl.NewObject(), Notes = notes };
        }


        private SortedDictionary<string, object> Line(LogPreviewInput input)
        {
            var line = Vrl.NewObject();

            line[_options.MessageField] = input.Message ?? string.Empty;
            line["product_type"] = _typeName;

            if (input.Product is not null)
                line["product"] = input.Product;

            if (input.Host is not null)
                line["host"] = input.Host;

            if (input.Application is not null)
                line["application"] = input.Application;

            if (input.Log is not null)
                line["log"] = input.Log;

            return line;
        }

        private LogPreviewLine Evaluate(SortedDictionary<string, object> arrived, List<LogPreviewRuleHit> hits, List<string> notes)
        {
            var stamp = Stamp(arrived);
            var line = (SortedDictionary<string, object>)Vrl.DeepCopy(arrived);
            var redactions = 0;

            // === Masking: a failure replaces the line's text with the marker, as the host's mask_failed component does ===
            if (!Mask(line, stamp, hits, notes))
            {
                hits.RemoveAll(h => h.Kind == MaskingKind);
                line = (SortedDictionary<string, object>)Vrl.DeepCopy(arrived);
                line[_options.MessageField] = _options.MaskingFailedMessage;
                line[_options.MaskingFailedField] = true;

                // Vector's reroute of an aborted line adds where and why it was dropped, and the host stores it with the line.
                var where = Vrl.NewObject();
                where["component_id"] = _options.IdPrefix + "mask";
                where["component_kind"] = "transform";
                where["component_type"] = "remap";
                where["message"] = "aborted";
                where["reason"] = "abort";

                var metadata = Vrl.NewObject();
                metadata["dropped"] = where;
                line["metadata"] = metadata;
            }
            else if (_credentials is not null && line.TryGetValue(_options.MessageField, out var masked) && masked is string text)
            {
                Spend();
                line[_options.MessageField] = _credentials.Redact(text, out redactions, notes);
            }

            // === Parsing ===
            var dropped = false;

            if (_type is not null && _parsing.Count > 0 && !Vrl.ValueEquals(line.GetValueOrDefault(_options.MaskingFailedField), true) &&
                Vrl.ValueEquals(stamp.GetValueOrDefault("product_type"), _type.Name))
            {
                foreach (var rule in _parsing)
                {
                    Spend();

                    if (!Matches(rule.App, line, "application", notes) || !Matches(rule.LogGlob, line, "log", notes))
                        continue;

                    hits.Add(new LogPreviewRuleHit(ParsingKind, _rulesScope, rule.Rule.Id, 1));

                    if (!RunRule(rule, line, notes))
                    {
                        dropped = true;
                        break;
                    }
                }
            }

            // === The restamp ===
            foreach (var field in ProductLogsValidator.StampedFields)
            {
                if (stamp.GetValueOrDefault(field) is { } value)
                    line[field] = value;
                else
                    line.Remove(field);
            }

            // === Class routes ===
            string storageClass = null;

            if (_type is not null && (_routes.Count > 0 || _type.DefaultClass is not null) && Vrl.ValueEquals(stamp.GetValueOrDefault("product_type"), _type.Name))
            {
                foreach (var (app, log, name) in _routes)
                {
                    Spend();

                    if (Matches(app, line, "application", notes) && Matches(log, line, "log", notes))
                    {
                        storageClass = name;
                        break;
                    }
                }

                storageClass ??= _type.DefaultClass;
            }

            storageClass ??= _options.DefaultClass;

            var fields = Vrl.NewObject();

            foreach (var (key, value) in line)
                if (key != _options.MessageField && key != _options.FailureField && key != _options.MaskingFailedField && !ProductLogsValidator.StampedFields.Contains(key))
                    fields[key] = value;

            var message = line.TryGetValue(_options.MessageField, out var m) ? m as string ?? (m is null ? null : Vrl.EncodeJson(m)) : null;

            return new LogPreviewLine
            {
                Message = message,
                Fields = fields,
                RuleFailed = line.GetValueOrDefault(_options.FailureField) as string,
                MaskingFailed = Vrl.ValueEquals(line.GetValueOrDefault(_options.MaskingFailedField), true),
                Dropped = dropped,
                Class = storageClass,
                Rules = hits,
                Redactions = redactions,
                Notes = notes,
            };
        }

        private static SortedDictionary<string, object> Stamp(SortedDictionary<string, object> line)
        {
            var stamp = Vrl.NewObject();

            foreach (var field in ProductLogsValidator.StampedFields)
                stamp[field] = Vrl.DeepCopy(line.GetValueOrDefault(field));

            return stamp;
        }


        // === Masking ===

        private sealed class Masking
        {
            public LogMaskingRule Rule;
            public LogPreviewScope Scope;
            public string Problem;
            public RustRegex.Compiled Pattern;
            public string Replacement;
            public JsonKeyPatterns Keys;
        }

        private sealed class JsonKeyPatterns
        {
            public RustRegex.Compiled Plain, Escaped, Residual, Safe, Key, Hex;
        }

        private Masking MaskingOf(LogMaskingRule rule, LogPreviewScope scope)
        {
            var masking = new Masking { Rule = rule, Scope = scope };

            switch (rule.Kind)
            {
                case LogMaskingKind.JsonKeys:
                    masking.Keys = KeyPatterns(rule.Keys ?? [], out masking.Problem);
                    break;

                case LogMaskingKind.FixTags:
                    masking.Pattern = Compile($@"(^|[\x01|\r\n])({string.Join("|", rule.Tags ?? [])})=[^\x01|\r\n]*", out masking.Problem);
                    masking.Replacement = "${1}${2}=***";
                    break;

                case LogMaskingKind.Regex:
                    masking.Pattern = Compile(rule.Pattern ?? string.Empty, out masking.Problem);
                    masking.Replacement = rule.Replacement ?? string.Empty;
                    break;

                default:
                    masking.Problem = $"Unknown masking kind {rule.Kind}.";
                    break;
            }

            if (masking.Problem is not null)
                _problems.Add(new LogPreviewRuleProblem(MaskingKind, scope, rule.Id, masking.Problem));

            return masking;
        }

        private JsonKeyPatterns KeyPatterns(IEnumerable<string> keys, out string problem)
        {
            var (plain, escaped, residual, safe, key, hex) = LogVrlGenerator.JsonKeyPatterns(keys);
            string p1, p2, p3, p4, p5, p6;

            var patterns = new JsonKeyPatterns
            {
                Plain = Compile(plain, out p1),
                Escaped = Compile(escaped, out p2),
                Residual = Compile(residual, out p3),
                Safe = Compile(safe, out p4),
                Key = Compile(key, out p5),
                Hex = Compile(hex, out p6),
            };

            problem = p1 ?? p2 ?? p3 ?? p4 ?? p5 ?? p6;

            return patterns;
        }

        // False: the masking failed on the line (a rule that cannot be previewed fails it too: closed, never unmasked).
        private bool Mask(SortedDictionary<string, object> line, SortedDictionary<string, object> stamp, List<LogPreviewRuleHit> hits, List<string> notes)
        {
            if (!line.TryGetValue(_options.MessageField, out var message))
                return true;

            var msg = message as string ?? Vrl.EncodeJson(message);
            var ofType = _type is not null && Vrl.ValueEquals(stamp.GetValueOrDefault("product_type"), _type.Name);

            foreach (var masking in _masking)
            {
                Spend();

                if (masking.Scope != LogPreviewScope.All && !ofType)
                    continue;

                if (masking.Problem is not null)
                {
                    notes.Add($"The masking rule '{masking.Rule.Id}' cannot be previewed, so the line is shown as its masking failed.");
                    return false;
                }

                var count = 0;

                try
                {
                    if (!Apply(masking, ref msg, ref count))
                        return false;
                }
                catch (RegexMatchTimeoutException)
                {
                    notes.Add($"The masking rule '{masking.Rule.Id}' ran past its time limit, so the line is shown as its masking failed.");
                    return false;
                }

                if (count > 0)
                    hits.Add(new LogPreviewRuleHit(MaskingKind, masking.Scope, masking.Rule.Id, count));
            }

            line[_options.MessageField] = msg;
            return true;
        }

        private bool Apply(Masking masking, ref string msg, ref int count)
        {
            if (masking.Keys is null)
            {
                msg = Replace(masking.Pattern, msg, masking.Replacement, ref count);
                return true;
            }

            var keys = masking.Keys;

            // JSON with escapes is masked in its canonical form, with the JSON written in its strings decoded and masked too.
            if (msg.Contains("\\u", StringComparison.Ordinal) || msg.Contains("\\\"", StringComparison.Ordinal))
            {
                if (Vrl.TryParseJson(msg, out var json) && (Vrl.IsObject(json) || Vrl.IsArray(json)))
                {
                    var inner = count;
                    msg = Vrl.EncodeJson(DecodeStrings(json, 1, keys.Plain, ref inner));
                    count = inner;
                }
            }

            msg = Replace(keys.Plain, msg, PlainMask, ref count);
            msg = Replace(keys.Escaped, msg, EscapedMask, ref count);

            return !keys.Residual.Regex.IsMatch(msg) && !Unmasked(msg, keys);
        }

        private object DecodeStrings(object value, int level, RustRegex.Compiled plain, ref int count)
        {
            switch (value)
            {
                case List<object> list:
                    var items = new List<object>(list.Count);

                    foreach (var item in list)
                        items.Add(DecodeStrings(item, level, plain, ref count));

                    return items;

                case SortedDictionary<string, object> map:
                    var copy = Vrl.NewObject();

                    foreach (var (key, item) in map)
                        copy[key] = DecodeStrings(item, level, plain, ref count);

                    return copy;

                case string text when Vrl.TryParseJson(text, out var inner) && (Vrl.IsObject(inner) || Vrl.IsArray(inner)):
                    Spend();

                    if (level < LogVrlGenerator.JsonStringDepth)
                        inner = DecodeStrings(inner, level + 1, plain, ref count);

                    return Replace(plain, Vrl.EncodeJson(inner), PlainMask, ref count);

                default:
                    return value;
            }
        }

        // Whether the text, with its \u escapes decoded, still has a masked key (at any escape depth) whose value is not "***".
        private static bool Unmasked(string text, JsonKeyPatterns keys)
        {
            var ignored = 0;
            var decoded = Vrl.DecodePercent(Replace(keys.Hex, text, "%$1", ref ignored));

            decoded = Replace(keys.Safe, decoded, string.Empty, ref ignored);

            return keys.Key.Regex.IsMatch(decoded);
        }

        /// <summary>
        /// replace(text, pattern, replacement) as VRL runs it: every match, Rust's replacement syntax, and an empty match
        /// right where the previous match ended is skipped, as Rust's iterator skips it.
        /// </summary>
        private static string Replace(RustRegex.Compiled pattern, string text, string replacement, ref int count)
        {
            var lastEnd = -1;
            var replaced = 0;

            var result = pattern.Regex.Replace(text, match =>
            {
                if (match.Length == 0 && match.Index == lastEnd)
                    return string.Empty;

                lastEnd = match.Index + match.Length;
                replaced++;

                return pattern.Expand(match, replacement);
            });

            count += replaced;
            return result;
        }


        // === Parsing ===

        private sealed class Parsing
        {
            public LogParsingRule Rule;
            public RustRegex.Compiled App, LogGlob;
            public bool Tracks;
            public string Problem;
            public List<Step> Steps = [];
            public JsonKeyPatterns MaskedKeys;
            public string[] Reserved;
        }

        private sealed class Step
        {
            public LogRuleStep Model;
            public RustRegex.Compiled Pattern;
            public IReadOnlyList<string> Groups;
        }

        private Parsing ParsingOf(LogParsingRule rule, IReadOnlyList<string> maskedKeys)
        {
            var parsing = new Parsing
            {
                Rule = rule,
                App = Glob(rule.Application, ParsingKind, _rulesScope, rule.Id),
                LogGlob = Glob(rule.Log, ParsingKind, _rulesScope, rule.Id),
                Tracks = (rule.Steps ?? []).SelectMany(ProductLogsValidator.ReadsOf).Any(r => !IsLineField(r.Field)),
                Reserved = [.. ProductLogsValidator.ReservedFields
                    .Concat([_options.MessageField, _options.TimeField, _options.FailureField, _options.MaskingFailedField])
                    .Select(ProductLogsValidator.ReservedForm).Distinct()],
            };

            string problem = null;

            if (maskedKeys.Count > 0 && (rule.Steps ?? []).Any(s => s.Kind == LogRuleStepKind.Parse && s.Parser != LogParser.Regex))
                parsing.MaskedKeys = KeyPatterns(maskedKeys, out problem);

            foreach (var model in rule.Steps ?? [])
            {
                var step = new Step { Model = model };

                if (model.Kind == LogRuleStepKind.Parse && model.Parser == LogParser.Regex)
                {
                    step.Pattern = Compile(model.Pattern ?? string.Empty, out var stepProblem);
                    step.Groups = LogVrlGenerator.RegexGroups(model.Pattern ?? string.Empty);
                    problem ??= stepProblem;
                }
                else if (model.Kind == LogRuleStepKind.Timestamp && VrlTimestampParser.UnsupportedSpecifier(model.Format ?? string.Empty) is { } specifier)
                    problem ??= $"The timestamp format's '{specifier}' is not read by the preview.";

                parsing.Steps.Add(step);
            }

            if (problem is not null)
            {
                parsing.Problem = problem;
                _problems.Add(new LogPreviewRuleProblem(ParsingKind, _rulesScope, rule.Id, problem));
            }

            return parsing;
        }

        // False: a Drop step dropped the line.
        private bool RunRule(Parsing rule, SortedDictionary<string, object> line, List<string> notes)
        {
            var id = rule.Rule.Id ?? string.Empty;

            if (rule.Problem is not null)
            {
                notes.Add($"The rule '{id}' cannot be previewed; it is shown as failed.");
                line[_options.FailureField] = id;
                return true;
            }

            var scope = new Scope(rule.Tracks, line, this);

            foreach (var step in rule.Steps)
            {
                Spend();

                try
                {
                    if (!RunStep(rule, step, scope, line, id))
                        return false;
                }
                catch (RegexMatchTimeoutException)
                {
                    notes.Add($"A pattern of the rule '{id}' ran past its time limit; the rule is shown as failed.");
                    line[_options.FailureField] = id;
                    TimedOut();
                }
            }

            return true;
        }

        private bool RunStep(Parsing rule, Step step, Scope scope, SortedDictionary<string, object> line, string ruleId)
        {
            var model = step.Model;

            void Fail() => line[_options.FailureField] = ruleId;

            switch (model.Kind)
            {
                case LogRuleStepKind.Parse:
                    var source = scope.Read(model.Source ?? _options.MessageField) as string ?? string.Empty;

                    if (model.Parser == LogParser.Regex)
                    {
                        var match = step.Pattern.Regex.Match(source);

                        if (!match.Success)
                        {
                            Fail();
                            break;
                        }

                        foreach (var group in step.Groups)
                        {
                            if (step.Pattern.Regex.GroupNumberFromName(group) < 0)
                                continue;

                            var captured = match.Groups[group];

                            if (captured.Success)
                                scope.Assign(group, captured.Value);
                        }

                        break;
                    }

                    object parsed;
                    bool ok;

                    switch (model.Parser)
                    {
                        case LogParser.Json:
                            ok = Vrl.TryParseJson(source, out parsed);
                            break;

                        case LogParser.Logfmt or LogParser.KeyValue:
                            ok = Vrl.TryParseKeyValue(source, out parsed);
                            break;

                        default:
                            throw new ArgumentOutOfRangeException(nameof(step), $"Unknown parser {model.Parser}");
                    }

                    if (!ok || parsed is not SortedDictionary<string, object> map)
                    {
                        Fail();
                        break;
                    }

                    var fields = Vrl.NewObject();

                    foreach (var (key, value) in map)
                        if (!rule.Reserved.Contains(key.Trim().ToLowerInvariant()))
                            fields[key] = value;

                    if (rule.MaskedKeys is { } keys)
                    {
                        var ignored = 0;
                        var text = Vrl.EncodeJson(fields);

                        text = Replace(keys.Plain, text, PlainMask, ref ignored);
                        text = Replace(keys.Escaped, text, EscapedMask, ref ignored);

                        var unmasked = Unmasked(text, keys);

                        if (Vrl.TryParseJson(text, out var masked) && masked is SortedDictionary<string, object> safe && !unmasked && !keys.Residual.Regex.IsMatch(text))
                            fields = safe;
                        else
                        {
                            Fail();
                            break;
                        }
                    }

                    foreach (var (key, value) in fields)
                        line[key] = value;

                    scope.Merge(fields);
                    break;

                case LogRuleStepKind.Set:
                    if (model.Table is not null)
                    {
                        var key = scope.Read(model.Source) as string ?? string.Empty;
                        var found = model.Table.TryGetValue(key, out var mapped) ? mapped : null;

                        if (found is not null)
                            scope.Assign(model.Field, found);
                        else if (model.Value is not null)
                            scope.Assign(model.Field, model.Value);
                    }
                    else if (model.Value is not null)
                        scope.Assign(model.Field, model.Value);
                    else if (scope.Exists(model.Source))
                        scope.Assign(model.Field, scope.Read(model.Source));
                    break;

                case LogRuleStepKind.Rename:
                    if (scope.Exists(model.Source))
                    {
                        scope.Assign(model.Field, scope.Read(model.Source));
                        line.Remove(model.Source);
                        scope.Forget(model.Source);
                    }
                    break;

                case LogRuleStepKind.Convert:
                    switch (model.To)
                    {
                        case "upper" or "lower":
                            if (scope.Read(model.Field) is string value)
                                scope.Assign(model.Field, model.To == "upper" ? value.ToUpperInvariant() : value.ToLowerInvariant());
                            break;

                        default:
                            if (!scope.Exists(model.Field))
                                break;

                            var current = scope.Read(model.Field);
                            var converted = model.To switch
                            {
                                "integer" => Vrl.TryToInt(current, out var result) ? result : Failed,
                                "float" => Vrl.TryToFloat(current, out var result) ? result : Failed,
                                _ => Vrl.TryToBool(current, out var result) ? result : Failed,
                            };

                            if (ReferenceEquals(converted, Failed))
                                Fail();
                            else
                                scope.Assign(model.Field, converted);
                            break;
                    }
                    break;

                case LogRuleStepKind.Timestamp:
                    if (scope.Exists(model.Source))
                    {
                        if (VrlTimestampParser.TryParse(scope.Read(model.Source) as string ?? string.Empty, model.Format ?? string.Empty, out var time))
                            line[_options.TimeField] = time;
                        else
                            Fail();
                    }
                    break;

                case LogRuleStepKind.Drop:
                    var held = scope.Read(model.Field);

                    if ((model.Values ?? []).Any(v => Vrl.ValueEquals(v, held)))
                        return false;
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(step), $"Unknown step kind {model.Kind}");
            }

            return true;
        }

        private static readonly object Failed = new();

        private bool IsLineField(string field) => field == _options.MessageField || ProductLogsValidator.StampedFields.Contains(field);


        /// <summary>
        /// How a rule's steps read and write fields, as <see cref="LogVrlGenerator"/>'s RuleScope does: the message and the
        /// stamped fields from the line; any other field, when the rule reads one, from what its own steps produced.
        /// </summary>
        private sealed class Scope(bool tracks, SortedDictionary<string, object> line, LogRulePreview preview)
        {
            private readonly SortedDictionary<string, object> _produced = tracks ? Vrl.NewObject() : null;


            public object Read(string field) =>
                field is null ? null : !tracks || preview.IsLineField(field) ? line.GetValueOrDefault(field) : _produced.GetValueOrDefault(field);

            public bool Exists(string field) =>
                field is not null && (!tracks || preview.IsLineField(field) ? line.ContainsKey(field) : _produced.ContainsKey(field));

            public void Assign(string field, object value)
            {
                line[field] = value;

                if (tracks)
                    _produced[field] = Vrl.DeepCopy(value);
            }

            public void Merge(SortedDictionary<string, object> fields)
            {
                if (!tracks)
                    return;

                foreach (var (key, value) in fields)
                    _produced[key] = Vrl.DeepCopy(value);
            }

            public void Forget(string field) => _produced?.Remove(field);
        }


        // === Globs and patterns ===

        private RustRegex.Compiled Glob(string glob, string kind, LogPreviewScope scope, string id)
        {
            if (glob is null or "*")
                return null;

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

            var compiled = Compile(regex.ToString(), out var problem);

            if (problem is not null)
                _problems.Add(new LogPreviewRuleProblem(kind, scope, id, problem));

            return compiled;
        }

        // A glob as `match((string(.field) ?? ""), regex)`; "*" (null here) matches every line. One past its time limit is no match.
        private bool Matches(RustRegex.Compiled glob, SortedDictionary<string, object> line, string field, List<string> notes)
        {
            if (glob is null)
                return true;

            try
            {
                return glob.Regex.IsMatch(line.GetValueOrDefault(field) as string ?? string.Empty);
            }
            catch (RegexMatchTimeoutException)
            {
                notes.Add($"A glob over the {field} ran past its time limit; it is taken as no match.");
                TimedOut();
                return false;
            }
        }

        // The request's budget, between the patterns of a line.
        private void Spend() => _budget.ThrowIfCancellationRequested();

        // One more pattern past its limit on the line: at the cap the rest of its rules are not run.
        private void TimedOut()
        {
            if (++_lineTimeouts >= MaxTimeoutsPerLine)
                throw new LineGaveUp();

            Spend();
        }

        private sealed class LineGaveUp : Exception;


        private RustRegex.Compiled Compile(string pattern, out string problem)
        {
            if (!_compiled.TryGetValue(pattern, out var entry))
            {
                RustRegex.TryCompile(pattern, _timeout, out var compiled, out var why);
                entry = (compiled, why);
                _compiled[pattern] = entry;
            }

            problem = entry.Problem;
            return entry.Regex;
        }


        // === The credentials check ===

        /// <summary>
        /// What still looks like a credential after the masking, by the patterns of the log sensors' credentials check
        /// (<see cref="CredentialPatterns"/>): the string value of a credential key that is not a placeholder, and in a FIX logon
        /// message the value of a password tag, become <c>***</c>. A pattern that cannot run redacts the whole message.
        /// </summary>
        private sealed class Credentials
        {
            private Regex _json, _fixContext, _fix, _placeholder;
            private bool _broken;


            // The patterns are written for the store's engine (Go's RE2), which .NET reads alike but for the group syntax
            // (CredentialPatterns says so): they are not Rust patterns, so they skip RustRegex's translation.
            public static Credentials Of(CredentialPatterns patterns, TimeSpan timeout)
            {
                var credentials = new Credentials();

                try
                {
                    credentials._json = Re2(patterns.Json, timeout);
                    credentials._fixContext = Re2(patterns.FixContext, timeout);
                    credentials._fix = Re2(patterns.Fix, timeout);
                    credentials._placeholder = Re2(patterns.Placeholder, timeout);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                {
                    credentials._broken = true;
                }

                return credentials;
            }

            private static Regex Re2(string pattern, TimeSpan timeout) =>
                new(pattern.Replace("(?P<", "(?<", StringComparison.Ordinal), RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, timeout);


            public string Redact(string text, out int redactions, List<string> notes)
            {
                redactions = 0;

                if (_broken)
                {
                    redactions = 1;
                    notes.Add("The credentials check cannot run in the preview; the message is withheld.");
                    return "***";
                }

                try
                {
                    var count = 0;

                    text = _json.Replace(text, match =>
                    {
                        var value = match.Groups[CredentialPatterns.CredentialField];

                        if (!value.Success || _placeholder.IsMatch(value.Value))
                            return match.Value;

                        count++;

                        return string.Concat(match.Value.AsSpan(0, value.Index - match.Index), "***",
                            match.Value.AsSpan(value.Index - match.Index + value.Length));
                    });

                    if (_fixContext.IsMatch(text))
                        text = RedactFix(text, ref count);

                    redactions = count;
                    return text;
                }
                catch (RegexMatchTimeoutException)
                {
                    redactions = 1;
                    notes.Add("The credentials check ran past its time limit; the message is withheld.");
                    return "***";
                }
            }

            // The value of a password tag runs to the next FIX separator (SOH, '|', ';', whitespace, ^A or \u0001).
            private string RedactFix(string text, ref int count)
            {
                var result = new StringBuilder(text.Length);
                var at = 0;

                foreach (Match match in _fix.Matches(text))
                {
                    var value = match.Groups[CredentialPatterns.FixField];

                    if (!value.Success || value.Index < at)
                        continue;

                    var end = value.Index;

                    while (end < text.Length && !IsSeparator(text, end))
                        end++;

                    result.Append(text, at, value.Index - at).Append("***");
                    at = end;
                    count++;
                }

                return result.Append(text, at, text.Length - at).ToString();
            }

            private static bool IsSeparator(string text, int i) =>
                text[i] is '\x01' or '|' or ';' || char.IsWhiteSpace(text[i]) ||
                string.CompareOrdinal(text, i, "^A", 0, 2) == 0 || string.CompareOrdinal(text, i, "\\u0001", 0, 6) == 0;
        }
    }
}
