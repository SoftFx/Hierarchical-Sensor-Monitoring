using System;
using System.Collections.Concurrent;
using HSMDataCollector.Core;
using HSMDataCollector.Options;
using HSMDataCollector.PublicInterface;
using HSMServer.Authentication;

namespace HSMServer.BackgroundServices;

// The registry of per-slot usage nodes plus the aggregate authentication-
// failures counter (#1402) — the ClientStatisticsSensors pattern. Nodes are
// created lazily keyed by the SLOT: the path-safe "<login segment>/<token
// name>" the tree shows (#2246, ADR-0028). A slot with no live token moves
// to the TOMBSTONE map instead of being forgotten (see EvictDeadTokens), and
// a request for a tombstoned slot brings it back (see Revive) — a name is
// unique among the owner's LIVE tokens only, so a freed name may be taken
// again at once and continues in the same subtree.
internal sealed class ApiTokenUsageSensors : IApiTokenUsageMonitor
{
    private const string AuthFailuresNode = "Authentication failures";

    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    private readonly ConcurrentDictionary<string, ApiTokenUsageNode> _nodes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ApiTokenUsageNode> _tombstones = new(StringComparer.Ordinal);

    // One "values dropped" trace per slot per eviction epoch (cleared on
    // the collector-restart reset and on revival), not per dropped request.
    private readonly ConcurrentDictionary<string, byte> _dropLogOnce = new(StringComparer.Ordinal);

    // Serializes every transition of a node between the live registry and
    // the tombstones — the sweep's eviction and anti-resurrection re-stop,
    // the revival, the collector-restart reset — together with the sensor
    // stops and re-initializations those transitions perform. The request
    // path's lookup of a LIVE slot takes no lock (see NodeFor); only a
    // request for a tombstoned slot waits here, and only for the sweep's
    // stop of that slot to finish.
    private readonly object _lifecycleLock = new();

    // Whether a tombstoned slot may be brought back: only while the collector
    // is RUNNING. A revival re-initializes sensor instances, and the
    // collector's Stop and its Start sweep do the same to EVERY registered
    // instance (the tombstoned ones too) without this registry's lock — and
    // the scheduler leaves the winner of a Start racing a StopAsync on one
    // handle undefined (ScheduledTaskHandle: the send loop may survive the
    // stop). The wrapper suspends revival before the collector's Stop and
    // resumes it after its Start; the registry starts suspended, since it is
    // built around a collector that is not running yet. Outside the window a
    // request for a tombstoned slot is dropped with the usual trace: the
    // tombstone stays, and the first request after the restart brings the
    // slot back. Guarded by _lifecycleLock, so a revival in progress finishes
    // its re-initialization before the suspension lands.
    private bool _revivalAllowed;

    private readonly IDataCollector _collector;

    // The aggregate counter is created eagerly: unlike per-slot nodes it
    // belongs to no token, so there is no first-use moment to wait for.
    // It carries no retention options deliberately — permanent by design,
    // unlike the per-token sensors. The wording is honest about what a 401
    // on a measured path can be: a bad or missing token credential, or a
    // browser session reaching a token-only endpoint.
    private readonly IInstantValueSensor<double> _authFailures;


    public ApiTokenUsageSensors(IDataCollector collector)
    {
        _collector = collector;

        _authFailures = collector.CreateRateSensor($"{ApiTokenUsageNode.TokenUsageRoot}/{AuthFailuresNode}", new RateSensorOptions
        {
            Alerts = [],
            EnableForGrafana = false,
            Description = "Requests to /api/v1 or /mcp rejected with 401 — a missing or invalid token credential (or a browser session on a token-only endpoint); no token to attribute them to.",
        });
    }

    // No Enabled here, deliberately: the gate lives on the DI adapter
    // (MonitoringGate, the live MonitoringOptions value) — the raw registry
    // is always on, so it implements only the add-surface. The gate half of
    // the interface (IApiTokenUsageGate) routes every Enabled reader to the
    // adapter at compile time.


