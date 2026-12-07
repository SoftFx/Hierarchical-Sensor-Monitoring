using System;
using System.Text;

namespace HSMServer.Core.LogSensors
{
    /// <summary>
    /// Where the sensors from logs live in a product (#2041): <c>.logs/&lt;application&gt;/&lt;log&gt;/&lt;sensor&gt;</c> for a
    /// stream, <c>.logs/&lt;sensor&gt;</c> for the product. A stream is identified by its application and log, <c>-</c> for
    /// one that is missing (owner decision 4).
    /// </summary>
    public static class LogSensorPaths
    {
        public const string Node = ".logs";

        public const string LinesName = "Lines";
        public const string BytesName = "Bytes";
        public const string LastLineName = "Last line";
        public const string CredentialsName = "Credentials in logs";
        public const string RuleFailuresName = "Rule failures";
        public const string DiagnosticName = "Log sensors";

        public const string Missing = "-";

        public const int MaxSegmentLength = 64;

        // Appended to an application whose segment is the name of a product-level sensor.
        public const string ApplicationSuffix = " (application)";


        /// <summary>
        /// A path segment from a stream field: '/', '\' and tab become '_', other control characters are dropped, the
        /// surrounding spaces trimmed (the server trims them anyway), at most 64 characters; empty becomes '-'.
        /// </summary>
        public static string Segment(string value)
        {
            if (string.IsNullOrEmpty(value))
                return Missing;

            var segment = new StringBuilder(Math.Min(value.Length, MaxSegmentLength * 2));

            foreach (var c in value)
            {
                if (c is '/' or '\\' or '\t')
                    segment.Append('_');
                else if (!char.IsControl(c))
                    segment.Append(c);
            }

            var text = segment.ToString().Trim();

            if (text.Length > MaxSegmentLength)
            {
                // Never cut a surrogate pair in half.
                var length = char.IsHighSurrogate(text[MaxSegmentLength - 1]) ? MaxSegmentLength - 1 : MaxSegmentLength;
                text = text[..length].TrimEnd();
            }

            return text.Length == 0 ? Missing : text;
        }

        public static string Stream(string application, string log, string name) => $"{Node}/{application}/{log}/{name}";

        public static string Product(string name) => $"{Node}/{name}";
    }
}
