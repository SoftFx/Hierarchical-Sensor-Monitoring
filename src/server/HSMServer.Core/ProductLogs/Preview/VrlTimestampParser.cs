using System;
using System.Globalization;

namespace HSMServer.Core.ProductLogs.Preview
{
    /// <summary>
    /// parse_timestamp(value, format) as Vector 0.63 answers it (chrono's strftime reading), for the specifiers a Timestamp
    /// step is expected to use: <c>%Y %y %m %b %h %B %d %e %j %H %I %M %S %p %P %f %.f %.3f %.6f %.9f %3f %6f %9f %z %:z %s
    /// %a %A %T %R %F %D %+ %% %n %t</c> and the padding flags <c>- _ 0</c>. A space in the format matches any run of
    /// whitespace, none included; a number may follow whitespace; nothing may follow the last item. A time without an offset
    /// is read as UTC (Vector reads it in its own time zone, UTC in the parity tests: an approximation the preview states).
    /// Any other specifier (<c>%Z</c> included, which Vector does not parse either) makes the step fail, as it does there.
    /// </summary>
    public static class VrlTimestampParser
    {
        private static readonly string[] Months = ["january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november", "december"];
        private static readonly string[] Days = ["monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday"];


        /// <summary>Whether the format has a specifier the preview does not read (its step then fails on every line).</summary>
        public static string UnsupportedSpecifier(string format)
        {
            for (var i = 0; i < format.Length; i++)
            {
                if (format[i] != '%')
                    continue;

                var spec = Specifier(format, ref i);

                if (spec is null || !Known(spec))
                    return spec ?? "%";
            }

            return null;
        }

        public static bool TryParse(string text, string format, out VrlTimestamp timestamp)
        {
            timestamp = default;

            var state = new State();
            var at = 0;

            if (!Items(text, ref at, format, state))
                return false;

            if (at != text.Length)
                return false;

            return state.TryBuild(out timestamp);
        }


        private sealed class State
        {
            public long? Year;
            public int? Month;
            public int? Day;
            public int? Ordinal;
            public int? Hour;
            public int? Hour12;
            public bool? Pm;
            public int? Minute;
            public int? Second;
            public int Nanos;
            public int? Offset;
            public long? Timestamp;
            public int? Weekday;


            public bool TryBuild(out VrlTimestamp timestamp)
            {
                timestamp = default;

                if (Timestamp is { } seconds)
                {
                    timestamp = new VrlTimestamp(seconds, Nanos);
                    return true;
                }

                if (Year is not { } year || year is < 1 or > 262_143)
                    return false;

                int hour;

                if (Hour is { } h)
                    hour = h;
                else if (Hour12 is { } h12 && Pm is { } pm)
                    hour = h12 % 12 + (pm ? 12 : 0);
                else
                    return false;

                if (Minute is not { } minute)
                    return false;

                DateTime date;

                try
                {
                    if (Month is { } month && Day is { } day)
                    {
                        if (year > 9999)
                            return false;

                        date = new DateTime((int)year, month, day, 0, 0, 0, DateTimeKind.Utc);
                    }
                    else if (Ordinal is { } ordinal && year <= 9999 && ordinal >= 1 && ordinal <= (DateTime.IsLeapYear((int)year) ? 366 : 365))
                        date = new DateTime((int)year, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(ordinal - 1);
                    else
                        return false;
                }
                catch (ArgumentOutOfRangeException)
                {
                    return false;
                }

                if (Weekday is { } weekday && ((int)date.DayOfWeek + 6) % 7 != weekday)
                    return false;

                var second = Second ?? 0;
                var nanos = Nanos;

                if (second == 60)
                {
                    second = 59;
                    nanos += 1_000_000_000;
                }

                var unix = new DateTimeOffset(date).ToUnixTimeSeconds() + hour * 3600L + minute * 60L + second - (Offset ?? 0);

                timestamp = new VrlTimestamp(unix, nanos);
                return true;
            }
        }


        private static bool Known(string spec) => spec is "%Y" or "%y" or "%m" or "%b" or "%h" or "%B" or "%d" or "%e" or "%j" or "%H" or "%I" or "%M"
            or "%S" or "%p" or "%P" or "%f" or "%.f" or "%.3f" or "%.6f" or "%.9f" or "%3f" or "%6f" or "%9f" or "%z" or "%:z" or "%s" or "%a" or "%A"
            or "%T" or "%R" or "%F" or "%D" or "%+" or "%%" or "%n" or "%t";

