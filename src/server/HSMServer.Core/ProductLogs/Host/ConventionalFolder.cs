using System;
using System.Collections.Generic;
using System.Linq;

namespace HSMServer.Core.ProductLogs.Host
{
    /// <summary>
    /// The folders a collector's report may not name (#2118): the conventional log folder, every folder above it and every
    /// folder in it. It holds the lines of every product of a host and is allowed on every host by default, so a product
    /// would get other products' lines with nobody's approval. An administrator's own row of such a folder is allowed, and
    /// read through the type's categories only: a declared mask is the application's to change, so it stays unread there.
    /// </summary>
    public static class ConventionalFolder
    {
        /// <summary>Why such a report is refused: in the application's <c>Collector errors</c> and on the product's page.</summary>
        public const string ReportRefused = "This folder is, holds or is in the conventional log folder (/var/log/hsm, on Windows %ProgramData%\\HSM\\logs), " +
            "which the agent already reads as <module>/<kind>/<file> for its own product: no report is needed. " +
            "For another product, report a folder of its own or ask an administrator to add this one by hand.";

        /// <summary>Why a kind a module declared is not read in such a folder an administrator entered: on the category's line.</summary>
        public const string DeclaredNotRead = "Not read here: the conventional log folder holds other products' logs too, so only the product type's " +
            "categories are read in it, and the application declares this one.";

        // Where %ProgramData% is on a usual host, on any drive: where it is elsewhere, only the agent knows.
        private const string WindowsRoot = @"ProgramData\HSM\logs";


        /// <summary>Whether the row is a report that is refused: one stored before the rule stays, and is sent to no host.</summary>
        public static bool IsRefused(LogModuleFolder row) => row.IsReported && Overlaps(row.Folder);

        /// <summary>
        /// Why a source of the module table is not read for its folder, or null: a collector's report of such a folder (one
        /// stored before reports of it were refused), or a declared kind in such a folder an administrator entered.
        /// </summary>
        public static string NotRead(LogSource source, bool declared) => !Overlaps(source.Path) ? null
            : source.Origin == LogSourceOrigin.Collector ? ReportRefused
            : declared ? DeclaredNotRead
            : null;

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
