using System;
using System.Collections.Generic;
using System.Linq;
using HSMDataCollector.Core;
using HSMDataCollector.Options;
using HSMDataCollector.PublicInterface;
using HSMSensorDataObjects.SensorRequests;

namespace HSMServer.BackgroundServices;

// The per-token node of the API-token usage monitoring (#1402): the request
// rate and the bar-aggregated duration of management-API access
// authenticated by ONE token SLOT — the owner's login plus the token's
// permanent name (#2246, ADR-0028) — split REST (/api/v1) vs MCP (/mcp).
// Created lazily by ApiTokenUsageSensors on the slot's first use, and each
// channel's sensor pair on THAT channel's first use — an unused slot (or an
// unused channel) adds no sensors.
//
// Keyed by <owner-login>/<token-name>, the path the tree shows. The name is
// permanent and unique among the owner's live tokens, so a slot is one
// subtree for every token that ever held the name: rotation keeps it, and a
// revoked token's name taken by a new one continues in it. The TokenId is
// never in the tree (the authentication lookup key management responses
// never disclose — ADR-0006), and the EntityId left it with the GUID paths
// it produced. The login is sanitized here, by the type that builds the
// path: logins are immutable in the product (User.Name is init-only; the
// update path never touches it), so the segment is stable by construction.
// Two logins that sanitize to one segment share a slot — exactly as they
// share a path — which is why the node remembers every owner that routed
// to it: the sweep keeps the slot while ANY of them holds a live token
// with the name. The per-slot subtrees sit under a dedicated "By owner"
// segment so no login can ever collide with the aggregate Authentication
// failures sensor.
//
// A sealed CLASS, not a record: it holds a lock and mutable sensor fields —
// compiler-generated structural equality would be meaningless here.
// Internal like every other type of the feature: the registry is the only
// consumer (the test suite reaches it through InternalsVisibleTo).
internal sealed class ApiTokenUsageNode
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    // The path root shared with the aggregate auth-failures sensor. Human-style
    // like the sibling "Clients" node — this is the operator-facing tree.
    public const string TokenUsageRoot = "API tokens";

    // Per-slot subtrees live one level below the root, under a dedicated
    // segment: no login — however sanitized — can collide with the aggregate
    // sensor's name at the root level.
    public const string PerTokenSegment = "By owner";

    private const string RestNode = "REST";
    private const string McpNode = "MCP";

    private const string RequestRateNode = "Request rate";
    private const string RequestDurationNode = "Request duration";

    // Sensors idle past the retention window are removed by the server's
    // self-destroy sweep, and history older than the history window is
    // dropped (the DatabaseSensorsStatistics precedent for explicit
    // retention).
    private static readonly TimeSpan RetentionPeriod = TimeSpan.FromDays(30);
    private static readonly TimeSpan HistoryPeriod = TimeSpan.FromDays(7);

    private readonly IDataCollector _collector;
    private readonly string _tokenKey;
    private readonly string _prefix;

    // One gate for both channels, covering the WHOLE Add* body — creation
    // AND the two value adds: each sensor must be created exactly once, and
    // the gate makes eviction TERMINAL for Add* in the strong sense — a
    // racing caller holding the node reference must never add into STOPPED
    // sensors (the value would accumulate unpublishable, which is silent
    // loss). Running the adds inside the gate closes that window completely:
    // an add either finishes before the eviction's stop (which flushes it)
    // or is refused by _disposed and traced by the caller. The adds are
    // in-memory accumulations on the sensors (an Interlocked sum for the
    // rate sensor, a short internal lock for the bar) with no I/O, so the
    // hold is microseconds (#1403 review). The eviction's sensor stops stay
    // OUTSIDE the gate, deliberately: they are sync-over-async and can wait
    // for an in-flight scheduled run, and request threads must not be
    // blocked by an eviction. The revival's re-initialization is the one
    // exception — see Revive.
    private readonly object _gate = new();

    private bool _disposed;

    // The owners whose requests reached this slot — guarded by _gate like
    // _disposed. The eviction predicate is asked per owner (a login segment
    // does not map back to one owner: see LoginSegment). Seeded with
    // the owner whose request created the slot: the node is visible to the
    // sweep the moment it is registered, and a sweep running before the
    // first value is added must already have an owner to ask — without one it
    // would evict a slot a live token has just started using, drop that first
    // value and revive the slot on the next request (#2247 review).
    // The second owner of a shared segment (a tag collision) joins with its
    // first value; a sweep in that gap drops that one value (refused, traced)
    // and the next request revives the slot.
    private readonly HashSet<Guid> _owners;

    // NOT nulled on disposal, deliberately: the sweep's anti-resurrection
    // pass re-stops THESE instances (see StopSensors), and a revival
    // re-initializes them (see Revive).
    private IInstantValueSensor<double> _restRate;
    private IBarSensor<double> _restDuration;
    private IInstantValueSensor<double> _mcpRate;
    private IBarSensor<double> _mcpDuration;


    public ApiTokenUsageNode(IDataCollector collector, string loginSegment, string tokenName, Guid ownerUserId)
    {
        _collector = collector;

        TokenName = tokenName;
        _tokenKey = $"{loginSegment}/{tokenName}";
        _prefix = UsagePath(loginSegment, tokenName);
        _owners = [ownerUserId];
    }


    // The log/display key (login/name) — carries no TokenId, so logs widen
    // nothing.
    internal string TokenKey => _tokenKey;

    // The name half of the slot, for the eviction sweep's liveness question.
    internal string TokenName { get; }


    // Where a token's usage lives in the tree: the folder the node builds its
    // sensors under, spelled by the type that owns the path. The profile's
    // tooltip promises the same location, and the rules test runs it through
    // the server's own path check — one speller, so none of them can drift.
    internal static string UsagePath(string loginSegment, string tokenName) =>
        $"{TokenUsageRoot}/{PerTokenSegment}/{loginSegment}/{tokenName}";


    // False = the value was dropped (the node is evicted): the caller logs
    // it once per slot (invariant 8 — no silent loss).
    public bool AddRestRequest(Guid ownerUserId, double durationMs)
    {
        lock (_gate)
        {
            if (_disposed)
                return false;

            _owners.Add(ownerUserId);

            var rate = _restRate ??= CreateRateSensor(RestNode,
                $"REST (/api/v1) requests authenticated by this token ({_tokenKey}).");
            var duration = _restDuration ??= CreateDurationSensor(RestNode,
                $"Server-side handling time of one REST (/api/v1) request authenticated by this token ({_tokenKey}).");

            // Inside the gate (see _gate): no add can land on stopped sensors.
            rate.AddValue(1);
            duration.AddValue(durationMs);
        }

        return true;
    }

    public bool AddMcpRequest(Guid ownerUserId, double durationMs)
    {
        lock (_gate)
        {
            if (_disposed)
                return false;

            _owners.Add(ownerUserId);

            var rate = _mcpRate ??= CreateRateSensor(McpNode,
                $"MCP (/mcp) requests authenticated by this token ({_tokenKey}).");
            var duration = _mcpDuration ??= CreateDurationSensor(McpNode,
                $"Server-side handling time of one MCP (/mcp) request authenticated by this token ({_tokenKey}).");

            // Inside the gate (see _gate): no add can land on stopped sensors.
            rate.AddValue(1);
            duration.AddValue(durationMs);
        }

        return true;
    }

    // A snapshot of the owners that routed here, for the eviction sweep.
    internal Guid[] Owners
    {
        get
        {
            lock (_gate)
                return [.. _owners];
        }
    }

    // Terminal for Add* (see _gate), and the FIRST stop of the sensors —
    // FLUSHING the partial bar (a slot evicted seconds after serving
    // traffic keeps its last samples). Named Evict, not Dispose,
    // deliberately: the node is NOT IDisposable — it releases nothing
    // (references survive on purpose), and CLAUDE.md's disposal rule must
    // not be misapplied to it.
    public void Evict()
    {
        IInstantValueSensor<double> restRate, mcpRate;
        IBarSensor<double> restDuration, mcpDuration;

        // One lock: set the terminal flag AND snapshot the four fields —
        // once _disposed is set no writer can touch them again (Add*
        // early-returns), so a second lock would guard nothing.
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;

            restRate = _restRate;
            restDuration = _restDuration;
            mcpRate = _mcpRate;
            mcpDuration = _mcpDuration;
        }

        // Stopping runs OUTSIDE _gate: the sensor stops are sync-over-async
        // and can wait for an in-flight scheduled run — request threads take
        // the same lock and must not be blocked by an eviction.
        StopSensor(restRate, flush: true);
        StopSensor(restDuration, flush: true);
        StopSensor(mcpRate, flush: true);
        StopSensor(mcpDuration, flush: true);
    }

    // The inverse of Evict: makes the node receivable again and brings its
    // stopped sensor instances back — the transition a collector RESTART
    // performs on every registered sensor (InitAsync, then StartAsync): the
    // send loop is re-scheduled on a new lifecycle epoch, the bar's
    // "last bar taken" state clears and the sensor re-registers on the
    // server. The collector never un-registers a path, so the stopped
    // instances still occupy this slot's paths and a fresh Create* call
    // would hand them back dead; re-initializing them is the only way the
    // path carries values again. Both steps are idempotent on a LIVE
    // instance (a second Start on a scheduled handle is a no-op), but NOT
    // against a concurrent stop: the scheduler leaves the winner of a Start
    // racing a StopAsync on one handle undefined (ScheduledTaskHandle). The
    // registry therefore revives only while the collector is running — see
    // ApiTokenUsageSensors.SuspendRevival/ResumeRevival.
    //
    // Under _gate, unlike the eviction's stops: a caller that already found
    // the node in the registry must not add between the flag reset and the
    // sensors being live — it waits here instead and then lands on live
    // sensors. The re-initialization is queue-and-schedule work with no
    // wait, so the hold is short.
    //
    // Only the registry calls this, serialized with eviction on its
    // lifecycle lock: re-initializing a node mid-eviction would leave the
    // slot's sensors running under a terminal flag.
    public void Revive()
    {
        lock (_gate)
        {
            if (!_disposed)
                return;

            _disposed = false;

            Reinitialize(_restRate);
            Reinitialize(_restDuration);
            Reinitialize(_mcpRate);
            Reinitialize(_mcpDuration);
        }
    }

    // Unconditional re-stop of the sensor instances — the anti-resurrection
    // half of retention: the collector never un-registers a disposed sensor,
    // and a collector RESTART (the self-monitoring toggle re-initializes
    // every registered sensor) restarts their send loops. The sensor-level
    // stop is genuinely idempotent, so every sweep re-runs this over the
    // tombstones and kills any resurrection within one tick. Note this is
    // NOT Evict: no _disposed early-return — that guard is what would turn
    // the sweep into a no-op. No flush here: anything to flush was flushed
    // by the Evict that preceded the tombstoning.
    public void StopSensors()
    {
        IInstantValueSensor<double> restRate, mcpRate;
        IBarSensor<double> restDuration, mcpDuration;

        lock (_gate)
        {
            restRate = _restRate;
            restDuration = _restDuration;
            mcpRate = _mcpRate;
            mcpDuration = _mcpDuration;
        }

        StopSensor(restRate, flush: false);
        StopSensor(restDuration, flush: false);
        StopSensor(mcpRate, flush: false);
        StopSensor(mcpDuration, flush: false);
    }

    // A login is free-form text and becomes a PATH SEGMENT (and reaches log
    // lines and sensor descriptions): everything outside the username
    // charset collapses to '_' — separators would split the segment, control
    // characters would forge log lines (the username validator's regex is
    // unanchored, so a login merely CONTAINING an allowed character passes).
    // "." and ".." are creatable under that same unanchored regex but must
    // not become the segment — the traversal-shaped forms collapse whole.
    // Owned HERE, at the type that builds the path: the invariant must hold
    // for every caller of the node.
    internal static string SanitizeLogin(string login)
    {
        if (string.IsNullOrWhiteSpace(login))
            return "_";

        var sanitized = new string(login.Trim().Select(Whitelist).ToArray());

        return sanitized.Length == 0 || sanitized.Trim('.').Length == 0 ? "_" : sanitized;

        static char Whitelist(char c) =>
            char.IsLetterOrDigit(c) || "_.@+-".Contains(c) ? c : '_';
    }

    // The login as the tree spells a slot's segment — unique per OWNER. The
    // sanitizer is lossy ("john doe" and "john_doe" both come out "john_doe"),
    // and a slot is keyed by segment + name: two such owners with tokens named
    // alike — "Token 1..N" after the boot migration makes that the rule — would
    // have their usage summed into one subtree under one of their logins
    // (#2247 review). A login the sanitizer rewrites therefore carries a tag of
    // its owner; a login it keeps whole needs none, logins being unique. '~' is
    // outside the whitelist above, so a kept-whole login can never spell a
    // tagged segment. Two owners whose tags coincide may still share one — the
    // registry keeps such a slot while ANY of them is live (see
    // ApiTokenUsageSensors.EvictDeadTokens).
    internal static string LoginSegment(string login, Guid ownerUserId)
    {
        var sanitized = SanitizeLogin(login);

        return sanitized == login ? sanitized : $"{sanitized}~{Tag(ownerUserId)}";
    }

    // 48 bits of the owner id in hex: short enough for a path segment, long
    // enough that two owners with alike-spelled logins never meet in practice.
    private static string Tag(Guid ownerUserId) => ownerUserId.ToString("N")[..12];

    // The factory interfaces do not carry ISensor, but the concrete sensors
    // implement it. FLUSH ON THE FIRST STOP: the collector distinguishes
    // StopAsync (flushes the partial bar — "otherwise everything accumulated
    // since the last CloseTime is lost") from Dispose (no flush), and an
    // evicted token may have been serving traffic seconds earlier — its last
    // bar period of duration samples must not be discarded silently.
    //
    // The distinction is REAL for the BAR sensors only:
    // BarMonitoringSensorBase overrides both shapes. The rate sensors
    // inherit MonitoringSensorBase, whose DisposeAsyncCore simply calls
    // StopAsync — for them flush:true and flush:false are the SAME call, and
    // the count accumulated since the last tick is discarded on eviction
    // either way (accepted: one partial post period of an evicted token's
    // rate). Do not build on a rate-sensor flush guarantee that is not
    // there. The anti-resurrection re-stops (tombstone passes) use Dispose:
    // by then there is nothing left to flush. A concrete type dropping BOTH
    // shapes would turn eviction into a silent no-op, so the miss is logged.
    private void StopSensor(object sensor, bool flush)
    {
        // A never-used channel has no sensors — nothing to stop, and the
        // not-stoppable diagnostic below must stay reserved for the real
        // regression it exists to catch.
        if (sensor is null)
            return;

        if (flush && sensor is HSMDataCollector.DefaultSensors.ISensor stoppable)
        {
            stoppable.StopAsync().ConfigureAwait(false).GetAwaiter().GetResult();
            return;
        }

        if (sensor is IDisposable disposable)
        {
            disposable.Dispose();
            return;
        }

        Logger.Warn("A token-usage sensor instance is neither ISensor nor IDisposable — eviction cannot stop it ({0})", sensor.GetType().Name);
    }

    // The collector-restart transition on one instance; see Revive. A
    // concrete type that is not ISensor cannot be re-initialized: the node
    // is receivable again but that sensor stays stopped, so the miss is
    // logged (the doubles of the test suite carry ISensor like the real
    // sensors). An InitAsync that reports a failure is logged for the same
    // reason — the collector reports it through its own error channel, which
    // does not say that this slot's values now go nowhere (invariant 8).
    private static void Reinitialize(object sensor)
    {
        // A never-used channel has no sensors — the next Add* on it creates
        // a fresh instance.
        if (sensor is null)
            return;

        if (sensor is HSMDataCollector.DefaultSensors.ISensor initializable)
        {
            if (!initializable.InitAsync().ConfigureAwait(false).GetAwaiter().GetResult())
                Logger.Warn("A token-usage sensor reported a failed re-initialization on revival; its values may stay unsent until the collector restarts ({0})",
                    initializable.SensorPath);

            initializable.StartAsync().ConfigureAwait(false).GetAwaiter().GetResult();
            return;
        }

        Logger.Warn("A token-usage sensor instance is not ISensor — revival cannot re-initialize it ({0})", sensor.GetType().Name);
    }

    private IInstantValueSensor<double> CreateRateSensor(string channelNode, string description) =>
        _collector.CreateRateSensor($"{_prefix}/{channelNode}/{RequestRateNode}", new RateSensorOptions
        {
            Alerts = [],
            EnableForGrafana = false,
            KeepHistory = HistoryPeriod,
            SelfDestroy = RetentionPeriod,
            Description = description,
        });

    // Durations are BARS (user decision, #1402 follow-up): the collector
    // aggregates min/max/mean/count per bar period — one stored point per
    // window however hot the token, and slow requests stay visible as the
    // bar's max. The trade-off: exact per-request tails (percentile slicing
    // over raw samples) are gone — find a single slow request by traceId in
    // the logs once the token is identified.
    private IBarSensor<double> CreateDurationSensor(string channelNode, string description) =>
        _collector.CreateDoubleBarSensor($"{_prefix}/{channelNode}/{RequestDurationNode}", new BarSensorOptions
        {
            Alerts = [],
            EnableForGrafana = false,
            SensorUnit = Unit.Milliseconds,
            KeepHistory = HistoryPeriod,
            SelfDestroy = RetentionPeriod,
            Description = description,

            // The three numbers that decide this sensor's granularity and
            // volume, set EXPLICITLY (they happen to equal today's
            // BarSensorOptions defaults): they are the numbers the feature
            // doc's volume math reasons about, and a future collector release
            // changing the defaults would silently re-profile this feature
            // (#1403 review). A 5-minute aggregation window, a 5-second bar
            // tick, and a partial-bar post every 15 seconds while the token
            // is active; the sibling rate sensors post every 1 minute.
            BarPeriod = TimeSpan.FromMinutes(5),
            BarTickPeriod = TimeSpan.FromSeconds(5),
            PostDataPeriod = TimeSpan.FromSeconds(15),
        });
}
