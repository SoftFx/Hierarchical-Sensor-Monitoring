# Feature: Large Files (managed collector)

> Owner: collector | Last reviewed: 2026-11-26 | Canonical: yes
> Scope: Collector — watched folders and handed-over files sent as large file values of a File sensor, in pieces, on the
> file connection of the collector session. Decision: ADR-0022 (`docs/decisions/0022-large-file-values.md`). Wire: the
> file connection in [`../../api/wire-contract/feature.md`](../../api/wire-contract/feature.md). Epic #1882, step #1888
> (managed); the native collector is #1887 and mirrors the portable rules below. Amended on 2026-11-25 (ADR-0022 points
> 20, 21): secure and not-secure files, and ordinary file values above a quarter of the session frame routed here.

---

## Overview

An application gives its collector a **watched folder** (`WatchLargeFiles(sensorPath, folder, mask, options)`) or hands
over **one file** (`SendLargeFileAsync(sensorPath, filePath, options, token)`). The collector takes a file when it has
settled, uploads it in **pieces** (zstd level 3, one piece in memory) on the **file connection** (`hsm.files.v1`), ends
with the hash the wire asks for, and deletes the source only after the server answered `stored`. One upload at a time, on
one background thread of lowered priority, at most `MaxBytesPerSecond` (10 MB/s by default) sent. An upload that is cut
(a lost connection, Stop, a restart of either side) continues from the server's piece number.

Large files need the session transport: on HTTP, with a custom `DataSender` or on the session of another collector, a
watch is `Unavailable` and a hand-over completes `Unavailable` at once; said once through the collector's errors. No
throw for a condition of the environment. `SendFile` / `SendFileAsync` and `FileSensorOptions.MaxFileSizeBytes` are
unchanged.

Code: `LargeFiles/` (`LargeFileService` with its upload in `LargeFileService.Upload.cs`, `LargeFileWatch`,
`LargeFileStateStore`, `SourceFile`, `PieceFrame`, `FileNameMask`, `LargeFileTimings`), `Client/Session/FileConnection.cs`,
`Client/Session/SessionDataSender.LargeFiles.cs`, the public types in `Core/ILargeFileCollector.cs`,
`Options/LargeFileOptions.cs`, `PublicAPI/LargeFiles/`.

## Public API (4.2.0, additions only)

