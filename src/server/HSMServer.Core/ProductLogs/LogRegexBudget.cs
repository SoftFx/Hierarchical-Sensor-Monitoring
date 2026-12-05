using System;
using System.Text.RegularExpressions;

namespace HSMServer.Core.ProductLogs
{
    /// <summary>
    /// The cost of a pattern an administrator writes, as Vector's regex engine (Rust's) compiles it on every host
    /// (#2037). A counted repetition is compiled as that many copies of what it repeats, and a Unicode class (<c>\w</c>,
    /// <c>\d</c>, <c>\s</c>, <c>\p{..}</c>, <c>.</c>, a negated class) is a large automaton of its own: a review measured
    /// about 20 MB per <c>\w{180}</c> and 30 µs per byte for <c>(?:[\w\W]{1,300}a){1,8}</c>. The checks: a counted
    /// repetition is at most <see cref="MaxCountedRepetition"/>; one never holds another; a Unicode class under a counted
    /// repetition above <see cref="MaxUnicodeClassRepetition"/> is refused unless Unicode is off (<c>(?-u)</c>); and the
    /// Unicode weight of a pattern (every Unicode class counted as many times as the counted repetitions around it copy
    /// it) is at most <see cref="MaxUnicodeWeight"/>. This reads the syntax for cost only: whether a pattern is valid is
    /// Vector's to say on the host.
    /// </summary>
    public static partial class LogRegexBudget
    {
        public const int MaxCountedRepetition = 64;
        public const int MaxUnicodeClassRepetition = 16;
        public const int MaxUnicodeWeight = 64;


        /// <summary>The problem of a pattern (null: within the budget) and its Unicode weight.</summary>
        public readonly record struct Measure(string Problem, int UnicodeWeight);


        [GeneratedRegex(@"\G\{\s*(\d{1,9})\s*(?:(,)\s*(\d{0,9})\s*)?\}")]
        private static partial Regex CountedRegex();

        [GeneratedRegex(@"\G\(\?([A-Za-z-]*)\)")]
        private static partial Regex FlagsOnlyRegex();

        [GeneratedRegex(@"\G\(\?([A-Za-z-]*):")]
        private static partial Regex FlagsGroupRegex();

        [GeneratedRegex(@"\G\(\?P?<[^>]*>")]
        private static partial Regex NamedGroupRegex();


        public static Measure Of(string pattern)
        {
            pattern ??= "";

            var parser = new Parser(pattern);
            var info = parser.Alternation(new Flags(Unicode: true, Verbose: false));

            if (parser.Problem is null && parser.Position < pattern.Length)
                parser.Problem = "The pattern closes a group it did not open.";

            if (parser.Problem is null && info.Weight > MaxUnicodeWeight)
                parser.Problem = $"The pattern repeats Unicode classes (\\w, \\d, \\s, \\b, \\p{{..}}, '.', a negated class) {info.Weight} times " +
                                 $"after its counted repetitions; at most {MaxUnicodeWeight}: use ASCII classes ([A-Za-z0-9_]) or (?-u).";

            return new Measure(parser.Problem, (int)info.Weight);
        }


        private readonly record struct Flags(bool Unicode, bool Verbose)
        {
            public Flags Apply(string flags)
            {
                var on = true;
                var result = this;

                foreach (var c in flags)
                {
                    if (c == '-')
                        on = false;
                    else if (c == 'u')
                        result = result with { Unicode = on };
                    else if (c == 'x')
                        result = result with { Verbose = on };
                }

                return result;
            }
        }

        // Weight: the Unicode classes inside, each counted as many times as the counted repetitions inside copy it.
        private readonly record struct Info(bool Unicode, bool Counted, long Weight)
        {
            public Info Concat(Info other) => new(Unicode || other.Unicode, Counted || other.Counted, Math.Min(Weight + other.Weight, int.MaxValue));
        }


        private sealed class Parser(string pattern)
        {
            public int Position;
            public string Problem;


            public Info Alternation(Flags flags)
            {
                var info = default(Info);

                while (Position < pattern.Length && Problem is null)
                {
                    var c = pattern[Position];

                    if (c == ')')
                        break;

                    if (c == '|')
                    {
                        Position++;
                        continue;
                    }

                    if (flags.Verbose && char.IsWhiteSpace(c))
                    {
                        Position++;
                        continue;
                    }

                    if (flags.Verbose && c == '#')
                    {
                        // A comment runs to the end of the line, and a pattern has no line breaks (control characters
                        // are refused).
                        Position = pattern.Length;
                        break;
                    }

                    // (?flags) changes the flags for the rest of the group.
                    if (FlagsOnlyRegex().Match(pattern, Position) is { Success: true } only)
                    {
                        flags = flags.Apply(only.Groups[1].Value);
                        Position += only.Length;
                        continue;
                    }

                    var atom = Atom(flags);

                    if (Problem is null)
                        info = info.Concat(Quantified(atom, flags));
                }

                return info;
            }

