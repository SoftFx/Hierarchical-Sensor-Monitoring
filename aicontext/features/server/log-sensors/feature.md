# Feature: Product logs: sensors from logs

> Owner: server | Last reviewed: 2026-12-11 | Canonical: yes
> Scope: the sensors HSM derives from the stored product logs (#2041, step 6 of epic #2034): stream sensors, how they are scheduled, posted and watched, and their REST and MCP read. The log-based sensors of a product type and the credentials check are on the branch `feature/2034-first-design-extras` (owner, 2026-12-10; "Moved to" in `../product-logs/feature.md`); what they left on a server is under "After the removed sensors" below. The plan is `docs/initiatives/product-logs.md`.

---

## Overview

HSM reads the log store with statistics queries only (ADR-0026, point 4; the one read of lines is the administrators' MCP tool `read_product_log_lines`, amendment D2) and posts the answers as ordinary sensors of the product whose logs they are, under its `.logs` node: the **stream sensors**, for every product with logs, per stream (its `module` and `kind`, `-` for one that is missing): `.logs/<module>/<kind>/Lines` (lines in each 5-minute window, posted for a window with lines), `Bytes` (Double, unit bytes: the UTF-8 bytes of the lines' messages, `sum_len(_msg)` of the same query, as written before the store compresses them and without the other fields of a line; posted beside `Lines`, for a window with lines), `Last line` (TimeSpan: the time from the last line to the end of the window, posted every window while the stream was seen in the last 7 days), `Rule failures` (lines that carry `hsm_rule_failed` or `hsm_masking_failed`, posted when above 0).

Each product also gets `.logs/Log sensors` (Bool, no alert): false while a class or tenant its logs are in cannot be read, it has more streams than are posted, or a path of its sensors holds something else (a sensor of another type, a table sensor, an alias), so the values there are refused; the comment says what is wrong and names such paths (the first 3, at most 20 kept per product), with what to do: move or remove what holds the path. A path is named until a value is added there again, or none was refused there for 6 hours. Posted when it changes and hourly.

A value's comment says what it counts and ends with a link to the lines of its window in the store's web UI (the `Ui` of `ILogQueryAddresses`: for the bundled store vmui behind HSM's read gate, `https://<HSM>/logs/<class>/select/vmui/`, see `../log-read-gate/feature.md`; for an existing store its `UiUrl`; vmui's `#/?query=...&g0.end_input=...` with the tenant), at most 2 KB and never with a value from the logs; without a UI address the comment says `No UI address is set for the log store.`

## Invariants

- **Statistics only.** There is one query, `_time:[S,E) | stats by (<name field>, module, kind) ... | limit 10001`, over one absolute half-open window, sent as a POST form to `/select/logsql/query` and answered as NDJSON. The products' names are an extra filter beside the query (`extra_stream_filters` when the name field is a stream field, else `extra_filters`), cut into scopes of at most 8 KB; the store forces them, so the answer holds no line of a name no product has. The form also carries the window as `start` and `end`, which bound the query whatever its text says. A tenant is the `AccountID`/`ProjectID` headers.
- **A sensor is never deleted by the feature.** A stream or a product that stops having lines only stops being posted. A stream unseen for 7 days is forgotten (its `Last line` stops).
- **Created without a TTL and without an alert**, whatever the folder's TTL template says (the inherited TTL policy is created switched off): silence is watched by an alert template on `Last line`, not by TTL. A sensor that exists (or that a user changed) is never touched: its alerts, TTL and description stay.
- **One identity per stream.** A product's rows under several of its names, and streams whose path segments are the same after sanitising (`/`, `\` and tab become `_`, control characters dropped, at most 64 characters), are one stream: the counts are added, the last line is the latest. A module named `Log sensors`, as the product's diagnostic, gets ` (module)` in its path; the state keys a stream by its unsuffixed segments. Lines stored before #2118 carry `application` and `log`, not `module` and `kind`, so they count as a stream with neither (`.logs/-/-/`), as a window that straddles the server's upgrade can show; HSM does not rewrite them. At most 500 streams per product per window; the rest are counted (`Excess`) and turn `.logs/Log sensors` false.
- **Nothing is silent** (CLAUDE.md rule 8; a user's blocking a sensor is not a loss): failed queries, windows skipped beyond the catch-up horizon and values a product's queue did not add are counted into the self-monitoring sensors (so is a `Bytes` not posted because a row has no readable `bytes`, whose `Lines` is posted all the same; logged once per job); each failing class and tenant is logged once until it recovers.
- **A tick never throws into its host** (rule 6): a failure is logged and the next tick goes on from the saved cursors.

## The schedule (`LogSensorScheduler`, `LogSensorPlanner`)

`LogSensorsService` (a hosted service, registered only while a store is configured) ticks every minute, first a minute after the start. Each tick:

1. **Jobs** from the log model (`ProductLogsService.GetLogSensorProducts`: root products with logs, not orphaned, with their names and tenants) and the store's targets: one job per storage class and tenant, over every product's names in that tenant (its key, under which its cursor is kept, is `streams|<class>|<tenant>`).
2. **Windows** on the period's grid from the epoch, read 2 minutes after their end (`Settle`). A new job reads only its latest settled window; a job behind reads its due windows oldest first, at most 4 per tick; windows older than the horizon (24 hours, or half the class's retention when that is shorter) are skipped and counted, once: a job's cursor never moves backwards, so the posts of windows still in flight at a skip do not take it back before the skip.
3. **Queries**: at most 2 at a time and 1 per class, 30 s each; no query starts later than 50 s after the tick began (the rest wait for the next tick).
4. **Failures**: a class and tenant that cannot be read backs off 30 s, 1, 2, 4, 8, 15 minutes (a missing secret or a refused login straight to 15); a busy store (429, 503) is asked again at the next tick; a query the store refuses (another 4xx) backs off its job the same way, and the class and tenant stay readable.
5. **Posting**: each window's values go to the products' lanes (`ServerValueLanes`, shared with the table feed sensors: one bounded FIFO per product, at most 60 batches, the oldest dropped and counted). A job's cursor moves past a window once every product batch of it was handed to the queues.
6. **State**: the cursors and the streams (`LogSensorState`) are saved at the end of the tick, after waiting for the tick's posts within what is left of the budget, in the configuration database row `LogSensorState_`. A restart catches up its downtime within the horizon; a restart while lanes still hold batches can post a window again. The state follows the log model at each tick, so a churn of products does not grow it: streams stay until they are forgotten (7 days unseen), the cursors of gone jobs until the catch-up horizon. In memory, the per-product diagnostic, the classes and tenants no job reads and the gone jobs with nothing in flight go at the same time. The row is kept within 16 MB: past it the streams seen longest ago are forgotten a tenth at a time, then the cursors of jobs that no longer exist (oldest first; they hold nothing a live sensor needs), measured again after each step; logged as an Error, the streams counted in `Values not posted`. The cursors of live jobs are never forgotten (a restart would post their windows again): a row they alone keep over the limit is written whole, logged once until it fits again and made an Error of `Values not posted` at every save.

A cursor off the grid (a period was changed) continues at the next grid end after it, so the first window reads a few minutes again.

## Configuration: `LogStore:Sensors`

Optional keys (`LogSensorsConfig`, written back on the resave): `StreamPeriodMinutes` (5), `SettleMinutes` (2), `MaxConcurrentQueries` (2), `MaxConcurrentQueriesPerClass` (1), `QueryTimeoutSeconds` (30), `TickBudgetSeconds` (50), `CatchUpHorizonHours` (24), `MaxWindowsPerJobPerTick` (4), `MaxStreamsPerProduct` (500). A value out of range is warned at startup, naming the key, and the sensors run with the defaults; logs stay on. `CredentialsPeriodMinutes` and `CredentialsWindowMinutes`, which earlier builds wrote into the file, are not read (a value out of range in them changes nothing) and are gone after the resave of a start.

## API / Public Contracts

Administrators only (`AuthorizeServerSettingsRead`), on `ProductLogsApiController` and `ProductLogsMcpTools` over `ProductLogsAdministrationService`:

| REST | MCP | What |
|---|---|---|
| `GET /api/v1/products/{id}/logs/sensors` | `get_product_log_sensors` | `{productId, running, streams[{module, kind, class, tenant, seen, lastLine}], jobs[{class, tenant, names, postedUpTo, lastError, nextAttempt}]}`: the streams found in the product's logs, and the jobs that read them with the end of the last window each posted, its last error and next attempt; `running` false without a store |

## Self-monitoring

Under the server's own product, after every tick (`LogSensorsSelfSensors`):

| Sensor | Value | Status and alert |
|---|---|---|
| `Log store/Sensors from logs/Lag` | TimeSpan: how far the slowest job is behind its latest readable window | Error above 30 minutes, alert on the change |
| `Log store/Sensors from logs/Failed queries` | Int, per tick; the comment names the classes and tenants whose last query failed | — |
| `Log store/Sensors from logs/Skipped windows` | Int, per tick: windows older than the horizon, never read | Error above 0, alert |
| `Log store/Sensors from logs/Values not posted` | Int, per tick: values a product's queue did not add, a full lane dropped, a window cut off at 10 000 rows (one per window), or a stream's `Bytes` whose rows had no readable `bytes` | Not counted: values for a sensor a user blocked (deliberate; the comment says how many, the status stays Ok) and values at a path that holds something else (a configuration problem the product's `.logs/Log sensors` names). Error above 0, alert; also Error when streams were forgotten at the state row's size limit, or when the cursors of live jobs alone keep it over that limit (the comment says which) |

## Key Files

| File | Purpose |
|---|---|
| `src/server/HSMServer.Core/LogSensors/LogSensorScheduler.cs` | Ticks, concurrency, backoff, cursors, posting, diagnostics, `JobsOf`/`StreamsOf` |
| `src/server/HSMServer.Core/LogSensors/LogSensorPlanner.cs` | Jobs and windows as pure functions |
| `src/server/HSMServer.Core/LogSensors/LogSensorQueries.cs` | The LogsQL, scopes and UI links |
| `src/server/HSMServer.Core/LogSensors/LogSensorResults.cs` | Rows into values: merging, paths, comments |
| `src/server/HSMServer.Core/LogSensors/LogSensorState.cs`, `DatabaseLogSensorStateStore.cs` | Cursors and streams, persisted |
| `src/server/HSMServer.Core/Cache/ServerValueLanes.cs`, `IServerSensorValues.cs` (`ServerSensorDefaults`) | The bounded lanes and the defaults of a created sensor (the sensors from logs use only the TTL switched off; a default alert and a baseline have no caller here, the log-based sensors used them) |
| `src/server/HSMServer/LogStore/LogSensorsService.cs`, `.../Nodes/LogSensorsSelfSensors.cs` | The hosted service and its self-monitoring |
| `src/server/HSMServer/Model/ManagementApi/ProductLogs/LogSensorsDtos.cs`, `LogSensorsDtoMapper.cs` | The wire shapes |

## Storage / Persistence

Configuration database: `LogSensorState_` (cursors, streams). The values are ordinary sensor history. The prefix `LogTypeSensors_` is taken (next section).

## After the removed sensors

A server that ran a build with the log-based sensors of a product type and the credentials check (#2034, removed 2026-12-10) keeps what they left:

- **The definitions** stay in the database, `LogTypeSensors_<type name>` per product type: this server neither reads, changes nor deletes them, not when the type changes or is deleted either (it used to remove the row with the type). A server built from the branch finds them again.
- **The state row** `LogSensorState_` also holds the cursors of their jobs (`credentials|...`, `definition|...`) and, in the fields `Posting` and `Products`, what they posted. The counts go on from their own cursor (`streams|...`): no window is missed or counted again. The other cursors run nothing and count as no lag; they are dropped once they are older than the catch-up horizon (24 hours). The two fields are not read, and the first save leaves them out.
- **The sensors** (`Credentials in logs` and those the definitions named) stay in the tree with their history; nothing deletes them. They get no value any more, so each keeps its last value and status: one whose last value was an Error (a credential found, an alert condition met) stays Error until someone mutes or removes it. They were created with the TTL switched off, so no TTL alert fires, unless someone set a TTL on the sensor or a folder's alert template with a TTL covers it. The product's clean-up of sensors silent longer than its self-destroy period applies to them as to any sensor.
- **A module's path can change.** A module named like a product-level log-based sensor of its type was posted under `.logs/<name> (module)/`; this server does not read the definitions, so it posts under `.logs/<name>/` from the first window on. The sensors under the old path stop and stay.
- **The journal records** (`Log-based sensors`) stay in the journal and are listed as before.

## Dependencies

- Depends on: the store connection and its read client (`features/server/log-store/feature.md`), the log model (`features/server/product-logs/feature.md`), the shared LogsQL name filter (`LogsQlFilter`) and the query addresses (`ILogQueryAddresses`, `features/server/log-read-gate/feature.md`), the server-posted values of `features/server/table-feed-sensors/feature.md`.
- Used by: administrators and their tools (the REST and MCP read); no page shows it.

## Tests

See `tests.md`.

## Known Issues / Limitations

- A restart while lanes still hold batches posts those windows again (their cursors were not saved).
- A store answering more than 10 000 rows for a window is cut off; the rest of that window is not posted (logged once per job, counted in `Values not posted`).
- HSM's own queries do not go through the read gate (#2039): the scheduler reads with the store's read login; only the links in the comments point at the gate's vmui for the bundled store, where the reader's own filter applies.
