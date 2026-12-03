using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HSMDataCollector.Core;
using HSMDataCollector.Options;
using HSMDataCollector.PublicInterface;
using HSMServer.BackgroundServices;
using HSMServer.Core.Cache;
using HSMServer.Core.Cache.UpdateEntities;
using HSMServer.Core.Model;
using HSMServer.Middleware;
using HSMSensorDataObjects;
using HSMSensorDataObjects.SensorRequests;
using HSMSensorDataObjects.SensorValueRequests;
using Moq;
using NLog;
using NLog.Targets;
using Xunit;

namespace HSMServer.Core.Tests.BackgroundServices
{
    // The lifecycle of the "Clients/..." statistics nodes against a deleted access key (#2007).
    // A rate sensor posts a value every minute for as long as the server runs, whether or not
    // anything was counted, so a node that is merely forgotten goes on re-creating its four
    // sensors in the tree: a node whose client is gone is retired instead. The collector is
    // mocked; the tree is two dictionaries behind the cache interface. In the NLog-isolated
    // collection (run alone), because one test reads what the registry logs through the
    // process-wide NLog configuration.
    [Collection("NLog isolated")]
    public class ClientStatisticsSensorsTests
    {
        private delegate void OutProductCallback(Guid id, out ProductModel product, out string error);


        private readonly Mock<IDataCollector> _collector = new();
        private readonly Mock<ITreeValuesCache> _cache = new();

        private readonly Dictionary<Guid, AccessKeyModel> _keys = new();
        private readonly List<string> _createdSensors = new();


        public ClientStatisticsSensorsTests()
        {
            _collector.Setup(c => c.CreateRateSensor(It.IsAny<string>(), It.IsAny<RateSensorOptions>()))
                .Returns((string path, RateSensorOptions _) =>
                {
                    _createdSensors.Add(path);
                    return new Mock<IMonitoringRateSensor>().Object;
                });

            _cache.Setup(c => c.GetAccessKey(It.IsAny<Guid>())).Returns((Guid id) => _keys.GetValueOrDefault(id));
        }


        // The sensor paths of the clients, without the "_Total" aggregate, which is never retired.
        private List<string> ClientSensors() => _createdSensors.Where(path => !path.Contains($"/{ClientStatisticsSensors.TotalGroup}/")).ToList();


        private ClientStatisticsSensors CreateSensors() => new(_collector.Object, _cache.Object);

        private ProductModel AddProduct(string name)
        {
            var product = new ProductModel(name);

            _cache.Setup(c => c.TryGetRootProduct(product.Id, out It.Ref<ProductModel>.IsAny, out It.Ref<string>.IsAny))
                .Callback(new OutProductCallback((Guid _, out ProductModel found, out string error) => { found = product; error = null; }))
                .Returns(true);

            return product;
        }

        private PublicApiRequestInfo AddClient(ProductModel product, string keyName, string collectorName = "No name")
        {
            var key = new AccessKeyModel(Guid.NewGuid(), product.Id).Update(new AccessKeyUpdate(Guid.NewGuid(), KeyState.Active) { DisplayName = keyName });
            _keys[key.Id] = key;

            return new PublicApiRequestInfo { Product = product, Key = key, CollectorName = collectorName, RemoteIP = "10.0.0.1" }.Init();
        }


        // The reported case: the key is deleted and its four sensors are removed from the tree.
        // They used to be created again on the next minute tick, with new ids.
        [Fact]
        public void DeletedKey_ItsNodeIsRetired_AndNothingRebuildsItsSensors()
        {
            var sensors = CreateSensors();
            var caller = AddClient(AddProduct("Product"), "X");

            var node = sensors[caller];
            Assert.NotNull(node);
            Assert.Equal(4, ClientSensors().Count);

            _keys.Remove(caller.Key.Id);
            sensors.RetireKey(caller.Product.Id, caller.Key.Id); // at once, on the key's deletion
            sensors.RetireDeadClients(); // and on every statistics tick after it
            sensors.RetireKey(caller.Product.Id, caller.Key.Id); // a late visitor of the same key: nothing changes
            sensors.RetireDeadClients();

            Assert.Null(sensors[caller]); // a straggler request builds nothing
            Assert.Equal(4, ClientSensors().Count);
            Assert.All(node.SensorPaths, path => Assert.True(sensors.IsRetired(path)));
            Assert.False(sensors.IsRetired($"{ClientStatisticsSensors.ClientsRoot}/{ClientStatisticsSensors.TotalGroup}/{WebRequestNode.RecvBytesNode}"));
        }


