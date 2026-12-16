using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace HSMServer.Core.ProductLogs.Host
{
    public enum AgentLogReportKind : byte
    {
        // The agent ships the product, and what it says of it cannot be read (or is not there yet).
        Unreadable = 0,

        Applied = 1,

        // The agent has the configuration; what became of it is not reported yet.
        HandedOver = 2,

        // The server had nothing to send when the agent last asked.
        NothingToSend = 3,

        // The server does not take the key the agent has, or the key may not send logs.
        KeyRefused = 4,

        // Not (fully) in effect, or not fetched.
        NotApplied = 5,
    }


    /// <summary>
    /// What an agent says of one product's host configuration. <see cref="Version"/>: the version it names, null when none.
    /// <see cref="Said"/>: the agent's own words, read by <see cref="ProductLogHosts"/> only: on an agent that ships several
    /// products they may name the others' components, files and folders, so they are never shown.
    /// </summary>
    public sealed partial record AgentLogReport(AgentLogReportKind Kind, string Version = null, string Said = "")
    {
        // "<version> stays in effect" (shipper.rs), "<version> is in effect", "<version> is partly in effect" (sensors.rs).
        [GeneratedRegex("([0-9a-f]{16}) (?:stays|is|is partly) in effect", RegexOptions.RightToLeft)]
        internal static partial Regex StaysInEffect();

        // The version named is not in effect: not fetched, not taken by the part of the agent that applies it, or not yet.
        [GeneratedRegex("^not fetched: |not handed over to the helper|not fully applied: (?:not fetched: |not applied yet$|[^:]{1,60} (?:did not take it: |has not taken it ))|; nothing is in effect$|; its files in effect stay$")]
        private static partial Regex IsNotInEffect();


        /// <summary>The version the host runs, in whole or in part, by what the agent says; null when it does not say it.</summary>
        public string InEffect => Kind switch
        {
            AgentLogReportKind.Applied => Version,
            AgentLogReportKind.NotApplied when StaysInEffect().Match(Said) is { Success: true } kept => kept.Groups[1].Value,
            AgentLogReportKind.NotApplied when !IsNotInEffect().IsMatch(Said) => Version,
            _ => null,
        };
    }


    /// <summary>
    /// Reads what an agent of another product says of one product it also ships (#2118 part 6c), from its sensor
    /// <c>Product logs/Other products</c>. The agents write the text (<c>product_keys.rs</c> report and with_products,
    /// <c>shipper.rs</c> states, <c>status.rs</c> AdditionalStatus::line) as
    /// <c>serves also: A, B[; a key in &lt;file&gt; line N: &lt;problem&gt;]; A: &lt;state&gt;; B: &lt;state&gt;</c>, cut
    /// with "…" at its length limit. Names and reasons may hold every delimiter, so an entry is taken only where a state
    /// follows the product's whole name, never where that is a part of a longer known name; two such places, or none for a
    /// product the text lists, are <see cref="AgentLogReportKind.Unreadable"/>.
    /// </summary>
    public static partial class OtherProductsReport
    {
        private const string Serves = "serves also: ";

        // product_keys.rs, MAX_PRODUCT_CHARS.
        private const int MaxNameLength = 200;

        private const string State =
            @"(?:applied (?:(?<version>[0-9a-f]{16})|(?<unknown>\?))(?=$|;|…)" +
            @"|(?:(?<version>[0-9a-f]{16})|\?|none) (?:(?<refused>not fully applied: |not handed over to the helper)|(?<handed>handed over to the helper))" +
            @"|(?<nothing>nothing to send)(?=$|;|…)" +
            @"|(?<key>the server refuses the key \(40[13]\))" +
            @"|(?<refused>not fetched: ))";

        [GeneratedRegex(@"\G" + State)]
        private static partial Regex StateHere();

        [GeneratedRegex("(?<=: )" + State)]
        private static partial Regex AnyState();

        // Where a product's state ends, and the list of names: at a key's problem or the next product's state.
        [GeneratedRegex("; (?:a key in |[^;]*?: " + State + ")")]
        private static partial Regex NextEntry();


        /// <summary>
        /// What <paramref name="text"/> says of the product; null when the agent does not ship it. <paramref name="name"/>:
        /// the product's name now, <paramref name="otherNames"/>: every other product's. <paramref name="isOurs"/>: whether
        /// a version is one of the product's, which finds a product the agent still calls by an earlier name (it asks for the
        /// names every hour) when no entry has its name now; <paramref name="isForeign"/>: whether it is another product's.
        /// </summary>
        public static AgentLogReport Find(string text, string name, IEnumerable<string> otherNames, Func<string, bool> isOurs, Func<string, bool> isForeign)
        {
            name = Clean(name);

            if (name.Length == 0 || text is null || !text.StartsWith("serves ", StringComparison.Ordinal))
                return null;

            var longer = otherNames.Select(Clean).Where(o => o.Length > name.Length && o.Contains(name, StringComparison.Ordinal)).ToList();
            var entries = Places(text, "; ", name, ": ", longer).Select(at => StateHere().Match(text, at)).Where(m => m.Success).ToList();

            // Another product had this name when the agent last asked.
            var isAnothers = entries.Any(m => m.Groups["version"].Success && isForeign(m.Groups["version"].Value));

            if (entries.Count == 0 || isAnothers)
                entries = AnyState().Matches(text).Where(m => m.Groups["version"].Success && isOurs(m.Groups["version"].Value) && IsEntry(text, m.Index)).ToList();

            if (isAnothers && entries.Count == 0)
                return null;

            if (entries.Count > 0)
                return entries.Count == 1 ? Read(text, entries[0]) : new AgentLogReport(AgentLogReportKind.Unreadable);

            if (text.Contains($": the key of '{name}' may not send logs: ", StringComparison.Ordinal))
                return new AgentLogReport(AgentLogReportKind.KeyRefused, Said: "may not send logs");

            if (!text.StartsWith(Serves, StringComparison.Ordinal))
                return null;

            var listed = $", {text[Serves.Length..EndOf(text, 0)].TrimEnd('…')}, ";

            // The last name of the list is followed by the first state, which may be cut or of a form not known here.
            var isListed = Places(listed, ", ", name, ", ", longer).Count > 0 ||
                           Places(listed, ", ", name, "; ", longer).Count > 0 && (text.EndsWith('…') || Places(text, "; ", name, ": ", longer).Count > 0);

            return isListed ? new AgentLogReport(AgentLogReportKind.Unreadable) : null;
        }


        // Whether the state at this place is an entry's: a name the text lists before it stands between "; " and ": ".
        private static bool IsEntry(string text, int state)
        {
            for (var at = text.LastIndexOf("; ", state, StringComparison.Ordinal); at >= Serves.Length; at = text.LastIndexOf("; ", at, StringComparison.Ordinal))
            {
                var listed = $", {text[Serves.Length..(at + 2)]}";
                var name = text[(at + 2)..(state - 2)];

                if (listed.Contains($", {name}, ", StringComparison.Ordinal) || listed.Contains($", {name}; ", StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        private static AgentLogReport Read(string text, Match state)
        {
            var kind = state.Groups["refused"].Success ? AgentLogReportKind.NotApplied
                : state.Groups["handed"].Success ? AgentLogReportKind.HandedOver
                : state.Groups["nothing"].Success ? AgentLogReportKind.NothingToSend
                : state.Groups["key"].Success ? AgentLogReportKind.KeyRefused
                // Its configuration could not be read after a restart: what is in effect goes on, of which version is not known.
                : state.Groups["unknown"].Success ? AgentLogReportKind.Unreadable
                : AgentLogReportKind.Applied;

            return new AgentLogReport(kind, state.Groups["version"] is { Success: true } version ? version.Value : null,
                text[state.Index..EndOf(text, state.Index + state.Length)]);
        }

        private static int EndOf(string text, int from) => NextEntry().Match(text, from) is { Success: true } next ? next.Index : text.Length;

        // Where the text goes on after "<before><name><after>", without the places that are a part of a longer name.
        private static List<int> Places(string text, string before, string name, string after, List<string> longer)
        {
            var places = new List<int>();
            var entry = before + name + after;

            bool IsPartOf(string other, int at)
            {
                for (var k = other.IndexOf(name, StringComparison.Ordinal); k >= 0; k = other.IndexOf(name, k + 1, StringComparison.Ordinal))
                    if (at >= k && text.AsSpan(at - k).StartsWith(before + other + after, StringComparison.Ordinal))
                        return true;

                return false;
            }

            for (var at = text.IndexOf(entry, StringComparison.Ordinal); at >= 0; at = text.IndexOf(entry, at + 1, StringComparison.Ordinal))
                if (!longer.Any(other => IsPartOf(other, at)))
                    places.Add(at + entry.Length);

            return places;
        }

        // A product's name as the agents keep it (product_keys.rs, clean): cut by Unicode characters, not by UTF-16 units.
        private static string Clean(string name)
        {
            var clean = string.Concat((name ?? string.Empty).Select(c => char.IsControl(c) ? ' ' : c)).Trim();

            return clean.EnumerateRunes().Count() <= MaxNameLength ? clean : string.Concat(clean.EnumerateRunes().Take(MaxNameLength)) + "…";
        }
    }
}