        // The specifier at format[i] ('%'), without its padding flag; i is left on its last character. Null: a lone '%'.
        private static string Specifier(string format, ref int i)
        {
            var j = i + 1;

            if (j < format.Length && format[j] is '-' or '_' or '0')
                j++;

            if (j >= format.Length)
                return null;

            string spec;

            if (format[j] == '.' && j + 1 < format.Length && format[j + 1] == 'f')
                spec = "%.f";
            else if (format[j] == '.' && j + 2 < format.Length && format[j + 1] is '3' or '6' or '9' && format[j + 2] == 'f')
                spec = "%." + format[j + 1] + "f";
            else if (format[j] is '3' or '6' or '9' && j + 1 < format.Length && format[j + 1] == 'f')
                spec = "%" + format[j] + "f";
            else if (format[j] == ':' && j + 1 < format.Length && format[j + 1] == 'z')
                spec = "%:z";
            else
                spec = "%" + format[j];

            i = j + spec.Length - 2;
            return spec;
        }

        private static bool Items(string text, ref int at, string format, State state)
        {
            for (var i = 0; i < format.Length; i++)
            {
                var c = format[i];

                if (char.IsWhiteSpace(c))
                {
                    while (at < text.Length && char.IsWhiteSpace(text[at]))
                        at++;

                    continue;
                }

                if (c != '%')
                {
                    if (at >= text.Length || text[at] != c)
                        return false;

                    at++;
                    continue;
                }

                var spec = Specifier(format, ref i);

                if (spec is null || !Item(text, ref at, spec, state))
                    return false;
            }

            return true;
        }

        private static bool Item(string text, ref int at, string spec, State state)
        {
            switch (spec)
            {
                case "%Y":
                    if (at < text.Length && text[at] is '+' or '-')
                    {
                        var negative = text[at] == '-';
                        at++;

                        if (!Number(text, ref at, 1, 18, out var signed))
                            return false;

                        state.Year = negative ? -signed : signed;
                        return true;
                    }

                    return Set(text, ref at, 4, v => state.Year = v);

                case "%y":
                    return Set(text, ref at, 2, v => state.Year = v < 70 ? 2000 + v : 1900 + v);

                case "%m":
                    return SetRange(text, ref at, 2, 1, 12, v => state.Month = v);

                case "%d" or "%e":
                    return SetRange(text, ref at, 2, 1, 31, v => state.Day = v);

                case "%j":
                    return SetRange(text, ref at, 3, 1, 366, v => state.Ordinal = v);

                case "%H":
                    return SetRange(text, ref at, 2, 0, 23, v => state.Hour = v);

                case "%I":
                    return SetRange(text, ref at, 2, 1, 12, v => state.Hour12 = v);

                case "%M":
                    return SetRange(text, ref at, 2, 0, 59, v => state.Minute = v);

                case "%S":
                    return SetRange(text, ref at, 2, 0, 60, v => state.Second = v);

                case "%b" or "%h" or "%B":
                    return Name(text, ref at, Months, v => state.Month = v + 1);

                case "%a" or "%A":
                    return Name(text, ref at, Days, v => state.Weekday = v);

                case "%p" or "%P":
                    if (at + 2 > text.Length)
                        return false;

                    var meridiem = text.Substring(at, 2).ToLowerInvariant();

                    if (meridiem is not ("am" or "pm"))
                        return false;

                    state.Pm = meridiem == "pm";
                    at += 2;
                    return true;

                case "%f":
                    return Set(text, ref at, 9, v => state.Nanos = (int)v);

                case "%.f":
                    if (at < text.Length && text[at] == '.')
                    {
                        at++;
                        return Fraction(text, ref at, 0, state);
                    }

                    return true;

                case "%.3f" or "%.6f" or "%.9f":
                    if (at >= text.Length || text[at] != '.')
                        return false;

                    at++;
                    return Fraction(text, ref at, spec[2] - '0', state);

                case "%3f" or "%6f" or "%9f":
                    return Fraction(text, ref at, spec[1] - '0', state);

                case "%z" or "%:z":
                    return OffsetOf(text, ref at, allowZ: false, state);

                case "%s":
                    if (!Number(text, ref at, 1, 18, out var seconds))
                        return false;

                    state.Timestamp = seconds;
                    return true;

                case "%T":
                    return Items(text, ref at, "%H:%M:%S", state);

                case "%R":
                    return Items(text, ref at, "%H:%M", state);

                case "%F":
                    return Items(text, ref at, "%Y-%m-%d", state);

                case "%D":
                    return Items(text, ref at, "%m/%d/%y", state);

                case "%+":
                    return Items(text, ref at, "%Y-%m-%dT%H:%M:%S%.f", state) && OffsetOf(text, ref at, allowZ: true, state);

                case "%%":
                    if (at >= text.Length || text[at] != '%')
                        return false;

                    at++;
                    return true;

                case "%n" or "%t":
                    while (at < text.Length && char.IsWhiteSpace(text[at]))
                        at++;

                    return true;

                default:
                    return false;
            }
        }

