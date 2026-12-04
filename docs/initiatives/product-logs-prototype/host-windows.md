# Product logs, step 0 (#2035): the Windows host side — findings

> Findings of the step-0 prototype, kept as evidence for ADR-0026. The prototype itself (compose files, configurations, scripts and the raw outputs named below as `results/*.txt`, `scripts/`, `configs/`, `tool/`) is not in the repository; it is on the branch `prototype/2035-host-windows`, folder `prototypes/product-logs/host-windows/`.


Throw-away prototype, not for merge. Plan: `docs/initiatives/product-logs.md` (branch `feature/2034-product-logs`).

**Tested:** Vector **0.63.0** (`vector 0.63.0 (x86_64-pc-windows-msvc 62db166 2026-11-30)`), latest stable on 2026-12-04, official zip from the vectordotdev GitHub release. Windows 11 Enterprise 10.0.26300, a **non-elevated** user. .NET 8 for the test writer. Nothing was installed: no service, no registry change, no admin. Vector ran as a plain user process.

## How to rerun

```
bash fetch-vector.sh                      # zip + MSI + SHA256SUMS -> work\dist, checksum check, unzip to work\vector
dotnet build -c Release tool              # HostWinTool: .NET FileStream writer, EventLog writer, delete/probe helpers
python -I harness.py q2|q2remove|q3|q3sec|q4|q4env|q6files|q6events|q6buffer|all
python -I inspect-msi.py work\dist\vector-0.63.0-x64.msi
```

