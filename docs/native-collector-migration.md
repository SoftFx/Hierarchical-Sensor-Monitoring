# Migrating from the C++/CLI wrapper to the native C++ API

The native collector ships a header-only C++ RAII API (`hsm::collector`, `#include
<hsm_collector/hsm_collector.hpp>`) that replaces the C++/CLI wrapper in `src/wrapper/`
(`DataCollector.h`, the `hsm_wrapper::DataCollectorProxy` surface). The native API has no CLR
dependency, links statically, and is consumable via `find_package(hsm_collector)`.

There are two ways to leave the CLR behind:

1. **Relink the native wrapper DLL (drop-in, zero source change).** `src/wrapper/` is no longer
   C++/CLI — its implementation has been reimplemented over the native `hsm::collector` API while the
   public headers (`include/DataCollector.h`, `hsm_wrapper::DataCollectorProxy`, the sensor/options/
   alert DSL) keep every declaration they had: wrapper 2.0.0 added one method, `UseHttpTransport()`,
   and comments, and removed nothing, so the headers must be replaced and old code compiles against the
   new ones unchanged. The artifact is a pure-native `HSMCppWrapper.dll` (built by `src/wrapper/CMakeLists.txt`,
   statically bundling the collector core; libcurl transport, the collector session by default).
   Consumers (e.g. tt-aggregator2) **relink against the new DLL and recompile nothing of their own** —
   no CLR is loaded. The behavioral table below is exactly what that native backend does (e.g. function
   sensors are int-only, time-in-GC is gone), so it doubles as the "what changed under the hood" list.
2. **Port to the native API directly.** Drop the wrapper and call `hsm::collector` yourself — the
   spellings differ (see the table) but you gain the new surface (enum sensors, lifecycle listeners,
   `find_package` packaging). This is the **source-compatibility audit** for that path.

The table below maps every wrapper surface to its native equivalent; the **Status** column applies
to both paths (a "dropped"/"partial" row is a capability the native backend — and therefore the
relinked DLL — no longer provides).

## Quick comparison

