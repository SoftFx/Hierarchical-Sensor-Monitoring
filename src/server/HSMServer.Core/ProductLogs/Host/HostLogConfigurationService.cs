using HSMCommon.Model;
using HSMServer.Core.Cache;
using HSMServer.Core.LogStore;
using HSMServer.Core.Model;
using NLog;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace HSMServer.Core.ProductLogs.Host
{
    public enum HostConfigurationAnswerStatus : byte
    {
        Ok = 0,

        // No valid access key.
        Unauthorized = 1,

        // The key may not receive logs: blocked, expired, or without canSendLogs.
        Forbidden = 2,

        // Nothing to send: the store is off or nobody set up the collection of the product's logs.
        NotFound = 3,

        // The configuration is refused now (a row or login cannot be read); the agent keeps the one it has.
        Unavailable = 4,
    }


    /// <summary>What the agent's request for its host configuration gets.</summary>
    /// <summary>The answer to an agent's fetch; <see cref="KnownSources"/>: the body has <c>knownSources</c> (#2102).</summary>
    public sealed record HostConfigurationAnswer(HostConfigurationAnswerStatus Status, HostConfiguration Configuration, string Message, bool KnownSources = false);


    public enum ProductKeyCheckStatus : byte
    {
        Ok = 0,

        // No valid product access key: not a key, unknown, the master key, or its product is gone.
        Unauthorized = 1,

        // A known key that is blocked or expired.
        Forbidden = 2,
    }

    /// <summary>
    /// The check of a key an agent was given for another product on its host (#2118 part 6a): the product it belongs to
    /// and whether it may receive the log configuration. <see cref="Product"/> only for <see cref="ProductKeyCheckStatus.Ok"/>.
    /// </summary>
    public sealed record ProductKeyCheck(ProductKeyCheckStatus Status, string Product, bool CanSendLogs, string Message);


    /// <summary>
    /// The last time a key fetched the host configuration of a platform (the version sent). One key may serve a Linux and
    /// a Windows agent, and be the own key of one host and another product's key on a second (#2118 part 6b), so a
    /// delivery is kept per key, platform and <see cref="Variant"/>. In memory: gone after a restart.
    /// </summary>
    public sealed record HostConfigurationDelivery(Guid KeyId, string KeyName, Guid ProductId, HostPlatform Platform, string Version, DateTime At, string From,
        HostConfigurationVariant Variant = HostConfigurationVariant.Own, string AgentVersion = null);


    /// <summary>
    /// What an agent reports through its sensors (<c>Product logs/Configuration</c>, <c>Product logs/Sources/&lt;id&gt;</c>).
    /// <see cref="Platform"/>: the platform whose configuration has the version reported (the one composed now, else the
    /// one last delivered with that version); null when no platform's has it. <see cref="Local"/>: the host's line about
    /// its <c>local</c> Vector folder (#2118 part 8), the comment of <c>Configuration</c>; null when the agent sends none.
    /// <see cref="Name"/>: the host's name (<see cref="Host"/> is the agent's path); null when the agent does not say it.
    /// </summary>
    public sealed record HostReportedState(string Host, string Version, bool Applied, string Problem, string Text, SensorStatus Status, DateTime At,
        IReadOnlyList<HostReportedSource> Sources, HostPlatform? Platform = null, HostLocalConfig Local = null, string Name = null)
    {
        /// <summary>How a person knows the host (#2118): its name, else the agent's path when the name is not known.</summary>
        public string Label => Name ?? Host;
    }

    /// <summary>
    /// The <c>local</c> folder beside the one HSM writes on a host (#2118 part 8): a Vector configuration made by hand on
    /// the host, which HSM does not manage. <see cref="Text"/>: the agent's line, shown as it is; <see cref="Valid"/>:
    /// whether it validates with HSM's configuration (while it does not, the host keeps its last good configuration and
    /// HSM's changes wait).
    /// </summary>
    public sealed record HostLocalConfig(string Text, bool Valid)
    {
        // The agents' line (status.rs, LocalStatus::line): "<Prefix> N files, valid. ..." or "<Prefix> N files, invalid: ...".
        public const string Prefix = "Local Vector config on this host:";

        /// <summary>The line of a <c>Configuration</c> comment; null for any other comment (or none).</summary>
        public static HostLocalConfig Parse(string comment) =>
            comment is not null && comment.StartsWith(Prefix, StringComparison.Ordinal)
                ? new HostLocalConfig(comment, !comment.Contains(", invalid: ", StringComparison.Ordinal))
                : null;
    }

    /// <summary>
    /// What an agent says of a source. <see cref="IsCurrent"/>: the agent runs the configuration composed now, and said so
    /// before it posted this; otherwise an "ok" is of what an older configuration named under the same id.
    /// </summary>
    public sealed record HostReportedSource(string ComponentId, string SourceId, string State, string Detail, DateTime At, bool IsCurrent = true);


    /// <summary>The host configuration of a product for each platform, and what its hosts report about it.</summary>
    public sealed record HostLogStates(Guid ProductId, IReadOnlyDictionary<HostPlatform, HostComposition> Compositions,
        IReadOnlyList<HostConfigurationDelivery> Deliveries, IReadOnlyList<HostReportedState> Hosts)
    {
        /// <summary>Whether the host applied the configuration composed now for its platform, with or without <c>knownSources</c>.</summary>
        public bool IsCurrent(HostReportedState host) =>
            host.Platform is { } platform && Compositions.TryGetValue(platform, out var composition) && composition.IsVersion(host.Version);
    }


    /// <summary>
    /// The host configurations of the products' agents (#2038): composed on demand per product and kept for a short time,
    /// recomposed at once after a rule, type or source change and at the latest after <see cref="MaxAge"/> (which is how a
    /// rotated write login, read from its file, reaches the agents).
    ///
    /// Delivery uses the existing server-to-agent channel: the directive <c>log-configuration:&lt;version&gt;</c> (pushed
    /// over the collector session and sent on every HTTP data answer, like <c>sensor-enable</c> / <c>sensor-disable</c>) tells a directive-aware
    /// agent which version is current; the agent fetches it with its access key from <c>GET /api/agent/log-configuration</c>,
    /// as <c>--update</c> fetches a staged binary from <c>/api/agent/exe</c>. Only a key with <see cref="KeyPermissions.CanSendLogs"/>
    /// gets a version or the configuration; the write logins travel only in that answer. <c>log-configuration:none</c>
    /// tells an agent that it has nothing to ship (no permission, or the product's logs are not in use); no directive at
    /// all (the store is off, or the configuration is refused) leaves the agent with what it has.
    ///
    /// Each platform has its own composition (<see cref="HostPlatform"/>, #2040 part W2): the cache, the directive's version
    /// and the deliveries are kept per product and platform.
    ///
    /// An agent that runs other products of its host beside its own (#2118 part 6b) fetches each one's configuration with
    /// that product's key and <c>?as=additional</c>: the same composition with every name tagged with the product
    /// (<see cref="HostNaming"/>), so the products' files load into one Vector. The cache and the deliveries are kept per
    /// <see cref="HostConfigurationVariant"/> too; the directive names the own answer's version only.
    /// </summary>
    public sealed class HostLogConfigurationService : IDisposable
    {
        public const string Directive = "log-configuration";
        public const string NoConfiguration = "none";

        public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(15);

        // Where the Linux agent posts its state (its product_logs.rs): <host path>/Product logs/Configuration and .../Sources/<id>.
        public const string ReportFolder = "Product logs";
        public const string ReportConfiguration = ReportFolder + "/Configuration";
        public const string ReportSources = ReportFolder + "/Sources/";

        // A source sensor last posted this long before the agent's last sign of life is one the host no longer runs: the
        // agents post every source they run every minute (#2113, #2118).
        public static readonly TimeSpan StaleSourceReport = TimeSpan.FromMinutes(5);

        // In the comment of Configuration when sources have no sensor (sensors.rs, left_out_line).
        private const string LeftOutSources = " log sources have no state sensor ";

        // Where an agent posts what it ships of other products (#2118 parts 6a and 6c), in its own product's tree only.
        public const string ReportOtherProducts = "Other products";

        // Where the Linux agent posts its host's name (#2118, its product_logs.rs): it has no computer name in its path by default.
        public const string ReportHost = "Host";

        // The secret (in the store's secret folder) that keeps the version key across restarts; Caddy loads only logs-* files.
        public const string VersionKeySecret = "host-configuration-version-key";

        public const string CompositionFailed = "The host configuration could not be composed (the server log has the error); the agents keep the one they have.";

        private static readonly Logger _logger = LogManager.GetCurrentClassLogger();

        private readonly ProductLogsService _logs;
        private readonly ITreeValuesCache _cache;
        private readonly LogStoreOptions _store;
        private readonly ILogStoreSecrets _secrets;
        private readonly TimeProvider _time;
        private readonly byte[] _versionKey;

        private readonly ConcurrentDictionary<Slot, (HostComposition Composition, long At)> _compositions = new();
        private readonly ConcurrentDictionary<Slot, object> _composing = new();
        private readonly ConcurrentDictionary<(Guid Key, HostPlatform Platform, HostConfigurationVariant Variant), HostConfigurationDelivery> _deliveries = new();

        // The reason of each product's refusal per platform and variant as last logged: a refusal is logged when it starts
        // and when its reason changes, not on every recomposition. Written under the slot's _composing lock.
        private readonly ConcurrentDictionary<Slot, string> _refusals = new();

        // Bumped by every invalidation, under _invalidation: a composition that started before one is not cached.
        private readonly object _invalidation = new();
        private long _generation;


        /// <param name="versionKey">The key of the version's hash (<see cref="HostConfigurationComposer.Compose"/>), at least
        /// 16 bytes; null: a random key for this process (every version changes once after a restart).</param>
        public HostLogConfigurationService(ProductLogsService logs, ITreeValuesCache cache, LogStoreOptions store, ILogStoreSecrets secrets, TimeProvider time = null,
            byte[] versionKey = null)
        {
            _logs = logs ?? throw new ArgumentNullException(nameof(logs));
            _cache = cache ?? throw new ArgumentNullException(nameof(cache));
            _store = store ?? LogStoreOptions.Off;
            _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
            _time = time ?? TimeProvider.System;
            _versionKey = versionKey is { Length: >= 16 } ? versionKey : RandomNumberGenerator.GetBytes(32);

            _logs.RulesChanged += InvalidateAll;
            _logs.SourcesChanged += Invalidate;
            _cache.ChangeProductEvent += ProductChanged;
            _cache.ChangeAccessKeyEvent += AccessKeyChanged;
        }

        public void Dispose()
        {
            _logs.RulesChanged -= InvalidateAll;
            _logs.SourcesChanged -= Invalidate;
            _cache.ChangeProductEvent -= ProductChanged;
            _cache.ChangeAccessKeyEvent -= AccessKeyChanged;
        }

        /// <summary>
        /// The version key kept in the folder (<see cref="VersionKeySecret"/>, created with a random value when missing), so a
        /// restart does not change every version; null when it cannot be created or read.
        /// </summary>
        public static byte[] ReadOrCreateVersionKey(LogStoreSecretFolder folder)
        {
            ArgumentNullException.ThrowIfNull(folder);

            try
            {
                folder.EnsureGenerated(VersionKeySecret);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.Warn($"Product logs: the version key could not be created in {folder.Folder} ({ex.Message}); the host configuration versions change after a restart.");
            }

            return folder.TryRead(VersionKeySecret, out var value) && Encoding.UTF8.GetBytes(value) is { Length: >= 16 } key ? key : null;
        }


        /// <summary>
        /// The product's host configuration for the platform now (from the short-lived cache), as its own agents take it or,
        /// with <see cref="HostConfigurationVariant.Additional"/>, as an agent of another product runs it beside its own.
        /// Composed once at a time per product, platform and variant; a failure is a refusal (<see cref="CompositionFailed"/>),
        /// cached like any answer, so a data answer never fails because of it.
        /// </summary>
        public HostComposition Get(Guid productId, HostPlatform platform, HostConfigurationVariant variant = HostConfigurationVariant.Own)
        {
            var slot = new Slot(productId, platform, variant);

            if (Fresh(slot) is { } cached)
                return cached;

            lock (_composing.GetOrAdd(slot, _ => new object()))
            {
                // Composed by another caller while this one waited.
                if (Fresh(slot) is { } composed)
                    return composed;

                var now = _time.GetTimestamp();
                var generation = Interlocked.Read(ref _generation);
                HostComposition composition;
                var failed = false;

                try
                {
                    composition = Compose(productId, platform, variant);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, $"Product logs: the {slot.Describe()} of the product {productId} could not be composed.");
                    composition = HostComposition.Refuse(CompositionFailed);
                    failed = true;
                }

                NoteRefusal(slot, composition, failed);

                // A rule, source or product change that came while composing may not be in it: it is not cached.
                lock (_invalidation)
                    if (_generation == generation)
                        _compositions[slot] = (composition, now);

                return composition;
            }
        }

        // A refusal leaves the product's agents with what they have (no directive), so it is logged at Warn: when it starts
        // and when its reason changes. The reasons name rows, classes and password files, never a value. A composition
        // that threw is logged at Error where it is caught.
        private void NoteRefusal(Slot slot, HostComposition composition, bool loggedAlready)
        {
            if (composition.Outcome != HostCompositionOutcome.Refused)
            {
                _refusals.TryRemove(slot, out _);
                return;
            }

            if (_refusals.TryGetValue(slot, out var last) && last == composition.Reason)
                return;

            _refusals[slot] = composition.Reason;

            if (!loggedAlready)
                _logger.Warn($"Product logs: the {slot.Describe()} of the product '{_cache.GetProduct(slot.Product)?.DisplayName}' ({slot.Product}) " +
                             $"is refused, its agents keep the one they have: {composition.Reason}");
        }

        private HostComposition Fresh(Slot slot) =>
            _compositions.TryGetValue(slot, out var cached) && _time.GetElapsedTime(cached.At, _time.GetTimestamp()) < MaxAge ? cached.Composition : null;

        /// <summary>
        /// The argument of the <see cref="Directive"/> for an agent of the platform with this key: the current version of
        /// that platform's configuration, <see cref="NoConfiguration"/>, or null (no directive: the store is off, the key is
        /// unknown, or the configuration is refused now).
        /// </summary>
        public string DirectiveFor(AccessKeyModel key, HostPlatform platform, string agentVersion = null)
        {
            if (!_store.IsOn || key is null || key.IsMaster)
                return null;

            if (!key.IsValid(KeyPermissions.CanSendLogs, out _))
                return NoConfiguration;

            // The composition of the agent's version (#2118, server 3.46.19): with module containers only for one that takes them.
            var composition = Get(key.ProductId, platform).For(platform, agentVersion);

            return composition.Outcome switch
            {
                // The version of the body the agent would be served (#2102): with knownSources only for one that takes it.
                HostCompositionOutcome.Composed => composition.Configuration.VersionFor(HostConfiguration.TakesKnownSources(platform, agentVersion)),
                HostCompositionOutcome.NothingToSend => NoConfiguration,
                _ => null,
            };
        }

        /// <summary>
        /// The request of an agent of the platform for its configuration, authenticated by its access key (the Key header);
        /// with <see cref="HostConfigurationVariant.Additional"/>, the request for the configuration of another product of its
        /// host, authenticated by that product's key (#2118 part 6b).
        /// </summary>
        public HostConfigurationAnswer Serve(string keyHeader, string from, HostPlatform platform, string agentVersion = null,
            HostConfigurationVariant variant = HostConfigurationVariant.Own)
        {
            const string keyRequired = "A valid product access key is required in the 'Key' header.";

            if (!Guid.TryParse(keyHeader, out var keyId))
                return new(HostConfigurationAnswerStatus.Unauthorized, null, keyRequired);

            // A known key that is blocked or expired is a key that may not receive it; an unknown one (InvalidKey) or the master key is no key.
            _cache.TryGetKey(keyId, out var key, out _);

            if (key is null or InvalidAccessKey || key.IsMaster)
                return new(HostConfigurationAnswerStatus.Unauthorized, null, keyRequired);

            if (!key.IsValid(KeyPermissions.CanSendLogs, out var message))
                return new(HostConfigurationAnswerStatus.Forbidden, null, $"The key may not receive the log configuration: {message}");

            if (!_store.IsOn)
                return new(HostConfigurationAnswerStatus.NotFound, null, HostComposition.StoreOff.Reason);

            var composition = Get(key.ProductId, platform, variant).For(platform, agentVersion);

            switch (composition.Outcome)
            {
                case HostCompositionOutcome.Composed:
                    // knownSources (#2102) only for an agent that parses it; the delivery records the version of that body.
                    var knownSources = HostConfiguration.TakesKnownSources(platform, agentVersion);

                    _deliveries[(key.Id, platform, variant)] = new HostConfigurationDelivery(key.Id, key.DisplayName, key.ProductId, platform,
                        composition.Configuration.VersionFor(knownSources), _time.GetUtcNow().UtcDateTime, from, variant, agentVersion);
                    return new(HostConfigurationAnswerStatus.Ok, composition.Configuration, null, knownSources);

                case HostCompositionOutcome.Refused:
                    return new(HostConfigurationAnswerStatus.Unavailable, null, composition.Reason);

                default:
                    return new(HostConfigurationAnswerStatus.NotFound, null, composition.Reason);
            }
        }

        /// <summary>
        /// What a key an agent holds for another product is (#2118 part 6a): its product and whether it has canSendLogs.
        /// Records nothing (no delivery, no last use): the agent checks its keys at start and every hour. A key that is
        /// not one, unknown, the master key or of a product that is gone is Unauthorized; a blocked or expired one is
        /// Forbidden with why, and names no product.
        /// </summary>
        public ProductKeyCheck CheckKey(string keyHeader)
        {
            const string keyRequired = "A valid product access key is required in the 'Key' header.";

            if (!Guid.TryParse(keyHeader, out var keyId))
                return new(ProductKeyCheckStatus.Unauthorized, null, false, keyRequired);

            _cache.TryGetKey(keyId, out var key, out _);

            if (key is null or InvalidAccessKey || key.IsMaster)
                return new(ProductKeyCheckStatus.Unauthorized, null, false, keyRequired);

            if (!key.IsValidState(out var message))
                return new(ProductKeyCheckStatus.Forbidden, null, false, message);

            if (!_cache.TryGetRootProduct(key.ProductId, out var product, out _))
                return new(ProductKeyCheckStatus.Unauthorized, null, false, keyRequired);

            return new(ProductKeyCheckStatus.Ok, product.DisplayName, key.Permissions.HasFlag(KeyPermissions.CanSendLogs), null);
        }

        /// <summary>The product's configuration for each platform, the versions its keys fetched, and what its hosts report.</summary>
        public HostLogStates GetStates(Guid productId)
        {
            var compositions = HostPlatforms.All.ToDictionary(p => p, p => Get(productId, p));
            var deliveries = _deliveries.Values.Where(d => d.ProductId == productId).OrderBy(d => d.KeyId).ThenBy(d => d.Platform).ThenBy(d => d.Variant).ToList();

            var hosts = new List<HostReportedState>();
            var product = _cache.GetProduct(productId);

            if (product is not null)
            {
                // A component id names the same source on every platform (it is made from the source's id).
                var components = compositions.Values.SelectMany(c => c.AllSources).Where(s => s.ComponentId is not null)
                    .GroupBy(s => s.ComponentId).ToDictionary(g => g.Key, g => g.First().SourceId);
                var sensors = product.GetAllSensors().ToList();

                foreach (var report in sensors.Where(s => IsReport(s.Path, ReportConfiguration)))
                {
                    var host = HostOf(report.Path, ReportConfiguration);
                    var value = report.LastValue;
                    var text = (value as StringValue)?.Value ?? value?.ShortInfo ?? string.Empty;
                    var (version, applied, problem) = ParseReport(text);
                    var prefix = string.IsNullOrEmpty(host) ? ReportSources : $"{host}/{ReportSources}";
                    var staleBefore = StaleBefore(report.Parent);
                    // Only a host that runs the current configuration is held to its components: a host still on an older one
                    // (its new one refused, or not fetched yet) reads what that one says, which the server no longer composes.
                    // The composition the host runs (either version of either body, #2102 and #2118): its components only.
                    var running = compositions.Values.Select(c => c.Of(version))
                        .FirstOrDefault(c => c.Outcome == HostCompositionOutcome.Composed && c.Configuration?.IsVersion(version) == true);
                    var current = running is not null;
                    var inEffect = OwnReport(version, applied, problem).InEffect;
                    var isCurrent = compositions.Values.Any(c => c.IsVersion(inEffect));
                    var runs = running?.Sources.Where(s => s.ComponentId is not null).Select(s => s.ComponentId).ToHashSet(StringComparer.Ordinal);

                    // What the host's last report says it reads (#2118): a source sensor stays in the tree after its source is
                    // gone (removed, renamed, a component id of an older server), with its last value. The agents post every
                    // source they run every minute, so a source last posted well before the agent's last sign of life is not
                    // run any more; and on a host that runs the current configuration, a source that is
                    // not one of its components is not the product's now, whatever an agent says of it.
                    // The sources of other products the agent ships (#2118, Linux agent 0.18.18, <tag>-src-*) are theirs
                    // (GetProductHosts), never this product's.
                    var sources = sensors
                        .Where(s => s.Path.StartsWith(prefix, StringComparison.Ordinal) && s.Path.Length > prefix.Length && !s.Path[prefix.Length..].Contains('/') &&
                                    !HostNaming.IsTagged(s.Path[prefix.Length..]))
                        .Select(s =>
                        {
                            var component = s.Path[prefix.Length..];
                            return Reported(s, component, components.GetValueOrDefault(component), isCurrent ? value : null);
                        })
                        .Where(s => s.At >= staleBefore && (!current || runs.Contains(s.ComponentId)))
                        .OrderBy(s => s.ComponentId, StringComparer.Ordinal)
                        .ToList();

                    hosts.Add(new HostReportedState(host, version, applied, problem, text, value?.Status ?? SensorStatus.Ok, value?.LastUpdateTime ?? DateTime.MinValue, sources,
                        PlatformOf(version, compositions, deliveries), HostLocalConfig.Parse(value?.Comment), HostNameOf(report.Parent)));
                }
            }

            return new HostLogStates(productId, compositions, deliveries, [.. hosts.OrderBy(h => h.Host, StringComparer.Ordinal)]);
        }

        /// <summary>
        /// The hosts that ship the product's logs in plain words (#2118 part 6d), one row per host by name: those of
        /// <paramref name="states"/> (the product's own agents) and those whose agent belongs to another product and ships
        /// this one too, which say so in their own product's tree only (<see cref="OtherProductsReport"/>). Of two agents
        /// on one host the one that still reports is shown, then the one in the worse state. <paramref name="modules"/>:
        /// the product's module table, for the folders a row may name.
        /// </summary>
        public IReadOnlyList<ProductLogHost> GetProductHosts(HostLogStates states, IReadOnlyList<LogModuleFolder> modules)
        {
            if (_cache.GetProduct(states.ProductId) is not { } product)
                return [];

            var now = _time.GetUtcNow().UtcDateTime;

            ProductLogHost Row(string host, AgentLogReport report, IReadOnlyDictionary<HostPlatform, HostComposition> compositions, bool shared, DateTime at,
                IReadOnlyList<HostReportedSource> sources = null, bool systemLogNotAllowed = false)
            {
                var platform = PlatformOf(report.Version, compositions, states.Deliveries);

                // The composition the agent runs: with module containers for one that takes them (#2118, server 3.46.19).
                return ProductLogHosts.Of(host, report, [.. (platform is { } known ? [compositions[known]] : compositions.Values).Select(c => c.Of(report.Version))],
                    // Only Linux agents post states of another product's sources.
                    platform ?? (sources is null ? null : HostPlatform.Linux), shared, modules, at, now, sources, systemLogNotAllowed);
            }

            var tag = HostNaming.TagOf(product.Id);

            var rows = states.Hosts.Select(h => Row(h.Name, OwnReport(h.Version, h.Applied, h.Problem), states.Compositions, false, h.At,
                systemLogNotAllowed: h.Sources.Any(ModuleLogStates.IsSystemLogNotAllowed))).ToList();

            var others = _cache.GetProducts().Where(p => p.Id != product.Id).ToList();
            var names = others.ConvertAll(p => p.DisplayName);
            // Composed only when an agent somewhere ships another product.
            var additional = new Lazy<Dictionary<HostPlatform, HostComposition>>(() =>
                HostPlatforms.All.ToDictionary(p => p, p => Get(product.Id, p, HostConfigurationVariant.Additional)));

            foreach (var folder in others.SelectMany(ReportFolders))
            {
                var sensors = folder.Sensors.Values;

                if (sensors.FirstOrDefault(s => s.DisplayName == ReportOtherProducts)?.LastValue is not StringValue said)
                    continue;

                var report = OtherProductsReport.Find(said.Value, product.DisplayName, names,
                    v => additional.Value.Values.Any(c => c.IsVersion(v)) || states.Deliveries.Any(d => d.Version == v),
                    v => _deliveries.Values.Any(d => d.Version == v && d.ProductId != product.Id));

                if (report is null)
                    continue;

                rows.Add(Row(HostNameOf(folder), report, additional.Value, true, LiveAt(folder), SharedSources(folder, report, said, tag, additional.Value)));
            }

            return [.. rows.GroupBy(r => r.Host ?? Guid.NewGuid().ToString(), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderBy(r => r.Silent).ThenBy(r => r.State).ToList())
                // One row per host, with what its other agents post of the product's sources (#2118, the Linux agent 0.18.18).
                .Select(g => g[0] with { Others = [.. g.Skip(1).Where(r => r.Sources is not null && (!r.Silent || g[0].Silent))] })
                .OrderBy(r => r.Host is null).ThenBy(r => r.Host, StringComparer.OrdinalIgnoreCase)];
        }

        // What the agent of another product posts of this product's sources in its own report folder (#2118, Linux agent
        // 0.18.18: <tag>-src-*). Null when it posts none of any product, nor says why (an older agent, the Windows agent).
        private static List<HostReportedSource> SharedSources(ProductModel folder, AgentLogReport report, BaseValue said, string tag,
            Dictionary<HostPlatform, HostComposition> additional)
        {
            var staleBefore = StaleBefore(folder);
            var posted = SourceSensors(folder).Where(s => HostNaming.IsTagged(s.DisplayName) && s.LastValue?.LastUpdateTime >= staleBefore).ToList();
            var own = posted.Where(s => s.DisplayName.StartsWith($"{tag}-", StringComparison.Ordinal)).ToList();

            // Nothing of the product is in effect (its key is refused, say): the report says why, not its sources.
            if (own.Count == 0 && report.InEffect is null)
                return null;

            var left = folder.Sensors.Values.FirstOrDefault(s => s.DisplayName == "Configuration")?.LastValue?.Comment?.Contains(LeftOutSources, StringComparison.Ordinal);

            if (posted.Count == 0 && left != true && !additional.Values.Any(c => c.IsNewerVersion(report.Version)))
                return null;

            var sources = additional.Values.SelectMany(c => c.AllSources).Where(s => s.ComponentId is not null).ToLookup(s => s.ComponentId, s => s.SourceId, StringComparer.Ordinal);
            var isCurrent = additional.Values.Any(c => c.IsVersion(report.InEffect));

            return [.. own.Select(s => Reported(s, s.DisplayName, sources[s.DisplayName].FirstOrDefault(), isCurrent ? said : null)).OrderBy(s => s.ComponentId, StringComparer.Ordinal)];
        }

        // "current": the agent's report that it runs the current configuration, null when it does not say so. Its time is the
        // first of the same text's, so a state posted before it is of the configuration before.
        private static HostReportedSource Reported(BaseSensorModel sensor, string component, string sourceId, BaseValue current) =>
            new(component, sourceId, (sensor.LastValue as StringValue)?.Value, sensor.LastValue?.Comment, sensor.LastValue?.LastUpdateTime ?? DateTime.MinValue,
                sensor.LastValue?.LastUpdateTime >= current?.Time);

        private static AgentLogReport OwnReport(string version, bool applied, string problem) =>
            applied ? new(AgentLogReportKind.Applied, version)
                : string.IsNullOrEmpty(problem) ? new(AgentLogReportKind.Unreadable)
                : new(AgentLogReportKind.NotApplied, version is { Length: 16 } ? version : null, $"not fully applied: {problem}");

        private static IEnumerable<BaseSensorModel> SourceSensors(ProductModel folder) =>
            folder.SubProducts.Values.Where(p => p.DisplayName == "Sources").SelectMany(p => p.Sensors.Values);

        // The agent's last sign of life in its report folder: it posts some of these sensors every minute (Host always), while
        // a report that does not change may be an hour old.
        private static DateTime LiveAt(ProductModel folder) =>
            folder.Sensors.Values.Concat(SourceSensors(folder)).Select(s => s.LastValue?.LastUpdateTime ?? DateTime.MinValue).DefaultIfEmpty(DateTime.MinValue).Max();

        // A source report older than this is one the agent no longer runs; no sign of life at all keeps every source.
        private static DateTime StaleBefore(ProductModel folder) =>
            LiveAt(folder) is var live && live - DateTime.MinValue > StaleSourceReport ? live - StaleSourceReport : DateTime.MinValue;

        // The agents' report folders of a product. Walks the folders only: a product may have a hundred thousand sensors.
        private static IEnumerable<ProductModel> ReportFolders(ProductModel node)
        {
            foreach (var (_, child) in node.SubProducts)
                if (child.DisplayName == ReportFolder)
                    yield return child;
                else
                    foreach (var found in ReportFolders(child))
                        yield return found;
        }

        // The name of the host of an agent's report folder: the computer name of its path "<computer>/<module>". For
        // "<module>" alone (a Linux agent by default; a module's name is the agent's, not the host's) what the agent says in
        // that same folder, which is untrusted text: only a host name is taken. Null: not known.
        private static string HostNameOf(ProductModel folder)
        {
            var path = folder.Parent.Path;

            if (path.IndexOf('/') is var slash and > 0)
                return path[..slash];

            var said = (folder.Sensors.Values.FirstOrDefault(s => s.DisplayName == ReportHost)?.LastValue as StringValue)?.Value;

            return ProductLogsValidator.IsHostName(said) ? said : null;
        }

        // The platform whose configuration has the version a host reports: the one composed now, else the last one delivered
        // with it (a host that has not applied the newest one yet).
        private static HostPlatform? PlatformOf(string version, IReadOnlyDictionary<HostPlatform, HostComposition> compositions,
            IReadOnlyList<HostConfigurationDelivery> deliveries)
        {
            if (string.IsNullOrEmpty(version))
                return null;

            foreach (var (platform, composition) in compositions)
                if (composition.IsVersion(version))
                    return platform;

            return deliveries.Where(d => d.Version == version).OrderByDescending(d => d.At).Select(d => (HostPlatform?)d.Platform).FirstOrDefault();
        }


        /// <summary>"&lt;version&gt; applied" or "&lt;version&gt; not fully applied: &lt;problem&gt;", as the Linux agent posts it.</summary>
        public static (string Version, bool Applied, string Problem) ParseReport(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return (null, false, null);

            var space = text.IndexOf(' ');
            var version = space < 0 ? text : text[..space];
            var rest = space < 0 ? string.Empty : text[(space + 1)..];

            if (rest == "applied")
                return (version, true, null);

            const string notApplied = "not fully applied: ";

            return (version, false, rest.StartsWith(notApplied, StringComparison.Ordinal) ? rest[notApplied.Length..] : rest);
        }


        private HostComposition Compose(Guid productId, HostPlatform platform, HostConfigurationVariant variant)
        {
            if (!_store.IsOn)
                return HostComposition.StoreOff;

            var input = _logs.GetHostInput(productId);

            if (input.Outcome == ProductLogsOutcome.Ok && input.Value is not null && variant == HostConfigurationVariant.Additional &&
                OlderProductWithTheTag(productId) is { } tag)
                return HostComposition.Refuse($"An older product on this server has the same tag {tag} (the first 8 hex digits of the product id), " +
                                              "which names everything of an additional product's configuration: two products' configurations would share " +
                                              "names on a host, so this product's configuration is not served as an additional one.");

            return input.Outcome switch
            {
                ProductLogsOutcome.Ok when input.Value is null => HostComposition.Nothing("The collection of the product's logs is not set up: it has no product type, source, module folder or log name added by an administrator."),
                ProductLogsOutcome.Ok => ComposeForEveryAgent(input.Value, platform, HostNaming.For(variant, productId)),
                ProductLogsOutcome.NotFound => HostComposition.Nothing("The product is unknown."),
                _ => HostComposition.Refuse(input.Message),
            };
        }

        // The configuration of the agents that do not take module containers is composed from the sources of 3.46.18, byte for
        // byte as before them; on Linux, a product with module container sources also gets the one with them, served to the
        // agents that take them (#2118, server 3.46.19, HostConfiguration.TakesModuleContainers).
        // With a module that reads the computer's own log, the agents that can read it get a third one, with that source too
        // (HostConfiguration.TakesSystemLog); never as an additional product: the log is stored once, in the agent's own.
        private HostComposition ComposeForEveryAgent(HostLogInput input, HostPlatform platform, HostNaming naming)
        {
            var system = input.Sources.Where(s => s.SystemLog).ToList();
            var composition = ComposeWithoutSystemLog(system.Count == 0 ? input : input with { Sources = [.. input.Sources.Except(system)] }, platform, naming);

            if (system.Count == 0 || naming.Tag is not null)
                return composition;

            var sources = (platform == HostPlatform.Linux ? null : input.SourcesForOlderAgents) ?? input.Sources;
            var known = new[] { composition, composition.ModuleContainers }.Where(c => c is not null)
                .SelectMany(c => c.Sources.Select(s => s.ComponentId).Concat(c.Configuration?.KnownSources ?? [])).Where(id => id is not null).Distinct().ToList();

            return composition with
            {
                WithSystemLog = HostConfigurationComposer.Compose(input with { Sources = [.. sources.Where(s => !s.SystemLog), .. system], SourcesForOlderAgents = null, KnownToOlderAgents = known },
                    _store, _secrets, _versionKey, platform, naming),
            };
        }

        private HostComposition ComposeWithoutSystemLog(HostLogInput input, HostPlatform platform, HostNaming naming)
        {
            var older = input.SourcesForOlderAgents is { } sources ? input with { Sources = [.. sources.Where(s => !s.SystemLog)], SourcesForOlderAgents = null } : input;
            var composition = HostConfigurationComposer.Compose(older, _store, _secrets, _versionKey, platform, naming);

            if (input.SourcesForOlderAgents is null || platform != HostPlatform.Linux)
                return composition;

            // Every component of the older agents' configuration stays known to the newer one, so an upgrade keeps its read positions.
            var known = composition.Sources.Select(s => s.ComponentId).Concat(composition.Configuration?.KnownSources ?? []).Where(id => id is not null).ToList();

            return composition with
            {
                ModuleContainers = HostConfigurationComposer.Compose(input with { KnownToOlderAgents = known }, _store, _secrets, _versionKey, platform, naming),
            };
        }

        // The product's tag when an older product has it (HostNaming.IsTakenByAnOlderProduct), null otherwise.
        private string OlderProductWithTheTag(Guid productId)
        {
            var product = _cache.GetProduct(productId);

            return product is not null && HostNaming.IsTakenByAnOlderProduct(productId, product.CreationDate, _cache.GetProducts().Select(p => (p.Id, p.CreationDate)))
                ? HostNaming.TagOf(productId)
                : null;
        }

        private static bool IsReport(string path, string suffix) =>
            path == suffix || path.EndsWith("/" + suffix, StringComparison.Ordinal);

        private static string HostOf(string path, string suffix) =>
            path == suffix ? string.Empty : path[..^(suffix.Length + 1)];

        private void InvalidateAll()
        {
            lock (_invalidation)
            {
                _generation++;
                _compositions.Clear();
            }
        }

        private void Invalidate(Guid productId)
        {
            lock (_invalidation)
            {
                _generation++;

                foreach (var slot in Slot.AllOf(productId))
                    _compositions.TryRemove(slot, out _);
            }
        }

        // A product added or deleted may take or free a tag (OlderProductWithTheTag): every additional answer is composed again.
        private void InvalidateAdditional()
        {
            lock (_invalidation)
            {
                _generation++;

                foreach (var slot in _compositions.Keys.Where(s => s.Variant == HostConfigurationVariant.Additional))
                    _compositions.TryRemove(slot, out _);
            }
        }

        private void ProductChanged(ProductModel product, ActionType action)
        {
            Invalidate(product.Id);

            if (action is ActionType.Add or ActionType.Delete)
                InvalidateAdditional();

            if (action == ActionType.Delete)
            {
                foreach (var slot in Slot.AllOf(product.Id))
                {
                    _composing.TryRemove(slot, out _);
                    _refusals.TryRemove(slot, out _);
                }

                foreach (var delivery in _deliveries.Values.Where(d => d.ProductId == product.Id))
                    _deliveries.TryRemove((delivery.KeyId, delivery.Platform, delivery.Variant), out _);
            }
        }

        // A deleted key's last fetches are not kept.
        private void AccessKeyChanged(AccessKeyModel key, ActionType action)
        {
            if (action == ActionType.Delete)
                foreach (var platform in HostPlatforms.All)
                    foreach (var variant in HostConfigurationVariants.All)
                        _deliveries.TryRemove((key.Id, platform, variant), out _);
        }


        // One composition of the cache: a product's configuration for a platform, as its own agents or another product's
        // agents (#2118 part 6b) take it.
        private readonly record struct Slot(Guid Product, HostPlatform Platform, HostConfigurationVariant Variant)
        {
            public static IEnumerable<Slot> AllOf(Guid product) =>
                HostPlatforms.All.SelectMany(p => HostConfigurationVariants.All.Select(v => new Slot(product, p, v)));

            public string Describe() => Variant == HostConfigurationVariant.Own
                ? $"{Platform.Name()} host configuration"
                : $"{Platform.Name()} host configuration as an additional product";
        }
    }
}
