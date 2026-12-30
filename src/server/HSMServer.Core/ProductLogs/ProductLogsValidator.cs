using HSMCommon.Extensions;
using HSMServer.Core.ProductLogs.Vrl;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace HSMServer.Core.ProductLogs
{
    /// <summary>
    /// The .NET-side checks of the log model (#2037): shapes, sizes, names, and the rule that no rule produces a field
    /// that says whose line it is. Errors are keyed by the item-indexed path of the offending field
    /// (<c>parsingRules[2].steps[0].pattern</c>), the management area's convention. These are static checks only: HSM
    /// does not run Vector. A regular expression is checked by Vector on the host (its dialect is Rust's, not .NET's):
    /// the agent validates a new host configuration before it applies it and reports the result, and a configuration
    /// Vector refuses is not applied (the host keeps its last good one).
    /// </summary>
    public static partial class ProductLogsValidator
    {
        public const int MaxNameLength = 200;
        public const int MaxSources = 100;
        public const int MaxListItems = 50;
        public const int MaxRules = 200;
        public const int MaxSteps = 50;
        public const int MaxMaskingRules = 100;
        public const int MaxClassRoutes = 200;
        public const int MaxTableEntries = 1000;
        public const int MaxPatternLength = 2000;

        // The budget of the rules one host runs (the masking rules of all types and one product type): every regular
        // expression is compiled by Vector on every host of the type.
        public const int MaxHostRegexes = 64;
        public const int MaxHostPatternCharacters = 16 * 1024;
        public const int MaxHostUnicodeWeight = 256;

        // The transforms of one host's rules, as JSON in its configuration: the host and the agent carry them on every change.
        public const int MaxHostRulesBytes = 256 * 1024;


        /// <summary>
        /// The fields that say whose line it is, set by the generated host configuration: no rule may produce them
        /// (#2037). With them the fields of the line no rule may touch either: the raw message (masked only by a masking
        /// rule), the time (set by a Timestamp step only), the marker of a failed rule, and the names VictoriaLogs gives a
        /// meaning.
        /// </summary>
        public static readonly IReadOnlySet<string> StampedFields = new HashSet<string>(StringComparer.Ordinal)
        {
            "product", "product_type", "host", "module", "kind",
        };

        public static readonly IReadOnlySet<string> ReservedFields = new HashSet<string>(
            StampedFields.Concat([LogVrlOptions.DefaultMessageField, LogVrlOptions.DefaultTimeField, LogVrlOptions.DefaultFailureField,
                LogVrlOptions.DefaultMaskingFailedField,
                "_msg", "_time", "_stream", "_stream_id", "_stream_fields"]),
            StringComparer.Ordinal);

        /// <summary>A name as the reserved names are compared: trimmed and lower-cased (they are all lower-case).</summary>
        public static string ReservedForm(string name) => name?.Trim().ToLowerInvariant();

        /// <summary>Whether a rule may not produce the name: a stamped or reserved field in any case, with spaces around or not.</summary>
        public static bool IsReserved(string name) => name is not null && ReservedFields.Contains(ReservedForm(name));

        /// <summary>
        /// Vector replaces <c>SECRET[backend.key]</c> anywhere in its configuration text with a secret of the host, string
        /// and regex literals included, and stops on a key it does not have: no text an administrator writes may hold it.
        /// </summary>
        public const string SecretReferenceMarker = "SECRET[";

        public const string SecretReferenceProblem = "Must not contain 'SECRET[': the host's Vector reads it as a reference to one of its secrets.";

        private static readonly string[] ConvertTargets = ["upper", "lower", "integer", "float", "boolean"];


        [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,63}$")]
        public static partial Regex TypeNameRegex();

        [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,63}$")]
        public static partial Regex FieldNameRegex();

        // \z, not $: $ also matches before a final line feed, which would take "api\n" as a module name.
        [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z")]
        public static partial Regex ModuleNameRegex();

        [GeneratedRegex(@"^[A-Za-z0-9._\-*?]{1,64}$")]
        public static partial Regex GlobRegex();

        [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,31}$")]
        public static partial Regex ClassNameRegex();

        [GeneratedRegex(@"^[A-Za-z0-9_.\-]{1,64}$")]
        public static partial Regex JsonKeyRegex();

        [GeneratedRegex(@"^[A-Za-z0-9@._:\\\-]{1,256}$")]
        public static partial Regex UnitRegex();

        [GeneratedRegex(@"^[A-Za-z0-9_.:\-]{1,128}$")]
        public static partial Regex SourceIdRegex();

        // The named groups of a pattern in both spellings Rust accepts: (?P<name>...) and (?<name>...).
        [GeneratedRegex(@"\(\?P?<([^>]*)>")]
        private static partial Regex NamedGroupRegex();


        /// <summary>A log name: not empty, no surrounding spaces, no control characters, at most 200 characters.</summary>
        public static string CheckLogName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return "The name must not be empty.";

            if (name.Length > MaxNameLength)
                return $"The name must be at most {MaxNameLength} characters.";

            if (name.Trim() != name)
                return "The name must not start or end with a space.";

            if (HasControl(name))
                return "The name must not contain control characters.";

            if (HasSecretReference(name))
                return SecretReferenceProblem;

            return null;
        }

        /// <summary>Whether the text holds a reference to a secret of the host, as Vector reads one (<see cref="SecretReferenceMarker"/>).</summary>
        public static bool HasSecretReference(string text) => text is not null && text.Contains(SecretReferenceMarker, StringComparison.Ordinal);

        /// <summary>
        /// The name of a product type: a template's (<see cref="CheckTemplateName"/>), which every new one has, or the lowercase
        /// form of the types made before server 3.46.23.
        /// </summary>
        public static string CheckTypeName(string name) =>
            name is not null && (TypeNameRegex().IsMatch(name) || CheckTemplateName(name) is null)
                ? null
                : CheckTemplateName(name);

        public const string TemplateSuffix = " template";

        public const int MaxTemplateNameLength = 64;

        /// <summary>
        /// The name of a template (#2118, mockup v4, owner 2026-12-17): always ends with " template", after a part of its own
        /// of letters of any alphabet, digits, spaces and - _ . , ( ) without surrounding spaces, at most
        /// <see cref="MaxTemplateNameLength"/> in all: the name is a segment of the API's address, which cannot hold '/'. Every
        /// new template is named so, through the page and the API; a type named before keeps its name.
        /// </summary>
        public static string CheckTemplateName(string name)
        {
            var own = name is not null && name.EndsWith(TemplateSuffix, StringComparison.Ordinal) ? name[..^TemplateSuffix.Length] : null;

            return own is { Length: > 0 } && name.Length <= MaxTemplateNameLength && own.Trim() == own && SafeTemplateText(own) == own
                ? null
                : $"A template's name ends with \"template\": up to {MaxTemplateNameLength - TemplateSuffix.Length} characters before it, " +
                  "letters, digits, spaces and - _ . , ( ), no spaces around them.";
        }

        /// <summary>
        /// <paramref name="text"/> with every character a template's name may not have replaced by '-' (white space by a space),
        /// trimmed; empty when no letter or digit is in it.
        /// </summary>
        public static string SafeTemplateText(string text)
        {
            var safe = new System.Text.StringBuilder();

            foreach (var rune in (text ?? string.Empty).EnumerateRunes())
                if (System.Text.Rune.IsLetterOrDigit(rune) || IsMark(rune) || rune.Value is '-' or '_' or '.' or ',' or '(' or ')')
                    safe.Append(rune.ToString());
                else if (System.Text.Rune.IsWhiteSpace(rune))
                    safe.Append(' ');
                else if (!System.Text.Rune.IsControl(rune))
                    safe.Append('-');

            var result = safe.ToString().Trim();

            return result.EnumerateRunes().Any(System.Text.Rune.IsLetterOrDigit) ? result : string.Empty;

            static bool IsMark(System.Text.Rune rune) => System.Text.Rune.GetUnicodeCategory(rune)
                is System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark;
        }


        /// <summary>
        /// Checks a list of sources and gives every source without an id the id of the <paramref name="existing"/> source
        /// it matches (<see cref="KnownIds"/>), or a new one. For a product type the convention sources cannot be listed
        /// (they are a product's).
        /// </summary>
        public static IReadOnlyList<LogSource> NormalizeSources(IReadOnlyList<LogSource> sources, bool ofType, Errors errors,
            IReadOnlyList<LogSource> existing = null)
        {
            sources ??= [];

            if (sources.Count > MaxSources)
            {
                errors.Add("sources", $"At most {MaxSources} sources.");
                return sources;
            }

            var result = new List<LogSource>(sources.Count);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var known = KnownIds(sources, existing);

            for (var i = 0; i < sources.Count; i++)
            {
                var key = $"sources[{i}]";
                var source = sources[i];

                if (source is null)
                {
                    errors.Add(key, "A source must not be null.");
                    continue;
                }

                var id = !string.IsNullOrEmpty(source.Id) ? source.Id : known.TryGetValue(i, out var kept) ? kept : Guid.NewGuid().ToString("N");

                CheckId(id, $"{key}.id", ids, "source", errors);

                var isConvention = LogSource.IsConventionId(id);

                if (isConvention && ofType)
                    errors.Add($"{key}.id", "The convention sources belong to a product, not to a product type.");

                if (isConvention != (source.Origin == LogSourceOrigin.Convention))
                    errors.Add($"{key}.origin", isConvention
                        ? $"The source '{id}' is a convention source: its origin is 'convention'."
                        : "Only the sources 'convention:root' and 'convention:containers' have the origin 'convention'.");

                if (source.Origin == LogSourceOrigin.Collector)
                    errors.Add($"{key}.origin", "Sources reported by a collector are not supported yet.");

                if (id == LogSource.ConventionRootId && source.Kind != LogSourceKind.Folder ||
                    id == LogSource.ConventionContainersId && source.Kind != LogSourceKind.Containers)
                    errors.Add($"{key}.kind", $"The source '{id}' is of kind '{(id == LogSource.ConventionRootId ? "folder" : "containers")}'.");

                CheckSource(source, isConvention, key, errors);

                result.Add(source with { Id = id });
            }

            return result;
        }

        /// <summary>
        /// The ids that sources written without one keep (#2102), by their index in <paramref name="sources"/>. A source id
        /// is the host's Vector source id and the folder of its read positions: a new id reads the whole journal or folder
        /// again. The candidates are the existing sources that are not a convention's and whose id no source of the list
        /// gives. A source without an id keeps the id of the candidate
        /// <list type="number">
        /// <item>equal to it in everything but the id, when no other candidate and no other source without an id are; else</item>
        /// <item>of its kind, module and log kind (ordinal), when it is the only candidate and the only source without an id
        /// of that key.</item>
        /// </list>
        /// Anything else is not one to one, and is not guessed: such a source gets a new id.
        /// </summary>
        public static IReadOnlyDictionary<int, string> KnownIds(IReadOnlyList<LogSource> sources, IReadOnlyList<LogSource> existing)
        {
            var known = new Dictionary<int, string>();

            if (sources is null || existing is not { Count: > 0 })
                return known;

            var given = sources.Where(s => !string.IsNullOrEmpty(s?.Id)).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
            var candidates = existing.Where(s => s is not null && !string.IsNullOrEmpty(s.Id) && !LogSource.IsConventionId(s.Id) && !given.Contains(s.Id)).ToList();
            var unnamed = Enumerable.Range(0, sources.Count).Where(i => sources[i] is not null && string.IsNullOrEmpty(sources[i].Id)).ToList();
            var taken = new HashSet<string>(StringComparer.Ordinal);

            foreach (var i in unnamed)
            {
                var equal = candidates.Where(c => SameContent(c, sources[i])).ToList();

                if (equal.Count == 1 && unnamed.Count(j => SameContent(sources[j], sources[i])) == 1 && taken.Add(equal[0].Id))
                    known[i] = equal[0].Id;
            }

            foreach (var i in unnamed.Where(i => !known.ContainsKey(i)))
            {
                var key = MatchingKey(sources[i]);
                var same = candidates.Where(c => MatchingKey(c) == key).ToList();

                if (same.Count == 1 && unnamed.Count(j => MatchingKey(sources[j]) == key) == 1 && taken.Add(same[0].Id))
                    known[i] = same[0].Id;
            }

            return known;
        }

        private static (LogSourceKind Kind, string Module, string LogKind) MatchingKey(LogSource source) => (source.Kind, source.Module, source.LogKind);

        /// <summary>Whether two sources are equal in everything but the id; a missing list equals an empty one.</summary>
        private static bool SameContent(LogSource a, LogSource b)
        {
            static bool Same(IReadOnlyList<string> x, IReadOnlyList<string> y) => (x ?? []).SequenceEqual(y ?? [], StringComparer.Ordinal);

            return a.Kind == b.Kind && a.Origin == b.Origin && a.Enabled == b.Enabled &&
                   a.Module == b.Module && a.LogKind == b.LogKind && a.Path == b.Path &&
                   Same(a.Include, b.Include) && Same(a.Exclude, b.Exclude) && a.DeleteUploaded == b.DeleteUploaded &&
                   a.FingerprintLines == b.FingerprintLines && a.SkipHeaderLines == b.SkipHeaderLines &&
                   Same(a.Channels, b.Channels) && a.EventFilter == b.EventFilter && Same(a.Units, b.Units) &&
                   Same(a.IncludeNames, b.IncludeNames) && Same(a.ExcludeNames, b.ExcludeNames) &&
                   Same(a.IncludeImages, b.IncludeImages) && Same(a.ExcludeImages, b.ExcludeImages) &&
                   Same(a.IncludeLabels, b.IncludeLabels) && Same(a.ExcludeLabels, b.ExcludeLabels);
        }

        private static void CheckSource(LogSource source, bool isConvention, string key, Errors errors)
        {
            var named = source.Kind is LogSourceKind.Folder or LogSourceKind.WindowsEventLog or LogSourceKind.Journal;

            CheckModuleName(source.Module, $"{key}.module", errors, required: named && !isConvention);
            CheckModuleName(source.LogKind, $"{key}.logKind", errors, required: named && !isConvention);

            if (source.Kind != LogSourceKind.Folder &&
                (source.Path is not null || source.Include is not null || source.Exclude is not null || source.DeleteUploaded ||
                 source.FingerprintLines is not null || source.SkipHeaderLines is not null))
                errors.Add(key, "Path, masks, exclusions, deletion and fingerprint settings belong to a folder source.");

            if (source.Kind != LogSourceKind.WindowsEventLog && (source.Channels is not null || source.EventFilter is not null))
                errors.Add(key, "Channels and an event filter belong to a Windows Event Log source.");

            if (source.Kind != LogSourceKind.Journal && source.Units is not null)
                errors.Add(key, "Units belong to a journal source.");

            if (source.Kind != LogSourceKind.Containers && (source.IncludeNames ?? source.ExcludeNames ?? source.IncludeImages ??
                                                            source.ExcludeImages ?? source.IncludeLabels ?? source.ExcludeLabels) is not null)
                errors.Add(key, "Container filters belong to a containers source.");

            switch (source.Kind)
            {
                case LogSourceKind.Folder:
                    if (isConvention)
                    {
                        if (source.Path is not null)
                            errors.Add($"{key}.path", "The conventional root has no path to set: the agent knows it.");
                    }
                    else
                    {
                        CheckPath(source.Path, $"{key}.path", errors);

                        if (source.Include is not { Count: > 0 })
                            errors.Add($"{key}.include", "A folder source needs at least one file mask.");
                    }

                    // A folder under a Windows path is read only by Windows agents: its masks get the Windows rules. The
                    // conventional root is read by Linux and Windows agents alike: its masks keep the Linux rules, and its
                    // include names <module>/<kind>/<file>, the shape a Windows agent's stamp takes them from.
                    var windows = !isConvention && Host.WindowsPaths.LooksLikeWindows(source.Path);

                    CheckMasks(source.Include, $"{key}.include", errors, windows, conventionalRootInclude: isConvention);
                    CheckMasks(source.Exclude, $"{key}.exclude", errors, windows);

                    if (source.FingerprintLines is < 1 or > 100)
                        errors.Add($"{key}.fingerprintLines", "Between 1 and 100 lines.");

                    if (source.SkipHeaderLines is < 0 or > 100)
                        errors.Add($"{key}.skipHeaderLines", "Between 0 and 100 lines.");
                    break;

                case LogSourceKind.WindowsEventLog:
                    if (source.Channels is not { Count: > 0 })
                        errors.Add($"{key}.channels", "A Windows Event Log source needs at least one channel.");

                    CheckTexts(source.Channels, $"{key}.channels", 256, errors);

                    // Names, as Vector's source takes them: no pattern, nothing that could leave the name.
                    if (source.Channels?.FirstOrDefault(c => c is not null && Host.HostConfigurationSchema.CheckChannel(c) is not null) is { } badChannel)
                        errors.Add($"{key}.channels", $"'{badChannel}' is not a channel name: 1 to {Host.HostConfigurationSchema.MaxChannelLength} letters, digits, spaces, " +
                                                      "'.', '_', '-' or '/', starting and ending with no space; no wildcard.");

                    if (source.Channels is not null && source.Channels.Distinct(StringComparer.OrdinalIgnoreCase).Count() != source.Channels.Count)
                        errors.Add($"{key}.channels", "A channel is listed twice.");

                    // Plain XPath over the source's own channels; an XML query (<QueryList>) names channels of its own.
                    // CheckEventQuery refuses SECRET[ too: it is reported once, as everywhere else.
                    if (HasSecretReference(source.EventFilter))
                        errors.Add($"{key}.eventFilter", SecretReferenceProblem);
                    else if (source.EventFilter is not null && Host.HostConfigurationSchema.CheckEventQuery(source.EventFilter) is { } badQuery)
                        errors.Add($"{key}.eventFilter", badQuery.CapitalizeFirstChar() + ".");
                    break;

                case LogSourceKind.Journal:
                    if (source.Units is not { Count: > 0 })
                        errors.Add($"{key}.units", "A journal source needs at least one unit.");
                    else if (source.Units.Count > MaxListItems || source.Units.Any(u => u is null || !UnitRegex().IsMatch(u)))
                        errors.Add($"{key}.units", $"At most {MaxListItems} units, each 1 to 256 letters, digits or '@._:-\\'.");
                    break;

                case LogSourceKind.Containers:
                    CheckTexts(source.IncludeNames, $"{key}.includeNames", 256, errors);

                    // As the Linux agent's helper checks them: Vector takes a name as a prefix of the name or the id.
                    if (source.IncludeNames?.Any(n => Host.HostConfigurationSchema.CheckContainer(n) is not null) == true)
                        errors.Add($"{key}.includeNames", "Container names or name prefixes: letters, digits, '_', '.' or '-', starting with a letter or digit, " +
                                                          "up to 128, and not only the digits and letters a-f (that would also match container ids).");
                    CheckTexts(source.ExcludeNames, $"{key}.excludeNames", 256, errors);
                    CheckTexts(source.IncludeImages, $"{key}.includeImages", 512, errors);
                    CheckTexts(source.ExcludeImages, $"{key}.excludeImages", 512, errors);
                    CheckTexts(source.IncludeLabels, $"{key}.includeLabels", 512, errors);
                    CheckTexts(source.ExcludeLabels, $"{key}.excludeLabels", 512, errors);
                    break;

                default:
                    errors.Add($"{key}.kind", "Unknown source kind.");
                    break;
            }
        }


        /// <summary>
        /// The Windows Event Log channels of the sources in effect for a product: a channel may be in one source only
        /// (ADR-0026 point 16). Answers each channel that is in two sources, with the ids of both.
        /// </summary>
        public static IReadOnlyList<string> ChannelConflicts(IEnumerable<LogSource> effective)
        {
            var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var conflicts = new List<string>();

            foreach (var source in effective.Where(s => s.Enabled && s.Kind == LogSourceKind.WindowsEventLog))
                foreach (var channel in source.Channels ?? [])
                {
                    if (owners.TryGetValue(channel, out var other) && other != source.Id)
                        conflicts.Add($"The Windows Event Log channel '{channel}' is in the sources '{other}' and '{source.Id}'; a channel may be in one source only.");
                    else
                        owners[channel] = source.Id;
                }

            return conflicts;
        }


        /// <summary>Checks the rule set of a product type. <paramref name="classes"/>: the storage classes known, or null.</summary>
        public static void CheckRules(LogTypeRules rules, IReadOnlyCollection<string> classes, Errors errors)
        {
            var parsing = rules?.ParsingRules ?? [];

            if (parsing.Count > MaxRules)
                errors.Add("parsingRules", $"At most {MaxRules} rules.");
            else
            {
                var ids = new HashSet<string>(StringComparer.Ordinal);

                foreach (var (key, rule) in errors.Present(parsing, "parsingRules", "A rule must not be null."))
                    CheckParsingRule(rule, key, ids, errors);
            }

            CheckMaskingRules(rules?.MaskingRules, "maskingRules", errors);

            var routes = rules?.ClassRoutes ?? [];

            if (routes.Count > MaxClassRoutes)
                errors.Add("classRoutes", $"At most {MaxClassRoutes} routes.");
            else
                foreach (var (key, route) in errors.Present(routes, "classRoutes", "A route must not be null."))
                {
                    CheckGlob(route.Module, $"{key}.module", errors);
                    CheckGlob(route.Kind, $"{key}.kind", errors);
                    CheckClass(route.Class, $"{key}.class", classes, errors, required: true);
                }

            CheckClass(rules?.DefaultClass, "defaultClass", classes, errors, required: false);
        }

        public static void CheckMaskingRules(IReadOnlyList<LogMaskingRule> rules, string prefix, Errors errors)
        {
            rules ??= [];

            if (rules.Count > MaxMaskingRules)
            {
                errors.Add(prefix, $"At most {MaxMaskingRules} masking rules.");
                return;
            }

            var ids = new HashSet<string>(StringComparer.Ordinal);

            foreach (var (key, rule) in errors.Present(rules, prefix, "A rule must not be null."))
            {
                CheckRuleId(rule.Id, $"{key}.id", ids, errors);

                switch (rule.Kind)
                {
                    case LogMaskingKind.FixTags:
                        if (rule.Tags is not { Count: > 0 } || rule.Tags.Count > MaxListItems || rule.Tags.Any(t => t is < 1 or > 99999))
                            errors.Add($"{key}.tags", $"1 to {MaxListItems} FIX tag numbers between 1 and 99999.");
                        break;

                    case LogMaskingKind.JsonKeys:
                        if (rule.Keys is not { Count: > 0 } || rule.Keys.Count > MaxListItems || rule.Keys.Any(k => k is null || !JsonKeyRegex().IsMatch(k)))
                            errors.Add($"{key}.keys", $"1 to {MaxListItems} keys, each 1 to 64 letters, digits, '_', '.' or '-'.");
                        break;

                    case LogMaskingKind.Regex:
                        CheckPattern(rule.Pattern, $"{key}.pattern", errors);

                        if (rule.Replacement is null || rule.Replacement.Length > 200 || HasControl(rule.Replacement))
                            errors.Add($"{key}.replacement", "A replacement of at most 200 characters, no control characters.");

                        CheckNoSecretReference([rule.Replacement], $"{key}.replacement", errors);
                        break;

                    default:
                        errors.Add($"{key}.kind", "Unknown masking kind.");
                        break;
                }

                if (rule.Kind != LogMaskingKind.FixTags && rule.Tags is not null)
                    errors.Add($"{key}.tags", "Tags belong to a FIX masking rule.");

                if (rule.Kind != LogMaskingKind.JsonKeys && rule.Keys is not null)
                    errors.Add($"{key}.keys", "Keys belong to a JSON masking rule.");

                if (rule.Kind != LogMaskingKind.Regex && (rule.Pattern is not null || rule.Replacement is not null))
                    errors.Add($"{key}.pattern", "A pattern and a replacement belong to a regex masking rule.");
            }
        }

        private static void CheckParsingRule(LogParsingRule rule, string key, HashSet<string> ids, Errors errors)
        {
            CheckRuleId(rule.Id, $"{key}.id", ids, errors);
            CheckGlob(rule.Module, $"{key}.module", errors);
            CheckGlob(rule.Kind, $"{key}.kind", errors);

            var steps = rule.Steps ?? [];

            if (steps.Count == 0 || steps.Count > MaxSteps)
            {
                errors.Add($"{key}.steps", $"A rule has 1 to {MaxSteps} steps.");
                return;
            }

            // A rule reads the message, the stamped fields and what its earlier steps produced; never another field of
            // the source (a journald command line, event data, container labels), which the masking does not see.
            var produced = new HashSet<string>(StringComparer.Ordinal);
            var producesAny = false;

            foreach (var (stepKey, step) in errors.Present(steps, $"{key}.steps", "A step must not be null."))
            {
                CheckStep(step, stepKey, errors);

                foreach (var (field, member) in ReadsOf(step))
                    if (FieldNameRegex().IsMatch(field) && !producesAny && !produced.Contains(field) && !MayReadFromTheLine(field))
                        errors.Add($"{stepKey}.{member}", $"A rule reads the message, the fields that say whose line it is ({string.Join(", ", StampedFields.Order(StringComparer.Ordinal))}) " +
                                                          $"and the fields its earlier steps produced; '{field}' is none of them (other fields of the source are not read).");

                switch (step.Kind)
                {
                    case LogRuleStepKind.Parse when step.Parser == LogParser.Regex:
                        if (step.Pattern is not null)
                            produced.UnionWith(NamedGroupRegex().Matches(step.Pattern).Select(m => m.Groups[1].Value));
                        break;

                    case LogRuleStepKind.Parse:
                        producesAny = true;
                        break;

                    case LogRuleStepKind.Set or LogRuleStepKind.Rename or LogRuleStepKind.Convert when step.Field is not null:
                        produced.Add(step.Field);
                        break;
                }
            }
        }

        private static bool MayReadFromTheLine(string field) => field == LogVrlOptions.DefaultMessageField || StampedFields.Contains(field);

        /// <summary>The fields a step reads, with the member that names each (a parse step without a source reads the message).</summary>
        internal static IEnumerable<(string Field, string Member)> ReadsOf(LogRuleStep step)
        {
            var (field, member) = step?.Kind switch
            {
                LogRuleStepKind.Parse or LogRuleStepKind.Set or LogRuleStepKind.Rename or LogRuleStepKind.Timestamp => (step.Source, "source"),
                LogRuleStepKind.Convert or LogRuleStepKind.Drop => (step.Field, "field"),
                _ => (null, null),
            };

            if (field is not null)
                yield return (field, member);
        }

        private static void CheckStep(LogRuleStep step, string key, Errors errors)
        {
            switch (step.Kind)
            {
                case LogRuleStepKind.Parse:
                    CheckReadField(step.Source, $"{key}.source", errors, required: false);

                    if (step.Parser == LogParser.Regex)
                    {
                        if (CheckPattern(step.Pattern, $"{key}.pattern", errors))
                        {
                            var groups = NamedGroupRegex().Matches(step.Pattern).Select(m => m.Groups[1].Value).ToList();

                            if (groups.Count == 0)
                                errors.Add($"{key}.pattern", "The pattern names no group: each named group (?P<name>...) is a field of the line.");

                            foreach (var group in groups)
                                if (CheckWrittenField(group) is { } problem)
                                    errors.Add($"{key}.pattern", $"The group '{group}': {problem}");
                        }
                    }
                    else if (step.Parser is not (LogParser.Json or LogParser.Logfmt or LogParser.KeyValue))
                        errors.Add($"{key}.parser", "Unknown parser.");
                    else if (step.Pattern is not null)
                        errors.Add($"{key}.pattern", "A pattern belongs to the regex parser.");
                    break;

                case LogRuleStepKind.Set:
                    ReportWritten(step.Field, $"{key}.field", errors);

                    if (step.Table is not null)
                    {
                        if (step.Source is null)
                            errors.Add($"{key}.source", "A lookup needs the field it is keyed by.");

                        if (step.Table.Count == 0 || step.Table.Count > MaxTableEntries ||
                            step.Table.Any(p => p.Key is null || p.Value is null || p.Key.Length > 256 || p.Value.Length > 1000 || HasControl(p.Key) || HasControl(p.Value)))
                            errors.Add($"{key}.table", $"1 to {MaxTableEntries} entries; keys up to 256 and values up to 1000 characters, no control characters.");

                        CheckNoSecretReference(step.Table.Keys.Concat(step.Table.Values), $"{key}.table", errors);
                    }
                    else if ((step.Value is null) == (step.Source is null))
                        errors.Add($"{key}.value", "A set step takes a value or a source field (with a table for a lookup).");

                    CheckReadField(step.Source, $"{key}.source", errors, required: false);
                    CheckValue(step.Value, $"{key}.value", errors);
                    break;

                case LogRuleStepKind.Rename:
                    CheckReadField(step.Source, $"{key}.source", errors, required: true);

                    if (step.Source is not null && IsReserved(step.Source))
                        errors.Add($"{key}.source", $"The field '{step.Source}' cannot be renamed.");

                    // A rename onto itself would delete the field.
                    if (step.Source is not null && step.Source == step.Field)
                        errors.Add($"{key}.field", "A field cannot be renamed to itself.");

                    ReportWritten(step.Field, $"{key}.field", errors);
                    break;

                case LogRuleStepKind.Convert:
                    ReportWritten(step.Field, $"{key}.field", errors);

                    if (step.To is null || !ConvertTargets.Contains(step.To))
                        errors.Add($"{key}.to", $"One of: {string.Join(", ", ConvertTargets)}.");
                    break;

                case LogRuleStepKind.Timestamp:
                    CheckReadField(step.Source, $"{key}.source", errors, required: true);

                    if (string.IsNullOrEmpty(step.Format) || step.Format.Length > 100 || HasControl(step.Format))
                        errors.Add($"{key}.format", "A strptime format of at most 100 characters, for example %Y-%m-%d %H:%M:%S%.f.");

                    CheckNoSecretReference([step.Format], $"{key}.format", errors);
                    break;

                case LogRuleStepKind.Drop:
                    CheckReadField(step.Field, $"{key}.field", errors, required: true);

                    if (step.Values is not { Count: > 0 } || step.Values.Count > MaxListItems || step.Values.Any(v => v is null || v.Length > 256 || HasControl(v)))
                        errors.Add($"{key}.values", $"1 to {MaxListItems} values, each up to 256 characters.");

                    CheckNoSecretReference(step.Values, $"{key}.values", errors);
                    break;

                default:
                    errors.Add($"{key}.kind", "Unknown step kind.");
                    break;
            }
        }

        // A field a step writes: a flat name that is not reserved. Null: fine.
        private static string CheckWrittenField(string field)
        {
            if (field is null || !FieldNameRegex().IsMatch(field))
                return "a field name is 1 to 64 letters, digits or '_', starting with a letter or '_'.";

            if (StampedFields.Contains(ReservedForm(field)))
                return $"the field '{field}' says whose line it is: the host configuration sets it and no rule may.";

            if (IsReserved(field))
                return $"the field '{field}' is reserved and no rule may set it.";

            return null;
        }

        private static void ReportWritten(string field, string key, Errors errors)
        {
            if (CheckWrittenField(field) is { } problem)
                errors.Add(key, problem.CapitalizeFirstChar());
        }

        private static void CheckReadField(string field, string key, Errors errors, bool required)
        {
            if (field is null)
            {
                if (required)
                    errors.Add(key, "A field name is required.");
                return;
            }

            if (!FieldNameRegex().IsMatch(field))
                errors.Add(key, "A field name is 1 to 64 letters, digits or '_', starting with a letter or '_'.");
        }

        private static void CheckValue(string value, string key, Errors errors)
        {
            if (value is not null && (value.Length > 1000 || HasControl(value)))
                errors.Add(key, "A value of at most 1000 characters, no control characters.");

            CheckNoSecretReference([value], key, errors);
        }

        private static bool CheckPattern(string pattern, string key, Errors errors)
        {
            if (string.IsNullOrEmpty(pattern) || pattern.Length > MaxPatternLength || HasControl(pattern))
            {
                errors.Add(key, $"A pattern of 1 to {MaxPatternLength} characters, no control characters.");
                return false;
            }

            if (HasSecretReference(pattern))
            {
                errors.Add(key, SecretReferenceProblem);
                return false;
            }

            if (LogRegexBudget.Of(pattern).Problem is { } costly)
            {
                errors.Add(key, costly);
                return false;
            }

            return true;
        }

        /// <summary>
        /// The budget of the rules one host runs, the masking rules of all types and (at most) one product type: every
        /// regular expression in them is compiled by Vector on every host of the type. Checked on every save that changes
        /// one of them (<see cref="MaxHostRegexes"/>, <see cref="MaxHostPatternCharacters"/>, <see cref="MaxHostUnicodeWeight"/>),
        /// and the size of the transforms they make (<see cref="MaxHostRulesBytes"/>).
        /// </summary>
        public static void CheckHostRules(LogRuleSet rules, string key, Errors errors)
        {
            var patterns = (rules.GlobalMasking ?? []).Concat(rules.Types.SelectMany(t => t.MaskingRules ?? []))
                .Where(r => r?.Kind == LogMaskingKind.Regex).Select(r => r.Pattern)
                .Concat(rules.Types.SelectMany(t => t.ParsingRules ?? []).SelectMany(r => r?.Steps ?? [])
                    .Where(s => s?.Kind == LogRuleStepKind.Parse && s.Parser == LogParser.Regex).Select(s => s.Pattern))
                .Where(p => p is not null)
                .ToList();

            // The patterns generated for JSON-key masking: those of every rule, and those of every json, logfmt or
            // key-value parse step, which masks the fields it produces under the keys of all types and of its type.
            static IEnumerable<LogMaskingRule> KeyRules(IReadOnlyList<LogMaskingRule> masking) =>
                (masking ?? []).Where(r => r?.Kind == LogMaskingKind.JsonKeys && r.Keys is not null);

            foreach (var rule in KeyRules(rules.GlobalMasking).Concat(rules.Types.SelectMany(t => KeyRules(t.MaskingRules))))
                patterns.AddRange(LogVrlGenerator.JsonKeyMaskingPatterns(rule.Keys));

            foreach (var type in rules.Types)
            {
                var keys = KeyRules(rules.GlobalMasking).Concat(KeyRules(type.MaskingRules))
                    .SelectMany(r => r.Keys).Where(k => k is not null).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

                if (keys.Count == 0)
                    continue;

                var steps = (type.ParsingRules ?? []).SelectMany(r => r?.Steps ?? [])
                    .Count(s => s?.Kind == LogRuleStepKind.Parse && s.Parser is LogParser.Json or LogParser.Logfmt or LogParser.KeyValue);

                var ofStep = LogVrlGenerator.JsonKeyParsePatterns(keys);

                for (var i = 0; i < steps; i++)
                    patterns.AddRange(ofStep);
            }

            var host = rules.Types.Count == 1 ? $"A host of the product type '{rules.Types[0].Name}'" : "A host of a product without a type";

            if (patterns.Count > MaxHostRegexes)
                errors.Add(key, $"{host} would run {patterns.Count} regular expressions; at most {MaxHostRegexes} (the masking rules of all types count for every host).");

            var characters = patterns.Sum(p => (long)p.Length);

            if (characters > MaxHostPatternCharacters)
                errors.Add(key, $"{host} would run regular expressions of {characters} characters in all; at most {MaxHostPatternCharacters}.");

            var weight = patterns.Sum(p => (long)LogRegexBudget.Of(p).UnicodeWeight);

            if (weight > MaxHostUnicodeWeight)
                errors.Add(key, $"{host} would compile {weight} copies of Unicode classes (\\w, \\d, \\s, \\b, \\p{{..}}, '.', a negated class) in all; " +
                                $"at most {MaxHostUnicodeWeight}: use ASCII classes ([A-Za-z0-9_]) or (?-u).");

            // The transforms themselves, as the host configuration carries them (checked last: the generation needs
            // rules that pass the other checks).
            if (patterns.Count > MaxHostRegexes || characters > MaxHostPatternCharacters || weight > MaxHostUnicodeWeight)
                return;

            try
            {
                var size = Encoding.UTF8.GetByteCount(LogVrlGenerator.ToTransforms(LogVrlGenerator.All(rules, "in")).ToJsonString());

                if (size > MaxHostRulesBytes)
                    errors.Add(key, $"{host} would get transforms of {size / 1024} KiB; at most {MaxHostRulesBytes / 1024} KiB (lookup tables and JSON keys weigh most).");
            }
            catch (ArgumentException ex)
            {
                errors.Add(key, $"{host} would get rules that cannot be generated: {ex.Message}");
            }
        }

        // === The module-folder path (#2118) ===

        public const int MaxModules = 100;
        public const int MaxKindsPerModule = 50;

        // All kinds of a type's tree, and all module sources of a product (one per effective row of its module table and kind
        // of the row's module; ProductLogsService.ModuleSourcesProblem): at the agents' per-source sensor cap
        // (sensors::MAX_SOURCES), well under the configuration's MaxKnownSources and 16 MiB. An administrator's rows name each
        // module once, so they alone stay under it; a collector's rows (part 4) add one per kind and host, so every write that
        // adds sources (a report, the module table, the product's type, the type's tree) is checked against it.
        public const int MaxKinds = 100;

        // The rows collectors may report for one product (#2118, part 4): one per module and host. A report past it is
        // refused. MaxKinds bounds what the rows generate; this bounds the rows stored, those that generate nothing too (a
        // product without a type, a module without kinds).
        public const int MaxReportedModuleFolders = 200;
        public const int MaxParsings = 100;
        public const int MaxParsingNameLength = 64;

        /// <summary>
        /// A product's module table (#2118): each row a module name (as a collector names its module) and its log folder, an
        /// absolute Linux or Windows folder as a folder source takes it. Rows an administrator enters only; a module once.
        /// </summary>
        public static IReadOnlyList<LogModuleFolder> NormalizeModuleFolders(IReadOnlyList<LogModuleFolder> rows, Errors errors)
        {
            rows ??= [];

            if (rows.Count > MaxModules)
            {
                errors.Add("modules", $"At most {MaxModules} modules.");
                return rows;
            }

            var names = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<LogModuleFolder>(rows.Count);

            foreach (var (key, row) in errors.Present(rows, "modules", "A module folder must not be null."))
            {
                // A collector's row is the collector's to report (part 4), never written here.
                if (row.Origin != LogSourceOrigin.Administrator)
                    errors.Add($"{key}.origin", "A module folder a collector reported is changed by its next report, not written here.");

                CheckModuleName(row.Module, $"{key}.module", errors, required: true);

                if (row.Module is not null && !names.Add(row.Module))
                    errors.Add($"{key}.module", $"The module '{row.Module}' is listed twice.");

                CheckPath(row.Folder, $"{key}.folder", errors);

                result.Add(row with { Origin = LogSourceOrigin.Administrator, Host = null, DeclaredKinds = [] });
            }

            return result;
        }

        // The containers a product lists for its modules (#2118): as many as the modules of its table.
        public const int MaxModuleContainers = 100;

        /// <summary>
        /// The containers of a product's modules (#2118), entered by an administrator: each a module (as a module of the table
        /// is named), a container name or, with <see cref="LogModuleContainer.Prefix"/>, a name prefix, as the Linux agents
        /// take a container filter (<see cref="Host.HostConfigurationSchema.CheckContainer"/>: letters, digits, '_', '.' or
        /// '-', starting with a letter or digit, up to 128, not only hex digits). One container is read for one module: the
        /// same name twice, or a prefix that covers another entry's name (in the same module or another), is refused, naming
        /// both. A module that also has a folder, or whose type has no container category, is not refused. The answer keeps
        /// the order given; <see cref="LogModuleContainer.EnteredAt"/> is the server's to set (left as given here).
        /// </summary>
        public static IReadOnlyList<LogModuleContainer> NormalizeModuleContainers(IReadOnlyList<LogModuleContainer> containers, Errors errors)
        {
            containers ??= [];

            if (containers.Count > MaxModuleContainers)
            {
                errors.Add("containers", $"At most {MaxModuleContainers} containers.");
                return containers;
            }

            var result = new List<LogModuleContainer>(containers.Count);
            var keys = new List<string>(containers.Count);

            foreach (var (key, container) in errors.Present(containers, "containers", "A module container must not be null."))
            {
                CheckModuleName(container.Module, $"{key}.module", errors, required: true);

                if (container.Name is null)
                    errors.Add($"{key}.name", "A container name is required.");
                else if (HasSecretReference(container.Name))
                    errors.Add($"{key}.name", SecretReferenceProblem);
                else if (Host.HostConfigurationSchema.CheckContainer(container.Name) is not null)
                    errors.Add($"{key}.name", ContainerNameProblem);
                else
                {
                    // One container, one module: an earlier entry that names the same container, or whose prefix covers this
                    // one's name, or this one's prefix covers its name.
                    for (var i = 0; i < result.Count; i++)
                    {
                        var other = result[i];

                        if (other.Name is null || Host.HostConfigurationSchema.CheckContainer(other.Name) is not null)
                            continue;

                        if (other.Overlaps(container))
                        {
                            errors.Add($"{key}.name", $"{DescribeEntry(container)} of the module '{container.Module}' and {DescribeEntry(other)} of the module " +
                                                      $"'{other.Module}' ({keys[i]}) name the same containers: a container is read for one module.");
                            break;
                        }
                    }
                }

                result.Add(container);
                keys.Add(key);
            }

            return result;
        }

        /// <summary>
        /// A module's log folder a collector reported (#2118, part 4): the module as a collector names it, the folder as an
        /// administrator's row takes it (<see cref="NormalizeModuleFolders"/>), and the host, when the collector has a computer
        /// name, in the shape the agents compare (<see cref="IsHostName"/>). Unlike an administrator, a collector may not name
        /// the folder every product of a host shares (<see cref="Host.ConventionalFolder"/>). Returns the first problem, or null.
        /// </summary>
        public static string CheckReportedModuleFolder(string host, string module, string folder)
        {
            var errors = new Errors();

            if (host is not null && !IsHostName(host))
                errors.Add("computerName", "1 to 253 letters, digits, '.', '_' or '-', starting with a letter or digit.");

            CheckModuleName(module, "module", errors, required: true);
            CheckPath(folder, "folder", errors);

            return errors.Any ? errors.ToString() : Host.ConventionalFolder.Overlaps(folder) ? Host.ConventionalFolder.ReportRefused : null;
        }

        /// <summary>
        /// A host name as a generated source names the host that reported its folder (#2118, part 4), the agents' rule
        /// (<c>host_config::valid_host_name</c>): 1 to 253 of <c>A-Z a-z 0-9 . _ -</c>, starting with a letter or digit.
        /// </summary>
        public static bool IsHostName(string host) =>
            host is { Length: >= 1 and <= 253 } && char.IsAsciiLetterOrDigit(host[0]) && host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

        /// <summary>
        /// The tree of a product type (#2118): modules with their kinds (a name, a file mask relative to the module's folder,
        /// the parsing chosen by name) and the parsings (a name, the start of a record, VRL). A mask names files of the
        /// extensions the agents read on this path (<see cref="Host.HostConfigurationSchema.CheckLogFileMask"/>) and is valid
        /// on Linux and Windows hosts alike, since the module's folder decides the platform. The VRL is checked as the agents
        /// check it (the deny-list, its size, no <c>SECRET[</c>); whether it compiles is checked by <c>vector validate</c> on
        /// each host. A container category (<see cref="LogKindReadsFrom.Container"/>, server 3.46.18) has no mask to check;
        /// a module has at most one (key <c>modules[i].kinds[j].readsFrom</c>).
        /// </summary>
        public static void CheckTypeModules(IReadOnlyList<LogTypeModule> modules, IReadOnlyList<LogParsing> parsings, Errors errors)
        {
            modules ??= [];
            parsings ??= [];

            if (parsings.Count > MaxParsings)
                errors.Add("parsings", $"At most {MaxParsings} parsings.");

            var parsingNames = new HashSet<string>(StringComparer.Ordinal);

            foreach (var (key, parsing) in errors.Present(parsings.Take(MaxParsings), "parsings", "A parsing must not be null."))
            {
                if (string.IsNullOrEmpty(parsing.Name) || parsing.Name.Length > MaxParsingNameLength || parsing.Name.Trim() != parsing.Name || HasControl(parsing.Name))
                    errors.Add($"{key}.name", $"A name of 1 to {MaxParsingNameLength} characters, no surrounding spaces, no control characters.");
                else if (!parsingNames.Add(parsing.Name))
                    errors.Add($"{key}.name", $"The parsing '{parsing.Name}' is listed twice.");

                CheckNoSecretReference([parsing.Name], $"{key}.name", errors);

                if (parsing.StartPattern is not null && (parsing.StartPattern.Length is 0 or > MaxPatternLength || HasControl(parsing.StartPattern)))
                    errors.Add($"{key}.startPattern", $"A pattern of 1 to {MaxPatternLength} characters, no control characters.");

                CheckNoSecretReference([parsing.StartPattern], $"{key}.startPattern", errors);

                if (!string.IsNullOrEmpty(parsing.Vrl) && Host.HostConfigurationSchema.CheckVrl("VRL", parsing.Vrl) is { } badVrl)
                    errors.Add($"{key}.vrl", badVrl + ".");
            }

            if (modules.Count > MaxModules)
            {
                errors.Add("modules", $"At most {MaxModules} modules.");
                return;
            }

            if (modules.Sum(m => m?.Kinds?.Count ?? 0) > MaxKinds)
            {
                errors.Add("modules", $"At most {MaxKinds} kinds in all modules of a type.");
                return;
            }

            var moduleNames = new HashSet<string>(StringComparer.Ordinal);
            var defaults = new List<(string Key, LogModuleContainer Default)>();
            string systemModule = null;

            foreach (var (key, module) in errors.Present(modules, "modules", "A module must not be null."))
            {
                CheckModuleName(module.Name, $"{key}.name", errors, required: true);

                if (module.Name is not null && !moduleNames.Add(module.Name))
                    errors.Add($"{key}.name", $"The module '{module.Name}' is listed twice.");

                var kinds = module.Kinds ?? [];

                if (kinds.Count > MaxKindsPerModule)
                {
                    errors.Add($"{key}.kinds", $"At most {MaxKindsPerModule} kinds of a module.");
                    continue;
                }

                var kindNames = new HashSet<string>(StringComparer.Ordinal);
                LogTypeKind containerKind = null;

                if (kinds.Any(k => k is { ReadsSystemLog: true }) && (kinds.Count > 1 || !string.IsNullOrEmpty(module.Folder) || module.DefaultContainer is not null))
                    errors.Add($"{key}.kinds", $"The module '{module.Name}' reads the computer's own log: it has no other category, no folder and no container.");

                foreach (var (kindKey, kind) in errors.Present(kinds, $"{key}.kinds", "A kind must not be null."))
                {
                    CheckModuleName(kind.Name, $"{kindKey}.name", errors, required: true);

                    if (kind.Name is not null && !kindNames.Add(kind.Name))
                        errors.Add($"{kindKey}.name", $"The kind '{kind.Name}' is listed twice in the module.");

                    // A container category has no mask (one given is not read): it reads the module's containers each product
                    // lists. Two of one module would read the same containers and store each line twice.
                    if (!Enum.IsDefined(kind.ReadsFrom))
                        errors.Add($"{kindKey}.readsFrom", "A category reads files, a container or the system log.");
                    else if (kind.ReadsSystemLog)
                    {
                        // One of a type: two would store every line of the computer's log twice.
                        if (systemModule is not null)
                            errors.Add($"{kindKey}.readsFrom", $"The module '{systemModule}' reads the system log already: it is read once.");
                        else
                            systemModule = module.Name ?? string.Empty;

                        if (kind.Parsing is not null)
                            errors.Add($"{kindKey}.parsing", "The system log has no parsing of its own: its time and level are known.");
                    }
                    else if (kind.ReadsFiles)
                        CheckKindMask(kind.Mask, $"{kindKey}.mask", errors);
                    else if (containerKind is not null)
                        errors.Add($"{kindKey}.readsFrom", $"The module '{module.Name}' has two container categories, '{containerKind.Name}' and '{kind.Name}': " +
                                                           "both would read the module's containers and store each line twice. A module has at most one.");
                    else
                        containerKind = kind;

                    if (kind.Parsing is not null && !parsingNames.Contains(kind.Parsing))
                        errors.Add($"{kindKey}.parsing", $"There is no parsing '{kind.Parsing}' in the type.");
                }

                // A module reads its folder or its containers, never both (#2118, mockup v4). The folder is relative to the
                // one the module reports (owner decision 2026-12-18): a template never holds an absolute path.
                if (!string.IsNullOrEmpty(module.Folder))
                {
                    if (containerKind is not null)
                        errors.Add($"{key}.folder", $"The module '{module.Name}' reads a container: it has no folder.");
                    else
                        CheckSubFolder(module.Folder, $"{key}.folder", errors);
                }

                if (module.DefaultContainer is { } container &&
                    CheckDefaultContainer(module, container, containerKind is not null, $"{key}.defaultContainer", errors) is { } checkedDefault)
                {
                    // One container, one module, among the defaults too: they are read together on every product that lists
                    // no containers of its own for those modules.
                    foreach (var (otherKey, other) in defaults)
                        if (checkedDefault.Overlaps(other))
                        {
                            errors.Add($"{key}.defaultContainer.name", $"The default container {DescribeEntry(checkedDefault)} of the module '{module.Name}' and " +
                                                                        $"{DescribeEntry(other)} of the module '{other.Module}' ({otherKey}) name the same containers: " +
                                                                        "a container is read for one module.");
                            break;
                        }

                    defaults.Add(($"{key}.defaultContainer", checkedDefault));
                }
            }
        }

        /// <summary>
        /// The default container of a module of a type (#2118, server 3.46.20): only beside a container category of the module;
        /// the name as a product's module container's (<see cref="NormalizeModuleContainers"/>). The checked default as an
        /// entry of the module, or null when it is refused.
        /// </summary>
        private static LogModuleContainer CheckDefaultContainer(LogTypeModule module, LogDefaultContainer container, bool hasContainerCategory, string key, Errors errors)
        {
            var refused = false;

            void Refuse(string at, string message)
            {
                errors.Add(at, message);
                refused = true;
            }

            if (!hasContainerCategory)
                Refuse(key, $"The module '{module.Name}' has no container category: only a module that reads containers has a default container.");

            if (container.Name is null)
                Refuse($"{key}.name", "A container name is required.");
            else if (HasSecretReference(container.Name))
                Refuse($"{key}.name", SecretReferenceProblem);
            else if (Host.HostConfigurationSchema.CheckContainer(container.Name) is not null)
                Refuse($"{key}.name", ContainerNameProblem);

            return refused ? null : new LogModuleContainer { Module = module.Name, Name = container.Name, Prefix = container.Prefix };
        }

        /// <summary>A module container as a message names it: the container, or the names starting with a prefix.</summary>
        public static string DescribeEntry(LogModuleContainer c) => c.Prefix ? $"the names starting with '{c.Name}'" : $"the container '{c.Name}'";

        private const string ContainerNameProblem = "A container name (or name prefix): letters, digits, '_', '.' or '-', starting with a letter or digit, up to 128, " +
                                                    "and not only the digits and letters a-f (that would also match container ids).";

        // === Declared kinds switched off on a type (#2118, part 5e) ===

        // The pairs a type keeps: as many as the kinds of its tree. A pair for a kind no product declares now is kept.
        public const int MaxSwitchedOffKinds = MaxKinds;

        /// <summary>
        /// The declared kinds switched off on a type (#2118, part 5e): at most <see cref="MaxSwitchedOffKinds"/> pairs, each a
        /// module and a kind named as a module and a kind of the tree are, none listed twice. Keys
        /// <c>switchedOffKinds[i].module</c> and <c>switchedOffKinds[i].kind</c>.
        /// </summary>
        public static void CheckSwitchedOffKinds(IReadOnlyList<LogSwitchedOffKind> kinds, Errors errors)
        {
            kinds ??= [];

            if (kinds.Count > MaxSwitchedOffKinds)
            {
                errors.Add("switchedOffKinds", $"At most {MaxSwitchedOffKinds} switched-off kinds.");
                return;
            }

            var pairs = new HashSet<(string, string)>();

            foreach (var (key, kind) in errors.Present(kinds, "switchedOffKinds", "A switched-off kind must not be null."))
            {
                CheckModuleName(kind.Module, $"{key}.module", errors, required: true);
                CheckModuleName(kind.Kind, $"{key}.kind", errors, required: true);

                if (kind.Module is not null && kind.Kind is not null && !pairs.Add((kind.Module, kind.Kind)))
                    errors.Add(key, $"The kind '{kind.Kind}' of the module '{kind.Module}' is listed twice.");
            }
        }

        // === Declared kinds (#2118, part 5a) ===

        // The kinds a module declares with one report are at most MaxKindsPerModule, the kinds of a module of a type's tree.
        // The kinds the collectors' rows of one product hold are at most MaxDeclaredKinds, and their text (names, masks,
        // start patterns and VRL, in UTF-8) at most MaxDeclaredKindBytes: the product's row is written whole on every change,
        // and a VRL alone may take 64 KiB. The byte cap is approximate: it counts the UTF-8 of the texts, while the row is
        // stored as JSON, whose escapes (a quote, a backslash, a non-ASCII character as \uXXXX) and member names take more.
        // A report past one of them keeps its folder: its kinds are left out and the row has none
        // (ProductLogsService.ReportModuleFolder). No cap on declared kinds refuses the folder.
        public const int MaxDeclaredKinds = 500;
        public const int MaxDeclaredKindBytes = 1024 * 1024;

        /// <summary>
        /// The kinds a module declared with its log folder report (#2118, part 5a), each checked as an administrator's kind
        /// of a type's tree and its parsing are (<see cref="CheckTypeModules"/>): the name as a kind's name, once per report;
        /// the mask relative to the module's folder, valid on Linux and Windows, naming <c>.log</c> or <c>.csv</c> files; the
        /// start pattern of 1 to <see cref="MaxPatternLength"/> characters without control characters or <c>SECRET[</c>; the
        /// VRL without a denied function, at most 64 KiB, without <c>SECRET[</c>. The start pattern is also read as the
        /// regular expressions of the parsing rules are (<see cref="LogRegexBudget"/>: a group left open or closed twice,
        /// look-around, a lone '\', the cost budget), since a collector, not an administrator, wrote it. Returns the kinds
        /// that pass, in their order (an empty VRL is none); each kind refused is named in <paramref name="refused"/> under
        /// <c>kinds[i]</c> and left out alone. The count is the caller's to check (<see cref="MaxKindsPerModule"/>).
        /// </summary>
        public static IReadOnlyList<LogDeclaredKind> CheckDeclaredKinds(IReadOnlyList<LogDeclaredKind> kinds, Errors refused)
        {
            var taken = new List<LogDeclaredKind>();
            var names = new HashSet<string>(StringComparer.Ordinal);

            foreach (var (key, kind) in refused.Present(kinds, "kinds", "A kind must not be null."))
            {
                var errors = new Errors();

                CheckModuleName(kind.Name, $"{key}.name", errors, required: true);

                if (kind.Name is not null && !names.Add(kind.Name))
                    errors.Add($"{key}.name", $"The kind '{kind.Name}' is declared twice in the report.");

                CheckKindMask(kind.Mask, $"{key}.mask", errors);

                if (kind.StartPattern is not null)
                    CheckPattern(kind.StartPattern, $"{key}.startPattern", errors);

                if (!string.IsNullOrEmpty(kind.Vrl) && Host.HostConfigurationSchema.CheckVrl("VRL", kind.Vrl) is { } badVrl)
                    errors.Add($"{key}.vrl", badVrl + ".");

                if (errors.Any)
                {
                    refused.AddAll(errors);
                    continue;
                }

                taken.Add(kind with { Vrl = string.IsNullOrEmpty(kind.Vrl) ? null : kind.Vrl });
            }

            return taken;
        }

        /// <summary>The size <see cref="MaxDeclaredKindBytes"/> counts: the UTF-8 bytes of a declared kind's texts, not its stored JSON (approximate).</summary>
        public static long DeclaredKindBytes(LogDeclaredKind kind) =>
            kind is null ? 0 : (long)Encoding.UTF8.GetByteCount(kind.Name ?? "") + Encoding.UTF8.GetByteCount(kind.Mask ?? "") +
                               Encoding.UTF8.GetByteCount(kind.StartPattern ?? "") + Encoding.UTF8.GetByteCount(kind.Vrl ?? "");

        // A kind's mask: relative to the module's folder, valid on Linux and Windows, naming log files only.
        private static void CheckKindMask(string mask, string key, Errors errors)
        {
            if (string.IsNullOrEmpty(mask))
            {
                errors.Add(key, "A file mask is required (* Info.log, Core\\*.log).");
                return;
            }

            var linux = new Errors();

            CheckMasks([mask], key, linux, windows: false);

            if (linux.Any)
            {
                errors.AddAll(linux);
                return;
            }

            if (Host.WindowsPaths.CheckMask(mask) is { } windows)
                errors.Add(key, $"The mask on Windows: {windows}.");
            else if (Host.HostConfigurationSchema.CheckLogFileMask(mask) is { } notLog)
                errors.Add(key, notLog.CapitalizeFirstChar() + ".");
        }

        private static void CheckRuleId(string id, string key, HashSet<string> ids, Errors errors)
        {
            if (id is not null)
                CheckId(id, key, ids, "rule", errors);
        }

        private static void CheckId(string id, string key, HashSet<string> ids, string what, Errors errors)
        {
            if (!SourceIdRegex().IsMatch(id))
                errors.Add(key, "The id must be 1 to 128 letters, digits, '_', '.', ':' or '-'.");
            else if (!ids.Add(id))
                errors.Add(key, $"The id '{id}' is used by another {what} of the list.");
        }

        private static void CheckGlob(string glob, string key, Errors errors)
        {
            if (glob is null || !GlobRegex().IsMatch(glob))
                errors.Add(key, "A name or a glob of 1 to 64 letters, digits, '.', '_', '-', '*' or '?'.");
        }

        private static void CheckClass(string name, string key, IReadOnlyCollection<string> classes, Errors errors, bool required)
        {
            if (name is null)
            {
                if (required)
                    errors.Add(key, "A storage class is required.");
                return;
            }

            if (!ClassNameRegex().IsMatch(name))
                errors.Add(key, "A storage class name is 1 to 32 lowercase letters, digits, '_' or '-'.");
            else if (classes is { Count: > 0 } && !classes.Contains(name))
                errors.Add(key, $"The storage class '{name}' is not one of the store's: {string.Join(", ", classes)}.");
        }

        private static void CheckModuleName(string name, string key, Errors errors, bool required)
        {
            if (name is null)
            {
                if (required)
                    errors.Add(key, "Required for a source outside the conventional root: the name its lines are stored under.");
                return;
            }

            if (!ModuleNameRegex().IsMatch(name))
                errors.Add(key, "1 to 64 letters, digits, '.', '_' or '-', starting with a letter or digit.");
        }

        /// <summary>
        /// A template module's folder (#2118, owner decision 2026-12-18): a folder inside the one the module reports, as
        /// <c>logs</c> or <c>logs/app</c>, with '/' between its parts; empty is the reported folder itself.
        /// </summary>
        public static string CheckSubFolder(string folder)
        {
            if (string.IsNullOrEmpty(folder))
                return null;

            if (folder.Length > MaxSubFolderLength || HasControl(folder))
                return $"A folder of at most {MaxSubFolderLength} characters, no control characters.";

            if (folder.StartsWith('/') || folder.StartsWith('\\') || folder.StartsWith('~') || folder.Contains(':'))
                return "A folder inside the one the module reports (logs or logs/app), not an absolute path.";

            if (folder.IndexOfAny(['*', '?']) >= 0)
                return "The folder names one folder; file masks go to each source.";

            if (folder.IndexOfAny(['<', '>', '"', '|', '\\']) >= 0)
                return "The folder must not contain < > \" | or \\: write its parts with '/'.";

            if (folder.Split('/').Any(part => part is "" or "." or ".."))
                return "The folder must not contain '.', '..' or empty parts.";

            if (folder.Split('/').Any(part => part.Trim() != part))
                return "The folder must not have spaces around its parts.";

            if (folder.Contains("SECRET[", StringComparison.Ordinal))
                return "The folder must not contain SECRET[.";

            return Host.HostConfigurationSchema.CheckPlainName(folder) is { } notPlain ? notPlain.CapitalizeFirstChar() + "." : null;
        }

        /// <summary>The longest folder of a template's module (<see cref="CheckSubFolder(string)"/>).</summary>
        public const int MaxSubFolderLength = 512;

        private static void CheckSubFolder(string folder, string key, Errors errors)
        {
            if (CheckSubFolder(folder) is { } problem)
                errors.Add(key, problem);
        }

        private static void CheckPath(string path, string key, Errors errors)
        {
            if (string.IsNullOrEmpty(path) || path.Length > 1024 || HasControl(path))
            {
                errors.Add(key, "A path of 1 to 1024 characters, no control characters.");
                return;
            }

            CheckNoSecretReference([path], key, errors);

            if (Host.WindowsPaths.LooksLikeWindows(path))
            {
                if (Host.WindowsPaths.CheckFolder(path) is { } problem)
                    errors.Add(key, $"A Windows folder: {problem}.");

                return;
            }

            if (!path.StartsWith('/'))
                errors.Add(key, "An absolute path (/var/log/app or C:\\Logs\\App).");
            else if (Host.HostConfigurationSchema.CheckPlainName(path) is { } notPlain)
                errors.Add(key, $"A Linux folder: {notPlain}.");
            else if (path.IndexOfAny(['*', '?']) >= 0)
                errors.Add(key, "The path names a folder; file masks go to 'include'.");
            else if (path.Split('/', '\\').Any(part => part is "." or ".."))
                errors.Add(key, "The path must not contain '.' or '..' parts.");
            else if (path.TrimEnd('/').Split('/').Skip(1).Any(part => part.Length == 0))
                errors.Add(key, "The path must not contain an empty part ('//').");
        }

        private static void CheckMasks(IReadOnlyList<string> masks, string key, Errors errors, bool windows, bool conventionalRootInclude = false)
        {
            if (masks is null)
                return;

            if (masks.Count > MaxListItems)
                errors.Add(key, $"At most {MaxListItems} masks.");
            else if (windows && masks.FirstOrDefault(m => m is not null && Host.WindowsPaths.CheckMask(m) is not null) is { } badMask)
                errors.Add(key, $"The mask '{badMask}' on Windows: {Host.WindowsPaths.CheckMask(badMask)}.");
            else if (masks.Any(m => string.IsNullOrEmpty(m) || m.Length > 256 || HasControl(m) || m.StartsWith('/') || m.Contains(':') ||
                                    m.Split('/', '\\').Any(Host.HostConfigurationSchema.IsRefusedPatternPart)))
                errors.Add(key, "Masks relative to the folder (*.log, Archives/*.txt), up to 256 characters: no absolute path, no empty, '.' or '..' part, " +
                                "no wildcard in a part that starts with '.' (it would match '..').");
            else if (masks.FirstOrDefault(m => Host.HostConfigurationSchema.CheckPlainName(m) is not null) is { } notPlain)
                errors.Add(key, $"The mask '{notPlain}': {Host.HostConfigurationSchema.CheckPlainName(notPlain)}.");
            else if (conventionalRootInclude && masks.FirstOrDefault(m => !Host.HostConfigurationComposer.IsConventionalRootInclude(m)) is { } badShape)
                errors.Add(key, $"The mask '{badShape}' of the conventional root names <module>/<kind>/<file>: three parts, no '**' " +
                                "(a Windows agent takes the module and the kind from the two parts before the file name).");

            CheckNoSecretReference(masks, key, errors);
        }

        private static void CheckTexts(IReadOnlyList<string> texts, string key, int maxLength, Errors errors)
        {
            if (texts is null)
                return;

            if (texts.Count > MaxListItems || texts.Any(t => string.IsNullOrEmpty(t) || t.Length > maxLength || HasControl(t)))
                errors.Add(key, $"At most {MaxListItems} items, each 1 to {maxLength} characters, no control characters.");

            CheckNoSecretReference(texts, key, errors);
        }

        private static void CheckNoSecretReference(IEnumerable<string> texts, string key, Errors errors)
        {
            if (texts is not null && texts.Any(HasSecretReference))
                errors.Add(key, SecretReferenceProblem);
        }

        private static bool HasControl(string text) =>
            text.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029' ||
                          c >= '\u202A' && c <= '\u202E' || c >= '\u2066' && c <= '\u2069');


        /// <summary>Field-keyed error messages, the management area's validation shape.</summary>
        public sealed class Errors
        {
            private readonly Dictionary<string, List<string>> _map = new(StringComparer.Ordinal);

            public bool Any => _map.Count > 0;

            public void Add(string key, string message)
            {
                var list = _map.GetOrAdd(key);

                if (!list.Contains(message))
                    list.Add(message);
            }

            public void AddAll(Errors other)
            {
                foreach (var (key, messages) in other._map)
                    foreach (var message in messages)
                        Add(key, message);
            }

            /// <summary>
            /// The items of a list that are there, each with its key (<c>prefix[i]</c>). A null item is reported under its key
            /// when the enumeration reaches it, so the messages keep the order of the list: enumerate it once.
            /// </summary>
            public IEnumerable<(string Key, T Item)> Present<T>(IEnumerable<T> items, string prefix, string nullMessage) where T : class
            {
                var index = 0;

                foreach (var item in items ?? [])
                {
                    var key = $"{prefix}[{index++}]";

                    if (item is null)
                        Add(key, nullMessage);
                    else
                        yield return (key, item);
                }
            }

            public IDictionary<string, string[]> ToDictionary() => _map.ToDictionary(p => p.Key, p => p.Value.ToArray());

            public override string ToString() => string.Join("; ", _map.Select(p => $"{p.Key}: {string.Join(" ", p.Value)}"));
        }
    }
}
