using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HSMDataCollector.Core;
using HSMDataCollector.DefaultSensors;
using HSMDataCollector.Options;
using HSMDataCollector.PublicInterface;
using HSMServer.BackgroundServices;
using Moq;
using Xunit;

namespace HSMServer.Core.Tests.BackgroundServices
{
    // The eviction-and-revival state machine of the token-usage monitoring
    // (#1403 review: not a "thin composition" — the re-disposal regression
    // lived here, and this suite with a fake collector catches that class
    // directly; #2246 re-keyed it by the slot <login segment>/<token name>
    // and made a tombstone revivable). The collector is mocked; the created
    // sensor doubles carry the collector's ISensor (InitAsync / StartAsync /
    // StopAsync) AND IDisposable, exactly like the concrete monitoring
    // sensors — StopAsync is the eviction's FLUSHING stop, Dispose the
    // anti-resurrection re-stop, InitAsync + StartAsync the revival.
    public class ApiTokenUsageSensorsTests
    {
        private const string RestRateSuffix = "/REST/Request rate";
        private const string RestDurationSuffix = "/REST/Request duration";

        private readonly Guid _owner = Guid.NewGuid();

        private readonly Mock<IDataCollector> _collector = new();
        private readonly ConcurrentDictionary<string, SensorMocks> _created = new();


        // The lifecycle surfaces of one sensor double; exactly one of Rate / Bar is
        // set, by the factory that built it.
        private sealed record SensorMocks(Mock<IMonitoringRateSensor> Rate, Mock<IBarSensor<double>> Bar,
            Mock<IDisposable> Disposable, Mock<ISensor> Stoppable);


        public ApiTokenUsageSensorsTests()
        {
            _collector.Setup(c => c.CreateRateSensor(It.IsAny<string>(), It.IsAny<RateSensorOptions>()))
                .Returns((string path, RateSensorOptions _) => RateDouble(path).Object);

            _collector.Setup(c => c.CreateDoubleBarSensor(It.IsAny<string>(), It.IsAny<BarSensorOptions>()))
                .Returns((string path, BarSensorOptions _) => BarDouble(path).Object);
        }


        // The concrete monitoring sensors implement both IDisposable and the
        // collector's ISensor; the factory interfaces carry neither, so the
        // doubles bolt all of it on. Every lifecycle call completes at once, like
        // the real monitoring sensors' InitAsync/StartAsync do.
        private Mock<IMonitoringRateSensor> RateDouble(string path)
        {
            var rate = new Mock<IMonitoringRateSensor>();

            ArmLifecycle(new SensorMocks(rate, null, rate.As<IDisposable>(), rate.As<ISensor>()), path);

            return rate;
        }

        private Mock<IBarSensor<double>> BarDouble(string path)
        {
            var bar = new Mock<IBarSensor<double>>();

            ArmLifecycle(new SensorMocks(null, bar, bar.As<IDisposable>(), bar.As<ISensor>()), path);

            return bar;
        }

        private void ArmLifecycle(SensorMocks mocks, string path)
        {
            mocks.Stoppable.Setup(s => s.InitAsync()).Returns(new ValueTask<bool>(true));
            mocks.Stoppable.Setup(s => s.StartAsync()).Returns(new ValueTask<bool>(true));
            mocks.Stoppable.Setup(s => s.StopAsync()).Returns(default(ValueTask));

            _created[path] = mocks;
        }


        // The registry starts with revival suspended — it is built around a
        // collector that is not running yet; the fake collector here is
        // "running", so the test says so the way DataCollectorWrapper.Start does.
        private ApiTokenUsageSensors CreateSensors()
        {
            var sensors = new ApiTokenUsageSensors(_collector.Object);

            sensors.ResumeRevival();

            return sensors;
        }

        private SensorMocks RestRate() => _created.Single(pair => pair.Key.EndsWith(RestRateSuffix)).Value;

