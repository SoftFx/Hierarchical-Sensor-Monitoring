using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using HSMServer.Core.ProductLogs;

namespace HSMServer.Core.LogSensors
{
    /// <summary>
    /// The RE2 patterns of the credentials check (#2041, decision 20 and owner decision 2): a line still looks like it holds
    /// a credential after the masking rules when
    /// <list type="bullet">
    /// <item>a JSON key of the fixed list or of a masking rule's keys, at any escape depth, holds a string of 6 or more
    /// characters that is not a placeholder (<c>***</c>, <c>&lt;masked&gt;</c>, <c>null</c>, a literal a regex masking rule writes);</item>
    /// <item>or a FIX logon message (35=A or 35=BE) carries tag 554 or 925, or a tag of a FIX masking rule, with a value that
    /// does not start like a mask.</item>
    /// </list>
    /// <c>key=value</c> outside JSON is not counted. The store runs these patterns (Go's RE2); the server never sees a
    /// matched value: the query only counts lines. The same text is used by the tests against .NET's engine, which reads
    /// these constructs alike, and by the integration tests against the store itself.
    /// </summary>
    public sealed partial class CredentialPatterns
    {
        public const string CredentialField = "hsm_cred";
        public const string FixField = "hsm_fix";

        // The key list of the plan, any case, with an optional x-/x_ prefix.
        public const string FixedKeys =
            "(?:x[_-]?)?(?:pass(?:word|wd|phrase)|(?:client[_-]?|api[_-]?|app[_-]?)?secret|secret[_-]?key|api[_-]?key|access[_-]?key|private[_-]?key|" +
            "(?:api|access|refresh|id|auth|session|bearer)[_-]?token|token|signature)";

        // Whitespace between a key, its colon and its value, also as the escapes of JSON written in a string.
        public const string Space = @"(?:\s|\\[nrt])*";

        // A FIX field separator: SOH, '|', ';' or whitespace, and SOH as printed (^A) or escaped in JSON (\u0001).
        public const string Separator = @"(?:[\x01|;\s]|\^A|\\u0001)";

        public static readonly IReadOnlyList<int> FixedTags = [554, 925];

        // A value that is a mask, not a credential: the whole value a placeholder, or the value holding a mask's mark.
        public const string FixedPlaceholders =
            @"^(?:\*+|x+|#+|-+|\.+|null|nil|none|undefined|empty|n/?a|redacted|masked|hidden|removed|omitted|<[^>]*>|\[[^\]]*\]|\(\w*\)|\$\{[^}]*\}|\{\{.*\}\}|%[sdv])$" +
            @"|\*\*\*|redacted|masked";

        public const int MinimumLiteral = 3;


        public CredentialPatterns(IEnumerable<string> extraKeys, IEnumerable<int> extraTags, IEnumerable<string> placeholderLiterals)
        {
            ExtraKeys = [.. (extraKeys ?? []).Where(k => !string.IsNullOrEmpty(k)).Select(k => k.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
            ExtraTags = [.. (extraTags ?? []).Where(t => !FixedTags.Contains(t) && t > 0).Distinct().Order()];
            Literals = [.. (placeholderLiterals ?? []).Where(l => l is { Length: >= MinimumLiteral }).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

            var keys = ExtraKeys.Count == 0 ? FixedKeys : FixedKeys + "|" + string.Join("|", ExtraKeys.Select(Escape));

            Keys = "(?i:" + keys + ")";
            Json = @"\\*""" + Keys + @"\\*""" + Space + ":" + Space + @"\\*""(?P<" + CredentialField + @">[^""\\\s*][^""\\]{5,})";
            FixContext = "(?m)(?:^|" + Separator + ")35=(?:A|BE)(?:" + Separator + "|$)";
            Fix = "(?m)(?:^|" + Separator + ")(?:" + string.Join("|", FixedTags.Concat(ExtraTags).Select(t => t.ToString(CultureInfo.InvariantCulture))) +
                  @")=(?P<" + FixField + @">[^\x01|;\s*\\^<\[])";
            Placeholder = "(?i)" + FixedPlaceholders + string.Concat(Literals.Select(l => "|" + Escape(l)));
        }


        /// <summary>The patterns with nothing from the masking rules.</summary>
        public static CredentialPatterns Default { get; } = new([], [], []);


        public IReadOnlyList<string> ExtraKeys { get; }

        public IReadOnlyList<int> ExtraTags { get; }

        public IReadOnlyList<string> Literals { get; }

        public string Keys { get; }

        /// <summary>A credential key and its string value, at any escape depth; the value in the group hsm_cred.</summary>
        public string Json { get; }

        /// <summary>A FIX logon message: 35=A or 35=BE between separators.</summary>
        public string FixContext { get; }

        /// <summary>A password tag with the first character of an unmasked value in the group hsm_fix.</summary>
        public string Fix { get; }

        /// <summary>Run on the captured value: a match makes it a mask, not a credential.</summary>
        public string Placeholder { get; }


        /// <summary>
        /// The patterns over the masking rules in force (of all types and of every type): their JSON keys and FIX tags are
        /// checked too, and the literal text their regex rules write is a placeholder.
        /// </summary>
        public static CredentialPatterns From(IEnumerable<LogMaskingRule> rules)
        {
            var list = (rules ?? []).Where(r => r is not null).ToList();

            return new CredentialPatterns(
                list.Where(r => r.Kind == LogMaskingKind.JsonKeys).SelectMany(r => r.Keys ?? []),
                list.Where(r => r.Kind == LogMaskingKind.FixTags).SelectMany(r => r.Tags ?? []),
                list.Where(r => r.Kind == LogMaskingKind.Regex).SelectMany(r => LiteralsOf(r.Replacement)));
        }

        /// <summary>
        /// The literal runs of a regex rule's replacement: the text between its group references (<c>$1</c>, <c>${1}</c>,
        /// <c>$name</c>, <c>${name}</c>), <c>$$</c> read as <c>$</c>, trimmed, each of 3 or more characters.
        /// </summary>
        public static IEnumerable<string> LiteralsOf(string replacement)
        {
            if (string.IsNullOrEmpty(replacement))
                yield break;

            foreach (var part in ReferenceRegex().Split(replacement.Replace("$$", "\u0000")))
            {
                var literal = part.Replace("\u0000", "$").Trim();

                if (literal.Length >= MinimumLiteral)
                    yield return literal;
            }
        }

        /// <summary>
        /// A literal for RE2: ASCII punctuation escaped with a backslash (RE2 accepts that for every punctuation character),
        /// control characters as <c>\xHH</c>, everything else as it is.
        /// </summary>
        public static string Escape(string text)
        {
            var escaped = new StringBuilder(text.Length * 2);

            foreach (var c in text)
            {
                if (char.IsAsciiLetterOrDigit(c) || c is ' ' or '_' or > '~')
                    escaped.Append(c);
                else if (c < ' ' || c == '\u007f')
                    escaped.Append("\\x").Append(((int)c).ToString("x2", CultureInfo.InvariantCulture));
                else
                    escaped.Append('\\').Append(c);
            }

            return escaped.ToString();
        }


        [GeneratedRegex(@"\$\{[^}]*\}|\$[A-Za-z0-9_]+")]
        private static partial Regex ReferenceRegex();
    }
}
