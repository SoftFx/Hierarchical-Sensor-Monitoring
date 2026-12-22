using System;

namespace HSMServer.Authentication
{
    /// <summary>
    /// Where a password sign-in returns to (#2034): the web UI of the bundled log store, which a reader who is not signed in
    /// on the address of an "Open logs" link reaches through the sign-in page. Only a local address under <c>/logs/</c> is
    /// followed; every other one, a missing one included, keeps the sign-in on /Home as before (the cookie middleware also
    /// names partial views and POST addresses as the return, and landing on those would be a new defect).
    /// </summary>
    public static class LogsSignInReturn
    {
        public const string LogsPrefix = "/logs/";

        // A link's query lists every log name of the product (the store takes queries up to 256 KiB, its
        // -search.maxQueryLen): the return is bounded only well above that.
        public const int MaxLength = 1024 * 1024;


        /// <summary>
        /// The address to return to, or null. <paramref name="returnUrl"/> is the form's, with the fragment the page's script
        /// added (vmui keeps its query there); <paramref name="isLocalUrl"/> is MVC's <c>Url.IsLocalUrl</c>.
        /// </summary>
        public static string Target(string returnUrl, Func<string, bool> isLocalUrl)
        {
            ArgumentNullException.ThrowIfNull(isLocalUrl);

            if (string.IsNullOrEmpty(returnUrl) || returnUrl.Length > MaxLength || !isLocalUrl(returnUrl))
                return null;

            // Printable ASCII only: it goes into the Location header as it is (the browser sends the fragment encoded).
            foreach (var c in returnUrl)
                if (c <= ' ' || c >= '\u007f' || c == '\\')
                    return null;

            var end = returnUrl.IndexOfAny(['?', '#']);
            var path = end < 0 ? returnUrl : returnUrl[..end];

            // The path as the server will read it: an encoded dot, slash or backslash must not walk out of /logs/.
            var decoded = path;

            for (var i = 0; i < 3; i++)
            {
                var next = Uri.UnescapeDataString(decoded);

                if (next == decoded)
                    break;

                decoded = next;
            }

            if (!path.StartsWith(LogsPrefix, StringComparison.Ordinal) || !decoded.StartsWith(LogsPrefix, StringComparison.Ordinal) ||
                decoded.Contains('\\') || decoded.Contains("//", StringComparison.Ordinal))
                return null;

            foreach (var segment in decoded.Split('/'))
                if (segment is "." or "..")
                    return null;

            return returnUrl;
        }

        /// <summary>
        /// The sign-in page again after a failed attempt, keeping the return: its path and query as the page's ReturnUrl, its
        /// fragment as the page's own (the browser keeps it, and the script adds it again on the next submit).
        /// </summary>
        public static string SignInPageFor(string target, string signInPath)
        {
            var hash = target.IndexOf('#');
            var address = hash < 0 ? target : target[..hash];

            return $"{signInPath}?ReturnUrl={Uri.EscapeDataString(address)}{(hash < 0 ? string.Empty : target[hash..])}";
        }
    }
}
