using System;
using HSMDataCollector.Core;

namespace HSMDataCollector.Client
{
    internal sealed class Endpoints
    {
        internal string ConnectionAddress { get; }


        internal string AddOrUpdateSensor => $"{ConnectionAddress}/addOrUpdate";

        internal string CommandsList => $"{ConnectionAddress}/commands";


        internal string Bool => $"{ConnectionAddress}/bool";

        internal string Integer => $"{ConnectionAddress}/int";

        internal string Double => $"{ConnectionAddress}/double";

        internal string String => $"{ConnectionAddress}/string";

        internal string Timespan => $"{ConnectionAddress}/timespan";

        internal string Version => $"{ConnectionAddress}/version";

        internal string Rate => $"{ConnectionAddress}/rate";

        internal string Enum => $"{ConnectionAddress}/enum";


        internal string DoubleBar => $"{ConnectionAddress}/doubleBar";

        internal string IntBar => $"{ConnectionAddress}/intBar";


        internal string List => $"{ConnectionAddress}/list";

        internal string File => $"{ConnectionAddress}/file";


        internal string TestConnection => $"{ConnectionAddress}/testConnection";


        internal Endpoints(CollectorOptions options)
        {
            var builder = BuildUri(options);

            ConnectionAddress = $"{builder.Uri}";
        }


        /// <summary>
        /// <see cref="ConnectionAddress"/> as every route uses it, without the userinfo that a
        /// <see cref="CollectorOptions.ServerAddress"/> of the form https://user:password@host
        /// carries in it. For the log of Start (#2006): the address is written there, a password is not.
        /// </summary>
        internal static string ConnectionAddressForLog(CollectorOptions options) => WithoutUserInfo(BuildUri(options).Uri);

        /// <summary>
        /// <paramref name="address"/> without the userinfo it may carry. An address built from a
        /// <see cref="CollectorOptions.ServerAddress"/> of the form https://user:password@host keeps it,
        /// and so does the session address built from <see cref="ConnectionAddress"/>. For every line
        /// that names the server (#2006, #2017): a credential has no business in a log line, nor in the
        /// Collector errors sensor, which is where a reported error goes too.
        /// </summary>
        internal static string WithoutUserInfo(Uri address)
        {
            var builder = new UriBuilder(address);
            builder.UserName = string.Empty;
            builder.Password = string.Empty;

            return $"{builder.Uri}";
        }


        private static UriBuilder BuildUri(CollectorOptions options)
        {
            var hasExplicitScheme = Uri.TryCreate(options.ServerUrl, UriKind.Absolute, out var explicitUri)
                                    && !string.IsNullOrEmpty(explicitUri.Scheme);
            var builder = new UriBuilder(options.ServerUrl)
            {
                Port = options.Port,
                Path = "api/sensors",
            };

            if (!hasExplicitScheme)
                builder.Scheme = "https";
            else if (string.Equals(builder.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                     && !options.AllowPlaintextTransport)
                builder.Scheme = Uri.UriSchemeHttps;

            return builder;
        }
    }
}
