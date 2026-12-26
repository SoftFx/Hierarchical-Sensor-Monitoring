# Tests: Product logs: sensors from logs

> Owner: server | Last reviewed: 2026-12-11 | Canonical: yes
> Scope: the test matrix of `feature.md` in this folder (#2041).

---

| Area | Test class (`src/tests/HSMServer.Core.Tests/`) | What it pins |
|---|---|---|
| Client | `LogStore/VictoriaLogsClientTests.cs` | The query as a POST form, extra filters, the window as `start` and `end`, NDJSON rows, the row cap, 4xx as `Refused` and 429/503 as `Busy` |
| Queries | `LogSensors/LogSensorQueriesTests.cs` | The query's text, the half-open window, quoting, scopes of at most 8 KB, the UI link (tenant, window, at most 2 KB) |
| Defaults | `LogSensors/ServerSensorDefaultsTests.cs` | The default alert once and journaled; a value for a product deleted meanwhile refused, nothing recreated; a blocked sensor and a path of another type answered so they can be told apart; the first Error alerts after the baseline; a removed alert not added again; an existing sensor untouched; the TTL off whatever the folder template |
| Plan | `LogSensors/LogSensorPlannerTests.cs` | One job per class and tenant with names; windows on the grid, catch-up, horizon and skipped windows |
| Results | `LogSensors/LogSensorResultsTests.cs` | Paths and segments, merging, the module suffix (one stream across a restart), the stream cap, comments and links, `Last line`; `Bytes` beside `Lines` (merged, above the largest int, unit bytes) and not posted, but counted, when a row has no readable `bytes` |
| Scheduler | `LogSensors/LogSensorSchedulerTests.cs` | Windows asked, cursors saved and caught up after a restart, a skip while windows are in flight neither undone nor counted again, backoff of a target and of a refused job, a busy store, concurrency and budget, the diagnostic, `JobsOf`; a churn of products and tenants keeps the state and the in-memory maps bounded and the row round-trips; values for a blocked sensor counted apart, not lost; a value at a path of another type named by the product's diagnostic until added again; a row over its limit forgets the oldest streams (counted), then the cursors of gone jobs oldest first until it fits; live cursors alone over it are kept and reported at every save; a row without `bytes` posts its `Lines` and counts the `Bytes` in `Values not posted` |
| Service and self-monitoring | `LogSensors/LogSensorsSelfSensorsTests.cs` | The four sensors, their statuses and alerts; the failing targets in the comment; values for blocked sensors in the comment with the status Ok; streams forgotten at the state limit, and a row live cursors keep over it, as Errors of `Values not posted`; the service ticks then posts |
| Configuration | `LogStore/LogStoreConfigTests.cs` (`Sensors_*`) | Defaults written back, values read, problems warned with the defaults kept and logs on; the two keys of the removed credentials check neither read, warned nor written back |
| Surface | `Controllers/ProductLogsApiControllerTests.cs`, `Mcp/HsmMcpServerRegistrationTests.cs`, `Mcp/HsmMcpWireTests.cs` | Administrators only; the product's streams and jobs with and without a store, over REST and MCP; the MCP tools registered |
| Real store | `LogSensors/LogSensorsVictoriaLogsTests.cs` (`HSM_VICTORIALOGS_TESTS=1`, Docker) | Against VictoriaLogs v1.55.0: half-open windows, tenant isolation and scoping through the scheduler, `Bytes` as UTF-8 bytes of the messages; a refused query; a 12 KB scope; a paused store times out and the next tick catches up; the `start` and `end` of a query alone keep it to the window |
| Storage | `src/tests/HSMDatabase.LevelDB.Tests/EnvironmentDBTests/ProductLogsRowsTests.cs` | The `LogSensorState_` row; it and a stored `LogTypeSensors_` row are not taken for sensors |
| What the removed sensors left (#2034) | `LogSensors/LogSensorStateUpgradeTests.cs`, `ProductLogs/StoredTypeRowsTests.cs`, `ProductLogs/StoredJournalRecordsTests.cs` | Over real databases, with rows as the earlier build wrote them: the counts go on from their cursor and every line is counted once across restarts, nothing is posted for the removed sensors, their cursors are no lag and are dropped after the horizon; the `LogTypeSensors_` rows, unreadable ones among them, are byte for byte as they were after the types are changed, deleted and created again and after restarts; the journal records are listed and opened |

Not covered: the hosted service's one-minute schedule.
