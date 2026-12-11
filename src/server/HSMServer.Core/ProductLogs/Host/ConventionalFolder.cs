using System;
using System.Collections.Generic;
using System.Linq;

namespace HSMServer.Core.ProductLogs.Host
{
    /// <summary>
    /// The folders a collector's report may not name (#2118): the conventional log folder, every folder above it and every
    /// folder in it. It holds the lines of every product of a host and is allowed on every host by default, so a product
    /// would get other products' lines with nobody's approval. An administrator's own row of such a folder is allowed.
    /// </summary>
    public static class ConventionalFolder
    {
        /// <summary>Why such a report is refused: in the application's <c>Collector errors</c> and on the product's page.</summary>
        public const string ReportRefused = "This folder is, holds or is in the conventional log folder (/var/log/hsm, on Windows %ProgramData%\\HSM\\logs), " +
            "which the agent already reads as <module>/<kind>/<file> for its own product: no report is needed. " +
            "For another product, report a folder of its own or ask an administrator to add this one by hand.";

        // Where %ProgramData% is on a usual host, on any drive: where it is elsewhere, only the agent knows.
        private const string WindowsRoot = @"ProgramData\HSM\logs";


        /// <summary>Whether the row is a report that is refused: one stored before the rule stays, and is sent to no host.</summary>
        public static bool IsRefused(LogModuleFolder row) => row.IsReported && Overlaps(row.Folder);

        /// <summary>Whether a Linux or Windows folder is the conventional one, above it or in it, by its text.</summary>
        public static bool Overlaps(string folder)
        {
            if (string.IsNullOrEmpty(folder))
                return false;

            var windows = WindowsPaths.LooksLikeWindows(folder);
            var names = windows ? Names(folder[2..], '\\', '/') : Names(folder, '/');
            var root = windows ? Names(WindowsRoot, '\\') : Names(HostConfigurationComposer.ConventionalRoot, '/');

            // Zip ends with the shorter one: every name of it is the other's, so one holds the other. Vector takes a '[' of
            // a Linux folder as a pattern (/var/log/[h]sm), so such a name counts as any; a Windows folder has none.
            return names.Zip(root).All(pair => windows
                ? string.Equals(pair.First, pair.Second, StringComparison.OrdinalIgnoreCase)
                : pair.First == pair.Second || pair.First.Contains('['));
        }

        private static List<string> Names(string path, params char[] separators)
        {
            var names = new List<string>();

            foreach (var name in path.Split(separators))
                if (name == ".." && names.Count > 0)
                    names.RemoveAt(names.Count - 1);
                else if (name is not ("" or "." or ".."))
                    names.Add(name);

            return names;
        }
    }
}