            private Info Atom(Flags flags)
            {
                switch (pattern[Position])
                {
                    case '(':
                        var inner = flags;

                        if (FlagsGroupRegex().Match(pattern, Position) is { Success: true } group)
                        {
                            inner = flags.Apply(group.Groups[1].Value);
                            Position += group.Length;
                        }
                        else if (NamedGroupRegex().Match(pattern, Position) is { Success: true } named)
                            Position += named.Length;
                        else if (Position + 1 < pattern.Length && pattern[Position + 1] == '?')
                        {
                            Problem = "A group of a kind the patterns do not support (look-around is not supported).";
                            return default;
                        }
                        else
                            Position++;

                        var info = Alternation(inner);

                        if (Problem is null && (Position >= pattern.Length || pattern[Position] != ')'))
                            Problem = "The pattern does not close a group it opened.";

                        Position++;
                        return info;

                    case '[':
                        return Class(flags);

                    case '\\':
                        return Escape(flags);

                    case '.':
                        Position++;
                        return Unicode(flags.Unicode);

                    default:
                        Position++;
                        return default;
                }
            }

            private Info Quantified(Info atom, Flags flags)
            {
                while (Position < pattern.Length && Problem is null)
                {
                    var c = pattern[Position];

                    if (flags.Verbose && char.IsWhiteSpace(c))
                    {
                        Position++;
                        continue;
                    }

                    if (c is '*' or '+' or '?')
                    {
                        Position++;
                        SkipLazy();
                        continue;
                    }

                    if (c != '{' || CountedRegex().Match(pattern, Position) is not { Success: true } counted)
                        break;

                    Position += counted.Length;
                    SkipLazy();

                    var min = long.Parse(counted.Groups[1].Value);
                    var max = counted.Groups[2].Success && counted.Groups[3].Value.Length > 0 ? long.Parse(counted.Groups[3].Value) : min;
                    var bound = Math.Max(min, max);

                    if (bound > MaxCountedRepetition)
                        Problem = $"A counted repetition is at most {MaxCountedRepetition}: '{counted.Value}'.";
                    else if (atom.Counted)
                        Problem = $"A counted repetition must not hold another counted repetition: '{counted.Value}'.";
                    else if (atom.Unicode && bound > MaxUnicodeClassRepetition)
                        Problem = $"A Unicode class (\\w, \\d, \\s, \\b, \\p{{..}}, '.', a negated class) is repeated at most {MaxUnicodeClassRepetition} " +
                                  $"times ('{counted.Value}'): use ASCII classes ([A-Za-z0-9_]) or turn Unicode off with (?-u).";

                    atom = atom with { Counted = true, Weight = Math.Min(atom.Weight * Math.Max(bound, 1), int.MaxValue) };
                }

                return atom;
            }

            private void SkipLazy()
            {
                if (Position < pattern.Length && pattern[Position] == '?')
                    Position++;
            }

            private Info Escape(Flags flags)
            {
                Position++;

                if (Position >= pattern.Length)
                {
                    Problem = "The pattern ends with a lone '\\'.";
                    return default;
                }

                switch (pattern[Position++])
                {
                    // \b and \B read Unicode word characters around them in Unicode mode, as \w does.
                    case 'w' or 'W' or 'd' or 'D' or 's' or 'S' or 'b' or 'B':
                        return Unicode(flags.Unicode);

                    case 'p' or 'P':
                        // \p{Greek}, or the one-letter \pL.
                        if (Position < pattern.Length && pattern[Position] == '{')
                            SkipBraces();
                        else if (Position < pattern.Length)
                            Position++;

                        return Unicode(true);

                    case 'x' or 'u' or 'U':
                        SkipBraces();
                        return default;

                    default:
                        return default;
                }
            }

            // A {...} argument (after \p, \x, \u or \U) is skipped whole.
            private void SkipBraces()
            {
                if (Position < pattern.Length && pattern[Position] == '{')
                {
                    var end = pattern.IndexOf('}', Position);
                    Position = end < 0 ? pattern.Length : end + 1;
                }
            }

            // A class counts once, however much of it is Unicode.
            private Info Class(Flags flags)
            {
                Position++;

                var unicode = false;

                if (Position < pattern.Length && pattern[Position] == '^')
                {
                    Position++;
                    unicode = flags.Unicode;
                }

                // A ']' first is a literal.
                if (Position < pattern.Length && pattern[Position] == ']')
                    Position++;

                while (Position < pattern.Length && Problem is null)
                {
                    var c = pattern[Position];

                    if (c == ']')
                    {
                        Position++;
                        return Unicode(unicode);
                    }

                    if (c == '\\')
                        unicode |= Escape(flags).Unicode;
                    else if (c == '[' && Position + 1 < pattern.Length && pattern[Position + 1] == ':')
                    {
                        // [:name:] is ASCII; [:^name:] is everything else.
                        var negated = Position + 2 < pattern.Length && pattern[Position + 2] == '^';
                        var end = pattern.IndexOf(":]", Position + 2, StringComparison.Ordinal);

                        Position = end < 0 ? pattern.Length : end + 2;
                        unicode |= negated && flags.Unicode;
                    }
                    else if (c == '[')
                        unicode |= Class(flags).Unicode;
                    else
                        Position++;
                }

                Problem ??= "The pattern does not close a class it opened ('[').";

                return default;
            }

            private static Info Unicode(bool unicode) => unicode ? new Info(true, false, 1) : default;
        }
    }
}
