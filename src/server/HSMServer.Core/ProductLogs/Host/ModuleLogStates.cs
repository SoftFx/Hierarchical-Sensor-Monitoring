using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace HSMServer.Core.ProductLogs.Host
{
    /// <summary>The state of a row of a product's module table (#2118), worst first.</summary>
    public enum ModuleLogState : byte
    {
        // The product's type names no kind of the module: nothing of it is read.
        NoKinds = 0,

        // A host refuses its folder: the folder is not under the host's readRoots (allowed on the host by hand).
        NotAllowed = 1,

        // A host refuses a kind of it for another reason (a mask, a denied VRL function, an older agent), or reports that
        // Vector does not read it, or that its containers are read twice (by another source or product too): the state names
        // the other one.
        Problem = 2,

        // The server sends it to no host: the store is off, the configuration is refused, or the kind was left out.
        NotSent = 3,

        // Sent, and no host reports it yet.
        Waiting = 4,

        // Every host that reports it reads it.
        Read = 5,

        // A collector's row only, never a kind: its folder may not be reported (ConventionalFolder); it is sent to no host.
        Refused = 6,

        // The system log's only: the hosts run the agent of another product, which stores the computer's log there.
        OtherProduct = 7,

        // The system log's only: the product's configuration leaves it out on the platform's hosts, with the reason (on Windows,
        // another source of the product already reads one of its Event Log channels).
        Skipped = 8,
    }


    public sealed record ModuleKindHostState(string Host, string State, string Detail);


    /// <summary>
    /// A kind a row is read through, with its own state and detail (the worst of what the server and its hosts say of its
    /// source). <see cref="Declared"/>: the module declared it through its collector (#2118 part 5c); otherwise it is a kind
    /// of the type's tree. <see cref="ReadOnHost"/>: in a folder an administrator entered, the host that alone reads it (a
    /// declared kind's, or a type's kind's where the module's reporting hosts read the folder,
    /// <see cref="ProductLogsService.HostsReading"/>); null when every host does, and on a collector's row (the row names its host).
    /// </summary>
    public sealed record ModuleKindState(string Kind, string SourceId, string ComponentId, string Skipped, IReadOnlyList<ModuleKindHostState> Hosts,
        bool Declared = false, ModuleLogState State = ModuleLogState.Read, string Detail = null, string ReadOnHost = null);


    /// <summary>
    /// The state of a row of the module table. <see cref="ReadOnHosts"/>: on an administrator's row, the hosts that alone read
    /// its folder (<see cref="ProductLogsService.HostsReading"/>); null when every host does, and on a collector's row (the
    /// row names its host).
    /// </summary>
    public sealed record ModuleFolderState(LogModuleFolder Row, ModuleLogState State, string Detail, IReadOnlyList<ModuleKindState> Kinds,
        IReadOnlyList<string> ReadOnHosts = null);


    /// <summary>
    /// The state of a module that reads containers (#2118, server 3.46.19): the containers the product lists for it, and its
    /// container category in the product's type (at most one, so <see cref="Kinds"/> holds one kind or none).
    /// </summary>
    /// <see cref="Containers"/> are the module's effective entries (#2118, server 3.46.20): the product's own, else the type's
    /// default container (<see cref="FromType"/>); <see cref="Default"/> is the type's default container of the module, null
    /// when it has none.
    public sealed record ModuleContainersState(string Module, IReadOnlyList<LogModuleContainer> Containers, ModuleLogState State, string Detail,
        IReadOnlyList<ModuleKindState> Kinds, bool FromType = false, LogDefaultContainer Default = null);


    /// <summary>The computer's own log on one host: its state and why. <see cref="Text"/> names no host.</summary>
    public sealed record SystemLogHostState(string Host, HostPlatform Platform, ModuleLogState State, string Text);


    /// <summary>
    /// The state of the module that reads the computer's own log: the worst of its hosts. <see cref="Text"/> is null when it is read.
    /// </summary>
    public sealed record SystemLogState(string Module, ModuleLogState State, string Text, IReadOnlyList<SystemLogHostState> Hosts);


    /// <summary>
    /// What the product's logs page shows per module (#2118), from what exists already: the kinds a row is read through (the
    /// type's kinds of the module and the kinds its module declared that the type does not override or switch off, in a
    /// folder an administrator entered too, <see cref="ProductLogsService.KindsOfRow"/>), the sources the server composed for the platform of the module's folder (a drive-letter or <c>\\</c> folder is read by
    /// Windows agents, any other by Linux agents) and the state each host reports per source (<c>Product logs/Sources/&lt;id&gt;</c>).
    /// A pure function.
    /// </summary>
    public static class ModuleLogStates
    {
        // The text the agents' refusal of a folder outside the host's list holds (policy.rs: "'<folder>' is not under readRoots of <file>").
        private const string ReadRootsRefusal = "readRoots";

        // The state a host reports for a source it reads.
        private const string HostOk = "ok";

        private const string NotConfirmed = "the host does not run the current configuration yet, or has not reported this source since.";


        /// <summary>
        /// The command the host's administrator runs on the host to allow <paramref name="folder"/> (#2118 part 7): it adds the
        /// folder to the host's readRoots and gives Vector's account read of it. Text only: the server never runs it and cannot.
        /// The command alone, so it can be copied as it is; <see cref="AllowFolderWhere"/> says where it runs.
        /// On Windows it is PowerShell: in a single-quoted string nothing is expanded (CMD would expand %NAME% even in quotes).
        /// </summary>
        public static string AllowFolderCommand(HostPlatform platform, string folder) => platform == HostPlatform.Windows
            // No trailing '\': PowerShell quotes an argument with a space, and a '\' before that quote would escape it.
            ? $"& \"$env:ProgramFiles\\HSM Agent\\hsm-agent.exe\" --allow-logs-folder {PowerShellWord(folder.Length > 3 ? folder.TrimEnd('\\', '/') : folder)}"
            : $"sudo hsm-linux-probe-logs --allow-folder {ShellWord(folder)}";

        /// <summary>Where <see cref="AllowFolderCommand"/> runs on a host of <paramref name="platform"/>.</summary>
        public static string AllowFolderWhere(HostPlatform platform) =>
            platform == HostPlatform.Windows ? "in PowerShell run as administrator" : "in a shell";

        // A folder as one word of a POSIX shell: as it is when it holds nothing the shell reads, else in single quotes.
        private static string ShellWord(string text) =>
            text.Length > 0 && text.All(c => char.IsAsciiLetterOrDigit(c) || "/._-+@".Contains(c))
                ? text
                : $"'{text.Replace("'", "'\\''")}'";

        // A folder as a PowerShell single-quoted string: literal, a quote doubled. PowerShell also reads the curly
        // single quotes as quotes, so they are doubled too.
        private static string PowerShellWord(string text)
        {
            var quoted = new System.Text.StringBuilder("'");

            foreach (var c in text)
            {
                if (c is '\'' or '‘' or '’' or '‚' or '‛')
                    quoted.Append(c);
                quoted.Append(c);
            }

            return quoted.Append('\'').ToString();
        }


        /// <param name="productHosts">The hosts that ship the product (#2118 part 6d). An agent of another product
        /// (<see cref="ProductLogHost.Shared"/>) reports no state per source, so its whole configuration speaks for each kind:
        /// applied means every file of the product is in effect and Vector runs with it, as an own source's "ok" does; not
        /// that the folder exists or that a line was read. One that posts a state per source (the Linux agent from 0.18.18,
        /// <see cref="ProductLogHost.Sources"/>) is judged by that alone (<see cref="OfShared"/>).</param>
        public static IReadOnlyList<ModuleFolderState> Of(ProductLogs model, LogProductType type, HostLogStates hosts, IReadOnlyList<ProductLogHost> productHosts = null)
        {
            var result = new List<ModuleFolderState>();
            model = ProductLogsService.WithTemplateFolders(model, type);
            // Past the cap of module sources (part 4): in the configuration every agent gets, and in the one with the module
            // containers the Linux agents from 0.18.18 get (#2118, server 3.46.19), which the containers push further. A
            // source past the cap only there is read by the agents on the older configuration.
            var overCap = model is null ? null : ProductLogsService.ModuleSourcesOverCap(model, type, containers: false);
            var overCapWithContainers = model is null ? null : ProductLogsService.ModuleSourcesOverCap(model, type);

            foreach (var row in model?.ModuleFolders ?? [])
            {
                // Before every other reason: only a person takes such a row away.
                if (ConventionalFolder.IsRefused(row))
                {
                    result.Add(new ModuleFolderState(row, ModuleLogState.Refused, ConventionalFolder.ReportRefused, []));
                    continue;
                }

                var kinds = ProductLogsService.KindsOfRow(model, type, row);

                // Whether a collector's row is read at all comes first: an overridden or set-aside row is not read, whatever its kinds.
                // A collector's row of a module an administrator entered a folder for (part 4): that folder is read, and the
                // kinds this row declared are read there, so their states are on the administrator's row.
                if (ProductLogsService.IsOverridden(model, row))
                {
                    result.Add(new ModuleFolderState(row, ModuleLogState.NotSent,
                        "An administrator set this module's folder: that folder is read instead of the one reported, through the type's kinds and those the module declared.", []));
                    continue;
                }

                // A collector's row for every host of a module that also reports per host (part 4): those rows are read.
                if (ProductLogsService.IsSetAsideForHosts(model, row))
                {
                    result.Add(new ModuleFolderState(row, ModuleLogState.NotSent,
                        "Set aside: this module reports per host, so each host reads the folder it reported.", []));
                    continue;
                }

                var readOnHosts = row.IsReported ? null : ProductLogsService.HostsReading(model, row);

                if (kinds.Count == 0)
                {
                    result.Add(new ModuleFolderState(row, ModuleLogState.NoKinds,
                        (row.IsReported ? row.DeclaredKinds ?? [] : model.ModuleFolders.Where(r => r.Module == row.Module).SelectMany(r => r.DeclaredKinds ?? []).ToList()).Count > 0
                            ? "The product type names no kind of this module and switched off the kinds the module declared: it is not read."
                            : "The product type names no kind of this module and the module declared none: it is not read.", [], readOnHosts));
                    continue;
                }

                var platform = WindowsPaths.LooksLikeWindows(row.Folder) ? HostPlatform.Windows : HostPlatform.Linux;
                var composition = hosts?.Compositions.GetValueOrDefault(platform);
                var states = new List<ModuleKindState>();
                var worst = ModuleLogState.Read;
                string detail = null;
                var read = 0;

                foreach (var kind in kinds)
                {
                    var kindWorst = ModuleLogState.Read;
                    string kindDetail = null;

                    // In an entered folder, the host that alone reads a kind: several may read one of the same name there.
                    var readOnHost = row.IsReported ? null : kind.Host;
                    var named = readOnHost is null ? kind.Name : $"{kind.Name} ({(kind.Declared ? "declared from" : "on")} {readOnHost})";

                    // A declared kind in the conventional folder an administrator entered is left unread on purpose: its line
                    // says so, and the row keeps the state of the kinds that are read there.
                    if (!row.IsReported && kind.Declared && ConventionalFolder.Overlaps(row.Folder))
                    {
                        var unreadId = LogSource.ModuleSourceId(row.Module, kind.Name, kind.Host);
                        var unread = composition?.Sources.FirstOrDefault(s => s.ModuleFolder && s.SourceId == unreadId);

                        states.Add(new ModuleKindState(kind.Name, unreadId, unread?.ComponentId, unread?.Skipped, [], true, ModuleLogState.NotSent,
                            ConventionalFolder.DeclaredNotRead, ReadOnHost: readOnHost));
                        continue;
                    }

                    read++;

                    // The kind's own state, and the row's: the worst of its kinds.
                    void Note(ModuleLogState state, string text)
                    {
                        if (state < kindWorst)
                        {
                            kindWorst = state;
                            kindDetail = text;
                        }

                        if (state < worst)
                        {
                            worst = state;
                            detail = text;
                        }
                    }

                    // A folder reported from one host is read by that host alone (part 4): only it reports the source.
                    var sourceId = LogSource.ModuleSourceId(row.Module, kind.Name, kind.Host);
                    var entry = composition?.Sources.FirstOrDefault(s => s.ModuleFolder && s.SourceId == sourceId);
                    var reports = new List<ModuleKindHostState>();

                    // Stored rows past the product's cap of module sources are not generated (part 4).
                    if (overCap?.Contains(sourceId) == true)
                        Note(ModuleLogState.NotSent, $"{named}: not sent, the product has more than {ProductLogsValidator.MaxKinds} module sources (one per module folder and kind).");
                    else if (composition is null || composition.Outcome != HostCompositionOutcome.Composed)
                        Note(ModuleLogState.NotSent, composition?.Reason ?? "No host configuration is composed.");
                    else if (entry is null)
                        Note(ModuleLogState.NotSent, $"{named}: not in the host configuration.");
                    else if (entry.Skipped is not null)
                        Note(ModuleLogState.NotSent, $"{named}: {entry.Skipped}");

                    void NoteHost(string host, (ModuleLogState State, string Text) said)
                    {
                        var text = $"{(string.IsNullOrEmpty(host) ? "" : $"{host}: ")}{kind.Name}: {said.Text}";

                        Note(said.State, said.State != ModuleLogState.NotAllowed ? text
                            : $"{text.TrimEnd('.')}. To allow the folder, run this {AllowFolderWhere(platform)} on {(string.IsNullOrEmpty(host) ? "the host" : host)}: {AllowFolderCommand(platform, row.Folder)}");
                    }

                    if (entry?.ComponentId is { } component)
                        foreach (var host in hosts.Hosts)
                            foreach (var source in host.Sources.Where(s => s.ComponentId == component))
                                NoteHost(host.Label, OfSource(host.Label, source, false, reports));

                    // Past the cap only in the configuration with the module containers (#2118): the agents on it do not read
                    // the source, those on the older configuration do (and report it above).
                    if (entry is { Included: true } && overCapWithContainers?.Contains(sourceId) == true)
                        foreach (var host in hosts.Hosts.Where(h => composition.ModuleContainers is not null && composition.IsNewerVersion(h.Version) &&
                                     (kind.Host is null || IsHost(kind.Host, h.Name ?? h.Host, platform))))
                            Note(ModuleLogState.NotSent, $"{host.Label}: {kind.Name}: not sent to this host's agent: with the module containers it takes, " +
                                                         $"the product has more than {ProductLogsValidator.MaxKinds} module sources.");

                    // A kind one host reads is spoken for by that host's agent only; one every host reads by each agent of its platform.
                    if (entry is { Included: true })
                        foreach (var host in AgentsOf(productHosts).Where(h => h.Shared && (h.Sources is not null || h.State != ProductLogHostState.Waiting) &&
                                     (kind.Host is null ? h.Platform == platform : IsHost(kind.Host, h.Host, platform) && (h.Platform ?? platform) == platform)))
                        {
                            if (host.Sources is not null)
                            {
                                foreach (var said in OfShared(host, sourceId, reports))
                                    NoteHost(host.Host, said);

                                continue;
                            }

                            var applied = host.State == ProductLogHostState.Applied;

                            // The refusal is of another row's folder: each file is refused alone, so it says nothing of this one.
                            if (!applied && host.RefusedFolders.Count > 0 && !host.RefusedFolders.Contains(row.Folder))
                            {
                                Note(ModuleLogState.Waiting, $"{(host.Host is null ? "" : $"{host.Host}: ")}{kind.Name}: another folder of this product is not allowed there; this one is not confirmed yet.");
                                continue;
                            }

                            reports.Add(new ModuleKindHostState(host.Host, applied ? HostOk : "not applied", applied ? null : host.Text));

                            if (!applied)
                                NoteHost(host.Host, (host.RefusedFolders.Contains(row.Folder) ? ModuleLogState.NotAllowed : ModuleLogState.Problem, host.Text));
                        }

                    if (entry is { Included: true } && reports.Count == 0)
                        Note(ModuleLogState.Waiting, $"{named}: no host reports it yet.");

                    states.Add(new ModuleKindState(kind.Name, sourceId, entry?.ComponentId, entry?.Skipped, reports, kind.Declared, kindWorst, kindDetail, ReadOnHost: readOnHost));
                }

                // Nothing but kinds left unread on purpose: so is the folder.
                if (read == 0)
                    (worst, detail) = (ModuleLogState.NotSent, ConventionalFolder.DeclaredNotRead);

                result.Add(new ModuleFolderState(row, worst, detail, states, readOnHosts));
            }

            return result;
        }

        /// <summary>
        /// Why a container category is read by no Windows host (#2118, server 3.46.19): the Windows composition skips every
        /// container source.
        /// </summary>
        public const string NoContainersOnWindows = "Not sent to Windows hosts: there are no containers on Windows agents; a container category is read by Linux agents only.";

        /// <summary>
        /// Why a module's containers are not read on a host whose agent does not take them (#2118, server 3.46.19,
        /// <see cref="HostConfiguration.TakesModuleContainers"/>): it got the configuration without them.
        /// </summary>
        public static readonly string NeedsAgent =
            $"needs Linux agent {HostConfiguration.ModuleContainersSinceLinux} or later: this host's agent is older and gets the configuration without the module's containers.";

        /// <summary>Why a module's containers are not sent while no host of the product runs an agent that takes them.</summary>
        public static readonly string SentToNewerAgentsOnly =
            $"Sent only to Linux agents {HostConfiguration.ModuleContainersSinceLinux} or later; no host of the product has applied it yet.";

        /// <summary>
        /// Why the state of a module's containers on a host of another product's agent is not known (#2118, server 3.46.19):
        /// an agent before 0.18.18 reports its whole configuration only.
        /// </summary>
        public const string SharedHostNotKnown = "shipped by the agent of another product, which does not report this source on its own: whether it reads the containers is not known.";

        /// <summary>
        /// Why a source is not known to be read on a host of another product's agent that posts a state per source
        /// (<see cref="ProductLogHost.Sources"/>): not posted yet, or past the sensors the agent has (100).
        /// </summary>
        public const string SharedHostNotReported = "shipped by the agent of another product, which has not reported this source yet.";

        private static readonly Regex ContainerNotRead = new(
            @"^(its containers are not read: |container [A-Za-z0-9][A-Za-z0-9_.-]* \([0-9a-f]{12}\)( is not read)?: )", RegexOptions.CultureInvariant);

        /// <summary>What is said of a source's trouble on a host of another product's agent, whose words may name that product's files.</summary>
        public const string SharedHostLog = "the agent's log on that host says why";

        /// <summary>
        /// The state of each module that reads containers (#2118, server 3.46.19): each module of the product's type with a
        /// container category (in the type's order), then each module the product lists containers for that has none (in the
        /// product's order). A module whose category and containers are both there is read through one <c>docker_logs</c>
        /// source on the Linux hosts (<see cref="ProductLogsService.ModuleContainerSources"/>) and has the state of that
        /// source, by the rules of a module folder's kind: the composition for Linux, then what each host reports
        /// (<c>Product logs/Sources/&lt;component&gt;</c>), then the agents of other products that ship it. Not sent, with the
        /// reason, when the type has no container category of the module (or the product has no type), when the product lists
        /// no containers for it, or when every host of the product is a Windows host.
        /// </summary>
        public static IReadOnlyList<ModuleContainersState> OfContainers(ProductLogs model, LogProductType type, HostLogStates hosts,
            IReadOnlyList<ProductLogHost> productHosts = null)
        {
            var result = new List<ModuleContainersState>();

            if (model is null)
                return result;

            var overCap = ProductLogsService.ModuleSourcesOverCap(model, type);

            // The effective entries (#2118, server 3.46.20): the product's own of a module, else its type's default container.
            model = ProductLogsService.EffectiveModel(model, type);

            var modules = (type?.Modules.Where(m => ProductLogsService.ContainerCategoryOf(type, m.Name) is not null).Select(m => m.Name) ?? [])
                .Concat(model.ModuleContainers.Select(c => c.Module))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            // The composition of the agents that take module containers (#2118, server 3.46.19); the others get the one without.
            var older = hosts?.Compositions.GetValueOrDefault(HostPlatform.Linux);
            var composition = older?.ModuleContainers ?? older;

            foreach (var module in modules)
            {
                var containers = model.ModuleContainers.Where(c => c.Module == module).ToList();
                var kind = ProductLogsService.ContainerCategoryOf(type, module);
                var fromType = containers.Count > 0 && containers.All(c => c.FromType);
                var @default = type?.Modules.FirstOrDefault(m => m.Name == module)?.DefaultContainer;

                if (kind is null)
                {
                    result.Add(new ModuleContainersState(module, containers, ModuleLogState.NotSent, model.ProductType is null
                        ? "The product has no type: a module's containers are read through a container category of the product's type."
                        : type is null
                            ? $"The product type '{model.ProductType}' cannot be read: nothing of the module is sent."
                            : "Not sent: the product type has no container category for this module.", [], fromType, @default));
                    continue;
                }

                var sourceId = LogSource.ModuleContainerSourceId(module, kind.Name);

                if (containers.Count == 0)
                {
                    const string none = "No containers are listed for this module on the product: its container category reads nothing.";

                    result.Add(new ModuleContainersState(module, containers, ModuleLogState.NotSent, none,
                        [new ModuleKindState(kind.Name, sourceId, null, null, [], false, ModuleLogState.NotSent, none)], fromType, @default));
                    continue;
                }

                var worst = ModuleLogState.Read;
                string detail = null;
                var reports = new List<ModuleKindHostState>();
                var entry = composition?.Sources.FirstOrDefault(s => s.ModuleContainer && s.SourceId == sourceId);

                void Note(ModuleLogState state, string text)
                {
                    if (state < worst)
                    {
                        worst = state;
                        detail = text;
                    }
                }

                if (overCap.Contains(sourceId))
                    Note(ModuleLogState.NotSent, $"{kind.Name}: not sent, the product has more than {ProductLogsValidator.MaxKinds} module sources (one per module folder and kind, and one per module's containers).");
                else if (composition is null || composition.Outcome != HostCompositionOutcome.Composed)
                    Note(ModuleLogState.NotSent, composition?.Reason ?? "No host configuration is composed.");
                else if (entry is null)
                    Note(ModuleLogState.NotSent, $"{kind.Name}: not in the host configuration.");
                else if (entry.Skipped is not null)
                    // A module's containers left out of a composed configuration are never a quiet "not sent" (rule 8).
                    Note(ModuleLogState.Problem, $"{kind.Name}: {entry.Skipped}");

                if (entry is { Included: true })
                {
                    // Each host that ships the source is judged on its own, then the module takes the worst: one host that
                    // reads it says nothing of another that has not reported it.
                    var judged = 0;

                    foreach (var host in (hosts?.Hosts ?? []).Where(h => h.Platform is null or HostPlatform.Linux))
                    {
                        var onNewer = composition.Configuration?.IsVersion(host.Version) == true || older?.IsNewerVersion(host.Version) == true;
                        var onOlder = composition != older && older?.Configuration?.IsVersion(host.Version) == true;
                        var said = host.Sources.Where(s => s.ComponentId == entry.ComponentId).ToList();

                        if (onOlder)
                        {
                            // A host that applied the configuration without the module's containers runs an agent that does not take them.
                            judged++;
                            reports.Add(new ModuleKindHostState(host.Label, "needs agent", NeedsAgent));
                            Note(ModuleLogState.Problem, $"{host.Label}: {kind.Name}: {NeedsAgent}");
                        }
                        else if (said.Count > 0)
                        {
                            judged++;

                            foreach (var source in said)
                                if (OfSource(host.Label, source, false, reports) is var (state, text))
                                    Note(state, $"{host.Label}: {kind.Name}: {text}");
                        }
                        else if (onNewer)
                        {
                            judged++;
                            Note(ModuleLogState.Waiting, $"{host.Label}: {kind.Name}: the host runs the configuration and has not reported this source yet.");
                        }
                    }

                    // An agent of another product that posts a state per source is judged by it; an older one reports its whole
                    // configuration only (part 6d): what it does with this source is not known, whatever it says of the whole.
                    foreach (var host in AgentsOf(productHosts).Where(h => h.Shared && (h.Platform ?? HostPlatform.Linux) == HostPlatform.Linux))
                    {
                        var label = host.Host is null ? "" : $"{host.Host}: ";
                        judged++;

                        if (host.Sources is not null)
                        {
                            foreach (var (state, text) in OfShared(host, sourceId, reports))
                                Note(state, $"{label}{kind.Name}: {text}");
                        }
                        else if (host.State == ProductLogHostState.Applied)
                        {
                            reports.Add(new ModuleKindHostState(host.Host, "not known", SharedHostNotKnown));
                            Note(ModuleLogState.Waiting, $"{label}{kind.Name}: {SharedHostNotKnown}");
                        }
                        else if (host.State == ProductLogHostState.Waiting)
                            Note(ModuleLogState.Waiting, $"{label}{kind.Name}: the agent of another product has not applied this product's configuration yet.");
                        else if (host.RefusedFolders.Count > 0)
                            // The refusal is of a folder: each file is refused alone, so it says nothing of the containers' source.
                            Note(ModuleLogState.Waiting, $"{label}{kind.Name}: a folder of this product is not allowed there; this source is not confirmed yet.");
                        else
                        {
                            reports.Add(new ModuleKindHostState(host.Host, "not applied", host.Text));
                            Note(ModuleLogState.Problem, $"{label}{kind.Name}: {host.Text}");
                        }
                    }

                    if (judged == 0)
                    {
                        var platforms = (hosts?.Hosts.Select(h => h.Platform) ?? []).Concat((productHosts ?? []).Select(h => h.Platform)).ToList();

                        // Hosts there are, every one of them known to be a Windows host: none reads a container.
                        if (platforms.Count > 0 && platforms.All(p => p == HostPlatform.Windows))
                            Note(ModuleLogState.NotSent, NoContainersOnWindows);
                        else if (composition != older)
                            Note(ModuleLogState.NotSent, $"{kind.Name}: {SentToNewerAgentsOnly}");
                        else
                            Note(ModuleLogState.Waiting, $"{kind.Name}: no host reports it yet.");
                    }
                }

                result.Add(new ModuleContainersState(module, containers, worst, detail,
                    [new ModuleKindState(kind.Name, sourceId, entry?.ComponentId, entry?.Skipped, reports, false, worst, detail)], fromType, @default));
            }

            return result;
        }

        /// <summary>The command the host's administrator runs on the host to allow its own log to be read. Text only, as <see cref="AllowFolderCommand"/>.</summary>
        public static string AllowSystemLogCommand(HostPlatform platform) => platform == HostPlatform.Windows
            ? "& \"$env:ProgramFiles\\HSM Agent\\hsm-agent.exe\" --allow-system-log"
            : "sudo hsm-linux-probe-logs --allow-system-log";

        /// <summary>Why the computer's own log is not read into a product whose hosts run the agent of another one.</summary>
        public const string StoredInOtherProduct = "The computer's log is stored once, in the product of its agent.";

        // The agents' refusals of the computer's own log (policy.rs, check_whole_journal and check_event_log_channel).
        private static readonly string[] SystemLogRefusals = [" is not in journaldUnits of ", " is not in eventLogChannels of "];

        /// <summary>Whether a host says of the source of the computer's own log that it is not allowed there: a choice of its administrator, not a fault.</summary>
        public static bool IsSystemLogNotAllowed(HostReportedSource source) =>
            source.SourceId?.StartsWith("system:", StringComparison.Ordinal) == true && SystemLogRefusals.Any(r => source.Detail?.Contains(r, StringComparison.Ordinal) == true);

        /// <summary>
        /// The state of the module that reads the computer's own log, null when the product's type has none: what each host of
        /// the product's own agents says of its source. A host whose agent cannot read it (the configuration it runs is an
        /// older agent's, <see cref="HostConfiguration.TakesSystemLog"/>) needs a newer one; a host that only the agent of
        /// another product ships stores its log there.
        /// </summary>
        public static SystemLogState OfSystemLog(LogProductType type, HostLogStates hosts, IReadOnlyList<ProductLogHost> productHosts = null)
        {
            if (ProductLogsService.SystemLogModuleOf(type) is not var (module, kind))
                return null;

            var sourceId = LogSource.SystemLogSourceId(module, kind);
            var compositions = hosts?.Compositions.Where(c => c.Value.WithSystemLog is not null).ToDictionary(c => c.Key, c => c.Value) ?? [];

            if (compositions.Count == 0 || compositions.Values.All(c => c.WithSystemLog.Outcome != HostCompositionOutcome.Composed))
                return new SystemLogState(module, ModuleLogState.NotSent, compositions.Values.FirstOrDefault()?.WithSystemLog.Reason ??
                    hosts?.Compositions.Values.FirstOrDefault()?.Reason ?? "No host configuration is composed.", []);

            var states = new List<SystemLogHostState>();

            foreach (var host in hosts.Hosts)
            {
                var platform = host.Platform ?? HostPlatform.Linux;
                var composition = compositions.GetValueOrDefault(platform);

                void Say(ModuleLogState state, string text) => states.Add(new SystemLogHostState(host.Label, platform, state, text));

                if (composition?.WithSystemLog?.Configuration is not { } newest)
                    Say(ModuleLogState.NotSent, composition?.WithSystemLog?.Reason ?? "No host configuration is composed.");
                else if (!newest.IsVersion(host.Version))
                {
                    // On the configuration of an older agent, unless a newer one took it a moment ago, before the module was added.
                    // Only a delivery of the version this host runs tells: a delivery names no host, and another host's agent
                    // taking the newest configuration says nothing of this one.
                    var isOld = composition.IsVersion(host.Version) &&
                        !hosts.Deliveries.Any(d => d.Version == host.Version && HostConfiguration.TakesSystemLog(platform, d.AgentVersion));

                    Say(isOld ? ModuleLogState.Problem : ModuleLogState.Waiting,
                        isOld ? $"Needs {platform} agent {HostConfiguration.SystemLogSince(platform)} or later: the agent on this computer is older." : "The host has not taken the configuration yet.");
                }
                // Not in it: composed before the module was added, a moment before this read of the type.
                else if (composition.WithSystemLog.Sources.FirstOrDefault(s => s.SourceId == sourceId) is not { } entry)
                    Say(ModuleLogState.Waiting, "The host has not taken the configuration yet.");
                else if (entry.Skipped is { } skipped)
                    Say(ModuleLogState.Skipped, skipped);
                else
                {
                    var component = entry.ComponentId;

                    if (host.Sources.FirstOrDefault(s => s.ComponentId == component) is not { } source)
                        Say(ModuleLogState.Waiting, "The host has not reported the system log yet.");
                    else if (IsSystemLogNotAllowed(source))
                        Say(ModuleLogState.NotAllowed, "Not allowed on this computer.");
                    else if (OfSource(host.Label, source, false, []) is var (state, text))
                        Say(state, state == ModuleLogState.Read ? null : text);
                }
            }

            // No host yet: the reason it would be left out on every one of them.
            if (states.Count == 0 && compositions.Values.Select(c => c.WithSystemLog?.Sources.FirstOrDefault(s => s.SourceId == sourceId)?.Skipped).ToList() is var skips &&
                skips.All(s => s is not null) && !AgentsOf(productHosts).Any(h => h.Shared))
                return new SystemLogState(module, ModuleLogState.Skipped, skips[0], []);

            if (states.Count == 0)
                return AgentsOf(productHosts).Any(h => h.Shared)
                    ? new SystemLogState(module, ModuleLogState.OtherProduct, StoredInOtherProduct, [])
                    : new SystemLogState(module, ModuleLogState.Waiting, "No host reports it yet.", []);

            // A fault on one host before a permission another one waits for; a host that reads it before one where it is left out
            // (the log is stored, from those hosts).
            var worst = states.MinBy(s => s.State switch
            {
                ModuleLogState.NotAllowed => 1, ModuleLogState.Waiting => 2, ModuleLogState.Read => 3, ModuleLogState.Skipped => 4, _ => 0,
            });

            // The reason it is left out is the product's, the same on each host of the platform: no host named. Read on some
            // hosts and left out on others, the module is read and says why it is not on the others.
            var leftOut = states.FirstOrDefault(s => s.State == ModuleLogState.Skipped)?.Text;
            var said = worst.State is ModuleLogState.Skipped or ModuleLogState.Read ? leftOut : worst.Text is null ? null : $"{worst.Host}: {worst.Text}";

            return new SystemLogState(module, worst.State, said, states);
        }

        private static IEnumerable<ProductLogHost> AgentsOf(IReadOnlyList<ProductLogHost> hosts) => (hosts ?? []).SelectMany(h => h.Others.Prepend(h));

        /// <summary>
        /// What an agent posts of a source. An "ok" of a configuration before the current one is not known to be of what is read
        /// now; any other state is worth showing whatever it is of. <paramref name="shared"/>: the agent of another product,
        /// whose words may name that product's files: the claims' own are shown and what it says of the source's containers
        /// (#2208), else the state and a fixed sentence.
        /// </summary>
        private static (ModuleLogState State, string Text) OfSource(string host, HostReportedSource source, bool shared, List<ModuleKindHostState> reports)
        {
            var isOk = string.Equals(source.State, HostOk, StringComparison.Ordinal);

            if (isOk && !source.IsCurrent)
                return (ModuleLogState.Waiting, NotConfirmed);

            var isFolder = source.Detail?.Contains(ReadRootsRefusal, StringComparison.Ordinal) == true;
            var words = !shared ? source.Detail : isOk ? null : ClaimsOf(source) ?? (isFolder ? "its folder is not allowed on this host" : ContainersOf(source) ?? SharedHostLog);

            reports.Add(new ModuleKindHostState(host, source.State, words));

            return (isOk ? ModuleLogState.Read : isFolder ? ModuleLogState.NotAllowed : ModuleLogState.Problem,
                $"{source.State}{(string.IsNullOrEmpty(words) ? "" : $" ({words})")}");
        }

        // The states of a source on a host of another product's agent that posts them (ProductLogHost.Sources).
        private static IEnumerable<(ModuleLogState State, string Text)> OfShared(ProductLogHost host, string sourceId, List<ModuleKindHostState> reports) =>
            host.Sources.Where(s => s.SourceId == sourceId).Select(s => OfSource(host.Host, s, true, reports)).DefaultIfEmpty((ModuleLogState.Waiting, SharedHostNotReported));

        // What the Linux agent's claims say of the source: their own words alone, up to the end of the line (report.rs, mark;
        // claims.rs, said). Null when the detail does not begin with them.
        private static string ClaimsOf(HostReportedSource source)
        {
            var lines = (source.Detail ?? "").Split('\n', 2);

            return source.State != "read twice" && !lines[0].StartsWith("read twice: ", StringComparison.Ordinal) && !lines[0].StartsWith("read by ", StringComparison.Ordinal) ? null
                : lines.Length == 1 ? lines[0] : $"{lines[0]} {SharedHostLog}";
        }

        // Why the source's containers are not read (#2208; containers.rs, not_read and not_unpacked): the source reads the
        // containers the product lists, so the words name nothing of another product. Any other entry of the detail is left out.
        private static string ContainersOf(HostReportedSource source)
        {
            var said = (source.Detail ?? "").Split('\n').SelectMany(line => line.TrimEnd(';').Split("; ")).Where(e => ContainerNotRead.IsMatch(e)).ToList();

            return said.Count == 0 ? null : string.Join("; ", said);
        }

        // The agents' own comparison (host_config.rs): a Linux host is also its name's first label, which is what a .NET
        // collector there reports as its computer name.
        private static bool IsHost(string reported, string host, HostPlatform platform) =>
            string.Equals(reported, host, StringComparison.OrdinalIgnoreCase) ||
            platform == HostPlatform.Linux && string.Equals(reported, host?.Split('.')[0], StringComparison.OrdinalIgnoreCase);
    }
}
