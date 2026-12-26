# .NET Collector Lifecycle and Diagnostics

How the collector starts and stops, what happens to values while the server is unreachable, and how
to see what the collector itself is doing. Its main promise: it never throws into your code because
of the network, and never blocks your shutdown.

## Start and stop

```csharp
collector.ToRunning += () => log.Info("HSM collector is running");

await collector.Start();
// ... the application works ...
await collector.Stop();
collector.Dispose();
```

| State | Meaning |
|---|---|
| `Stopped` | Not started, or stopped. Sensors can be created; their values are not taken. |
| `Starting` | Registers the sensors |
| `Running` | Takes values and sends them |
| `Stopping` | Sends what is left |
| `Disposed` | Final. Create a new collector to go on. |

- `Start` does not need the server. When it is unreachable the collector runs and keeps trying.
- Sensors can be created before `Start` and while running.
- `Stop` sends what is queued and returns within a few seconds, also when the server does not answer.
  What it could not send by then is lost.
- `Start` works again after `Stop`, not after `Dispose`.
- Keep one collector for the whole life of the application. Do not create one per request.

In an ASP.NET Core or worker service, start and stop it with the host:

```csharp
public sealed class HsmService(IDataCollector collector) : IHostedService
{
    public Task StartAsync(CancellationToken token) => collector.Start();

    public Task StopAsync(CancellationToken token) => collector.Stop();
}
```

## When the server is unreachable

Values wait in memory and are sent in order when the server is back, with the time at which you added
them. The queue holds `MaxQueueSize` values, 20,000 by default. When it is full, the oldest values
are dropped and counted. Nothing is written to disk: a restart of the application loses the queue.

How long that lasts: 100 values per second fill the default queue in a little over 3 minutes. Raise
`MaxQueueSize`, or send less by using bar sensors.

## How it connects

From version 4 the collector keeps one WebSocket connection to the server, over the same port 443. It
needs a server from 3.43.0, and a proxy on the way that lets WebSockets through. There is no automatic
switch back to plain requests. Where WebSockets cannot pass, choose them yourself:

```csharp
new CollectorOptions { Transport = CollectorTransport.Http, /* ... */ }
```

[Table sensors](Table-Sensors) and [large files](Large-Files-and-Dumps) need the WebSocket.

## See what the collector does

**Test the connection** without starting:

```csharp
var result = await collector.TestConnection();
if (!result.IsOk)
    Console.WriteLine($"{result.Code}: {result.Error}");
```

**Write a log.** `collector.AddNLog()` writes into a `Logs` folder next to the application. To use
your own logger, implement `ICollectorLogger` and pass it to `collector.AddCustomLogger(...)`.

**Watch it on the server.** `AddAllModuleSensors()` adds under `.module`:

| Sensor | Tells |
|---|---|
| `Service alive` | The application runs and reaches the server. Alerts after 5 minutes of silence. |
| `Collector errors` | Errors inside the collector, and exceptions in your function sensors |
| `Collector queue stats/Queue overflow` | Values dropped because the queue was full. Put an alert on it. |
| `Collector queue stats/Package process time` | How long values waited before they were sent |

## Options of the collector

| Option | Default | Use it to |
|---|---|---|
| `ServerAddress`, `Port` | port 443 | Point to the server |
| `AccessKey` | | The key of the product |
| `ClientName` | none | Tell clients apart in the server's `Clients` statistics |
| `ComputerName`, `Module` | none | Build the path, see [.NET Collector Sensors](DotNet-Collector-Sensors#where-the-sensor-appears-in-the-tree) |
| `Transport` | WebSocket | Choose plain HTTPS requests with `Http` |
| `PackageCollectPeriod` | 15 s | Send more or less often |
| `MaxQueueSize` | 20,000 | Bound the memory, or survive longer outages |
| `RequestTimeout` | 30 s | Wait longer for a slow network |
| `AllowUntrustedServerCertificate` | `false` | Accept a self-signed certificate |

## If it fails

| Symptom | What to do |
|---|---|
| `TestConnection` is fine, but nothing arrives | The WebSocket is blocked on the way. Let it through, or set `Transport = CollectorTransport.Http`. |
| The error names the certificate | Trust the certificate on this machine, or allow an untrusted one for a test server. |
| The last values before a shutdown are missing | Await `Stop()`, and give the host time for it. |
| `HSMDC0001` when building, or an application on .NET 6 or 7 that sends nothing | Version 5 needs .NET 8 or .NET Framework 4.7.2. Update the application, or stay on version 3.5. |

## See also

- [Version Compatibility](Reference-Version-Compatibility)
- [Troubleshooting](Troubleshooting)
