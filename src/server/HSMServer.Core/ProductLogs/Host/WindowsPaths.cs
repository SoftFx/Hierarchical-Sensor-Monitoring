using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace HSMServer.Core.ProductLogs.Host
{
    /// <summary>
    /// The Windows folder paths and file masks a Windows agent reads (#2040, part W2), checked the same way where an
    /// administrator saves a source (<see cref="ProductLogsValidator"/>) and where the server checks the configuration it
    /// sends (<see cref="HostConfigurationSchema"/>). Only what names one file in one way is taken: a drive-letter path,
    /// never UNC or a device path (<c>\\server\share</c>, <c>\\?\</c>, <c>\\.\</c>), no alternate data stream (a <c>:</c>
    /// other than the drive's), no part that Windows rewrites (trailing dots or spaces), no 8.3 short name (<c>PROGRA~1</c>,
    /// another spelling of a long name the agent's policy would compare by prefix), no reserved device name; and, as all
    /// the host configuration's text, printable ASCII only and no <c>{{</c> (non-ASCII folder names are not supported yet).
    /// </summary>
    public static partial class WindowsPaths
    {
        public const int MaxPathLength = 1024;

        // Characters Windows refuses in a name (besides the separators and ':'); '*' and '?' are wildcards in a mask.
        private static readonly char[] Forbidden = ['<', '>', '"', '|'];

        private static readonly char[] Wildcards = ['*', '?', '[', ']', '{', '}'];

        // A device name, alone or with an extension, in any case (CON, NUL.txt, COM1, LPT9, COM¹, CONIN$).
        [GeneratedRegex(@"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³]|CONIN\$|CONOUT\$)(\..*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex DeviceNameRegex();

        // An 8.3 short name: '~' and a digit (PROGRA~1, LOGFIL~2.TXT).
        [GeneratedRegex("~[0-9]")]
        private static partial Regex ShortNameRegex();

        [GeneratedRegex("^[A-Za-z]:[\\\\/]")]
        private static partial Regex DriveRootRegex();


        /// <summary>Whether the path starts like a Windows path: a drive letter, or a UNC or device prefix.</summary>
        public static bool LooksLikeWindows(string path) =>
            path is not null && (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':' || path.StartsWith(@"\\", StringComparison.Ordinal));

        /// <summary>A folder a Windows source reads (<c>C:\Logs\App</c>): null when it is taken, else the problem.</summary>
        public static string CheckFolder(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length > MaxPathLength)
                return $"a path of 1 to {MaxPathLength} characters";

            if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
                return @"a UNC or device path (\\server\share, \\?\, \\.\) is not read: a drive-letter path (C:\Logs\App)";

            if (!DriveRootRegex().IsMatch(path))
                return @"an absolute drive-letter path (C:\Logs\App)";

            if (path.IndexOfAny(Wildcards) >= 0)
                return "the path names a folder; file masks go to 'include'";

            var parts = path[3..].Split('\\', '/');

            // One trailing separator is allowed (C:\Logs\); the drive's root itself (C:\) is too.
            if (parts.Length > 1 && parts[^1].Length == 0)
                parts = parts[..^1];

            if (parts.Length == 1 && parts[0].Length == 0)
                return null;

            foreach (var part in parts)
                if (CheckPart(part, mask: false) is { } problem)
                    return problem;

            return null;
        }

        /// <summary>A file mask relative to a Windows folder (<c>*.log</c>, <c>Archives\*.txt</c>): null when it is taken, else the problem.</summary>
        public static string CheckMask(string mask)
        {
            if (string.IsNullOrEmpty(mask) || mask.Length > 256)
                return "a mask of 1 to 256 characters";

            if (mask[0] is '\\' or '/' || mask.Length >= 2 && mask[1] == ':')
                return "a mask relative to the folder, not an absolute path";

            foreach (var part in mask.Split('\\', '/'))
            {
                if (HostConfigurationSchema.IsRefusedPatternPart(part))
                    return $"the part '{part}': no empty, '.' or '..' part, no wildcard in a part that starts with '.'";

                if (CheckPart(part, mask: true) is { } problem)
                    return problem;
            }

            return null;
        }

        // One name of a path or mask. A mask's wildcards are the glob's; everything else must be one plain Windows name.
        private static string CheckPart(string part, bool mask)
        {
            if (part is "" or "." or "..")
                return "no empty, '.' or '..' part";

            if (part.Any(c => c < 0x20 || c == 0x7f) || part.IndexOfAny(Forbidden) >= 0)
                return $"the part '{part}' has a character Windows does not allow in a name (<, >, \", | or a control character)";

            if (part.Contains(':'))
                return $"the part '{part}' names an alternate data stream (':' only after the drive letter)";

            // The host configuration carries printable ASCII only and no template (HostConfigurationSchema.Plain).
            if (HostConfigurationSchema.CheckPlainName(part) is { } notPlain)
                return $"the part '{part}': {notPlain}";

            if (!mask && part.IndexOfAny(Wildcards) >= 0)
                return "no wildcard in a folder";

            if (part.EndsWith('.') || part.EndsWith(' '))
                return $"the part '{part}' ends with a dot or a space (Windows drops them, so it names another file)";

            if (ShortNameRegex().IsMatch(part))
                return $"the part '{part}' is an 8.3 short name ('~' and a digit): use the long name";

            if (DeviceNameRegex().IsMatch(part.TrimEnd(' ')))
                return $"the part '{part}' is a reserved device name (CON, PRN, AUX, NUL, COM1-9, LPT1-9)";

            return null;
        }
    }
}
