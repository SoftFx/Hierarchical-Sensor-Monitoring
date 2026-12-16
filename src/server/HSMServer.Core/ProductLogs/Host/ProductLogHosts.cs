using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace HSMServer.Core.ProductLogs.Host
{
    public enum ProductLogHostState : byte
    {
        // Worst first: of two agents on one host the worst is shown.
        Refused = 0,
        Waiting = 1,
        Applied = 2,
    }


    /// <summary>
    /// A host whose agent ships the product's logs (#2118 part 6d), of the product itself or of another product (part 6c).
    /// <see cref="Host"/>: the host's name; null when the agent does not say it (a Linux agent before 0.18.16).
    /// <see cref="Text"/>: one of the fixed sentences of <see cref="ProductLogHosts"/>, never the agent's words.
    /// <see cref="Platform"/>: whose configuration it names; null when not known. <see cref="Shared"/>: the agent of
    /// another product. <see cref="RefusedFolders"/>: the module folders of this product the host does not allow.
    /// <see cref="Sources"/>: on the host of another product's agent that runs this product's configuration with module
    /// containers (the Linux agent 0.18.18, #2118), what it posts of this product's container sources in its own product's
    /// tree (<c>Product logs/Sources/&lt;tag&gt;-src-*</c>), each with this product's source id: whether it reads their
    /// containers or another product does (its claims). Null for every other host: such an agent reports its whole
    /// configuration only. <see cref="RefusedSources"/>: on a <see cref="ProductLogHostState.Refused"/> host that refuses
    /// some sources of the product alone and runs the rest of the current configuration, those sources by their ids; null
    /// when the report does not say that (the whole is refused, or which part is not known).
    /// </summary>
    public sealed record ProductLogHost(string Host, ProductLogHostState State, string Text, DateTime LastReport, bool Silent, HostPlatform? Platform, bool Shared,
        IReadOnlyList<string> RefusedFolders, IReadOnlyList<HostReportedSource> Sources = null, IReadOnlyDictionary<string, ProductLogRefusal> RefusedSources = null);


    /// <summary>Why a host refuses one source: one of the fixed sentences. <see cref="IsFolder"/>: its module's folder is not allowed there.</summary>
    public sealed record ProductLogRefusal(string Text, bool IsFolder);


    /// <summary>
    /// The hosts that ship a product's logs in plain words (#2118 part 6d). What an agent says may name the other products
    /// it ships (their components, files and folders, in Vector's errors above all), so only fixed sentences leave here,
    /// with a folder only when it is one of the product's own module folders.
    /// </summary>
    public static partial class ProductLogHosts
    {
        // The agents report their own configuration every minute.
        public static readonly TimeSpan SilentAfter = TimeSpan.FromMinutes(10);

        private const string KeepsPrevious = " The host keeps what worked before.";

        private const string NotReportedYet = "The agent has the configuration and has not reported the result yet.";

        // What the agents' reasons hold and what it means, the first that fits: why a configuration is not handed to the part
        // of the agent that applies it (shipper.rs, log_configuration.rs) ...
        private static readonly (string[] Parts, string Text)[] FetchReasons =
        [
            (["larger than "], "The configuration is too large for the agent on this host."),
            (["the server's answer is refused: "], "The agent does not accept the server's configuration; it may be too old."),
            (["cannot write ", "not handed over to the helper"], "The agent could not save the configuration on this host."),
        ];

        // ... and why it is not in effect (policy.rs, schema.rs, configure.rs, report.rs, apply).
        private static readonly (string[] Parts, string Text)[] ApplyReasons =
        [
            ([" is not under readRoots of "], "A log folder of this product is not allowed on this host."),
            ([" is not in sinkHosts of "], "The address of the log store is not allowed on this host."),
            ([" is not in journaldUnits of ", " is not under containers of ", " is not in eventLogChannels of "],
                "A journal unit, a container or an event log of this product is not allowed on this host."),
            (["the local Vector configuration is invalid"], "The Vector configuration made by hand on this host is broken: changes wait until it is fixed."),
            (["logins refused: "], "Vector on this host does not run with the log store's logins."),
            (["rolled back: ", "failed: ", "Vector did not run with"], "Vector did not run with the configuration."),
            (["transform '", "Transform \"", "error[E", ": startPattern"], "The host refused the parsing code of a kind of this product."),
            (["unknown field "], "The agent on this host does not know a part of the configuration; it may be too old."),
        ];

        [GeneratedRegex(@"[0-9a-f]{16} (?:stays|is|is partly) in effect")]
        private static partial Regex StaysInEffect();

        [GeneratedRegex(": '((?:(?!: ').)+?)' is not under readRoots of ")]
        private static partial Regex RefusedFolder();

        // report.rs, problem_of: Vector's outcome and its logins first (none of them here: Vector runs with the rest), then a
        // part per file, "<file> <version> refused: <why>", "<file> not removed: <why>" or "<file>: <what was taken out of it>".
        [GeneratedRegex(@"^[0-9a-f]{16} not fully applied: (?:the reload was not confirmed; Vector was restarted; )?(?=[\w.-]+\.json[ :])")]
        private static partial Regex OnlyFilesRefused();

        [GeneratedRegex(@"(?<=^|; )(?<file>[\w.-]+\.json)(?:(?<refused> \S+ refused: )| not removed: |: )")]
        private static partial Regex FilePart();


        /// <summary>
        /// The row of an agent that says <paramref name="report"/>. <paramref name="compositions"/>: the product's
        /// configuration now for the platforms the agent may be of, as this agent gets it.
        /// </summary>
        public static ProductLogHost Of(string host, AgentLogReport report, IReadOnlyCollection<HostComposition> compositions, HostPlatform? platform, bool shared,
            IReadOnlyList<LogModuleFolder> modules, DateTime lastReport, DateTime now, IReadOnlyList<HostReportedSource> sources = null)
        {
            var folders = FoldersIn(report.Said, modules);
            var (state, text) = Judge(report, compositions, folders);

            // The one place a reader learns why lines written to the conventional folder are not here.
            if (state == ProductLogHostState.Applied && compositions.Any(c => c.Sources.Any(s => s.Skipped == HostConfigurationComposer.ConventionalRootIsShared)))
                text = $"{text} {HostConfigurationComposer.ConventionalRootIsShared}";

            return new ProductLogHost(host, state, text, lastReport, now - lastReport > SilentAfter, platform, shared, state == ProductLogHostState.Refused ? folders : [],
                sources, state == ProductLogHostState.Refused ? RefusedSources(report, compositions, modules) : null);
        }

        private static List<string> FoldersIn(string said, IReadOnlyList<LogModuleFolder> modules) =>
            RefusedFolder().Matches(said).SelectMany(m => modules.Where(r => IsIn(m.Groups[1].Value, r.Folder))).Select(r => r.Folder).Distinct().ToList();

        // The sources of the current configuration whose files the host refuses, when that is all it says: each source is a
        // file of its own and is refused alone. Null when a file of no source is refused (the pipeline carries every source),
        // when the text is cut (the files named last are missing) and when anything else is wrong.
        private static Dictionary<string, ProductLogRefusal> RefusedSources(AgentLogReport report, IReadOnlyCollection<HostComposition> compositions, IReadOnlyList<LogModuleFolder> modules)
        {
            if (report.Kind != AgentLogReportKind.NotApplied || !compositions.Any(c => c.IsVersion(report.Version)) || report.Said.EndsWith('…') ||
                OnlyFilesRefused().Match(report.Said) is not { Success: true } start)
                return null;

            var said = report.Said[start.Length..];
            var parts = FilePart().Matches(said).ToList();
            var refused = new Dictionary<string, ProductLogRefusal>(StringComparer.Ordinal);

            for (var i = 0; i < parts.Count; i++)
                if (parts[i].Groups["refused"].Success)
                {
                    var file = parts[i].Groups["file"].Value;

                    if (compositions.SelectMany(c => c.Sources).FirstOrDefault(s => s.FileName == file)?.SourceId is not { } source)
                        return null;

                    var why = said[parts[i].Index..(i + 1 < parts.Count ? parts[i + 1].Index : said.Length)];
                    var folders = FoldersIn(why, modules);

                    refused[source] = new ProductLogRefusal(folders.Count > 0 ? NotAllowed(folders)
                        : ReasonOf(ApplyReasons, why) ?? "The host refused it; the agent's log on the host says why.", folders.Count > 0);
                }

            return refused.Count > 0 ? refused : null;
        }

        private static string NotAllowed(List<string> folders) =>
            $"{(folders.Count == 1 ? "The folder" : "The folders")} {string.Join(", ", folders)} {(folders.Count == 1 ? "is" : "are")} not allowed on this host.";

        private static string ReasonOf((string[] Parts, string Text)[] reasons, string said) =>
            reasons.FirstOrDefault(r => r.Parts.Any(p => said.Contains(p, StringComparison.Ordinal))).Text;

        private static (ProductLogHostState, string) Judge(AgentLogReport report, IReadOnlyCollection<HostComposition> compositions, List<string> folders)
        {
            var said = report.Said;

            if (report.Kind == AgentLogReportKind.KeyRefused)
                return (ProductLogHostState.Refused, said.StartsWith("the server refuses the key (401)", StringComparison.Ordinal)
                    ? "The server does not know this product's key on the host. Nothing is shipped."
                    : "This product's key on the host is blocked, expired or may not send logs. Nothing is shipped.");

            if (compositions.Count > 0 && compositions.All(c => c.Outcome != HostCompositionOutcome.Composed))
                return (ProductLogHostState.Waiting, compositions.FirstOrDefault(c => c.Outcome != HostCompositionOutcome.Refused) is { } nothing
                    ? $"There is nothing to send: {nothing.Reason}"
                    : "The server cannot make this host's configuration now; the server's log says why.");

            var kept = StaysInEffect().IsMatch(said) || said.Contains("rolled back: ", StringComparison.Ordinal) ? KeepsPrevious : string.Empty;
            var isCurrent = compositions.Any(c => c.IsVersion(report.Version));

            switch (report.Kind)
            {
                case AgentLogReportKind.Applied:
                    return isCurrent ? (ProductLogHostState.Applied, "The host runs the current configuration.")
                        : (ProductLogHostState.Waiting, "The host still runs the previous configuration.");

                case AgentLogReportKind.NothingToSend:
                    return (ProductLogHostState.Waiting, "There was nothing to send when the agent last asked; it asks again every minute.");

                case AgentLogReportKind.Unreadable:
                    return (ProductLogHostState.Waiting, "The agent has not reported this product's configuration in a way the server can read; the agent's log on the host says what it did.");

                case AgentLogReportKind.NotApplied when report.Version is not null && !isCurrent:
                    return (ProductLogHostState.Waiting, "The host did not accept the previous configuration and has not reported the current one yet.");

                // configure.rs, additional_states: handed over, no pass since.
                case AgentLogReportKind.NotApplied when said.EndsWith("not fully applied: not applied yet", StringComparison.Ordinal):
                    return (ProductLogHostState.Waiting, NotReportedYet);

                // report.rs, problem_of: all of it is in effect, after a restart of Vector instead of a reload.
                case AgentLogReportKind.NotApplied when said.EndsWith("not fully applied: the reload was not confirmed; Vector was restarted", StringComparison.Ordinal):
                    return (ProductLogHostState.Applied, "The host runs the current configuration.");
            }

            if (folders.Count > 0)
                return (ProductLogHostState.Refused, NotAllowed(folders) + kept);

            var isFetched = report.Kind == AgentLogReportKind.NotApplied && !said.Contains("not fetched: ", StringComparison.Ordinal) &&
                            !said.Contains("not handed over to the helper", StringComparison.Ordinal);

            if (ReasonOf(isFetched ? ApplyReasons : FetchReasons, said) is { } reason)
                return (ProductLogHostState.Refused, reason + kept);

            if (report.Kind == AgentLogReportKind.HandedOver)
                return (ProductLogHostState.Waiting, NotReportedYet);

            return isFetched
                ? (ProductLogHostState.Refused, $"The host did not take the whole configuration; the agent's log on the host says why.{kept}")
                : (ProductLogHostState.Waiting, $"The agent could not get the configuration from the server; it asks again.{kept}");
        }

        // The folder a host refuses is the module's, or under it (a mask with a folder in it).
        private static bool IsIn(string refused, string folder)
        {
            var root = folder.TrimEnd('/', '\\');

            return refused.StartsWith(root, StringComparison.Ordinal) && (refused.Length == root.Length || refused[root.Length] is '/' or '\\');
        }
    }
}
