using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HSMServer.Core.ProductLogs.Preview
{
    /// <summary>A VRL timestamp: whole seconds since the epoch (UTC) and nanoseconds, kept apart so 9 digits survive.</summary>
    public readonly record struct VrlTimestamp(long UnixSeconds, int Nanos)
    {
        /// <summary>As VRL writes a timestamp (RFC 3339, UTC, 'Z', a fraction of 3, 6 or 9 digits when there is one).</summary>
        public override string ToString()
        {
            // A leap second (second 60) is kept as 59 with a second's worth of nanoseconds, as chrono keeps it.
            var leap = Nanos >= 1_000_000_000;
            var nanos = leap ? Nanos - 1_000_000_000 : Nanos;
            var time = DateTimeOffset.FromUnixTimeSeconds(UnixSeconds).UtcDateTime;
            var text = new StringBuilder();

            if (time.Year > 9999)
                text.Append('+');

            text.Append(time.ToString("yyyy-MM-dd'T'HH:mm:", CultureInfo.InvariantCulture));
            text.Append((time.Second + (leap ? 1 : 0)).ToString("00", CultureInfo.InvariantCulture));

            if (nanos != 0)
            {
                if (nanos % 1_000_000 == 0)
                    text.Append('.').Append((nanos / 1_000_000).ToString("000", CultureInfo.InvariantCulture));
                else if (nanos % 1_000 == 0)
                    text.Append('.').Append((nanos / 1_000).ToString("000000", CultureInfo.InvariantCulture));
                else
                    text.Append('.').Append(nanos.ToString("000000000", CultureInfo.InvariantCulture));
            }

            return text.Append('Z').ToString();
        }
    }


    /// <summary>
    /// The values of VRL as the preview holds them: null, bool, long (integer), double (float), string, <see cref="VrlTimestamp"/>,
    /// <see cref="List{T}"/> of values (array) and <see cref="SortedDictionary{TKey,TValue}"/> keyed in VRL's order (object).
    /// The functions here are the VRL functions the generated transforms call, as Vector 0.63 answers them (checked by the
    /// parity tests against Vector itself).
    /// </summary>
    public static class Vrl
    {
        /// <summary>VRL orders the keys of an object by their UTF-8 bytes, which is the order of their code points.</summary>
        public static readonly IComparer<string> KeyOrder = Comparer<string>.Create(CompareCodePoints);

        public static SortedDictionary<string, object> NewObject() => new(KeyOrder);


        public static bool IsObject(object value) => value is SortedDictionary<string, object>;

        public static bool IsArray(object value) => value is List<object>;

        /// <summary>VRL's ==: a value of another type is never equal (an integer is not a float, a string not a number).</summary>
        public static bool ValueEquals(object a, object b) =>
            (a, b) switch
            {
                (null, null) => true,
                (null, _) or (_, null) => false,
                (string x, string y) => string.Equals(x, y, StringComparison.Ordinal),
                (long x, long y) => x == y,
                (double x, double y) => x.Equals(y),
                (bool x, bool y) => x == y,
                (VrlTimestamp x, VrlTimestamp y) => x == y,
                (List<object> x, List<object> y) => x.Count == y.Count && x.Zip(y).All(p => ValueEquals(p.First, p.Second)),
                (SortedDictionary<string, object> x, SortedDictionary<string, object> y) =>
                    x.Count == y.Count && x.All(p => y.TryGetValue(p.Key, out var other) && ValueEquals(p.Value, other)),
                _ => false,
            };

        public static object DeepCopy(object value) =>
            value switch
            {
                List<object> list => list.Select(DeepCopy).ToList(),
                SortedDictionary<string, object> map => Copy(map),
                _ => value,
            };

        private static SortedDictionary<string, object> Copy(SortedDictionary<string, object> map)
        {
            var copy = NewObject();

            foreach (var (key, value) in map)
                copy[key] = DeepCopy(value);

            return copy;
        }


        // === JSON (parse_json, encode_json) ===

        /// <summary>
        /// parse_json: serde_json's reading. An integer that fits a 64-bit signed one is an integer, any other number a
        /// float (one beyond the float range is refused); a key given twice keeps its last value; nothing may follow the value.
        /// </summary>
        public static bool TryParseJson(string text, out object value)
        {
            value = null;

            try
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 128 });

                if (!reader.Read())
                    return false;

                value = ReadValue(ref reader);

                return !reader.Read();
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or OverflowException)
            {
                value = null;
                return false;
            }
        }

        private static object ReadValue(ref Utf8JsonReader reader)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    var map = NewObject();

                    while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                    {
                        var key = reader.GetString();
                        reader.Read();
                        map[key] = ReadValue(ref reader);
                    }

                    return map;

                case JsonTokenType.StartArray:
                    var list = new List<object>();

                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        list.Add(ReadValue(ref reader));

                    return list;

                case JsonTokenType.String:
                    return reader.GetString();

                case JsonTokenType.Number:
                    var raw = Encoding.UTF8.GetString(reader.HasValueSequence ? reader.ValueSequence.ToArray() : reader.ValueSpan.ToArray());

                    if (raw.AsSpan().IndexOfAny('.', 'e', 'E') < 0 && long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
                        return integer;

                    var number = double.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture);

                    if (double.IsInfinity(number))
                        throw new FormatException("A number out of range.");

                    return number;

                case JsonTokenType.True:
                    return true;

                case JsonTokenType.False:
                    return false;

                case JsonTokenType.Null:
                    return null;

                default:
                    throw new FormatException("Unexpected JSON.");
            }
        }

        /// <summary>encode_json: serde_json's writing, the keys in VRL's order, a float as Vector writes it.</summary>
        public static string EncodeJson(object value)
        {
            var text = new StringBuilder();
            Write(text, value);
            return text.ToString();
        }

        private static void Write(StringBuilder text, object value)
        {
            switch (value)
            {
                case null:
                    text.Append("null");
                    break;

                case bool b:
                    text.Append(b ? "true" : "false");
                    break;

                case long l:
                    text.Append(l.ToString(CultureInfo.InvariantCulture));
                    break;

                case double d:
                    text.Append(FormatFloat(d));
                    break;

                case string s:
                    WriteString(text, s);
                    break;

                case VrlTimestamp t:
                    WriteString(text, t.ToString());
                    break;

                case List<object> list:
                    text.Append('[');

                    for (var i = 0; i < list.Count; i++)
                    {
                        if (i > 0)
                            text.Append(',');

                        Write(text, list[i]);
                    }

                    text.Append(']');
                    break;

                case SortedDictionary<string, object> map:
                    text.Append('{');

                    var first = true;

                    foreach (var (key, item) in map)
                    {
                        if (!first)
                            text.Append(',');

                        first = false;
                        WriteString(text, key);
                        text.Append(':');
                        Write(text, item);
                    }

                    text.Append('}');
                    break;

                default:
                    throw new ArgumentException($"Not a VRL value: {value.GetType().Name}", nameof(value));
            }
        }

        private static void WriteString(StringBuilder text, string s)
        {
            text.Append('"');

            foreach (var c in s)
            {
                switch (c)
                {
                    case '"': text.Append("\\\""); break;
                    case '\\': text.Append("\\\\"); break;
                    case '\b': text.Append("\\b"); break;
                    case '\f': text.Append("\\f"); break;
                    case '\n': text.Append("\\n"); break;
                    case '\r': text.Append("\\r"); break;
                    case '\t': text.Append("\\t"); break;
                    case < ' ': text.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture)); break;
                    default: text.Append(c); break;
                }
            }

            text.Append('"');
        }

        /// <summary>
        /// A float as Vector's encode_json writes it: the shortest digits that read back the same; plain from 1e-5 up to
        /// below 1e16 (".0" on a whole number), otherwise <c>d.ddde+X</c> / <c>d.ddde-X</c>. Not a number or infinite: null.
        /// </summary>
        public static string FormatFloat(double d)
        {
            if (double.IsNaN(d) || double.IsInfinity(d))
                return "null";

            if (d == 0)
                return double.IsNegative(d) ? "-0.0" : "0.0";

            var r = d.ToString("R", CultureInfo.InvariantCulture);
            var negative = r[0] == '-';

            if (negative)
                r = r[1..];

            var exponent = 0;
            var e = r.IndexOfAny(['E', 'e']);

            if (e >= 0)
            {
                exponent = int.Parse(r[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
                r = r[..e];
            }

            var dot = r.IndexOf('.');
            var digits = dot >= 0 ? r.Remove(dot, 1) : r;
            var point = dot >= 0 ? dot : r.Length;
            var lead = 0;

            while (lead < digits.Length - 1 && digits[lead] == '0')
                lead++;

            digits = digits[lead..].TrimEnd('0');
            point -= lead;

            if (digits.Length == 0)
                digits = "0";

            // The value is d.ddd x 10^x.
            var x = point + exponent - 1;
            var text = new StringBuilder(negative ? "-" : "");

            if (x is >= -5 and < 16)
            {
                if (x >= 0)
                {
                    var whole = digits.Length > x + 1 ? digits[..(x + 1)] : digits.PadRight(x + 1, '0');
                    var fraction = digits.Length > x + 1 ? digits[(x + 1)..] : "0";
                    text.Append(whole).Append('.').Append(fraction);
                }
                else
                    text.Append("0.").Append('0', -x - 1).Append(digits);
            }
            else
            {
                text.Append(digits[0]);

                if (digits.Length > 1)
                    text.Append('.').Append(digits, 1, digits.Length - 1);

                text.Append('e').Append(x > 0 ? "+" : "").Append(x.ToString(CultureInfo.InvariantCulture));
            }

            return text.ToString();
        }

        /// <summary>A value as JSON for the preview's answer (a timestamp as its text, a non-finite float as null).</summary>
        public static JsonNode ToJsonNode(object value) =>
            value switch
            {
                null => null,
                bool b => JsonValue.Create(b),
                long l => JsonValue.Create(l),
                double d => double.IsFinite(d) ? JsonValue.Create(d) : null,
                string s => JsonValue.Create(s),
                VrlTimestamp t => JsonValue.Create(t.ToString()),
                List<object> list => new JsonArray([.. list.Select(ToJsonNode)]),
                SortedDictionary<string, object> map => ToJsonObject(map),
                _ => throw new ArgumentException($"Not a VRL value: {value.GetType().Name}", nameof(value)),
            };

        public static JsonObject ToJsonObject(IEnumerable<KeyValuePair<string, object>> map)
        {
            var json = new JsonObject();

            foreach (var (key, item) in map)
                json[key] = ToJsonNode(item);

            return json;
        }


        // === Conversions (to_int, to_float, to_bool) ===

        public static bool TryToInt(object value, out object result)
        {
            result = null;

            switch (value)
            {
                case long l:
                    result = l;
                    return true;

                case double d when !double.IsNaN(d):
                    result = (long)Math.Truncate(Math.Clamp(d, long.MinValue, long.MaxValue));
                    return true;

                case bool b:
                    result = b ? 1L : 0L;
                    return true;

                case null:
                    result = 0L;
                    return true;

                case VrlTimestamp t:
                    result = t.UnixSeconds;
                    return true;

                case string s when RustInteger(s, out var parsed):
                    result = parsed;
                    return true;

                default:
                    return false;
            }
        }

        public static bool TryToFloat(object value, out object result)
        {
            result = null;

            switch (value)
            {
                case double d:
                    result = d;
                    return true;

                case long l:
                    result = (double)l;
                    return true;

                case bool b:
                    result = b ? 1.0 : 0.0;
                    return true;

                case null:
                    result = 0.0;
                    return true;

                case VrlTimestamp t:
                    result = t.UnixSeconds + t.Nanos / 1e9;
                    return true;

                case string s when RustFloat(s, out var parsed):
                    result = parsed;
                    return true;

                default:
                    return false;
            }
        }

        public static bool TryToBool(object value, out object result)
        {
            result = null;

            switch (value)
            {
                case bool b:
                    result = b;
                    return true;

                case long l:
                    result = l != 0;
                    return true;

                case double d:
                    result = d != 0;
                    return true;

                case null:
                    result = false;
                    return true;

                case string s:
                    switch (s)
                    {
                        case "true" or "t" or "yes" or "y":
                            result = true;
                            return true;

                        case "false" or "f" or "no" or "n" or "0":
                            result = false;
                            return true;
                    }

                    if (RustInteger(s, out var number))
                    {
                        result = number != 0;
                        return true;
                    }

                    switch (s.ToLowerInvariant())
                    {
                        case "true" or "t" or "yes" or "y":
                            result = true;
                            return true;

                        case "false" or "f" or "no" or "n":
                            result = false;
                            return true;
                    }

                    return false;

                default:
                    return false;
            }
        }

        // Rust's i64 parse: an optional sign, then ASCII digits only.
        private static bool RustInteger(string s, out long value)
        {
            value = 0;

            var digits = s.AsSpan();

            if (digits.Length > 0 && digits[0] is '+' or '-')
                digits = digits[1..];

            return digits.Length > 0 && digits.IndexOfAnyExceptInRange('0', '9') < 0 &&
                   long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
        }

        // Rust's f64 parse as VRL takes it: decimal or exponent notation, an optional sign, "inf" and "infinity" in any
        // case; no spaces, no separators, and not "NaN" (VRL refuses it).
        private static bool RustFloat(string s, out double value)
        {
            value = 0;

            var body = s.AsSpan();
            var negative = false;

            if (body.Length > 0 && body[0] is '+' or '-')
            {
                negative = body[0] == '-';
                body = body[1..];
            }

            if (body.Equals("inf", StringComparison.OrdinalIgnoreCase) || body.Equals("infinity", StringComparison.OrdinalIgnoreCase))
            {
                value = negative ? double.NegativeInfinity : double.PositiveInfinity;
                return true;
            }

            var i = 0;
            var mantissa = 0;

            while (i < body.Length && char.IsAsciiDigit(body[i]))
            {
                i++;
                mantissa++;
            }

            if (i < body.Length && body[i] == '.')
            {
                i++;

                while (i < body.Length && char.IsAsciiDigit(body[i]))
                {
                    i++;
                    mantissa++;
                }
            }

            if (mantissa == 0)
                return false;

            if (i < body.Length && body[i] is 'e' or 'E')
            {
                i++;

                if (i < body.Length && body[i] is '+' or '-')
                    i++;

                var exponent = 0;

                while (i < body.Length && char.IsAsciiDigit(body[i]))
                {
                    i++;
                    exponent++;
                }

                if (exponent == 0)
                    return false;
            }

            if (i != body.Length)
                return false;

            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }


        // === decode_percent ===

        /// <summary>decode_percent: every %XX becomes its byte, anything else stays; the bytes are read as UTF-8 (lossy).</summary>
        public static string DecodePercent(string text)
        {
            if (!text.Contains('%'))
                return text;

            var bytes = Encoding.UTF8.GetBytes(text);
            var output = new List<byte>(bytes.Length);

            for (var i = 0; i < bytes.Length; i++)
            {
                if (bytes[i] == (byte)'%' && i + 2 < bytes.Length && IsHex(bytes[i + 1]) && IsHex(bytes[i + 2]))
                {
                    output.Add((byte)(HexValue(bytes[i + 1]) * 16 + HexValue(bytes[i + 2])));
                    i += 2;
                }
                else
                    output.Add(bytes[i]);
            }

            return Encoding.UTF8.GetString(output.ToArray());
        }

        private static bool IsHex(byte b) => b is >= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f' or >= (byte)'A' and <= (byte)'F';

        private static int HexValue(byte b) => b <= '9' ? b - '0' : (b | 0x20) - 'a' + 10;


        // === parse_key_value and parse_logfmt (key "=", fields " ", whitespace lenient, standalone keys) ===

        /// <summary>
        /// parse_key_value with its defaults, which is what parse_logfmt does too: pairs separated by spaces, the key and the
        /// value by '=' with spaces or tabs around it; a key or value may be quoted (" or '), a backslash in it escaping the
        /// quote or itself; a key without '=' is true; a key given more than once collects its values in an array.
        /// </summary>
        public static bool TryParseKeyValue(string text, out object value)
        {
            value = null;

            var pairs = new List<(string Key, object Value)>();
            var i = 0;

            while (true)
            {
                var start = i;

                if (!TryPair(text, ref i, out var pair))
                {
                    i = start;
                    break;
                }

                pairs.Add(pair);

                // The field delimiter: one or more spaces, followed by another pair.
                var afterPair = i;
                var j = i;

                while (j < text.Length && text[j] == ' ')
                    j++;

                if (j == afterPair)
                    break;

                var probe = j;

                if (!TryPair(text, ref probe, out _))
                {
                    i = afterPair;
                    break;
                }

                i = j;
            }

            if (pairs.Count == 0 || text[i..].Trim().Length != 0)
                return false;

            var map = NewObject();

            foreach (var (key, item) in pairs)
            {
                if (!map.TryGetValue(key, out var existing))
                    map[key] = item;
                else if (existing is List<object> list)
                    list.Add(item);
                else
                    map[key] = new List<object> { existing, item };
            }

            value = map;
            return true;
        }

        private static bool TryPair(string text, ref int i, out (string Key, object Value) pair)
        {
            pair = default;

            var at = i;

            while (at < text.Length && text[at] is ' ' or '\t')
                at++;

            if (!TryKey(text, ref at, out var key))
                return false;

            // The separator: optional, with spaces or tabs around it.
            var probe = at;

            while (probe < text.Length && text[probe] is ' ' or '\t')
                probe++;

            var separated = probe < text.Length && text[probe] == '=';

            if (separated)
            {
                probe++;

                while (probe < text.Length && text[probe] is ' ' or '\t')
                    probe++;

                at = probe;
            }

            var valueText = Value(text, ref at);

            pair = (key, separated ? valueText : true);
            i = at;
            return true;
        }

        private static bool TryKey(string text, ref int i, out string key)
        {
            key = null;

            if (i >= text.Length)
                return false;

            if (text[i] is '"' or '\'')
            {
                var at = i;

                if (TryQuoted(text, ref at, text[i], out key))
                {
                    i = at;
                    return true;
                }
            }

            // Up to the '=', when that holds no space; otherwise up to the next space (a key without a value).
            var equals = text.IndexOf('=', i);

            if (equals > i && text.AsSpan(i, equals - i).IndexOf(' ') < 0)
            {
                key = text[i..equals];
                i = equals;
                return true;
            }

            var space = text.IndexOf(' ', i);
            var end = space < 0 ? text.Length : space;

            if (end == i)
                return false;

            key = text[i..end];
            i = end;
            return true;
        }

        private static string Value(string text, ref int i)
        {
            if (i < text.Length && text[i] is '"' or '\'')
            {
                var at = i;

                // A quoted value ends at its closing quote followed by a space or the end; anything else is not quoted.
                if (TryQuoted(text, ref at, text[i], out var quoted) && (at == text.Length || text[at] == ' '))
                {
                    i = at;
                    return quoted;
                }
            }

            var space = text.IndexOf(' ', i);
            var end = space < 0 ? text.Length : space;
            var value = text[i..end].Trim();

            i = end;
            return value;
        }

        private static bool TryQuoted(string text, ref int i, char quote, out string value)
        {
            value = null;

            var builder = new StringBuilder();
            var at = i + 1;

            while (at < text.Length)
            {
                var c = text[at];

                if (c == '\\' && at + 1 < text.Length && (text[at + 1] == quote || text[at + 1] == '\\'))
                {
                    builder.Append(text[at + 1]);
                    at += 2;
                    continue;
                }

                if (c == quote)
                {
                    value = builder.ToString();
                    i = at + 1;
                    return true;
                }

                builder.Append(c);
                at++;
            }

            return false;
        }


        private static int CompareCodePoints(string a, string b)
        {
            if (ReferenceEquals(a, b))
                return 0;

            if (a is null)
                return -1;

            if (b is null)
                return 1;

            var length = Math.Min(a.Length, b.Length);

            for (var i = 0; i < length; i++)
            {
                var x = a[i];
                var y = b[i];

                if (x == y)
                    continue;

                // A surrogate (a code point beyond U+FFFF) sorts after every other UTF-16 unit in code point order.
                var xs = char.IsSurrogate(x);
                var ys = char.IsSurrogate(y);

                if (xs != ys)
                    return xs ? 1 : -1;

                return x.CompareTo(y);
            }

            return a.Length.CompareTo(b.Length);
        }
    }
}
