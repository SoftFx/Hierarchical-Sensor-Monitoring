# C++ Collector

The native collector is a C++17 library your application uses to send its own values to HSM, with the
same sensors and the same behavior as the .NET one. It runs on Windows and Linux. Other languages can
use it through its C interface.

**Before you start:** CMake, a C++17 compiler, [vcpkg](https://vcpkg.io), and an access key of a
product.

## Add it to your project

The library is a vcpkg port, and the HSM repository is its registry.

1. **`vcpkg-configuration.json`**, next to your `vcpkg.json`:

   ```json
   {
     "default-registry": {
       "kind": "builtin",
       "baseline": "<a commit of vcpkg>"
     },
     "registries": [
       {
         "kind": "git",
         "repository": "https://github.com/SoftFx/Hierarchical-Sensor-Monitoring",
         "baseline": "<the latest commit of master>",
         "packages": ["hsm-collector"]
       }
     ]
   }
   ```

   `vcpkg x-update-baseline` fills in the newest commits later.

2. **`vcpkg.json`**. Without the feature `http` the library cannot send anything; `tables` adds table
   sensors and large files.

   ```json
   {
     "dependencies": [
       { "name": "hsm-collector", "features": ["http", "tables"] }
     ]
   }
   ```

3. **`CMakeLists.txt`**:

   ```cmake
   find_package(hsm_collector CONFIG REQUIRED)
   target_compile_features(billing PRIVATE cxx_std_17)
   target_link_libraries(billing PRIVATE hsm_collector::hsm_collector_cpp)
   ```

## Send values

```cpp
#include <hsm_collector/hsm_collector.hpp>

#include <iostream>

namespace hc = hsm::collector;

int main()
{
    hc::CollectorOptions options;
    options.server_address = "https://<HSM_DOMAIN>";
    options.access_key = "<ACCESS_KEY>";
    options.module = "billing";

    try
    {
        hc::Collector collector(options);
        collector.UseSessionTransport();
        collector.AddAllModuleSensors("1.4.2");

        auto queue = collector.CreateIntSensor("queue_length");
        auto duration = collector.CreateDoubleBarSensor("request_ms");

        collector.Start();

        queue.AddValue(17);
        duration.AddValue(12.4);

        // ... the application works ...

        collector.Stop();
    }
    catch (const hc::Error& error)
    {
        std::cerr << error.what() << '\n';
        return 1;
    }
}
```

- **Choose the transport before `Start`.** `UseSessionTransport()` keeps one WebSocket connection and is
  the right one for most. `UseHttpTransport()` sends plain requests, for a proxy that does not pass
  WebSockets. **Without either, nothing is sent.**
- `Stop` sends what is still queued.
- Mistakes of the call, such as an empty key, throw `hc::Error`. Network failures do not.

## Check

Run the application. You should see the sensors `billing/queue_length` and `billing/request_ms` in the
product within about 15 seconds, or when the application stops, and the collector's own under
`billing/.module`.

## The sensors

They are the same as in .NET, see [.NET Collector Sensors](DotNet-Collector-Sensors) for choosing one.

| You have | Create |
|---|---|
| A reading | `CreateIntSensor`, `CreateDoubleSensor`, `CreateBoolSensor`, `CreateStringSensor`, `CreateTimeSpanSensor`, `CreateVersionSensor` |
| A state | `CreateEnumSensor` |
| Many readings, summed up per period | `CreateIntBarSensor`, `CreateDoubleBarSensor` |
| Events per second | `CreateRateSensor` |
| A value computed on a timer | `CreateFunctionSensor` |
| A file | `CreateFileSensor`; large ones `SendLargeFile`, `WatchLargeFiles` |
| Rows | `CreateTableSensor` |

**An alert together with the sensor:**

```cpp
auto alert = collector.CreateAlert(hc::AlertKind::Instant)
                 .If(hc::AlertProperty::Value, hc::AlertOperation::GreaterThan, "100")
                 .ThenNotify("$product $path = $value");
queue.AttachAlert(alert);
```

**A table:**

```cpp
hc::TableSensorOptions table;
table.columns = { hc::TableColumn::Double("bid"), hc::TableColumn::Double("ask") };
auto quotes = collector.CreateTableSensor("quotes/EURUSD", table);

quotes.AddRow(std::chrono::system_clock::now(), { 1.0841, 1.0842 });
```

**The machine's CPU, memory and disks:** call `InstallWindowsMetricSources()` or
`InstallLinuxMetricSources()` first, then `AddAllComputerSensors()`. An [HSM Agent](Windows-Agent) or a
[Linux probe](Linux-Probe) on the machine does the same without your code.

## If it fails

| Symptom | What to do |
|---|---|
| Nothing arrives, and there is no error | No transport was chosen. Write the log: `collector.SetLogger(...)`, or `collector.EnableFileLogging("logs")`. |
| "transport is not available" | The library was built without the feature `http`. |
| A certificate error | Trust the server's certificate on the machine. For a test server: `options.allow_untrusted_server_certificate = true`. |
| The sensors of the machine have no values | Call `Install...MetricSources()` before `Start`. |

## Other languages

`hsm_collector.h` is the plain C interface below the C++ one. Use it from any language that can call C
functions. It is described in
[native-collector-c-abi.md](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/blob/master/docs/native-collector-c-abi.md).
For a few values from a script, the [Sensor API](Reference-Sensor-API) is simpler.

## See also

- [Examples in the repository](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/tree/master/src/native/collector/examples)
- [Choose a Source](Choose-a-Source)
