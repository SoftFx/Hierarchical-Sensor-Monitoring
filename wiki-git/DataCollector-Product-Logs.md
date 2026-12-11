# DataCollector Product Logs

> You need HSMServer 3.46.13 or later and one of: HSMDataCollector `5.3.0-preview` (.NET), the native collector 0.19.0 (C, C++), the C++ wrapper 2.3.0; or a later version of it.

This page is for a developer whose application already has an HSM collector and writes log files. With one call the application tells HSM where its log files are and how to read them. The lines then appear in the log store under your product. How an administrator sets up the store and the hosts is on [Product Logs](Product-Logs).

The collector sends only the folder and the reading rules, never a log line. The HSM agent on the host reads the files. Your application keeps writing them as it does now.

---

## What you declare

| Word | Meaning |
|---|---|
| **Module** | The part of your product that writes the logs: the `Module` option your collector already has. Required here. |
| **Log folder** | The absolute folder the module writes to. |
| **Kind** | One sort of log file in that folder: a name and a file mask. You may declare several. |
| **Start pattern** | Optional. A regular expression that matches the first line of a record. The lines up to the next match, such as a stack trace, join that record. Without it, every line is a record. |
| **VRL** | Optional. A short script that takes fields out of a record, in [Vector's language](https://vector.dev/docs/reference/vrl/). |

Every line in the store gets the fields `product`, `host`, `module` and `kind`. You write none of them.

The example on this page: the module `Api` of the product `Billing` writes `*.log` files to `/srv/billing/api`, and its records look like this:

```
2026-12-11 10:42:01 ERROR Payment 18 failed
System.TimeoutException: no answer
   at Billing.Api.Pay()
```

## .NET

```csharp
using HSMDataCollector.Core;
using HSMSensorDataObjects.SensorRequests;

var collector = new DataCollector(new CollectorOptions
{
    ServerAddress = "https://hsm.example.com",
    AccessKey = "<access key of the product>",
    ComputerName = Environment.MachineName,
    Module = "Api",
});

collector.ReportLogFolder("/srv/billing/api", new[]
{
    new LogKindDeclaration
    {
        Name = "event",
        Mask = "*.log",
        StartPattern = @"^\d{4}-\d{2}-\d{2} ",
        Vrl = """
            parsed = parse_regex!(.message, r'^(?P<time>\S+ \S+) (?P<level>[A-Z]+) ')
            .timestamp = parse_timestamp!(parsed.time, "%Y-%m-%d %H:%M:%S", timezone: "UTC")
            .level = parsed.level
            """,
    },
});

await collector.Start();
```

`ReportLogFolder` also works on an `IDataCollector` that is this `DataCollector`; on your own implementation of the interface, such as a test double, it throws `NotSupportedException` unless that implements `ILogFolderCollector` too. The `"""` string needs C# 11; with an older compiler use a verbatim string.

## C++

```cpp
#include <hsm_collector/hsm_collector.hpp>

hsm::collector::CollectorOptions options;
options.server_address = "https://hsm.example.com";
options.access_key = "<access key of the product>";
options.computer_name = "web-1"; // the host name of this machine
options.module = "Api";

hsm::collector::Collector collector(options);
collector.UseSessionTransport();

collector.ReportLogFolder("/srv/billing/api", {
    { "event", "*.log", R"(^\d{4}-\d{2}-\d{2} )", R"vrl(
parsed = parse_regex!(.message, r'^(?P<time>\S+ \S+) (?P<level>[A-Z]+) ')
.timestamp = parse_timestamp!(parsed.time, "%Y-%m-%d %H:%M:%S", timezone: "UTC")
.level = parsed.level
)vrl" },
});

collector.Start();
```

The C++ wrapper has the same call on `DataCollectorProxy`, with an empty string where there is no start pattern or VRL. It has no computer name, so every host of the product reads the folder it reports.

## C

```c
#include <hsm_collector/hsm_collector.h>

hsm_collector_options_t options = { 0 };
options.server_address = "https://hsm.example.com";
options.port = 443;
options.access_key = "<access key of the product>";
options.computer_name = "web-1"; /* the host name of this machine */
options.module = "Api";

hsm_collector_t* collector = NULL;
hsm_collector_create(&options, &collector);
hsm_collector_use_session_transport(collector);

const hsm_log_kind_t kinds[] = { { "event", "*.log", "^\\d{4}-\\d{2}-\\d{2} ", NULL } };
hsm_collector_report_log_folder_with_kinds(collector, "/srv/billing/api", kinds, 1);

hsm_collector_start(collector);
```

`NULL` stands for no start pattern or no VRL.

---

## Rules of the call

- **When.** Before or after Start, from any thread. The collector sends the report at every Start, and at once if it is running.
- **The last call wins.** It replaces the folder and all kinds. A call without kinds takes back the kinds declared before.
- **One folder per module and host.** Two folders need two modules, each with its own collector.
- **The computer name decides who reads.** Only the host with that name reads the folder. Use the machine's real host name, not a label. Without a computer name, every host of the product reads the folder.
- **The folder alone is enough.** Without kinds the module is shown and not read, until an administrator adds a kind for it on the server.
- **A new version brings its own kinds.** Change a mask, a pattern or the VRL in your code, and the hosts follow after the next start. If you rename a kind or the module, the hosts read its files again from the start, and the store holds those lines twice.

## Limits

| What | Limit |
|---|---|
| Module name, kind name | 1 to 64 letters, digits, `.`, `_`, `-`; starts with a letter or digit; no spaces |
| Folder | absolute, printable ASCII |
| Mask | relative to the folder; only `.log` and `.csv` files; `*` stays within one folder: `Core/*.log` |
| Kinds | 50 in one report |
| Start pattern | 2000 characters; no look-around |
| VRL | 64 KiB; no functions that reach the network, the environment, secrets or Vector's own log |
| One record | 240 KiB with its fields; of a larger one the first 32,768 characters are kept |
| One product | 200 reported folders, and 100 in total when each folder is counted once per kind |

In the VRL:

- The record is in `.message`. Fields you set are stored with it.
- Set `.timestamp` to the record's own time. Otherwise the record gets the time it was read.
- A time older than half of the store's retention, or more than a day ahead, is replaced with the time of reading. The record's own time is then in `original_time`.
- If the script fails on a record, the record is stored as it came. `abort` drops it.
- You may set `.kind`, but take it from the file name (`.file`), not from the text of a line. Each value becomes a stream of its own in the store.
- Passwords are hidden before your script runs, by the rules an administrator set. Better not to log them at all.

## When something refuses

**The call returns `false`** (in C, another result than `HSM_RESULT_OK`) when the collector has no module, the folder is empty, or a kind has no name or mask. The reason is in the collector's log and its sensor `Collector errors`. The report made before stays.

**The server refuses.** This is an error in the same two places. Nothing else of your collector stops: sensors and values go on.

| The message says | What to do |
|---|---|
| `The log folder report is refused: AccessKey doesn't have CanAddSensors.` | Give the key that permission. |
| `The log folder report is refused: folder: ...`, `module: ...` or `computerName: ...` | Nothing was taken. Correct that name or folder. |
| `The log folder report is refused: This folder is, holds or is in the conventional log folder ...` | You reported `/var/log/hsm` (Windows: `%ProgramData%\HSM\logs`), a folder above it or one in it. The agent already reads that folder as `<module>/<kind>/<file>` for its own product, so remove the call of `ReportLogFolder`. If your application belongs to another product, write its logs to a folder of its own and report that one, or ask an HSM administrator to add the folder by hand. |
| `The log folder is taken; 1 of its 2 declared kinds are refused and not stored: kinds[1].mask: ...` | The folder and the good kinds are in use. Correct the kind named; the count starts at 0. |
| `HTTP 400` | The server is too old. Update it. The report goes again at the next start. |

**The server does not answer.** The collector tries again after 15 seconds, then ever more rarely, up to every 30 minutes.

**The host refuses.** Your application is not told. The page **Configuration → Product logs → Logs of a product** shows it in the row of your module: `Not allowed on this host` until the host's administrator allows the folder, or `Problem` with the reason, for example VRL that does not compile. A broken kind stops alone. The VRL and the start pattern are compiled only on the host, so check this page after the first start of a new version.

**An administrator can change it.** On **Logs of a type** an administrator can replace a kind you declared or switch it off. On **Logs of a product** an administrator can enter another folder for your module.

## What the host's administrator does, once

Nobody can open a folder to HSM from your code or from the server. On each host the administrator:

1. runs an HSM agent with product logs switched on and your product's key added to it;
2. allows the folder, with the one command the row of your module shows. Allowing a parent folder covers every module that logs below it later.

The steps are in [Product Logs, First setup](Product-Logs#first-setup).