`configs/` holds the Vector configurations (`@CASE@` is replaced by the harness with an absolute Windows path containing a space). Everything the runs create is under `work\` (git-ignored). "Killed" below means TerminateProcess, i.e. a crash. Test events go to the Application log under an already registered event source (`EventLog.WriteEntry`, id 4242).

## 1. Distribution — yes, ship the zip

| | Zip `vector-0.63.0-x86_64-pc-windows-msvc.zip` | MSI `vector-0.63.0-x64.msi` |
|---|---|---|
| Size | 53,136,400 B | 53,583,872 B |
| SHA-256 | `f424d0f40a951020b962e6a401775c16ebef79a97f5516e96d63ab122c8857d4` — OK | `708a1684b5eaaa802b4b3214a5538e56942e8cb62f60058f2a84f1c749cc7aea` — OK |
| Content | 147 MB unpacked: `bin\vector.exe` (the only binary), `LICENSE.txt` (MPL-2.0), `LICENSE-3rdparty.csv`, `licenses\`, `README.md.txt`, `config\` | The same files into `C:\Program Files\Vector\` |

- The MSI does nothing the zip does not: no service, no environment changes. Ship the zip contents; do not run the MSI.
- `vector.exe` is self-contained and has no Authenticode signature; hosts that allow-list by publisher would block it.
- Licences: Vector is MPL-2.0; third-party crates are permissive; the only LGPL (`r-efi`) is one choice of three; no GPL. Obligations (a reading of MPL-2.0 §3.2–3.4, not legal advice): ship the executable unmodified with its licence files and notices, and say where the source of that exact version is. Bundling with the agent is a "Larger Work"; the agent's own licence is unaffected.
- Consequence: the bundle grows ~53 MB compressed / ~147 MB on disk. Pin version and SHA-256.

## 2. Files held open by their writer — read in all three share modes; rollover never blocked; deleting a still-open file can lose data

Writer: .NET `FileStream(path, Append, Write, share)`, one line per 10 ms, rollover every 100 lines by rename or by delete.

```
RESULT rename-read:            received 350 lines, unique 350, expected 350, duplicates 0
RESULT rename-readwrite:       received 350 lines, unique 350, expected 350, duplicates 0
RESULT rename-readwritedelete: received 350 lines, unique 350, expected 350, duplicates 0
RESULT delete-*: received 200 lines (generation 0, deleted 1.55 s after creation, never seen)
```

- `Read`, `ReadWrite`, `ReadWrite|Delete` writers are read live, complete, without duplicates. Vector opens read-only and shares read/write/delete, so rename and delete at rollover always succeed.
- A logger that deletes at rollover can lose a file younger than ~2 s (before Vector's first scan); renaming loggers lose nothing.
- `remove_after_secs: 3`, writer pauses 12 s with the handle open, then writes 20 more lines:
  ```
  ERROR Failed in deleting file. ... (os error 32) error_code="deletion_failed"     <- writer without FileShare.Delete
  INFO  File deleted. file=...\held-readwritedelete\main\app.log
  RESULT Read: 40 of 40   ReadWrite: 40 of 40   ReadWriteDelete: 20 of 40   <- 20 lines lost
  ```
  Without `FileShare.Delete` the delete fails and is retried every ~2 s until the writer closes; nothing is lost. With `FileShare.Delete` Vector deletes a file the writer still holds and every later line is lost.
- A reliable "still being written" probe: open for read with `FileShare.Read | FileShare.Delete`; it fails with a sharing violation while any process holds the file open for writing, and is not disturbed by Vector's own read handle.
- CRLF: every `message` ends with `\r`; strip it on the host or at the intake.
- Files whose first line is the same are taken for one file (default fingerprint = checksum of the first line); only one is read. Mitigation: `fingerprint.lines` > 1 or `ignored_header_bytes`.
- Consequence: do not use `remove_after_secs` on Windows. The agent deletes files itself: delivery confirmed, file older than the retention, and the probe says no writer holds it.

## 3. Windows Event Log source — works for one channel without admin; no loss, no duplicates across a graceful restart and a crash; still beta

```
RESULT RUNNING1 20/20   STOPPED 20/20   RUNNING2 20/20   BEFORECRASH 20/20   AFTERCRASH 10/10   (duplicates 0)
run2: Loaded existing checkpoints. channels=1 ... Resuming from checkpoint bookmark. channel=Application
```

- Writing test events needs no admin when the event source is already registered.
- Checkpoint: `<data_dir>\<source id>\windows_event_log_checkpoints.json`, a bookmark per channel. The docs warn that a crash can re-read events since the last checkpoint (default 5 s).
- Fields: `channel, computer, event_id, host, keyword_names, keywords, level, level_value, message, process_id, provider_name, qualifiers, record_id, source_type, string_inserts, thread_id, timestamp, version`. `record_id` is a natural dedup key per channel.
- Errors are per source: Security gives "access denied" to a normal user, a missing channel is skipped; when no channel can be subscribed the source fails and the others keep running.
- One source may list several channels, but a channel may be in only one source.

## 4. Configuration directory — add, modify, remove picked up in ~1 s without restart; an invalid file is refused and the last good configuration keeps running

```
add src_b.yaml           -> Vector has reloaded; app-b from seq 1
modify src_b.yaml        -> reloaded; no duplicates
add invalid src_bad.yaml -> ERROR Failed to load config files, reload aborted.
remove src_bad.yaml      -> reloaded
add sources\src_c.yaml   -> reloaded (subfolder watched)
remove src_b.yaml        -> reloaded
RESULT app-a 606/606, app-b 523/523, app-c 606/606, duplicates 0
```

- A modified source keeps its read position. While an invalid file is present no other change takes effect: the agent validates a candidate directory (`vector validate --no-environment`) and then moves the file in.
- Paths with spaces, backslashes and forward slashes all work.
- Environment interpolation is off by default in 0.63: without `--dangerously-allow-env-var-interpolation`, `${VAR}` stays literal and silently matches nothing; `%VAR%` is never expanded. The agent writes absolute paths.

## 5. Running as a service — built-in; NOT VERIFIED BY A RUN

From the v0.63.0 source and CLI help:

- `vector.exe` is its own Windows service (service dispatcher first, console fallback); stop is graceful. Options come from the service command line, so `--config-dir` and `--watch-config` apply.
- `vector service install` leaves out `--watch-config`, uses manual start, sets no account (LocalSystem) and panics on an invalid configuration. The agent registers the service itself with `CreateServiceW`, as it does for itself: auto start, restart on failure. Update: stop, replace the pinned binary, start, keep the data directory. Remove: stop, delete the service, binary, configuration and data.
- LocalSystem reads every channel and every file under ProgramData and can delete; least privilege (`NT SERVICE\<name>` in `Event Log Readers` plus ACLs) is possible later.

## 6. Data directory and restart

```
data\hsm_root\checkpoints.json                              (file source; key = fingerprint, not path)
data\winevt_application\windows_event_log_checkpoints.json  (event log bookmark per channel)
data\buffer\v2\<sink>\...                                   (sink disk buffer)
```

- Directory kept: no loss, no duplicates across stop and crash.
- Directory lost: every file is read again from the start (duplicates); events from the gap are lost (`read_existing_events: false`) or the whole channel is re-sent (`true`).
- Disk buffer, sink answering 503, Vector killed, sink then answers 200: all 200 lines delivered, no duplicates. **The file checkpoint was already at the file end although the server had accepted nothing: once lines are in the disk buffer the file counts as read.** "Fully read" is not "delivered"; deletion must look at the buffer and the sink acknowledgements.
- Windows warning with a disk buffer: `Found no matching mountpoint for buffer data directory.` (free-space check may not work; not investigated).

## What the Windows agent does differently from the Linux one

1. Ships the zip with its licence files; registers the service itself with `--watch-config`.
2. Does not use `remove_after_secs`; deletes files itself, only after the "no writer holds it open" probe.
3. Strips the trailing `\r` of CRLF lines.
4. Event Log: a channel in only one source; reports access denied / not found per source.
5. Absolute paths, no environment interpolation.
6. Validates each file before it enters the watched directory.

## Contradictions with the initiative document

- "One source per channel": a source takes a list of channels; the rule is that a channel may be in only one source.
- Values from the environment: off by default in 0.63 and fail silently.
- The MSI installs no service and adds nothing over the zip.
- The Risks candidate "switch removal off whenever delivery is not healthy" does not protect against deleting a file its writer still holds with `FileShare.Delete`; lines are lost with healthy delivery too.
- "A fingerprint identifies a file across rotation": the default fingerprint also merges distinct files that start with the same first line.
