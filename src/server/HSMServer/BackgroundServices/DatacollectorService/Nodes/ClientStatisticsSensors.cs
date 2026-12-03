using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using HSMCommon.Constants;
using HSMDataCollector.Core;
using HSMSensorDataObjects;
using HSMServer.Core.Cache;
using HSMServer.Core.Model;
using HSMServer.Middleware;
using NLog;

namespace HSMServer.BackgroundServices
{
    // The "Clients/..." statistics of the public Sensor API: one node (four rate sensors,
    // WebRequestNode) for every access key that was seen under a collector name, built on the
    // client's first request, plus the "_Total" aggregate that is never retired.
    //
    // A node is kept while its client is live: the key is in the tree under its product and
    // still has the name the node's path was built from. A dead client's node is RETIRED: it
    // leaves the live nodes, counts nothing anymore (its requests are counted in the total
    // only), and the output of its sensors is dropped (IsRetired, WithoutRetired, applied by
    // DataCollectorWrapper where the self-monitoring collector hands its packages over).
    //
    // Retiring is what keeps a deleted key's sensors gone once they are removed from the tree
    // (#2007). A rate sensor posts a value every minute whether or not anything was counted,
    // and the server creates a sensor for every value it does not know: a node that was merely
    // forgotten went on re-creating its four sensors for as long as the server ran.
    //
    // The sensors of a retired node are NOT stopped, unlike a dead token's in
    // ApiTokenUsageSensors, and the two are not to be unified. The collector never
    // un-registers a sensor and re-initializes every registered one when it restarts (the
    // self-monitoring toggle, #1403), so there a stop is re-run on every sweep; here the drop
    // of the output is what holds, with nothing to re-run. And the path stays occupied by
    // these very instances: the collector dedups sensors by path, so a node built on an
    // occupied path is handed the sensors already there. A new key under the name of a
    // deleted one takes the retired node over (Revive) and its counting goes on as before.
    // A revival asks the same of the names as the retirement did: only a client whose
    // CURRENT names build the path takes a retired node back, so a session that still
    // holds the names a renamed key had (a stale caller) does not undo the retirement.
    internal sealed class ClientStatisticsSensors
    {
        public const string TotalGroup = "_Total";
        public const string ClientsRoot = "Clients";

        private const string ClientNodePrefix = ClientsRoot + "/";

        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        // One client of the public Sensor API (its key under a collector name) and the
        // sensors that count it. The sensors are shared by every node built on the path.
        private sealed record ClientNode(Guid ProductId, Guid KeyId, string CollectorName, WebRequestNode Sensors);


        // The nodes by path. A path is live while its node is in the first map and retired
        // while it is in the second: which map holds the node is the only thing the drop of
        // the output reads, so the two cannot disagree with each other.
        private readonly ConcurrentDictionary<string, ClientNode> _nodes = new();
        private readonly ConcurrentDictionary<string, ClientNode> _retired = new();

        // Taken by a retirement, by a takeover and by the last step of a node's build only:
        // they run from the thread that deletes a key, the statistics thread and request
        // threads at once, and change the same path. A lookup on the hot path and the drop
        // of the output never take it.
        private readonly object _transitions = new();

        private readonly IDataCollector _collector;
        private readonly ITreeValuesCache _cache;

        public WebRequestNode Total { get; }


        internal ClientStatisticsSensors(IDataCollector collector, ITreeValuesCache cache)
        {
            _collector = collector;
            _cache = cache;

            Total = new WebRequestNode(collector, TotalGroup);
        }


        // Looked up on every request and every session frame. A known client is a plain read;
        // the node (four sensors) is built only when the client is new, and not at all when its
        // key is gone: such a request is counted in the total only.
        public WebRequestNode this[PublicApiRequestInfo caller] => caller is null ? null : NodeFor(caller);


