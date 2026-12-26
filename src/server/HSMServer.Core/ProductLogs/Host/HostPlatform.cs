using System;

namespace HSMServer.Core.ProductLogs.Host
{
    /// <summary>
    /// The system of the hosts a host configuration is composed for (#2040, part W2): a product with Linux and Windows hosts
    /// has one composition per platform. An agent states its platform in the <c>X-Agent-Platform</c> header (directives) and
    /// in <c>?platform=</c> (fetching the configuration); a missing value means <see cref="Linux"/>, the platform of every
    /// agent that predates the header.
    /// </summary>
    public enum HostPlatform : byte
    {
        Linux = 0,
        Windows = 1,
    }


    public static class HostPlatforms
    {
        public const string Header = "X-Agent-Platform";
        public const string QueryParameter = "platform";

        public static readonly HostPlatform[] All = [HostPlatform.Linux, HostPlatform.Windows];


        /// <summary>
        /// The platform an agent states: empty or missing is <see cref="HostPlatform.Linux"/>; <c>linux</c> and <c>windows</c>
        /// in any case; anything else is not a platform (false).
        /// </summary>
        public static bool TryParse(string text, out HostPlatform platform)
        {
            platform = HostPlatform.Linux;

            if (string.IsNullOrWhiteSpace(text))
                return true;

            switch (text.Trim().ToLowerInvariant())
            {
                case "linux":
                    return true;

                case "windows":
                    platform = HostPlatform.Windows;
                    return true;

                default:
                    return false;
            }
        }

        /// <summary>The platform as the wire spells it: <c>linux</c> or <c>windows</c>.</summary>
        public static string Name(this HostPlatform platform) => platform switch
        {
            HostPlatform.Linux => "linux",
            HostPlatform.Windows => "windows",
            _ => throw new ArgumentOutOfRangeException(nameof(platform), platform, null),
        };
    }
}
