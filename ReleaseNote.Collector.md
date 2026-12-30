# HSM DataCollector 5.3.1-preview

Prerelease for testing. Fixes to the log folder report of 5.3.0-preview; the public API and the wire do not change.

## Fixed
* **`ReportLogFolder(folder, kinds)`**: when the enumeration of `kinds` throws, the reason is now on `Collector errors` as well as in the log, like any other refusal ("The log folder was not reported: ..."). The folder reported before is kept.
* **The last report of a stop**: when the server does not take the folder that a `Stop` sends last, the error says that it is sent again at the next `Start`. It said that the collector keeps sending it, which a stopped collector does not do. No answer within the time of the stop is now said too.
* Each `Start` / `Stop` of the collector left one `CancellationTokenSource` undisposed; it is disposed now.

# HSM DataCollector 5.3.0-preview

Prerelease for testing. New since 5.0.2-preview: a module reports its log folder; a collector that does not call it sends the same bytes as before.

## New
* **`ReportLogFolder(folder)`** and **`ReportLogFolder(folder, kinds)`** on `DataCollector` (and the interface `ILogFolderCollector`): the module (`CollectorOptions.Module`, required) tells the server where it keeps its logs and, optionally, which kinds of files are there (`LogKindDeclaration`: `Name`, `Mask`, `StartPattern`, `Vrl`). The collector reads no log file. Every `Start` sends the last folder again; a call while it runs is sent at once. It returns false, and logs why, without a module, folder, kind name or mask.
* Nothing waits for the report: it goes in a request of its own, apart from the registrations and the values. After no answer or a 5xx it is sent again in 15 s, then twice as long each time, up to 30 min; a 4xx, or a refusal the server names in a 200, is final. Each is logged once, with the server's text for the latter.

## Fixed
* Windows: the `Process CPU` sensor of the collector's own process no longer reports a `NullReferenceException` when its process is stopped or restarted: a counter that could not be rebound completely is bound again at the next read, and a read in progress while the sensor stops finishes on the counters it took (#2154).

## Server
* HSMServer 3.46.8 and later stores the folder and reads it. An older server refuses the report: it is logged as an error, and nothing else is lost. Servers before 3.43.0 answer 500, so there the report is repeated, at most every 30 min once the pauses have grown.

# HSM DataCollector 5.0.2-preview

Prerelease for testing. New since 5.0.1-preview: a build error for apps on .NET 6 and 7, and bug fixes; no API or wire changes.

