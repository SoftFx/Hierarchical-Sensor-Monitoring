# Large Files and Dumps

The collector can upload crash dumps and other files too large for an ordinary value. It sends them
in pieces in the background, continues after an interruption, and the server offers each one as a zip
archive. A folder can be watched, so that every new dump arrives by itself.

## Upload every new dump of a folder

```csharp
using HSMDataCollector.Core;
using HSMDataCollector.Options;

collector.WatchLargeFiles("crash_dumps", @"C:\dumps", "*.dmp");
await collector.Start();
```

**A file is deleted from the folder after the server has stored it.** Set `DeleteAfterUpload = false`
to keep it.

The file is taken when it has not changed for a minute, so a dump still being written is not sent by
halves. The server sends an alert for each new file, to the chats of the product.

## Upload one file

```csharp
var result = await collector.SendLargeFileAsync("reports", path, new LargeFileOptions
{
    DeleteAfterUpload = false,
    Secure = false,
});

Console.WriteLine($"{result.Outcome} {result.Reason}");
```

`Stored` means that the server has the whole file and has checked it.

## Options

| Option | Default | Meaning |
|---|---|---|
| `Secure` | `true` | The file is given out only as an encrypted archive, see below |
| `DeleteAfterUpload` | `true` | Delete the source when it is stored |
| `SettleTime` | 60 s | Wait until the file has not changed for this long |
| `MaxBytesPerSecond` | 10,000,000 | Limit the traffic; 0 is no limit |
| `NewFileAlert` | `true` | Alert on every new file |

In C++ the same is `WatchLargeFiles` and `SendLargeFile`, see [C++ Collector](Cpp-Collector).

## Set the password for secure files

A memory dump contains whatever the process had in memory: passwords, tokens, customer data. So files
are **secure** by default: the server encrypts each archive with AES-256 under the **dump password** of
the product. Without a password the files are kept, and cannot be downloaded.

1. Open the product's settings (**Products**, the product, **Edit**), section **Dump password**. A
   Manager of the product can do it.
2. Choose **Generate**, copy the password, save it.
3. Keep the password where your team keeps its secrets. No API and no AI agent can read it.

When you change the password, existing archives are encrypted again with the new one. The replaced
password stays visible there for a while, for archives downloaded earlier.

Send files with `Secure = false` only when everyone who can see the product may read them.

## Download

Open the sensor on **Home**, tab **Files**. A file that is `ready` has a download button. Everyone who
can see the product can download it; each download is recorded, and a Manager can see the list.

Open the archive with 7-Zip or WinRAR. The archiver built into Windows does not open AES-256.

**From a script**, with an [API token](API-Tokens#put-the-token-into-a-header-file): read the sensor's
history, and take `downloadUrl` from the value.

```bash
curl -s "https://<HSM_DOMAIN>/api/v1/sensors/<SENSOR_ID>/history?maxPoints=1" -H @hsm-auth.header
curl -O -J -H @hsm-auth.header "<downloadUrl from the answer>"
```

## Where the files are

On the server in the folder `LargeFiles`. A file lives as long as its value in the history: the period
is **Keep sensor history** of the sensor. Dumps are large, so give this sensor a short period, for
example two weeks.

## If it fails

| Symptom | What to do |
|---|---|
| The outcome or the watch is `Unavailable` | Read the reason. Large files need the collector's WebSocket connection, not plain HTTP requests. |
| The file is not taken | It is still changing, or the mask does not match. The watch has `State` and `StateReason`. |
| "waiting for the product's password" | Set the dump password. |
| "waiting for the collector, N%" | The upload was interrupted. It continues when the application runs again. |
| `Refused` | The file is above the server's limit, or the server's disk is nearly full, see `LargeFiles` in [Server Settings](Reference-Server-Settings). |

## See also

- [Storage and Retention](Storage-and-Retention)
- [.NET Collector Sensors](DotNet-Collector-Sensors)
