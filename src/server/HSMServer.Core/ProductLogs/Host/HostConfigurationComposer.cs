using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs.Vrl;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HSMServer.Core.ProductLogs.Host
{
    /// <summary>
    /// Everything one product's host configuration is composed from, read under the log model's lock.
    /// <see cref="SwitchedOffSourceIds"/> are the sources switched off: those of the product type the product switched off
    /// (#2102) and those of the declared kinds the product type switched off (#2118 part 5e). Not in <see cref="Sources"/>,
    /// still the product's, so the agents keep their read positions.
    /// </summary>
    public sealed record HostLogInput(Guid ProductId, string ProductName, string ProductType, LogTenant Tenant,
        IReadOnlyList<EffectiveLogSource> Sources, LogRuleSet Rules, IReadOnlyList<string> SwitchedOffSourceIds = null)
    {
        /// <summary>
        /// The sources of an agent that does not take module containers (#2118, server 3.46.19,
        /// <see cref="HostConfiguration.TakesModuleContainers"/>): <see cref="Sources"/> without the module container
        /// sources, enumerated as server 3.46.18 did; null when <see cref="Sources"/> holds none.
        /// </summary>
        public IReadOnlyList<EffectiveLogSource> SourcesForOlderAgents { get; init; }

        /// <summary>
        /// The components the configuration of the older agents has (its sources and its knownSources), for the one of the
        /// agents that take module containers (#2118, server 3.46.19): each one this configuration does not run is among its
        /// knownSources, so an agent upgraded to it keeps every read position it had, a folder source the module container
        /// sources pushed past the cap included, and a downgrade or a removed container reads nothing twice.
        /// </summary>
        public IReadOnlyCollection<string> KnownToOlderAgents { get; init; }
    }


    /// <summary>
    /// Composes the host configuration of a product's agents of one platform (#2038, step 3 of epic #2034, ADR-0026; the
    /// platform split is #2040 part W2): the structure the agent renders Vector's files from (<see cref="HostConfiguration"/>).
    /// A pure function of its input, the platform, the store setting and the write logins: the same input gives the same
    /// configuration and version.
    ///
    /// The platforms differ in their sources only (<see cref="HostPlatform"/>): a Linux agent reads folders under absolute
    /// paths, the system journal and containers; a Windows agent reads folders under a root it resolves (<c>convention</c>
    /// or a drive-letter path) with masks relative to it, and Windows Event Log channels. The secrets, the sinks and
    /// <c>pipeline.json</c> are built the same way for both; a source of the other platform is skipped with its reason.
    ///
    /// One file per log source (<c>source-&lt;key&gt;.json</c>: the source and the remap that stamps the fields that say whose
    /// line it is) and one shared <c>pipeline.json</c> with two chains that never meet, one for the file and journal sources
    /// (<c>logs_</c>) and one for the containers (<c>logs_ctr_</c>): each has the masking, parsing and class stages of the
    /// rules (<see cref="LogVrlGenerator"/>), the guard (ADR-0026 point 9), the class router and one http sink per storage
    /// class, with a memory buffer for the files and a disk buffer for the containers (point 7). Every sink posts to the class's write
    /// address in the tenant of the product's folder, with that class and tenant's write login (secret references only;
    /// the values travel in <see cref="HostConfiguration.Secrets"/>). The HSM access key is not an input.
    /// </summary>
    public static partial class HostConfigurationComposer
    {
        public const string ConventionalRoot = "/var/log/hsm";

        // A Windows agent's conventional root (%ProgramData%\HSM\logs) as the configuration names it: the agent knows
        // where it is, so the server never writes a Windows root literal for it.
        public const string ConventionRootReference = "convention";
        public const string PipelineFile = "pipeline.json";
        // The file sources' chain and the containers' (see Pipeline).
        public const string IdPrefix = "logs_";
        public const string GuardId = IdPrefix + "guard";
        public const string RouterId = IdPrefix + "class";
        public const string ContainersIdPrefix = "logs_ctr_";
        public const string ContainersGuardId = ContainersIdPrefix + "guard";
        public const string ContainersRouterId = ContainersIdPrefix + "class";

        // The file source keeps long lines for the guard, which cuts them (point 7).
        public const long MaxLineBytes = 4L << 20;

        // The guard (point 9): an event above this size is cut, its message to MessageChars characters; an event with more
        // flattened fields than MaxFields keeps the fields that say whose line it is and its message; a time older than
        // half the class's retention or more than FutureSeconds ahead becomes the time the line was processed.
        public const int MaxEventBytes = 245_760;
        public const int MessageChars = 32_768;
        public const int MaxFields = 900;
        public const long FutureSeconds = 86_400;

        // A cut that is still over MaxEventBytes (truncate counts characters, the size bytes; the kept fields are whole)
        // cuts each kept text field to KeptFieldChars characters; one still over keeps only KeptFields and CutMessageChars
        // characters of the message. That last cut always fits: a character is at most 6 bytes in JSON (a control
        // character as `\u0001`), so 6 * CutMessageChars + KeptFields.Length * (6 * KeptFieldChars + 64) + 64 is at most
        // 191 232 bytes.
        public const int KeptFieldChars = 1_024;
        public const int CutMessageChars = 20_480;


        /// <summary>
        /// Why an additional product's answer has no conventional root (#2118): every application of the host writes there,
        /// other products' ones too. Plain words of both platforms: a product's hosts show it as it is.
        /// </summary>
        public const string ConventionalRootIsShared = "The conventional log folder (/var/log/hsm, on Windows %ProgramData%\\HSM\\logs) holds the logs of every " +
            "product of a host: an agent of another product reads it for this one only when it is listed among this product's sources.";

        // The convention root's include when none is set: <root>/<module>/<kind>/<file>.
        private const string ConventionInclude = "*/*/*";
        private const string WindowsConventionInclude = @"*\*\*";

        /// <summary>
        /// Whether an include mask of the conventional root names <c>&lt;module&gt;/&lt;kind&gt;/&lt;file&gt;</c>: three
        /// parts, none of them <c>**</c>. A Windows agent's stamp takes the module and the kind from the two parts before
        /// the file name, so the Windows composition skips the root otherwise; the validator refuses it when it is saved.
        /// </summary>
        public static bool IsConventionalRootInclude(string mask) => mask.Split('\\', '/') is { Length: 3 } parts && !parts.Contains("**");

        // What a cut event keeps besides its message (point 9).
        private static readonly string[] KeptFields =
            ["timestamp", "file", "product", "product_type", "host", "module", "kind",
             LogVrlOptions.DefaultMaskingFailedField, LogVrlOptions.DefaultFailureField, "time_adjusted", "original_time"];

        // 1 to 64 characters; a dot separates nested names, none of which is empty.
        [GeneratedRegex(@"^(?=.{1,64}$)[A-Za-z0-9_-]+(?:\.[A-Za-z0-9_-]+)*$")]
        private static partial Regex StreamFieldRegex();


        public static string SecretUserKey(string storageClass) => $"{storageClass}_user";

        public static string SecretPasswordKey(string storageClass) => $"{storageClass}_password";

        public static string SinkId(string storageClass, bool containers) => containers ? $"store-{storageClass}-containers" : $"store-{storageClass}";

        public static string GuardIdOf(bool containers) => containers ? ContainersGuardId : GuardId;

        public static string RouterIdOf(bool containers) => containers ? ContainersRouterId : RouterId;


        /// <summary>
        /// The product's host configuration. <paramref name="versionKey"/>: the server's key for the version, which covers
        /// the write logins as a keyed hash (HMAC-SHA256), so the version an agent posts to its sensors (seen by the
        /// product's viewers) says nothing about a password. <paramref name="naming"/> (#2118 part 6b): the names of the
        /// answer, <see cref="HostNaming.Own"/> when null; an additional product's answer has every name tagged with the
        /// product, so it loads into one Vector beside the agent's own, and no source the server added by itself
        /// (<see cref="EffectiveLogSource.Implicit"/>): such a source covers the whole host, other products' lines included.
        /// One the product or its type lists is sent in both answers.
        /// </summary>
        public static HostComposition Compose(HostLogInput input, LogStoreOptions store, ILogStoreSecrets secrets, byte[] versionKey,
            HostPlatform platform = HostPlatform.Linux, HostNaming naming = null)
        {
            ArgumentNullException.ThrowIfNull(input);
            naming ??= HostNaming.Own;
            ArgumentNullException.ThrowIfNull(store);
            ArgumentNullException.ThrowIfNull(secrets);

            if (versionKey is not { Length: >= 16 })
                throw new ArgumentException("The version key has at least 16 bytes.", nameof(versionKey));

            if (!store.IsOn)
                return HostComposition.StoreOff;

            var type = input.ProductType is null ? null : input.Rules.Types.FirstOrDefault(t => t.Name == input.ProductType);

            if (input.ProductType is not null && type is null)
                return HostComposition.Refuse($"The rules of the product type '{input.ProductType}' cannot be read.");

            var defaultClass = type?.DefaultClass ?? store.DefaultClass;

            if (defaultClass is null)
                return HostComposition.Refuse("The log store has no storage class.");

            // The classes a line of this product can be routed to; each needs a target in the product's tenant.
            var classes = (type?.ClassRoutes.Select(r => r.Class) ?? []).Append(defaultClass).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            var targets = new Dictionary<string, LogStoreTarget>(StringComparer.Ordinal);
            var retention = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);
            var secretValues = new SortedDictionary<string, string>(StringComparer.Ordinal);

            foreach (var storageClass in classes)
            {
                var target = store.Find(storageClass, input.Tenant.AccountId, input.Tenant.ProjectId);

                if (target is null)
                    return HostComposition.Refuse($"The storage class '{storageClass}' is not written in the tenant {input.Tenant} of the product's folder.");

                if (TargetProblem(target, secrets, secretValues, naming) is { } problem)
                    return HostComposition.Refuse(problem);

                if ((target.Retention ?? store.RetentionOf(storageClass)) is not { } classRetention)
                    return HostComposition.Refuse($"The retention of the storage class '{storageClass}' is not set: the guard's time window and the agents' deletion of undelivered files need it.");

                targets[storageClass] = target;
                retention[storageClass] = classRetention;
            }

            var entries = new List<HostSourceEntry>();
            var files = new List<HostConfigurationFile>();
            var stamps = new List<(string Id, bool Containers)>();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            // The agent's own log is read from its file (the system log's source comes after every other).
            var agentIsRead = false;
            // The Event Log channels the sources composed so far read, and what reads each (Vector reads a channel with one source only).
            var channelReaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var otherContainers = new List<(int File, int Entry, LogSource Source, string ComponentId, string StampId)>();
            var moduleContainers = new List<(int File, int Entry, ModuleContainerSource Source, string Output, string ComponentId)>();

            foreach (var effective in input.Sources)
            {
                var source = effective.SystemLog ? SystemLogOn(platform, effective.Source) : effective.Source;

                if (!source.Enabled)
                    continue;

                var key = KeyOf(source.Id, keys, naming.MaxPlainKey);
                var componentId = naming.Id($"src-{key}");
                var stampId = naming.Id($"stamp-{key}");
                var fileName = naming.File($"source-{key}.json");

                var (spec, skipped) = platform == HostPlatform.Windows
                    ? WindowsSourceFile(input, type, source, componentId, stampId, classes, retention, defaultClass)
                    : SourceFile(input, type, source, componentId, stampId, classes, retention, defaultClass);

                var output = stampId;

                // The conventional folder reported, or entered and read through a declared kind (#2118). Skipped, not dropped, as below.
                if (effective.ModuleFolder is { } folder)
                    skipped ??= ConventionalFolder.NotRead(source, folder.Declared);

                if (skipped is null && effective.ModuleFolder is { } module)
                    (output, skipped) = AddModuleFolder(input, module, spec, naming.Id($"p-{key}-"), componentId, stampId);

                if (skipped is null && effective.ModuleContainer is { } containers)
                    (output, skipped) = AddModuleContainers(input, containers, spec, naming.Id($"p-{key}-"), componentId, stampId);

                if (skipped is null && effective.SystemLog && platform == HostPlatform.Windows)
                    skipped = SystemLogChannelsTaken(channelReaders);

                if (skipped is null && effective.SystemLog)
                    AddSystemLog(platform, spec, componentId, stampId, agentIsRead);

                // Skipped, not dropped: it stays among the known sources, so an agent that gets them keeps its read positions.
                // Without the positions the deletion rule takes a file both products have read as the own product's alone, and
                // deletes it after the quiet period instead of the retention.
                if (naming.Tag is not null && effective.Implicit)
                    skipped ??= ConventionalRootIsShared;

                skipped ??= HostConfigurationSchema.CheckSpec(spec, platform);

                // Every container source feeds one transform, which takes at most MaxComponents inputs: the module container
                // sources past it are left out, the product's own and its type's (at most 201 together) never.
                if (skipped is null && effective.ModuleContainer is { } past && stamps.Count(s => s.Containers) >= HostConfigurationSchema.MaxComponents)
                    skipped = ModuleContainersPastInputs(past);

                entries.Add(new HostSourceEntry(source.Id, source.Kind, effective.FromProductType, componentId, fileName, skipped, effective.ModuleFolder is not null,
                    effective.ModuleContainer is not null, effective.SystemLog));

                if (skipped is not null)
                    continue;

                agentIsRead |= effective.ModuleFolder?.Module == ProductLogsService.AgentModuleName;

                if (source.Kind == LogSourceKind.WindowsEventLog)
                    foreach (var channel in source.Channels ?? [])
                        channelReaders.TryAdd(channel, source.Module ?? source.Id);

                if (effective.ModuleContainer is { } read)
                    moduleContainers.Add((files.Count, entries.Count - 1, read, output, componentId));
                else if (source.Kind == LogSourceKind.Containers)
                    otherContainers.Add((files.Count, entries.Count - 1, source, componentId, stampId));

                files.Add(new HostConfigurationFile(fileName, Hash(spec.ToJsonString()), spec));
                stamps.Add((output, source.Kind == LogSourceKind.Containers));
            }

            // A container belongs to one module (#2118, owner): what a module's containers source reads, no other container
            // source of the product reads. Only the module sources composed here count. The other source is told what to
            // leave out for which module source (leaveOut), and the Linux agent leaves it out only while that module source
            // is applied on the host, so nothing goes unread when the host refuses the module's file. An other source is
            // never displaced: when its leaveOut would make it refused (past the names it may carry), the module sources
            // that asked it are not sent instead, with the reason, and the other source stays as it was, reading them; then
            // the exclusions are worked out again without them.
            var reading = moduleContainers.ToList();

            while (true)
            {
                var patches = new List<(int File, JsonObject Spec)>();
                (LogSource Source, List<ModuleContainerSource> Asked, string Problem)? refused = null;

                foreach (var other in otherContainers)
                {
                    var spec = files[other.File].Spec.DeepClone().AsObject();
                    var asked = LeaveModuleContainersOut(other.Source, [.. reading.Select(m => (m.Source, m.ComponentId))], spec, other.ComponentId);

                    if (asked.Count == 0)
                        continue;

                    if (HostConfigurationSchema.CheckSpec(spec, platform) is { } problem)
                    {
                        refused = (other.Source, asked, problem);
                        break;
                    }

                    patches.Add((other.File, spec));
                }

                if (refused is not { } failed)
                {
                    foreach (var (file, spec) in patches)
                        files[file] = files[file] with { Spec = spec, Version = Hash(spec.ToJsonString()) };

                    break;
                }

                foreach (var module in reading.Where(m => failed.Asked.Contains(m.Source)).ToList())
                {
                    entries[module.Entry] = entries[module.Entry] with { Skipped = ModuleContainersNotLeftOut(module.Source, failed.Source.Id, failed.Problem) };
                    files[module.File] = null;
                    stamps.RemoveAll(s => s.Id == module.Output);
                    reading.Remove(module);
                }
            }

            files.RemoveAll(f => f is null);

            if (stamps.Count == 0)
                return new HostComposition(HostCompositionOutcome.NothingToSend, null, $"No log source of the product can be read by a {PlatformName(platform)} agent." +
                    (entries.Any(e => e.Skipped == ConventionalRootIsShared) ? $" {ConventionalRootIsShared}" : string.Empty), entries);

            // The sources the product keeps but this host does not run now (#2102): the agent keeps their read positions.
            // Their keys are taken after the rendered ones, so the rendered keys stay what they were.
            var known = new SortedSet<string>(entries.Where(e => !e.Included).Select(e => e.ComponentId), StringComparer.Ordinal);

            foreach (var effective in input.Sources.Where(e => !e.Source.Enabled))
                known.Add(naming.Id($"src-{KeyOf(effective.Source.Id, keys, naming.MaxPlainKey)}"));

            foreach (var id in input.SwitchedOffSourceIds ?? [])
                known.Add(naming.Id($"src-{KeyOf(id, keys, naming.MaxPlainKey)}"));

            var rendered = entries.Where(e => e.Included).Select(e => e.ComponentId).ToHashSet(StringComparer.Ordinal);

            foreach (var id in input.KnownToOlderAgents ?? [])
                if (!rendered.Contains(id))
                    known.Add(id);

            JsonObject pipeline;

            try
            {
                pipeline = Pipeline(input, stamps, classes, targets, retention, defaultClass, naming);
            }
            catch (ArgumentException ex)
            {
                // The generator refuses a text that would not stay a literal (SECRET[, a control character).
                return HostComposition.Refuse($"The rules cannot be generated: {ex.Message}", entries);
            }

            var pipelineFile = naming.File(PipelineFile);

            if (HostConfigurationSchema.CheckSpec(pipeline, platform) is { } pipelineProblem)
                return HostComposition.Refuse($"The generated {pipelineFile} would be refused by the agent: {pipelineProblem}", entries);

            files.Insert(0, new HostConfigurationFile(pipelineFile, Hash(pipeline.ToJsonString()), pipeline));
            files.Sort((a, b) => a.Name == pipelineFile ? -1 : b.Name == pipelineFile ? 1 : string.CompareOrdinal(a.Name, b.Name));

            // Two versions, one per body (#2102): an older agent's, of the files and secrets as before, and the one with
            // knownSources, which also covers the known sources (a change of them alone is applied, and removes the read
            // positions of a source deleted while it was switched off) and a marker, so the two never meet, an empty list too.
            string VersionOf(IEnumerable<string> known) => Convert.ToHexString(HMACSHA256.HashData(versionKey, Encoding.UTF8.GetBytes(
                string.Join("\n", files.Select(f => $"{f.Name} {f.Version}").Concat(known)
                    .Concat(secretValues.Select(p => $"{p.Key}={p.Value}"))))))[..16].ToLowerInvariant();

            var configuration = new HostConfiguration
            {
                Version = VersionOf([]),
                KnownSourcesVersion = VersionOf(known.Select(id => $"known {id}").Prepend("knownSources")),
                Files = files,
                Secrets = secretValues,
                KnownSources = [.. known],
            };

            if (HostConfigurationSchema.Check(configuration, platform) is { } configurationProblem)
                return HostComposition.Refuse($"The host configuration would be refused by the agent: {configurationProblem}", entries);

            return new HostComposition(HostCompositionOutcome.Composed, configuration, null, entries);
        }


        // The write address, login and stream fields of one class in the product's tenant; null when usable.
        private static string TargetProblem(LogStoreTarget target, ILogStoreSecrets secrets, IDictionary<string, string> secretValues, HostNaming naming)
        {
            var what = $"The storage class '{target.ClassName}' in the tenant {target.Tenant}";

            // The address is never quoted: it may hold a login.
            if (!string.IsNullOrEmpty(target.WriteUri.UserInfo))
                return $"{what}: the write address has a user part; the login is the write login, never part of the address.";

            if (target.WriteUri.Scheme != Uri.UriSchemeHttps)
                return $"{what}: the write address is not https; the agents send only over https.";

            if (target.Write is null)
                return $"{what} has no write login; the agents send only with one.";

            if (!HostConfigurationSchema.IsValidSecretValue(target.Write.User))
                return $"{what}: the write login's user cannot be sent (1 to 1024 printable characters, no quote or backslash).";

            if (!secrets.TryRead(target.Write.PasswordSecret, out var password))
                return $"{what}: the write login's password file '{target.Write.PasswordSecret}' cannot be read.";

            if (!HostConfigurationSchema.IsValidSecretValue(password))
                return $"{what}: the write login's password in '{target.Write.PasswordSecret}' cannot be sent (1 to 1024 printable characters, no quote or backslash).";

            if (!ProductLogsValidator.FieldNameRegex().IsMatch(target.NameField))
                return $"{what}: the name field '{target.NameField}' is not a plain field name.";

            if (target.StreamFields.Count == 0 || target.StreamFields.Any(f => !StreamFieldRegex().IsMatch(f)))
                return $"{what}: the stream fields must be 1 to 64 letters, digits, '_', '.' or '-'.";

            secretValues[naming.SecretKey(SecretUserKey(target.ClassName))] = target.Write.User;
            secretValues[naming.SecretKey(SecretPasswordKey(target.ClassName))] = password;

            return null;
        }


        // === One file per source ===

        private static (JsonObject Spec, string Skipped) SourceFile(HostLogInput input, LogProductType type, LogSource source, string componentId,
            string stampId, IReadOnlyList<string> classes, IReadOnlyDictionary<string, TimeSpan> retention, string defaultClass)
        {
            JsonObject definition;

            switch (source.Kind)
            {
                case LogSourceKind.Folder:
                    if (source.FingerprintLines is not null || source.SkipHeaderLines is not null)
                        return (null, "Fingerprint settings (more lines, a header to skip) are not supported by the Linux agent yet.");

                    var convention = source.Id == LogSource.ConventionRootId;
                    var folder = convention ? ConventionalRoot : source.Path;

                    if (folder is null || !folder.StartsWith('/'))
                        return (null, "A Windows folder: read by Windows agents.");

                    var include = source.Include is { Count: > 0 } masks ? masks : convention ? [ConventionInclude] : [];
                    var classOfSource = convention ? null : LogClassRoutes.ClassOf(type, source.Module ?? "*", source.LogKind ?? "*", defaultClass);

                    // The convention root holds every module and kind: an undelivered file stays as long as the longest
                    // class keeps lines (the delivery-bound retention; a delivered one goes after the host's quiet period).
                    var keep = classOfSource is null ? classes.Max(c => retention[c]) : retention[classOfSource];

                    definition = new JsonObject
                    {
                        ["type"] = "file",
                        ["include"] = new JsonArray([.. include.Select(m => (JsonNode)Under(folder, m))]),
                        ["exclude"] = new JsonArray([.. (source.Exclude ?? []).Select(m => (JsonNode)Under(folder, m))]),
                        ["maxLineBytes"] = MaxLineBytes,
                        ["retentionSecs"] = (long)Math.Ceiling(keep.TotalSeconds),
                        ["deleteOutsideRoot"] = source.DeleteUploaded,
                    };
                    break;

                case LogSourceKind.Journal:
                    definition = new JsonObject
                    {
                        ["type"] = "journald",
                        ["includeUnits"] = new JsonArray([.. source.Units.Select(u => (JsonNode)u)]),
                    };
                    break;

                case LogSourceKind.Containers:
                    // The agent ships no container it was not given by name (its policy names the prefixes it allows).
                    if (source.IncludeNames is not { Count: > 0 })
                        return (null, "No container names to include: the Linux agent ships only containers given by name (or name prefix).");

                    // Excluded images and labels are dropped by the stamp: the Docker source has no such filters.
                    definition = new JsonObject { ["type"] = "docker_logs" };
                    AddList(definition, "includeContainers", source.IncludeNames);
                    AddList(definition, "excludeContainers", source.ExcludeNames);
                    AddList(definition, "includeImages", source.IncludeImages);
                    AddList(definition, "includeLabels", source.IncludeLabels);
                    break;

                case LogSourceKind.WindowsEventLog:
                    return (null, "Windows Event Log: read by Windows agents.");

                default:
                    return (null, $"Unknown source kind {source.Kind}.");
            }

            return WithStamp(input, source, componentId, stampId, definition, HostPlatform.Linux);
        }

        // A Windows agent's source: a folder under a root it resolves (the conventional root as `convention`, so no Windows
        // root literal is written; another folder as its drive-letter path) with masks relative to it, or Event Log channels.
        private static (JsonObject Spec, string Skipped) WindowsSourceFile(HostLogInput input, LogProductType type, LogSource source, string componentId,
            string stampId, IReadOnlyList<string> classes, IReadOnlyDictionary<string, TimeSpan> retention, string defaultClass)
        {
            JsonObject definition;

            switch (source.Kind)
            {
                case LogSourceKind.Folder:
                    if (source.FingerprintLines is not null || source.SkipHeaderLines is not null)
                        return (null, "Fingerprint settings (more lines, a header to skip) are not supported by the Windows agent yet.");

                    var convention = source.Id == LogSource.ConventionRootId;

                    if (!convention && (source.Path is null || !WindowsPaths.LooksLikeWindows(source.Path)))
                        return (null, "A Linux folder: read by Linux agents.");

                    var include = source.Include is { Count: > 0 } masks ? masks : convention ? [WindowsConventionInclude] : [];

                    // The stamp takes the module and the kind from the two parts before the file name, so a mask of the
                    // conventional root names exactly <module>\<kind>\<file>.
                    if (convention && !include.All(IsConventionalRootInclude))
                        return (null, "A mask of the conventional root on Windows names <module>\\<kind>\\<file> (three parts, no '**'): " +
                                      "the Windows agent takes the module and the kind from the last parts of the path.");

                    var classOfSource = convention ? null : LogClassRoutes.ClassOf(type, source.Module ?? "*", source.LogKind ?? "*", defaultClass);
                    var keep = classOfSource is null ? classes.Max(c => retention[c]) : retention[classOfSource];

                    definition = new JsonObject
                    {
                        ["type"] = "file",
                        ["root"] = convention ? ConventionRootReference : source.Path,
                        ["include"] = new JsonArray([.. include.Select(m => (JsonNode)WindowsMask(m))]),
                        ["exclude"] = new JsonArray([.. (source.Exclude ?? []).Select(m => (JsonNode)WindowsMask(m))]),
                        ["maxLineBytes"] = MaxLineBytes,
                        ["retentionSecs"] = (long)Math.Ceiling(keep.TotalSeconds),
                        ["deleteOutsideRoot"] = source.DeleteUploaded,
                    };
                    break;

                case LogSourceKind.WindowsEventLog:
                    // Only new events on the first subscription (owner decision 8 of W2): the agent renders
                    // read_existing_events false, Vector's default.
                    definition = new JsonObject
                    {
                        ["type"] = "windows_event_log",
                        ["channels"] = new JsonArray([.. (source.Channels ?? []).Select(c => (JsonNode)c)]),
                    };

                    if (source.EventFilter is not null)
                        definition["eventQuery"] = source.EventFilter;
                    break;

                case LogSourceKind.Journal:
                    return (null, "The system journal: read by Linux agents; a Windows host has none.");

                case LogSourceKind.Containers:
                    return (null, "Containers: read by Linux agents; there are no containers on Windows agents.");

                default:
                    return (null, $"Unknown source kind {source.Kind}.");
            }

            return WithStamp(input, source, componentId, stampId, definition, HostPlatform.Windows);
        }

        // A source the server generated from a module's folder (#2118; known by how it was made, never by its id): marked
        // for the agent, which then reads only its built-in log file extensions from it, and, when its kind chose a
        // parsing with VRL, given that parsing as a program of its own between its stamp and the pipeline
        // (LogVrlGenerator.ModuleParsing): a parsing Vector refuses refuses this file alone. Returns the component the
        // pipeline takes the source's lines from, or the reason the source is skipped. A folder a collector reported from
        // one host (part 4) names that host: every other host leaves the file out, as if it had not been sent
        // (host_config::for_host); an agent before 0.18.9 (Linux) or 0.9.9 (Windows) refuses the field, with this file only.
        // A kind the module declared (part 5c) is composed the same way, its parsing being the declaration's start pattern
        // and VRL.
        private static (string Output, string Skipped) AddModuleFolder(HostLogInput input, ModuleFolderSource module, JsonObject spec, string parsingPrefix,
            string componentId, string stampId)
        {
            spec["sources"]![componentId]!["logFilesOnly"] = true;

            if (module.Host is { } host)
                spec["sources"]![componentId]!["host"] = host;

            // Part 3: the parsing's start pattern, which the agent renders as Vector's multiline on this source, so the
            // lines of one record (a stack trace) are one event. A source without one composes as before.
            if (module.Parsing is { StartPattern: { Length: > 0 } startPattern })
                spec["sources"]![componentId]!["startPattern"] = startPattern;

            if (module.Parsing is not { Vrl: { } vrl } || string.IsNullOrWhiteSpace(vrl))
                return (stampId, null);

            VrlStage chain;

            try
            {
                chain = LogVrlGenerator.ModuleParsing(input.Rules, stampId, parsingPrefix, input.ProductName, input.ProductType, module.Module, module.Kind, vrl);
            }
            catch (ArgumentException ex)
            {
                return (null, module.Declared
                    ? $"The VRL module '{module.Module}' declared for its kind '{module.Kind}' cannot be generated: {ex.Message}"
                    : $"The parsing '{module.Parsing.Name}' cannot be generated: {ex.Message}");
            }

            var transforms = spec["transforms"]!.AsObject();

            foreach (var component in chain.Components)
                transforms[component.Id] = RemapSpec(component.Definition);

            return (chain.OutputId, null);
        }

        // A source the server generated from a module's containers and its type's container category (#2118, server
        // 3.46.19; known by how it was made, never by its id). Vector's docker_logs includes containers by name prefix
        // only, so when the product lists exact names the stamp drops every line of a container whose name (Vector's
        // container_name, its leading '/' taken off) is neither one of them nor starts with a prefix entry: "shop-api" does
        // not read "shop-api-2". The category's parsing with VRL runs as a program of its own between the stamp and the
        // containers' chain, as a module folder's (LogVrlGenerator.ModuleParsing), and its start pattern joins a record's
        // lines on the source (startPattern, as on a folder). The source tells the Linux agent 0.18.18 (only it gets module
        // container sources, HostConfiguration.TakesModuleContainers) what the product lists, for its claims between products:
        // module {product, containers: [{name, prefix, enteredAt}]}, each name once, enteredAt in EnteredAtFormat. Returns
        // the component the pipeline takes the lines from, or the reason the source is skipped.
        private static (string Output, string Skipped) AddModuleContainers(HostLogInput input, ModuleContainerSource containers, JsonObject spec, string parsingPrefix,
            string componentId, string stampId)
        {
            var definition = spec["sources"]![componentId]!.AsObject();

            if (containers.Parsing is { StartPattern: { Length: > 0 } startPattern })
                definition["startPattern"] = startPattern;

            definition["module"] = new JsonObject
            {
                ["product"] = input.ProductId.ToString("D"),
                ["containers"] = new JsonArray([.. (containers.Listed ?? []).Select(c => (JsonNode)new JsonObject
                {
                    ["name"] = c.Name,
                    ["prefix"] = c.Prefix,
                    ["enteredAt"] = EnteredAtText(c.EnteredAt),
                })]),
            };

            if (containers.ExactNames.Count > 0)
            {
                var stamp = spec["transforms"]![stampId]!.AsObject();
                var kept = new List<string> { $"includes([{string.Join(", ", containers.ExactNames.Select(LogVrlGenerator.Str))}], hsm_c)" };

                kept.AddRange(containers.Prefixes.Select(prefix => $"starts_with(hsm_c, {LogVrlGenerator.Str(prefix)})"));

                try
                {
                    stamp["source"] = (string)stamp["source"] +
                        $"hsm_c = replace(string(.container_name) ?? \"\", {LogVrlGenerator.Regex("^/")}, \"\")\n" +
                        $"if !({string.Join(" || ", kept)}) {{ abort }}\n";
                }
                catch (ArgumentException ex)
                {
                    return (null, $"The source cannot be generated: {ex.Message}");
                }
            }

            if (containers.Parsing is not { Vrl: { } vrl } || string.IsNullOrWhiteSpace(vrl))
                return (stampId, null);

            VrlStage chain;

            try
            {
                chain = LogVrlGenerator.ModuleParsing(input.Rules, stampId, parsingPrefix, input.ProductName, input.ProductType, containers.Module, containers.Kind, vrl);
            }
            catch (ArgumentException ex)
            {
                return (null, $"The parsing '{containers.Parsing.Name}' cannot be generated: {ex.Message}");
            }

            var transforms = spec["transforms"]!.AsObject();

            foreach (var component in chain.Components)
                transforms[component.Id] = RemapSpec(component.Definition);

            return (chain.OutputId, null);
        }

        // The units and the Event Log source the agents write their own log under (hsm-linux-probe.service; event_log.cpp).
        private const string LinuxAgentUnit = "hsm-linux-probe.service";
        private const string WindowsAgentProvider = "HSMAgent";

        private static readonly string[] SystemLogChannels = ["System", "Application"];

        /// <summary>
        /// Why the computer's own log is not read on Windows: another source of the configuration already reads one of its
        /// channels. Vector refuses a second source of a channel, so that one keeps working and the computer's log is left out.
        /// </summary>
        internal static string SystemLogChannelsTaken(IReadOnlyDictionary<string, string> channelReaders) =>
            SystemLogChannels.Select(c => channelReaders.GetValueOrDefault(c)).FirstOrDefault(r => r is not null) is { } reader
                ? $"System or Application is already read by {reader} of this product: remove that source to read the computer's log here."
                : null;

        // The computer's own log as a source of the platform.
        private static LogSource SystemLogOn(HostPlatform platform, LogSource source) => platform == HostPlatform.Windows
            ? source with { Kind = LogSourceKind.WindowsEventLog, Channels = SystemLogChannels }
            : source with { Kind = LogSourceKind.Journal, Units = [] };

        // The computer's own log, whole, from its new lines on (the agents' rule). A line keeps its time, text and level and
        // what wrote it; the other fields of the journal and of an event (command lines, event data) are not stored: the
        // masking does not see them. The agent's own lines are left out while they are read from its file.
        private static void AddSystemLog(HostPlatform platform, JsonObject spec, string componentId, string stampId, bool agentIsRead)
        {
            const string kept = "\"timestamp\": .timestamp, \"message\": .message, \"source_type\": .source_type, \"product\": .product, " +
                                "\"product_type\": .product_type, \"host\": .host, \"module\": .module, \"kind\": .kind, \"level\": hsm_level";
            string own, level, fields;

            if (platform == HostPlatform.Windows)
            {
                // Tells the agent this source from an administrator's own one with the same channels: its refusal is no fault.
                spec["sources"]![componentId]!["systemLog"] = true;
                own = $"(string(.provider_name) ?? \"\") == {LogVrlGenerator.Str(WindowsAgentProvider)}";
                // 0 and 4 are information, 5 verbose.
                level = "hsm_n = to_int(.level_value) ?? 4\n" +
                        "hsm_level = if hsm_n == 1 { \"critical\" } else if hsm_n == 2 { \"error\" } else if hsm_n == 3 { \"warning\" } else if hsm_n == 5 { \"debug\" } else { \"info\" }\n";
                fields = "\"channel\": .channel, \"provider\": .provider_name, \"event_id\": .event_id";
            }
            else
            {
                spec["sources"]![componentId] = new JsonObject { ["type"] = "journald", ["wholeJournal"] = true };
                own = $"(string(._SYSTEMD_UNIT) ?? \"\") == {LogVrlGenerator.Str(LinuxAgentUnit)}";
                level = "hsm_n = to_int(.PRIORITY) ?? 6\n" +
                        "hsm_level = if hsm_n <= 2 { \"critical\" } else if hsm_n == 3 { \"error\" } else if hsm_n == 4 { \"warning\" } else if hsm_n <= 6 { \"info\" } else { \"debug\" }\n" +
                        "hsm_program = if ._TRANSPORT == \"kernel\" { \"kernel\" } else { .SYSLOG_IDENTIFIER || ._COMM }\n";
                fields = "\"unit\": ._SYSTEMD_UNIT, \"program\": hsm_program, \"pid\": ._PID";
            }

            var stamp = spec["transforms"]![stampId]!.AsObject();

            stamp["source"] = (string)stamp["source"] + (agentIsRead ? $"if {own} {{ abort }}\n" : "") + level + $". = compact({{ {kept}, {fields} }}, string: false)\n";
        }

        // The time a module container was listed as the Linux agent compares it (#2118, agent 0.18.18): UTC, seven fraction
        // digits, so the texts sort as the times do. A time of unknown kind is taken as UTC, as the server stores it.
        internal static string EnteredAtText(DateTime at) =>
            (at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : at).ToString(HostConfigurationSchema.EnteredAtFormat, System.Globalization.CultureInfo.InvariantCulture);

        // How a container source of a product leaves out the containers its modules read (#2118, owner: a container belongs to
        // one module, its lines are stored once). The source gets leaveOut: per module source (its component id), the names
        // it reads of that module's, each exact or a prefix; the Linux agent 0.18.18 leaves them out only while that module
        // source is applied on the host (a prefix through excludeContainers, an exact name dropped by the source's stamp, so
        // longer names stay), and never counts them against another product's sources (its claims). Only what the source can
        // read is listed: a prefix entry that one of the source's names begins or that begins one of them, an exact name that
        // begins with one of them.
        // Returns the module sources whose containers it lists (none: the spec is as it was).
        private static List<ModuleContainerSource> LeaveModuleContainersOut(LogSource source, IReadOnlyList<(ModuleContainerSource Source, string ComponentId)> modules,
            JsonObject spec, string componentId)
        {
            if (modules.Count == 0 || source.IncludeNames is not { Count: > 0 } include)
                return [];

            var excluded = source.ExcludeNames ?? [];
            bool Reads(string name) => include.Any(i => name.StartsWith(i, StringComparison.Ordinal)) && !excluded.Any(x => name.StartsWith(x, StringComparison.Ordinal));

            bool Overlaps(string prefix) => include.Any(i => prefix.StartsWith(i, StringComparison.Ordinal) || i.StartsWith(prefix, StringComparison.Ordinal)) &&
                                            !excluded.Any(x => prefix.StartsWith(x, StringComparison.Ordinal));

            var leaveOut = new JsonArray();
            var asked = new List<ModuleContainerSource>();

            foreach (var (module, moduleId) in modules.OrderBy(m => m.ComponentId, StringComparer.Ordinal))
            {
                var names = module.Prefixes.Where(Overlaps).Select(name => (Name: name, Prefix: true))
                    .Concat(module.ExactNames.Where(Reads).Select(name => (Name: name, Prefix: false)))
                    .OrderBy(n => n.Name, StringComparer.Ordinal)
                    .ToList();

                if (names.Count == 0)
                    continue;

                leaveOut.Add(new JsonObject
                {
                    ["source"] = moduleId,
                    ["containers"] = new JsonArray([.. names.Select(n => (JsonNode)new JsonObject { ["name"] = n.Name, ["prefix"] = n.Prefix })]),
                });
                asked.Add(module);
            }

            if (asked.Count > 0)
                spec["sources"]![componentId]!["leaveOut"] = leaveOut;

            return asked;
        }

        /// <summary>
        /// The start of the reason a module container source is not sent for a reason of its own (#2118, server 3.46.19):
        /// the module's state is a problem with it, never a quiet "not sent" (<see cref="ModuleLogStates.OfContainers"/>).
        /// </summary>
        public const string ModuleContainersNotSent = "Not sent: the containers of the module '";

        // Past the inputs of the containers' transform.
        internal static string ModuleContainersPastInputs(ModuleContainerSource module) =>
            $"{ModuleContainersNotSent}{module.Module}' (category '{module.Kind}') would be container source {HostConfigurationSchema.MaxComponents + 1} or later of the host " +
            $"configuration, which reads at most {HostConfigurationSchema.MaxComponents} (the product's own, its type's and its modules' together): remove container sources.";

        // Leaving them out of another source of the product would make that source refused: that source keeps reading them.
        internal static string ModuleContainersNotLeftOut(ModuleContainerSource module, string otherSourceId, string problem) =>
            $"{ModuleContainersNotSent}{module.Module}' (category '{module.Kind}') are read by the product's source '{otherSourceId}', and leaving them out of it " +
            $"would make it refused ({problem}): that source keeps reading them, so the module's container source is not sent and no line is stored twice.";

        // The source and the remap that stamps its lines, as one file's spec.
        private static (JsonObject Spec, string Skipped) WithStamp(HostLogInput input, LogSource source, string componentId, string stampId, JsonObject definition,
            HostPlatform platform)
        {
            string stamp;

            try
            {
                stamp = Stamp(input, source, platform);
            }
            catch (ArgumentException ex)
            {
                return (null, $"The source cannot be generated: {ex.Message}");
            }

            var spec = new JsonObject
            {
                ["sources"] = new JsonObject { [componentId] = definition },
                ["transforms"] = new JsonObject
                {
                    [stampId] = new JsonObject
                    {
                        ["type"] = "remap",
                        ["inputs"] = new JsonArray(componentId),
                        ["source"] = stamp,
                    },
                },
            };

            return (spec, null);
        }

        // The fields that say whose line it is (ADR-0026 point 9), set on every line of the source before the rules; the
        // masking stage snapshots them and the parsing stage sets them again after the rules.
        private static string Stamp(HostLogInput input, LogSource source, HostPlatform platform)
        {
            var vrl = new StringBuilder();

            vrl.AppendLine($".product = {LogVrlGenerator.Str(input.ProductName)}");
            vrl.AppendLine(input.ProductType is null ? "del(.product_type)" : $".product_type = {LogVrlGenerator.Str(input.ProductType)}");
            vrl.AppendLine(LogVrlGenerator.HostStamp);

            // A Windows file's lines end with CR LF and Vector splits on LF: the CR goes before the masking, which runs next.
            if (platform == HostPlatform.Windows && source.Kind == LogSourceKind.Folder)
                vrl.AppendLine($"if is_string(.message) {{ .message = replace(string!(.message), {LogVrlGenerator.Regex("\\r$")}, \"\") }}");

            switch (source.Kind)
            {
                case LogSourceKind.Folder when source.Id == LogSource.ConventionRootId && platform == HostPlatform.Windows:
                    // <root>\<module>\<kind>\<file>, the root resolved by the agent: the two parts before the file name,
                    // with either separator.
                    vrl.AppendLine($"hsm_p = split(string(.file) ?? \"\", {LogVrlGenerator.Regex(@"[\\/]")})");
                    vrl.AppendLine(source.Module is null ? ".module = string(hsm_p[-3]) ?? \"\"" : $".module = {LogVrlGenerator.Str(source.Module)}");
                    vrl.AppendLine(source.LogKind is null ? ".kind = string(hsm_p[-2]) ?? \"\"" : $".kind = {LogVrlGenerator.Str(source.LogKind)}");
                    break;

                case LogSourceKind.Folder when source.Id == LogSource.ConventionRootId:
                    // <root>/<module>/<kind>/<file>
                    vrl.AppendLine($"hsm_m = parse_regex(string(.file) ?? \"\", {LogVrlGenerator.Regex("^" + Regex.Escape(ConventionalRoot) + "/(?P<module>[^/]+)/(?P<kind>[^/]+)/")}) ?? {{}}");
                    vrl.AppendLine(source.Module is null ? ".module = string(hsm_m.module) ?? \"\"" : $".module = {LogVrlGenerator.Str(source.Module)}");
                    vrl.AppendLine(source.LogKind is null ? ".kind = string(hsm_m.kind) ?? \"\"" : $".kind = {LogVrlGenerator.Str(source.LogKind)}");
                    break;

                case LogSourceKind.Containers:
                    vrl.AppendLine(source.Module is null
                        ? $".module = replace(string(.container_name) ?? \"\", {LogVrlGenerator.Regex("^/")}, \"\")"
                        : $".module = {LogVrlGenerator.Str(source.Module)}");
                    vrl.AppendLine(source.LogKind is null ? ".kind = string(.stream) ?? \"\"" : $".kind = {LogVrlGenerator.Str(source.LogKind)}");

                    // The administrator's exclusions the Docker source cannot make: the lines are not read on.
                    if (source.ExcludeImages is { Count: > 0 } images)
                        vrl.AppendLine($"if includes([{string.Join(", ", images.Select(LogVrlGenerator.Str))}], string(.image) ?? \"\") {{ abort }}");

                    if (source.ExcludeLabels is { Count: > 0 } labels)
                    {
                        vrl.AppendLine("hsm_l = object(.label) ?? {}");

                        foreach (var label in labels)
                        {
                            var at = label.IndexOf('=');
                            var name = at < 0 ? label : label[..at];

                            vrl.AppendLine(at < 0
                                ? $"if (get(hsm_l, [{LogVrlGenerator.Str(name)}]) ?? null) != null {{ abort }}"
                                : $"if (get(hsm_l, [{LogVrlGenerator.Str(name)}]) ?? null) == {LogVrlGenerator.Str(label[(at + 1)..])} {{ abort }}");
                        }
                    }
                    break;

                default:
                    vrl.AppendLine($".module = {LogVrlGenerator.Str(source.Module ?? "")}");
                    vrl.AppendLine($".kind = {LogVrlGenerator.Str(source.LogKind ?? "")}");
                    break;
            }

            return vrl.ToString().Replace("\r\n", "\n");
        }


        // === The shared pipeline ===

        // Two chains that never meet, each with masking first: the file sources' (to the memory-buffered sinks, whose
        // delivery the agent's deletion of read files rests on) and the containers' (to the disk-buffered sinks). The
        // agent's helper follows every input statically, so a shared stage would make every file source reach a disk
        // buffer, and the helper would never delete its files.
        private static JsonObject Pipeline(HostLogInput input, IReadOnlyList<(string Id, bool Containers)> stamps, IReadOnlyList<string> classes,
            IReadOnlyDictionary<string, LogStoreTarget> targets, IReadOnlyDictionary<string, TimeSpan> retention, string defaultClass, HostNaming naming)
        {
            var transforms = new JsonObject();
            var sinks = new JsonObject();
            var guard = Guard(classes, targets, retention);

            foreach (var containers in new[] { false, true })
            {
                var inputs = stamps.Where(s => s.Containers == containers).Select(s => s.Id).Order(StringComparer.Ordinal).ToList();

                if (inputs.Count == 0)
                    continue;

                var options = new LogVrlOptions { IdPrefix = naming.Id(containers ? ContainersIdPrefix : IdPrefix), DefaultClass = defaultClass };

                var masking = LogVrlGenerator.Masking(input.Rules, inputs, options);
                var parsing = LogVrlGenerator.Parsing(input.Rules, masking.Outputs, options);
                var routes = LogVrlGenerator.ClassRoutes(input.Rules, parsing.OutputId, options);

                // A stage with nothing to do (no type has parsing rules) has an empty program, which the agent refuses: it
                // is left out, and what read from it reads from its inputs.
                var skipped = new Dictionary<string, JsonArray>(StringComparer.Ordinal);

                foreach (var component in masking.Components.Concat(parsing.Components).Concat(routes.Components))
                {
                    var spec = RemapSpec(component.Definition);
                    var rewired = Rewire((JsonArray)spec["inputs"], skipped);

                    if (string.IsNullOrWhiteSpace((string)spec["source"]))
                    {
                        skipped[component.Id] = rewired;
                        continue;
                    }

                    spec["inputs"] = rewired;
                    transforms[component.Id] = spec;
                }

                var guardId = naming.Id(GuardIdOf(containers));
                var routerId = naming.Id(RouterIdOf(containers));

                transforms[guardId] = new JsonObject
                {
                    ["type"] = "remap",
                    ["inputs"] = Rewire(new JsonArray(routes.OutputId), skipped),
                    ["source"] = guard,
                };

                var outputs = new JsonObject();

                foreach (var storageClass in classes)
                {
                    outputs[storageClass] = LogVrlGenerator.ClassCondition(storageClass);
                    sinks[naming.Id(SinkId(storageClass, containers))] = Sink(targets[storageClass], $"{routerId}.{storageClass}", containers, naming);
                }

                transforms[routerId] = new JsonObject
                {
                    ["type"] = "route",
                    ["inputs"] = new JsonArray(guardId),
                    ["route"] = outputs,
                    ["rerouteUnmatched"] = false,
                };
            }

            return new JsonObject { ["transforms"] = transforms, ["sinks"] = sinks };
        }

        // The inputs with each left-out stage replaced by the inputs it had, in order and without repeats.
        private static JsonArray Rewire(JsonArray inputs, IReadOnlyDictionary<string, JsonArray> skipped)
        {
            var ids = new List<string>();

            foreach (var id in inputs.Select(i => (string)i))
                foreach (var resolved in skipped.TryGetValue(id, out var replaced) ? replaced.Select(r => (string)r) : [id])
                    if (!ids.Contains(resolved))
                        ids.Add(resolved);

            return new JsonArray([.. ids.Select(id => (JsonNode)id)]);
        }

        // A generated remap as the schema holds it; Vector's defaults (drop_on_abort true, drop_on_error and
        // reroute_dropped false) are left out.
        private static JsonObject RemapSpec(JsonObject definition)
        {
            var spec = new JsonObject
            {
                ["type"] = "remap",
                ["inputs"] = definition["inputs"]!.DeepClone(),
                ["source"] = (string)definition["source"],
            };

            if (definition["drop_on_abort"] is { } abort && !(bool)abort)
                spec["dropOnAbort"] = false;

            if (definition["drop_on_error"] is { } error && (bool)error)
                spec["dropOnError"] = true;

            if (definition["reroute_dropped"] is { } reroute && (bool)reroute)
                spec["rerouteDropped"] = true;

            return spec;
        }

        private static JsonObject Sink(LogStoreTarget target, string input, bool containers, HostNaming naming)
        {
            var address = target.WriteUri.GetLeftPart(UriPartial.Path).TrimEnd('/');

            return new JsonObject
            {
                ["type"] = "http",
                ["inputs"] = new JsonArray(input),
                ["uri"] = $"{address}/insert/jsonline?_stream_fields={string.Join(",", target.StreamFields)}&_msg_field=message&_time_field=timestamp",
                ["auth"] = new JsonObject
                {
                    ["strategy"] = "basic",
                    ["user"] = HostConfigurationSchema.SecretReference(naming.SecretKey(SecretUserKey(target.ClassName))),
                    ["password"] = HostConfigurationSchema.SecretReference(naming.SecretKey(SecretPasswordKey(target.ClassName))),
                },
                ["headers"] = new JsonObject
                {
                    ["AccountID"] = target.AccountId.ToString(CultureInfo.InvariantCulture),
                    ["ProjectID"] = target.ProjectId.ToString(CultureInfo.InvariantCulture),
                },
                ["compression"] = "zstd",
                ["buffer"] = containers ? "disk" : "memory",
            };
        }

        /// <summary>
        /// The guard, the last transform before the sinks and never part of a rule (ADR-0026 point 9): the name field of
        /// the store, the field count, the time window (half the class's retention back, one day ahead) and the size, so the
        /// store neither refuses a request nor silently drops a line it answered 200 for.
        /// </summary>
        private static string Guard(IReadOnlyList<string> classes, IReadOnlyDictionary<string, LogStoreTarget> targets, IReadOnlyDictionary<string, TimeSpan> retention)
        {
            var vrl = new StringBuilder();

            vrl.AppendLine($"hsm_class = string({LogVrlGenerator.ClassMetadata}) ?? \"\"");

            // A cut event keeps the fields that say whose line it is and the stream fields of every class, so a cut line
            // stays in its stream.
            var kept = KeptFields.Concat(classes.SelectMany(c => targets[c].StreamFields)).Distinct(StringComparer.Ordinal).ToList();

            // Fields: the store drops a line with more than 1000.
            vrl.AppendLine($"if length(keys(flatten({LogVrlGenerator.EventRoot}))) > {MaxFields} {{");
            AppendKept(vrl, "  ", kept, withMessage: true);
            vrl.AppendLine("  hsm_k.parse_skipped = \"too_many_fields\"");
            vrl.AppendLine("  . = hsm_k");
            vrl.AppendLine("}");

            // Time: the store drops a line older than its retention or later than its future window. Half the retention
            // back, because a line may wait in retry during an outage.
            vrl.AppendLine("hsm_back = 0");

            for (var i = 0; i < classes.Count; i++)
                vrl.AppendLine($"{(i == 0 ? "if" : "} else if")} hsm_class == {LogVrlGenerator.Str(classes[i])} {{ hsm_back = {(long)(retention[classes[i]].TotalSeconds / 2)}");

            vrl.AppendLine("}");
            vrl.AppendLine("hsm_now = now()");
            vrl.AppendLine("hsm_t, hsm_te = timestamp(.timestamp)");
            vrl.AppendLine("hsm_ok = false");
            vrl.AppendLine("if hsm_te == null {");
            vrl.AppendLine("  hsm_age = to_unix_timestamp(hsm_now) - to_unix_timestamp(hsm_t)");
            vrl.AppendLine($"  hsm_ok = hsm_age <= hsm_back && hsm_age >= -{FutureSeconds}");
            vrl.AppendLine("}");
            vrl.AppendLine("if !hsm_ok {");
            vrl.AppendLine("  if exists(.timestamp) { .original_time = .timestamp }");
            vrl.AppendLine("  .timestamp = hsm_now");
            vrl.AppendLine("  .time_adjusted = true");
            vrl.AppendLine("}");

            // Size: the store drops a line over 256 KiB. The whole event is measured, not the message alone.
            vrl.AppendLine("hsm_b = length(encode_json(.))");
            vrl.AppendLine($"if hsm_b > {MaxEventBytes} {{");
            vrl.AppendLine("  hsm_msg = string(.message) ?? encode_json(.message)");
            AppendKept(vrl, "  ", kept, withMessage: false);
            vrl.AppendLine($"  hsm_k.message = truncate(hsm_msg, {MessageChars})");
            vrl.AppendLine("  hsm_k.truncated = true");
            vrl.AppendLine("  hsm_k.original_bytes = hsm_b");
            vrl.AppendLine("  . = hsm_k");

            // Measured again: the kept text fields are cut too; a field that is not text stays only when it is short.
            vrl.AppendLine($"  if length(encode_json(.)) > {MaxEventBytes} {{");
            vrl.AppendLine("    hsm_k = {}");

            foreach (var field in kept)
            {
                var path = VrlPath(field);
                vrl.AppendLine($"    if exists(.{path}) {{ hsm_v = .{path}; if is_string(hsm_v) {{ hsm_k.{path} = truncate(string(hsm_v) ?? \"\", {KeptFieldChars}) }} " +
                               $"else if length(encode_json(hsm_v)) <= {KeptFieldChars} {{ hsm_k.{path} = hsm_v }} }}");
            }

            vrl.AppendLine("    hsm_k.message = .message");
            vrl.AppendLine("    hsm_k.truncated = true");
            vrl.AppendLine("    hsm_k.original_bytes = hsm_b");
            vrl.AppendLine("    . = hsm_k");

            // Still over (many long stream fields): whose line it is and a message bounded in bytes, which always fit.
            vrl.AppendLine($"    if length(encode_json(.)) > {MaxEventBytes} {{");
            AppendKept(vrl, "      ", KeptFields, withMessage: false);
            vrl.AppendLine($"      hsm_k.message = truncate(hsm_msg, {CutMessageChars})");
            vrl.AppendLine("      hsm_k.truncated = true");
            vrl.AppendLine("      hsm_k.original_bytes = hsm_b");
            vrl.AppendLine("      . = hsm_k");
            vrl.AppendLine("    }");
            vrl.AppendLine("  }");
            vrl.AppendLine("}");

            // The store's name field, where it is not `product` (an existing store's tenant): last, after both cuts, which
            // keep `product`.
            foreach (var storageClass in classes.Where(c => targets[c].NameField != "product"))
                vrl.AppendLine($"if hsm_class == {LogVrlGenerator.Str(storageClass)} {{ .{targets[storageClass].NameField} = .product; del(.product) }}");

            return vrl.ToString().Replace("\r\n", "\n");
        }

        private static void AppendKept(StringBuilder vrl, string indent, IReadOnlyList<string> kept, bool withMessage)
        {
            vrl.AppendLine($"{indent}hsm_k = {{}}");

            foreach (var field in withMessage ? kept.Append("message") : kept)
            {
                var path = VrlPath(field);
                vrl.AppendLine($"{indent}if exists(.{path}) {{ hsm_k.{path} = .{path} }}");
            }
        }

        // A field name as a VRL path: a dot nests (as the store flattens nested fields), a part that is not a plain
        // identifier is quoted.
        private static string VrlPath(string field) =>
            string.Join(".", field.Split('.').Select(part => PlainPathPartRegex().IsMatch(part) ? part : LogVrlGenerator.Str(part)));

        [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
        private static partial Regex PlainPathPartRegex();


        // === Helpers ===

        // A key for the component and file names of a source: its id in the alphabet of component ids, with a short hash
        // of the id when the id had to change, so two sources never share a key. Its plain part is at most maxPlain
        // characters (HostNaming.MaxPlainKey: shorter in an additional product's answer, whose names carry its tag).
        internal static string KeyOf(string sourceId, ISet<string> taken, int maxPlain = HostNaming.OwnMaxPlainKey)
        {
            if (sourceId == LogSource.ConventionRootId && taken.Add("root"))
                return "root";

            if (sourceId == LogSource.ConventionContainersId && taken.Add("containers"))
                return "containers";

            var plain = new string([.. sourceId.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '-')]).Trim('-', '_');

            if (plain.Length > maxPlain)
                plain = plain[..maxPlain].Trim('-', '_');

            if (plain == sourceId && plain.Length > 0 && taken.Add(plain))
                return plain;

            // A hashed key may equal a key taken before (an administrator's id written as one): the next hash of the id is
            // tried, so the result depends on the id and the keys before it only.
            var prefix = plain.Length > 0 ? plain + "-" : "";
            var key = $"{prefix}{Hash(sourceId)[..8]}";

            for (var attempt = 1; !taken.Add(key); attempt++)
                key = $"{prefix}{Hash($"{sourceId}\n{attempt}")[..8]}";

            return key;
        }

        private static string Under(string folder, string mask) => $"{folder.TrimEnd('/')}/{mask.Replace('\\', '/')}";

        // A Windows mask with the native separator.
        private static string WindowsMask(string mask) => mask.Replace('/', '\\');

        private static string PlatformName(HostPlatform platform) => platform == HostPlatform.Windows ? "Windows" : "Linux";

        private static void AddList(JsonObject definition, string name, IReadOnlyList<string> values)
        {
            if (values is { Count: > 0 })
                definition[name] = new JsonArray([.. values.Select(v => (JsonNode)v)]);
        }

        internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();
    }
}
