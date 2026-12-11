# Feature: Product logs: sensors from logs

> Owner: server | Last reviewed: 2026-12-05 | Canonical: yes
> Scope: the sensors HSM derives from the stored product logs (#2041, step 6 of epic #2034): stream sensors, the credentials check, the log-based sensors of a product type, how they are scheduled, posted and watched, and their REST and MCP operations. The plan is `docs/initiatives/product-logs.md`.

---

## Overview

HSM reads the log store with statistics queries only (ADR-0026, point 4: no log line passes through HSM) and posts the answers as ordinary sensors of the product whose logs they are, under its `.logs` node. Three kinds:

- **Stream sensors**, for every product with logs, per stream (its `module` and `kind`, `-` for one that is missing): `.logs/<module>/<kind>/Lines` (lines in each 5-minute window, posted for a window with lines), `Bytes` (Double, unit bytes: the UTF-8 bytes of the lines' messages, `sum_len(_msg)` of the same query, as written before the store compresses them and without the other fields of a line; posted beside `Lines`, for a window with lines), `Last line` (TimeSpan: the time from the last line to the end of the window, posted every window while the stream was seen in the last 7 days), `Rule failures` (lines that carry `hsm_rule_failed` or `hsm_masking_failed`, posted when above 0).
- **The credentials check**, for every product with logs, per stream: `.logs/<module>/<kind>/Credentials in logs`, the lines of the last hour that still look like they hold a credential after the masking rules (decision 20). Every 15 minutes over the last 60. Created on the first such line, then posted every window, 0 included; Error above 0; created with the default alert.
- **Log-based sensors** of a product type (`LogSensorDefinition`), on every product of the type: a statistic (`count`, `sum`, `min`, `max`, `avg`, `rate`) of the lines a LogsQL filter selects, over a window (1..1440 minutes, default the period) that ends at every period boundary (1..60 minutes), per stream (`.logs/<module>/<kind>/<name>`) or per product (`.logs/<name>`). An optional alert condition (`>`, `>=`, `<`, `<=`, `=`, `!=` and a target) posts a value that meets it with the Error status and creates the sensor with the default alert. A count is created on its first window above 0 and then posted every window, 0 included; another statistic is posted for a window with lines that carry its field.

Each product also gets `.logs/Log sensors` (Bool, no alert): false while a class or tenant its logs are in cannot be read, its type's sensors cannot be read, it has more streams than are posted, or a path of its sensors holds something else (a sensor of another type, a table sensor, an alias), so the values there are refused; the comment says what is wrong and names such paths (the first 3, at most 20 kept per product), with what to do: rename the log-based sensor, or move or remove what holds the path. A path is named until a value is added there again, or none was refused there for 6 hours. Posted when it changes and hourly.

A value's comment says what it counts and ends with a link to the lines of its window in the store's web UI (the `Ui` of `ILogQueryAddresses`: for the bundled store vmui behind HSM's read gate, `https://<HSM>/logs/<class>/select/vmui/`, see `../log-read-gate/feature.md`; for an existing store its `UiUrl`; vmui's `#/?query=...&g0.end_input=...` with the tenant), at most 2 KB and never with a value from the logs; without a UI address the comment says `No UI address is set for the log store.`

## Invariants

- **Statistics only.** Every query ends in `stats by (...)` with `| limit 10001`, over one absolute half-open window `_time:[S,E)`, with the admin filter after it in its own parentheses (`_time:[S,E) (<filter>)`), sent as a POST form to `/select/logsql/query` and answered as NDJSON. The products' names are an extra filter beside the query (`extra_stream_filters` when the name field is a stream field, else `extra_filters`), cut into scopes of at most 8 KB; the store forces them, so a filter cannot reach another product's lines. The form also carries the window as `start` and `end`, which bound the query whatever its text says: a filter that broke out of its parentheses still could not count lines outside the window. A tenant is the `AccountID`/`ProjectID` headers.
- **No credential reaches HSM.** The credentials check counts lines; it reads no value. The check (`CredentialPatterns`, RE2): a JSON value of 6 or more characters under the fixed keys (password, passwd, passphrase, secret, client/api/app secret, secret key, api key, access key, private key, api/access/refresh/id/auth/session/bearer token, token, signature; `_`, `-` or nothing between the words, any case, an optional `x-` prefix) or under the `jsonKeys` of the masking rules, at any depth of JSON written in JSON strings; FIX tags 554 and 925 (and the masking rules' `fixTags`) only in a logon (`35=A`) or user request (`35=BE`) message, with SOH, `|`, `;`, space or `^A` between fields. A placeholder (`***`, `<masked>`, `[REDACTED]`, `${VAR}`, `{{ }}`, the masking rules' replacements, ...) is not counted. `key=value` outside JSON is not counted. The corpus is `src/tests/HSMServer.Core.Tests/LogSensors/CredentialCorpus.cs`, run in .NET and in the store's own RE2.
- **A sensor is never deleted by the feature.** A stream, definition or product that stops having lines only stops being posted. A stream unseen for 7 days is forgotten (its `Last line` stops).
- **Created without a TTL**, whatever the folder's TTL template says (the inherited TTL policy is created switched off): silence is watched by an alert template on `Last line` or on the count, not by TTL. A sensor that exists (or that a user changed) is never touched: its alerts, TTL and description stay; a default alert removed by a user is not added again.
- **The first Error alerts.** A sensor created with a default alert gets an Ok/0 baseline at the start of its first window, so its first Error value is a change to Error.
- **One identity per stream.** A product's rows under several of its names, and streams whose path segments are the same after sanitising (`/`, `\` and tab become `_`, control characters dropped, at most 64 characters), are one stream: counts and sums added, maxima and averages by the largest, minima by the smallest. A module named like a product-level sensor of the product's type (or `Log sensors`) gets ` (module)` in its path (` (application)` before #2118). The suffix is decided when a path is built, from the type's sensors at that tick; the state keys a stream by its unsuffixed segments, so a restart or a new product-level sensor named like an existing module keeps one stream: from the next window its sensors are posted under the suffixed path, and the unsuffixed ones stop (left in place, like any sensor the feature stops posting). Lines stored before #2118 carry `application` and `log`, not `module` and `kind`, so they count as a stream with neither (`.logs/-/-/`), as a window that straddles the server's upgrade can show; HSM does not rewrite them. At most 500 streams per product per window; the rest are counted (`Excess`) and turn `.logs/Log sensors` false.
- **Nothing is silent** (CLAUDE.md rule 8; a user's blocking a sensor is not a loss): failed queries, windows skipped beyond the catch-up horizon and values a product's queue did not add are counted into the self-monitoring sensors (so is a `Bytes` not posted because a row has no readable `bytes`, whose `Lines` is posted all the same; logged once per job); each failing class and tenant is logged once until it recovers.
- **A tick never throws into its host** (rule 6): a failure is logged and the next tick goes on from the saved cursors.

## The schedule (`LogSensorScheduler`, `LogSensorPlanner`)

`LogSensorsService` (a hosted service, registered only while a store is configured) ticks every minute, first a minute after the start. Each tick:

1. **Jobs** from the log model (`ProductLogsService.GetLogSensorInputs`: root products with logs, not orphaned, with their names and tenants; the type sensors; the masking rules) and the store's targets: per storage class and tenant a `streams` and a `credentials` job over every product's names in that tenant, and a `definition` job per definition of a type over the names of that type's products. A type whose sensors row cannot be read has no definition jobs (and its products' diagnostic says so).
2. **Windows** on the period's grid from the epoch, read 2 minutes after their end (`Settle`). A new job reads only its latest settled window; a job behind reads its due windows oldest first, at most 4 per tick; windows older than the horizon (24 hours, or half the class's retention when that is shorter) are skipped and counted, once: a job's cursor never moves backwards, so the posts of windows still in flight at a skip do not take it back before the skip.
3. **Queries**: at most 2 at a time and 1 per class, 30 s each; no query starts later than 50 s after the tick began (the rest wait for the next tick). Streams run first in each class.
4. **Failures**: a class and tenant that cannot be read backs off 30 s, 1, 2, 4, 8, 15 minutes (a missing secret or a refused login straight to 15), and its other jobs wait too; a busy store (429, 503) is asked again at the next tick; a query the store refuses (another 4xx) backs off only its job.
5. **Posting**: each window's values go to the products' lanes (`ServerValueLanes`, shared with the table feed sensors: one bounded FIFO per product, at most 60 batches, the oldest dropped and counted). A job's cursor moves past a window once every product batch of it was handed to the queues.
6. **State**: the cursors and the streams (`LogSensorState`) are saved at the end of the tick, after waiting for the tick's posts within what is left of the budget, in the configuration database row `LogSensorState_`. A restart catches up its downtime within the horizon; a restart while lanes still hold batches can post a window again. The state follows the log model at each tick, so a churn of products, types or definitions does not grow it: the product-level postings of a product whose logs are no longer in use (or that is gone) are dropped, and so are, for the products in use, the postings of definitions their type no longer has or that belong to another type (a type whose sensors' row cannot be read keeps its own); a count sensor dropped that way is created again on its next window above 0. Streams stay until they are forgotten (7 days unseen), the cursors of gone jobs until the catch-up horizon. In memory, the per-product diagnostic, the classes and tenants no job reads and the gone jobs with nothing in flight go at the same time. The row is kept within 16 MB: past it the streams seen longest ago are forgotten a tenth at a time, then the product-level postings, then the cursors of jobs that no longer exist (oldest first; they hold nothing a live sensor needs), measured again after each step; logged as an Error, the streams and postings counted in `Values not posted`. The cursors of live jobs are never forgotten (a restart would post their windows again): a row they alone keep over the limit is written whole, logged once until it fits again and made an Error of `Values not posted` at every save.

A cursor off the grid (a period was changed) continues at the next grid end after it, so the first window reads a few minutes again.

## Configuration: `LogStore:Sensors`

Optional keys (`LogSensorsConfig`, written back on the resave): `StreamPeriodMinutes` (5), `CredentialsPeriodMinutes` (15), `CredentialsWindowMinutes` (60), `SettleMinutes` (2), `MaxConcurrentQueries` (2), `MaxConcurrentQueriesPerClass` (1), `QueryTimeoutSeconds` (30), `TickBudgetSeconds` (50), `CatchUpHorizonHours` (24), `MaxWindowsPerJobPerTick` (4), `MaxStreamsPerProduct` (500). A value out of range is warned at startup, naming the key, and the sensors run with the defaults; logs stay on.

## API / Public Contracts

Administrators only (`AuthorizeServerSettingsRead`/`Write`), on `ProductLogsApiController` and `ProductLogsMcpTools` over `ProductLogsAdministrationService`:

| REST | MCP | What |
|---|---|---|
| `GET /api/v1/logProductTypes/{name}/sensors` | `get_log_product_type_sensors` | The type's log-based sensors and their revision |
| `PUT /api/v1/logProductTypes/{name}/sensors` | `set_log_product_type_sensors` | Replaces them as a whole (at most 20); `expectedRevision` refuses a change over a newer one (409) |
| `GET /api/v1/products/{id}/logs/sensors` | `get_product_log_sensors` | The product's type sensors, the streams found in its logs, and the jobs that read them: the end of the last window each posted, its last error and next attempt; `running` false without a store |

A definition (`LogSensorDefinitionDto`): `id` (given as `sensor-N` when missing; keeps the sensor's state across a rename), `name`, `description`, `filter`, `stat`, `field`, `group` (`stream`, `product`), `periodMinutes`, `windowMinutes`, `unit`, `alert {operation, target}`. Checked (`LogSensorValidator`, 400 under `sensors[i].<field>`): a filter of at most 4 KB with no `|`, no `_time:` and no `#` (a comment to the end of the line) outside quotes, whose parentheses outside quotes never close below depth 0 and are all closed (quotes are `"..."` and `'...'` with backslash escapes, and backticks without; the bounds of `range[a, b)` count as one unit); a field name `^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$`: none for `count`, required for `sum`, `min`, `max`, `avg`, optional for `rate` (lines per second, or the field's sum per second); a known unit; an alert with a finite target; names unique, not `Lines`, `Bytes`, `Last line`, `Credentials in logs`, `Rule failures` or `Log sensors`, and valid path segments; at most 20 per type. Against the type's current definitions, a sensor that keeps its name (any case, whatever its id) keeps its kind of value: a `count` posts integers and every other statistic decimals to the same path, and the sensors already there keep their type, so switching between `count` and another statistic is a 422 under `sensors[i].stat` that says to rename it (a new name makes new sensors; one decimal statistic may change into another). A definition removed and later added back with the other kind is not caught here: its old sensors refuse the values, which the product's `.logs/Log sensors` names (see below). Then the store runs each query once over the last minute of the first class and tenant (scope `hsm-sensor-dry-run-2041-7f3c0e2a`), at most 4 at a time, each within 10 s and all within one 15 s deadline, so a slow store holds the save for 15 s at most: a query it refuses is a 422 under `sensors[i].filter`; a sensor the store could not check (away, busy, or no answer by the deadline) does not block the save, and the answer's `unchecked` names such sensors (absent when every one was checked). The save is journaled under the type (`Log-based sensors`) and does not change the type's revision or any host configuration version.

## Self-monitoring

Under the server's own product, after every tick (`LogSensorsSelfSensors`):

| Sensor | Value | Status and alert |
|---|---|---|
| `Log store/Sensors from logs/Lag` | TimeSpan: how far the slowest job is behind its latest readable window | Error above 30 minutes, alert on the change |
| `Log store/Sensors from logs/Failed queries` | Int, per tick; the comment names the classes and tenants whose last query failed | — |
| `Log store/Sensors from logs/Skipped windows` | Int, per tick: windows older than the horizon, never read | Error above 0, alert |
| `Log store/Sensors from logs/Values not posted` | Int, per tick: values a product's queue did not add, a full lane dropped, a window cut off at 10 000 rows (one per window), or a stream's `Bytes` whose rows had no readable `bytes` | Not counted: values for a sensor a user blocked (deliberate; the comment says how many, the status stays Ok) and values at a path that holds something else (a configuration problem the product's `.logs/Log sensors` names). Error above 0, alert; also Error when streams or postings were forgotten at the state row's size limit, or when the cursors of live jobs alone keep it over that limit (the comment says which) |

## Cost

Measured 2026-12-05 against VictoriaLogs v1.55.0 in Docker Desktop (24 CPUs, 16 GB) on the development machine: the credentials query over **1 000 000 lines in one hour** of one tenant (90 % JSON access lines, 5 % FIX orders, 5 % masked logins, 0.1 % planted credentials) took **1.57 s** (1565, 1577, 1569 ms over three runs) and counted all 1000 planted lines; ingesting them took 4.2 s. The check runs every 15 minutes per class and tenant, so its cost is about 0.2 % of one store core per million lines an hour. Re-measure with `HSM_VICTORIALOGS_TESTS=1 HSM_VICTORIALOGS_PERF=1` (`TheCredentialsCheck_OverAMillionLines_IsTimed`).

## Key Files

| File | Purpose |
|---|---|
| `src/server/HSMServer.Core/LogSensors/LogSensorScheduler.cs` | Ticks, concurrency, backoff, cursors, posting, diagnostics, `JobsOf`/`StreamsOf` |
| `src/server/HSMServer.Core/LogSensors/LogSensorPlanner.cs` | Jobs and windows as pure functions |
| `src/server/HSMServer.Core/LogSensors/LogSensorQueries.cs` | The LogsQL, scopes and UI links |
| `src/server/HSMServer.Core/LogSensors/CredentialPatterns.cs` | The RE2 patterns of the credentials check |
| `src/server/HSMServer.Core/LogSensors/LogSensorResults.cs` | Rows into values: merging, paths, comments, defaults |
| `src/server/HSMServer.Core/LogSensors/LogSensorState.cs`, `DatabaseLogSensorStateStore.cs` | Cursors and streams, persisted |
| `src/server/HSMServer.Core/LogSensors/LogSensorDefinition.cs`, `LogSensorValidator.cs`, `LogSensorDryRun.cs` | The definitions, their checks and the store's dry run |
| `src/server/HSMServer.Core/Cache/ServerValueLanes.cs`, `IServerSensorValues.cs` (`ServerSensorDefaults`) | The bounded lanes and the defaults of a created sensor (default alert, TTL off, baseline) |
| `src/server/HSMServer/LogStore/LogSensorsService.cs`, `.../Nodes/LogSensorsSelfSensors.cs` | The hosted service and its self-monitoring |
| `src/server/HSMServer/Model/ManagementApi/ProductLogs/LogSensorsDtos.cs`, `LogSensorsDtoMapper.cs` | The wire shapes |

## Storage / Persistence

Configuration database: `LogTypeSensors_<type>` per product type (its definitions and revision; removed with the type), `LogSensorState_` (cursors, streams). The values are ordinary sensor history.

## Dependencies

- Depends on: the store connection and its read client (`features/server/log-store/feature.md`), the log model (`features/server/product-logs/feature.md`), the shared LogsQL name filter (`LogsQlFilter`) and the query addresses (`ILogQueryAddresses`, `features/server/log-read-gate/feature.md`), the server-posted values of `features/server/table-feed-sensors/feature.md`.
- Used by: the administration page (step 8).

## Tests

See `tests.md`.

## Known Issues / Limitations

- A restart while lanes still hold batches posts those windows again (their cursors were not saved).
- An average merged across a product's names or colliding streams is the largest of the averages, not a weighted one.
- A store answering more than 10 000 rows for a window is cut off; the rest of that window is not posted (logged once per job, counted in `Values not posted`).
- HSM's own queries do not go through the read gate (#2039): the scheduler reads with the store's read login; only the links in the comments point at the gate's vmui for the bundled store, where the reader's own filter applies.
