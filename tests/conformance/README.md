# Collector conformance corpus (`.hsmtest` DSL)

The single parity oracle for every DataCollector implementation (epic #1093,
workstream #1094). Test cases are **data files**, owned once in this
directory; each language ships a thin **driver** that maps DSL verbs to its
collector API and evaluates expectations against captured payloads. Drivers
contain **zero test logic** — all semantics live in the scenario files. A
third language joins by writing one driver; the corpus is untouched.

Current drivers:

| Driver | Runner | Fixture discovery |
|---|---|---|
| .NET (canonical) | `src/collector/HSMDataCollector.Tests/CollectorConformanceTests.cs` | auto: globs `collector/*.hsmtest` (non-recursive), plus `collector/windows/*.hsmtest` on Windows |
| native C++ | `src/native/collector/tests/hsm_collector_tests.cpp` | explicit: `add_conformance_test` in the native `CMakeLists.txt` |

CI: `collector-unit-tests` runs the corpus through the .NET driver;
`native-collector-conformance.yml` builds the native driver and runs it on
Windows + Linux. **A new fixture must land in the same PR as its .NET verb
support and its CMake registration** — the .NET driver discovers it
automatically and would otherwise fail on unknown verbs.

## File format

```
# comment (whole-line only)
case_name|action|arg1|arg2|...
```

- One step per line, fields separated by `|`. There is no escaping — an arg
  cannot contain `|` or a newline (use text tokens below for hard-to-type
  content).
- Lines starting with `#` and blank lines are skipped.
- All steps sharing a `case_name` form one test case, executed in file order.
  Cases are independent: each gets a fresh collector/state; case order within
  a file is not guaranteed across drivers.
- Files are UTF-8 with **LF endings, enforced by `.gitattributes`** (the
  corpus must be byte-identical on every platform).
- Avoid *trailing* empty fields (`...|`) — `std::getline`-based splitting
  drops them; make trailing optional args explicit or omit them.
- Header convention: start each fixture with a comment block naming the
  contract area and documenting any verbs it introduces (`# verb|arg|...`).

### Text tokens

Args are literal text except these tokens, expanded by every driver:

| Token | Expands to |
|---|---|
| `token:null` | language null (C# `null` / C++ `nullptr`) |
| `token:blank` | `" \t "` (whitespace-only) |
| `token:json-special` | `quote"slash\tab<TAB>newline<LF>` |
| `token:control-01` / `-02` / `-1f` | strings embedding U+0001 / U+0002 / U+001F |
| `repeat:<ch>:<count>` | `<ch>` repeated `<count>` times |
| `NaN`, `Infinity`, `-Infinity` | IEEE-754 specials (double args only) |
| `Ok`, `Warning`, `Error` | sensor status names (raw numeric in `*_raw` verbs) |

## Canonical payload text

Expectations match against a **canonical serialized text** of each captured
payload — fixed field order, invariant culture, doubles in the .NET Core 3.0+
shortest round-trip format (what `double.ToString("R")` and System.Text.Json
print on .NET 8: shortest digits, fixed notation for decimal exponents -4..16,
otherwise `dE±XX` — `1E+17`, `1E-05`). The managed driver runs on net48, whose
own `"R"` differs (17-digit fallback, scientific from 1e15), so it computes that
text itself (`CanonicalDoubleText`, #1528); the native formatter writes it
directly. Caveat: the managed driver finds the shortest digits with net48's own
`ToString("E..")`/`double.Parse`, which mis-round about 1% of arbitrary 16-17 digit
doubles (a computed bar mean, an unrounded rate); every corpus value is checked
to round-trip exactly on net48, so a new 16-17 digit case must be verified on
BOTH drivers before it lands. Both drivers emit the identical shape; it is part
of the contract:

```
instant:  {"Type":N,"Path":"...","Value":V,"Status":N,"Comment":"..."}
bar:      {"Type":N,"Path":"...","Min":m,"Max":M,"Mean":u,"First":f,"Last":l,
           "Count":c,"OpenTimeMs":o,"CloseTimeMs":e,"Status":N,"Comment":"..."}
file:     {"Type":6,"Path":"...","Value":"utf8 content","Name":"...",
           "Extension":"...","Status":N,"Comment":"..."}
```

`Type` is the numeric wire discriminator (bool 0, int 1, double 2, string 3,
int bar 4, double bar 5, file 6, rate 9, enum 10). `OpenTimeMs`/`CloseTimeMs`
are unix milliseconds. String fields are JSON-escaped (`"` `\` control chars).
**Native-only bar field.** The native driver's bar text also carries `"StdDev":s|null` right after
`"Mean"` (#1509: the bar's population standard deviation, a double on both bar flavors, `null` when
unknown). The managed collector does not compute it (owner decision 2026-10-07, #1529,
`docs/decisions/0009-bar-stddev-native-only.md`), so the managed text has no such field and the native
`dump_payloads_to` strips it to keep the fuzzer dumps byte-comparable.

**Native-only fixtures.** `collector/native/*.hsmtest` holds scenarios only the native collector
satisfies by an owner decision — today `bar_stddev_contract.hsmtest` (#1529). The managed driver's
discovery is non-recursive, so it never reads them; the native driver registers them in CMake like any
fixture. A case moves back into the shared fixtures when the managed collector gains the behavior.

**Windows-only fixtures.** `collector/windows/*.hsmtest` holds scenarios for sensors that exist only
on Windows and whose registration can therefore be asserted only there (today
`tcp_failure_rate_contract.hsmtest`, #1659 B2). That fixture pins the registration only. The two rules of
#1752 around the sensor (asked for twice, the first period stays; a tick on which neither address
family can be read is reported) have no scenario: the period is not on the wire, and the report needs
an OS read failure no driver can cause. Their per-language tests are named in
`aicontext/features/collector/default-sensors/feature.md`. Both drivers run the folder on Windows and nowhere
else: the managed driver adds it to its discovery when the host is Windows, the native driver
registers its fixtures in CMake under `if(WIN32)`. A scenario that can be written so that it passes
on every platform belongs in the shared folder, not here.

## Verb catalog

Status args accept `Ok|Warning|Error`; `sensor_index`/`bar_index`/`idx` index
into the per-case creation order of that sensor kind (0-based).

### Collector lifecycle

| Verb | Semantics |
|---|---|
| `create_collector` | collector + recording sender, default queue limits |
| `create_collector_with_identity\|computer_name\|module` | identity affects payload path prefix |
| `create_collector_with_limits\|max_queue_size\|max_values_in_package\|collect_period_ms` | queue/batching limits |
| `expect_create_collector_rejected\|access_key\|server_address[\|port]` | options validation throws |
| `create_collector_sending_registrations\|max_values_in_package\|collect_period_ms\|request_timeout_ms` | (#1751) a collector whose registrations reach the sender of the case, so that one record holds its registration sends and its value sends; see **Sends by kind** below. `request_timeout_ms` is the collector's request timeout, and so its stop budget (clamped to 1..5 s) |
| `start` / `stop` | lifecycle transitions (graceful stop flushes the data queue) |
| `dispose` | (#1751) dispose the collector: the terminal stop, whose drain has the short budget (1 s at most). What the sender recorded stays readable for the assertions that follow |
| `repeat_start_stop_add\|cycles\|sensor_index\|status\|comment_prefix` | restart cycling with one add per cycle |
| `stop_expect_under_ms\|bound_ms` | stop must return within the bound (shutdown boundedness) |
| `sleep_ms\|milliseconds` | wall-clock wait — rollover and sampled-bar partial-post cases only, keep rare |

### Sensor creation

| Verb | Semantics |
|---|---|
| `create_int_sensor\|path` (also `bool`, `double`, `string`, `enum`) | instant sensor |
| `create_int_sensors\|count\|path_prefix`, `create_mixed_instant_sensors\|count\|path_prefix` | bulk creation for cardinality cases |
| `create_last_int_sensor\|path\|default_value` (also `bool`, `double`, `string`) | last-value sensor; default posts on stop if never updated |
| `create_int_bar_sensor\|path\|bar_period_ms\|post_period_ms` | `post_period_ms=0` ⇒ inert periodic posting; `BarTickPeriod` always inert |
| `create_double_bar_sensor\|path\|bar_period_ms\|post_period_ms\|precision` | double bar with rounding precision |
| `create_int_bar_sensor_with_partial_posts\|path\|bar_period_ms\|bar_tick_ms\|post_period_ms` | (#1428) a push-fed IntBar (values via `add_bar_int`) on the built-in bar schedule: a partial of the in-progress bar every `post_period_ms` (aligned) with a stable OpenTime, and a roll on the `bar_tick_ms` tick that publishes the closed bar without a further value. C#: `CreateIntBarSensor` with a live tick/post (`PublicBarMonitoringSensor`, base of the queue-diagnostic bars); native: the same test hook without a sample source (the queue-diagnostic / network-speed bar path) |
| `create_sampled_double_bar_sensor\|path\|bar_period_ms\|bar_tick_ms\|post_period_ms\|precision` | (#1428) the machinery behind the metric-driven default bars (Total CPU, Free RAM, Process CPU/memory/threads): a driver-owned source is sampled every `bar_tick_ms` (the n-th sample is n) into a bar aligned to `bar_period_ms`, and a partial of the in-progress bar is posted every `post_period_ms` (aligned to multiples of it) with a stable OpenTime; stop flushes the partial. C# registers a `CollectableBarMonitoringSensorBase` subclass; native uses the test-only hook `hsm_collector_test_create_sampled_bar_sensor` + a counting metric-source factory. Wall-clock: pair with the timing-immune bar invariants below |
| `create_failing_metric_sensor\|path\|post_period_ms\|message` | (#1426) a Double value sensor whose live read FAILS every tick with `message`, leaving the source usable. Native binds a metric source answering `HSM_METRIC_READ_SAMPLE_ERROR`; C# registers a `MonitoringSensorBase<double>` whose `GetValue` throws the same message. Both must then route the failure to the error channel (deduplicated log + `.module/Collector errors`, as `Sensor: <path>, <reason>`) and post one value per period with the default value, status Error and the message as the comment |
| `create_disk_prediction_sensor\|path\|calibration_requests\|post_period_ms\|refresh_period_ms\|free_space_start\|drain_per_second` | (#1426, reworked in #1445) the "Free space on disk prediction" sensor over a SCRIPTED free-space series (free space changes linearly with elapsed time — a function of the clock, not of the call count, so both drivers see the same series), with fixture-sized periods; the catalog row runs 5 min posts / 10 min sampling / 3 calibration requests (#1445: the estimate has to describe hours, not minutes, so the sampling period and the smoothing factor `a = 1/37` are chosen together for a mean sample age of exactly 6 h). `drain_per_second` is SIGNED: positive drains the disk, zero holds it flat, negative frees space, which is how the idle and growing states are reached. The source samples free space every `refresh_period_ms` to feed the SIGNED drain-speed EMA (every interval folded, `prev*(1-a) + cur*a`, calibration counted on that sampling clock) and posts a TimeSpan every `post_period_ms`. Exactly one of five states is posted and only the first carries a real estimate: draining below the ceiling → `free_space / speed` + Ok + `"Free space decreases by X Mbytes/hour."`; draining beyond the ceiling → `365.00:00:00` + OffTime + `"... More than 365 days left."`; not decreasing → `365.00:00:00` + OffTime + `"Free space is not decreasing. Value cannot be calculated."`; increasing → `365.00:00:00` + OffTime + `"Free space increases by X Mbytes/hour. Value cannot be calculated."` (X is MB/hour with up to six decimals, trailing zeros trimmed to at least one, #1460); calibrating → `365.00:00:00` + OffTime + `"Calibration request (n/N). Value cannot be calculated yet."`. `00:00:00` means a disk with no free space left and is never a placeholder. C# registers `FreeDiskSpacePredictionBase` over a scripted `IDiskInfo`; native binds a metric source running the same `disk_prediction.hpp` math. Wall-clock: the NUMBER of calibration posts is not contractual (managed schedules its first post in `InitAsync` while the sampler's first tick is aligned to the next period boundary), so assert the opening post's shape and the LAST payload, not a fixed count |
| `create_rate_sensor\|path\|post_period_ms` | rate = sum / measured elapsed; first post immediately on start |
| `create_function_int_sensor\|path\|post_period_ms\|constant` | driver callback returns `constant` |
| `create_values_function_int_sum_sensor\|path\|post_period_ms\|max_cache_size` | driver callback sums the sliding-window snapshot |
| `create_file_sensor\|path\|default_file_name\|extension` | string-content file sensor (disk `SendFile` is not portable) |
| `create_int_sensor_with_options\|path\|ttl_ms\|unit\|description` | `ttl_ms=0` ⇒ no TTL; `unit=-1` ⇒ unset (codes per the managed `Unit` enum) |
| `create_enum_sensor_with_options\|path\|description\|key:value:color:desc[;...]` | enum sensor with `EnumOptions` (values must not contain `:` or `;`) |
| `create_timespan_sensor\|path`, `create_version_sensor\|path` | instant TimeSpan (type 7) / Version (type 8) sensor |
| `create_int_sensor_full_options\|path\|ttl_ms\|unit\|keep_history_ms\|self_destroy_ms\|statistics\|is_singleton\|aggregate\|grafana\|is_computer\|sensor_location\|description` | full SensorOptions surface + path model; tri-state (is_singleton/aggregate/grafana) -1=null/0/1; statistics -1=null else flags (EMA=1); is_computer anchors at the computer node + forces singleton; sensor_location 0=Module/1=Product |
| `create_enum_sensor_full_options\|path\|ttl_ms\|keep_history_ms\|aggregate\|grafana\|is_computer\|description\|key:value:color:desc[;...]` | enum sensor carrying its `EnumOptions` AND the SensorOptions surface (the `ServiceStatusPrototype` shape); tri-states -1=null/0/1; consumes the staged alert builders. C#: `CreateEnumSensor(path, new EnumSensorOptions { … })`; native: `hsm_collector_create_enum_sensor_with_sensor_options` (0.9.0) + `hsm_sensor_attach_alert` |
| `create_service_commands_sensor` | service-commands sensor (string, fixed `.module/Service commands`, implicit received-new-value alert) |
| `enable_tcp_connection_failure_rate_sensor\|period_ms` | (#1659 B2) opt in to the TCP connection failure rate sensor (Windows only; see **Windows-only fixtures** above): a Rate sensor at `.computer/Network/Connection failures rate`, registered by Start. Native `hsm_collector_enable_tcp_connection_failure_rate_sensor`; C# `IWindowsCollection.AddNetworkConnectionFailuresRate`. Values are the host's own failed connection attempts, so a fixture pins the registration only |
| `add_default_sensor\|id` | register a built-in catalog sensor by stable id name (`total_cpu`, `process_memory`, `free_disk_space`, `service_status`, `collector_alive`, `queue_overflow`, …). Native calls `hsm_collector_add_default_sensor`; C# records the real managed prototype's `AddOrUpdateSensorRequest`. Registration `Path` is asserted by SUFFIX (`.computer/…`/`.module/…`) — the native driver applies the collector prefix while C# records the prototype path. `Description` is not pinned (machine-specific in .NET), except for the four `.module/Collector queue stats` rows (#1480), whose text is composed only from the collector options and is pinned byte-exact (both harnesses create the collector with the same options); byte-exact alert parity is locked by `WireFormatGoldenLockTests` / `NativeDefaultSensorWireMatchesNet` |
| `add_collector_monitoring_sensors` | register the `.module` collector-monitoring group — Service alive + Collector version + Collector errors. C# calls `AddCollectorMonitoringSensors` on the host's collection (Unix/Windows route to one implementation, but each refuses the other platform); native calls `hsm_collector_add_collector_monitoring_sensors`. The heartbeat then beats on the SENSOR's own `PostDataPeriod` (15 s) in both collectors (#1437 — the native beat used to follow the collector's package-collect period), so keep the case well inside that 15 s and rely only on the beat that fires immediately on Start (the one exception, `module_markers_contract:service_alive_keeps_beating_with_a_long_collect_period`, waits a beat period out on purpose to pin the cadence, #1443) |
| `add_queue_diagnostic_sensors` | (#1480) register the `.module/Collector queue stats` group — Queue overflow, Items count in package, Package process time, Package content size (priority sensors). C# calls `AddAllQueueDiagnosticSensors` on the host's collection; native calls `hsm_collector_add_all_queue_diagnostic_sensors`. Their bars post a partial every 15 s, so keep a case well inside that or assert after `stop` (which flushes them) |
| `create_int_sensor_with_alerts\|path\|ttl_ms\|unit\|description` | int sensor consuming the staged alert builders (see Alert builder below) |
| `create_int_sensor_with_previous_paths\|path\|previous[;previous...]` | (#1724) int sensor declaring the paths it was registered under before (sensor move). Each entry is token-expanded; blank entries are dropped and a list left empty omits the member. C#: `CreateIntSensor(path, new InstantSensorOptions { PreviousPaths })`; native: create + `hsm_sensor_set_previous_paths` (0.13.0). The canonical registration text gains a trailing `,"PreviousPaths":["..."]` member only when present (`previous_paths_contract`) |
| `set_sensor_description\|sensor_index\|description` | (#1482) replace a created sensor's registration description; `sensor_index` is the flat creation order (like `dispose_sensor`), `token:null` passes a null text. Native `hsm_sensor_set_description`; C# `IDescribableSensor.SetDescription`. Before Start the text is what Start registers; while stopped nothing is sent until the next Start; while running the sensor is re-registered — native replaces the run's recorded registration in place, C# records the re-sent AddOrUpdate as a new entry, so after a change made while running address the latest registration with index `-1` and do not pin the count (`registration_contract:set_description_*`) |
| `dispose_sensor\|sensor_index` | release without flushing |
| `expect_create_int_sensor_rejected\|path`, `expect_create_last_*_sensor_rejected\|path\|default_value` | creation validation throws |
| `expect_conflicting_mixed_creates_rejected_parallel\|worker_count\|path_count\|path_prefix` | type conflicts on one path rejected under parallel registration |

### Data actions

| Verb | Semantics |
|---|---|
| `add_int\|sensor_index\|value\|status\|comment` (also `bool`, `double`, `string`, `enum`) | instant add |
| `add_int_sequence\|sensor_count\|values_per_sensor\|start_value\|status\|comment`, `add_mixed_instant_sequence\|set_count\|values_per_set\|start_value\|status\|comment` | bulk sequential adds |
| `add_int_parallel\|worker_count\|values_per_worker\|sensor_count\|status\|comment`, `add_mixed_instant_parallel\|worker_count\|values_per_worker\|set_count\|status\|comment` | concurrent adds (deterministic value sets) |
| `add_bar_int\|bar_index\|value`, `add_bar_double\|bar_index\|value` | bar accumulation; double NaN/±Infinity silently skipped |
| `add_bar_int_sequence\|bar_index\|count\|start_value\|step` | bulk bar adds |
| `add_bar_int_parallel\|bar_index\|worker_count\|values_per_worker\|start_value` | worker *w* adds `start + w*per_worker + i` |
| `add_int_bar_partial\|bar_index\|min\|max\|mean\|first\|last\|count`, `add_double_bar_partial\|...` | partial-bar merge; inconsistent partials silently skipped (int strict, double tolerance `max(1e-12,\|max-min\|*1e-9)`) |
| `add_rate\|idx\|value\|status\|comment` | rate increment; invalid value/status silently dropped |
| `add_rate_raw\|idx\|value\|raw_status\|comment` | raw numeric status (invalid-status cases) |
| `add_function_value\|idx\|value` | buffers into the values-function sliding window |
| `add_file_value\|idx\|content\|status\|comment` | UTF-8 content; `token:null` silently ignored |
| `add_timespan\|idx\|ticks\|status\|comment` | TimeSpan value (`ticks` = 100-ns units); serialized "c" format |
| `add_version\|idx\|major.minor[.build[.revision]]\|status\|comment` | Version value; trailing absent components dropped |
| `service_send_restart\|start\|stop\|update\|idx\|initiator` | service command; value = "Service restart/start/stop/update", comment = "Initiator: <x>" |
| `service_send_update_version\|idx\|initiator\|new[\|old]` | "Service update to <new>" / "Service update from <old> to <new>" |
| `service_send_custom\|idx\|command\|initiator` | arbitrary command string with the initiator comment |
| `expect_add_int_rejected\|sensor_index\|value\|raw_status\|comment` (also `bool`, `double`, `string`, `enum`) | add must throw (validation); previous state preserved |

### Alert builder

Build an alert incrementally, then `alert_stage` it; a following `create_*_with_alerts` verb consumes the staged alerts as the sensor's options. Enum args are the **numeric** managed enum values (AlertCombination/AlertProperty/AlertOperation/TargetType/AlertDestinationMode/AlertIcon).

| Verb | Semantics |
|---|---|
| `alert_new\|kind` | start a builder; `kind ∈ instant\|bar\|ttl` |
| `alert_condition\|combination\|property\|operation\|target_type[\|value]` | append a condition; `value` omitted/ignored when `target_type=1` (LastValue) |
| `alert_notification\|template\|destination_mode` | ThenSendNotification |
| `alert_icon\|icon` | AlertIcon → UTF-8 emoji (escaped to `\uXXXX` on the wire) |
| `alert_sensor_error` | raise alert Status to Error |
| `alert_confirmation\|period_ms` | AndConfirmationPeriod (encoded as ticks) |
| `alert_inactivity\|period_ms` | TTL-alert inactivity window (feeds TTLs/TtlAlerts) |
| `alert_disabled` | BuildAndDisable (`IsDisabled=true`) |
| `alert_stage` | finalize the current builder into the pending list |

### Fault injection

| Verb | Semantics |
|---|---|
| `set_sender_fail_next\|count` | next `count` data sends fail before recording; queue must re-enqueue |
| `set_sender_hang` | every data send blocks until the stop path cancels it (dead transport) |
| `wait_sender_parked\|timeout_s` | (#1480) polls until a data send is parked in the hang — its package has already left the queue, so what is added next queues behind it; fails on timeout. C#: the recording sender counts parked sends; native: `hsm_collector_test_hung_send_count` |
| `release_sender_hang` | (#1480) lifts the hang: a parked send continues (and consumes a charged `set_sender_fail_next` token), later sends are no longer blocked. C#: completes the recording sender's release task; native: `hsm_collector_set_send_hang(false)` |
| `set_sender_hang_until_cancelled` | (#1751) the hang of `set_sender_hang`, but the cancellation of a send parked in it ends it: the sends after it pass. With it a package that was in flight when a stop cancelled it can be seen to be sent again by the drain. Wait for the park (`wait_sender_parked`) before the stop: a hang nobody is parked in is not ended the same way by the two collectors. C#: the recording sender clears the hang when the token of a parked send fires; native: the test-only seam `hsm_collector_test_set_send_hang_until_cancelled` |
| `set_sender_mode\|mode` | (#1751) what the sender does with **every send of every kind** from now on (`set_sender_fail_next` and the hang verbs above touch data sends only in the managed driver). `down`: the send fails at once, as a send that got no answer; `hung`: the send is never answered and ends when the collector gives it up; `up`: the send is accepted. A send parked in `hung` ends with the mode that ends the hang (#1750): accepted when it is `up`, failed when it is `down`, whatever is set by the time the send gets going again; so `down` then `up` fails a parked send and accepts the sends after it. C#: the recording sender, for data, priority, file and command sends alike; native: the test-only seam `hsm_collector_test_set_send_mode` on the in-memory sender, and the answer of the recording server (503 / none / 200) in a `create_collector_sending_registrations` case, decided when a request arrives (a request it does not answer is given up by the collector at its request timeout) |

### Sends by kind (the stop drain)

`stop_drain_contract.hsmtest` and `stop_drain_registration_contract.hsmtest` (#1751) assert on the
**sends the collector started**: each driver's sender enters a send in a record the moment the
collector hands it over, before anything can hang or fail it. So a send that must not happen is
seen as a send that was not started, and no scenario has to measure how long a stop took.

There are two kinds. `value`: a package of values (in the managed collector a data send, a priority
send or a file send; in the native one a batch of its one queue). `registration`: a package of
commands, which is how a collector tells the server what its sensors are.

Which sends a driver's sender is sent depends on the collector:

- **`create_collector*`, the in-memory sender.** The managed recording sender is an `IDataSender`
  and gets registrations as command sends. The native in-memory sender is sent value batches only:
  the native collector has no registration to *send* until a transport is installed (it records
  them for `expect_registration_*` when they are made). So these cases count `value` sends only
  (`expect_send_attempts|value|…`); the native driver refuses to count `registration` here.
- **`create_collector_sending_registrations`.** Both drivers have one record of registration and
  value sends. The managed driver uses the same recording sender. The native driver points the
  collector's HTTP transport at a recording server it owns, and a request is a send (`POST
  /commands` a registration, `POST /list` or `/file` a value): the real path of a native
  registration, with nothing added to the collector. So **the native driver has this verb in the
  HTTP build only** (`HSM_COLLECTOR_HTTP`); the fixture and the must-fail fixture of `expect_sends`
  are registered in CMake under that option and run in the CI HTTP lane. In a build without the
  HTTP transport the verb fails by name. Such a case is driven with `set_sender_mode` and read
  with `expect_send_attempts`, `expect_sends` and `expect_last_delivered_registration`; the payload assertions and the other fault
  injection belong to the in-memory sender and are not for it (as in a session case).

The order of a sensor's registrations across failed sends (#1750) is `registration_order_contract.hsmtest`,
on the same sender: it reads what the sender delivered (`expect_last_delivered_registration`), not
only which sends were started. Its cases put every command in a package of its own
(`max_values_in_package=1`), because inside one package the managed collector sends commands in the
order they were issued anyway; only across packages could an older registration overtake a newer one.

Making a registration pending without a race: set the sender `down` before `start`, so the
registration of the start fails, and wait for that send (`expect_send_attempts|registration|1|10`).
It then waits for a next cycle that `collect_period_ms=60000` never reaches, in both collectors.

Where the stop budget is real: a send of the drain that hangs is given up when the budget is
spent, by the managed collector on either sender and by the native collector on the recording
server (the request times out with what is left of the budget). On the native **in-memory**
sender a hung send of the drain is given up at once, because the cancellation of the stop is
still in effect there. So a scenario about the budget is a `create_collector_sending_registrations`
case; on the in-memory sender a hang says "this send is not delivered", in both drivers.

Not expressible, and pinned per language instead:

- **A priority sensor.** The managed collector sends a priority value the moment it is added; the
  native collector has no priority routing (one queue), so a native case has no send to wait for
  where a managed case must wait for one. That a failed *priority* send ends the drain for the data
  and file queues is `StopDrainFailedSendTests` (managed); the scenario here pins the same rule
  between a data value and a file value.
- **A sender that ignores cancellation.** The managed drain gives such a send up and counts its
  items (`StopDrainAbandonedSendTests`); the native drain runs on the stopping thread and has no
  send to give up. The scenario here uses a sender that honours cancellation and pins what both
  collectors must show: nothing in flight or queued at such a stop is sent by the next start.
- **When the budget starts, against the give-back of routed large-file values (#2128).** Both
  collectors open the drain's budget only once the stop has given the routed values back; the
  native collector by its order (the uploader is joined and the values released before
  `DrainQueueOnStop`), the managed one by awaiting the give-back before it makes the budget. A
  case would have to hold the end of an upload across the stop and tell a budget spent from one
  not yet started, which is a duration. Pinned in `LargeFileSessionTests` (managed), which holds
  the upload's end and reads the routed values at the moment the budget is made.
- **A queue loop the stop gave up by its bound (#2131).** The managed stop waits for each loop with
  a bound and, for the command, priority and data queues, drains a loop it gave up once that loop
  has ended within the budget; the native stop joins its worker without a bound, so its
  registrations are always drained. Whether a loop misses its bound is the thread pool's timing,
  which a case cannot set. Pinned in `StopDrainFailedSendTests` (managed), which holds the command
  loop past its bound.

### Collector session (the transport)

Scenarios of `session_transport_contract.hsmtest` (epic #1660 step 3, ADR-0017). The driver owns a
**scripted session server**: the server side of `GET /api/sensors/session` over a real WebSocket,
which accepts or refuses the upgrade, says hello, acknowledges request frames with a chosen status
or not at all, and records every frame and every plain HTTP request. The collector under test is
created with its transport set to the session and pointed at that server, so these cases have no
recording sender and none of the payload assertions above apply to them: what a session case
asserts on is the **wire text of the frames** (the same bytes in both collectors) and the server's
record. "Delivered" means: in a request the server acknowledged with a 2xx status. `timeout_s`
polls until the expectation holds; `0` checks once.

| Verb | Semantics |
|---|---|
| `create_collector_on_session\|max_values_in_package\|collect_period_ms\|request_timeout_ms` | a collector whose transport is the collector session to the scripted server (computer `conformance-host`, module `conformance-module`, access key `conformance-key`); `request_timeout_ms` is also how long a request waits for its ack. C#: `CollectorOptions.Transport = Session`; native: `hsm_collector_use_session_transport`. A driver may shorten the pause between attempts to open a session; no scenario depends on it |
| `session_server_hello\|max_frame_bytes\|heartbeat_seconds` | what the hello of the sessions accepted from now on states (default `4194304` and `30`) |
| `session_server_refuse_upgrades\|status` / `session_server_accept_upgrades` | every upgrade is refused with this HTTP status / upgrades are accepted again (the default) |
| `session_server_ack\|op\|status` | requests of `op` (`list`, `commands`) are acknowledged with this status from now on (default 200); a status outside 2xx is a failure ack with an `error` text. `0` is no status and is refused: `session_server_stay_silent` leaves a request without an ack |
| `session_server_ack_containing\|op\|text\|status\|count[\|path\|error]` | (#2118) the next `count` requests of `op` whose frame contains `text` are acknowledged with this status, whatever `session_server_ack` says; `-1` is every one, `0` lifts it. With `path` and `error` (status `200` only) the ack's body is the per-path error `{"<path>":"<error>"}`, how the server names a command it refuses in a request it took; both are plain text that JSON does not escape |
| `log_folder_retry_delays\|first_ms\|max_ms` | (#2118) the pauses between the attempts of a log folder report the server did not take: the first and the longest (15 s and 30 min by default, twice as long after each failure). Place it before `report_log_folder`. C#: `LogFolderReporter.FirstRetryDelay` / `MaxRetryDelay`; native: `hsm_collector_test_set_log_folder_retry` |
| `log_folder_report_waits_for_the_stop` | (#2118) no attempt of a log folder report is made while the collector runs, so the stop drain makes the first one. Place it before `start`. C#: `LogFolderReporter.HoldAttemptsForTests`; native: `hsm_collector_test_hold_log_folder_report` |
| `session_server_stay_silent\|count` | the next `count` requests are recorded and get no ack |
| `session_server_stay_silent_on_list\|text\|count` | (#2013) the next `count` `list` frames that contain `text` are recorded and get no ack; `0` lifts it |
| `stop_waits_before_value_loops_for_list\|text\|timeout_ms` | (#2013) the next stops, right before they stop the loops that send values (managed: the four queue loops; native: the worker), wait until the server has a `list` request that contains `text`, at most `timeout_ms`; then a `session_server_stay_silent_on_list` still armed is lifted. C#: the seam `DataCollector.BeforeQueueLoopsStopForTests`; native: `large_files::test::BeforeWorkerStop` |
| `session_server_stop_answering_pings` | heartbeats are recorded and not answered: to the collector the server has gone quiet |
| `session_server_drop_sessions` | every open session is cut without a close handshake |
| `session_server_close_sessions\|code` | every open session is closed by the server with this close code (a server that shuts down says `1001`); the answer is left to the collector |
| `session_http_request` | the **driver** makes one plain HTTP request to the scripted server: what `expect_no_http_requests` must see, for its must-fail fixture. The native driver waits at most 10 s for the answer and fails the case after that: its scripted server reads a request made during a session only when that session has ended, so place the verb after `stop` or while no session is open |
| `expect_session_pings_at_least\|count\|timeout_s` | heartbeats (`op` `ping`) received from the collector so far |
| `expect_session_count\|count\|timeout_s`, `expect_session_count_at_least\|count\|timeout_s` | upgrades accepted so far |
| `expect_refused_upgrades_at_least\|count\|timeout_s` | upgrades refused so far: the collector keeps trying |
| `expect_session_ints_once\|start\|count\|timeout_s` | every int value in `[start, start+count)` is in a delivered `list` frame exactly once (read from the wire: `"Type":1`, `"Value":N`) |
| `expect_session_accepted_contains\|op\|substring\|timeout_s` | some delivered request of `op` contains the text |
| `expect_session_requests_containing\|op\|substring\|count\|timeout_s`, `expect_session_requests_containing_at_least\|…` | how many requests of `op`, acknowledged or not, contain the text; with it a case counts sends ("sent once", "sent again") |
| `expect_session_no_request_contains\|substring` | no request frame of any op contains the text |
| `expect_session_frames_fit\|max_bytes` | every request frame is at most `max_bytes` (UTF-8, envelope included) |
| `expect_no_http_requests` | the scripted server received nothing but upgrades: a collector on a session never makes an HTTP request. Place it after `stop` or while no session is open: the native scripted server serves one connection at a time and reads a request made during a session only when that session has ended |
| `expect_session_upgrade_header\|name\|value` | a request header of the last accepted upgrade |
| `expect_session_close_code\|code\|timeout_s` | the last close frame the collector sent carries this code. A collector answers a server's close with the code it received. A session that was cut sends no close frame, so pair it with `expect_session_count` where the number of sessions matters |
| `expect_session_closed_normally` | `expect_session_close_code\|1000\|5`: how a collector ends a session at stop |
| `session_server_push_directive\|directive` | (#1660 step 5) every open session that has had its hello gets the push `{"op":"directive","body":"<directive>"}`; the case fails when no session is open |
| `session_server_push_frame\|frame` | every open session that has had its hello gets this frame as it is: an unknown push op, a `directive` whose body is not a string |
| `expect_directives_received\|count\|timeout_s` | the collector handed exactly `count` server directives to its receiver: polled until there are at least `count`, then equality. Managed: the internal `ServerDirectives` (read through its test-only `Observer`), where the HTTP header path hands them too; native: the host callback of `hsm_collector_set_server_directive_handler`, which `create_collector_on_session` installs |
| `expect_directive_received\|index\|directive` | the `index`-th of them (0 = the first) is `directive`, written `name:argument` as the server sent it (native: `verb:payload`, or `verb` when the payload is empty) |

Driver notes. The managed scripted server is `HSMDataCollector.Tests/Transport/ScriptedSessionServer.cs`
(the WebSocket itself is `HttpListener`'s); the native one is the session mode of
`src/native/collector/tests/ws_test_server.hpp`. **The native driver has these verbs in the HTTP
build only** (`HSM_COLLECTOR_HTTP`), the build that has a session transport: the session fixture
and its `meta_session_*` fixtures are registered in CMake under that option and run in the CI HTTP lane,
where `HSM_REQUIRE_WEBSOCKET=1` makes a libcurl without WebSocket a failure, not a skip. In a
build without the HTTP transport a session verb fails by name. Sensor indexes: a session case uses
**one kind of sensor**, because the drivers do not agree on what an index counts across kinds (per
kind in the managed driver, creation order in the native one). Wall clock: the heartbeat case runs
on a 1-second heartbeat (2.5 s of silence), and a native collector reopens a session on a backoff
that starts at a second, so the timeouts of these cases are generous on purpose.

### Large files (the file connection)

Scenarios of `large_file_contract.hsmtest` (#1888 managed, #1887 native; ADR-0022): a collector on the scripted session
sends files the driver writes into the case's own folder, against the scripted server's **file connection**
(`hsm.files.v1`: hello with `fileLimits`, probe, `begin`, binary pieces, `end`, `discard`), which stores and checks them
as the real server does unless a script says otherwise. The content of a file is reproducible in both drivers: xorshift32
(`x ^= x << 13; x ^= x >> 17; x ^= x << 5` on uint32, the seed as the state, 1 for 0), one byte per step, the low byte of
the new state. **Time is the case's**: the uploader's clock moves only by `large_file_clock_advance` (a second at a time,
each followed by a handshake: the step waits until the uploader has looked at the world after it), by the uploader's own `retryAfter` waits (which pass at once), and by a second per poll of a waiting
`expect_*` verb; no case is decided by a wall-clock duration. An unanswered request ends its ack wait when the scripted
server decides (an ack-deadline seam). Each case has its own data folder, so `large_file_restart` finds that case's state.
The scripted server offers file connections only after `file_server_accept_upgrades`: without it, it stands for a server
older than large files, so `session_transport_contract`'s `file_larger_than_a_frame_is_dropped` keeps its meaning in both
drivers (no file connection: the file is dropped), and `large_file_contract` pins the routed send of such a file and its
return to the stop drain when a stop comes before its upload began.

The verbs and the answers each `file_server_answer_*_next` takes are listed in the fixture's header. Both drivers
implement every verb (managed 4.2.0, #1888; native 0.16.0, #1887); the native driver runs the fixture in builds with
large files.

### Module log folder (#2118)

A collector reports where its module writes its logs on this computer (managed `DataCollector.ReportLogFolder`, native
`hsm_collector_report_log_folder`). The report is a command of its own (`Type` 1, `LogFolderRequest`), sent at every start
and at once while the collector starts or runs, in a command package (a `POST /commands` body, a session `commands` frame)
that holds nothing else. Corpus: `collector/log_folder_contract.hsmtest`; what each answer of the server does is in the
`log_folder_report_*` cases of `collector/session_transport_contract.hsmtest`.

| Verb | Semantics |
|---|---|
| `report_log_folder\|folder` | reports the folder (a text token, see **Text tokens**); the call must be taken |
| `expect_report_log_folder_refused\|folder` | the call is refused (returns false): no module, a blank folder. Nothing is kept or sent |
| `expect_log_folder_report_count\|count[\|timeout_s]` | the log folder reports sent so far; with a timeout it polls until the count **equals**, without one it checks once. Each report travelled alone: a package that holds one and anything else fails the driver |
| `expect_log_folder_report_contains\|index\|substring` | a NEGATIVE index counts back from the end (−1 = last); substring of the canonical text `{"Command":"LogFolder","Path":"...","ComputerName":"..."\|null,"Module":"...","Folder":"..."}` — `Path` is the collector's `computer/module` (the module alone without a computer name), strings JSON-escaped; a report that declares kinds (#2118 part 5b) has `,"Kinds":[{"Name":"...","Mask":"...","StartPattern":"..."\|null,"Vrl":"..."\|null},...]` after the folder, in the order of the call, and one without kinds no such member |
| `report_log_folder_with_kinds\|folder[\|name\|mask\|start_pattern\|vrl]...` | reports the folder with the kinds the module declares (managed `ReportLogFolder(folder, kinds)`, native `hsm_collector_report_log_folder_with_kinds`): four text tokens per kind (`token:null` is a null start pattern or VRL), none for a call that declares no kind; the call must be taken |
| `expect_report_log_folder_with_kinds_refused\|folder[\|name\|mask\|start_pattern\|vrl]...` | the same call is refused (returns false): a kind whose name or mask is null or blank, or part 4's refusals. The folder and kinds reported before are kept |

### Tooling

| Verb | Semantics |
|---|---|
| `dump_payloads_to\|file` | writes every captured payload's canonical text, one per line (LF, UTF-8, no BOM) — the differential fuzzer's byte-comparison channel (`scripts/fuzz-conformance.ps1`); the native driver strips its spike-internal `UnixTimeMs` field. The fuzzer compares dumps after a **stable sort by `Path`** — order within one sensor is contractual (FIFO), order across sensors at a stop-flush is not (hash-map iteration). |

### Assertions

`expect_*` verbs throw/assert on mismatch — a failing step fails the case.
Polling assertions re-check until the deadline, then fail.

| Verb | Semantics |
|---|---|
| `expect_sent_count\|count[\|timeout_s]` | polls (default 2 s) until the count **equals**, then asserts equality |
| `expect_sent_count_between\|min\|max\|timeout_s` | polls to ≥min, asserts ≤max |
| `expect_payload_contains\|payload_index\|substring` | substring of canonical payload text; a NEGATIVE index counts back from the end (−1 = last), which is how a wall-clock fixture with a timing-dependent tail addresses its settled payload |
| `expect_payload_not_contains\|payload_index\|substring` | negative match, same index rules |
| `expect_all_payloads_contain\|substring` | every captured payload |
| `expect_payload_value_sequence\|start_payload_index\|count\|start_value` | consecutive int values in delivery order |
| `expect_each_value_once\|start\|count` | every value in `[start, start+count)` delivered exactly once, any order |
| `expect_payload_type_counts\|bool\|int\|double\|string\|enum` | per-type payload counts |
| `expect_comment_length\|payload_index\|length` | pins the 1024-char comment trim |
| `expect_time_marker_comments\|prefix\|count` | exactly `count` payloads carry a lifecycle-marker comment `"<prefix>: dd/MM/yyyy HH:mm:ss"` (the managed `SensorBase.DefaultTimeFormat`). A comment opening with `"<prefix>: "` that loses the shape FAILS, so a broken format cannot hide by dropping out of the count; the instant itself is wall-clock and is never compared |
| `expect_bar_field\|payload_index\|field\|expected` | `field ∈ type\|min\|max\|mean\|stddev\|first\|last\|count\|status`; numeric compare rel. tolerance 1e-9 (type/count/status exact). `stddev` is native-only (managed: `CONFORMANCE-UNSUPPORTED`, #1529) and used only by `collector/native/`; a `null` StdDev never matches a number — assert it with `expect_payload_contains\|i\|"StdDev":null,` |
| `expect_bar_count_total\|expected` | Σ Count over all bar payloads — "no value lost", timing-immune |
| `expect_bar_sum\|path_suffix\|expected` | (#1480) Σ of the values in the bars whose Path ends with `path_suffix`: Mean × Count of the LAST payload of each OpenTime (partial posts are snapshots of one bar). For sensors whose bar SHAPE legitimately differs between collectors (managed Queue overflow adds one value per lost value, native one per collect cycle) while the total must match. Exact only when each bar's mean is exact — an int bar's Mean is rounded — so design the fixture so it is |
| `expect_bar_open_close_aligned\|payload_index\|period_ms` | close−open == period and open % period == 0 (unix ms) |
| `expect_all_bars_aligned\|period_ms` / `expect_bar_open_times_increasing` | invariants over all bar payloads |
| `expect_bar_open_times_nondecreasing` | like the above but partial posts may repeat an OpenTime; it must never go backwards |
| `expect_partial_bars_accumulate` | payloads sharing an OpenTime are snapshots of one bar: same CloseTime and First, Count never shrinking in delivery order |
| `expect_bar_posts_sharing_open_time_at_least\|min` / `expect_distinct_bar_open_times_at_least\|min` | the largest same-OpenTime group / the number of distinct OpenTimes reaches `min` |
| `expect_eventually_payload_contains\|substring\|timeout_s` | polls any payload for the substring |
| `expect_registration_count\|count[\|timeout_s]` | polls the recorded AddOrUpdate registrations (every sensor registers on every start; immediately when created while running) |
| `expect_registration_contains\|index\|substring` | a NEGATIVE index counts back from the end (−1 = last), as for payloads; substring of the canonical registration text: `{"Command":"AddOrUpdate","Path":"...","SensorType":N,"TTLTicks":[...]\|null,"OriginalUnit":N\|null,"Description":"..."\|null,"EnumOptions":[...]\|null,"Alerts":[...]\|null,"TtlAlerts":[...]\|null}` — full path incl. identity prefix; TTL in .NET ticks; `Alerts`/`TtlAlerts` are real `AlertUpdateRequest` JSON (numeric enums, emoji escaped); a sensor with previous paths (#1724) ends with `,"PreviousPaths":[...]` after `DefaultAlertsOptions` — previous paths are NOT prefixed with the collector identity |
| `expect_eventually_value_above\|threshold\|timeout_s` | polls numeric payload values; fails (not passes) on timeout |
| `expect_no_new_payloads_for_ms\|ms` | baseline now; no new payloads during the window |
| `expect_send_attempts\|kind\|count[\|timeout_s]` | (#1751) the sends of `kind` (`value`, `registration`) the collector has **started** so far, whatever became of them: delivered, failed, hung or cancelled. With a timeout it polls until the count **equals**, then asserts equality; without one it checks once. See **Sends by kind** for which kinds a case can count |
| `expect_last_delivered_registration\|path_suffix\|description` | (#1750) of the registrations the sender of the case **delivered** (a send it accepted), the last one of the sensor whose path ends with `path_suffix` carries this description (exact text); fails when none was delivered. What a server holds of that sensor: it keeps the registration that came last. For a `create_collector_sending_registrations` case: C# reads the AddOrUpdate commands of the command sends the recording sender accepted; native reads the bodies of the `POST /commands` its recording server answered 200, with a JSON library (`registration_order_contract`) |
| `expect_sends\|kind[,kind...]` | (#1751) every send the collector has started so far, by kind, in the order the sends were started: `expect_sends\|registration,registration,value`. Exact: one send more, one less or two in the other order fail it |
| `expect_default_connection_address\|expected_address` | (#1593) the connection address built from PACKAGE-default options — everything except the port configured. Managed feeds the `CollectorOptions` default (the `DefaultPort` const) through the HTTPS client's `Endpoints` builder; native feeds the `hsm::collector::CollectorOptions` wrapper default (the C ABI demands an explicit port, so the wrapper default IS the package default) through `MakeEndpoints`. Pins the 44330 → 443 default (#1590) in both packages; the scheme-default port is omitted from the rendered address (`https://localhost/api/sensors`) — the managed `Uri` drops it and the native builder mirrors that (#1593 parity fix) |

## Authoring rules

**Verb design.** Verbs are semantic and observable-behavior-shaped
(`add_int`), never implementation-shaped (`enqueue_to_channel`) — they must
survive refactors of either implementation. Every verb costs × number of
languages: prefer reusing existing verbs; adding one requires implementing it
in **all** drivers in the same PR (or an explicit unsupported marker, below).

**Determinism.** The corpus must be flake-free on loaded CI runners:

- Periodic machinery is made **inert** with long periods (365 d ticks;
  `post_period_ms=0` convention) so wall-clock never races a case.
- Materialize pending state through contract points instead of sleeping:
  bars flush on graceful stop; the **first periodic post fires immediately on
  start** (buffer values before `start`, assert payload 0).
- `sleep_ms` is reserved for explicitly wall-clock cases (bar rollover, sampled-bar partial posts);
  pair it with timing-immune invariants (`expect_bar_count_total`,
  alignment/monotonicity) rather than exact payload layouts where possible.
- "This send must not happen" is asserted on the record of started sends
  (`expect_send_attempts`, `expect_sends`), never on a duration: a bound on how long a stop took
  tells one budget from two only with a margin that depends on the machine (#1751).
- Bar-alignment assertions only with periods that divide the 0001→1970 epoch
  offset (100/200/500/1000/2000/60000/3600000/86400000 ms) — .NET aligns in ticks,
  native in unix ms; they agree only there.
- Cross-language doubles: assert via `expect_bar_field` (tolerant) or pin
  binary-exact decimals (0.5/1.5/2.5); never assert long decimal tails as text.
- Multi-package retry order of **values** is not preserved (re-enqueue at tail) — use
  `expect_each_value_once`, not sequences. (Registrations keep their order across packages,
  #1750: `registration_order_contract`.) Inter-sensor flush order is
  unspecified — no cross-sensor index assertions.

**Versioning.** Fixtures carry a `v1` header comment. Evolution is additive:
new verbs and new fixtures do not bump the version. A breaking change to an
existing verb's args or semantics requires a corpus-wide version bump and a
simultaneous update of every driver — avoid; prefer a new verb.

## Driver contract

A driver maps verbs to public collector API calls against an in-proc
capturing sender, and renders captured payloads into the canonical text
above. **No test logic in drivers** (review checklist item): no
scenario-specific branches, no skipping, no result post-processing beyond the
canonical rendering. Unknown verbs must fail loudly (pinned by the
meta-suite) — never skip silently.

**Unsupported marker.** A driver that cannot yet implement a verb registers
it explicitly as unsupported so the run fails with a `TODO` count instead of
a generic unknown-verb error; the failure list is the port backlog. One field is
in that state: `expect_bar_field … stddev` in the managed driver (#1529 — the managed
collector does not compute a bar StdDev by owner decision); only the native-only
fixture `collector/native/bar_stddev_contract.hsmtest` uses it. (The previous one,
`set_sensor_description`, gained its managed counterpart in #1482.)

The table sensor verbs (`collector/table_sensor_contract.hsmtest`, #1846; listed in its header) run in both drivers
(native since #1848). In each, the table side is a scripted table channel (managed: the recording sender's; native: a
recording channel installed through an internal test seam, `src/tables/hsm_table_test_seams.hpp`), and the table
tick runs only through `table_tick`, which also does the tick's registration and delivery on the driver's thread. The
native driver registers the fixture and its must-fail `meta/meta_table_rows_wrong_count.hsmtest` in the tables build
only (`HSM_COLLECTOR_TABLES`): the rows are decoded with the test block reader, which needs libzstd.

The table connection verbs (`collector/table_connection_contract.hsmtest`, #1846 part 2; listed in its header) run in
both drivers (native since 0.15.1, #1848 part 4). In each the collector of those cases is on the scripted session
server (`create_collector_on_session`), which also takes the table connection (the upgrade with `hsm.tables.v1` and
`X-Hsm-Session`, the table hello, the probe, block frames, one ack each); on such a collector the block verbs of the
table fixture (`table_server_frame_limit`, `table_server_answer_next`, `expect_table_sequences`, `expect_table_rows`,
...) read the scripted server instead of the recording sender. The native scripted server is the session mode of
`src/native/collector/tests/ws_test_server.hpp` with its side connections on and its table script enabled
(`EnableTableScript`); the native driver registers the fixture in builds with both `HSM_COLLECTOR_HTTP` and
`HSM_COLLECTOR_TABLES` (`conformance_table_connection_contract`), which runs only where libcurl carries a WebSocket,
as the session fixture does.

**The native driver's manual tick has no delivery thread.** As in the table fixture, the native driver's collectors
tick only through `table_tick` (the pipeline's manual tick: the tick, its registration and its delivery on the
driver's thread). A real native collector opens, keeps and reopens its table connection on its delivery thread
between ticks (the managed collector has a loop of its own for it); with the manual tick the driver does that work in
the polls of `table_wait_connection_up` and `expect_refused_table_upgrades_at_least` (an internal test seam,
`tables::test::ServiceChannelNow`, the same call the delivery thread makes when its channel asks for it). A put also
opens a connection itself when it needs one, as in a real collector.

No case of that fixture is decided by a duration, and a driver keeps it so with three rules (each a few lines in a
driver):

- **`table_wait_connection_up|count|timeout_s` reads the collector's own state**: the table connection numbered `count`
  (1 = the first the collector opened) is open, its hello read and its probe answered, so a put sends on it at once;
  then exactly `count` were opened. The server's count of accepted upgrades is not enough: the collector may still be
  reading the hello. The timeout only fails the case. The fixture waits so before every tick that must send and after
  every connection its script ends, and then ticks again; a driver adds nothing of its own.
- **The wait for a block's ack ends as "no ack in time" when the scripted server has decided not to answer that frame**
  (`store_without_ack`, `no_answer`), by the frame's request id, and never by the request timeout: the managed driver
  sets the collector's ack-deadline seam (`TableConnection.AckDeadlineForTests`) to a task the scripted server
  completes for that request id; the native driver sets `SessionTableChannelOptions::ack_abandoned_for_tests` to a
  test of the scripted server's record of the frames it left unanswered (`TableFrameUnanswered`), polled while the
  put waits. A frame that is answered never ends its wait that way.
- **A close the collector writes reaches the scripted server before the socket goes** (`expect_table_close_code`,
  `expect_table_closed_before_session`): the collector aborts a table connection soon after its close frame (a
  protocol error of the server, the `1000` of a stop), and a server that has not read the close by then loses it with
  the connection (#1925). The managed driver sets `TableConnection.CloseHeardForTests` to the scripted server's record
  of the close codes it read, so the abort waits for the read, and writes the close of a stop without its 250 ms bound
  (`CloseFrameBoundForTests`). A close that could not be written, and the answer to a close of the server, are not waited for. The native driver has no such seam
  yet: its close lingers up to a second for the server's answer before the connection goes.
- **The long waits of the table connection may be shortened, and decide nothing**: the pause after an upgrade refused
  with 404 or 400 (shortened so a case that waits for a second refusal is quick), and how long a put waits for a table
  connection before it answers "not delivered" (a put that gives up leaves its block at the head with its sequence;
  the case's next tick, after `table_wait_connection_up`, sends it). A bound on a whole tick (the managed driver: one
  minute) only fails a case whose tick hangs.

The large file verbs (`collector/large_file_contract.hsmtest`, listed in its header) run in both drivers. The native driver takes them in the build with `HSM_COLLECTOR_HTTP` and `HSM_COLLECTOR_TABLES`
(`HSM_COLLECTOR_LARGE_FILES`) and registers the fixture there (`conformance_large_file_contract`, run only where libcurl
carries a WebSocket). In a fixture whose file name starts with `large_file_`, `create_collector_on_session` gives the
scripted session server the side subprotocol `hsm.files.v1` instead of the table one and its file script
(`src/native/collector/tests/file_server_script.hpp`, enabled with `EnableFileScript`; hello pieceBytes 65536, maxFileBytes
68719476736), and gives the collector the case's data folder (`hsm_collector_set_data_folder`), a manual clock, the
uploader's wait hook and the file connection's ack-deadline seam (internal test seams,
`src/native/collector/src/large_files/hsm_large_file_test_seams.hpp`). Every wait of the uploader but its idle one moves
the clock by what it waits for, so a `retryAfter` passes at once; `large_file_clock_advance` and every poll of a waiting
`expect_*` verb move it a second and then ask for a scan (`ScanNow`). A request the script leaves unanswered ends its ack
wait when the script has decided so (`Unanswered`), never by the request timeout. `large_file_change_after_piece` changes
the file's modification time through its attributes only (Windows: an open with `FILE_WRITE_ATTRIBUTES` and
`SetFileTime`; elsewhere `utimensat`) once the script has decided its answer to that piece and before the answer goes
out, so the collector's own open of the file is not disturbed. `large_file_restart` stops and destroys the collector,
releases its handles and makes a new one with the same options, server, data folder and hooks; the case's folders are
removed at its end. The scripted server refuses file connections with 404 until `file_server_accept_upgrades`
(`RefuseSideUpgradesWith(404)` when the file script is enabled); in every other fixture it is a server older than large
files, so an upgrade offering `hsm.files.v1` is refused with 404 there too (`Options::unoffered_subprotocol` of
`ws_test_server.hpp`) and a file value above a quarter of the frame goes in a list frame.

Mark such a verb in the driver source with the token `CONFORMANCE-UNSUPPORTED:
<verb> (#<issue>)`. The reference to a cpp-port issue is mandatory and enforced
in CI by [`scripts/conformance-unsupported-triage.ps1`](../../scripts/conformance-unsupported-triage.ps1)
(the `checklist-gate` job): an unsupported marker without a `#<issue>` fails the
build, so the backlog is always tracked, never silently accumulated.

## Meta-suite ("test the tests")

`collector/meta/` holds must-FAIL fixtures — deliberately wrong expectations
every driver is required to fail; a driver that passes one is broken. They
run through dedicated must-fail entry points and never join the regular
corpus. See [collector/meta/README.md](collector/meta/README.md).

## Parity-bug policy

A bug found in either implementation is assumed present in the other until
proven otherwise. Write the reproducing fixture FIRST (red on the affected
implementation), fix every implementation it is red on, keep the fixture
forever. Full flow: epic #1093, "Parity bug policy".