    public void AddRestRequest(string ownerLogin, Guid ownerUserId, string tokenName, double durationMs)
    {
        var node = NodeFor(ownerLogin, ownerUserId, tokenName);

        if (node?.AddRestRequest(ownerUserId, durationMs) != true)
            LogDroppedValues(ownerUserId, ownerLogin, tokenName);
    }

    public void AddMcpRequest(string ownerLogin, Guid ownerUserId, string tokenName, double durationMs)
    {
        var node = NodeFor(ownerLogin, ownerUserId, tokenName);

        if (node?.AddMcpRequest(ownerUserId, durationMs) != true)
            LogDroppedValues(ownerUserId, ownerLogin, tokenName);
    }

    public void AddAuthenticationFailure() => _authFailures.AddValue(1);


    // The collector lifecycle hooks of the wrapper (DataCollectorWrapper.Stop /
    // Start / Dispose); see _revivalAllowed. Taking the lock makes each call
    // wait for a revival holding it, so the collector's Stop never meets a
    // half-re-initialized sensor.
    internal void SuspendRevival()
    {
        lock (_lifecycleLock)
            _revivalAllowed = false;
    }

    internal void ResumeRevival()
    {
        lock (_lifecycleLock)
            _revivalAllowed = true;
    }


    // The eviction half of retention: rate sensors are monitoring sensors
    // posting a 0 every minute forever, so a dead slot's subtree never goes
    // IDLE and SelfDestroy alone cannot retire it. The periodic sweep asks
    // the COMPOSED slot predicate (TokenUsageLiveness: a live token with
    // that name AND the owner still exists — record liveness alone says
    // nothing about the owner, and owner deletion invalidates the credential
    // without touching the token row). A slot is kept while ANY owner that
    // routed to it is live under the predicate (two owners whose login
    // segments coincide — a tag collision, see ApiTokenUsageNode.LoginSegment
    // — may share a slot). A dead slot moves to the TOMBSTONES and its
    // sensors are stopped; the server's self-destroy sweep then retires the
    // idle sensors after the retention window.
    //
    // The tombstones exist because the collector never un-registers a
    // disposed sensor, and a collector RESTART (the self-monitoring toggle)
    // re-initializes every registered one — resurrecting the stopped send
    // loops. Every sweep re-stops the tombstoned instances (the sensor-level
    // stop is idempotent), killing any resurrection within one tick, and
    // NodeFor hands a tombstoned slot to Revive rather than building a fresh
    // node on the occupied path: the storage's path dedup would hand that
    // node the DEAD sensors back and silently drop every value.
    //
    // ORDERING: the tombstone claim goes in BEFORE the node leaves _nodes.
    // Remove-first would leave a window where the key is in NEITHER map, and
    // the lock-free half of NodeFor (which takes no lock) could land a fresh
    // node on the occupied path there — poisoned by the storage's path dedup.
    // Claim-first makes NodeFor's post-check observe the tombstone and route
    // the request through Revive, which discards the stray. Every transition
    // runs under _lifecycleLock (see the field), so a revival can never
    // re-initialize a node the sweep is still stopping, and the re-stop pass
    // can never stop a node a revival just brought back: both read the maps
    // under the same lock. Per-node isolation, predicate included: one throw
    // retries next tick. The tombstones live for the process lifetime: the
    // collector never frees the paths, so an expired tombstone would re-open
    // the occupied-path hole, not close a leak (the map is bounded by the
    // names ever used and resets on restart). The re-stop pass therefore
    // costs O(tombstones) per tick, forever, on the statistics thread — each
    // stop a cheap no-op on an unscheduled handle, so it stays trivial at any
    // realistic token count, but the cost grows with names-ever-used, not
    // with live tokens (#1403 review).
    public void EvictDeadTokens(Func<Guid, string, bool> slotIsLive)
    {
        foreach (var (key, node) in _nodes)
        {
            try
            {
                var live = false;

                foreach (var owner in node.Owners)
                    if (slotIsLive(owner, node.TokenName))
                    {
                        live = true;
                        break;
                    }

                if (live)
                    continue;

                lock (_lifecycleLock)
                {
                    // The enumerated node may be stale by now (the restart
                    // reset cleared it, a revival replaced it): only the node
                    // the registry holds for the key is judged and evicted;
                    // its successor is judged on the next tick.
                    if (!_nodes.TryGetValue(key, out var current) || !ReferenceEquals(current, node))
                        continue;

                    // Claim the id FIRST — see ORDERING above.
                    _tombstones.TryAdd(key, node);
                    _nodes.TryRemove(key, out _);

                    node.Evict();

                    // Tombstoning is reversible now (Revive) but still the
                    // end of a slot's life as far as this tick knows — the
                    // step is auditable at Info, not just the Warn on failure.
                    Logger.Info("API-token usage subtree evicted (no live token holds the name): {0}", node.TokenKey);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "API-token usage node eviction failed for {0}", node.TokenKey);
            }
        }

        foreach (var (key, tombstone) in _tombstones)
        {
            try
            {
                lock (_lifecycleLock)
                {
                    // Membership under the lock: a tombstone revived
                    // concurrently has left the map, and re-stopping it would
                    // kill the sensors the revival just brought back.
                    if (_tombstones.TryGetValue(key, out var current) && ReferenceEquals(current, tombstone))
                        current.StopSensors();
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "API-token usage tombstone re-stop failed for {0}", tombstone.TokenKey);
            }
        }
    }


