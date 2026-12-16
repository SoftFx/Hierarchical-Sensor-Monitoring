# .NET Collector Quick Start

HSMDataCollector is a NuGet library your application uses to send its own values to HSM, and
optionally the CPU, memory and disk of its machine and process. It queues values and sends them in
batches in the background; a failure to send never throws into your code.

**Before you start:**

- an application on .NET 8 or later, or .NET Framework 4.7.2 or later. On .NET 6 or 7 see
  [Version Compatibility](Reference-Version-Compatibility#the-net-collector);
- a server from version 3.43.0;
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

   IDataCollector collector = new DataCollector(new CollectorOptions
   {
       ServerAddress = "https://<HSM_DOMAIN>",
       AccessKey = "<ACCESS_KEY>",
       Module = "orders",
   });

   // Optional: the machine's and the process's own sensors.
   collector.Windows.AddSystemMonitoringSensors()   // use collector.Unix on Linux
                    .AddProcessMonitoringSensors()
                    .AddCollectorMonitoringSensors();

   var queueLength = collector.CreateIntSensor("queue_length");
   var lastError = collector.CreateStringSensor("last_error");

   await collector.Start();
   ```

   `Module` is the name of your application. It becomes the node that holds its sensors.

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
appear in the product, the machine's sensors under `.computer`, and those of the process and the
collector under `orders/.module`. One of them, `Service alive`, raises an alert when the application is
silent for 5 minutes.

## Next

- Which sensor for which value, units, alerts in code, and the ready-made sensors:
  [.NET Collector Sensors](DotNet-Collector-Sensors).
- What happens when the server is unreachable, and all options:
  [.NET Collector Lifecycle and Diagnostics](DotNet-Collector-Lifecycle-and-Diagnostics).

## If it fails

| Symptom | What to do |
|---|---|
| Nothing arrives | Call `await collector.TestConnection()` and read its `Error`. Check the address and the key. If the test is fine, a proxy may block WebSockets: set `Transport = CollectorTransport.Http`. Turn on the collector's log with `collector.AddNLog(...)`. |
| A certificate error | Trust the server's certificate on the machine, or set `AllowUntrustedServerCertificate = true` for a self-signed server. |
| Some values are missing | The queue was full while the server was unreachable. Raise `MaxQueueSize`, or add the queue overflow sensor with `AddQueueOverflow()` to see when it happens. |

## See also

- [Choose a Source](Choose-a-Source)
- [How Alerts Work](How-Alerts-Work)
