# Product logs, step 0 (#2035): the Linux host side — findings

> Findings of the step-0 prototype, kept as evidence for ADR-0026. The prototype itself (compose files, configurations, scripts and the raw outputs named below as `results/*.txt`, `scripts/`, `configs/`, `tool/`) is not in the repository; it is on the branch `prototype/2035-host-linux`, folder `prototypes/product-logs/host-linux/`.


Throw-away prototype for #2035 (epic #2034), not for merge. Every verdict comes from a real run in this folder unless it says "documentation only"; raw output of every run is in `results/*.txt`.

## Versions and set-up

- **Vector** 0.63.0, `timberio/vector:0.63.0-debian` (`vector 0.63.0 (x86_64-unknown-linux-gnu 62db166 2026-11-30)`), latest stable on 2026-12-04.
- **Docker** Engine 29.8.1 under Docker Desktop; the "host" is the Docker Desktop Linux VM. Host folders are named volumes (inotify does not fire on Windows bind mounts).
- **Compose project `pl-host-linux`**: `vector` (read-only base config `vector/base/00-global.yaml`, the `conf.d` volume the agent writes, `/var/log/hsm`, `/srv/extlogs`, the data directory, `docker.sock` read-only); `stub` (`stub/stub.py`, modes `ok`, `500`, `400`, `hang`; "unreachable" = stub stopped); `tools` (stands in for the agent).
- **Vector command line:** `--config-dir /etc/vector/base --config-dir /etc/vector/conf.d --watch-config`, `VECTOR_INTERNAL_LOG_RATE_LIMIT=1`.
- **Period in the tests:** 5 s instead of 2 months.
- **Helpers:** `scripts/write_lines.py` (lines + ledger), `scripts/agent_check.py` (checkpoint per file, the agent's decision, stub vs ledger), `scripts/fingerprint.py` (Vector's file fingerprint).

## Q1. Configuration directory with watching — yes; an invalid file is refused at reload but stops Vector from starting

`results/q1_config_dir.txt`

- `-w, --watch-config` (inotify on Linux), `-C, --config-dir` (repeatable). Only `.toml`, `.json`, `.yaml`, `.yml` are read.
- Added file: reload 0.54–0.60 s after the write; the line was delivered. A sink with `inputs: ["file_*"]` picks up sources added later.
- Modified file: the source restarts and logs `Loaded checkpoint data` (positions kept per source id).
- Removed file: its source stops; its checkpoint directory stays on disk.
- Invalid files (YAML error, unknown option, input naming no component): `Failed to load config files, reload aborted.`; the previous topology keeps running; visible in the log and in `vector_component_errors_total{error_code="config_load"}`; not visible in `/health`.
- **Cold start with an invalid file present: `Exited (78)`** — the host ships nothing.
- Guard: `vector validate --no-environment --config-dir <base> --config-dir <staging>` gives 78 on the bad set, 0 on the good one.
- The API is gRPC in 0.63; for the agent, `internal_metrics` behind `prometheus_exporter` is the simpler status source.
- Consequence: the agent writes a file to a staging copy, validates base + staging, renames it into `conf.d`, then checks that `vector_reloaded_total` grew and `config_load` errors did not.

## Q2. Symbolic links — partly for config files, yes for logs

`results/q2_symlinks.txt`

- A config file that is a link is loaded; editing the link's target does not trigger a reload; re-creating the link does.
- An application folder, a log folder and a log file that are links are all read in full; `file` carries the link path, so `application` and `log` come out right.
- Deletion: unlinking a linked file removes the link; deleting under a linked folder deletes the real files.

## Q3. Environment variables — interpolation off by default in 0.63; use the secrets file backend

`results/q3_env.txt`

- Without `--dangerously-allow-env-var-interpolation`, `${HSM_URL}` stays text and the load fails (`HTTP/HTTPS template "${HSM_URL}/env" has no static authority`).
- With the flag, `${VAR}` and `${VAR:-default}` work; an unset variable without default aborts the load; a reload cannot see a changed environment.
- VRL `get_env_var` works without the flag.
- Secret backend `file` (`SECRET[agentfile.hsm_key]`): used; a changed secrets file takes effect at the next reload that rebuilds the sink; a missing key aborts the reload.
- Consequence: the agent writes the server address into the generated file; the access key goes into a secrets JSON file (0600) referenced as `SECRET[...]`; on rotation it rewrites the secrets file and triggers a reload.