    // Internal for the tests: registering a slot and adding its first value
    // are two steps of one request, and the window between them is what the
    // owner seeding of the node closes (see ApiTokenUsageNode._owners).
    internal ApiTokenUsageNode NodeFor(string ownerLogin, Guid ownerUserId, string tokenName)
    {
        // A stored name is path-safe by the create-time rules — except on a
        // row whose boot migration write failed: its Name is still the
        // pre-name free text, which never went through them. That text does
        // not become a path segment (the tree must not grow levels or a
        // service node from a note); the slot is refused with a trace until
        // the next boot migrates the row.
        if (!ApiTokenNameRules.IsPathSafe(tokenName))
        {
            LogDroppedValues(ownerUserId, ownerLogin, tokenName);
            return null;
        }

        var segment = ApiTokenUsageNode.LoginSegment(ownerLogin, ownerUserId);
        var key = SlotKey(segment, tokenName);

        if (_tombstones.ContainsKey(key))
            return Revive(key);

        // The arg-based GetOrAdd: the closure-free factory keeps the hit
        // path (where ~all traffic lands) allocation-free. The creating
        // owner goes in with the node, so the sweep never sees a slot with
        // nobody to ask about.
        var node = _nodes.GetOrAdd(
            key,
            static (slot, arg) => new ApiTokenUsageNode(arg.Collector, arg.Segment, arg.TokenName, arg.Owner),
            (Collector: _collector, Segment: segment, TokenName: tokenName, Owner: ownerUserId));

        // The eviction race: the sweep can tombstone this slot between the
        // check above and the GetOrAdd — a fresh node then landed on the
        // OCCUPIED path and every value through it would be silently
        // dropped by the storage's dedup. Hand the slot to the locked path,
        // which discards the stray and brings the slot back for this request
        // (#1403 review). The sweep's claim-first ordering guarantees this
        // post-check observes a tombstone claimed before the node left
        // _nodes.
        if (_tombstones.ContainsKey(key))
            return Revive(key);

        return node;
    }