        private IEnumerable<SensorMocks> RestSensors() =>
            _created.Where(pair => pair.Key.EndsWith(RestRateSuffix) || pair.Key.EndsWith(RestDurationSuffix)).Select(pair => pair.Value);

        private void VerifyRestCreatedTimes(int times)
        {
            _collector.Verify(c => c.CreateRateSensor(It.Is<string>(p => p.EndsWith(RestRateSuffix)), It.IsAny<RateSensorOptions>()), Times.Exactly(times));
            _collector.Verify(c => c.CreateDoubleBarSensor(It.Is<string>(p => p.EndsWith(RestDurationSuffix)), It.IsAny<BarSensorOptions>()), Times.Exactly(times));
        }


        // #2246: the subtree is keyed by the owner's login segment and the
        // token's NAME — no GUID anywhere in the tree.
        [Fact]
        public void AddRestRequest_BuildsThePathUnderTheOwnersLoginAndTheTokensName()
        {
            var sensors = CreateSensors();

            sensors.AddRestRequest("ops.user", _owner, "ci runner", 1.0);

            Assert.Single(_created.Keys, path => path.EndsWith("API tokens/By owner/ops.user/ci runner/REST/Request rate"));
        }


        // #1403 review — the regression an earlier iteration of this PR
        // shipped: re-disposing a tombstone was a no-op (the node's _disposed
        // guard returned early and the sensor references were gone), so a
        // collector restart (the self-monitoring toggle) resurrected the dead
        // token's senders forever. The sweep's anti-resurrection pass must
        // re-STOP the instances on every tick — via Dispose, while the
        // eviction's OWN stop is exactly one flushing StopAsync.
        [Fact]
        public void Evict_EveryLaterSweep_RestopsTheTombstonedSensors()
        {
            var sensors = CreateSensors();

            sensors.AddRestRequest("ops.user", _owner, "ci", 1.0);
            sensors.EvictDeadTokens((_, _) => false); // evict + flush stop
            sensors.EvictDeadTokens((_, _) => false); // anti-resurrection pass
            sensors.EvictDeadTokens((_, _) => false); // and again

            foreach (var mocks in RestSensors())
            {
                // The eviction flushes: StopAsync exactly ONCE — a token
                // evicted seconds after serving traffic keeps its last bar
                // period of duration samples.
                mocks.Stoppable.Verify(s => s.StopAsync(), Times.Exactly(1));

                // 3 = the same sweep's tombstone pass and the two later
                // sweeps' anti-resurrection passes (nothing left to flush).
                mocks.Disposable.Verify(d => d.Dispose(), Times.Exactly(3));
            }
        }


        // The acceptance pin of #2246: a name is unique among LIVE tokens
        // only, so "revoke ci, create ci again" must continue in the SAME
        // subtree — the next request lands on LIVE sensors under the same
        // path: not dropped, and not on the stopped instances the collector
        // still holds there. Revival is the collector-restart transition on
        // the stopped instances (InitAsync + StartAsync), never a fresh
        // Create* on the occupied path (which the storage's dedup would
        // answer with the dead instances).
        [Fact]
        public void RevokedName_TakenByANewToken_LandsOnLiveSensorsUnderTheSamePath()
        {
            var sensors = CreateSensors();

            sensors.AddRestRequest("ops.user", _owner, "ci", 1.0);
            sensors.EvictDeadTokens((_, _) => false); // the old token was revoked: slot evicted

            sensors.AddRestRequest("ops.user", _owner, "ci", 2.0); // the NEW token "ci" makes a request

            // Same instances, brought back: each re-initialized exactly once, and the
            // value reached them (the rate sensor got its second sample).
            foreach (var mocks in RestSensors())
                mocks.Stoppable.Verify(s => s.InitAsync(), Times.Once);
            RestRate().Rate.Verify(s => s.AddValue(1), Times.Exactly(2));
            VerifyRestCreatedTimes(1);

            // A live sweep neither re-stops nor re-evicts the revived slot — the
            // anti-resurrection pass must not touch it, or every revival would
            // be undone within one tick.
            sensors.EvictDeadTokens((owner, name) => owner == _owner && name == "ci");
            sensors.EvictDeadTokens((owner, name) => owner == _owner && name == "ci");

            foreach (var mocks in RestSensors())
            {
                mocks.Stoppable.Verify(s => s.StopAsync(), Times.Exactly(1)); // the eviction's flush only
                mocks.Stoppable.Verify(s => s.InitAsync(), Times.Once);
                mocks.Disposable.Verify(d => d.Dispose(), Times.Exactly(1));  // the evicting sweep's re-stop only
            }

            // And the slot keeps receiving: still one creation per path.
            sensors.AddRestRequest("ops.user", _owner, "ci", 3.0);
            RestRate().Rate.Verify(s => s.AddValue(1), Times.Exactly(3));
            VerifyRestCreatedTimes(1);
        }