| Member | Notes |
|---|---|
| `ILargeFileCollector.WatchLargeFiles(sensorPath, folder, mask, options = null)` → `ILargeFileWatch` | Capability interface beside `IDataCollector`; `LargeFileExtensions` on `IDataCollector` |
| `ILargeFileCollector.SendLargeFileAsync(sensorPath, filePath, options = null, token = default)` → `Task<LargeFileResult>` | Never faults; the same file pending again returns the same task |
| `LargeFileOptions` | `SettleTime` 60 s (≥ 1 s), `DeleteAfterUpload` true, `MaxBytesPerSecond` 10,000,000 (bytes sent; 0 = none), `NewFileAlert` true, `Secure` true, `SensorOptions` (a `FileSensorOptions`) |
| `ILargeFileWatch` | `SensorPath`, `Folder`, `Mask`, `State`, `StateReason`, `FilesStored`, `FilesNotSent`, `Dispose()` (never throws) |
| `LargeFileWatchState` | `Active` 0, `Unavailable` 1, `Refused` 2 (the server refused the registration; until the next Start), `Disposed` 3 |
| `LargeFileOutcome` | `Stored` 0, `Refused` 1, `GivenUp` 2, `Missing` 3, `Unavailable` 4, `Cancelled` 5 |
| `LargeFileResult` | `Outcome`, `Reason`, `StoredTime`, `SourceDeleted` |
| `CollectorOptions.DataFolder` | See "The data folder" |
| `DefaultAlertsOptions.LargeFiles = 4` (`HSMSensorDataObjects`) | Sent in the registration of a large file sensor unless `NewFileAlert = false`; the server gives the sensor the default alert "new data has been received" (step 4, #1886). The collector attaches no alert of its own |

Argument mistakes throw `ArgumentException` (empty path, folder or mask; a mask with a directory separator, `[`, `]` or
`;`; a path the system cannot take; a sensor path
with a backslash or a tab; options out of range; a second live watch of the same sensor path, folder and mask). On a
disposed collector nothing is checked: a watch in state `Disposed`, a hand-over `Cancelled`.

**`FileSensorOptions` of a large file sensor** — used: `Description`, `SensorLocation`, `IsComputerSensor`,
`KeepHistory`, `SelfDestroy`, `TTLs`/`TTL`, `TtlAlerts`/`TtlAlert`, `Alerts`, `DefaultAlertsOptions` (ORed with
`LargeFiles`), `EnableForGrafana`, `IsSingletonSensor`, `IsForceUpdate`, `SensorUnit`, `Statistics`. Ignored (said once):
`MaxFileSizeBytes`, `DefaultFileName`, `Extension`, `IsPrioritySensor`, `AggregateData`, `PreviousPaths`. The path is
placed as `CreateFileSensor` places it (under the computer and module by default).

### Lifecycle

| Member | Stopped (never started) | Starting / Running | Stopping | Disposed |
|---|---|---|---|---|
| `WatchLargeFiles` | `Active`, polls after Start | `Active`, polls now | `Active`, after the next Start | `Disposed` |
| `SendLargeFileAsync` | queued, uploaded after Start | queued, uploaded now | queued, after the next Start | `Cancelled` at once |
| `ILargeFileWatch.Dispose` | removes the watch | removes it; its upload is cut (the part stays for a continue) | as Running | no-op |

Stop and Dispose do not wait for an upload: they cut it (the socket is aborted, the file handle closed) and wait for the
thread at most a second. An idle file connection is closed (1000) before the session; one that carries an upload is aborted with it (the server logs a connection ended without a close handshake), and a routed upload first discards its part. Final refusals are forgotten at Start.
What an upload tells its owner (the result of a hand-over, a watch's `FilesStored` and `FilesNotSent`) is told only once that upload is no
longer the one in progress (its file handle is closed too), so a host that stops the collector as soon as it learns a
file is stored finds nothing to cut: the file connection is closed with 1000. Before 5.0.1 the result could come a
moment earlier, and such a stop aborted the connection. The native collector has always told it after its upload is
over (conformance `large_file_contract:a_stop_on_a_stored_result_closes_the_file_connection_with_1000`).
A watched file that is stored and deleted leaves the watch at once. Before 5.3.2 the managed collector forgot it only at
the next scan, so an upload that ended within the scan interval was followed by an upload of the deleted file: it
found nothing, but it held the still-open file connection, and a stop on `FilesStored` in that moment aborted the
connection. The native collector never takes a file again in the run that stored it.

Duplicates: two calls for one sensor path with different options — the first registration stands, the second is said
once. A path also created by `CreateFileSensor` — allowed; the last registration sent sets the sensor (give both the same
options). Two watches whose masks overlap on one folder — a file is taken once, by the watch created first. An equal live
watch — `ArgumentException`; after its dispose — allowed (same state file).

## Taking a file

- **Polling**, not `FileSystemWatcher` (it loses events on overflow and on network shares): every
  `min(SettleTime / 4, 10 s)`, at least 250 ms; the top level of the folder only. Symbolic links and reparse points are
  skipped; a missing or unreadable folder is said once and the watch stays `Active`.
- **The mask** is the collectors' own matcher (`FileNameMask`), not the system's (net472 matches `*.dmp` against
  `a.dmp_old` through 8.3 names): `*` any run, `?` one character, the whole name; ASCII case folding on Windows, exact
  elsewhere; `[`, `]`, `;` and separators are refused at the call (the subset both collectors match the same way). The
  native collector implements the same rule (rule 10 of `CLAUDE.md`), pinned by a conformance case.
- **Links**: a symbolic link or another reparse point is never followed (its target may lie outside the folder, and a
  delete through it would remove that): skipped, said and counted once per path and run.
- **Held open**: a file another program holds without sharing it (on Windows the open fails as a sharing violation) is
  said and counted once after 10 tries in a row; it is still taken when it is released.
- **Settle**: a file is taken when its size and modification time, as the scans observe them, have not changed for
  `SettleTime`. Files found at start wait one settle time like any other (no trust in an old modification time).
- **Order**: handed-over files first, in order; then the settled files of the watches, oldest modification time first,
  then the name.
- **Open** (Windows): `CreateFileW` with read (and, when it will be deleted, DELETE) access, sharing read only, with
  `FILE_FLAG_OPEN_REPARSE_POINT`; a sharing violation means a writer is still there: the file waits another settle time.
  The open denies writers and deleters for the whole upload. The facts — size, modification time, identity
  (`GetFileInformationByHandleEx(FileIdInfo)`: `source` = `vol:<16 hex>/file:<32 hex>`; a zero id = no identity) — are read
  from the handle. Elsewhere: a plain read open, the facts by path (neither framework reads the modification time from an
  open handle), no identity; the settle time alone decides.

## The upload

On the uploader's thread (`ThreadPriority.BelowNormal`, which the thread sets itself as it starts, as the native one does:
made below normal, a thread whose `Start` waits for it to run could hold the file queue for seconds on a saturated CPU, #2023;
no effect on Linux), reading, SHA-256, CRC-32 and zstd level 3
(`ZstdSharp`, as table blocks). Every status as the wire contract says:

| Request | Answer | What the collector does |
|---|---|---|
| (local) | size over the hello's `maxFileBytes` | final refusal, no begin |
| registration (`commands`, its own request, before the first begin of each session) | per-path error / 4xx | the watch `Refused`, hand-overs `Refused`, until the next Start |
| `begin` | `200 next/pieces/pieceBytes` | pieces from `next` (`next == pieces`: `end`); a `pieceBytes` larger than the hello allows: begin again with the hello's |
| | `200 stored` | stored (a lost answer); the source is deleted per the rules below |
| | `202 checking` + `retryAfter` | wait, `begin` again (every `retryAfter` is capped at 5 minutes; an answer that asks for a wait without one waits 30 s) |
| | `503` / `409 busy` + `retryAfter` | the file waits `retryAfter`; another file may go meanwhile |
| | `413`, `422`, `400`, other 4xx | final refusal |
| piece | `200 {next}` | the digest is kept at its piece number; go on from `next` (a repeat may jump ahead) |
| | `409 out of order {next}` | go on from `next` |
| | `409 checksum mismatch` | the same piece again; 3 in a row: a new connection and `begin`; 10 in all: given up |
| | `503` + `retryAfter` | wait, the same piece again |
| | `404` | `begin` again |
| | `400 … discarded` | begin again from 0; the third discard: given up |
| `end` (SHA-256 of the piece digests) | `202 checking` + `retryAfter` | wait, `end` again |
| | `200 stored` | stored |
| | any `409` (`pieces are missing`, …) | `begin` again, never a piece straight away (after a `202` the server released the upload, so the connection may hold none) |
| | `400 … discarded` | as at a piece |
| | `422` / other 4xx | final refusal |
| | `404` / `503` + `retryAfter` | `begin` again (then `end`) |
| `discard` | `200` / `404` | done; `409 checking`, `503`: wait and again; `400 unknown op` (an older server): said once, the part expires on the server |
| any | no answer in `RequestTimeout` after the frame was written, a cut, a close | a new connection after the session's backoff, `begin` again (continues from the server's `next`) |