| C++/CLI wrapper (`DataCollectorProxy`) | Native C++ (`hsm::collector::Collector`) | Status |
|---|---|---|
| `DataCollectorProxy(key, address, port, module)` | `Collector(CollectorOptions{...})` | shim — fields move into the options struct |
| `Initialize(config_path, write_debug)` | — | **dropped** — no config-file/CLR bootstrap; configure via `CollectorOptions` |
| `RedirectAssembly()` | — | **dropped** — CLR assembly-binding shim, no native analogue |
| `Start()` / `Stop()` | `Start()` / `Stop()` | unchanged |
| `StartAsync()` / `StopAsync()` | `StartAsync()` / `StopAsync()` (`std::future<void>`) | shim — returns a future instead of `void` |
| — | `TestConnection()` / `Dispose()` / `Status()` | new — exposed from the C ABI |
| — | `AddLifecycleListener(std::function<…>)` | new — portable `ILifecycleListener` |
| — | `SetLogger(std::function<…>)` | new — portable `ICollectorLogger` |
| `CreateBoolSensor(path[, options])` | `CreateBoolSensor(path[, SensorOptions])` | shim — `HSMInstantSensorOptions` → `SensorOptions` |
| `CreateIntSensor` / `CreateDoubleSensor` / `CreateStringSensor` | same names | shim — options type |
| — | `CreateEnumSensor` (+ `EnumOption` table) | new (wrapper had no enum sensor) |
| `CreateLastValue{Bool,Int,Double,String}Sensor` | `CreateLastValue{Bool,Int,Double,String}Sensor` | unchanged spelling |
| `CreateIntBarSensor` / `CreateDoubleBarSensor(timeout, small_period[, precision])` | same names, `BarOptions{bar_period, post_period, precision, + full SensorOptions surface}` | shim — `BarOptions` now carries the full registration surface (TTL/unit/description/keep-history/self-destroy/statistics/singleton/aggregate/grafana/computer/location/`default_alert_options`) via `hsm_collector_create_*_bar_sensor_with_options`; bars register `DisplayUnit:null` |
| `HSMDefaultAlertsOptions` (`DisableTtl`/`DisableStatusChange`) on options | `SensorOptions` / `RateOptions` / `BarOptions::default_alert_options` (`DefaultAlertsOptions`) | shim — instant + rate + bar; the server attaches its default TTL + status-change alerts, these flags register them disabled |
| `CreateIntRateSensor` / `CreateDoubleRateSensor` | `CreateRateSensor` (double) | **partial** — rate is double-only (matches .NET); the wrapper's int-rate is dropped |
| `CreateNoParamsFuncSensor<T>` / `CreateParamsFuncSensor<T,U>` | `CreateFunctionSensor` / `CreateValuesFunctionSensor` (int) | **partial** — int / int-values only; no templated `T/U` (C ABI is int-only) |
| `SendFileAsync(sensor_path, file_path, …)` | `CreateFileSensor(...)` + `FileSensor::SendFile(path)` (or `AddContent(string)`) | shim — `SendFile` reads the file and derives `Name`/`Extension` from the path (host I/O, 10 MiB cap, UTF-8 text; on the collector session a file above a quarter of the server's frame, 1 MiB with its default 4 MiB, goes on the file connection since 2.1.0: see "Transport" below); `AddContent` publishes raw string content |
| `AddServiceStateMonitoring(service_name)` | `EnableServiceStatusMonitoring(service_name, scan_period)` | shim — registers `.module/Service status` and starts a live SCM poller (Win32 `OpenService`/`QueryServiceStatus`, Windows only) that posts the service's `ServiceControllerStatus` on change; registration-only via `AddDefaultSensor(DefaultSensor::ServiceStatus)` |
| `InitializeSystemMonitoring` / `…ProcessMonitoring` / `…DiskMonitoring` / `…OsMonitoring` / `…NetworkMonitoring` / `…QueueDiagnostic` / `…CollectorMonitoring` | `AddSystemMonitoringSensors` / `AddProcessMonitoringSensors` / `AddDiskMonitoringSensors` / `AddWindowsInfoMonitoringSensors` / `AddAllNetworkSensors` / `AddAllQueueDiagnosticSensors` / `AddCollectorMonitoringSensors` (or `AddAllComputerSensors` / `AddAllModuleSensors` / `AddAllDefaultSensors`) | shim — group helpers instead of boolean flags |
| `InitializeProductVersion(version)` | `AddAllModuleSensors(product_version)` / `AddDefaultSensor(DefaultSensor::ProductVersion, …)` | shim |
| `Initialize*TimeInGC(...)` (time-in-GC) | — | **dropped** (#1099) — no managed GC in a native host |
| `ReportLogFolder(folder)` (wrapper 2.2.0) | `ReportLogFolder(folder)` (native 0.18.0) | unchanged spelling — the module names its log folder to the server (#2118); `bool`, never throws. The wrapper has no computer name option, so its report names no host (the server reads the folder on every host of the product); a native collector names its `computer_name` |
| `ReportLogFolder(folder, kinds)` (wrapper 2.3.0, `std::vector<hsm_wrapper::LogKind>`) | `ReportLogFolder(folder, kinds)` (native 0.19.0, `std::vector<hsm::collector::LogKind>`) | the kinds of logs the module declares go in the folder's report (#2118). The wrapper's `LogKind` takes an empty `start_pattern` or `vrl` as none; the native one says none with `std::nullopt` |

## Errors

The wrapper surfaced failures inconsistently (CLR exceptions / return values). The native API is
uniform: **every failing call throws `hsm::collector::Error`** (a `std::runtime_error`). Wrap calls
in `try { … } catch (const hsm::collector::Error& ex) { … }`.

## Alerts

The wrapper attached alert templates through `HSM(Instant|Bar)AlertTemplate` on the options object.
The native API uses a fluent `AlertBuilder` obtained from `Collector::CreateAlert(kind)` and attached
with `Sensor::AttachAlert(...)` BEFORE the sensor's registration is emitted:

```cpp
auto alert = collector.CreateAlert(hc::AlertKind::Instant)
    .If(hc::AlertProperty::Value, hc::AlertOperation::GreaterThan, "100")
    .ThenNotify("[$product]$path $operation $target")
    .WithIcon(hc::AlertIcon::Warning);
sensor.AttachAlert(alert);
```

## Intentionally dropped (and why)

| Capability | Reason |
|---|---|
| Templated function sensors (`T/U`) | The C ABI exposes int / int-values function sensors only; supporting arbitrary `T` would be ABI growth, out of scope for the developer layer. |
| Int rate sensors | .NET rate is double-only; the wrapper's int-rate was a wrapper-local convenience. |
| `RedirectAssembly` / `Initialize(config_path)` | CLR-hosting concerns with no native analogue. |
| Time-in-GC sensors | No managed GC in a native host (#1099). |

## Getting the native wrapper bundle (relink path)

The prebuilt drop-in is published as a **GitHub Release tagged `wrapper-v<semver>`** with a single
zip asset — a stable download URL, which is the practical cross-host channel (the aggregator builds on
GitLab). The bundle mirrors the aggregator's vendored layout so it unzips straight over the checkout:

```
HSMCppWrapper-<ver>/
  include/HSMCppWrapper/   public wrapper ABI headers (replace them: 2.0.0 adds UseHttpTransport)
  include/hsm_collector/   native headers (only for DataCollectorProxy::Native(); tables.hpp for table sensors)
  dll/HSMCppWrapper/x64/{Release,Debug}/   HSMCppWrapper.dll + .pdb + libcurl(-d).dll + z(d).dll + zstd.dll
  lib/HSMCppWrapper/x64/{Release,Debug}/   HSMCppWrapper.lib
  MANIFEST.md              source commit + the drop-in swap recipe
```

The swap is: copy `include/`/`dll/`/`lib/` over the vendored dirs, add the libcurl/zlib/zstd runtime
DLLs next to the wrapper (`zstd.dll` is new in 2.0.0, for table sensors), and **delete the managed
leftovers** (`HSMDataCollector.dll`, `HSMSensorDataObjects.dll`). The exact recipe rides in
`MANIFEST.md` inside each bundle. The exported ABI only grows: `dumpbin /EXPORTS` of 2.0.0 lists every
earlier export unchanged, plus `DataCollectorProxy::UseHttpTransport` (and its private twin on
`DataCollectorImplWrapper`) and the table functions of the re-exported C ABI, so the link resolves with
no source edits. 2.2.0 adds `DataCollectorProxy::ReportLogFolder` (and its private twin) and the log folder
functions of the C ABI the same way. 2.3.0 adds the overload `DataCollectorProxy::ReportLogFolder(folder, kinds)`
(the kinds of logs the module declares, a `std::vector<hsm_wrapper::LogKind>`; its private twin too) and
`hsm_collector_report_log_folder_with_kinds`.

### Transport: the collector session by default (wrapper 2.0.0)

From wrapper 2.0.0 the proxy talks to the server over the **collector session**: one WebSocket to
`/api/sensors/session` carries registrations, values and files; a file above about 1 MiB with a default
server goes on the session's file connection since 2.1.0, when the server has file connections (see below) (ADR-0019, point 5 as amended on
2026-11-25). Until 2.0.0 the wrapper forced
HTTP.

- **Rollout: update the server first.** The session needs **HSMServer 3.43.0 or later** with sessions
  on (`CollectorSessions.MaxSessions` above zero). Against an older server a host on the default sends
  nothing: its values wait in the queue while the upgrade is refused, and the collector logs why. A host
  that must keep talking to such a server calls `proxy.UseHttpTransport()` before `Start`.
- **No fallback.** A proxy on the session never switches to HTTP by itself, and one on HTTP never tries
  the session (it sends no upgrade request).
- **`UseHttpTransport()`** is the one new method. Call it before `Start` (or after `Stop`; the next
  `Start` then uses HTTP). Otherwise it throws `hsm::collector::Error` and the transport stays as it
  is: after `Start` until `Stop`; after `StartAsync` until that start and a later stop have finished
  (also while the asynchronous start has not begun yet); after `StopAsync` until that stop has finished.
  A call made concurrently with a `StartAsync` on another thread is not ordered with it, so do not change
  the transport while another thread starts the collector. There is no call back to the session on the
  proxy.
- **Files on the session (2.1.0, native collector 0.16.0).** `SendFileAsync` sends a file of up to a
  quarter of the server's `CollectorSessions.MaxFrameBytes` (1 MiB with the default 4 MiB) as one element
  of a `list` frame. A larger one, up to the wrapper's 10 MiB cap, travels on the session's file
  connection as a large file value of the same File sensor that is not secure (a zip without a password
  on the server; ADR-0022 points 20 and 21), when the server has file connections. Nothing in the
  wrapper's code or ABI changed for it. A large value refused for good or cut by a stop is dropped,
  logged and counted in `Queue overflow`.
- **Against a server without file connections the frame is the limit, as in 2.0.0.** `SendFileAsync`
  sends a file as one element of a `list` frame, in the wire JSON form where every byte of the file is a decimal number
  followed by a comma (2 to 4 JSON bytes per file byte: 4 for every byte from 100 to 255, about 3.6 on
  average for random binary). An element larger than the server's frame, less 64 bytes of envelope, is
  not sent: the collector drops it, logs `Dropped a value of N bytes: it is larger than a collector
  session frame (M bytes).` (to `.module/Collector errors` when collector monitoring is on) and counts
  it in `Queue overflow` (queue diagnostics). With the server's default `CollectorSessions.MaxFrameBytes`
  of 4 MiB (4,194,304; room 4,194,240) that is a file of about **1 MiB** (1.0 MiB in the worst case, about
  1.1 MiB for random binary). The wrapper still accepts files up to its 10 MiB cap (`SendFile` refuses a
  larger one); over HTTP (1.x, or after `UseHttpTransport()`) such files are posted, the server taking a
  request body up to 50 MiB (Kestrel `MaxRequestBodySize` 52,428,800), which a 10 MiB file (at most
  40 MiB of JSON) fits. Ways out against such a server: turn its file connections on, or call
  `UseHttpTransport()` on a host that sends large files. Raising its `CollectorSessions.MaxFrameBytes`
  helps little: the native collector uses at most 8 MiB of a frame, which carries a file of about 2 MiB
  in the worst case, not the 10 MiB cap. Large files as a feature are epic
  [#1882](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/issues/1882).
- **A proxy behind a proxy:** whatever sits between host and server must pass WebSocket upgrades (the
  shipped Caddy does).

The bundle is produced by the [`hsm-wrapper-release`](../.github/workflows/hsm-wrapper-release.yml)
workflow (push a `wrapper-v*` tag → build both configs + smoke + publish the Release; or run it via
`workflow_dispatch` for a dry-run artifact without cutting a release). It can also be built locally —
see [`src/wrapper/packaging/README.md`](../src/wrapper/packaging/README.md).

## Native wrapper DLL — behavioral notes (relink path)

The relinked `HSMCppWrapper.dll` preserves the public ABI but a few runtime behaviors follow the
native backend rather than the old managed one:

- **Monitoring-init boolean sub-flags are ignored.** `InitializeSystemMonitoring(is_cpu, …)` etc. map
  to the native group helper (`AddSystemMonitoringSensors`, …), which registers the standard catalog
  for the group; individual sub-sensors can't be toggled off. The aggregator passes the defaults
  (everything on), so this is a no-op in practice.
- **`InitializeDiskMonitoring(target, …)` ignores `target`.** The native disk group helper
  (`AddDiskMonitoringSensors`) registers the default disk catalog with no per-volume targeting, so
  `InitializeDiskMonitoring("D:\\", …)` is now **equivalent to `InitializeAllDisksMonitoring`** — a
  caller asking for one specific volume gets the default set instead.
- **Function sensors are int-only and fail loudly otherwise.** Only `CreateNoParamsFuncSensor<int>` /
  `CreateParamsFuncSensor<int,int>` are backed by the native int function sensor; any other result or
  element type (`double`/`bool`/`string`) **throws `hsm::collector::Error` at creation** rather than
  silently truncating the value to `int32`. The aggregator only uses `<int,int>`.
- **Function-sensor `RestartTimer` is a no-op.** The native function sensor's post period is fixed at
  creation and cannot be re-armed, so `RestartTimer` does nothing and `GetInterval` reports the actual
  (creation-time) period — it does not echo an interval that never took effect.
- **Values-function buffer is a bounded sliding window** (100 000 entries) vs the managed unbounded
  buffer — sized for the aggregator's per-window accumulators.
- **`SendFileAsync` is synchronous despite its name.** The native `FileSensor::SendFile` reads the
  file on the calling thread (the managed version ran on a `Task`), so a large/slow file blocks the
  caller. It reuses one cached file sensor per sensor path, creating it on first send.
- **`HSMBarSensorOptions::bar_tick_period` is dropped.** The native `BarOptions` has no sub-bar tick
  field (only `bar_period`/`post_period`/`precision`), so the managed `BarTickPeriod` is not applied.
- **Last-value / function-sensor descriptions are dropped** — the native `CreateLastValue*` /
  `CreateFunctionSensor` factories take no description argument.
- **`Initialize(config_path, write_debug)` and `RedirectAssembly()` are no-ops** — kept for source
  compatibility; the collector is configured entirely through the constructor.

## Incremental migration off the wrapper — `DataCollectorProxy::Native()`

If the goal is to *stop* using the wrapper over time (write new sensors directly against
`hsm::collector`, then delete the wrapper once nothing calls it), you don't need a big-bang rewrite.
`DataCollectorProxy::Native()` returns the wrapper's underlying `hsm::collector::Collector&`, so new
sensors are created directly on the **same collector and the same server connection** while existing
sensors keep going through the wrapper:

```cpp
#include "HSMCppWrapper.h"
#include <hsm_collector/hsm_collector.hpp>   // only needed where you call Native()

hsm_wrapper::DataCollectorProxy proxy(key, address, port, module);
// ... existing sensors via the wrapper API ...

// New sensors — native, no wrapper sensor types:
hsm::collector::SensorOptions opts;
opts.description = "…";
auto sensor = proxy.Native().CreateDoubleSensor("computer/module/path", opts);
sensor.AddValue(42.0);
```

Key points:

- **One collector, one connection.** `Native()` hands back the wrapper's own collector — there is no
  second collector, no second registration batch, no second access-key. Do **not** construct a
  separate `hsm::collector::Collector` alongside the wrapper.
- **No second runtime copy.** The wrapper DLL re-exports the native C ABI (a generated module-
  definition file lists the `extern "C"` `hsm_*` functions), so a consumer includes the
  `hsm_collector` headers and links **only** `HSMCppWrapper` — the inline `hsm::collector` calls
  resolve against the DLL's exports. The consumer does **not** link `hsm_collector_core`.
- **Lifecycle stays with the wrapper.** Keep driving `Start`/`StartAsync`/`Stop` through the proxy;
  it installs the Windows metric sources on that collector, and the transport is the one the proxy
  chose (the session, or HTTP after `proxy.UseHttpTransport()`). Do not call `UseSessionTransport`/
  `UseHttpTransport` on `Native()` yourself: choose through the proxy. Native sensors created
  before or after Start register correctly (the native collector accepts sensor creation while
  running).
- **Table sensors (wrapper 2.0.0).** The wrapper's own ABI has no table type; a host makes table
  sensors through `Native()`:

  ```cpp
  #include <hsm_collector/tables.hpp>

  hsm::collector::TableSensorOptions options;
  options.columns = { hsm::collector::TableColumn::Double("bid"), hsm::collector::TableColumn::Double("ask") };
  auto quotes = proxy.Native().CreateTableSensor("quotes/EURUSD", options);
  quotes.AddRow(std::chrono::system_clock::now(), { 1.0841, 1.0843 });
  ```

  They need the session and a server that has table sensors: the first HSMServer release with the
  table connection (#1845), which is later than the first one with sessions (3.43.0; neither 3.43.x nor
  3.44.0 has it). On such a server and the default transport they register and deliver over the
  session's table connection; after `proxy.UseHttpTransport()` they are `Unavailable` (the reason names
  the session) and their rows are dropped and counted. Against a server with sessions but no table
  connection, values and every other sensor flow as usual and table sensors deliver nothing: what the
  server answers to the table registration decides the state (`Refused` for a 4xx or an error for the
  path, with that answer as the reason; `Pending`, asked again, for a 5xx or no answer); one whose
  registration is taken stays `Registered` while the server refuses the table connection's upgrade (3.44.0
  answers `400`, the session route wanting the subprotocol `hsm.sensors.v1`), which is logged once and
  asked again every 5 minutes, and its rows are dropped and counted once the backlog is full. Behaviour: `aicontext/features/collector/table-sensors/feature.md`.
- **Endgame.** When the last wrapper sensor/lifecycle call is gone, the consumer already holds a real
  `hsm::collector::Collector` (just reached via `proxy.Native()`); swapping the proxy for a directly
  owned collector and dropping the wrapper is then a mechanical change, not a rewrite.

## Building against the native API

Whichever package manager you use, the CMake usage is identical:

```cmake
find_package(hsm_collector CONFIG REQUIRED)
target_link_libraries(my_app PRIVATE hsm_collector::hsm_collector_cpp)
```

Consume the package one of three ways:

- **CMake `find_package`** — `cmake --install` the collector to a prefix, then point
  `CMAKE_PREFIX_PATH` at it.
- **Conan** — `conan create src/native/collector` (or add `hsm-collector/0.4.0` to your
  `conanfile`), with `-o hsm-collector/*:http=True` for the libcurl transport.
- **vcpkg** — add the overlay port: `vcpkg install hsm-collector
  --overlay-ports=src/native/collector/vcpkg-port` (feature `http` for curl), then build with the
  vcpkg toolchain. For a registry, replace the port's `SOURCE_PATH` with a `vcpkg_from_github` block
  at a release tag.

See `src/native/collector/examples/console/` for a complete example (and its `standalone/`
subproject for the `find_package` consume path). API reference: `docs/native-collector/Doxyfile`
(generated HTML in the CI `doxygen` lane). The C ABI itself is documented in
`docs/native-collector-c-abi.md`.
