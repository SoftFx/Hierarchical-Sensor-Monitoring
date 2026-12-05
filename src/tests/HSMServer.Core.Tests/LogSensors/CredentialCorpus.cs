using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using HSMServer.Core.LogSensors;

namespace HSMServer.Core.Tests.LogSensors
{
    /// <summary>
    /// The lines the credentials check must count (each exactly once) and must not count, each with the reason. Shared by
    /// the .NET check of the patterns (<see cref="CredentialPatternsTests"/>) and the authoritative run in the store's own
    /// RE2 (<c>LogSensorsVictoriaLogsTests</c>). A line is the stored message (<c>_msg</c>) as it is.
    /// </summary>
    public static class CredentialCorpus
    {
        private const char Soh = '\u0001';

        public static readonly IReadOnlyList<(string Line, string Reason)> Positives =
        [
            ("""{"password":"hunter22"}""", "plain JSON"),
            ("""{"user":"bob","apiKey": "AKIA1234567890"}""", "space after the colon, camel case key"),
            ("""{"PASSWORD":"Hunter2024"}""", "upper case key"),
            ("""{"x-api-key":"k-1234567"}""", "x- prefix"),
            ("""{"client_secret":"abcdefgh"}""", "client_ secret"),
            ("""{"secret_key":"abcdefgh"}""", "secret_key"),
            ("""{"private-key":"MIIEvQIBADAN"}""", "private-key"),
            ("""{"auth_token":"eyJhbGciOi"}""", "auth_token"),
            ("""{"id_token":"eyJhbGciOi"}""", "id_token"),
            ("""{"refreshToken":"r-1234567"}""", "refreshToken"),
            ("""{"bearer_token":"b-1234567"}""", "bearer_token"),
            ("""{"signature":"0a1b2c3d4e"}""", "signature"),
            ("""{"passphrase":"correct horse"}""", "passphrase, a value with a space"),
            ("""{"passwd":"letmein1"}""", "passwd"),
            ("""{"token":"tok_123456"}""", "token"),
            ("""{"password":"***","token":"realtoken99"}""", "a masked key first, then an unmasked one"),
            ("""{"msg":"{\"token\":\"abcdef123\"}"}""", "JSON written in a JSON string (one level)"),
            ("""{"outer":"{\"inner\":\"{\\\"secret\\\":\\\"s3cr3tvalue\\\"}\"}"}""", "JSON two levels deep"),
            ("""{"body":"{\n  \"password\" :\n  \"hunter22\"}"}""", "escaped newlines around the colon"),
            ("request {\"password\": \"hunter22\"} failed", "JSON inside a text line"),
            ($"8=FIX.4.4{Soh}35=A{Soh}554=secretpw{Soh}10=000{Soh}", "FIX logon, SOH"),
            ("8=FIX.4.4|35=A|554=secretpw|10=1", "FIX logon, |"),
            ("8=FIX.4.4^A35=A^A554=pw12345^A10=1^A", "FIX logon, ^A as printed"),
            ("""{"fix":"8=FIX.4.4\u000135=A\u0001554=pw12345\u000110=1"}""", "FIX logon in JSON, \\u0001 escaped"),
            ("8=FIX.4.4|35=BE|925=newpass|10=1", "FIX user request, new password"),
            ("8=FIX.4.4;35=A;554=pw;10=1", "FIX, ; and a short password"),
            ("8=FIX.4.4 35=A 554=pw 10=1", "FIX, spaces"),
            ("logon sent\n35=A|554=pw|", "FIX on a later line of the message"),
        ];

