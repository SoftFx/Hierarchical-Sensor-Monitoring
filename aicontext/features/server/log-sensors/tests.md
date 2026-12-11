# Tests: Product logs: sensors from logs

> Owner: server | Last reviewed: 2026-12-05 | Canonical: yes
> Scope: the test matrix of `feature.md` in this folder (#2041).

---

| Area | Test class (`src/tests/HSMServer.Core.Tests/`) | What it pins |
|---|---|---|
| Client | `LogStore/VictoriaLogsClientTests.cs` | The query as a POST form, extra filters, the window as `start` and `end`, NDJSON rows, the row cap, 4xx as `Refused` and 429/503 as `Busy` |
| Queries | `LogSensors/LogSensorQueriesTests.cs` | The half-open window, each statistic, quoting, scopes of at most 8 KB, the UI link (tenant, window, at most 2 KB) |
| Credentials | `LogSensors/CredentialPatternsTests.cs`, `CredentialCorpus.cs` | Every positive of the corpus counted, every negative not, in .NET's engine; the masking rules' keys, tags and replacements |
| Definitions | `LogSensors/LogSensorValidatorTests.cs`, `ProductLogs/ProductLogsServiceTests.cs` | Every refusal of the validator (a sensor keeping its name with another kind of value, with any id, while a renamed one is accepted; a filter that could leave its parentheses: an unbalanced `)` or `(`, a `#` comment; quoted parentheses and range bounds accepted); the row, revision, conflict, journal, unreadable row, removal with the type |
| Defaults | `LogSensors/ServerSensorDefaultsTests.cs` | The default alert once and journaled; a value for a product deleted meanwhile refused, nothing recreated; a blocked sensor and a path of another type answered so they can be told apart; the first Error alerts after the baseline; a removed alert not added again; an existing sensor untouched; the TTL off whatever the folder template |
| Plan | `LogSensors/LogSensorPlannerTests.cs` | Jobs per class and tenant; windows on the grid, catch-up, horizon and skipped windows |
| Results | `LogSensors/LogSensorResultsTests.cs` | Paths and segments, merging, the module suffix (one stream across a restart and when a product-level sensor named like its module is added), the stream cap, posting sets, comments and links, `Last line`; `Bytes` beside `Lines` (merged, above the largest int, unit bytes) and not posted, but counted, when a row has no readable `bytes` |
| Scheduler | `LogSensors/LogSensorSchedulerTests.cs` | Windows asked, cursors saved and caught up after a restart, a skip while windows are in flight neither undone nor counted again, backoff of a target and of a refused job, a busy store, concurrency and budget, the diagnostic, `JobsOf`; a churn of products, types and definitions keeps the state and the in-memory maps bounded and the row round-trips; an unreadable type keeps its postings; values for a blocked sensor counted apart, not lost; a value at a path of another type named by the product's diagnostic until added again; a row over its limit forgets the oldest streams (counted), then the cursors of gone jobs oldest first until it fits; live cursors alone over it are kept and reported at every save; a row without `bytes` posts its `Lines` and counts the `Bytes` in `Values not posted` |
| Service and self-monitoring | `LogSensors/LogSensorsSelfSensorsTests.cs` | The four sensors, their statuses and alerts; the failing targets in the comment; values for blocked sensors in the comment with the status Ok; streams forgotten at the state limit, and a row live cursors keep over it, as Errors of `Values not posted`; the service ticks then posts |
| Configuration | `LogStore/LogStoreConfigTests.cs` (`Sensors_*`) | Defaults written back, values read, problems warned with the defaults kept and logs on |
| Surface | `Controllers/ProductLogsApiControllerTests.cs`, `Mcp/HsmMcpServerRegistrationTests.cs`, `Mcp/HsmMcpWireTests.cs` | Administrators only; the dry run's 422; a slow store holds the save for the check's deadline only, and the answer names the sensors saved unchecked; the product's sensors with and without a store; the MCP tools registered |
| Real store | `LogSensors/LogSensorsVictoriaLogsTests.cs` (`HSM_VICTORIALOGS_TESTS=1`, Docker) | Against VictoriaLogs v1.55.0: half-open windows, tenant isolation and scoping through the scheduler, `Bytes` as UTF-8 bytes of the messages; the credentials corpus in RE2; every statistic; a refused query; a 12 KB scope; a paused store times out and the next tick catches up; a filter that escapes its parentheses still counts only the window; with `HSM_VICTORIALOGS_PERF=1` the credentials check over a million lines |
| Storage | `src/tests/HSMDatabase.LevelDB.Tests/EnvironmentDBTests/ProductLogsRowsTests.cs` | The `LogTypeSensors_` and `LogSensorState_` rows |

Not covered: the masked corpus through the real Vector (the host masking and the check are each tested against the corpus, not chained); the hosted service's one-minute schedule.