        // The collector runs every sensor path through DefaultPrototype.BuildPath, which
        // splits each part on '/' and drops the empty and the whitespace-only segments, so a
        // client name like "svc/" or "a//b" sends its values under ".../svc" and ".../a/b" —
        // never under the raw telemetry path "Product/X/svc/". The node is keyed by the
        // form the collector sends: keyed by the raw one, the retirement would let the
        // values through, and the four sensors would be re-created after their removal.
        [Theory]
        [InlineData("svc/", "svc")]
        [InlineData("/svc", "svc")]
        [InlineData("a//b", "a/b")]
        [InlineData("a/ /b", "a/b")]
        public void CollectorNameTheCollectorNormalizes_TheRetiredNodeCoversThePathsItSends(string collectorName, string sentName)
        {
            var sensors = CreateSensors();
            var caller = AddClient(AddProduct("Product"), "X", collectorName);

            var node = sensors[caller];
            Assert.NotNull(node);
            _keys.Remove(caller.Key.Id);
            sensors.RetireDeadClients();

            var sentPath = $"{ClientStatisticsSensors.ClientsRoot}/Product/X/{sentName}/{WebRequestNode.RecvBytesNode}";

            Assert.Contains(sentPath, node.SensorPaths);
            Assert.True(sensors.IsRetired(sentPath)); // what the collector puts on a value
            Assert.Empty(sensors.WithoutRetired(new List<IntSensorValue> { new() { Path = sentPath } }));
        }


        // The deletion retires the nodes of that key alone: the other clients' nodes are not
        // asked of the tree, and stay as they are.
        [Fact]
        public void DeletedKey_RetireKey_LeavesTheOtherKeysNodesAlone()
        {
            var sensors = CreateSensors();
            var product = AddProduct("Product");
            var deleted = AddClient(product, "X");
            var live = AddClient(product, "Y", "Collector B");

            var deletedNode = sensors[deleted];
            var liveNode = sensors[live];

            _keys.Remove(deleted.Key.Id);
            sensors.RetireKey(product.Id, deleted.Key.Id);

            Assert.All(deletedNode.SensorPaths, path => Assert.True(sensors.IsRetired(path)));
            Assert.All(liveNode.SensorPaths, path => Assert.False(sensors.IsRetired(path)));
            Assert.Same(liveNode, sensors[live]);
        }


        // A retirement that comes late for a node whose path a new key has taken over (a
        // sweep working on a snapshot taken before) finds another client's node there and
        // leaves it alone: the new key's counting goes on.
        [Fact]
        public void DeletedKey_RetireKeyRepeatedAfterANewKeyTookThePathOver_ChangesNothing()
        {
            var sensors = CreateSensors();
            var product = AddProduct("Product");
            var deleted = AddClient(product, "X");

            var node = sensors[deleted];
            _keys.Remove(deleted.Key.Id);
            sensors.RetireKey(product.Id, deleted.Key.Id);

            var created = AddClient(product, "X");
            Assert.Same(node, sensors[created]);

            sensors.RetireKey(product.Id, deleted.Key.Id);

            Assert.Same(node, sensors[created]);
            Assert.All(node.SensorPaths, path => Assert.False(sensors.IsRetired(path)));
        }


        // The request of a key that dies while its node is built must not retire a node that
        // another client built on the same path in the meantime: that client is live.
        [Fact]
        public void KeyDyingWhileItsNodeIsBuilt_ANodeBuiltOnThePathByAnotherClientIsNotRetired()
        {
            var sensors = CreateSensors();
            var product = AddProduct("Product");
            var dying = AddClient(product, "X");
            var live = AddClient(product, "X"); // the same path, another key
            var lookupsOfTheDyingKey = 0;

            // The dying key is live at its request's first check, which is when the other
            // client's request builds its node on the same path; dead at the second.
            _cache.Setup(c => c.GetAccessKey(It.IsAny<Guid>())).Returns((Guid id) =>
            {
                if (id == dying.Key.Id && lookupsOfTheDyingKey++ == 0)
                {
                    Assert.NotNull(sensors[live]);
                    return dying.Key;
                }

                return id == dying.Key.Id ? null : live.Key;
            });

            Assert.Null(sensors[dying]);

            Assert.Equal(4, ClientSensors().Count);
            Assert.All(ClientSensors(), path => Assert.False(sensors.IsRetired(path)));
        }