        // Rotation mints a fresh credential under the SAME name: the replacement's
        // first request finds the slot alive and simply adds to it — no second
        // creation on the path, no revival, no stop. The node and its history are
        // the rotated token's.
        [Fact]
        public void RotatedToken_KeepsTheNode_NoRecreationNoRevival()
        {
            var sensors = CreateSensors();

            sensors.AddRestRequest("ops.user", _owner, "ci", 1.0);   // the token
            sensors.AddRestRequest("ops.user", _owner, "ci", 2.0);   // its rotation: same login, same name
            sensors.AddMcpRequest("ops.user", _owner, "ci", 3.0);    // on the other channel too

            RestRate().Rate.Verify(s => s.AddValue(1), Times.Exactly(2));
            VerifyRestCreatedTimes(1);
            Assert.Single(_created.Keys, path => path.EndsWith("/MCP/Request rate"));

            foreach (var mocks in _created.Values.Where(m => m.Stoppable is not null))
            {
                mocks.Stoppable.Verify(s => s.InitAsync(), Times.Never);
                mocks.Stoppable.Verify(s => s.StopAsync(), Times.Never);
                mocks.Disposable.Verify(d => d.Dispose(), Times.Never);
            }
        }


        // The collector's Stop and its Start sweep re-initialize every REGISTERED
        // instance — the tombstoned ones too — without the registry's lock, and a
        // Start racing a StopAsync on one handle has an undefined winner. So a
        // request for a tombstoned slot is dropped while the collector is stopping
        // or starting, and brings the slot back on the first request after the
        // restart: the tombstone outlives the window.
        [Fact]
        public void Revival_IsRefusedWhileTheCollectorIsStoppingOrStarting_TheFirstRequestAfterTheRestartRevives()
        {
            var sensors = CreateSensors();

            sensors.AddRestRequest("ops.user", _owner, "ci", 1.0);
            sensors.EvictDeadTokens((_, _) => false);

            sensors.SuspendRevival();                              // DataCollectorWrapper.Stop
            sensors.AddRestRequest("ops.user", _owner, "ci", 2.0); // dropped with the trace, not revived
            sensors.EvictDeadTokens((_, _) => false);              // the sweep's re-stop still runs

            foreach (var mocks in RestSensors())
            {
                mocks.Stoppable.Verify(s => s.InitAsync(), Times.Never);
                mocks.Disposable.Verify(d => d.Dispose(), Times.Exactly(2)); // the evicting sweep + the sweep in the window
            }

            sensors.ResumeRevival();                               // DataCollectorWrapper.Start, after the collector's sweep
            sensors.AddRestRequest("ops.user", _owner, "ci", 3.0);

            foreach (var mocks in RestSensors())
                mocks.Stoppable.Verify(s => s.InitAsync(), Times.Once);
            RestRate().Rate.Verify(s => s.AddValue(1), Times.Exactly(2));
            VerifyRestCreatedTimes(1);
        }