        public static readonly IReadOnlyList<(string Line, string Reason)> Negatives =
        [
            ("""{"password":"***"}""", "masked by HSM"),
            ("""{"password":"<masked>"}""", "a placeholder in angle brackets"),
            ("""{"password":"[REDACTED]"}""", "a placeholder in brackets"),
            ("""{"password":"undefined"}""", "a placeholder word"),
            ("""{"password":"xxxxxxxx"}""", "x's"),
            ("""{"password":"########"}""", "#'s"),
            ("""{"password":"REDACTED_BY_GATEWAY"}""", "holds 'redacted'"),
            ("""{"password":"value-masked-here"}""", "holds 'masked'"),
            ("""{"password":"${DB_PASSWORD}"}""", "a variable reference"),
            ("""{"token":"{{ .token }}"}""", "a template"),
            ("""{"password":"(none)"}""", "a placeholder in parentheses"),
            ("""{"password":"short"}""", "5 characters"),
            ("""{"password":""}""", "empty"),
            ("""{"password":null}""", "not a string"),
            ("""{"password":12345678}""", "a number"),
            ("""{"passwordPolicy":"minimum8chars"}""", "a look-alike key (passwordPolicy)"),
            ("""{"tokenizer":"whitespace"}""", "a look-alike key (tokenizer)"),
            ("""{"secretary":"Jane Doe Smith"}""", "a look-alike key (secretary)"),
            ("""{"keyboard":"qwerty123"}""", "a look-alike key (keyboard)"),
            ("""{"api_keys_count":"1234567"}""", "a look-alike key (api_keys_count)"),
            ("""{"my_password_hint":"birthday"}""", "a key that only holds a credential word"),
            ("password=hunter22 user=bob", "key=value outside JSON is not counted"),
            ("connecting to https://bob:hunter22@db.example.com", "a URL"),
            ("8=FIX.4.4|35=D|554=secretpw|10=1", "554 outside a logon message"),
            ("8=FIX.4.4|35=A|554=***|10=1", "FIX masked by HSM"),
            ("8=FIX.4.4|35=A|554=<masked>|10=1", "FIX placeholder"),
            ("8=FIX.4.4|35=A|554=[hidden]|10=1", "FIX placeholder in brackets"),
            ("8=FIX.4.4|35=A|5540=value|10=1", "tag 5540, not 554"),
            ("8=FIX.4.4|35=A|1554=value|10=1", "tag 1554, not 554"),
            ("8=FIX.4.4|35=AB|554=secretpw|10=1", "35=AB is not a logon"),
            ("8=FIX.4.4|135=A|554=secretpw|10=1", "tag 135, not 35"),
            ("8=FIX.4.4|35=A|554=|10=1", "an empty password"),
            ("plain text line without anything", "nothing"),
        ];


        /// <summary>
        /// Whether the query counts the line, as the store runs it: a candidate when the JSON pattern, or the FIX context and
        /// tag patterns, match; the JSON value and the FIX value are the first matches; counted when the FIX value exists in a
        /// logon message, or the JSON value exists and is not a placeholder. Run here in .NET's engine.
        /// </summary>
        public static bool Counts(CredentialPatterns patterns, string line)
        {
            var json = Net(patterns.Json);
            var context = Net(patterns.FixContext);
            var fix = Net(patterns.Fix);
            var placeholder = Net(patterns.Placeholder);

            var candidate = json.IsMatch(line) || context.IsMatch(line) && fix.IsMatch(line);

            if (!candidate)
                return false;

            var credential = json.Match(line) is { Success: true } j ? j.Groups[CredentialPatterns.CredentialField].Value : string.Empty;
            var fixValue = fix.Match(line) is { Success: true } f ? f.Groups[CredentialPatterns.FixField].Value : string.Empty;

            return fixValue.Length > 0 && context.IsMatch(line) || credential.Length > 0 && !placeholder.IsMatch(credential);
        }

        /// <summary>
        /// The RE2 text in .NET's syntax: (?P&lt;name&gt;) is (?&lt;name&gt;). The rest reads alike for this corpus (RE2's \s
        /// is ASCII whitespace, .NET's any; the corpus has only ASCII whitespace).
        /// </summary>
        public static Regex Net(string re2) => new(re2.Replace("(?P<", "(?<"), RegexOptions.CultureInvariant);

        public static IEnumerable<object[]> PositiveCases => Positives.Select(p => new object[] { p.Line, p.Reason });

        public static IEnumerable<object[]> NegativeCases => Negatives.Select(p => new object[] { p.Line, p.Reason });
    }
}