        [Fact]
        public void LiveKey_KeepsItsNode()
        {
            var sensors = CreateSensors();
            var caller = AddClient(AddProduct("Product"), "X");

            var node = sensors[caller];
            sensors.RetireDeadClients();

            Assert.Same(node, sensors[caller]);
            Assert.Equal(4, ClientSensors().Count);
            Assert.All(node.SensorPaths, path => Assert.False(sensors.IsRetired(path)));
        }


        // Existence, not validity: a blocked key can be unblocked and an expired one extended.
        [Theory]
        [InlineData(KeyState.Blocked)]
        [InlineData(KeyState.Expired)]
        public void KeyThatIsNotValidButExists_KeepsItsNode(KeyState state)
        {
            var sensors = CreateSensors();
            var caller = AddClient(AddProduct("Product"), "X");

            var node = sensors[caller];
            caller.Key.Update(new AccessKeyUpdate(caller.Key.Id, state));
            sensors.RetireDeadClients();

            Assert.Same(node, sensors[caller]);
            Assert.All(node.SensorPaths, path => Assert.False(sensors.IsRetired(path)));
        }


        // A request of a key that is already gone (resolved before the deletion, counted after
        // it) is counted in the total only.
        [Fact]
        public void RequestOfADeletedKey_BuildsNoNode()
        {
            var sensors = CreateSensors();
            var caller = AddClient(AddProduct("Product"), "X");
            _keys.Remove(caller.Key.Id);

            Assert.Null(sensors[caller]);
            Assert.Empty(ClientSensors());
        }


        // The same retirement from several threads at once (the key's deletion, the sweeps
        // working on snapshots taken before it, the request that built the node and found
        // its key gone): a node once retired stays retired.
        [Fact]
        public void DeletedKey_RetiredFromSeveralThreadsAtOnce_StaysRetired()
        {
            var sensors = CreateSensors();
            var caller = AddClient(AddProduct("Product"), "X");
            var node = sensors[caller];
            _keys.Remove(caller.Key.Id);

            for (var round = 0; round < 200; round++)
            {
                Parallel.For(0, 8, i =>
                {
                    if (i % 2 == 0)
                        sensors.RetireKey(caller.Product.Id, caller.Key.Id);
                    else
                        sensors.RetireDeadClients();
                });

                Assert.Null(sensors[caller]);
                Assert.All(node.SensorPaths, path => Assert.True(sensors.IsRetired(path)));
            }
        }


        // A key created under the deleted one's name, counted while that deletion is still
        // being retired from several threads: its node ends up live, and nothing of it is
        // dropped.
        [Fact]
        public void NewKeyUnderADeletedOnesName_CountedWhileTheDeletionIsRetired_EndsUpLive()
        {
            var sensors = CreateSensors();
            var product = AddProduct("Product");
            var deleted = AddClient(product, "X");
            var node = sensors[deleted];
            _keys.Remove(deleted.Key.Id);
            var created = AddClient(product, "X");

            Parallel.For(0, 8, i =>
            {
                for (var n = 0; n < 300; n++)
                {
                    if (i % 2 == 0)
                        sensors.RetireKey(product.Id, deleted.Key.Id);
                    else if (i % 4 == 1)
                        sensors.RetireDeadClients();
                    else
                        Assert.Same(node, sensors[created]);
                }
            });

            sensors.RetireDeadClients();

            Assert.Same(node, sensors[created]);
            Assert.Equal(4, ClientSensors().Count);
            Assert.All(node.SensorPaths, path => Assert.False(sensors.IsRetired(path)));
        }


