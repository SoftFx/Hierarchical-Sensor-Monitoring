using System;

namespace HSMServer.ServerConfiguration
{
    // Where the "Open logs" links open the bundled store's web UI (#2034). Only the links use it: where the hosts write
    // (LogStore.Bundled.PublicUrl), what HSM reads from and the host configuration stay as they are. Empty: the links
    // stay relative, on the address HSM is opened at. Read on every link, so a save applies without a restart.
    public sealed class LogsUiConfig
    {
        public const string AddressExample = "https://logs.example.com";


        public string Address { get; set; } = string.Empty;


        /// <summary>
        /// The origin the links get as a prefix (<c>https://logs.example.com</c>, without a trailing slash), or an empty
        /// string for none. <paramref name="error"/> says why a value is refused; a refused value gives no prefix.
        /// </summary>
        public static string Origin(string address, out string error)
        {
            error = null;

            var text = address?.Trim() ?? string.Empty;

            if (text.Length == 0)
                return string.Empty;

            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                error = $"The address must start with http:// or https://, such as {AddressExample}.";
            else if (uri.UserInfo.Length > 0)
                error = "The address must not hold a user name or password.";
            else if (text.Contains('?') || text.Contains('#'))
                error = "The address must not hold a query (?) or a fragment (#).";
            else if (uri.AbsolutePath != "/" || text.Contains('\\') || RawPath(text) is not ("" or "/"))
                error = $"The address is an origin only, without a path: the links add /logs/... themselves, such as {AddressExample}.";

            return error is null ? uri.GetLeftPart(UriPartial.Authority) : string.Empty;
        }

        // The path as typed, before Uri removes dot segments (https://logs.example.com/a/../ reads as the origin).
        private static string RawPath(string text)
        {
            var authority = text.IndexOf("://", StringComparison.Ordinal);
            var rest = authority < 0 ? text : text[(authority + 3)..];
            var slash = rest.IndexOf('/');

            return slash < 0 ? string.Empty : rest[slash..];
        }
    }
}