        // The nodes of an access key that was just deleted, retired at once: the tree has
        // dropped the key already, so nothing is asked of it. Only those nodes are visited;
        // the rest wait for the sweep. Nothing here can throw, and a node only moves from one
        // map to the other, so the deletion that raised the event is not held up.
        public void RetireKey(Guid productId, Guid keyId)
        {
            foreach (var (path, node) in _nodes)
            {
                if (node.ProductId == productId && node.KeyId == keyId)
                    Retire(path, node, "its access key is deleted");
            }
        }

        // The sweep: retires every node whose client is gone (a renamed key or product, a
        // product removed with its keys). It runs on each statistics tick
        // (DataCollectorWrapper.UpdateStatictics). Idempotent, and it never throws: a node
        // whose client cannot be resolved is logged and asked again on the next tick.
        public void RetireDeadClients()
        {
            foreach (var (path, node) in _nodes)
            {
                try
                {
                    if (IsLive(node, out var reason))
                        continue;

                    Retire(path, node, reason);
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "Cannot tell whether the client statistics node {0} is still live; it is asked again on the next statistics tick", path);
                }
            }
        }


        // The self-monitoring collector's output without the retired nodes' share: the value
        // each of their sensors posts every minute, and the registration each of them queues
        // when the collector restarts. A sensor's path is "Clients/<node path>/<sensor name>".
        internal bool IsRetired(string sensorPath)
        {
            if (!sensorPath.StartsWith(ClientNodePrefix, StringComparison.Ordinal))
                return false;

            var nameStart = sensorPath.LastIndexOf('/');

            return nameStart > ClientNodePrefix.Length && _retired.ContainsKey(sensorPath[ClientNodePrefix.Length..nameStart]);
        }

        internal IEnumerable<T> WithoutRetired<T>(IEnumerable<T> items) where T : BaseRequest =>
            _retired.IsEmpty ? items : items.Where(item => !IsRetired(item.Path));


        private WebRequestNode NodeFor(PublicApiRequestInfo caller)
        {
            var path = NormalizePath(caller.TelemetryPath);

            if (_nodes.TryGetValue(path, out var node))
                return node.Sensors;

            // The path belongs to a retired node: its sensors are what any node built here
            // would get. A client whose current names still build the path takes them over;
            // anyone else — a dead key, a session that still holds the names a renamed key
            // had — gets nothing.
            if (_retired.TryGetValue(path, out var retired))
                return IsLive(caller, path, out _) ? Revive(path, retired, caller) : null;

            if (!IsLive(caller, path, out _))
                return null;

            node = _nodes.GetOrAdd(path, p => new ClientNode(caller.Product.Id, caller.Key.Id, caller.CollectorName, new WebRequestNode(_collector, p)));

            // The key can die, or be renamed, between the check above and the add. The node
            // is in the registry now: if it is this client's, it is retired here rather than
            // left to the next sweep. A node another client built on the path is not touched.
            if (!IsLive(caller, path, out var reason))
            {
                if (node.KeyId == caller.Key.Id && node.ProductId == caller.Product.Id)
                    Retire(path, node, reason);

                return null;
            }

            // A retirement can have claimed the path between this request's miss of the two
            // maps and its add: a deleted key's stalled request built a node there — its own
            // check passed before the deletion — and retired it once this request had
            // already looked the path up. The claim would outlive the node it was taken
            // for: every later request finds this node, so no revival ever runs, and a live
            // client's counts are dropped until the restart. Whatever is claimed on the
            // path goes, as a revival has it: this client is live, and its node is the one
            // live on the path now.
            lock (_transitions)
            {
                if (_nodes.TryGetValue(path, out var live) && live == node)
                    _retired.TryRemove(path, out _);
            }

            return node.Sensors;
        }