        private static bool Set(string text, ref int at, int width, Action<long> set)
        {
            if (!Number(text, ref at, 1, width, out var value))
                return false;

            set(value);
            return true;
        }

        private static bool SetRange(string text, ref int at, int width, int min, int max, Action<int> set)
        {
            if (!Number(text, ref at, 1, width, out var value) || value < min || value > max)
                return false;

            set((int)value);
            return true;
        }

        // Leading whitespace, then 1 to max digits.
        private static bool Number(string text, ref int at, int min, int max, out long value)
        {
            value = 0;

            while (at < text.Length && char.IsWhiteSpace(text[at]))
                at++;

            var start = at;

            while (at < text.Length && at - start < max && char.IsAsciiDigit(text[at]))
                value = value * 10 + (text[at++] - '0');

            return at - start >= min;
        }

        // digits 0: one or more (at most 9 count, the rest are read and dropped); otherwise exactly that many.
        private static bool Fraction(string text, ref int at, int digits, State state)
        {
            var start = at;
            var nanos = 0L;
            var read = 0;

            while (at < text.Length && char.IsAsciiDigit(text[at]) && (digits == 0 || read < digits))
            {
                if (read < 9)
                    nanos = nanos * 10 + (text[at] - '0');

                read++;
                at++;
            }

            if (read == 0 || (digits != 0 && read != digits))
                return false;

            for (var i = Math.Min(read, 9); i < 9; i++)
                nanos *= 10;

            state.Nanos = (int)nanos;
            return at > start;
        }

        private static bool OffsetOf(string text, ref int at, bool allowZ, State state)
        {
            if (allowZ && at < text.Length && text[at] is 'Z' or 'z')
            {
                state.Offset = 0;
                at++;
                return true;
            }

            if (at >= text.Length || text[at] is not ('+' or '-'))
                return false;

            var sign = text[at] == '-' ? -1 : 1;
            at++;

            if (!TwoDigits(text, ref at, out var hours))
                return false;

            if (at < text.Length && text[at] == ':')
                at++;

            if (!TwoDigits(text, ref at, out var minutes))
                return false;

            state.Offset = sign * (hours * 3600 + minutes * 60);
            return true;
        }

        private static bool TwoDigits(string text, ref int at, out int value)
        {
            value = 0;

            if (at + 2 > text.Length || !char.IsAsciiDigit(text[at]) || !char.IsAsciiDigit(text[at + 1]))
                return false;

            value = (text[at] - '0') * 10 + text[at + 1] - '0';
            at += 2;
            return true;
        }

        private static bool Name(string text, ref int at, string[] names, Action<int> set)
        {
            if (at + 3 > text.Length)
                return false;

            var prefix = text.Substring(at, 3).ToLowerInvariant();

            for (var i = 0; i < names.Length; i++)
            {
                if (!names[i].StartsWith(prefix, StringComparison.Ordinal))
                    continue;

                at += 3;

                // The long name, when the rest of it follows.
                var rest = names[i][3..];

                if (rest.Length > 0 && at + rest.Length <= text.Length && string.Compare(text, at, rest, 0, rest.Length, StringComparison.OrdinalIgnoreCase) == 0)
                    at += rest.Length;

                set(i);
                return true;
            }

            return false;
        }
    }
}
