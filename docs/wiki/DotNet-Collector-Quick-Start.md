# .NET Collector Quick Start

For: .NET developer · Applies to: server 3.46+, HSMDataCollector 3.5+

HSMDataCollector is a NuGet library your application uses to send its own values to HSM, and
optionally the CPU, memory and disk of its machine and process. It queues values and sends them in
batches in the background; a failure to send never throws into your code.

**Before you start:**

- a .NET 6+ or .NET Framework 4.7.2+ application (the coming 5.0 needs .NET 8+);
- a product and its access key (**Configuration → Access keys**);
- the application's machine can reach `https://<HSM_DOMAIN>` on port 443.

## Steps

1. **Add the package.**

   ```bash
   dotnet add package HSMDataCollector.HSMDataCollector
   ```

   The package is `HSMDataCollector.HSMDataCollector`. A different package named `HSMDataCollector`
   exists on NuGet and is not this one.

2. **Create the collector, add sensors, start it.**

   ```csharp
   using HSMDataCollector.Core;

   var collector = new DataCollector(new CollectorOptions
   {
       ServerAddress = "https://<HSM_DOMAIN>",
       Port = 443,
       AccessKey = "<ACCESS_KEY>",
   });

   // Optional: the machine's and the process's own sensors.
   collector.Windows.AddSystemMonitoringSensors()   // use collector.Unix on Linux
                    .AddProcessMonitoringSensors()
                    .AddCollectorMonitoringSensors();

   var queueLength = collector.CreateIntSensor("orders/queue_length");
   var lastError = collector.CreateStringSensor("orders/last_error");

   await collector.Start();
   ```

   Set `Port = 443` explicitly: the stable package 3.5 defaults to port 44330, which current servers
   no longer serve. From 4.0 the default is 443.

3. **Send values wherever your code knows them.** Every sensor method may be called from any thread.

   ```csharp
   queueLength.AddValue(orders.Count);
   lastError.AddValue(exception.Message);
   ```

4. **Stop it when the application shuts down.** `Stop` sends what is still queued.

   ```csharp
   await collector.Stop();
   collector.Dispose();
   ```

## Check

Run the application and send a value.

You should see: within about 15 seconds the sensors `orders/queue_length` and `orders/last_error`
appear in the product, and the default sensors under `.computer` (the machine) and `.module`
(the collector and the process).

## Choosing a sensor

| You have | Create |
|---|---|
| A reading at a moment: a count, a size, a flag, a text | `CreateIntSensor`, `CreateDoubleSensor`, `CreateBoolSensor`, `CreateStringSensor` |
| Many readings, and the minimum, maximum and mean per period are enough | `CreateIntBarSensor`, `CreateDoubleBarSensor` |
| Events, and you want how many per second | `CreateRateSensor` |
| A value you can compute on a timer | `CreateNoParamsFuncSensor` |
| A file to attach, such as a report | `CreateFileSensor` |

Each `Create...Sensor` takes the path as its first argument. Creating a sensor of the same kind on
the same path again returns the existing one.

## Useful options

| Option | Default | Use it to |
|---|---|---|
| `ClientName` | none | Name the client in the server's logs |
| `AllowUntrustedServerCertificate` | `false` | Accept a self-signed server certificate |
| `PackageCollectPeriod` | 15 s | Send more or less often |
| `MaxQueueSize` | 20000 | Bound the memory used while the server is unreachable |

Values that do not fit into a full queue are dropped and counted by the collector's own sensors.

## If it fails

| Symptom | What to do |
|---|---|
| Nothing arrives | Call `await collector.TestConnection()` and read its `Error`. Check the port (443) and the key. Turn on the collector's log with `collector.AddNLog(...)`. |
| A certificate error | Trust the server's certificate on the machine, or set `AllowUntrustedServerCertificate = true` for a self-signed server. |
| Some values are missing | The queue was full while the server was unreachable. Raise `MaxQueueSize`, or add the queue overflow sensor with `AddQueueOverflow()` to see when it happens. |

## See also

- [Choose a Source](Choose-a-Source)
- [How Alerts Work](How-Alerts-Work)