        [Fact]
        public void Revival_WhileSuspendedFromTheStart_IsRefusedUntilResumed()
        {
            // The registry is born suspended: nothing may re-initialize sensors
            // around a collector that has not started yet.
            var sensors = new ApiTokenUsageSensors(_collector.Object);

            sensors.AddRestRequest("ops.user", _owner, "ci", 1.0);
            sensors.EvictDeadTokens((_, _) => false);
            sensors.AddRestRequest("ops.user", _owner, "ci", 2.0);

            foreach (var mocks in RestSensors())
                mocks.Stoppable.Verify(s => s.InitAsync(), Times.Never);
        }


        // The one caller that reaches a tombstoned slot without a live token
        // behind it: a request of the token that died, still in flight across
        // the eviction. It revives the slot for one tick; the next sweep finds
        // no live token and tombstones the slot again — flushing on the way out.
        [Fact]
        public void RevivedSlot_NoLiveToken_IsEvictedAgainByTheNextSweep()
        {
            var sensors = CreateSensors();

            sensors.AddRestRequest("ops.user", _owner, "ci", 1.0);
            sensors.EvictDeadTokens((_, _) => false);

            sensors.AddRestRequest("ops.user", _owner, "ci", 2.0); // the straggler: revives
            sensors.EvictDeadTokens((_, _) => false);               // still dead: evicted again
            sensors.EvictDeadTokens((_, _) => false);               // and re-stopped

            foreach (var mocks in RestSensors())
            {
                mocks.Stoppable.Verify(s => s.InitAsync(), Times.Once);
                mocks.Stoppable.Verify(s => s.StopAsync(), Times.Exactly(2)); // one flush per eviction
                mocks.Disposable.Verify(d => d.Dispose(), Times.Exactly(3));  // re-stops: sweep 1, sweep 2, sweep 3
            }

            VerifyRestCreatedTimes(1);
        }


        // #2247 review: "a b" and "a_b" spell one segment, and after the boot
        // migration every owner holds a "Token 1" — a slot keyed by the bare
        // spelling and the name summed two owners' usage into one subtree
        // under one of their logins. A rewritten login carries a tag of its
        // owner (ApiTokenUsageNode.LoginSegment): each owner's slot is their
        // own, and each is kept while their own token is live.
        [Fact]
        public void AlikeSpelledLogins_GetSubtreesOfTheirOwn_EachKeptWhileItsOwnTokenIsLive()
        {
            var sensors = CreateSensors();
            var otherOwner = Guid.NewGuid();

            sensors.AddRestRequest("a b", _owner, "Token 1", 1.0);
            sensors.AddRestRequest("a_b", otherOwner, "Token 1", 1.0);

            var rewritten = $"By owner/{ApiTokenUsageNode.LoginSegment("a b", _owner)}/Token 1/REST/Request rate";
            var keptWhole = $"By owner/{ApiTokenUsageNode.LoginSegment("a_b", otherOwner)}/Token 1/REST/Request rate";

            Assert.Equal(2, _created.Keys.Count(path => path.EndsWith("/REST/Request rate")));
            Assert.Contains("By owner/a_b~", rewritten);                            // rewritten: tagged with the owner
            Assert.EndsWith("By owner/a_b/Token 1/REST/Request rate", keptWhole);    // kept whole: no tag
            Assert.Contains(_created.Keys, path => path.EndsWith(rewritten));
            Assert.Contains(_created.Keys, path => path.EndsWith(keptWhole));

            // The first owner's token died: only their subtree goes.
            sensors.EvictDeadTokens((owner, _) => owner == otherOwner);

            RestRateUnder(rewritten).Stoppable.Verify(s => s.StopAsync(), Times.Once);
            RestRateUnder(keptWhole).Stoppable.Verify(s => s.StopAsync(), Times.Never);
        }

