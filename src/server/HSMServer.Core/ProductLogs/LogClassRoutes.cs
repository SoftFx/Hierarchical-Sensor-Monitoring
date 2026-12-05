using System.Linq;
using System.Text.RegularExpressions;

namespace HSMServer.Core.ProductLogs
{
    /// <summary>
    /// The storage class of an application and log on the server, as the class routes of a product type give it (#2042):
    /// the type's first matching route, else the default the caller passes (the type's default class, then the store's).
    /// The host configuration (step 3) and the log catalog (step 7) read it here, so the class the catalog names is the
    /// one the hosts write to. The hosts run the same rule in VRL (<c>LogVrlGenerator.ClassRoutes</c>).
    /// </summary>
    public static class LogClassRoutes
    {
        public static string ClassOf(LogProductType type, string application, string log, string defaultClass) =>
            type?.ClassRoutes.FirstOrDefault(r => GlobMatches(r.Application, application) && GlobMatches(r.Log, log))?.Class ?? defaultClass;

        /// <summary>A glob of a rule over the whole value: <c>*</c> any run of characters, <c>?</c> one; <c>"*"</c> matches every value.</summary>
        public static bool GlobMatches(string glob, string value) =>
            glob == "*" || Regex.IsMatch(value, "^" + Regex.Escape(glob).Replace("\\*", ".*").Replace("\\?", ".") + "$");
    }
}