## Q4. Short-lived containers — complete while Vector runs; lost while it is down

`results/q4_containers.txt`

```
plhl-n10-rm        received      11  distinct      10  missing ranges []  duplicated [('plhl-n10-rm line 9', 2)]
plhl-n1000-rm      received    1001  distinct    1000  missing ranges []  duplicated [('plhl-n1000-rm line 999', 2)]
plhl-n100000-rm    received  100001  distinct 100000  missing ranges []  duplicated [('plhl-n100000-rm line 99999', 2)]
```

- Containers living ~1 s, with and without `--rm`: every line captured; **the last line of every container arrives twice** with the same timestamp.
- Containers that ran while Vector was stopped are never read (`Capturing logs from now on`).
- A Vector restart lost ~1 s of a running container's output (21 lines).
- Fields: `container_created_at`, `container_id`, `container_name`, `host`, `image`, `label` (compose project/service only as labels), `message`, `source_type`, `stream`, `timestamp`.
- The containers sink's disk buffer survives a restart.
- Not tested: reading Docker's json-file logs with the `file` source and acknowledgements, which would close the gap.

## Q5. "Never delete what was not delivered" — (a) cannot hold it; (b) can

Sinks under test (`vector/samples/`): `sink_files_memory` (acks, memory, default retry), `sink_files_safe` (acks, memory, `retry_strategy: {type: all}`), `sink_files_disk` (acks, disk), `sink_files_noack`. Sources with or without `remove_after_secs: 5`. Each case: healthy 20 lines; failure on, 30 more to f1 and 25 to a new f2, 15 s wait; Vector restart during the failure; failure off; 5 more lines per file (`scripts/q5_case.sh`).

### What the checkpoint means

- `<data_dir>/<source id>/checkpoints.json`: `{"fingerprint":{"first_lines_checksum":...},"position":142,...}` — no path; the checksum is CRC-64/ECMA-182 of the first line, newline included (`fingerprint.py` reproduces it 3/3).
- **Acks + memory buffer:** the position moves only after a 2xx. After 15 s of 500: `f1.log size 530 ckpt 210 keep`, no checkpoint for f2; after a restart `Resuming ... file_position=210`; after recovery 50/50 and 25/25, no duplicates. Same with the server unreachable and hanging.
- **Acks + disk buffer:** the position moves on write to the buffer (`f1.log 530 530 DELETE` with 30 lines undelivered). Not a delivery signal.
- **No acks:** moves on read; 55 lines lost on restart.
- **4xx with the default retry:** `Not retriable; dropping the request` / `Events dropped intentional=false count=50`; once new lines of the file are delivered the checkpoint jumps past the dropped part (`f1.log 580 580 DELETE (missing 30)`, `f2.log 375 375 DELETE (missing 25)`).
- **`retry_strategy: {type: all}`, same 400 case:** nothing dropped; 50/50, 25/25, then 55/55, 30/30.
- A memory buffer's `vector_buffer_size_events` shows 0 while 55 events are in flight: not a "pending" signal.

### Mechanism (a): `remove_after_secs`, switched by the agent

- Removal ignores acknowledgements: with 500 / unreachable / hang, f1 and f2 were removed with 30 and 25 lines undelivered; after the restart they were lost for good (20/50, 0/25). With `hang`, f1 also got 110 copies of its 50 lines.
- With a disk buffer the lines came back from the buffer, which was then the only copy.
- Toggling: removal switched off 1 s after the failure kept f2; **the race** (failure starts, the agent has not reloaded, Vector restarts) lost 10 of 10 lines.
- A writer holding its file open and quiet longer than the period: `File deleted`, the next 3 lines lost.
- A new file whose first line equals an already-read file's: never read, then removed.