        // The tag is 48 bits of the owner id: two owners whose tags coincide
        // and whose logins spell alike share a segment, and so a slot — exactly
        // as they share a path (one node per path is a correctness requirement:
        // the storage dedups by path). The sweep keeps such a slot while ANY
        // of the owners is live under the predicate.
        [Fact]
        public void OwnersWhoseTagsCoincide_ShareASlot_KeptWhileAnyOfThemIsLive()
        {
            var sensors = CreateSensors();
            var first = Guid.Parse("1a2b3c4d-5e6f-0000-0000-000000000001");
            var second = Guid.Parse("1a2b3c4d-5e6f-0000-0000-000000000002"); // the same first 48 bits

            sensors.AddRestRequest("a b", first, "Token 1", 1.0);
            sensors.AddRestRequest("a/b", second, "Token 1", 1.0);

            Assert.Equal(ApiTokenUsageNode.LoginSegment("a b", first), ApiTokenUsageNode.LoginSegment("a/b", second));
            Assert.Single(_created.Keys, path => path.EndsWith("/REST/Request rate"));

            var live = new HashSet<Guid> { first, second };
            sensors.EvictDeadTokens((owner, _) => live.Contains(owner));
            RestRateUnder("Token 1/REST/Request rate").Stoppable.Verify(s => s.StopAsync(), Times.Never);

            // The first owner's token died; the second's is still live: kept.
            live.Remove(first);
            sensors.EvictDeadTokens((owner, _) => live.Contains(owner));
            RestRateUnder("Token 1/REST/Request rate").Stoppable.Verify(s => s.StopAsync(), Times.Never);

            // Nobody holds the name: evicted.
            live.Clear();
            sensors.EvictDeadTokens((owner, _) => live.Contains(owner));
            RestRateUnder("Token 1/REST/Request rate").Stoppable.Verify(s => s.StopAsync(), Times.Exactly(1));
        }


        // A name that is not a safe tree path only exists on a row whose boot
        // migration write failed (its Name is still the pre-name free text).
        // It never becomes a path segment: no node, no sensors, nothing
        // dropped silently (the once-per-slot trace is the registry's).
        [Theory]
        [InlineData("ci/deploy")]
        [InlineData("CORP\\svc-grafana")]
        [InlineData(".hidden")]
        [InlineData(".")]
        [InlineData("..")]
        [InlineData("")]
        [InlineData(null)]
        public void UnsafeName_IsRefused_NoNodeNoSensors(string name)
        {
            var sensors = CreateSensors();

            sensors.AddRestRequest("ops.user", _owner, name, 1.0);
            sensors.AddMcpRequest("ops.user", _owner, name, 1.0);

            Assert.DoesNotContain(_created.Keys, path => path.Contains("/By owner/"));
        }


        [Fact]
        public void LiveSlot_IsNeverEvicted()
        {
            var sensors = CreateSensors();

            sensors.AddMcpRequest("ops.user", _owner, "ci", 1.0);
            sensors.EvictDeadTokens((_, _) => true); // everyone live

            foreach (var mocks in _created.Where(pair => pair.Key.Contains("/MCP/")).Select(pair => pair.Value))
            {
                mocks.Disposable.Verify(d => d.Dispose(), Times.Never);
                mocks.Stoppable.Verify(s => s.StopAsync(), Times.Never);
                mocks.Stoppable.Verify(s => s.InitAsync(), Times.Never);
            }
        }


        // #2247 review: the sweep decides from the owners a slot remembers,
        // and a slot is registered before its first value is added. A sweep
        // in that window must find the creating owner already there — with
        // nobody to ask about, it evicted a brand-new slot of a live token,
        // dropped the first value and revived the slot on the next request.
        [Fact]
        public void ANewSlot_RemembersItsCreatorBeforeItsFirstValue_ASweepInBetweenKeepsIt()
        {
            var sensors = CreateSensors();
            var asked = new List<Guid>();

            var node = sensors.NodeFor("ops.user", _owner, "ci"); // the request thread, before its first value

            sensors.EvictDeadTokens((owner, name) =>
            {
                asked.Add(owner);

                return name == "ci" && owner == _owner;
            });

            Assert.Equal([_owner], asked);                 // the sweep had an owner to ask about
            Assert.True(node.AddRestRequest(_owner, 1.0));  // and the slot is still receivable
            VerifyRestCreatedTimes(1);
        }