Closes of the server: `1000` (replaced, its session ended) and `1001` → a new connection; `1008` (the key can no longer
send) → a final refusal until the next Start: the file in hand refused and counted, said once, nothing more uploaded
(watches wait, hand-overs stay queued); `1013` → a lost connection; `1002`, `1007`, `1009` (a frame of ours was wrong) count against the file:
the third gives it up. A refused upgrade: `404`/`400` (no large files on the server) is said once and asked again with
every new session and every 30 minutes; `409` waits for the next session; others, the session's backoff.

- **Speed limit**: each piece frame's bytes on the wire (88 + compressed length): read, compress, wait for that frame,
  send; the burst is one frame. Rebuilding digests by reading pieces again is not counted. A dump that compresses well is
  read from disk faster than the limit: only the lowered priority protects the disk. A piece frame whose write takes three heartbeats (90 s by default, the
  server's frame deadline) is said once with the link's rate.
- **Changed file**: size, modification time or identity different before `end` (or a short read) → `discard` on the
  connection that holds the upload (a `404` to it: `begin` with the original facts, then `discard`), the file taken again
  when it has settled (a new upload from 0). The in-progress record goes only when the server confirmed the discard (or
  a `begin` with the original facts answered `stored`); otherwise it stays, and a file that changed while the collector was
  down is begun under its original facts and discarded first. Once a run, the first upload of a watched or handed-over file
  sweeps the records whose file is gone or changed the same way (a routed value does not). `400 unknown op` (an older server): said once, the part expires. Not counted as a loss.
- **Stored**: the delivered entry is written to the state first (and dropped again once the source is deleted: it only
  covers the moment between the two); then, with `DeleteAfterUpload`, the facts are compared
  again and the file is deleted through the open handle on Windows (`SetFileInformationByHandle(FileDispositionInfo)`:
  exactly the file that was sent). A file that changed after it was sent is not deleted (logged). **Without an identity**
  a `stored` answered at `begin` deletes the source only when this collector has its own record of having sent it
  (an in-progress or delivered entry); otherwise the file is kept and said. Off Windows the compare and the delete
  are by path (the managed collector has no file identity there): a system without file identity cannot tell a file
  from another put under the same name in the moment between them. **The state's word alone
  deletes nothing**: a file found through a delivered entry in delete mode (a crash between the state and the delete) is
  deleted only after a `begin` with its facts answered `stored` in this run; anything else uploads it. A hand-over the
  caller cancelled while it was stored is not deleted.
- **`StoredTime`** is the `time` of the `end` answer; null when `begin` answered `stored` (the wire has no time there).
- **Given up**: 3 discards, 10 checksum mismatches, 3 protocol closes of one file — persisted in the state, said again at
  every Start (the file still sits unsent), offered again only when it changes.

## Routed sends (ADR-0022 point 20)

On a session, a file value of `SendFile`, `SendFileAsync` or a string content whose bytes are more than the session
hello's `maxFrameBytes / 4` (1 MiB by default; no setting) is taken by the uploader instead of a `list` frame
(`SessionDataSender.SendFileAsync` → `LargeFileService.Route`), when the file connection is available. The send returns
as soon as it is taken, as a queued value does.

- From memory: no folder, no state file, no record, nothing deleted, nothing kept across a restart. `"secure": false`;
  `"source": "send:<guid N>"` (two sends of one name and size are two files); `"modified"` = the value's time; the
  value's `status` (its number) and `comment` in `begin`, left out when Ok / empty; the name is `Name.Extension`. No
  registration of its own and no flag 4: it waits until its sensor's ordinary registration was acknowledged on the session
  (at most 60 s, then it goes the ordinary way, as before large files; a registration answered with an error for its path
  sends it the ordinary way at once). `MaxFileSizeBytes` applies as to every ordinary send. Values waiting are bounded to 64 MiB in
  memory (one value is always taken): past it a value goes the ordinary way, said once. The comment in `begin` is cut to
  4,096 characters with an ellipsis, so `begin` stays a small text frame.
  Each value is held once (its own bytes, not a copy). After a `1008` nothing is routed before the next Start: values
  take the ordinary path.
- Order: routed sends go before the files of the large-file API, in the order sent; one waiting preempts a large file in
  progress after its piece in flight, and that file then begins again and continues from the server's piece. The speed
  limit (the default 10 MB/s) applies to both.
- `stored` completes it. An answer with `retryAfter` is tried again while the process lives. A final refusal, a give-up
  and a registration refused are a **dropped file value**: said with the path, name and size, and counted in
  `Queue overflow` under the **file queue** (not `Large files`).
- Stop and Dispose, once the upload in progress was cut and is over (at most 1 s; the uploader's thread itself stays
  while it has watches, files or routed values, waiting for the next Start, so a stop does not wait for it): a routed value no `begin` was answered for (waiting for its
  registration, behind another upload, or against a server whose 404/400 had not come yet) goes back to the file queue
  (`DataProcessor.RequeueFile`, taken whatever the collector's state), whose stop drain sends it the ordinary way: a
  `list` frame when it fits, else dropped and counted as before. DataProcessor's stop drains the file queue only after
  the uploader's stop has given them back, and the uploader's stop gives them back only once the file queue's loop is
  over (stopped, or past its stop bound, in which case the file queue is not drained) (#2013): given back while that
  loop still ran, a value could be taken and sent by it, its send cut by the queue's stop after the server had stored
  the frame, and sent again by the drain. So the drain is the only sender of a given-back value: it sends it at most once.
  When it does not send it, the value is not lost unsaid. Either the file queue is drained and the drain does not reach it (an
  earlier value send of the drain failed, or the drain's budget was spent): it is discarded with the file queue's other
  values, one Info line, `File queue discarded N item(s) during collector shutdown.` Or the file queue's loop did not stop
  within its bound and the queue is not drained: a Stop leaves the value in the queue for the next Start, a Dispose drops
  it with the file queue's rest (`N file value(s) were dropped: the collector was disposed before they were sent.`, an
  Error, counted under the file queue). The drain's budget starts only once the values are given back (#2128), as the
  native drain window opens after `ReleaseRoutedLargeFiles`: the wait for the upload in progress is not the drain's. A routed value whose
  upload had begun is dropped and counted as soon as the upload in progress is over, before that wait. The
  native collector gives them back once its worker is joined (`LargeFiles::StopUploader` before the worker's stop,
  `LargeFiles::ReleaseRouted` after it). Conformance: `large_file_contract`,
  `a_routed_value_given_back_at_a_stop_is_sent_by_the_drain_only`. A value given back to a file queue that is not drained (a Dispose after a
  failed Start) is dropped at Dispose: one line with the count, counted under the file queue. One whose upload had begun is a dropped file value, as above: a routed upload cut by Stop
  discards its part while the connection is there, otherwise the part expires; one whose `stored` answer was on its way
  is still counted as dropped (Stop over-reports rather than under-reports). The same in the native collector.
- No file connection (the upgrade refused with `404`/`400`): the route is missing until the next session; what waits is
  given back to the file queue (`DataProcessor.RequeueFile`) and goes the ordinary way: a `list` frame when it fits, else
  dropped, said and counted as before. A value given back (the route missing, a registration answered with an error, no
  acknowledgement within 60 s) is marked and never takes the route again: the file queue sends it the ordinary way exactly
  once. A value whose upload had begun is not given back (it may be stored already): it
  waits for the next session, whose `begin` says `stored` or where to go on from.
- A collector that only routes values never makes its data folder: the folder is made on the first use of a state.

## Secure

`LargeFileOptions.Secure` (true by default) is sent in every `begin` as `"secure"` and kept in the in-progress record
(another mark is another upload). A secure file is kept on the server as a zip under the product's dump password; one that
is not is the same zip without a password. Routed sends are never secure.

## The data folder

`CollectorOptions.DataFolder` (null: `%LOCALAPPDATA%` / `~/.local/share`, `HSMDataCollector`; the temporary folder, said
once, when the user has none) / **identity** / `large-files`. The identity is the first 16 hex digits of the SHA-256 of
`server|port|access key|computer|module|executable path`: two applications, or two products, never share a state.

The folder is made and written (a probe file) at the first watch or hand-over after each Start, so a folder fixed between a Stop and a Start is noticed; a probe that was written but cannot be deleted leaves the folder usable (said once): a folder this account cannot write
is told apart from a lock another process holds. Unwritable: watches are `Unavailable` and hand-overs complete
`Unavailable`, with a reason that names the folder, said once. Only watched and handed-over files use the folder: routed
sends keep no state file and no record, so they go on the file connection whether the folder can be written or not (as in
the native collector). A routed-only collector never makes or probes the folder.

| File | Holds | Lock |
|---|---|---|
| `watch-<key>.json` (key: folder, mask, sensor) | delivered files (path, name, size, modified, source, stored time) and failing files (discards, mismatches, protocol closes, given up) | its `.lock`, held for the life of the watch; held by another process: the watch says so once and waits, retrying at every scan |
| `sent-<key>.json` (key: sensor path) | the same, for handed-over files | for one upload; another process holding it 5 s: the file is put back |
| `upload-<key>.json` + `.digests` (key: sensor path, file path) | the upload in progress (id, original facts, piece size, pieces) and its piece digests, 32 bytes per piece by number | — |

The schema of the state files and the names of the lock and temporary files are this collector's own: the native collector keeps its state in a layout of its own, and the two need not read each other's data folder. Lock files are deleted when let go on Windows and kept elsewhere (an advisory lock and a delete on close would race). Written whole to a temporary file of its own name (`.tmp-<guid>`), flushed, then renamed over the old one: a kill leaves the old or the new state. A missing state
is empty; a corrupt one is put aside as `.corrupt-<time>`, said once, and the collector starts it empty (a kept file may
be offered again; the server answers `stored` for one it still has). Entries of files no longer in the folder are dropped.
A digest list of another upload, size, time, identity or piece size is dropped; missing digests are filled by reading
those pieces again before `end`.

## Diagnostics

Every file not sent — refused, given up, missing (a hand-over), unreadable, a link, held open for 10 tries, handed over
and still queued at Dispose ("N handed-over large files were not sent") — is said once through the collector's errors
(the log and the `Collector errors` sensor) and counted in `Queue overflow` under the queue `Large files` (while that
sensor takes values) and in the watch's `FilesNotSent`. A file that changed is logged, not counted. Uploads log at Info:
the connection up and down, a cut, a store.

## Invariants

- One uploader thread at most; it exists only while a watch or a hand-over exists (it ends after 30 s idle). A
  generation number fences a thread left behind (a read blocked on a hung share): no state write and no delete after
  Stop or Dispose.
- One piece in memory (about 8 MiB at the default frame, allocated for an upload and dropped after it).
- The file connection is open only while there is a file to send.
- The source is deleted only after `stored`, and only the file that was sent.
- Nothing throws into the host from the uploader; its exceptions are reported and the file is tried again.

## Tests

`HSMDataCollector.Tests/LargeFiles/` (in memory: `FakeFileStore` with the server's semantics, a fake channel, a virtual
clock) and `Transport/LargeFileSessionTests.cs` (a real collector over a real WebSocket against the scripted server's file
side), linked into `HSMDataCollector.IntegrationTests`, so they run on net472 (net48 host) and net8.0:
the settle rule on a growing file, files at start oldest first, the mask, a cut at every point, the state after a kill, a
corrupt state, refusals of each kind, retries, checking, mismatches and their bounds, a changed file, the deny-write open
on Windows, the speed limit, Stop and Dispose in the middle, thread safety of the public calls, exception isolation,
the HTTP transport, a disposed collector.

Conformance: [`tests/conformance/collector/large_file_contract.hsmtest`](../../../../tests/conformance/collector/large_file_contract.hsmtest)
(the piece protocol, refusals, a continue, a changed file, the mask, settle, order). Both drivers run it (managed 4.2.0;
native 0.16.0, in builds with `HSM_COLLECTOR_HTTP` and `HSM_COLLECTOR_TABLES`; [`native-collector.md`](./native-collector.md)).
