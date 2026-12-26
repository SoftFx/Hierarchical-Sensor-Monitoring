# .NET Collector Sensors

Which sensor to create for which kind of value, the options that matter, and the ready-made sensors
for the machine and the process. Installing the package and starting the collector is in the
[quick start](DotNet-Collector-Quick-Start).

## Choose the sensor

| You have | Create | What is stored |
|---|---|---|
| A reading at a moment | `CreateIntSensor`, `CreateDoubleSensor`, `CreateBoolSensor`, `CreateStringSensor`, `CreateTimeSensor`, `CreateVersionSensor` | Every value you add |
| One state out of several | `CreateEnumSensor` | The number, shown with the name and color you give it |
| Many readings, and a summary is enough | `CreateIntBarSensor`, `CreateDoubleBarSensor` | One bar per period: min, max, mean, count, first, last |
| Events, and you want their rate | `CreateRateSensor` | The sum of the added values per second |
| A value that can be computed on a timer | `CreateFunctionSensor` | The result of your function, once per period |
| A value that matters only at the end | `CreateLastValueIntSensor` and others | The last value added, sent at `Stop` |
| Commands given to a service: start, stop, update | `CreateServiceCommandsSensor` | The command and who gave it |
| A report or another small file | `CreateFileSensor`, `SendFileAsync` | The file, up to 10 MB |
| A crash dump or another large file | `WatchLargeFiles`, `SendLargeFileAsync` | See [Large Files and Dumps](Large-Files-and-Dumps) |
| Rows with several numbers, many per second | `CreateTableSensor` | See [Table Sensors](Table-Sensors) |

For a value that changes many times a second, take a bar sensor. An `Int` or `Double` sensor stores
every reading, and that fills the queue and the disk.

Declare the collector as `IDataCollector`, so that the optional arguments shown here work:

```csharp
IDataCollector collector = new DataCollector(new CollectorOptions { /* ... */ });
```

## Examples

```csharp
using HSMDataCollector.Alerts;
using HSMDataCollector.Options;
using HSMSensorDataObjects;
using HSMSensorDataObjects.SensorRequests;

// A reading, with a status and a comment when something is wrong.
var queue = collector.CreateIntSensor("queue_length", "Orders waiting to be processed");
queue.AddValue(17);
queue.AddValue(250, SensorStatus.Error, "stuck on the payment provider");

// A state.
var state = collector.CreateEnumSensor("state", new EnumSensorOptions
{
    EnumOptions = new()
    {
        new EnumOption(0, "Stopped", "Takes no orders", 0xFF0000),
        new EnumOption(1, "Running", "Takes orders", 0x00FF00),
    },
});
state.AddValue(1);

// A summary per minute instead of every reading.
var duration = collector.CreateDoubleBarSensor("request_ms", new BarSensorOptions
{
    BarPeriod = TimeSpan.FromMinutes(1),
});
duration.AddValue(12.4);

// Events per second.
var requests = collector.CreateRateSensor("requests");
requests.AddValue(1);

// Computed by the collector every 30 seconds.
collector.CreateFunctionSensor("free_slots", () => pool.FreeSlots, new FunctionSensorOptions
{
    PostDataPeriod = TimeSpan.FromSeconds(30),
});
```

All methods can be called from any thread. A value that cannot be sent, such as `NaN`, is dropped and
does not throw.

## Where the sensor appears in the tree

The path you give is put under the module, and the module under the computer, when they are set:

| Options | Path `queue_length` becomes |
|---|---|
| neither `ComputerName` nor `Module` | `queue_length` |
| `Module = "orders"` | `orders/queue_length` |
| `ComputerName = "web-01"`, `Module = "orders"` | `web-01/orders/queue_length` |
| the sensor has `SensorLocation = SensorLocation.Product` | `queue_length`, whatever the collector's names are |

Set `ComputerName` when the same application runs on several machines; otherwise they all write into
one sensor. To rename a path later without losing history, see
[Sensor Paths, Moves and Aliases](Sensor-Paths-Moves-and-Aliases).

## Options of a sensor

| Option | Use it to |
|---|---|
| `Description` | Say what the value means. It is shown on the sensor's page, and AI agents read it. Markdown works. |
| `SensorUnit` | Show the unit, such as `Unit.MB` or `Unit.Seconds` |
| `TTL` | Alert when no value arrives for this long, see [Silence Rules](Silence-Rules) |
| `KeepHistory` | Keep history for another period than the product |
| `SelfDestroy` | Delete the sensor after this long without values. Good for temporary things, such as one sensor per job. |
| `AggregateData` | Store a run of equal values once |
| `Statistics = StatisticsOptions.EMA` | Also compute a smoothed value, usable in alerts |
| `EnableForGrafana` | Offer the sensor in [Grafana](Grafana) |
| `Alerts` | Create alert rules together with the sensor |

```csharp
var queue = collector.CreateIntSensor("queue_length", new InstantSensorOptions
{
    Description = "Orders waiting to be processed",
    SensorUnit = Unit.Count,
    TTL = TimeSpan.FromMinutes(5),
    Alerts = new()
    {
        AlertsFactory.IfValue(AlertOperation.GreaterThan, 100)
                     .ThenSendNotification("$product $path = $value")
                     .AndSetIcon("⚠")
                     .Build(),
    },
});
```

These options are the values a **new** sensor gets. When someone later changes the sensor on the
server, the application does not overwrite it, unless you set `IsForceUpdate = true`.

## Ready-made sensors

Add them before `Start`. Use `collector.Windows` on Windows and `collector.Unix` on Linux.

```csharp
collector.Windows.AddAllDefaultSensors(new Version(1, 4, 2));
```

| Method | Adds |
|---|---|
| `AddAllDefaultSensors(version)` | Everything below, and the version of your application |
| `AddAllComputerSensors()` | The machine: CPU, free memory, disks, network, OS information |
| `AddAllModuleSensors(version)` | The process and the collector |
| `AddSystemMonitoringSensors()` | CPU and free memory of the machine |
| `AddProcessMonitoringSensors()` | CPU, memory, threads, garbage collection of the process |
| `AddAllDisksMonitoringSensors()` | Free space, a prediction of when the disk is full, load. Windows; on Linux use `AddDiskMonitoringSensors()` for `/` |
| `AddWindowsInfoMonitoringSensors()` | Version, last restart, last update, errors in the Windows logs |
| `AddAllNetworkSensors()` | Connections and traffic. Windows |
| `AddCollectorMonitoringSensors()` | `Service alive`, the collector's version and errors |
| `AddAllQueueDiagnosticSensors()` | Dropped values, size and waiting time of the packages |

The machine's sensors appear under `.computer`, the others under `.module`. When an
[HSM Agent](Windows-Agent) already watches the machine, add only `AddAllModuleSensors`.

**Always add `AddCollectorMonitoringSensors()`.** `Service alive` beats every 15 seconds and comes
with an alert for 5 minutes of silence: this is how you learn that the application is gone.

## If it fails

| Symptom | What to do |
|---|---|
| A value does not appear, and nothing is logged | Values are dropped before `Start` and after `Stop`. |
| A sensor refuses values after you changed its type in code | A sensor keeps its type. Use a new path, or delete the old sensor. |
| A value appears late | Values are sent every 15 seconds. For a single urgent sensor set `IsPrioritySensor = true`. |

## See also

- [.NET Collector Lifecycle and Diagnostics](DotNet-Collector-Lifecycle-and-Diagnostics)
- [Sensor Types and Statuses](Reference-Sensor-Types-and-Statuses)