        // The other side of the same window: nobody live holds the name, so
        // the slot IS evicted — the pending value is refused (the caller's
        // once-per-slot trace), never added to stopped sensors — and the next
        // request revives the slot, whose sensors were never created.
        [Fact]
        public void ANewSlot_OfADeadOwner_IsEvicted_ThePendingValueIsRefused_TheNextRequestRevives()
        {
            var sensors = CreateSensors();

            var node = sensors.NodeFor("ops.user", _owner, "ci");
            sensors.EvictDeadTokens((_, _) => false);

            Assert.False(node.AddRestRequest(_owner, 1.0));
            Assert.DoesNotContain(_created.Keys, path => path.Contains("/By owner/")); // nothing was created for a dead slot

            sensors.AddRestRequest("ops.user", _owner, "ci", 2.0);

            VerifyRestCreatedTimes(1); // fresh instances: the revival had nothing to re-initialize
            foreach (var mocks in RestSensors())
                mocks.Stoppable.Verify(s => s.InitAsync(), Times.Never);
        }


        // The model treats "CI" and "ci" as one name (one live token per name,
        // whatever its case), but the tree keys by the spelling: the re-created
        // name opens a subtree of its own — matching the token the tooltip
        // names — and the sweep, asking the exact spelling, retires the old one
        // instead of keeping it alive on the new token's behalf for ever.
        [Fact]
        public void RevokedCI_CreatedCi_OpensASiblingSubtree_AndTheOldSpellingRetires()
        {
            var sensors = CreateSensors();

            sensors.AddRestRequest("ops.user", _owner, "CI", 1.0); // the old token, since revoked
            sensors.AddRestRequest("ops.user", _owner, "ci", 2.0); // the re-created one: another spelling, another slot

            Assert.Equal(2, _created.Keys.Count(path => path.EndsWith("/REST/Request rate")));
            Assert.Contains(_created.Keys, path => path.EndsWith("By owner/ops.user/CI/REST/Request rate"));
            Assert.Contains(_created.Keys, path => path.EndsWith("By owner/ops.user/ci/REST/Request rate"));

            // The sweep's predicate compares spellings exactly — the way
            // TokenUsageLiveness asks (Ordinal).
            sensors.EvictDeadTokens((owner, name) => owner == _owner && name == "ci");

            RestRateOf("CI").Stoppable.Verify(s => s.StopAsync(), Times.Once);   // evicted: no live token is spelled "CI"
            RestRateOf("ci").Stoppable.Verify(s => s.StopAsync(), Times.Never);  // live: the token spelled "ci" routes here
        }


        private SensorMocks RestRateOf(string spelling) =>
            _created.Single(pair => pair.Key.EndsWith($"By owner/ops.user/{spelling}/REST/Request rate")).Value;

        private SensorMocks RestRateUnder(string pathSuffix) =>
            _created.Single(pair => pair.Key.EndsWith(pathSuffix)).Value;


        // A REST-only slot evicts and re-sweeps cleanly: the MCP pair was
        // never created, so the never-used channels must not fire the
        // not-stoppable diagnostic (a null sensor is nothing to stop) and
        // the used channel's sensors are still re-stopped every sweep.
        [Fact]
        public void SingleChannelSlot_EvictsCleanly_OnlyTheUsedChannelHasSensors()
        {
            var sensors = CreateSensors();

            sensors.AddRestRequest("ops.user", _owner, "ci", 1.0); // REST only
            sensors.EvictDeadTokens((_, _) => false);
            sensors.EvictDeadTokens((_, _) => false);

            // Only two sensors were ever created (the REST pair); the MCP
            // pair must not appear even now.
            Assert.Equal(2, RestSensors().Count());

            foreach (var mocks in RestSensors())
            {
                mocks.Stoppable.Verify(s => s.StopAsync(), Times.Exactly(1)); // the eviction flush
                mocks.Disposable.Verify(d => d.Dispose(), Times.Exactly(2)); // same-sweep + next sweep
            }
        }


