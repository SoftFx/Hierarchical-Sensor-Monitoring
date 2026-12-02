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
    // The sensors of a retired node are NOT stopped, for two reasons. The collector never
    // un-registers a sensor and re-initializes every registered one when it restarts (the
    // self-monitoring toggle, #1403), so a stop would not hold; dropping the output holds. And
    // the path stays occupied by these very instances: the collector dedups sensors by path,
    // so a node built on an occupied path is handed the sensors already there. A new key under
    // the name of a deleted one takes the retired node over (Revive) and its counting goes on
    // as before.
    internal sealed class ClientStatisticsSensors
    {
        public const string TotalGroup = "_Total";
        public const string ClientsRoot = "Clients";

        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        // One client of the public Sensor API (its key under a collector name) and the
        // sensors that count it. The sensors are shared by every node built on the path.
        private sealed record ClientNode(Guid ProductId, Guid KeyId, string CollectorName, WebRequestNode Sensors);


        private readonly ConcurrentDictionary<string, ClientNode> _nodes = new();
        private readonly ConcurrentDictionary<string, ClientNode> _retired = new();

        // The sensor paths of the retired nodes: what the wrapper drops.
        private readonly ConcurrentDictionary<string, byte> _retiredSensorPaths = new();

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


        // The sweep: retires every node whose client is gone. It runs on each statistics tick
        // and at once when an access key is deleted (DataCollectorWrapper). Idempotent, and it
        // never throws: a node whose client cannot be resolved is logged and asked again on the
        // next tick.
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
        // when the collector restarts.
        internal bool IsRetired(string sensorPath) => _retiredSensorPaths.ContainsKey(sensorPath);

        internal IEnumerable<T> WithoutRetired<T>(IEnumerable<T> items) where T : BaseRequest =>
            _retiredSensorPaths.IsEmpty ? items : items.Where(item => !_retiredSensorPaths.ContainsKey(item.Path));


        private WebRequestNode NodeFor(PublicApiRequestInfo caller)
        {
            var path = caller.TelemetryPath;

            if (_nodes.TryGetValue(path, out var node))
                return node.Sensors;

            // The path belongs to a retired node: its sensors are what any node built here
            // would get. A live client takes them over; a dead one gets nothing.
            if (_retired.TryGetValue(path, out var retired))
                return IsLive(caller) ? Revive(path, retired, caller) : null;

            if (!IsLive(caller))
                return null;

            node = _nodes.GetOrAdd(path, p => new ClientNode(caller.Product.Id, caller.Key.Id, caller.CollectorName, new WebRequestNode(_collector, p)));

            // The key can die between the check above and the add. The node is in the registry
            // now, so it is retired here rather than left to the next sweep.
            if (!IsLive(caller))
            {
                Retire(path, node, "its access key or product is deleted");
                return null;
            }

            return node.Sensors;
        }

        // A live client on the path of a retired node: a key created under the name of a
        // deleted one, or one that outlived a rename back to its old name.
        private WebRequestNode Revive(string path, ClientNode retired, PublicApiRequestInfo caller)
        {
            var revived = new ClientNode(caller.Product.Id, caller.Key.Id, caller.CollectorName, retired.Sensors);

            // The live map first: while the node is in both, a request finds it as live, which it is.
            _nodes.TryAdd(path, revived);
            Remove(_retired, path, retired);

            foreach (var sensorPath in retired.Sensors.SensorPaths)
                _retiredSensorPaths.TryRemove(sensorPath, out _);

            Logger.Info("Client statistics node taken over by a new access key: {0}", path);

            return _nodes.TryGetValue(path, out var node) ? node.Sensors : revived.Sensors;
        }

        // Removes the node from the live map only if it is still the one there: a sweep works
        // on a snapshot, and the node at the path may have been taken over since.
        private void Retire(string path, ClientNode node, string reason)
        {
            if (!Remove(_nodes, path, node))
                return;

            _retired[path] = node;

            foreach (var sensorPath in node.Sensors.SensorPaths)
                _retiredSensorPaths.TryAdd(sensorPath, 0);

            Logger.Info("Client statistics node retired ({0}): {1}", reason, path);
        }

        private static bool Remove(ConcurrentDictionary<string, ClientNode> map, string path, ClientNode node) =>
            ((ICollection<KeyValuePair<string, ClientNode>>)map).Remove(new(path, node));

        private static string BuildNodePath(string product, string key, string collectorName) =>
            string.Join(CommonConstants.SensorPathSeparator, product, key, collectorName);

        private bool IsLive(PublicApiRequestInfo caller) =>
            TryResolve(caller.Product.Id, caller.Key.Id, out _, out _);

        // Existence, not validity: a blocked or an expired key keeps its node, it can be
        // unblocked or extended again. The names are compared too: a renamed key or product
        // counts under a new path from its next request on, and the node under the old name is
        // left with nothing to count.
        private bool IsLive(ClientNode node, out string reason)
        {
            if (!TryResolve(node.ProductId, node.KeyId, out var key, out var product))
            {
                reason = "its access key or product is deleted";
                return false;
            }

            reason = BuildNodePath(product.DisplayName, key.DisplayName, node.CollectorName) == node.Sensors.Path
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