        // A live client on the path of a retired node: a key created under the name of a
        // deleted one, or one that outlived a rename back to its old name.
        private WebRequestNode Revive(string path, ClientNode retired, PublicApiRequestInfo caller)
        {
            var revived = new ClientNode(caller.Product.Id, caller.Key.Id, caller.CollectorName, retired.Sensors);

            lock (_transitions)
            {
                // The live map first: while the node is in both, the path is still dropped, which
                // costs a live client a moment of its counting, never a loss that stays. Whatever
                // is claimed on the path goes: the path is live from here on.
                _nodes.TryAdd(path, revived);
                _retired.TryRemove(path, out _);

                revived = _nodes.TryGetValue(path, out var node) ? node : revived;
            }

            // Which of the two it was: a key other than the one the node was retired for is a
            // takeover; the same key is the node's own client, back under its old name.
            if (caller.Key.Id == retired.KeyId && caller.Product.Id == retired.ProductId)
                Logger.Info("Client statistics node taken back by its own access key: {0}", path);
            else
                Logger.Info("Client statistics node taken over by a new access key: {0}", path);

            return revived.Sensors;
        }

        // Claimed as retired first, then taken out of the live map: from the claim on, the
        // output of the path is dropped, whichever map a concurrent request finds the node in.
        // Idempotent, and a node that is not the one live on its path anymore (a sweep works
        // on a snapshot: a new key took the path over since) is not retired at all, so the
        // live one is left alone. No lookup of the tree in here: the gate is held for two
        // map operations only.
        private void Retire(string path, ClientNode node, string reason)
        {
            lock (_transitions)
            {
                if (_nodes.TryGetValue(path, out var live) && live != node)
                    return;

                _retired[path] = node;
                _nodes.TryRemove(new(path, node));
            }

            Logger.Info("Client statistics node retired ({0}): {1}", reason, path);
        }

        private static string BuildNodePath(string product, string key, string collectorName) =>
            NormalizePath(string.Join(CommonConstants.SensorPathSeparator, product, key, collectorName));

        // The node path as the collector puts it on a value: every sensor it creates runs
        // its path through DefaultPrototype.BuildPath, which splits each part on '/' and
        // drops the empty and the whitespace-only segments, so a collector name like "svc/"
        // or "a//b" sends its values under ".../svc" and ".../a/b" — never under the raw
        // TelemetryPath the parts were joined into. The node is keyed by that same form:
        // keyed by the raw one, a retirement would not match the sensor paths the collector
        // sends, and the four sensors would go on being re-created (#2007). Two raw paths
        // that normalize alike are one node, as they already are one sensor set there.
        private static string NormalizePath(string path) =>
            string.Join(CommonConstants.SensorPathSeparator,
                path.Split(CommonConstants.SensorPathSeparator, StringSplitOptions.RemoveEmptyEntries)
                    .Where(part => !string.IsNullOrWhiteSpace(part)));

        private bool IsLive(ClientNode node, out string reason) =>
            IsLive(node.ProductId, node.KeyId, node.CollectorName, node.Sensors.Path, out reason);

        // A caller is asked by the path its request names: with the CURRENT names, not the
        // ones the caller was resolved with. The sweep retires a node whose names no longer
        // build its path, and a revival is decided by the same condition — otherwise a
        // session that still holds the names a renamed key had (a stale caller, whose ids
        // resolve but whose path is the old one) would undo the retirement.
        private bool IsLive(PublicApiRequestInfo caller, string path, out string reason) =>
            IsLive(caller.Product.Id, caller.Key.Id, caller.CollectorName, path, out reason);

        // Existence, not validity: a blocked or an expired key keeps its node, it can be
        // unblocked or extended again. The names are compared against the path too: a renamed
        // key or product counts under a new path from its next request on, and the node under
        // the old name is left with nothing to count.
        private bool IsLive(Guid productId, Guid keyId, string collectorName, string path, out string reason)
        {
            if (!TryResolve(productId, keyId, out var key, out var product))
            {
                reason = "its access key or product is deleted";
                return false;
            }

            reason = BuildNodePath(product.DisplayName, key.DisplayName, collectorName) == path
                ? null
                : "its access key or product was renamed";

            return reason is null;
        }

        // The key is in the tree under this product, and the product is.
        private bool TryResolve(Guid productId, Guid keyId, out AccessKeyModel key, out ProductModel product)
        {
            key = _cache.GetAccessKey(keyId);
            product = null;

            return key is not null && key.ProductId == productId && _cache.TryGetRootProduct(productId, out product, out _);
        }
    }
}
