# Feature: Client statistics (self-monitoring)

> Owner: server | Last reviewed: 2026-12-03 | Canonical: yes
> Scope: the `Clients/...` sensors of the public Sensor API — requests, sensor updates and traffic per access key, and the `_Total` aggregate — in the server's own product, and when a client's node stops counting.

---

## Overview

Every request to the public Sensor API (an HTTP request with a `Key` header, or a frame of a collector session) is counted by `ISensorApiTelemetry` (`src/server/HSMServer/Middleware/Telemetry/`): once in the `_Total` node, and once in the node of the client it belongs to. A client is an access key under a collector name; its node is `Clients/<product>/<key>/<collector name>` with four rate sensors. The values go through the embedded self-monitoring collector (`DataCollectorWrapper`) like every other self-monitoring sensor.

| Sensor | Unit | Description (summary) |
|---|---|---|
| `Clients requests count` | `# per sec` | Total number of public API client requests. |
| `Sensors updates` | `# per sec` | Number of sensors that were updated from client. |
| `Traffic In` | `KB/sec` | Number of KB received from the client via the public API. |
| `Traffic Out` | `KB/sec` | Number of KB sent to the client via the public API. |

Paths are relative to the `HSM Server Monitoring` product. A request whose key is rejected (unknown, blocked, expired, a master key) has no client: it is counted in `Clients/_Total` only.

## Invariants

- **A node is built on a client's first request and kept while its client is live.** Live means: the key is in the tree under the node's product, the product is there, and both still have the names the node's path was built from. Existence, not validity — a blocked or an expired key keeps its node (it can be unblocked or extended again), and its requests are still counted in `_Total` while they are refused.
- **A client that is not live is retired (#2007).** Its node leaves the live nodes, its requests build nothing and are counted in `_Total` only, and the self-monitoring collector's output for its four sensors is dropped by `DataCollectorWrapper`: the value each of them posts and the registration each of them queues when the collector restarts (`ClientStatisticsSensors.WithoutRetired`). One `Info` line per retirement names the path and the reason (the key or the product is deleted, or one of them was renamed).
- **Why the output is dropped and not the sensor stopped.** A rate sensor posts a value every minute whether or not anything was counted, and the server creates a sensor for every value it does not know: a node that was merely forgotten re-created its four sensors within a minute of their removal, for as long as the server ran, with a new id each time and without their unit (`# per sec` instead of `KB/sec`, because no registration went with them). The collector never un-registers a sensor and re-initializes every registered one when it restarts (the self-monitoring toggle, as in `token-usage-monitoring/feature.md`), so stopping would not hold; a retired node's sensors stay registered and keep ticking, and what they produce is dropped at the hand-over. The cost is four small values a minute per client retired since the server started; the registry is empty again after a restart.
- **A key under the name of a deleted one takes the retired node over.** The collector dedups sensors by path, so a node built on an occupied path is handed the sensors already there; `ClientStatisticsSensors` keeps the retired node and hands its sensors to the new key (one `Info` line), and the sensors' paths are not dropped from then on. A takeover asks the same of the names as the retirement did — the client's current names must still build the path — so a session or a request that still holds the names a renamed key had (its `PublicApiRequestInfo` was resolved before the rename, its path is the old one) does not revive the retired node: it builds nothing, and the old path stays dropped. The same key renamed back to its old name does take its node back (its own `Info` line, not a takeover's). A key that is renamed counts under its new name from its next request; the node under the old name is retired by the next sweep, as a deleted key's is.
- **When it runs.** `ClientStatisticsSensors.RetireKey` is called at once on `ITreeValuesCache.ChangeAccessKeyEvent` with `Delete` (`DataCollectorWrapper`), so a deleted key's sensors are not re-created between the deletion and the next sweep: it visits the nodes of that key alone and asks nothing of the tree, and it only moves a node from one map to another, so the deletion that raised the event is not held up. `RetireDeadClients` runs on every statistics tick (`DataCollectorWrapper.UpdateStatictics`, every 5 minutes) for the rest: a renamed key or product, a product removed with its keys, and a node built in the moment its key died (that request retires it itself, and only if the node is its own). The sweep is idempotent and never throws: a node whose client cannot be resolved is logged at `Warn` and asked again on the next tick.
- **One source for the drop.** A path is dropped exactly while its node is in the retired map, whichever way the request that reads it arrives. A retirement and a takeover change a path under one gate (`ClientStatisticsSensors`): the retirement claims the node as retired before it takes it out of the live map, and only if it is still the node live there — a visitor working on an older snapshot (the sweep, a repeated event) finds the node of a key that took the path over and leaves it alone; the takeover puts the new node into the live map before it drops the claim. What a concurrent request sees in between is at most a moment of a live client's counting, never a loss that stays. The gate is never taken by a lookup or by the drop, and holds two map operations and nothing else.

## Known limits

- The collector's `MaxSensors` budget counts the sensors of retired clients for the rest of the process, like every sensor the collector ever registered.
- A takeover re-creates the node's sensors that were removed from the tree with the default unit (`# per sec` instead of `KB/sec` for `Traffic In` and `Traffic Out`): the registrations a retired node's sensors queue were dropped with the rest of their output, and nothing re-issues them for the new key. A sensor created so keeps the default unit until it is removed again.
- `Clients/_Total/Open sessions` (`collector-session/feature.md`) is a sensor directly under the aggregate, not a node; it is never retired.

## Tests

`src/tests/HSMServer.Core.Tests/BackgroundServices/ClientStatisticsSensorsTests.cs`: a deleted key's node is retired, stays retired through a repeated retirement and the sweeps, and nothing rebuilds its sensors; `RetireKey` leaves the other keys' nodes alone and changes nothing once a new key took the path over; a live, blocked or expired key keeps its node; a request of a deleted key builds nothing; a key dying while its node is built (its own node is retired, a node another client built on the path is not); a new key under a deleted one's name takes the node over; a renamed key (the node under the old name is retired, and a stale caller of the old name does not revive it); a removed product; and what `WithoutRetired` drops (values and registrations). The interleavings themselves are reasoned in the code comments, not reproduced.

| File | Role |
|---|---|
| `src/server/HSMServer/BackgroundServices/DatacollectorService/Nodes/ClientStatisticsSensors.cs` | The registry: live and retired nodes, the sweep, the drop of the retired output. |
| `src/server/HSMServer/BackgroundServices/DatacollectorService/Nodes/WebRequests/WebRequestNode.cs` | The four rate sensors of one node and their paths. |
| `src/server/HSMServer/Middleware/Telemetry/ISensorApiTelemetry.cs` | The counting surface shared by the HTTP pipeline, the ingestion service and collector sessions. |
| `src/server/HSMServer/BackgroundServices/DatacollectorService/DataCollectorWrapper.cs` | Calls `RetireKey` on a key's deletion and `RetireDeadClients` on each statistics tick; drops the retired output where the collector hands its packages over. |
