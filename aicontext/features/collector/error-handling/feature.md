# Feature: Error Handling & Diagnostics

> Owner: collector | Last reviewed: 2026-06-10 | Canonical: yes
> Scope: Collector - exception isolation, deduplication, and diagnostic reporting

---

## Description

DataCollector must never crash the host application. All exceptions from sensor callbacks, scheduler ticks, queue loops, and lifecycle events are caught, deduplicated, and routed to logging and diagnostic sensors.

---

## Business Rules / Invariants

### Exception Isolation

- Every `ScheduledTask` callback is wrapped: exceptions go to the task's `onError` callback, never propagate, never kill the scheduler loop (see `scheduling/feature.md`).
- Sensor `GetValue` exceptions → `HandleException` → deduplicated logging + a value with `status=Error, comment=ex.Message` is still sent (timer sensors).
- Lifecycle events / listeners: per-handler catch; one failing subscriber doesn't block others or the transition.
- `Dispose()` wraps each component's dispose; one failure doesn't prevent the rest.
- `LoggerManager` swallows logger exceptions themselves (try/catch around every `ICollectorLogger` call).

### Error routing map

| Source | Route |
|---|---|
| Sensor exception | `DataProcessor.AddException(path, ex)` → MessageDeduplicator → log + `CollectorErrorsSensor` |
| Queue loop failure (retry-forever) | `DataProcessor.AddQueueLoopError(queueName, ex)` → MessageDeduplicator (prevents one log per `PackageCollectPeriod` for a poison package). A package the sender failed (`PackageSendFailedException`) is keyed by its message alone since 3.6.4: with the stack trace in the key, the first pass of the loop and the later ones were two entries for one failure |
| Failed send of the built-in HTTP sender | One report per cause and window (#1659 A4, 3.6.4). **The final failure of a send** is reported by the queue, which gets the cause back in `PackageSendingInfo.Error` (`AddQueueLoopError`, or `ReportRejectedPackage` for a refused registration); the sender adds no Error line of its own (it wrote one per send, and the command handler a second one with the raw response body). **An attempt the data/priority/file pipeline repeats inside the send**, which nothing above the send sees when a later attempt succeeds, goes `HsmHttpsClient.ReportError` → `IErrorReportingSender` sink → `DataProcessor.AddError` → MessageDeduplicator → log + `CollectorErrorsSensor`, with a text that names the cause only, spelled as in the queue's report (`Failed to send data. <exception message and its innermost cause>`, `Failed to send data. Code: 503 (Service Unavailable).`). The attempt number and the payload size differ from send to send and would defeat the deduplication, so they are at Debug. Before 3.6.4 every attempt and every failed send wrote its own Error line, so an outage flooded the log. The sink is set only on a sender the collector created itself: a sender the host passed in `CollectorOptions.DataSender` keeps its own logger, and a custom `IDataSender` reports however it likes. A collector publishes the sender it created into its options, so a second collector built from the same options instance shares that sender: the attempts of its sends are then reported through the first collector's channel (its log and its `Collector errors`), and after the first collector is disposed only the first occurrence of a text is still logged |
| Fault of a built-in source that is not one sensor (top-CPU sample failed as a whole) | `SensorsStorage.ReportError` → `DataProcessor.AddError` → MessageDeduplicator, as `top-CPU sampling error: <message>`, the native collector's line (#1659 A8, 3.6.4). The per-process catches inside a sample stay silent: a protected or exiting process refusing its CPU time is the normal case |
| Collector session (3.9.0) | The session reports its own state: up and ended at Info; an upgrade that cannot be opened through `AddError` (deduplicated: the same refusal repeats with the same words); a session that cannot exist on the host through `AddError` on every Start (3.9.2; once per sender before, so a restarted collector was not told again); a value larger than a frame and a file value on a session through `AddError`, both counted as overflow (4.2.0: a file value above a quarter of the frame goes on the file connection when the server has one; one that is not stored there is said and counted in the same file queue, `../large-files/feature.md`). Large files of the large-file API are counted under the queue `Large files`. A package that got no answer on the session (no session, a failed write, no ack in time) is Debug in the queue, not an error per cycle: the session's end is what is reported (`../http-client/feature.md`) |
| Server refused a registration (4xx) | `DataProcessor.ReportRejectedPackage` → MessageDeduplicator (#1659 A2, see `data-pipeline/feature.md`) |
| Validation reject (NaN/null/bad status) | `DataProcessor.LogDroppedValue(path, reason)` — Debug level |
| Shutdown discard | `LogDiscardedItems(count, queueName)` — Info level, one line per queue: what the stop drain left in the queue plus the items of a send the drain gave up (#1748) |
| A send the stop drain gave up | Error, directly to the logger, once per stop at most: `<queue> flush gave up a send that did not return after the stop budget cancelled it: IDataSender ignores cancellation. Its N item(s) are counted as discarded.` Written only for a sender that is still away 250 ms after the budget cancelled it; a send that comes back in that time is not an error and is not mentioned (#1748, `data-pipeline/feature.md`). Before, the line was written whenever the budget fired during a send, also for a sender that honoured the cancellation |
| Queue overflow / retry drop | `QueueOverflowSensor` (never suppressed — see `data-pipeline/feature.md`). **Without that sensor** the drops are counted and reported once when the collector stops, at Error: `Collector stop: N value(s) dropped from the full send queue during this run (Queue overflow sensor not registered).` (#1659 A5, 3.6.4; the native collector's line, #1508). Before 3.6.4 a collector without the queue diagnostics group lost them in silence |

### MessageDeduplicator

- Window `ExceptionDeduplicatorWindow` (default 1 h); cache cap `MaxDeduplicatedMessages` (default 1000), oldest-expiry eviction when full.
- First occurrence logged immediately; repeats within the window counted; on expiry flushed once with count ("message N times").
- **Zero window** = invoke the action immediately and `return` (the missing return once caused double logging — regression-guarded).
- Cleanup runs on a `ScheduledTaskHandle` through the per-collector scheduler.
- Lock protects the cache; `_messagesToDelete` is a reused scratch list (safe under the lock).

### Errors reported while the collector takes no values (#1772)

A sensor value is taken only while the collector accepts data (Starting, Running, Stopping). An error the deduplicator lets through at another time goes to the log at once, as always, and is **kept** for `Collector errors` (`Core/PendingCollectorErrors.cs`) — before the first `Start()` (the configuration mistakes of a host: a second `AddNetworkConnectionFailuresRate` with another period, a refused sensor, an unsupported OS call) and between a `Stop()` and the next `Start()`. Before, such an error reached the log only, so a host without a logger never saw it, and the deduplication window then hid its repeats.

- **Delivered when the collector becomes Running**, before the `Running` handlers and after the sensors are registered (`DataProcessor.OnRunning`, called under the lifecycle gate right after `CompleteStart`). A failed start (rollback to Stopped) keeps them for the next Start.
- **One value per message**, with the number of times it was let through meanwhile in the deduplicator's wording (`message N times`). With a deduplication window, repeats inside the window are counted by the deduplicator and reported when the window ends, as for a running collector; the kept value stands for the reports the deduplicator let through before Start.
- **Bounded** by `MaxDeduplicatedMessages` distinct messages (the deduplicator's own bound). When full, the oldest kept message is dropped and counted; the delivery ends with `N more collector error(s) reported while the collector was not running were not kept: more than M different errors waited for the start.` Each dropped one is in the log already.
- **`AddCollectorErrors()` order does not matter before Start**: the sensor is looked up at delivery. A host that never adds it gets nothing on the wire; the kept errors are dropped at Running (not accumulated), and a collector never started keeps at most the bound and frees it on `Dispose()`. A report after `Dispose()` is not kept.
- **Starting and Stopping** take values, so an error then goes straight to the sensor as before.
- **A send the collector refuses is kept too.** The send says whether the collector or its queue refused the value because it no longer takes values (`CollectorErrorsSensor.SendCollectorErrorRefusedByStoppedCollector` → `SensorBase.SendValueRefusedByStoppedCollector` → `DataProcessor.AddValue`, all internal). That covers a Stop that ends between the check and the send, and an error raised during Stopping after the data queue was drained (the server's refusal of a log folder report the drain sent last, #2118): both are delivered at the next Running. If a delivery ran in between (the collector was started again), the error is sent again instead of kept; that can happen only once per full Stop and Start, so there is no busy loop.
- **Thread safety**: the "send now or keep" decision and the take of the kept errors happen under one lock, and the status is Running before the take, so an error reported concurrently with `Start()` is delivered exactly once (`Errors_reported_from_many_threads_across_Start_arrive_once_each` holds the start in Starting and asserts that both paths were taken; `Error_refused_because_a_Stop_ended_between_check_and_send_is_kept_for_the_next_Start` forces the Stop between check and send through a test hook). A failing send never reaches the reporter.
- Tests: `PreStartCollectorErrorsTests` (net472 in the unit project, net8.0 linked into the integration project) and `TcpFailureRateTests.A_second_period_refused_before_Start_reaches_Collector_errors_after_Start` (the issue's repro, asserted on the sensor value).
- The native collector does not keep them yet (`PostCollectorError` posts through `AddValueJson`, which drops a value while the collector is not accepting data); see the parity note under "Native port".

### Diagnostic Sensors

- `CollectorErrors` — receives deduplicated error messages, including those reported before Start (above).
- `QueueOverflow` — overflow + retry-drop counts per queue; lost table rows under the queue "Table rows" (#1846, `table-sensors/feature.md`).
- `PackageProcessTime`, `PackageDataCount`, `PackageContentSize` — send statistics; suppressed after the stop drain boundary (#1075, see `data-pipeline/feature.md`).

---

## Key Files

| File | Purpose |
|---|---|
| `Exceptions/MessageDeduplicator.cs` | Bounded dedup cache with periodic cleanup; an internal overload hands the receiver the message and its count apart (#1772) |
| `Core/PendingCollectorErrors.cs` | Sends a let-through error to `Collector errors`, or keeps it (bounded, coalesced) until the collector runs (#1772) |
| `Logging/LoggerManager.cs`, `NLogLogger.cs`, `ICollectorLogger.cs`, `LoggerOptions.cs` | Logging stack (NLog default, custom loggers, swallow-all) |
| `Core/DataProcessor.cs` | Routing entry points (AddException, AddQueueLoopError, AddError, ReportRejectedPackage, LogDroppedValue, the stop-time overflow report) |
| `Core/DataCollector.cs` | Lifecycle event isolation, dispose isolation |

---

## Native port (C++)

The native core (`src/native/collector`, #1095) mirrors the isolation + dedup contract:
a swallow-all `InvokeIsolated` wrapper guards every host callback (lifecycle listeners,
the pluggable log sink, function-sensor callbacks, the scheduler action) so a throwing
one neither crosses the C ABI boundary nor breaks the collector; a `MessageDeduplicator`
collapses repeated error messages within `exception_deduplicator_window_ms`
(count-suffix flush, capacity + oldest-expiry eviction), and **zero window logs
immediately** (the same regression-guarded contract). Error routing funnels validation
drops, shutdown discards and metric-source read failures through the deduplicator.

Since #1426 an emitted error line goes to BOTH sinks the managed `MessageDeduplicator` action uses:
the C-ABI log sink **and** the `.module/Collector errors` sensor, when the host registered it
(`hsm_collector_add_default_sensor(HSM_DEFAULT_COLLECTOR_ERRORS)` records its path). Only messages
that survive deduplication are posted, so a storm collapses on the wire exactly as it does in the
log, and a thread-local reentrancy latch keeps a failure raised *while* publishing an error from
recursing (it still reaches the log). A metric-source read failure is formatted as
`Sensor: <path>, <reason>`, taking the shape of managed `AddException`'s
`Sensor: {SensorPath}, {ex}`. Only the prefix and the reason are shared: managed interpolates the
whole exception (type + message + stack trace), so the two texts are not byte-identical.
Requirement this places on callers: `LogError` must never be called while holding the collector
mutex, since publishing takes it.

Verified by `native_logger_*`, `native_metric_sample_error_is_reported` and
`native_lifecycle_listener_exception_is_isolated` unit tests, plus the
`metric_source_contract.hsmtest` corpus case in both drivers. C ABI:
[`docs/native-collector-c-abi.md`](../../../../docs/native-collector-c-abi.md).

## Known Issues / Limitations

- Native parity gap (#1772): an error the native collector reports while it is not accepting data (before Start, between runs) reaches the log sink only — `PostCollectorError` → `AddValueJson` returns without enqueueing — and an error reported before `HSM_DEFAULT_COLLECTOR_ERRORS` is added has no path at all. The managed collector keeps them for the next Running (above). A `ReportLogFolder` call refused while the collector is stopped (no module, a blank folder, a bad kind; #2118) is such an error. An error raised during Stopping after the drain is not: it stays in the native value queue and the next Start sends it, as in the managed collector (`LogFolderReportTests.A_refusal_of_the_report_the_drain_sends_is_logged_once_and_sent_once_by_the_next_Start`).

- Deduplication is exact-string; messages differing only by timestamp/address are not grouped.