    // Brings a tombstoned slot back for the request that reached it. Only a
    // credential that AUTHENTICATED gets this far, and the name is unique
    // among the owner's live tokens: a request for a tombstoned slot means a
    // new live token took the freed name, and the slot's history continues
    // in the same subtree. The one exception — a request of the token that
    // died, still in flight across the eviction — costs one extra eviction
    // cycle: the next sweep finds no live token and tombstones the slot again
    // (a dead credential never authenticates, so nothing can keep a slot
    // alive that no live token holds).
    //
    // Under _lifecycleLock with the sweep's eviction: a node mid-eviction
    // (terminal flag set, sensors still stopping) must not be re-initialized
    // from under the stop — the revival waits for the stop to finish. And
    // only while revival is allowed (see _revivalAllowed): outside the
    // collector's running window the request is dropped and the tombstone
    // stays for the first request after the restart.
    private ApiTokenUsageNode Revive(string key)
    {
        lock (_lifecycleLock)
        {
            if (_tombstones.TryGetValue(key, out var tombstone))
            {
                if (!_revivalAllowed)
                    return null;

                // A fresh node the lock-free half of NodeFor may have put on
                // the occupied path while the sweep was evicting: never added
                // to, nothing to stop. Out before the tombstone goes in.
                if (_nodes.TryRemove(key, out var stray) && !ReferenceEquals(stray, tombstone))
                    stray.Evict();

                // The node is installed BEFORE the tombstone is released: a
                // lookup that found the key in NEITHER map would create a
                // fresh node on the occupied path (see NodeFor). Nothing
                // else moves the key under this lock, so the two maps name
                // exactly one node for it at every instant.
                _nodes[key] = tombstone;
                _tombstones.TryRemove(key, out _);

                // The drop trace is per eviction epoch: a value dropped while
                // the slot was dead must not mute the next genuine drop.
                _dropLogOnce.TryRemove(key, out _);

                tombstone.Revive();

                Logger.Info("API-token usage subtree revived (a live token holds the name again): {0}", tombstone.TokenKey);

                return tombstone;
            }

            // Revived by a concurrent request while this one waited for the
            // lock: the live node is back in the registry.
            if (_nodes.TryGetValue(key, out var revived))
                return revived;
        }

        // Neither tombstoned nor live — the caller drops the value with the
        // once-per-slot trace.
        return null;
    }

    // A collector restart invalidates every cached sensor instance: one
    // registered during the stopping phase is returned INERT and would be
    // cached forever by the node's ??= (permanent silent loss for that
    // slot/channel). Clearing the LIVE nodes lets each rebuild on its next
    // request; the tombstones stay — the occupied paths survive the restart.
    // The drop-log memory is cleared with them: a request racing the restart
    // can observe the (now evicted) node and plant a drop trace the restart
    // made moot — leaving it would permanently mute the once-per-slot warn
    // for the NEXT genuine drop (#1403 review). Each removal takes the
    // lifecycle lock so a revival cannot install a node between the
    // enumeration and the removal and have the reset evict it mid-revival.
    public void ResetLiveNodes()
    {
        foreach (var (key, _) in _nodes)
            lock (_lifecycleLock)
            {
                if (!_nodes.TryRemove(key, out var removed))
                    continue;

                removed.Evict();
                _dropLogOnce.TryRemove(key, out _);
            }
    }

    // CLAUDE.md invariant 8: dropped values leave a trace — once per slot
    // per eviction epoch, not once per dropped request. The wording covers
    // every cause of a refused value: a straggler of a dead token (a revoked
    // credential fails authentication, so at most in-flight requests reach
    // this path), an in-flight request holding a node a collector restart
    // just reset, a revival refused outside the collector's running window —
    // the token is not dead in those cases (#1403 review) — and a name that
    // is not path-safe (a row awaiting its boot migration).
    private void LogDroppedValues(Guid ownerUserId, string ownerLogin, string tokenName)
    {
        var key = SlotKey(ApiTokenUsageNode.LoginSegment(ownerLogin, ownerUserId), tokenName);

        if (_dropLogOnce.TryAdd(key, 0))
            Logger.Warn("Dropping token-usage values for slot {0} (no live node: dead slot, collector stopping or restarting, or a name that is not a safe tree path)", key);
    }

    private static string SlotKey(string loginSegment, string tokenName) => $"{loginSegment}/{tokenName}";
}