## Supported frameworks
* .NET 8 and later, and .NET Framework 4.7.2 and later. **Apps on .NET 6 and 7 stay on 4.x or earlier.** Such an app no longer builds against 5.x: it fails with error `HSMDC0001`, which says so. Before, NuGet gave it the .NET Framework build with warning NU1701 only; the app built and ran, and every command and value failed to send (`FileLoadException` for `System.Text.Json` 8.0.0.5), so nothing reached the server (#2019). A multi-targeting project fails only for its .NET 6/7 frameworks. A .NET Standard 2.0 library still builds (with NU1701, as before): the app that hosts it decides which build of the collector runs.

## Fixed
* An error the collector reports while it takes no values (before `Start()`, or between a `Stop()` and the next `Start()`), such as a configuration call it refuses, now reaches the `Collector errors` sensor when the collector next reaches Running, once, with its repeat count. Before, it reached the log only, and a host without a logger never saw it. At most as many different errors as the deduplicator keeps are held; any beyond that are counted in the delivered message (#1772).
* `Process time in GC` gets values on the .NET 8 build: the collector's listener now asks the runtime for a counter interval (the sensor's bar tick period, at least 1 second), without which the runtime publishes no counters to it. The listener is also released when the sensor is disposed without a `Stop()` (#2020).
* On a saturated CPU, ordinary file values queued behind a file value large enough to go to the large-file uploader no longer wait seconds for the uploader's thread to start: the thread is made at normal priority and lowers itself to below normal as it starts, as the native collector's does (#2023).

# HSM DataCollector 5.0.1-preview

Prerelease for testing. New since 5.0.0: fixes of the stop drain only; no API, wire or default-sensor changes.

## Fixed
* A stop no longer sends a value twice when a superseded large-file send gives its routed value back: the give-back waits until the value loops are over, a routed value that began during the stop's wait is dropped instead of given back, and a large file's owner is told only after its upload stops being current — so a `Stop()` that races a finished upload closes the file connection with 1000 instead of aborting it (#2013).
* A queue loop that runs past its stop bound no longer skips the drain: what was queued for the stop, registrations included, is drained once the straggler loop ends (#2131), and the drain budget now starts when the routed values are back (#2128).

# HSM DataCollector 5.0.0

Stable release: the code of 5.0.0-preview, unchanged. The first stable version since 3.5.0; it brings the previews 3.10.0, 4.0.0, 4.1.0, 4.2.0 and 5.0.0, described below.

## Before upgrading from 3.5.0
* **The collector session is the default transport** (4.0.0): one WebSocket on 443, no fallback to HTTP. Needs **HSMServer 3.43.0** or later and a proxy that passes WebSockets; otherwise set `CollectorOptions.Transport = Http`.
* **`net8.0` and `net472` builds** (5.0.0): the `net6.0` build is gone; apps on .NET 6 or 7 move to .NET 8 or stay on 3.5.0 (or a 4.x preview). 5.0.0 does not refuse them at build time; it hands them the .NET Framework build, which sends nothing there (#2019, refused with an error since 5.0.2-preview).
* `Service alive` registers a 5-minute inactivity alert (3.10.0): expect real alerts for collectors that are off.
* New dependency **`ColPack`** 0.1.0 (Apache-2.0, pure managed), besides `ZstdSharp.Port` and `System.IO.Hashing` (4.1.0).

## New since 3.5.0
* **Table sensors** (`CreateTableSensor`, 4.1.0): needs HSMServer 3.45.0 and the session.
* **Large files** (`WatchLargeFiles`, `SendLargeFileAsync`, 4.2.0): crash dumps and other big files, resumable; needs HSMServer 3.46.0 and the session.
* TCP connection failure rate sensor, server directives, `SensorOptions.PreviousPaths` (3.10.0).
* A log line at every `Start` naming the server and the transport (5.0.0).

# HSM DataCollector 5.0.0-preview

Prerelease for testing. New since 4.2.0-preview: the .NET build of the package targets .NET 8 instead of .NET 6 (#1975), and the table block library bundled in it takes its column types from the ColPack package (ADR-0027). The only behaviour change is one more log line at Start.

## Breaking changes
* The package ships **`net8.0`** and **`net472`** builds; the `net6.0` build is gone (.NET 6 has been out of support since November 2024). Apps on .NET 8, 9, 10 and later use the `net8.0` build; apps on .NET Framework 4.7.2 and later keep the `net472` build. An app on .NET 6 or 7 is not supported by 5.0.0 (NuGet would hand it the .NET Framework build with warning NU1701): move it to .NET 8 or later, or stay on 4.x.
* `HSMTableBlocks.TableColumnType` and `HSMTableBlocks.TableNullMap`, public in the bundled `HSMTableBlocks.dll` though not part of the collector's API, moved to the new dependency **`ColPack`** (Apache-2.0, pure managed): the same names, values and bit order in the namespace `ColPack.Batches`. Code that named them changes its `using`; the collector's own API (`TableColumn`) is unchanged.

## Logging
* Every `Start` writes one Info line saying where the collector sends and over which transport, e.g. `The collector sends to https://hsm.example.com/api/sensors over the collector session.` (#2006). A password in `ServerAddress` (`https://user:password@host`) is not written.

# HSM DataCollector 4.2.0-preview

Prerelease for testing. New since 4.1.0-preview: large files.

## New
* **Large files** (`ILargeFileCollector`, ADR-0022): `WatchLargeFiles(sensorPath, folder, mask, LargeFileOptions)` uploads every settled file of a watched folder (crash dumps above all); `SendLargeFileAsync(sensorPath, filePath, LargeFileOptions)` hands over one file and completes with its outcome. A file is uploaded in compressed pieces on a third WebSocket of the collector session, at most 10 MB/s by default, continues from the server's piece after a lost connection or a restart, and its source is deleted once the server has stored and checked it. On the server it is a value of a File sensor: secure by default (a zip under the product's dump password).
* `LargeFileOptions`: `SettleTime` (60 s), `DeleteAfterUpload`, `MaxBytesPerSecond`, `NewFileAlert`, `Secure`, `SensorOptions`. `CollectorOptions.DataFolder` keeps the upload state across restarts (the user's local application data by default).
* Watches and handed-over files that cannot be sent are reported and counted; nothing throws because the network or the server is missing.

## Behaviour changes
* On a session, a file value larger than a quarter of the session frame (1 MiB by default) goes on the file connection and is stored as a large file value that is not secure; before, it was dropped and counted.
* `Stop`: such a value whose upload has not begun goes in the stop drain the ordinary way (#1965); one whose upload has begun is dropped, said and counted.

## Compatibility
* Large files need **HSMServer 3.46.0** or later and the session transport. Against an older server, or on `CollectorOptions.Transport = Http`, file values behave as before and watched or handed-over files are not sent.

Docs: wiki page "DataCollector Large Files".
