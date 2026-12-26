# Product logs: the operator's troubleshooting reference

> Owner: server | Last reviewed: 2026-12-07 | Canonical: yes
> Scope: the technical detail an administrator's question about product logs needs and the user guide (`wiki-git/Product-Logs.md`, for people) leaves out: where each operator detail is documented, the `--explain` verdicts and `KEEP` reasons, the source states, the log lines the hosts write, the containers that are not read (#2208), and measuring log sizes in the store. Behaviour and invariants stay in the feature docs this file points to; nothing here is a second copy of them.

---

## Where each operator detail lives

| Detail | Canonical place |
|---|---|
| Store modes (`Off`, `Bundled`, `Existing`), the `Existing` settings in full, write and read logins, name field, stream fields per tenant, retention | `aicontext/features/server/log-store/feature.md` |
| The bundled store's `.env` knobs, Caddy routes, login files | `aicontext/architecture/docker.md` ("Product logs") |
| API paths and payloads, MCP tools, revisions and 409s | `feature.md` ("API / Public Contracts"); the page's own reads and the Hosts tab in `aicontext/features/server/log-administration/feature.md` |
| Fields every line carries (`product`, `product_type`, `host`, `module`, `kind`; `application` and `log` before #2118), reserved fields, rule kinds, regex limits, source checks (Windows paths, masks, containers, journal units) | `feature.md` ("Invariants") |
| Source ids kept by a write without ids; read positions of a removed or switched-off source (`knownSources`) | `feature.md` (Invariants, "The host configuration"); the agent side in `aicontext/features/integrations/linux-probe/feature.md` ("Read positions of a source that is gone") |
| A folder source's `deleteUploaded` | Sent to the host as `deleteOutsideRoot` (`HostConfigurationComposer`); its meaning in the Linux agent's `deletion` module |
| The local policy file: every key, defaults, file ownership, what the drop-ins bind | Linux: `linux-probe/feature.md` ("The local policy"); Windows: `aicontext/features/agent/feature.md` ("`%ProgramData%\HSM\logs-policy.json`") |
| Accounts and ACLs: `hsm-vector`, `hsm-vector-validate`, Vector's view of the host; `NT SERVICE\HsmVector` and the zone DACLs | `linux-probe/feature.md` (`hsm-vector.service`, third review); `agent/feature.md` ("Vector's account and the folders' security") |
| Limits: 4 MiB per line, at most 100 `Sources/<id>` sensors per host (Linux 0.18.18: the own product's first; the ones left out are named in the comment of `Configuration`), a host configuration fetch of at most 4 MiB, 256 KiB of rule transforms, 1 024 known sources, regex budget | `feature.md`; `linux-probe/feature.md` ("Fetch and handover", "Memory budget") |
| Delivery-bound retention and the hidden-name rule, with its remedy | ADR-0026 point 12; `linux-probe/feature.md` (`deletion`); glossary |
| `status.json` keys | `linux-probe/feature.md` (`status`) |
| Host sensors `Product logs/*` (types, alerts, TTL) | `linux-probe/feature.md` ("Probe side"); `agent/feature.md` ("Sensors"); golden `tests/contracts/product-logs/sensors.json` |
| Stream sensors `.logs/<module>/<kind>/*` | `aicontext/features/server/log-sensors/feature.md` |
| Store sensors `Log store/<class>/*` | `log-store/feature.md` |
| `.probe/Docker/Containers without log size limit` | `linux-probe/feature.md`; `aicontext/architecture/docker.md` |
| HSM's own log retention `Logs:RetentionDays` | `aicontext/architecture/logging.md`; `feature.md` ("HSM's own server log") |
| Disk per GiB of raw lines (40–90 MB) | ADR-0026 ("Disk") |

---

## `hsm-linux-probe-logs --explain` (Linux)

Read-only (`linux-probe/feature.md`, `explain`). It prints the policy, the configuration version, each file source, and one line per file:

```
file <source> <path>: size <bytes>, unchanged for <N> s, links 1, checksum <c>, read position <source> at <p>: <verdict>
```

The verdict is `DELETE` (delivered and quiet), `DELETE UNDELIVERED: … why` (past its retention), or `KEEP <reason>: <hint>` (`Kept` in `rule.rs`, printed as Debug). For an undelivered reason the hint says when the file goes ("deleted once unchanged for longer than its retention of R s, in about N s"), or "deleteUndelivered is false: kept for good".

The common `KEEP` reasons:

| Reason | Meaning | What to do |
|---|---|---|
| `ChangedRecently` | Delivered, but changed within the quiet period. The hint says "goes in about N s". | Wait. |
| `OpenForWriting` | A process holds it open for writing. | Normal for the current log file. It goes after the writer closes it. |
| `NotFullyRead { position, size }` | The store has not acknowledged all of it. | Check the store and `Errors`. It goes after its retention. |
| `NoReadPosition` | Vector has no read position for it: nothing is acknowledged. | As above. |
| `ReadInSeveralSources` | Its first line has read positions in more than one source: two sources read it, or (before Linux agent 0.18.3) the read positions of a source whose id changed were left behind (#2102). | Let one source read it. Since 0.18.3 the agent removes the read positions of a source deleted from the configuration at the next apply (or helper start); a source only switched off keeps them. Otherwise it goes after its retention. |
| `RepeatedFirstLine` | Another file starts with the same line; Vector reads only one of them. | Start files with a unique line. |
| `LineTooLong` | A line of 4 MiB or more, which Vector discards. | It goes after its retention. |
| `HiddenNameReadByOtherSource { source }` | Another source would read every free hidden name `.<name>.hsm-deleting[-n]` but not the file itself. | On that other source, add to its exclude a mask ending in `*.hsm-deleting*` for the file's folder, written relative to that source's own folder: for a source of `/var/log/hsm/myapp` and a file in `/var/log/hsm/myapp/main`, `main/*.hsm-deleting*`; for the conventional root, `myapp/main/*.hsm-deleting*`. `*.hsm-deleting*` alone fits only a file in the source's own folder. Write it without a leading dot (HSM refuses a part that starts with `.` and has a wildcard; `*` matches the dot anyway). Or narrow its include (end it in `*.log`, not `*`), which also stops reading what the narrowed include drops. |
| `OutsideRoot` | Not below a `deletionRoots` entry, or outside the conventional root without `deleteUploaded`. | Fix the policy or the source. |
| `HardLinked` | The file has more than one name. | Never deleted. |
| `SurveyIncomplete` | The survey could not see every file; a `survey doubt:` line says what. | Nothing is deleted in such a pass. Fix the doubt. |

The other reasons (`NoPolicy`, `DeletionBlocked`, `LineLimitMismatch`, `NoFingerprint`, `Compressed`, `ChangedDuringDelete`, the Windows-only `ReadOnly`, `DeletionUnsupported`, `FinalPathOutsideRoot`, and `Error`) are documented on the enum in `src/probe-linux/hsm-linux-probe-logs/src/rule.rs`.

`--explain` sees the host's mount view. To see what the helper's unit sees:

```bash
sudo nsenter -t "$(systemctl show -p MainPID --value hsm-linux-probe-logs)" -m hsm-linux-probe-logs --explain
```

The Windows agent has no `--explain`: its log and its sensors only.

## Source states

The sensor `Product logs/Sources/<source>` (both agents; `SourceState` in `status.rs`, the sensor table in `sensors.rs`) shows one of:

| State | Meaning |
|---|---|
| `ok` | Applied; its files are read and deleted by the rule. |
| `repeated first line` | Some of its files start with the same line; Vector reads only one of them. |
| `deletion off` | The agent cannot tell its delivered files (or cannot delete at all). Its files go only after their retention, or never. The comment says why (for the hidden-name case, which source and the remedy above). |
| `line too long` | A file has a line over the limit, which Vector discarded. The file goes after its retention. |
| `undelivered deleted` | The last deletion pass deleted an undelivered file. Until the next pass. |
| `read twice` | Linux, since 0.18.18: the source reads containers another source (of this or of another product on the host) reads too, so their lines are stored twice. The comment names the container and the other source or product. Usual remedy: look for a source in another state than `ok` in either product (a product shares containers only while all of its configuration is in effect), else name the container in one of them only. |
| `not applied` | The server's configuration for it was refused; the last good one runs. A double read is named first (`read twice: …`, then the reason on the next line), also for `error`. |
| `error` | The agent could not look at its files. |

## What the hosts write to their logs

- An undelivered file deleted: Linux, one journal line of `hsm-linux-probe-logs` per file, `deleted undelivered <path> of source '<source>' (<size> bytes, unchanged for <N> s, retention <R> s): <why>`; Windows, the agent's log at Error, `product logs: deleted undelivered …`. The same text is the comment of `Product logs/Undelivered files deleted`.
- Read positions removed: `removed the read positions src-<id>: its source is no longer configured`.
- The helper's journal: `journalctl -u hsm-linux-probe-logs`.

## A container is not read (#2208, the Linux agent 0.19.0)

The agent reads Docker's own files, `/var/lib/docker/containers/<id>/<id>-json.log`; Vector has no access to the Docker socket. A source whose containers cannot be read is `error` on the page and the detail says which and why:

| Detail | What to do |
|---|---|
| `its logging driver is 'journald'` (`local`, `none`, …) | Run the container with `json-file` (Docker's default), or have the module write files |
| `Docker keeps its containers in <folder> (data-root in /etc/docker/daemon.json)`, `… for userns-remap` | Not supported: only `/var/lib/docker/containers` is read |
| `/var/lib/docker/containers does not exist` | Docker is not installed, or was started with `--data-root` |
| `Vector does not see /var/lib/docker/containers` | `journalctl -u hsm-vector-view`; `sudo systemctl restart hsm-vector` makes the view again |
| `this version of Docker keeps the container's folder for root alone` | Update Docker (20.10 or newer) |
| `json.log.2.gz: it is not unpacked, as it is larger than the limit of 1073741824 bytes` | A lower `max-size` on the container, or `compress=false` |
| `json.log.2.gz: it waits for room: …` | Free space on the disk of `/var/lib/hsm-vector`, or let Vector catch up (the store is down?) |
| `json.log.2.gz: it is damaged or cut short: …` | That file is lost; the others are read |

Nothing is said when no container has the name: check it with `docker ps -a --format '{{.Names}}'`.

**Short-lived containers.** A container created *and removed* (`docker run --rm`) within about 2 seconds is not read (4 when another container changed just before). A service that crashes at start and is restarted by its restart policy keeps its container, so all its lines are read.

**Since when.** A source reads a container from the time its name came into the product, not what Docker kept from before. `sudo cat /var/lib/hsm-vector/container-sources.json` shows the times (Unix, ms).

**The upgrade to 0.19.0** goes on where the old agent's Vector was stopped. The last two seconds before it may be stored twice, once.

**What Vector may read there.** `findmnt -o TARGET,OPTIONS | grep docker/containers` shows `idmapped`: Vector opens the logs and not the containers' configuration with their environment. Without it (Linux before 5.14, or a file system without idmapped mounts) the folder is bound as it is, read-only, and `journalctl -u hsm-vector-view` says so.

**One message repeated without end (#2101)** could only happen before 0.19.0, when Vector asked Docker for a log with NUL bytes in it.

## Measuring log sizes in the store

The user guide gives the per-module and per-product queries for the last day. More LogsQL, run in vmui (bundled: `https://<HSM address>/logs/<class>/select/vmui/`, behind HSM's sign-in). Lines stored before #2118 carry `application` and `log` instead of `module` and `kind` until their retention ends; group by those to count them:

Per hour, per module and kind, last week:

```
_time:7d {product="MyProduct"} | stats by (_time:1h, module, kind) count() lines, sum_len(_msg) bytes
```

Per host:

```
_time:1d {product="MyProduct"} | stats by (host) count() lines, sum_len(_msg) bytes
```

One message repeated many times (a loop such as #2101):

```
_time:1h {product="MyProduct"} | stats by (module, kind, _msg) count() hits | sort by (hits desc) | limit 5
```

`sum_len(_msg)` counts message bytes before compression. The disk the store uses is in its own `/metrics`. In the bundled store, read it from inside the compose network:

```bash
docker compose exec app wget -qO- http://logs-short:9428/logs/short/metrics \
  | grep -E '^vl_(data_size_bytes|rows_ingested_total|bytes_ingested_total)'
```

- `vl_data_size_bytes{type="storage"}` and `{type="indexdb"}`: what the data takes on disk. HSM shows their sum as `Log store/<class>/Stored`.
- `vl_rows_ingested_total`: lines taken in since the store started.
- `vl_bytes_ingested_total`: bytes taken in since the store started. HSM does not read this one; check that the VictoriaLogs version has it.