        // The key dies between a request's first check and its add: the node is retired by that
        // same request, not left to the next sweep.
        [Fact]
        public void KeyDyingWhileItsNodeIsBuilt_TheNodeIsRetiredAtOnce()
        {
            var sensors = CreateSensors();
            var caller = AddClient(AddProduct("Product"), "X");

            _cache.SetupSequence(c => c.GetAccessKey(caller.Key.Id))
                .Returns(caller.Key)
                .Returns((AccessKeyModel)null);

            Assert.Null(sensors[caller]);

            Assert.Equal(4, ClientSensors().Count);
            Assert.All(ClientSensors(), path => Assert.True(sensors.IsRetired(path)));
        }


        // The narrow race of the miss-to-add step: a request of a new key has missed both
        // maps and is stalled inside its liveness check, while a deleted key's request — its
        // own check passed before the deletion lands between the two — builds a node on the
        // same path and retires it. The stalled request then builds its own node there:
        // without the cleanup under the gate, the path would sit in both maps at once, every
        // later request would find the live node, no revival would ever run, and the live
        // key's counts would be dropped until the restart.
        [Fact]
        public async Task NewKeyStalledBetweenTheLookupsAndItsAdd_OfAPathADeletedKeyRetires_IsNotLeftDropped()
        {
            var sensors = CreateSensors();
            var product = AddProduct("Product");
            var deleted = AddClient(product, "X");
            var created = AddClient(product, "X"); // the same path, another key

            var stalled = new ManualResetEventSlim();
            var stalledMayGo = new ManualResetEventSlim();
            var deletedKeyLookups = 0;
            var createdKeyLookups = 0;

            _cache.Setup(c => c.GetAccessKey(It.IsAny<Guid>())).Returns((Guid id) =>
            {
                // The deleted key's request: live at its first check, dead at its second
                // (the deletion lands between the two).
                if (id == deleted.Key.Id)
                    return ++deletedKeyLookups == 2 ? null : deleted.Key;

                // The new key's request: its first check — after it has missed both maps —
                // waits until the deleted key's request has built and retired its node.
                if (id == created.Key.Id && ++createdKeyLookups == 1)
                {
                    stalled.Set();
                    stalledMayGo.Wait(TimeSpan.FromSeconds(10));
                }

                return _keys.GetValueOrDefault(id);
            });

            var createdNode = Task.Run(() => sensors[created]);
            Assert.True(stalled.Wait(TimeSpan.FromSeconds(10)));

            Assert.Null(sensors[deleted]); // builds a node on the path, finds its key gone, retires it

            stalledMayGo.Set();
            var node = await createdNode;

            Assert.NotNull(node);
            Assert.All(node.SensorPaths, path => Assert.False(sensors.IsRetired(path)));
            Assert.Same(node, sensors[created]); // the later requests find the live node, and it counts
        }


        // A key created under the name of a deleted one counts under the same path. The
        // collector still holds the retired sensors there, so the new key takes them over:
        // a node built on an occupied path would only be handed the same instances.
        [Fact]
        public void NewKeyUnderTheNameOfADeletedOne_TakesTheRetiredNodeOver()
        {
            var sensors = CreateSensors();
            var product = AddProduct("Product");
            var deleted = AddClient(product, "X");

            var node = sensors[deleted];
            _keys.Remove(deleted.Key.Id);
            sensors.RetireDeadClients();

            var created = AddClient(product, "X");

            Assert.Same(node, sensors[created]);
            Assert.Equal(4, ClientSensors().Count);
            Assert.All(node.SensorPaths, path => Assert.False(sensors.IsRetired(path)));

            sensors.RetireDeadClients();
            Assert.Same(node, sensors[created]); // the new key is live: its node stays
        }


        // A renamed key counts under its new name from its next request on; the node under the
        // old name is left with nothing to count and is retired like a deleted key's.
        [Fact]
        public void RenamedKey_TheNodeUnderTheOldNameIsRetired()
        {
            var sensors = CreateSensors();
            var caller = AddClient(AddProduct("Product"), "X");

            var oldNode = sensors[caller];
            caller.Key.Update(new AccessKeyUpdate(caller.Key.Id, KeyState.Active) { DisplayName = "Y" });
            var renamed = new PublicApiRequestInfo { Product = caller.Product, Key = caller.Key, CollectorName = caller.CollectorName, RemoteIP = caller.RemoteIP }.Init();

            var newNode = sensors[renamed];

            Assert.NotSame(oldNode, newNode);
            Assert.Equal(8, ClientSensors().Count);

            sensors.RetireDeadClients();

            Assert.All(oldNode.SensorPaths, path => Assert.True(sensors.IsRetired(path)));
            Assert.All(newNode.SensorPaths, path => Assert.False(sensors.IsRetired(path)));
        }


