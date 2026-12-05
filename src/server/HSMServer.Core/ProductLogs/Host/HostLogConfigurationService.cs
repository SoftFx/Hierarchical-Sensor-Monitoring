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

        // Nothing to send: the store is off or the product's logs are not in use.
        NotFound = 3,

        // The configuration is refused now (a row or login cannot be read); the agent keeps the one it has.
        Unavailable = 4,
    }


    /// <summary>What the agent's request for its host configuration gets.</summary>
    public sealed record HostConfigurationAnswer(HostConfigurationAnswerStatus Status, HostConfiguration Configuration, string Message);


    /// <summary>The last time a key fetched its host configuration (the version sent). In memory: gone after a restart.</summary>
    public sealed record HostConfigurationDelivery(Guid KeyId, string KeyName, Guid ProductId, string Version, DateTime At, string From);


    /// <summary>What an agent reports through its sensors (<c>Product logs/Configuration</c>, <c>Product logs/Sources/&lt;id&gt;</c>).</summary>
    public sealed record HostReportedState(string Host, string Version, bool Applied, string Problem, string Text, SensorStatus Status, DateTime At,
        IReadOnlyList<HostReportedSource> Sources);

    public sealed record HostReportedSource(string ComponentId, string SourceId, string State, string Detail, DateTime At);


    /// <summary>The host configuration of a product and what its hosts report about it.</summary>
    public sealed record HostLogStates(Guid ProductId, HostComposition Composition, IReadOnlyList<HostConfigurationDelivery> Deliveries,
        IReadOnlyList<HostReportedState> Hosts);


    /// <summary>
    /// The host configurations of the products' agents (#2038): composed on demand per product and kept for a short time,
    /// recomposed at once after a rule, type or source change and at the latest after <see cref="MaxAge"/> (which is how a
    /// rotated write login, read from its file, reaches the agents).
    ///
    /// Delivery uses the existing server-to-agent channel: the directive <c>log-configuration:&lt;version&gt;</c> (pushed
    /// over the collector session and sent on every HTTP data answer, like <c>update-available</c>) tells a directive-aware
    /// agent which version is current; the agent fetches it with its access key from <c>GET /api/agent/log-configuration</c>,
    /// as it fetches a staged binary from <c>/api/agent/exe</c>. Only a key with <see cref="KeyPermissions.CanSendLogs"/>
    /// gets a version or the configuration; the write logins travel only in that answer. <c>log-configuration:none</c>
    /// tells an agent that it has nothing to ship (no permission, or the product's logs are not in use); no directive at
    /// all (the store is off, or the configuration is refused) leaves the agent with what it has.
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

        private readonly ConcurrentDictionary<Guid, (HostComposition Composition, long At)> _compositions = new();
        private readonly ConcurrentDictionary<Guid, object> _composing = new();
        private readonly ConcurrentDictionary<Guid, HostConfigurationDelivery> _deliveries = new();

        // The reason of each product's refusal as last logged: a refusal is logged when it starts and when its reason
        // changes, not on every recomposition. Written under the product's _composing lock.
        private readonly ConcurrentDictionary<Guid, string> _refusals = new();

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
        /// The product's host configuration now (from the short-lived cache). Composed once at a time per product; a failure
        /// is a refusal (<see cref="CompositionFailed"/>), cached like any answer, so a data answer never fails because of it.
        /// </summary>
        public HostComposition Get(Guid productId)
        {
            if (Fresh(productId) is { } cached)
                return cached;

            lock (_composing.GetOrAdd(productId, _ => new object()))
            {
                // Composed by another caller while this one waited.
                if (Fresh(productId) is { } composed)
                    return composed;

                var now = _time.GetTimestamp();
                var generation = Interlocked.Read(ref _generation);
                HostComposition composition;
                var failed = false;

                try
                {
                    composition = Compose(productId);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, $"Product logs: the host configuration of the product {productId} could not be composed.");
                    composition = HostComposition.Refuse(CompositionFailed);
                    failed = true;
                }

                NoteRefusal(productId, composition, failed);

                // A rule, source or product change that came while composing may not be in it: it is not cached.
                lock (_invalidation)
                    if (_generation == generation)
                        _compositions[productId] = (composition, now);

                return composition;
            }
        }

        // A refusal leaves the product's agents with what they have (no directive), so it is logged at Warn: when it starts
        // and when its reason changes. The reasons name rows, classes and password files, never a value. A composition
        // that threw is logged at Error where it is caught.
        private void NoteRefusal(Guid productId, HostComposition composition, bool loggedAlready)
        {
            if (composition.Outcome != HostCompositionOutcome.Refused)
            {
                _refusals.TryRemove(productId, out _);
                return;
            }

            if (_refusals.TryGetValue(productId, out var last) && last == composition.Reason)
                return;

            _refusals[productId] = composition.Reason;

            if (!loggedAlready)
                _logger.Warn($"Product logs: the host configuration of the product '{_cache.GetProduct(productId)?.DisplayName}' ({productId}) is refused, " +
                             $"its agents keep the one they have: {composition.Reason}");
        }

        private HostComposition Fresh(Guid productId) =>
            _compositions.TryGetValue(productId, out var cached) && _time.GetElapsedTime(cached.At, _time.GetTimestamp()) < MaxAge ? cached.Composition : null;

        /// <summary>
        /// The argument of the <see cref="Directive"/> for an agent with this key: the current version, <see cref="NoConfiguration"/>,
        /// or null (no directive: the store is off, the key is unknown, or the configuration is refused now).
        /// </summary>
        public string DirectiveFor(AccessKeyModel key)
        {
            if (!_store.IsOn || key is null || key.IsMaster)
                return null;

            if (!key.IsValid(KeyPermissions.CanSendLogs, out _))
                return NoConfiguration;

            var composition = Get(key.ProductId);

            return composition.Outcome switch
            {
                HostCompositionOutcome.Composed => composition.Version,
                HostCompositionOutcome.NothingToSend => NoConfiguration,
                _ => null,
            };
        }

        /// <summary>The agent's request for its configuration, authenticated by its access key (the Key header).</summary>
        public HostConfigurationAnswer Serve(string keyHeader, string from)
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

            var composition = Get(key.ProductId);

            switch (composition.Outcome)
            {
                case HostCompositionOutcome.Composed:
                    _deliveries[key.Id] = new HostConfigurationDelivery(key.Id, key.DisplayName, key.ProductId, composition.Version, _time.GetUtcNow().UtcDateTime, from);
                    return new(HostConfigurationAnswerStatus.Ok, composition.Configuration, null);

                case HostCompositionOutcome.Refused:
                    return new(HostConfigurationAnswerStatus.Unavailable, null, composition.Reason);

                default:
                    return new(HostConfigurationAnswerStatus.NotFound, null, composition.Reason);
            }
        }

        /// <summary>The product's configuration, the versions its keys fetched, and what its hosts report.</summary>
        public HostLogStates GetStates(Guid productId)
        {
            var composition = Get(productId);
            var deliveries = _deliveries.Values.Where(d => d.ProductId == productId).OrderBy(d => d.KeyId).ToList();

            var hosts = new List<HostReportedState>();
            var product = _cache.GetProduct(productId);

            if (product is not null)
            {
                var components = composition.Sources.Where(s => s.ComponentId is not null).GroupBy(s => s.ComponentId).ToDictionary(g => g.Key, g => g.First().SourceId);
                var sensors = product.GetAllSensors().ToList();

                foreach (var report in sensors.Where(s => IsReport(s.Path, ReportConfiguration)))
                {
                    var host = HostOf(report.Path, ReportConfiguration);
                    var value = report.LastValue;
                    var text = (value as StringValue)?.Value ?? value?.ShortInfo ?? string.Empty;
                    var (version, applied, problem) = ParseReport(text);
                    var prefix = string.IsNullOrEmpty(host) ? ReportSources : $"{host}/{ReportSources}";

                    var sources = sensors
                        .Where(s => s.Path.StartsWith(prefix, StringComparison.Ordinal) && s.Path.Length > prefix.Length && !s.Path[prefix.Length..].Contains('/'))
                        .Select(s =>
                        {
                            var component = s.Path[prefix.Length..];
                            return new HostReportedSource(component, components.GetValueOrDefault(component), (s.LastValue as StringValue)?.Value, s.LastValue?.Comment,
                                s.LastValue?.LastUpdateTime ?? DateTime.MinValue);
                        })
                        .OrderBy(s => s.ComponentId, StringComparer.Ordinal)
                        .ToList();

                    hosts.Add(new HostReportedState(host, version, applied, problem, text, value?.Status ?? SensorStatus.Ok, value?.LastUpdateTime ?? DateTime.MinValue, sources));
                }
            }

            return new HostLogStates(productId, composition, deliveries, [.. hosts.OrderBy(h => h.Host, StringComparer.Ordinal)]);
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


        private HostComposition Compose(Guid productId)
        {
            if (!_store.IsOn)
                return HostComposition.StoreOff;

            var input = _logs.GetHostInput(productId);

            return input.Outcome switch
            {
                ProductLogsOutcome.Ok when input.Value is null => HostComposition.Nothing("The product's logs are not in use: it has no product type, log name or source of its own."),
                ProductLogsOutcome.Ok => HostConfigurationComposer.Compose(input.Value, _store, _secrets, _versionKey),
                ProductLogsOutcome.NotFound => HostComposition.Nothing("The product is unknown."),
                _ => HostComposition.Refuse(input.Message),
            };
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
                _compositions.TryRemove(productId, out _);
            }
        }

        private void ProductChanged(ProductModel product, ActionType action)
        {
            Invalidate(product.Id);

            if (action == ActionType.Delete)
            {
                _composing.TryRemove(product.Id, out _);
                _refusals.TryRemove(product.Id, out _);

                foreach (var delivery in _deliveries.Values.Where(d => d.ProductId == product.Id))
                    _deliveries.TryRemove(delivery.KeyId, out _);
            }
        }

        // A deleted key's last fetch is not kept.
        private void AccessKeyChanged(AccessKeyModel key, ActionType action)
        {
            if (action == ActionType.Delete)
                _deliveries.TryRemove(key.Id, out _);
        }
    }
}
