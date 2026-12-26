using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HSMServer.Core.ProductLogs.Host
{
    /// <summary>
    /// The checks the Linux agent's root helper makes on the host configuration before <c>vector validate</c> sees it
    /// (<c>hsm-linux-probe-logs</c>: <c>host_config.rs</c> and <c>schema.rs</c>, #2040 part L2), made on the server too, so
    /// that the server never sends a configuration the helper refuses: the same structure (unknown fields refused at every
    /// level), the same component id, input, pattern, header, URI and secret rules, and the same VRL deny-list.
    ///
    /// Only the host's own policy (<c>/etc/hsm-linux-probe/logs-policy.json</c>: the sink hosts, the folders a file source
    /// may read, the journal units and container name prefixes it allows, the quiet period, whether undelivered files may
    /// be deleted) cannot be checked here; the retention must be at least one day (<see cref="MinRetentionSecs"/>), and a
    /// container filter is checked against what any policy refuses (not a container name, or only hex digits, which would
    /// also match container ids).
    ///
    /// A Windows agent (#2040, part W2) takes the same structure with other sources (<see cref="HostPlatform"/>): a
    /// <c>file</c> source names its <c>root</c> (<c>convention</c>, the agent's <c>%ProgramData%\HSM\logs</c>, or a
    /// drive-letter folder, <see cref="WindowsPaths"/>) and masks relative to it, and <c>windows_event_log</c> takes
    /// channels and a plain XPath <c>eventQuery</c>; there is no <c>journald</c> or <c>docker_logs</c>.
    /// </summary>
    public static partial class HostConfigurationSchema
    {
        /// <summary>
        /// VRL functions no host configuration may call: they reach the network, the environment, secrets, files or
        /// Vector's own internals, or write event contents to Vector's own log (<c>log</c>, <c>assert</c>, <c>assert_eq</c>).
        /// The list of <c>schema::DENIED_VRL_FUNCTIONS</c> (VRL as bundled with Vector 0.63), in its order.
        /// </summary>
        public static readonly IReadOnlyList<string> DeniedVrlFunctions =
        [
            "log",
            "assert",
            "assert_eq",
            "http_request",
            "dns_lookup",
            "reverse_dns",
            "get_env_var",
            "get_secret",
            "set_secret",
            "remove_secret",
            "validate_json_schema",
            "parse_proto",
            "encode_proto",
            "parse_etld",
            "parse_groks",
            "find_enrichment_table_records",
            "get_enrichment_table_record",
            "get_vector_metric",
            "find_vector_metrics",
            "aggregate_vector_metrics",
        ];

        public const string BaseFile = "00-base.json";
        public const int MaxVrlBytes = 64 * 1024;
        public const int MaxComponents = 256;
        public const long MaxConfigurationBytes = 16L << 20;

        // host_config::MAX_KNOWN_SOURCES: the ids of the sources a host keeps the read positions of (#2102).
        public const int MaxKnownSources = 1024;

        // The shortest retention a source may carry: one day. A host keeps an undelivered file for its source's retention
        // and then deletes it (the delivery-bound retention, ADR-0026 point 12 as amended 2026-12-07), so a shorter one is
        // a mistake here, not a host's choice; a host raises any retention below its own quiet period to that period.
        public const long MinRetentionSecs = 86_400;

        public const string SecretBackend = "store";

        // Vector 0.63's windows_event_log (config.rs): at most 63 channels a source (WaitForMultipleObjects), a channel of
        // at most 256 characters, an XPath query of at most 4096.
        public const int MaxEventLogChannels = 63;
        public const int MaxChannelLength = 256;
        public const int MaxEventQueryLength = 4096;

        // The patterns Vector's windows_event_log refuses in an event query (config.rs, validate).
        private static readonly string[] UnsafeQueryPatterns = ["javascript:", "vbscript:", "file://", "ftp:", "<script", "</script"];

        private static readonly string[] DeniedHeaders =
            ["host", "authorization", "proxy-authorization", "connection", "content-length", "content-type", "content-encoding", "transfer-encoding"];


        // \z, not $: $ also matches before a final line feed, which the helper refuses.
        [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{0,63}\z")]
        private static partial Regex IdRegex();

        [GeneratedRegex(@"^(?<scheme>https|http)://(?<host>[A-Za-z0-9](?:[A-Za-z0-9.-]{0,251}[A-Za-z0-9])?)(?::(?<port>[0-9]{1,5}))?(?<rest>/[A-Za-z0-9._~!$&'()*+,;=:@%/?-]*)?$")]
        private static partial Regex UriRegex();

        [GeneratedRegex(@"^SECRET\[store\.[A-Za-z0-9_.-]{1,128}\]$")]
        private static partial Regex SecretReferenceRegex();

        [GeneratedRegex(@"^[A-Za-z0-9:_.@\\-]{1,256}$")]
        private static partial Regex UnitRegex();

        [GeneratedRegex("^[A-Za-z0-9-]{1,64}$")]
        private static partial Regex HeaderNameRegex();

        [GeneratedRegex("^[a-z0-9_-]{1,64}$")]
        private static partial Regex FileStemRegex();

        [GeneratedRegex("^[A-Za-z0-9_.-]{1,128}$")]
        private static partial Regex SecretKeyRegex();

        // A Windows Event Log channel name (Application, Microsoft-Windows-PowerShell/Operational, Windows PowerShell): no
        // wildcard (Vector refuses them), no quote or angle bracket.
        [GeneratedRegex("^[A-Za-z0-9](?:[A-Za-z0-9 ._/-]{0,254}[A-Za-z0-9._/-])?$")]
        private static partial Regex ChannelRegex();

        // A container name or name prefix, as Docker allows it (policy::valid_container_prefix).
        // \z, not $: $ also matches before a final line feed, which would take "web\n" as a container name.
        [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}\z")]
        private static partial Regex ContainerPrefixRegex();

        // A call of a denied function (schema::denied_vrl): its name, then `(`, with an optional `!` and any spaces, line
        // breaks or comments between (VRL's lexer skips them). A field or a string of the same name (`.log`, "log") is not a
        // call; a string or regex literal that has the name followed by `(` is refused, as the helper refuses it.
        internal const string VrlGap =@"(?:\s|#[^\n]*(?:\n|$))*";

        private static readonly Regex DeniedVrlRegex =
            new($@"\b({string.Join("|", DeniedVrlFunctions)})\b{VrlGap}!?{VrlGap}\(", RegexOptions.CultureInvariant);


        /// <summary>A reference to a secret of the store backend, as an http sink's auth holds it.</summary>
        public static string SecretReference(string key) => $"SECRET[{SecretBackend}.{key}]";

        public static bool IsValidSecretKey(string key) => key is not null && SecretKeyRegex().IsMatch(key);

        /// <summary>What can stand in Vector's secrets file and be put into the configuration as text.</summary>
        public static bool IsValidSecretValue(string value) =>
            value is { Length: >= 1 and <= 1024 } && value.All(c => c >= 0x20 && c < 0x7f && c != '"' && c != '\\') &&
            !value.Contains("SECRET[", StringComparison.Ordinal);

        public static bool IsValidFileName(string name) =>
            name is not null && name.EndsWith(".json", StringComparison.Ordinal) && FileStemRegex().IsMatch(name[..^".json".Length]);


        /// <summary>The whole configuration: file names, secrets, then every file's spec. Null when the helper takes it.</summary>
        public static string Check(HostConfiguration configuration, HostPlatform platform = HostPlatform.Linux)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);

            foreach (var file in configuration.Files)
            {
                if (!IsValidFileName(file.Name))
                    return $"file name '{file.Name}' is not <letters, digits, - or _>.json";

                if (file.Name == BaseFile)
                    return $"{BaseFile} is the helper's own file";

                if (!names.Add(file.Name))
                    return $"file '{file.Name}' is given twice";

                if (string.IsNullOrEmpty(file.Version))
                    return $"file '{file.Name}' has no version";

                if (CheckSpec(file.Spec, platform) is { } problem)
                    return $"{file.Name}: {problem}";
            }

            foreach (var (key, value) in configuration.Secrets)
            {
                if (!IsValidSecretKey(key))
                    return $"secret key '{key}' is not 1-128 of letters, digits, '_', '-' or '.'";

                // The value itself is never named.
                if (!IsValidSecretValue(value))
                    return $"secret '{key}': the value must be 1-1024 printable ASCII characters without '\"', '\\' or SECRET[";
            }

            // host_config::check: component ids, at most MaxKnownSources, none given twice.
            if (configuration.KnownSources.Count > MaxKnownSources)
                return $"more than {MaxKnownSources} known sources";

            var known = new HashSet<string>(StringComparer.Ordinal);

            foreach (var id in configuration.KnownSources)
            {
                if (id is null || !IdRegex().IsMatch(id))
                    return $"known source '{id}' is not a component id";

                if (!known.Add(id))
                    return $"known source '{id}' is given twice";
            }

            if (Encoding.UTF8.GetByteCount(configuration.ToJson(knownSources: true)) > MaxConfigurationBytes)
                return $"the configuration is larger than {MaxConfigurationBytes} bytes";

            return null;
        }

        /// <summary>One file's spec (<c>schema::FileSpec::check</c> without the host's policy) for an agent of the platform. Null when it passes.</summary>
        public static string CheckSpec(JsonObject spec, HostPlatform platform = HostPlatform.Linux)
        {
            if (spec is null)
                return "not a JSON object";

            if (Unknown(spec, "sources", "transforms", "sinks") is { } unknown)
                return $"unknown field '{unknown}'";

            var sources = Table(spec, "sources", out var problem);
            if (problem is not null)
                return problem;

            var transforms = Table(spec, "transforms", out problem);
            if (problem is not null)
                return problem;

            var sinks = Table(spec, "sinks", out problem);
            if (problem is not null)
                return problem;

            var count = sources.Count + transforms.Count + sinks.Count;

            if (count == 0 || count > MaxComponents)
                return $"{count} components (1 to {MaxComponents})";

            var ids = new HashSet<string>(StringComparer.Ordinal);

            foreach (var id in sources.Select(p => p.Key).Concat(transforms.Select(p => p.Key)).Concat(sinks.Select(p => p.Key)))
            {
                if (CheckId("component id", id) is { } bad)
                    return bad;

                if (!ids.Add(id))
                    return $"component id '{id}' is given twice";
            }

            foreach (var (id, node) in sources)
                if ((platform == HostPlatform.Windows ? CheckWindowsSource($"source '{id}'", node as JsonObject) : CheckSource($"source '{id}'", node as JsonObject, id)) is { } bad)
                    return bad;

            foreach (var (id, node) in transforms)
                if (CheckTransform($"transform '{id}'", node as JsonObject) is { } bad)
                    return bad;

            foreach (var (id, node) in sinks)
                if (CheckSink($"sink '{id}'", node as JsonObject) is { } bad)
                    return bad;

            return null;
        }

        /// <summary>
        /// The extensions a <c>file</c> source marked <c>logFilesOnly</c> (a module's folder, #2118) reads: the agents'
        /// built-in list (<c>schema::LOG_FILE_EXTENSIONS</c>), which the server cannot widen.
        /// </summary>
        public static readonly IReadOnlyList<string> LogFileExtensions = [".log", ".csv"];

        /// <summary>
        /// A pattern or mask of a <c>logFilesOnly</c> source as the agents check it (<c>schema::check_log_file_pattern</c>):
        /// its file name (after the last separator, either one) ends with one of <see cref="LogFileExtensions"/> in any case,
        /// has something before it, and holds no <c>[</c>, <c>]</c>, <c>{</c> or <c>}</c>; null when it does.
        /// </summary>
        public static string CheckLogFileMask(string pattern)
        {
            var name = pattern[(pattern.LastIndexOfAny(['/', '\\']) + 1)..];

            if (name.IndexOfAny(['[', ']', '{', '}']) >= 0 ||
                !LogFileExtensions.Any(e => name.Length > e.Length && name.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
                return $"only files ending with {string.Join(" or ", LogFileExtensions)} are read from a module's folder (no '[' or '{{' in the file name)";

            return null;
        }

        /// <summary>VRL as the helper takes it: printable text and line breaks, no <c>SECRET[</c>, no denied function.</summary>
        public static string CheckVrl(string what, string text)
        {
            if (string.IsNullOrWhiteSpace(text) || Encoding.UTF8.GetByteCount(text) > MaxVrlBytes)
                return $"{what}: empty or longer than {MaxVrlBytes} bytes";

            if (text.Any(c => char.IsControl(c) && c is not '\n' and not '\t' and not '\r'))
                return $"{what}: control characters";

            if (text.Contains("SECRET[", StringComparison.Ordinal))
                return $"{what}: SECRET[ is allowed in auth only";

            if (DeniedVrlRegex.Match(text) is { Success: true } found)
                return $"{what}: the VRL function {found.Groups[1].Value} is not allowed";

            return null;
        }


        private static string CheckSource(string what, JsonObject source, string id)
        {
            if (source is null)
                return $"{what}: not an object";

            switch (Text(source, "type"))
            {
                case "file":
                    if (Unknown(source, "type", "include", "exclude", "maxLineBytes", "retentionSecs", "deleteOutsideRoot", "globMinimumCooldownMs", "logFilesOnly", "host", "startPattern") is { } unknown)
                        return $"{what}: unknown field '{unknown}'";

                    var include = Strings(source, "include");
                    var exclude = Strings(source, "exclude") ?? [];

                    if (include is not { Count: >= 1 and <= 64 } || exclude.Count > 64)
                        return $"{what}: 1 to 64 include and 0 to 64 exclude patterns";

                    foreach (var pattern in include.Concat(exclude))
                        if (CheckPattern($"{what}: pattern", pattern) is { } bad)
                            return bad;

                    if (LogFilesOnlyProblem(what, source, include) is { } notLogFiles)
                        return notLogFiles;

                    if (HostProblem(what, source) is { } badHost)
                        return badHost;

                    if (Number(source, "maxLineBytes") is not (>= 1 and <= 1L << 30))
                        return $"{what}: maxLineBytes 1 to 1 GiB";

                    if (Number(source, "retentionSecs") is not { } retention || retention < MinRetentionSecs)
                        return $"{what}: retentionSecs below one day ({MinRetentionSecs} s)";

                    if (NotBoolean(source, "deleteOutsideRoot"))
                        return $"{what}: deleteOutsideRoot is not a boolean";

                    if (StartPatternProblem(what, source) is { } badStart)
                        return badStart;

                    return null;

                case "journald":
                    if (Unknown(source, "type", "includeUnits", "excludeUnits", "wholeJournal") is { } unknownJournald)
                        return $"{what}: unknown field '{unknownJournald}'";

                    if (NotBoolean(source, "wholeJournal"))
                        return $"{what}: wholeJournal is not a boolean";

                    var units = Strings(source, "includeUnits");

                    if (source["wholeJournal"] is { } whole && whole.GetValue<bool>())
                        return units is { Count: > 0 } || source["excludeUnits"] is not null ? $"{what}: wholeJournal names no units" : null;

                    if (units is not { Count: > 0 })
                        return $"{what}: includeUnits is empty (the whole journal is wholeJournal)";

                    foreach (var unit in units.Concat(Strings(source, "excludeUnits") ?? []))
                        if (unit is null || !UnitRegex().IsMatch(unit))
                            return $"{what}: '{unit}' is not a unit name";

                    return null;

                case "docker_logs":
                    if (Unknown(source, "type", "includeContainers", "excludeContainers", "includeImages", "includeLabels", "startPattern", "module", "leaveOut") is { } unknownDocker)
                        return $"{what}: unknown field '{unknownDocker}'";

                    var containers = Strings(source, "includeContainers");

                    if (containers is not { Count: > 0 })
                        return $"{what}: includeContainers is empty (every container is not shipped; the host's policy says which may be)";

                    foreach (var filter in containers)
                        if (CheckContainer(filter) is { } badContainer)
                            return $"{what}: {badContainer}";

                    foreach (var key in new[] { "includeContainers", "excludeContainers", "includeImages", "includeLabels" })
                        foreach (var filter in Strings(source, key) ?? [])
                            if (Plain($"{what}: filter", filter, 256) is { } bad)
                                return bad;

                    if (StartPatternProblem(what, source) is { } badDockerStart)
                        return badDockerStart;

                    return ModuleContainersProblem(what, source, containers, id);

                default:
                    return $"{what}: unknown source type";
            }
        }

        /// <summary>
        /// The most names a module container source lists in <c>module</c>, or a container source leaves out for the product's
        /// module sources in <c>leaveOut</c> (#2118, Linux agent 0.18.18, <c>schema::MAX_LISTED_CONTAINERS</c>).
        /// </summary>
        public const int MaxListedContainers = 256;

        /// <summary>
        /// The one form of <c>module.containers[].enteredAt</c> (#2118, Linux agent 0.18.18): UTC with seven fraction digits, so
        /// two texts compare as the times do (<c>schema::entered_at_pattern</c>).
        /// </summary>
        public const string EnteredAtFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";

        [GeneratedRegex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{7}Z\z")]
        private static partial Regex EnteredAtRegex();

        [GeneratedRegex(@"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\z")]
        private static partial Regex ProductIdRegex();

        // What a docker_logs source carries for the Linux agent's claims (#2118, 0.18.18; schema::check_docker_extras): module
        // (the product's id, and per name whether it is a prefix and when the product listed it; the same names as
        // includeContainers, each once) and leaveOut (per module source of the product, the names this source leaves out
        // while that source is applied on the host).
        // A field sent as null is refused where the helper's serde refuses it (a list or a boolean; review of 5f0d60b4f, point 8).
        private static string ModuleContainersProblem(string what, JsonObject source, IReadOnlyList<string> include, string id)
        {
            if (source["module"] is { } moduleNode)
            {
                if (moduleNode is not JsonObject module || Unknown(module, "product", "containers") is not null)
                    return $"{what}: module is not {{product, containers}}";

                if (Text(module, "product") is not { } product || !ProductIdRegex().IsMatch(product))
                    return $"{what}: module.product is not a product id (lower-case 8-4-4-4-12 hex digits)";

                if (module["containers"] is not JsonArray listed || listed.Count is 0 or > MaxListedContainers)
                    return $"{what}: module.containers: 1 to {MaxListedContainers} names";

                var names = new HashSet<string>(StringComparer.Ordinal);

                foreach (var item in listed)
                {
                    if (item is not JsonObject entry || Unknown(entry, "name", "prefix", "enteredAt") is not null || NotBoolean(entry, "prefix") || SentNull(entry, "prefix"))
                        return $"{what}: module.containers: an entry is not {{name, prefix, enteredAt}}";

                    if (CheckContainerName(Text(entry, "name")) is { } badName)
                        return $"{what}: module.containers: {badName}";

                    if (Text(entry, "enteredAt") is not { } entered || !EnteredAtRegex().IsMatch(entered))
                        return $"{what}: module.containers: enteredAt of '{Text(entry, "name")}' is not {EnteredAtFormat}";

                    if (!names.Add(Text(entry, "name")))
                        return $"{what}: module.containers: '{Text(entry, "name")}' is given twice";
                }

                if (!names.SetEquals(include))
                    return $"{what}: module.containers do not name what includeContainers names";
            }

            if (source["leaveOut"] is null)
                return SentNull(source, "leaveOut") ? $"{what}: leaveOut is null" : null;

            if (source["leaveOut"] is not JsonArray leaveOut || leaveOut.Count > MaxListedContainers)
                return $"{what}: leaveOut: at most {MaxListedContainers} names";

            var count = 0;

            foreach (var item in leaveOut)
            {
                if (item is not JsonObject entry || Unknown(entry, "source", "containers") is not null)
                    return $"{what}: leaveOut: an entry is not {{source, containers}}";

                if (CheckId($"{what}: leaveOut.source", Text(entry, "source")) is { } badId)
                    return badId;

                if (entry["containers"] is not JsonArray containers || containers.Count == 0 || Text(entry, "source") == id)
                    return $"{what}: leaveOut names another source and at least one container";

                foreach (var container in containers)
                {
                    if (container is not JsonObject named || Unknown(named, "name", "prefix") is not null || NotBoolean(named, "prefix") || SentNull(named, "prefix"))
                        return $"{what}: leaveOut: a container is not {{name, prefix}}";

                    if (CheckContainerName(Text(named, "name")) is { } badName)
                        return $"{what}: leaveOut: {badName}";

                    if (++count > MaxListedContainers)
                        return $"{what}: leaveOut: at most {MaxListedContainers} names";
                }
            }

            return null;
        }

        // A container name as the helper takes one in module and leaveOut (schema::check_container_name).
        private static string CheckContainerName(string name) =>
            name is not null && ContainerPrefixRegex().IsMatch(name) ? null : $"'{name}' is not a container name";

        // logFilesOnly (#2118): a boolean; when true, every include names log files only.
        private static string LogFilesOnlyProblem(string what, JsonObject source, IReadOnlyList<string> include)
        {
            if (NotBoolean(source, "logFilesOnly"))
                return $"{what}: logFilesOnly is not a boolean";

            if (source["logFilesOnly"]?.GetValueKind() == System.Text.Json.JsonValueKind.True)
                foreach (var pattern in include)
                    if (CheckLogFileMask(pattern) is { } problem)
                        return $"{what}: include '{pattern}': {problem}";

            return null;
        }

        // host (#2118, part 4): the host that reported a module's folder, the only one that reads the source
        // (host_config::for_host); the agents' shape (host_config::valid_host_name).
        private static string HostProblem(string what, JsonObject source)
        {
            if (!source.ContainsKey("host"))
                return null;

            return source["host"]?.GetValueKind() == System.Text.Json.JsonValueKind.String && ProductLogsValidator.IsHostName((string)source["host"])
                ? null
                : $"{what}: host is not 1 to 253 of letters, digits, '.', '_' or '-' starting with a letter or digit";
        }

        /// <summary>
        /// The longest start pattern of a <c>file</c> source (#2118, part 3), in characters: a parsing's own limit
        /// (<see cref="ProductLogsValidator.MaxPatternLength"/>), as the agents take it (<c>schema::MAX_START_PATTERN_CHARS</c>).
        /// </summary>
        public const int MaxStartPatternLength = ProductLogsValidator.MaxPatternLength;

        // startPattern (#2118, part 3): absent, or text of 1 to MaxStartPatternLength characters without control characters
        // or SECRET[ (schema::check_start_pattern). Whether it is a regex is the agent's check (the regex crate Vector
        // compiles it with); a pattern it refuses refuses its file alone, and the page shows the refusal.
        private static string StartPatternProblem(string what, JsonObject source)
        {
            if (source["startPattern"] is null)
                return null;

            if (Text(source, "startPattern") is not { } pattern)
                return $"{what}: startPattern is not text";

            if (pattern.Length is 0 or > MaxStartPatternLength)
                return $"{what}: startPattern: empty or longer than {MaxStartPatternLength} characters";

            if (pattern.Any(char.IsControl))
                return $"{what}: startPattern: control characters";

            if (pattern.Contains("SECRET[", StringComparison.Ordinal))
                return $"{what}: startPattern: SECRET[ is allowed in auth only";

            return null;
        }

        // A Windows agent's sources: files under a root it resolves, and Event Log channels.
        private static string CheckWindowsSource(string what, JsonObject source)
        {
            if (source is null)
                return $"{what}: not an object";

            switch (Text(source, "type"))
            {
                case "file":
                    if (Unknown(source, "type", "root", "include", "exclude", "maxLineBytes", "retentionSecs", "deleteOutsideRoot", "globMinimumCooldownMs", "logFilesOnly", "host", "startPattern") is { } unknown)
                        return $"{what}: unknown field '{unknown}'";

                    var root = Text(source, "root");

                    if (root != HostConfigurationComposer.ConventionRootReference)
                    {
                        if (Plain($"{what}: root", root, WindowsPaths.MaxPathLength) is { } badRoot)
                            return badRoot;

                        if (WindowsPaths.CheckFolder(root) is { } badFolder)
                            return $"{what}: root '{root}': {badFolder}";
                    }

                    var include = Strings(source, "include");
                    var exclude = Strings(source, "exclude") ?? [];

                    if (include is not { Count: >= 1 and <= 64 } || exclude.Count > 64)
                        return $"{what}: 1 to 64 include and 0 to 64 exclude patterns";

                    foreach (var pattern in include.Concat(exclude))
                    {
                        if (Plain($"{what}: pattern", pattern, 256) is { } bad)
                            return bad;

                        if (WindowsPaths.CheckMask(pattern) is { } badMask)
                            return $"{what}: pattern '{pattern}': {badMask}";
                    }

                    if (LogFilesOnlyProblem(what, source, include) is { } notLogFiles)
                        return notLogFiles;

                    if (HostProblem(what, source) is { } badHost)
                        return badHost;

                    if (Number(source, "maxLineBytes") is not (>= 1 and <= 1L << 30))
                        return $"{what}: maxLineBytes 1 to 1 GiB";

                    if (Number(source, "retentionSecs") is not { } retention || retention < MinRetentionSecs)
                        return $"{what}: retentionSecs below one day ({MinRetentionSecs} s)";

                    if (NotBoolean(source, "deleteOutsideRoot"))
                        return $"{what}: deleteOutsideRoot is not a boolean";

                    if (StartPatternProblem(what, source) is { } badStart)
                        return badStart;

                    return null;

                case "windows_event_log":
                    if (Unknown(source, "type", "channels", "eventQuery", "systemLog") is { } unknownEvents)
                        return $"{what}: unknown field '{unknownEvents}'";

                    if (NotBoolean(source, "systemLog"))
                        return $"{what}: systemLog is not a boolean";

                    var channels = Strings(source, "channels");

                    if (channels is not { Count: >= 1 and <= MaxEventLogChannels })
                        return $"{what}: 1 to {MaxEventLogChannels} channels";

                    foreach (var channel in channels)
                        if (CheckChannel(channel) is { } badChannel)
                            return $"{what}: {badChannel}";

                    if (channels.Distinct(StringComparer.OrdinalIgnoreCase).Count() != channels.Count)
                        return $"{what}: a channel is listed twice";

                    if (source["eventQuery"] is not null && CheckEventQuery(Text(source, "eventQuery") ?? string.Empty) is { } badQuery)
                        return $"{what}: {badQuery}";

                    return null;

                default:
                    return $"{what}: unknown source type for a Windows agent";
            }
        }

        /// <summary>A Windows Event Log channel as a Windows agent takes it: a channel name, not a pattern. Null when it passes.</summary>
        public static string CheckChannel(string channel)
        {
            if (channel is null || channel.Length > MaxChannelLength || !ChannelRegex().IsMatch(channel))
                return $"channel '{channel}' is not a channel name (1 to {MaxChannelLength} letters, digits, spaces, '.', '_', '-' or '/'; no wildcard)";

            if (channel.Contains("SECRET[", StringComparison.Ordinal))
                return $"channel '{channel}': SECRET[ is allowed in auth only";

            return null;
        }

        /// <summary>
        /// The event filter of a Windows Event Log source: plain XPath over the source's own channels. An XML query
        /// (<c>&lt;QueryList&gt;</c>) is refused: it names its own channels, so it would read channels the source does not
        /// list (and the agent's policy does not see). As Vector checks it too: at most 4096 characters, balanced brackets
        /// and parentheses, none of the patterns it refuses. Null when it passes.
        /// </summary>
        public static string CheckEventQuery(string query)
        {
            if (string.IsNullOrWhiteSpace(query) || query.Length > MaxEventQueryLength)
                return $"the event query is empty or longer than {MaxEventQueryLength} characters";

            if (query.TrimStart().StartsWith('<'))
                return "the event query is plain XPath (*[System[Level<=3]]); an XML query names channels of its own";

            if (query.Any(char.IsControl))
                return "the event query has control characters";

            if (query.Contains("SECRET[", StringComparison.Ordinal))
                return "the event query: SECRET[ is allowed in auth only";

            var (brackets, parentheses) = (0, 0);

            foreach (var c in query)
            {
                brackets += c == '[' ? 1 : c == ']' ? -1 : 0;
                parentheses += c == '(' ? 1 : c == ')' ? -1 : 0;

                if (brackets < 0 || parentheses < 0)
                    break;
            }

            if (brackets != 0 || parentheses != 0)
                return "the event query has unbalanced brackets or parentheses";

            if (UnsafeQueryPatterns.FirstOrDefault(p => query.Contains(p, StringComparison.OrdinalIgnoreCase)) is { } unsafePattern)
                return $"the event query has '{unsafePattern}', which Vector refuses";

            return null;
        }

        private static string CheckTransform(string what, JsonObject transform)
        {
            if (transform is null)
                return $"{what}: not an object";

            switch (Text(transform, "type"))
            {
                case "remap":
                    if (Unknown(transform, "type", "inputs", "source", "dropOnAbort", "dropOnError", "rerouteDropped") is { } unknown)
                        return $"{what}: unknown field '{unknown}'";

                    if (new[] { "dropOnAbort", "dropOnError", "rerouteDropped" }.FirstOrDefault(f => NotBoolean(transform, f)) is { } flag)
                        return $"{what}: {flag} is not a boolean";

                    return CheckInputs(what, transform) ?? CheckVrl($"{what}: source", Text(transform, "source"));

                case "route":
                    if (Unknown(transform, "type", "inputs", "route", "rerouteUnmatched") is { } unknownRoute)
                        return $"{what}: unknown field '{unknownRoute}'";

                    if (CheckInputs(what, transform) is { } badInputs)
                        return badInputs;

                    if (NotBoolean(transform, "rerouteUnmatched"))
                        return $"{what}: rerouteUnmatched is not a boolean";

                    if (transform["route"] is not JsonObject { Count: > 0 } routes)
                        return $"{what}: no routes";

                    foreach (var (name, condition) in routes)
                    {
                        if (CheckId($"{what}: route", name) is { } badName)
                            return badName;

                        if (CheckVrl($"{what}: route {name}", condition?.GetValueKind() == System.Text.Json.JsonValueKind.String ? (string)condition : null) is { } badCondition)
                            return badCondition;
                    }

                    return null;

                case "filter":
                    if (Unknown(transform, "type", "inputs", "condition") is { } unknownFilter)
                        return $"{what}: unknown field '{unknownFilter}'";

                    return CheckInputs(what, transform) ?? CheckVrl($"{what}: condition", Text(transform, "condition"));

                default:
                    return $"{what}: unknown transform type";
            }
        }

        private static string CheckSink(string what, JsonObject sink)
        {
            if (sink is null || Text(sink, "type") != "http")
                return $"{what}: only http is allowed";

            if (Unknown(sink, "type", "inputs", "uri", "auth", "headers", "compression", "buffer") is { } unknown)
                return $"{what}: unknown field '{unknown}'";

            if (CheckInputs(what, sink) is { } badInputs)
                return badInputs;

            var uri = Text(sink, "uri");

            if (Plain($"{what}: uri", uri, 2048) is { } badUri)
                return badUri;

            var match = UriRegex().Match(uri);

            // A uri with '@' is not quoted: it may hold a login.
            var shown = uri.Contains('@') ? "with '@'" : $"'{uri}'";

            if (!match.Success || match.Groups["scheme"].Value != "https")
                return $"{what}: uri {shown} is not https://<host>[:port][/path]";

            if (match.Groups["port"].Success && (!ushort.TryParse(match.Groups["port"].Value, out var port) || port == 0))
                return $"{what}: uri {shown}: bad port";

            if (sink["auth"] is not JsonObject auth)
                return $"{what}: no auth";

            string[] references;

            switch (Text(auth, "strategy"))
            {
                case "basic":
                    if (Unknown(auth, "strategy", "user", "password") is { } unknownBasic)
                        return $"{what}: auth: unknown field '{unknownBasic}'";
                    references = [Text(auth, "user"), Text(auth, "password")];
                    break;

                case "bearer":
                    if (Unknown(auth, "strategy", "token") is { } unknownBearer)
                        return $"{what}: auth: unknown field '{unknownBearer}'";
                    references = [Text(auth, "token")];
                    break;

                default:
                    return $"{what}: unknown auth strategy";
            }

            if (references.Any(r => r is null || !SecretReferenceRegex().IsMatch(r)))
                return $"{what}: auth values must be exactly SECRET[store.<key>]";

            if (sink["headers"] is { } headersNode)
            {
                if (headersNode is not JsonObject headers || headers.Count > 32)
                    return $"{what}: more than 32 headers";

                foreach (var (name, value) in headers)
                {
                    if (!HeaderNameRegex().IsMatch(name) || DeniedHeaders.Contains(name.ToLowerInvariant()))
                        return $"{what}: header '{name}' is not allowed";

                    if (Plain($"{what}: header {name}", value?.GetValueKind() == System.Text.Json.JsonValueKind.String ? (string)value : null, 1024) is { } badHeader)
                        return badHeader;
                }
            }

            if (sink["compression"] is not null && Text(sink, "compression") is not ("none" or "gzip" or "zstd"))
                return $"{what}: compression none, gzip or zstd";

            if (sink["buffer"] is not null && Text(sink, "buffer") is not ("memory" or "disk"))
                return $"{what}: buffer memory or disk";

            return null;
        }

        private static string CheckInputs(string what, JsonObject component)
        {
            var inputs = Strings(component, "inputs");

            if (inputs is not { Count: >= 1 and <= MaxComponents })
                return $"{what}: no inputs or too many";

            foreach (var input in inputs)
            {
                if (input is null)
                    return $"{what}: an input is not text";

                var dot = input.IndexOf('.');

                if (CheckId($"{what}: input", dot < 0 ? input : input[..dot]) is { } badId)
                    return badId;

                if (dot >= 0 && CheckId($"{what}: input output", input[(dot + 1)..]) is { } badOutput)
                    return badOutput;
            }

            return null;
        }

        private static string CheckId(string what, string id)
        {
            if (id is null || !IdRegex().IsMatch(id))
                return $"{what} '{id}' is not 1-64 of lower-case letters, digits, '_' and '-'";

            if (id.StartsWith("hsm_", StringComparison.Ordinal) || id.StartsWith("hsm-", StringComparison.Ordinal))
                return $"{what} '{id}': hsm_ names are the helper's own";

            return null;
        }

        /// <summary>
        /// A <c>docker_logs</c> include filter as every host policy checks it (<c>policy::check_container</c> without the
        /// policy's own prefixes): a container name, with a character a container id (hex) cannot have. Null when it passes.
        /// </summary>
        public static string CheckContainer(string filter)
        {
            if (filter is null || !ContainerPrefixRegex().IsMatch(filter))
                return $"container filter '{filter}' is not a container name";

            if (filter.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
                return $"container filter '{filter}' could also match container ids";

            return null;
        }

        /// <summary>
        /// A path part the helper refuses in a pattern (<c>schema::check_pattern</c>): empty, <c>.</c>, <c>..</c>, or starting
        /// with <c>.</c> and having a wildcard (the glob Vector uses would match it against <c>.</c> and <c>..</c>).
        /// </summary>
        public static bool IsRefusedPatternPart(string part) =>
            part is "" or "." or ".." || part.StartsWith('.') && part.IndexOfAny(['*', '?', '[', '{']) >= 0;

        // An absolute pattern with no '.', '..' or empty part (is_plain_absolute), not ending with '/', and no part starting
        // with '.' that has a wildcard.
        private static string CheckPattern(string what, string pattern)
        {
            if (Plain(what, pattern, 4096) is { } bad)
                return bad;

            var plainAbsolute = pattern.StartsWith('/') && !pattern.EndsWith('/') && pattern[1..].Split('/').All(part => part is not ("." or ".." or ""));

            if (!plainAbsolute)
                return $"{what} '{pattern}' is not an absolute pattern without '.' or '..'";

            if (pattern.Split('/').Any(part => part.StartsWith('.') && part.IndexOfAny(['*', '?', '[', '{']) >= 0))
                return $"{what} '{pattern}': a part starting with '.' may not have a wildcard (it would match '..')";

            return null;
        }

        /// <summary>
        /// What <see cref="Plain"/> refuses in a folder or a mask besides its length and <c>SECRET[</c> (which the validator
        /// reports itself): a character outside printable ASCII, or <c>{{</c>. Null when there is none. The validator refuses
        /// the same when a source is saved, so a saved folder is never skipped for its text.
        /// </summary>
        public static string CheckPlainName(string text) =>
            text is null ? null :
            text.Any(c => c < 0x20 || c >= 0x7f) ? "non-ASCII folder and file names are not supported yet (printable ASCII only)" :
            text.Contains("{{", StringComparison.Ordinal) ? "no '{{' (the configuration reads it as a template)" :
            null;

        // A one-line text: printable ASCII, no SECRET[, no template.
        private static string Plain(string what, string text, int limit)
        {
            if (string.IsNullOrEmpty(text) || text.Length > limit)
                return $"{what}: empty or longer than {limit} bytes";

            if (text.Any(c => c < 0x20 || c >= 0x7f))
                return $"{what}: not printable ASCII";

            if (text.Contains("SECRET[", StringComparison.Ordinal))
                return $"{what}: SECRET[ is allowed in auth only";

            if (text.Contains("{{", StringComparison.Ordinal))
                return $"{what}: no templates";

            return null;
        }

        // Present and not true or false.
        private static bool NotBoolean(JsonObject node, string name) =>
            node[name] is { } value && value.GetValueKind() is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False);

        private static bool SentNull(JsonObject node, string name) => node.TryGetPropertyValue(name, out var value) && value is null;

        private static string Unknown(JsonObject node, params string[] known) => node.Select(p => p.Key).FirstOrDefault(k => !known.Contains(k));

        private static IReadOnlyList<KeyValuePair<string, JsonNode>> Table(JsonObject spec, string name, out string problem)
        {
            problem = null;

            if (spec[name] is null)
                return [];

            if (spec[name] is not JsonObject table)
            {
                problem = $"'{name}' is not an object";
                return [];
            }

            return [.. table];
        }

        private static string Text(JsonObject node, string name) =>
            node[name] is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String ? (string)value : null;

        private static long? Number(JsonObject node, string name) =>
            node[name] is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.Number &&
            long.TryParse(value.ToJsonString(), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var number)
                ? number
                : null;

        private static IReadOnlyList<string> Strings(JsonObject node, string name) =>
            node[name] is JsonArray array
                ? [.. array.Select(item => item is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String ? (string)value : null)]
                : null;
    }
}