        // The collector-restart heal (#1403 review): the reset clears
        // the LIVE nodes so each rebuilds on its next request — and the reset
        // must NOT tombstone: a tombstoned slot would wait for a revival,
        // which is the eviction semantics, not the restart semantics.
        [Fact]
        public void ResetLiveNodes_ClearsWithoutTombstoning_TheSlotRebuilds()
        {
            var sensors = CreateSensors();

            sensors.AddRestRequest("ops.user", _owner, "ci", 1.0);
            sensors.ResetLiveNodes();

            // The rebuild succeeds — the slot was NOT tombstoned.
            sensors.AddRestRequest("ops.user", _owner, "ci", 2.0);

            // Two distinct nodes were created (the restart semantics), each
            // with its own REST rate sensor: the rebuilt node got a fresh
            // instance, not a cached dead one — and no revival ran on the
            // restart path (the collector's own InitAsync covers registered
            // sensors).
            VerifyRestCreatedTimes(2);
            foreach (var mocks in RestSensors())
                mocks.Stoppable.Verify(s => s.InitAsync(), Times.Never);
        }


        // A tombstone survives the restart: the reset leaves it alone, and
        // only a request for the name brings it back.
        [Fact]
        public void ResetLiveNodes_LeavesTombstonesAlone()
        {
            var sensors = CreateSensors();

            sensors.AddRestRequest("ops.user", _owner, "ci", 1.0);
            sensors.EvictDeadTokens((_, _) => false);
            sensors.ResetLiveNodes();
            sensors.EvictDeadTokens((_, _) => false);

            foreach (var mocks in RestSensors())
                mocks.Stoppable.Verify(s => s.InitAsync(), Times.Never);

            sensors.AddRestRequest("ops.user", _owner, "ci", 2.0);

            foreach (var mocks in RestSensors())
                mocks.Stoppable.Verify(s => s.InitAsync(), Times.Once);
            VerifyRestCreatedTimes(1);
        }
    }


    // The eviction sweep's composed slot predicate (#2246, on the #1403
    // review's composition): record liveness alone says nothing about the
    // OWNER — deleting a user invalidates the credential without touching the
    // token row, which would leave an immortal subtree under a deleted login.
    // Pinned directly against mocks; the owner and the name ride the single
    // HasLiveTokenNamed lookup (no ApiTokenInfo projection on the sweep path).
    public class TokenUsageLivenessTests
    {
        private const string Name = "ci";


        [Fact]
        public void LiveNameWithDeletedOwner_IsDead()
        {
            var ownerId = Guid.NewGuid();
            var tokens = HealthyTokensWithLiveName(ownerId);
            var users = new Mock<HSMServer.Authentication.IUserManager>();
            users.Setup(u => u[ownerId]).Returns((HSMServer.Model.Authentication.User)null); // deleted

            Assert.False(TokenUsageLiveness.Compose(tokens.Object, users.Object)(ownerId, Name));
        }


        [Fact]
        public void LiveNameWithExistingOwner_IsLive()
        {
            var ownerId = Guid.NewGuid();
            var tokens = HealthyTokensWithLiveName(ownerId);
            var users = new Mock<HSMServer.Authentication.IUserManager>();
            users.Setup(u => u[ownerId]).Returns(new HSMServer.Model.Authentication.User("ops.user"));

            Assert.True(TokenUsageLiveness.Compose(tokens.Object, users.Object)(ownerId, Name));
        }