        // The names a key no longer has must not bring its retired node back. A session (a
        // directive push, the hello response) or a straggler request that still holds the
        // names the key had before the rename asks with the OLD PublicApiRequestInfo: its
        // ids resolve, but its path is the old one, and that mismatch is what the sweep
        // retired the node by. The old path stays retired, and no takeover line is logged.
        [Fact]
        public void RenamedKey_AStaleCallerOfTheOldName_DoesNotReviveTheRetiredNode()
        {
            var sensors = CreateSensors();
            var caller = AddClient(AddProduct("Product"), "X");

            var oldNode = sensors[caller];
            caller.Key.Update(new AccessKeyUpdate(caller.Key.Id, KeyState.Active) { DisplayName = "Y" });
            sensors.RetireDeadClients(); // the names no longer build the old path: retired

            var memory = new MemoryTarget { Layout = "${message}" };
            var previous = LogManager.Configuration;
            LogManager.Setup().LoadConfiguration(cfg => cfg.ForLogger().WriteTo(memory));

            try
            {
                Assert.Null(sensors[caller]); // the stale caller, its TelemetryPath still the old one
            }
            finally
            {
                LogManager.Configuration = previous;
            }

            Assert.All(oldNode.SensorPaths, path => Assert.True(sensors.IsRetired(path)));
            Assert.DoesNotContain(memory.Logs, line => line.Contains("Client statistics node"));
            Assert.Equal(4, ClientSensors().Count); // nothing was built on the old path
        }


        // Removing a product removes its keys: the same retirement, through the key.
        [Fact]
        public void RemovedProduct_ItsClientsAreRetired()
        {
            var sensors = CreateSensors();
            var caller = AddClient(AddProduct("Product"), "X");

            var node = sensors[caller];
            _cache.Setup(c => c.TryGetRootProduct(caller.Product.Id, out It.Ref<ProductModel>.IsAny, out It.Ref<string>.IsAny)).Returns(false);

            sensors.RetireDeadClients();

            Assert.Null(sensors[caller]);
            Assert.All(node.SensorPaths, path => Assert.True(sensors.IsRetired(path)));
        }


        // What the wrapper hands to the tree: not the values of a retired node (each of them
        // would create its sensor again) and not the registration such a sensor queues when
        // the collector restarts.
        [Fact]
        public void WithoutRetired_DropsTheValuesAndRegistrationsOfARetiredNode()
        {
            var sensors = CreateSensors();
            var product = AddProduct("Product");
            var deleted = AddClient(product, "X");
            var live = AddClient(product, "Y");

            var retiredNode = sensors[deleted];
            var liveNode = sensors[live];
            _keys.Remove(deleted.Key.Id);
            sensors.RetireDeadClients();

            var totalPath = $"{ClientStatisticsSensors.ClientsRoot}/{ClientStatisticsSensors.TotalGroup}/{WebRequestNode.RecvBytesNode}";
            const string otherSensor = "System/CPU";

            var values = new List<IntSensorValue>
            {
                new() { Path = retiredNode.SensorPaths[0] },
                new() { Path = liveNode.SensorPaths[0] },
                new() { Path = totalPath },
                new() { Path = otherSensor },
            };

            var commands = new List<CommandRequestBase>
            {
                new AddOrUpdateSensorRequest { Path = retiredNode.SensorPaths[1] },
                new AddOrUpdateSensorRequest { Path = liveNode.SensorPaths[1] },
            };

            Assert.Equal(new[] { liveNode.SensorPaths[0], totalPath, otherSensor }, sensors.WithoutRetired(values).Select(value => value.Path));
            Assert.Equal(new[] { liveNode.SensorPaths[1] }, sensors.WithoutRetired(commands).Select(command => command.Path));
        }


        [Fact]
        public void WithoutRetired_NothingIsRetired_ThePackageIsHandedOverAsItIs()
        {
            var sensors = CreateSensors();
            var values = new List<IntSensorValue> { new() { Path = "Clients/Product/X/No name/Traffic In" } };

            Assert.Same(values, sensors.WithoutRetired(values));
        }
    }
}
