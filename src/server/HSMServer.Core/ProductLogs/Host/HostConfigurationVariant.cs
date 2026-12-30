using System;
using System.Collections.Generic;
using System.Linq;

namespace HSMServer.Core.ProductLogs.Host
{
    /// <summary>
    /// Which answer an agent asks for (#2118 part 6b, "one agent, many products"): the configuration of its own product, or
    /// that of another product of its host, fetched with that product's key, to run beside its own in its one Vector.
    /// The agent says it in <c>?as=</c> of <c>GET /api/agent/log-configuration</c>; missing means <see cref="Own"/>, the
    /// answer of every agent that predates the parameter.
    /// </summary>
    public enum HostConfigurationVariant : byte
    {
        Own = 0,
        Additional = 1,
    }


    public static class HostConfigurationVariants
    {
        public const string QueryParameter = "as";

        public static readonly HostConfigurationVariant[] All = [HostConfigurationVariant.Own, HostConfigurationVariant.Additional];


        /// <summary>
        /// The answer an agent asks for: empty or missing is <see cref="HostConfigurationVariant.Own"/>; <c>own</c> and
        /// <c>additional</c> in any case; anything else is not one (false).
        /// </summary>
        public static bool TryParse(string text, out HostConfigurationVariant variant)
        {
            variant = HostConfigurationVariant.Own;

            if (string.IsNullOrWhiteSpace(text))
                return true;

            switch (text.Trim().ToLowerInvariant())
            {
                case "own":
                    return true;

                case "additional":
                    variant = HostConfigurationVariant.Additional;
                    return true;

                default:
                    return false;
            }
        }

        /// <summary>The answer as the wire spells it: <c>own</c> or <c>additional</c>.</summary>
        public static string Name(this HostConfigurationVariant variant) => variant switch
        {
            HostConfigurationVariant.Own => "own",
            HostConfigurationVariant.Additional => "additional",
            _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, null),
        };
    }


    /// <summary>
    /// The names of one host configuration (#2118 part 6b): every component id, every file name and every secret key the
    /// composer writes goes through it. <see cref="Own"/> leaves them as they always were, so an agent's own product keeps
    /// its names, versions and read positions. <see cref="Additional"/> puts the product's tag (<see cref="TagOf"/>,
    /// <c>p</c> and the first 8 hex digits of its id) in front of each: <c>&lt;tag&gt;-&lt;id&gt;</c> for a component id
    /// and a file name, <c>&lt;tag&gt;.&lt;key&gt;</c> for a secret key.
    ///
    /// An additional answer never shares a name with an own answer, whatever the sources are called: every own component
    /// id starts with <c>src-</c>, <c>stamp-</c>, <c>p-</c>, <c>logs_</c> or <c>store-</c>, every own file is
    /// <c>pipeline.json</c> or <c>source-*.json</c>, and no own secret key has a <c>.</c> (a storage class has none), while
    /// every additional name starts with <c>p</c> and a hex digit and every additional secret key has one. Two additional
    /// answers never share a name while their tags differ; the server refuses the additional answer of a product whose tag
    /// an older product has (<c>HostLogConfigurationService</c>).
    ///
    /// The tag takes room in the 64 characters of a component id or a file stem: the source keys of an additional answer
    /// are shortened by its length (<see cref="MaxPlainKey"/>), so its longest name is as long as an own answer's.
    /// </summary>
    public sealed class HostNaming
    {
        // KeyOf's longest plain key of an own answer.
        public const int OwnMaxPlainKey = 40;

        public static HostNaming Own { get; } = new(null);


        private HostNaming(string tag) => Tag = tag;


        /// <summary>The product's tag, null for an own answer.</summary>
        public string Tag { get; }

        /// <summary>The longest plain part of a source key (<c>HostConfigurationComposer.KeyOf</c>).</summary>
        public int MaxPlainKey => Tag is null ? OwnMaxPlainKey : OwnMaxPlainKey - Tag.Length - 1;

        public static HostNaming Additional(Guid productId) => new(TagOf(productId));

        public static HostNaming For(HostConfigurationVariant variant, Guid productId) =>
            variant == HostConfigurationVariant.Additional ? Additional(productId) : Own;

        /// <summary>A product's tag: <c>p</c> and the first 8 hex digits of its id, lower case.</summary>
        public static string TagOf(Guid productId) => "p" + productId.ToString("N")[..8];

        /// <summary>Whether a component id is an additional product's (<c>p</c>, 8 hex digits, <c>-</c>), as the agents tell them (additional.rs, tag_of_name).</summary>
        public static bool IsTagged(string id) =>
            id is { Length: > 10 } && id[0] == 'p' && id[9] == '-' && id[1..9].All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

        /// <summary>
        /// Whether another of <paramref name="products"/> has the product's tag and is older (created earlier; at the same
        /// time, the lower id). Two products whose ids begin with the same 8 hex digits would name their additional answers
        /// alike, so the tag is the older product's and the other is not served as an additional product: the older one
        /// keeps working when a newer product with its tag is created.
        /// </summary>
        public static bool IsTakenByAnOlderProduct(Guid productId, DateTime created, IEnumerable<(Guid Id, DateTime Created)> products)
        {
            var tag = TagOf(productId);

            return products.Any(p => p.Id != productId && TagOf(p.Id) == tag &&
                                     (p.Created < created || p.Created == created && p.Id.CompareTo(productId) < 0));
        }

        /// <summary>A component id (or the prefix of a family of ids).</summary>
        public string Id(string id) => Tag is null ? id : $"{Tag}-{id}";

        /// <summary>A file name (<c>&lt;stem&gt;.json</c>).</summary>
        public string File(string name) => Tag is null ? name : $"{Tag}-{name}";

        /// <summary>A secret key, as the store backend's <c>SECRET[store.&lt;key&gt;]</c> names it.</summary>
        public string SecretKey(string key) => Tag is null ? key : $"{Tag}.{key}";
    }
}
