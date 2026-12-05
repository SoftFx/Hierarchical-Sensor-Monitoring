using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace HSMServer.Core.ProductLogs.Preview
{
    /// <summary>
    /// A pattern written for Vector's engine (Rust's regex crate), compiled by .NET for the rules preview (#2043, D2). The
    /// pattern is translated where the dialects spell the same thing differently, and refused where .NET would read it
    /// differently and no translation keeps the meaning (a refusal is answered per rule, never as a server error):
    /// <list type="bullet">
    /// <item><c>(?P&lt;name&gt;</c> becomes <c>(?&lt;name&gt;</c>; a name used twice is refused (Rust refuses it, .NET merges).</item>
    /// <item><c>$</c> outside multi-line mode is the end of the text in Rust (.NET's also matches before a final line break): <c>\z</c>.</item>
    /// <item><c>\pL</c> becomes <c>\p{L}</c>; <c>\x{..}</c>, <c>\u{..}</c> and <c>\U..</c> of a character up to U+FFFF become <c>\uHHHH</c>.</item>
    /// <item>Inside <c>(?-u)</c> the classes <c>\d \w \s</c> become their ASCII ranges.</item>
    /// <item>POSIX classes (<c>[[:alpha:]]</c>) become their ASCII ranges; .NET would read them as a set of characters.</item>
    /// <item>Refused: a nested class or a class set operation (<c>&amp;&amp; -- ~~</c>), <c>\&lt; \&gt; \b{..}</c>, <c>\Z \G \e \c</c>
    /// and a digit after a backslash (Rust has none of them or reads them otherwise), the flags <c>x U R</c>, an astral
    /// character escape; and, as Vector refuses them, <c>.</c>, a negated class and <c>\D \W \S</c> under <c>(?-u)</c>.</item>
    /// </list>
    /// What remains is approximate and documented: .NET matches UTF-16 code units (Rust matches characters, so <c>.</c>
    /// differs on a character beyond U+FFFF), its Unicode classes and case folding differ in a few characters, and under
    /// <c>(?-u)</c> <c>.</c> and <c>\b</c> stay Unicode. Lookaround, backreferences and atomic groups pass through and are
    /// refused by .NET's non-backtracking engine, as Rust refuses them.
    /// </summary>
    public static class RustRegex
    {
        /// <summary>The longest a single match may run (the preview's own bound on a pattern).</summary>
        public static readonly TimeSpan DefaultMatchTimeout = TimeSpan.FromMilliseconds(250);


        /// <summary>A translated pattern and the order of its capture groups as Rust numbers them (null: unnamed).</summary>
        public sealed record Translation(string Pattern, IReadOnlyList<string> Captures);


        /// <summary>A compiled pattern: the .NET regex and the Rust numbering of its groups, for replacements.</summary>
        public sealed class Compiled
        {
            private readonly int[] _netNumbers;


            internal Compiled(Regex regex, Translation translation)
            {
                Regex = regex;

                // .NET numbers its unnamed groups first and its named ones after them; Rust numbers every group by the
                // position of its opening parenthesis.
                _netNumbers = new int[translation.Captures.Count + 1];

                var unnamed = 0;

                for (var i = 0; i < translation.Captures.Count; i++)
                    _netNumbers[i + 1] = translation.Captures[i] is { } name ? regex.GroupNumberFromName(name) : ++unnamed;
            }


            public Regex Regex { get; }


            /// <summary>Group <paramref name="rustNumber"/> as Rust numbers it, or null when the pattern has none such.</summary>
            public Group GroupByRustNumber(Match match, int rustNumber) =>
                rustNumber == 0 ? match.Groups[0] : rustNumber < _netNumbers.Length ? match.Groups[_netNumbers[rustNumber]] : null;

            /// <summary>
            /// The replacement text of a match as Rust's <c>replace_all</c> expands it: <c>$$</c> is a dollar sign,
            /// <c>${name}</c> and <c>$name</c> (the longest run of letters, digits and '_') a group by number or name, a group
            /// that did not take part or does not exist is empty, and a <c>$</c> that starts no reference stays as it is.
            /// </summary>
            public string Expand(Match match, string replacement)
            {
                var text = new StringBuilder(replacement.Length + 16);

                for (var i = 0; i < replacement.Length; i++)
                {
                    var c = replacement[i];

                    if (c != '$' || i + 1 == replacement.Length)
                    {
                        text.Append(c);
                        continue;
                    }

                    var next = replacement[i + 1];

                    if (next == '$')
                    {
                        text.Append('$');
                        i++;
                        continue;
                    }

                    string name;
                    int end;

                    if (next == '{')
                    {
                        var close = replacement.IndexOf('}', i + 2);

                        if (close < 0 || close == i + 2)
                        {
                            text.Append('$');
                            continue;
                        }

                        name = replacement[(i + 2)..close];
                        end = close;
                    }
                    else
                    {
                        var j = i + 1;

                        while (j < replacement.Length && (char.IsAsciiLetterOrDigit(replacement[j]) || replacement[j] == '_'))
                            j++;

                        if (j == i + 1)
                        {
                            text.Append('$');
                            continue;
                        }

                        name = replacement[(i + 1)..j];
                        end = j - 1;
                    }

                    text.Append(GroupText(match, name));
                    i = end;
                }

                return text.ToString();
            }

            private string GroupText(Match match, string name)
            {
                Group group;

                if (name.Length > 0 && name.AsSpan().IndexOfAnyExceptInRange('0', '9') < 0)
                    group = int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? GroupByRustNumber(match, number) : null;
                else
                    group = Regex.GroupNumberFromName(name) >= 0 ? match.Groups[name] : null;

                return group is { Success: true } ? group.Value : string.Empty;
            }
        }


        /// <summary>The pattern compiled by .NET's non-backtracking engine, or the problem that keeps it from being previewed.</summary>
        public static bool TryCompile(string pattern, TimeSpan matchTimeout, out Compiled compiled, out string problem)
        {
            compiled = null;

            if (!TryTranslate(pattern, out var translation, out problem))
                return false;

            try
            {
                var regex = new Regex(translation.Pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, matchTimeout);
                compiled = new Compiled(regex, translation);
                return true;
            }
            catch (ArgumentException ex)
            {
                problem = ".NET cannot compile the pattern: " + ex.Message;
            }
            catch (NotSupportedException ex)
            {
                problem = "The preview's engine does not support the pattern: " + ex.Message;
            }

            return false;
        }

        /// <summary>The .NET spelling of a Rust pattern, or the problem that keeps it from being translated faithfully.</summary>
        public static bool TryTranslate(string pattern, out Translation translation, out string problem)
        {
            var translator = new Translator(pattern ?? string.Empty);

            translator.Run();

            translation = translator.Problem is null ? new Translation(translator.Output.ToString(), translator.Captures) : null;
            problem = translator.Problem;

            return problem is null;
        }


        private readonly record struct Flags(bool Multiline, bool Unicode);


        private sealed class Translator(string pattern)
        {
            private const string AsciiDigit = "0-9";
            private const string AsciiWord = "0-9A-Za-z_";
            private const string AsciiSpace = @"\t\n\v\f\r ";

            // Vector compiles a pattern for text: one that could match a byte of a character on its own is refused.
            private const string InvalidUtf8 = "Under (?-u) '.', a negated class and \\D, \\W, \\S can match part of a character: Vector refuses the pattern.";

            private static readonly Dictionary<string, string> Posix = new(StringComparer.Ordinal)
            {
                ["alnum"] = "0-9A-Za-z",
                ["alpha"] = "A-Za-z",
                ["ascii"] = @"\x00-\x7F",
                ["blank"] = @"\t ",
                ["cntrl"] = @"\x00-\x1F\x7F",
                ["digit"] = "0-9",
                ["graph"] = @"!-~",
                ["lower"] = "a-z",
                ["print"] = @" -~",
                ["punct"] = @"!-/:-@\[-`{-~",
                ["space"] = AsciiSpace,
                ["upper"] = "A-Z",
                ["word"] = AsciiWord,
                ["xdigit"] = "0-9A-Fa-f",
            };

            private readonly Stack<Flags> _scopes = new();
            private readonly HashSet<string> _names = new(StringComparer.Ordinal);
            private Flags _flags = new(Multiline: false, Unicode: true);
            private int _i;


            public StringBuilder Output { get; } = new();

            public List<string> Captures { get; } = [];

            public string Problem { get; private set; }


            public void Run()
            {
                while (_i < pattern.Length && Problem is null)
                {
                    var c = pattern[_i];

                    switch (c)
                    {
                        case '\\':
                            Escape(inClass: false);
                            break;

                        case '[':
                            Class();
                            break;

                        case '(':
                            Group();
                            break;

                        case ')':
                            if (_scopes.Count > 0)
                                _flags = _scopes.Pop();

                            Output.Append(')');
                            _i++;
                            break;

                        case '$':
                            Output.Append(_flags.Multiline ? "$" : @"\z");
                            _i++;
                            break;

                        case '.' when !_flags.Unicode:
                            Fail(InvalidUtf8);
                            break;

                        default:
                            Output.Append(c);
                            _i++;
                            break;
                    }
                }
            }


            private void Group()
            {
                if (Starts("(?P<") || (Starts("(?<") && !Starts("(?<=") && !Starts("(?<!")))
                {
                    var start = _i + (Starts("(?P<") ? 4 : 3);
                    var close = pattern.IndexOf('>', start);

                    if (close < 0)
                    {
                        Fail("A named group is not closed with '>'.");
                        return;
                    }

                    var name = pattern[start..close];

                    if (!_names.Add(name))
                    {
                        Fail($"The group name '{name}' is used twice (Vector refuses it).");
                        return;
                    }

                    Captures.Add(name);
                    _scopes.Push(_flags);
                    Output.Append("(?<").Append(name).Append('>');
                    _i = close + 1;
                    return;
                }

                if (Starts("(?P="))
                {
                    Fail("A backreference: Vector's engine has none.");
                    return;
                }

                if (Starts("(?") && _i + 2 < pattern.Length && (char.IsAsciiLetter(pattern[_i + 2]) || pattern[_i + 2] == '-'))
                {
                    var j = _i + 2;

                    while (j < pattern.Length && (char.IsAsciiLetter(pattern[j]) || pattern[j] == '-'))
                        j++;

                    if (j < pattern.Length && pattern[j] is ')' or ':')
                    {
                        Flags(pattern[(_i + 2)..j], scoped: pattern[j] == ':');
                        _i = j + 1;
                        return;
                    }
                }

                // A capture group, a non-capturing one, or a construct .NET's non-backtracking engine refuses as Rust does.
                if (!Starts("(?"))
                    Captures.Add(null);

                _scopes.Push(_flags);
                Output.Append('(');
                _i++;
            }

            private void Flags(string flags, bool scoped)
            {
                var on = true;
                var netOn = new StringBuilder();
                var netOff = new StringBuilder();
                var next = _flags;

                foreach (var f in flags)
                {
                    switch (f)
                    {
                        case '-':
                            on = false;
                            continue;

                        case 'i' or 's':
                            (on ? netOn : netOff).Append(f);
                            continue;

                        case 'm':
                            (on ? netOn : netOff).Append(f);
                            next = next with { Multiline = on };
                            continue;

                        case 'u':
                            next = next with { Unicode = on };
                            continue;

                        default:
                            Fail($"The flag '{f}' is not previewed (only i, m, s and u are).");
                            return;
                    }
                }

                if (scoped)
                    _scopes.Push(_flags);

                _flags = next;

                if (netOn.Length == 0 && netOff.Length == 0)
                {
                    if (scoped)
                        Output.Append("(?:");

                    return;
                }

                Output.Append("(?").Append(netOn);

                if (netOff.Length > 0)
                    Output.Append('-').Append(netOff);

                Output.Append(scoped ? ':' : ')');
            }

            private void Class()
            {
                Output.Append('[');
                _i++;

                if (_i < pattern.Length && pattern[_i] == '^')
                {
                    if (!_flags.Unicode)
                    {
                        Fail(InvalidUtf8);
                        return;
                    }

                    Output.Append('^');
                    _i++;
                }

                // A leading ']' is a literal in both.
                if (_i < pattern.Length && pattern[_i] == ']')
                {
                    Output.Append(@"\]");
                    _i++;
                }

                while (_i < pattern.Length && Problem is null)
                {
                    var c = pattern[_i];

                    if (c == ']')
                    {
                        Output.Append(']');
                        _i++;
                        return;
                    }

                    if (c == '\\')
                    {
                        Escape(inClass: true);
                        continue;
                    }

                    if (c == '[')
                    {
                        if (Starts("[:"))
                        {
                            PosixClass();
                            continue;
                        }

                        Fail("A class inside a class: .NET reads it otherwise.");
                        return;
                    }

                    if ((c is '&' or '~' or '-') && _i + 1 < pattern.Length && pattern[_i + 1] == c)
                    {
                        Fail($"The class operation '{c}{c}': .NET reads it otherwise.");
                        return;
                    }

                    Output.Append(c);
                    _i++;
                }

                // Not closed: .NET says so when it compiles it.
            }

            private void PosixClass()
            {
                var close = pattern.IndexOf(":]", _i + 2, StringComparison.Ordinal);

                if (close < 0)
                {
                    Fail("A POSIX class is not closed with ':]'.");
                    return;
                }

                var name = pattern[(_i + 2)..close];

                if (name.StartsWith('^'))
                {
                    Fail($"The negated POSIX class '[:{name}:]' is not previewed.");
                    return;
                }

                if (!Posix.TryGetValue(name, out var ranges))
                {
                    Fail($"Unknown POSIX class '[:{name}:]'.");
                    return;
                }

                Output.Append(ranges);
                _i = close + 2;
            }

            private void Escape(bool inClass)
            {
                if (_i + 1 >= pattern.Length)
                {
                    Fail("The pattern ends with a backslash.");
                    return;
                }

                var c = pattern[_i + 1];

                switch (c)
                {
                    case 'd' or 'w' or 's' or 'D' or 'W' or 'S' when !_flags.Unicode:
                        AsciiClass(c, inClass);
                        _i += 2;
                        return;

                    case 'p' or 'P':
                        Property(c);
                        return;

                    case 'x' or 'u' or 'U':
                        CodePoint(c);
                        return;

                    case 'b' or 'B' when inClass:
                        Fail("'\\b' inside a class is not previewed.");
                        return;

                    case 'b' or 'B' when _i + 2 < pattern.Length && pattern[_i + 2] == '{':
                        Fail("A word boundary of a kind ('\\b{..}'): .NET has none.");
                        return;

                    case '<' or '>':
                        Fail($"'\\{c}' is a word start or end in Vector's engine; .NET has none.");
                        return;

                    case 'Z' or 'G' or 'e' or 'c' or 'K' or 'R' or 'X' or 'h' or 'H' or 'Q' or 'E' or 'k' or 'N' or 'g':
                        Fail($"'\\{c}' is not in Vector's engine (or reads otherwise there).");
                        return;

                    case >= '0' and <= '9':
                        Fail("A backreference or an octal escape: Vector's engine has neither.");
                        return;

                    default:
                        Output.Append('\\').Append(c);
                        _i += 2;
                        return;
                }
            }

            private void AsciiClass(char c, bool inClass)
            {
                var ranges = char.ToLowerInvariant(c) switch
                {
                    'd' => AsciiDigit,
                    'w' => AsciiWord,
                    _ => AsciiSpace,
                };

                if (char.IsUpper(c))
                {
                    Fail(InvalidUtf8);
                    return;
                }

                Output.Append(inClass ? ranges : "[" + ranges + "]");
            }

            private void Property(char c)
            {
                if (!_flags.Unicode)
                {
                    Fail($"'\\{c}' under (?-u): Vector refuses a Unicode class there.");
                    return;
                }

                if (_i + 2 >= pattern.Length)
                {
                    Fail($"'\\{c}' names no class.");
                    return;
                }

                if (pattern[_i + 2] == '{')
                {
                    var close = pattern.IndexOf('}', _i + 3);

                    if (close < 0)
                    {
                        Fail($"'\\{c}{{' is not closed.");
                        return;
                    }

                    Output.Append(pattern, _i, close + 1 - _i);
                    _i = close + 1;
                    return;
                }

                Output.Append('\\').Append(c).Append('{').Append(pattern[_i + 2]).Append('}');
                _i += 3;
            }

            private void CodePoint(char c)
            {
                var start = _i + 2;
                int end;
                string hex;

                if (start < pattern.Length && pattern[start] == '{')
                {
                    var close = pattern.IndexOf('}', start + 1);

                    if (close < 0)
                    {
                        Fail($"'\\{c}{{' is not closed.");
                        return;
                    }

                    hex = pattern[(start + 1)..close];
                    end = close + 1;
                }
                else
                {
                    var digits = c switch { 'x' => 2, 'u' => 4, _ => 8 };

                    if (start + digits > pattern.Length)
                    {
                        Fail($"'\\{c}' needs {digits} hexadecimal digits.");
                        return;
                    }

                    hex = pattern.Substring(start, digits);
                    end = start + digits;
                }

                if (hex.Length is 0 or > 8 || !int.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value) || value is < 0 or > 0x10FFFF)
                {
                    Fail($"'\\{c}{hex}' is not a character code.");
                    return;
                }

                if (value > 0xFFFF)
                {
                    Fail("A character beyond U+FFFF: .NET matches it as two code units.");
                    return;
                }

                Output.Append(@"\u").Append(value.ToString("X4", CultureInfo.InvariantCulture));
                _i = end;
            }

            private bool Starts(string text) => string.CompareOrdinal(pattern, _i, text, 0, text.Length) == 0;

            private void Fail(string problem) => Problem ??= problem;
        }
    }
}