        // A name no live token of the owner holds any more (revoked, rotated
        // away, invalidated): the slot is dead — the row may still exist.
        [Fact]
        public void NameHeldByNoLiveToken_IsDead_EvenWithAnExistingOwner()
        {
            var ownerId = Guid.NewGuid();
            var tokens = new Mock<HSMServer.Authentication.IApiTokenManager>();
            tokens.Setup(t => t.IsGenerationStateHealthy).Returns(true);
            tokens.Setup(t => t.HasLiveTokenNamed(ownerId, Name, It.IsAny<StringComparison>())).Returns(false);
            var users = new Mock<HSMServer.Authentication.IUserManager>();
            users.Setup(u => u[ownerId]).Returns(new HSMServer.Model.Authentication.User("ops.user"));

            Assert.False(TokenUsageLiveness.Compose(tokens.Object, users.Object)(ownerId, Name));
        }


        // The sweep asks with the EXACT spelling. The model compares names
        // case-insensitively — "CI" and "ci" are one name, so the re-created
        // token was accepted — but the slot is keyed by the spelling its path
        // shows. Asked the model's way, the old "CI" subtree would be kept
        // alive by the new "ci" token for as long as it lives, posting zeros
        // and never retiring.
        [Fact]
        public void TheSweepAsksWithTheExactSpelling_ACaseVariantDoesNotKeepTheOldSlotAlive()
        {
            var ownerId = Guid.NewGuid();
            var tokens = new Mock<HSMServer.Authentication.IApiTokenManager>();
            tokens.Setup(t => t.IsGenerationStateHealthy).Returns(true);
            tokens.Setup(t => t.HasLiveTokenNamed(ownerId, "CI", StringComparison.OrdinalIgnoreCase)).Returns(true);
            tokens.Setup(t => t.HasLiveTokenNamed(ownerId, "CI", StringComparison.Ordinal)).Returns(false);
            var users = new Mock<HSMServer.Authentication.IUserManager>();
            users.Setup(u => u[ownerId]).Returns(new HSMServer.Model.Authentication.User("ops.user"));

            Assert.False(TokenUsageLiveness.Compose(tokens.Object, users.Object)(ownerId, "CI"));
            tokens.Verify(t => t.HasLiveTokenNamed(ownerId, "CI", StringComparison.Ordinal), Times.Once);
            tokens.Verify(t => t.HasLiveTokenNamed(ownerId, "CI", StringComparison.OrdinalIgnoreCase), Times.Never);
        }


        // While the boot state is unproven the index answers "not live" for
        // EVERY token, and a tombstone is a stop of live sensors that nothing
        // but a request undoes — the sweep must ABSTAIN rather than read a
        // global can't-tell as per-slot death (#1403 review; unreachable
        // today: Initialize runs once, before the collector starts).
        [Fact]
        public void UnhealthyGenerationState_TheSweepAbstains_EvenForDeadSlots()
        {
            var ownerId = Guid.NewGuid();

            var tokens = new Mock<HSMServer.Authentication.IApiTokenManager>();
            tokens.Setup(t => t.IsGenerationStateHealthy).Returns(false);
            tokens.Setup(t => t.HasLiveTokenNamed(ownerId, Name, It.IsAny<StringComparison>())).Returns(false);

            var users = new Mock<HSMServer.Authentication.IUserManager>();

            Assert.True(TokenUsageLiveness.Compose(tokens.Object, users.Object)(ownerId, Name));
            tokens.Verify(t => t.HasLiveTokenNamed(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<StringComparison>()), Times.Never);
        }


        private static Mock<HSMServer.Authentication.IApiTokenManager> HealthyTokensWithLiveName(Guid ownerId)
        {
            var tokens = new Mock<HSMServer.Authentication.IApiTokenManager>();
            tokens.Setup(t => t.IsGenerationStateHealthy).Returns(true);
            tokens.Setup(t => t.HasLiveTokenNamed(ownerId, Name, It.IsAny<StringComparison>())).Returns(true);
            return tokens;
        }
    }
}
