# Feature: Token usage monitoring (self-monitoring)

> Owner: server | Last reviewed: 2026-12-30 | Canonical: yes
> Scope: per-token self-monitoring of management-API access (#1402) — request rate and request duration per API token, REST (/api/v1) and MCP (/mcp), plus the aggregate authentication-failure counter. The operator's performance picture of token traffic.

---

## Overview

Issue #1402 answers "which tokens are used, how much, and how slow" inside the existing self-monitoring product (`HSM Server Monitoring`): a middleware measures every `/api/v1` + `/mcp` request and attributes it to the API token that authenticated it; the values flow through the embedded collector exactly like every other self-monitoring sensor. The path key is the **slot** `<owner-login>/<token name>` (#2246, ADR-0028 — supersedes ADR-0006): since every token has a permanent name, unique among its owner's live tokens, the name is what the tree shows and the EntityId (the GUID key ADR-0006 settled for while names were non-unique and mutable) left the tree and the profile.

## Invariants

- **Attribution**: a request counts for the token whose HsmApiToken identity authenticated it — the TokenId from the identity, the owner id from the principal's claims, the login from `IUserManager`, the permanent name via the narrow `IApiTokenManager.TryGetTokenName` (no `ApiTokenInfo` projection on the request path); the token principal stays minimal. Every status code counts (403/404/409 are work too); a PURGE race (principal authenticated, record since purged by retention) attributes nothing and is not an auth failure — a merely revoked token still has its row and still attributes until the retention cleaner purges it. Every OTHER unresolvable identity (no TokenId claim, a malformed owner claim, an owner deleted mid-request) attributes nothing and leaves a throttled warn — usage silently stopping is indistinguishable from the feature being broken (#1403 review).
- **The tree carries the name and the login, never the TokenId.** The login is sanitized into a single path segment (separators collapse to `_`; an all-dots segment — `.`/`..` are creatable logins — collapses to `_`) — by the node that builds the path, so the invariant holds for every caller. The name is path-safe by the create-time rules (`ApiTokenNameRules`: no `/`, no leading dot), so no sanitizing rewrite is applied to it — a rewrite could merge two names into one path. The one exception is a row whose boot migration write failed (its `Name` is still the pre-name free text): the registry refuses such a name as a tree segment with the once-per-slot trace, rather than growing levels or a service node from a note.
- **Authentication failures are aggregate-only**: a 401 on a measured path with no token identity ticks `API tokens/Authentication failures`. What that can be: a missing or invalid token credential, OR a browser session reaching a token-only endpoint (authorization replaces the cookie principal with the failed token-scheme authentication and answers 401) — both are failed management-API authentications with no token to attribute (#1403 review). The reserved cookie-only family (`/api/v1/api-tokens`) is excluded from measurement entirely: its 401s are cookie-session failures by construction (#1403 review). The aggregate sensor is eager and carries no retention options — it is permanent by design, unlike the per-token sensors.
- **Measurement never breaks traffic**: the observation runs in `finally`, wrapped in its own try/catch — a dead collector costs the metrics, not the request. The measured duration is full server-side handling from after authentication to the response (authorization included — it is all the caller waits for).
- **Pipeline position is load-bearing**: between `UseAuthentication` and `UseAuthorization` — a rejected request never reaches middleware registered after authorization, and the 401s are the failure signal. The token identity is resolved AT OBSERVATION TIME (after the handler): HsmApiToken is not the default scheme, so `UseAuthentication` runs only the cookie default and the token principal materializes INSIDE `UseAuthorization` (policy-scheme authentication replaces `context.User`) — capturing it before the handler would always see null (#1402 review). Pinned in `ManagementPipelineOrderTests` and `TokenIdentity_MaterializingDuringNext_AttributesToTheToken`.
- **Lazy subtrees with swept retention**: a slot's node is created on the slot's first use, and each channel's sensor pair on THAT channel's first use (an unused slot — or an unused channel — adds no sensors). Retention is TWO mechanisms: the periodic statistics sweep (`DataCollectorWrapper.UpdateStatictics`) evicts a slot that is dead under the COMPOSED predicate (`TokenUsageLiveness`: a LIVE token of one of the slot's owners still holds the name — the manager's `HasLiveTokenNamed`, record liveness by revocation, rotation and generations — AND that owner still exists, since owner deletion invalidates the credential without touching the token row; the composition mirrors how authentication itself composes, #1403 review; no `ApiTokenInfo` projection per slot per tick) — and while `IsGenerationStateHealthy` is false the sweep ABSTAINS entirely: stopping a slot's sensors is undone only by a request, and an unproven global boot state is not evidence that any particular token died (unreachable today — `Initialize` runs once, before the collector starts — but reversibility must not hinge on that ordering) — and the sensors' `SelfDestroy` (30 idle days) + `KeepHistory` (7 days) then retire the stopped sensors and bound their history. The eviction's FIRST stop is `ApiTokenUsageNode.Evict()` — flushing the partial bar and terminal for `Add*` in the strong sense: the node's gate covers the whole `Add*` body (sensor creation AND the two value adds — in-memory accumulations, so the hold is microseconds), so a value racing an eviction either lands before the flushing stop or is refused and traced by the caller; the eviction's sensor stops stay OUTSIDE the gate (sync-over-async; request threads must not wait on them); a never-used channel has no sensors and stops nothing.
- **A slot belongs to the name, not to one token**: rotation keeps the node (the replacement answers to the same slot — the history continues), and a name freed by a revoke may be taken at once, because uniqueness is among LIVE tokens only. A dead slot goes to a TOMBSTONE map and its sensors are stopped; **a request for a tombstoned slot REVIVES it** (`ApiTokenUsageSensors.Revive`): only a credential that authenticated reaches the registry, and with the name unique among live tokens a request for a tombstoned slot means a new live token took the name. Revival is the collector-RESTART transition on the stopped instances — `InitAsync` + `StartAsync` (a new lifecycle epoch for the send loop, the bar's "last bar taken" state cleared, the sensor re-registered on the server; both idempotent on a live instance) — because the collector never un-registers a path: the stopped instances still occupy the slot's paths, a fresh `Create*` would hand them back dead, and the storage's dedup would silently drop every value. The node is re-installed in the live registry BEFORE the tombstone is released, so the two maps name exactly one node for a key at every instant and the lock-free lookup can never land a fresh node on the occupied path. The one caller that reaches a tombstoned slot without a live token behind it — a request of the token that died, still in flight across the eviction — costs one extra eviction cycle (the next sweep finds no live token and tombstones the slot again). Pinned in `ApiTokenUsageSensorsTests`.
- **Every transition is serialized on one registry lock** (`_lifecycleLock`): the sweep's eviction and its anti-resurrection re-stop, the revival, and the collector-restart reset run under it, together with the sensor stops and re-initializations they perform — a revival can never re-initialize a node the sweep is still stopping, and the re-stop pass can never stop a node a revival just brought back (it reads map membership under the same lock). The lock order is registry lock → node gate, the same for every path; the request path's lookup of a LIVE slot takes no lock (an arg-based `GetOrAdd`), and only a request for a tombstoned slot waits — for the sweep's stop of that slot to finish. `Revive` holds the node gate across the re-initialization (queue-and-schedule work with no wait): a caller that already found the node must not add between the terminal flag being reset and the sensors being live.
- **The anti-resurrection re-stop**: a collector RESTART (the self-monitoring toggle) re-initializes every REGISTERED sensor — the tombstoned instances included — which would resurrect the stopped send loops. Every sweep re-stops the tombstoned instances (unconditional `StopSensors()`, idempotent at the SENSOR level; a never-used channel has no sensors and stops nothing), killing any resurrection within one tick. The re-stop's Dispose is the non-flushing shape; the eviction's own stop is the flushing `StopAsync`.
- **Tombstones live for the process lifetime**: the collector never frees the paths, so an expired tombstone would re-open the occupied-path hole (the map is bounded by names ever used and resets on restart). Straggler values for a tombstoned slot — a revival that lost its race — are dropped WITH one warn per slot per eviction epoch (invariant 8); the collector-restart reset and every revival clear the drop-log memory so a trace planted in one epoch never mutes the next genuine warn. The sweep isolates per node, predicate included (one throw retries next tick). Requests cannot drive the eviction: a dead credential fails authentication before any middleware sees its id. Restarts of the SERVER lose nothing (stable paths, re-registration on next use).
- **The slot key is the path**: `<sanitized login>/<name>`, ordinal. Two logins outside the path charset may sanitize to one segment (`a b` and `a_b`) and so share a slot — exactly as they share a path, which is why one node per path is a correctness requirement (two nodes on one path would share sensor instances, and evicting one would stop the other's). The node remembers every owner that routed to it, and the sweep keeps the slot while ANY of them is live under the predicate — a single remembered owner would evict the other's live subtree every tick.
- **Measurement follows the monitoring switch**: `Enabled` lives on the GATE half of the monitor surface (`IApiTokenUsageGate`, implemented only by the DI adapter over the registry — the raw registry has no gate to expose) and is the live `MonitoringOptions.IsMonitoringEnabled` — with self-monitoring off the middleware passes requests through unmeasured: the collector never publishes and nothing is ever evicted, so measuring would only burn lookups and register sensors into a dead pipeline (#1403 review).
- **No aggregates beyond the auth-failure counter** (user decision): no `_Total` nodes; per-endpoint breakdowns are a non-goal (find the endpoint by traceId once the token is identified).

## Primary Workflows

| # | Workflow | Initiator |
|---|---|---|
| 1 | Agent/script calls `/api/v1` with a token → rate + duration points appear under its `REST/` node | API client |
| 2 | MCP client drives `/mcp` → the same under `MCP/` | MCP client |
| 3 | Bad/missing credential on a measured path → the aggregate failure counter ticks | anyone |
| 4 | Operator correlates a slow subtree with a token by its name (the profile's tooltip names the path) | Operator |
| 5 | Token revoked → the sweep tombstones its slot → a new token takes the name → its first request revives the slot, history continues | sweep + API client |

## API / Public Contracts

| Contract | Location | Notes |
|---|---|---|
| `HSM Server Monitoring/API tokens/By owner/<owner-login>/<token name>/REST/{Request rate, Request duration}` | `ApiTokenUsageNode` | Rate sensor (req/sec) + Double BAR (ms): min/max/mean/count per bar window. The dedicated `By owner` segment guarantees no login can collide with the aggregate sensor's name; the login is sanitized (two logins may share a segment — and so a slot) |
| `…/MCP/{Request rate, Request duration}` | `ApiTokenUsageNode` | same shapes |
| `API tokens/Authentication failures` | `ApiTokenUsageSensors` | Rate, aggregate, eager |
| `IApiTokenUsageMonitor.Add{Rest,Mcp}Request(ownerLogin, ownerUserId, tokenName, ms)` | `IApiTokenUsageMonitor` | The measurement surface: the owner id rides along for the sweep's liveness question only |
| Profile token row | `Views/Profile/Index.cshtml` | The name in bold, the note as the secondary line; a tooltip on the name names the path with the login spelled as the tree spells it |

## Key Files

| File | Purpose |
|---|---|
| `src/server/HSMServer/Middleware/ApiTokenUsageMiddleware.cs` | The measurement: path match, token-identity detection, stopwatch, attribution/failure observation |
| `src/server/HSMServer/BackgroundServices/DatacollectorService/Nodes/TokenUsage/ApiTokenUsageNode.cs` | The per-slot four sensors; `Evict`/`Revive`/`StopSensors`; the login sanitizer |
| `src/server/HSMServer/BackgroundServices/DatacollectorService/Nodes/TokenUsage/ApiTokenUsageSensors.cs` | The lazy slot registry: tombstones, revival, the sweep, the restart reset, plus the failure counter (the `ClientStatisticsSensors` pattern) |
| `src/server/HSMServer/BackgroundServices/DatacollectorService/Nodes/TokenUsage/TokenUsageLiveness.cs` | The composed slot predicate the sweep asks |
| `src/server/HSMServer/BackgroundServices/DatacollectorService/Nodes/TokenUsage/IApiTokenUsageMonitor.cs` | The surface the middleware depends on (mockable in tests): the add-surface plus the `IApiTokenUsageGate` half carrying `Enabled` |
| `src/server/HSMServer/Extensions/ApplicationServiceExtensions.cs` | Middleware registration + the interface→wrapper forwarding |

## Data Flow

```
request (/api/v1 | /mcp)
  ──► UseAuthentication (token principal exists)
  ──► ApiTokenUsageMiddleware: stopwatch ON ──► next(...) ──► observe:
        token identity + TryGetTokenName(tokenId) + claims[owner] + users[owner].Name
          ├─ resolved ──► ApiTokenUsageSensors.Add{Rest,Mcp}Request(login, ownerId, name, ms)
          │                 └─ NodeFor(sanitize(login)/name): live node → add | tombstone → Revive → add | unsafe name → drop + trace
          └─ none + 401 ──► AddAuthenticationFailure()
  ──► DataCollectorWrapper's embedded collector ──► the sensor tree
statistics tick ──► EvictDeadTokens(TokenUsageLiveness.Compose(...)) ──► dead slot: tombstone + Evict (flush) ──► re-stop every tombstone
```

## Storage / Persistence

None of its own — sensors and history are the standard collector pipeline inside the self-monitoring product.

## UI / Operator Visibility

The subtree itself — readable by anyone with access rights on the self-monitoring product (typically admins; no per-user filtering, same as the rest of that product — ADR-0028 acknowledges the login and name disclosure to that audience, the same audience that sees the owner login). The profile's token row shows the name and, on hover, the path `API tokens/By owner/<login>/<name>` with the login segment exactly as the tree spells it (the sanitizer may rewrite the login: ` ` → `_`), so the tooltip's promise always leads to an existing node.

## Dependencies

- Depends on: api-tokens feature (`IApiTokenManager.HasLiveTokenNamed`/`TryGetTokenName`, `ApiTokenNameRules`, the HsmApiToken scheme), `IUserManager`, the embedded `DataCollector` (`WebRequestNode` precedent for the rate sensors, `CreateDoubleBarSensor` for the durations — the collector aggregates min/max/mean/count per bar window, so a hot token stores one point per window, and slow requests surface as the bar's max; exact per-request tails are the deliberate trade-off, traceId in the logs covers the single-request drill-down). The cadence numbers are EXPLICIT in the code (they equal today's collector defaults, but the feature's volume math must not drift with them): a 5-minute bar window with a 5-second bar tick and a partial-bar post every 15 seconds per active channel for the durations, a 1-minute post period for the rate sensors. Revival relies on the collector's `ISensor` lifecycle (`InitAsync`/`StartAsync`) — the transition a collector restart performs on every registered sensor — and on no public collector API to un-register a path.
- Used by: operators watching management-API performance.

## Tests

`tests.md` next to this file.

## Notes

- `EnableForGrafana = false` on the new sensors: the Grafana integration is deprecated; the flag mirrors what a fresh surface would set today.

## Known Issues / Limitations

- Duration history is bar-aggregated (user decision): min/max/mean/count shows slow requests as the bar's max, but exact per-request tails (raw-sample percentile slicing) are gone — drill down into a single slow request by traceId in the logs.
- **Transition from the EntityId paths (#2246)**: after the upgrade restart the registry is empty and every slot is keyed by name; the pre-upgrade `…/<EntityId>/…` subtrees receive nothing and retire through SelfDestroy (≤30 days) — they keep showing GUIDs for that time.
- **A collector restart discards the live nodes** (the third lifecycle mechanism): `DataCollectorWrapper.Start` clears the registry's live nodes BEFORE the collector's own start — a sensor registered during a stop is handed back inert, and the node's `??=` would cache it forever; the reset (on Start, ahead of the InitAsync sweep, and on Stop, after the collector's own stop) lets every slot's node rebuild on its next request with LIVE instances. Tombstones stay: the occupied paths survive the restart, and only a request brings one back. An eviction FLUSHES the partial bar (the collector's `StopAsync` semantics — a token evicted seconds after serving traffic keeps its last samples); the anti-resurrection re-stops do not (nothing left to flush by then). The flush distinction is real for the BAR sensors only — the rate sensors' `Dispose` and `StopAsync` are the same call, so their count accumulated since the last tick is discarded on eviction (one partial post period of an evicted token's rate, accepted).
- Live-but-idle slots are an accepted cost, and the idle number is only the FLOOR: a `MonitoringRateSensor` posts every post period whether or not anything was counted, so N live slots ≈ up to 2N points/minute while every slot is IDLE (`KeepHistory` 7d bounds the stored history); an idle duration bar is genuinely silent (an empty bar publishes nothing), but each ACTIVE channel's bar posts a partial bar every 15 s — up to ~10 points/minute for a slot active on both channels. Volume scales with slots-that-exist plus active channels, not with request counts — the `ClientStatisticsSensors` precedent behaves the same per client. An idle-node eviction is a follow-up if it ever matters.
- Two per-process growth costs, bounded but unbudgeted: (1) the collector never un-registers a sensor PATH — every evicted slot leaves its up-to-4 registrations in `SensorsStorage` for the process lifetime; `MaxTokensPerUser` bounds LIVE tokens, not names ever used, so the bound is users × names × uptime against the self-monitoring collector's shared `MaxSensors` budget (rotation no longer adds to it: the replacement answers to the same slot). (2) the sweep's tombstone re-stop is O(tombstones) per 5-minute tick forever (each stop a cheap no-op on an unscheduled handle — trivial at realistic scale, but growing with names-ever-used, not live slots). The registry's own memory keeps one dormant record + tombstone per name ever seen since startup; both reset on restart.