### Mechanism (b): the agent deletes, Vector never removes (`sink_files_safe`)

- Outages longer than the period (500, unreachable, 400), across a restart: no file reached DELETE while any of its lines was missing; `ckpt == size` only after every line was in the stub.
- Last lines pending: `f1 size 530 ckpt 210 -> keep` throughout.
- Rotation by rename while the server was down: both files fully delivered (20/20) before `ckpt == size`.
- Same first line: the rule keeps both files (`checkpoint 140 > size 74`; `another file on disk has the same fingerprint`); Vector itself never reads the new file's lines.
- Writer holding the file open, quiet: without the open-file check the rule says DELETE; with the `/proc/*/fd` check, `keep (open by a process)`.

### Recommendation: (b)

Vector for files: no `remove_after_secs`; the files sink with `acknowledgements.enabled: true`, a **memory** buffer, `retry_strategy: {type: all}`; the file is the durable buffer. Container output on a separate sink with a disk buffer.

The agent deletes a file under the root only if all hold:
1. Vector's checkpoint for the file's fingerprint exists in exactly one source and its position **equals** the file size.
2. No other file on the host has the same fingerprint.
3. The file was last modified longer ago than the period the server sent.
4. No process holds the file open (`/proc/*/fd`, agent as root).
5. The files sink is the configuration above, written by the agent.

Just before unlinking, stat again: size and modification time unchanged.

Costs: the agent depends on Vector's internal checkpoint format and fingerprint (pin the version, test `fingerprint.py` against real checkpoints); a repeated first line is not read (convention: unique first line, or `fingerprint.lines` / `ignored_header_bytes` with the agent hashing the same bytes); a never-delivered file stays (the lag alert surfaces it); with `retry_strategy: all` one batch the server never accepts blocks the host's files pipeline, so the intake must never answer 4xx for content; a revoked key's 401 is retried forever (files kept, lag alert).

## Q6. Fields for the stream — yes

`results/q6_fields.txt`

```
m, err = parse_regex(to_string(.file) ?? "", r'^/var/log/hsm/(?P<application>[^/]+)/(?P<log>[^/]+)/')
if err == null { .application = m.application; .log = m.log }
```

- The file source adds `file`, `host`, `message`, `source_type`, `timestamp` (no offset unless `offset_key`).
- Paths outside `*/*/*.log` under the root are silently not read.
- Host name in a container: `VECTOR_HOSTNAME=real-host-01` works; `--uts host` gives the VM's name; otherwise the container hostname (Docker's default container-id case not verified).

## Q7. Running Vector — as a container verified, as a host process not verified

`results/q7_datadir.txt`

- As a container: `/var/log/hsm` at the same path, `docker.sock` read-only, a persistent data directory the agent can read, the configuration directory as a volume.
- Data directory: `buffer/v2` (disk buffers) and `<source id>/checkpoints.json`.
- Wiped, files: re-read from the start (written 20, received 40, distinct 20) — duplicates, no loss; the deletion rule stays safe.
- Kept, containers: the disk buffer (51 events) survives a restart and delivers. Wiped, containers: the 50 buffered lines never arrive.
- A host process is likely simpler (real paths, host name, `/proc` scan, journald); not compared in a run.

## Contradictions with `docs/initiatives/product-logs.md`

- "A disk buffer on the host": with a disk buffer the checkpoint no longer means delivered; files need a memory buffer with acknowledgements, only container output a disk buffer. With the default retry a 4xx silently drops lines: `retry_strategy: all`, and the intake never answers 4xx for content.
- The first deletion candidate in Risks cannot hold the guarantee (removal ignores acks; the race; open files; repeated first lines). There is no reliable "everything delivered" metric; the per-file checkpoint is the signal, under the configuration above.
- Container output: everything printed while Vector is stopped or restarting is never read; the last line of every container repeats.
- `--watch-config`: an invalid file stops Vector from starting; `${VAR}` needs a "dangerously" flag; the key goes through `SECRET[...]`.
- New risks: repeated first lines; dependence on Vector's internal checkpoint format; paths outside the convention silently not read.
