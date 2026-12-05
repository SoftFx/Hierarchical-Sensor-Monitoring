using System;

namespace HSMServer.Core.LogStore
{
    /// <summary>
    /// Where a reader outside HSM (a person, an AI agent with the log catalog, #2042) queries one class and tenant of the
    /// store, and with what access. Never a write address, never a login.
    /// </summary>
    public sealed record LogQueryAddress
    {
        // Through what the store is read: "store" (straight to the store, under its own access), "gate" (HSM's read
        // gate, step 4) or "none" (not readable from outside yet; Unavailable says why).
        public required string Via { get; init; }

        // The base address the query API's paths (/select/logsql/...) are appended to; null when it cannot be read.
        public string Url { get; init; }

        // The store's web UI, for a person; null when there is none.
        public string Ui { get; init; }

        // What the reader authenticates with: "storeLogin" (a read login of the store, from its operator), "hsmToken"
        // (an HSM API token, at the gate) or "none".
        public required string Auth { get; init; }

        // Why the class and tenant cannot be queried; null when it can.
        public string Unavailable { get; init; }
    }


    /// <summary>
    /// The query addresses readers are given (#2042). <see cref="StoreQueryAddresses"/> gives the store's own address; for
    /// the bundled store <see cref="LogGateQueryAddresses"/> gives HSM's read gate (#2039). The catalog's shape is the same.
    /// </summary>
    public interface ILogQueryAddresses
    {
        // How readers reach the store as a whole: "store", "gate", "none", or "off" while no store is configured.
        string ReadPath { get; }

        LogQueryAddress Of(LogStoreTarget target);
    }


    /// <summary>
    /// The store's own addresses: an existing store's query address (its QueryUrl, else its ReadUrl, never its write
    /// address; neither set: unavailable), under the store's own access. The bundled store is read from outside only
    /// through HSM's read gate (<see cref="LogGateQueryAddresses"/>), so here it has no address. An address with a user
    /// part is never given: it may hold a password.
    /// </summary>
    public sealed class StoreQueryAddresses : ILogQueryAddresses
    {
        public const string BundledUnavailable = "read only through HSM's read gate";

        public const string NoReadAddressUnavailable = "no read address is set for this class (QueryUrl or ReadUrl); ask the store's operator";

        public const string UserPartUnavailable = "the query address has a user part, which is never shown; ask the store's operator";

        private readonly LogStoreOptions _options;


        public StoreQueryAddresses(LogStoreOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
        }


        public string ReadPath => _options.Mode switch
        {
            LogStoreMode.Existing => "store",
            LogStoreMode.Bundled => "none",
            _ => "off",
        };


        public LogQueryAddress Of(LogStoreTarget target)
        {
            ArgumentNullException.ThrowIfNull(target);

            if (target.IsBundled)
                return new LogQueryAddress { Via = "none", Auth = "none", Unavailable = BundledUnavailable };

            // QueryUri only: ReadUri falls back to the write address, which is never published.
            var url = target.QueryUri;

            if (url is null)
                return new LogQueryAddress { Via = "store", Auth = "storeLogin", Unavailable = NoReadAddressUnavailable };

            if (HasUserPart(url))
                return new LogQueryAddress { Via = "store", Auth = "storeLogin", Unavailable = UserPartUnavailable };

            return new LogQueryAddress
            {
                Via = "store",
                Url = Clean(url),
                Ui = HasUserPart(target.UiUri) ? null : Clean(target.UiUri),
                Auth = "storeLogin",
            };
        }


        private static bool HasUserPart(Uri uri) => uri is not null && !string.IsNullOrEmpty(uri.UserInfo);

        // Scheme, host, port and path prefix, without a trailing slash: the query API's paths are appended to it.
        private static string Clean(Uri uri) => uri?.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }


    /// <summary>
    /// The read gate's addresses (#2039, ADR-0026 points 21 and 23): the bundled store is read at HSM's own address,
    /// <c>https://&lt;HSM&gt;/logs/&lt;class&gt;</c>, with an HSM API token (or the web session, for vmui); Caddy asks HSM
    /// who reads and forces the tenant and the filter of the reader's log names. A store that is not bundled keeps its own
    /// access (decision 13) and its own addresses.
    /// </summary>
    public sealed class LogGateQueryAddresses : ILogQueryAddresses
    {
        // The web UI under a class's address; the query API's paths are appended to the address itself.
        public const string UiPath = "/select/vmui/";

        private readonly StoreQueryAddresses _store;


        public LogGateQueryAddresses(LogStoreOptions options)
        {
            _store = new StoreQueryAddresses(options ?? throw new ArgumentNullException(nameof(options)));
        }


        public string ReadPath => "gate";


        public LogQueryAddress Of(LogStoreTarget target)
        {
            ArgumentNullException.ThrowIfNull(target);

            if (!target.IsBundled)
                return _store.Of(target);

            // The bundled store's write address is HSM's own address and the class's route; the read route is beside it.
            var url = target.WriteUri.GetLeftPart(UriPartial.Path).TrimEnd('/');

            return new LogQueryAddress
            {
                Via = "gate",
                Url = url,
                Ui = url + UiPath,
                Auth = "hsmToken",
            };
        }
    }
}
