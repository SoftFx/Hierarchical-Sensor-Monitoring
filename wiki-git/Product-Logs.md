# Product Logs

> Product logs come with epic [#2034](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/issues/2034). They need a server built with it (no release number yet), the Linux agent 0.18.2 or later, or the Windows agent 0.9.2 or later.

This page is for an HSM administrator. It explains how to get the log files of a product's hosts into VictoriaLogs, how HSM deletes them on the hosts, and how to watch log sizes in the store. The design is [ADR-0026](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/blob/master/docs/decisions/0026-product-logs-vector-and-victorialogs-set-up-by-hsm.md).

---

## What it is and how it works

HSM does not carry log lines. It only configures the tools that do:

1. On each host, the HSM agent runs [Vector](https://vector.dev). The Linux agent ships it as `hsm-vector.service`; the Windows agent as the `HsmVector` service.
2. The HSM server composes a **host configuration** for each product: its log sources, its masking and parsing rules, the store's address and a write login. The agent fetches it, checks it with `vector validate`, and applies it. A configuration Vector refuses never replaces the last good one.
3. Vector reads the logs, masks them, parses them, and sends them straight to VictoriaLogs.
4. The agent deletes a log file on the host once the store has all of it (see [Delivery-bound retention](#delivery-bound-retention)).

HSM sets these fields on every line, and no rule can change them: `product` (the product's name), `product_type` (only when the product has a type), `host`, `application` and `log`. An existing store whose name field is not `product` gets the product's name in that field instead, and no `product` field. In the bundled store a **stream** is one product, host, application and log: its stream fields are `product`, `host`, `application` and `log`. An existing store uses the stream fields set for its tenant.

What you need:

- a log store (below);
- an access key of the product with the permission `canSendLogs`. Only an administrator can grant it, through the management API (`PATCH /api/v1/products/{productId}/accessKeys/{keyId}` with the key's permissions plus `canSendLogs`). A new default key does not have it;
- on each host, product logs switched on in the agent (`"productLogs": {"enabled": true}` in its `config.json`) and a local policy (below);
- logs in use for the product: a product type, a source of its own, or an extra log name.

Everything is set on the **Product logs** page (Configuration menu, administrators only), through the management API under `/api/v1`, or through the MCP tools. Every change is in the Journal under the kind `productLogs`.

---

## Store modes

The store is set in the `LogStore` section of `Config/appsettings.json`. `Mode` is `Off` (the default), `Bundled` or `Existing`.

### Bundled: `logs-short` and `logs-long`

The HSM compose file can run one VictoriaLogs per **storage class**: `logs-short` and `logs-long`. Hosts write through HSM's Caddy at `https://<HSM address>/logs/<class>/insert/jsonline`, with one write login per class and tenant. HSM creates the logins at startup.

To switch it on:

1. In `.env`: `COMPOSE_PROFILES=product-logs` and `HSM_LOGS_MODE=bundled`.
2. In `Config/appsettings.json`: `"LogStore": { "Mode": "Bundled", "Bundled": { "Classes": "short", "Tenants": "0:0", "PublicUrl": "" } }`.
3. `docker compose up -d`.

The retention and the disk cap of each class are set in `.env`:

| Variable | Default | Meaning |
|---|---|---|
| `HSM_LOGS_SHORT_RETENTION` | `60d` | how long `logs-short` keeps lines |
| `HSM_LOGS_SHORT_MAX_DISK` | `50GiB` | the most disk `logs-short` may use |
| `HSM_LOGS_LONG_RETENTION` | `365d` | the same for `logs-long` |
| `HSM_LOGS_LONG_MAX_DISK` | `50GiB` | the same for `logs-long` |

A change applies after `docker compose up -d`, which recreates the store and the app. When a class reaches its disk cap, the store drops its oldest days, for every product in that class. HSM only shows the disk cap; it does not enforce it.

The retention is also what the hosts use for a file that was not delivered (below).

### Existing: a VictoriaLogs that already runs

`"Mode": "Existing"` names each class's write and read addresses, logins (as secret file names in `Config/LogStoreSecrets/`), name field, stream fields per tenant and retention. The details are in [Installation](Installation) and in [the store feature doc](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/blob/master/aicontext/features/server/log-store/feature.md).

### Which class a log goes to

A product type has **class routes** (application and log globs to a class; the first match wins) and a default class. Without a match, the store's first class is used. The class is chosen per application and log, never per line, so one file has one retention.

---

## Sources

A source is something a host reads logs from. Kinds: `folder`, `journal`, `containers`, `windowsEventLog`. A product reads its own sources, the sources of its product type, and two conventional sources.

### The conventional root

Every product with logs in use reads the **conventional root**, source id `convention:root`:

| Host | Path |
|---|---|
| Linux | `/var/log/hsm/<application>/<log>/<file>` |
| Windows | `%ProgramData%\HSM\logs\<application>\<log>\<file>` |

The application and the log come from the two folders above the file. An application that writes there needs no other setup. The root's masks must name exactly `<application>/<log>/<file>` (three parts, no `**`).

### Containers (Linux)

The source `convention:containers` reads container output. It ships nothing until it has container names: list `convention:containers` among the product's sources with `includeNames` (name prefixes), and `excludeNames` to leave some out. A product type can have a `containers` source of its own instead. The host's policy must allow the prefixes (`containers`). The application is the container's name. A name made only of the letters `a`-`f` and digits is refused, because it would also match container ids.

### Journal units (Linux)

A `journal` source names systemd units: `{"kind": "journal", "application": "myapp", "log": "journal", "units": ["myapp.service"]}`. The whole journal is never shipped.

### Folders

A `folder` source reads files below one folder: `path` (absolute), `include` and `exclude` masks relative to it (`*.log`, `archive/*.txt`), `application` and `log`. A Windows folder is a drive-letter path (`D:\Logs\App`). A mask part that starts with `.` cannot have a wildcard.

Outside the conventional root, the agent deletes files only when the source has `deleteUploaded: true` and the host's policy lists the folder in `deletionRoots`.

### The host's local policy

Each host has a local policy file. The server's configuration can only narrow it.

| Host | File |
|---|---|
| Linux | `/etc/hsm-linux-probe/logs-policy.json` (root, 0644) |
| Windows | `%ProgramData%\HSM\logs-policy.json` |

```json
{ "sinkHosts": [], "readRoots": ["/var/log/hsm"], "deletionRoots": ["/var/log/hsm"],
  "minRetentionSecs": 3600, "deleteUndelivered": true, "journaldUnits": [], "containers": [] }
```

- `sinkHosts`: the store hosts Vector may send to. Empty by default, so nothing is shipped until you add the store's host name.
- `readRoots`: the folders a source may read below.
- `deletionRoots`: the folders the agent may delete below.
- `minRetentionSecs`, `deleteUndelivered`: see [Delivery-bound retention](#delivery-bound-retention).
- `journaldUnits` (Linux): unit name patterns a journal source may read.
- `containers` (Linux): container name prefixes a containers source may read.
- `eventLogChannels` (Windows): the Event Log channels a source may read.

On Linux, after you edit the policy, run:

```bash
sudo hsm-linux-probe-logs --write-unit-drop-ins && sudo systemctl daemon-reload \
  && sudo systemctl try-restart hsm-linux-probe-logs hsm-vector
```

On Linux the helper service is installed disabled. Enable it once: `sudo systemctl enable --now hsm-linux-probe-logs`.

### Managing sources

**On the web page.** The Products tab lists a product's own sources as cards, and the sources of its type with a checkbox each. The Product types tab edits a type's sources. A save that meets someone else's change answers "Changed by someone else" and keeps your draft.

**Through the management API:**

| Call | What it does |
|---|---|
| `GET /api/v1/products/{id}/logs` | the product's type, names, own sources, effective sources and `revision` |
| `PUT /api/v1/products/{id}/logs/sources` | `{sources, disabledTypeSourceIds, expectedRevision}`: replaces the product's own sources |
| `PUT /api/v1/logProductTypes/{name}/sources` | `{sources, expectedRevision}`: replaces a type's sources |
| `GET /api/v1/products/{id}/logs/hosts` | the composed configuration per platform and what each host applied |

A PUT replaces the whole list. A source listed with the id `convention:root` or `convention:containers` changes or switches off that conventional source.

**Source ids** ([#2102](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/issues/2102); server, Linux agent 0.18.3 and Windows agent 0.9.3). The id names Vector's read positions on the host: a source with a new id is read again from the start (whole journals and folders, stored a second time). A source sent without an `id` keeps the id of the stored source it matches:

1. the stored source equal to it in everything but the id, when exactly one is; else
2. the stored source of the same kind, `application` and `log`, when exactly one stored source and exactly one source sent without an id have that kind, application and log.

Any other source sent without an id gets a new id: one whose kind, application or log changed, or one of two sources that share a kind, application and log and are not each unchanged. To be sure, send the ids: `GET` first, edit, and `PUT` the sources with their ids. The web page keeps the ids for you. A source sent with an id keeps it.

**Read positions of a removed source.** After a configuration is applied and Vector runs without a file source that was deleted from the product's (or its type's) sources, the agent removes that source's read-position folder (`data/src-<id>` under Vector's state folder) and logs it (`removed the read positions src-<id>: its source is no longer configured`). Without this, the old read positions made a file count as "read in several sources", so it was never deleted as delivered. A journal source's cursor is kept.

A source that is only switched off keeps its read positions: one with `enabled: false`, a type's source the product switched off (`disabledTypeSourceIds`), or one the server skips for now (for example a retention below one day). Switched on again, it reads on where it stopped. Only a source deleted from the configuration loses them; added back later, it reads its folder from the start. The server tells the agent which sources it keeps (`knownSources` in the host configuration, sent to Linux agent 0.18.3 and Windows agent 0.9.3 or later); an agent served by an older server removes nothing.

---

## Masking

Masking runs on the host, first in Vector's pipeline, before any buffer. A credential a rule matches never leaves the host and is never written to a host's disk buffer. (There is no intake on the server: since 2026-12-05 the hosts send straight to the store.)

There are two lists of masking rules:

- **Masking rules of all types**: they run first, for every product. `GET` / `PUT /api/v1/logs/maskingRules` (`{rules, expectedRevision}`).
- **The product type's masking rules**: they run next, for the products of that type. Part of the type's rules: `PUT /api/v1/logProductTypes/{name}/rules` replaces the whole rule set (parsing rules, masking rules, class routes, default class), so `GET` it first.

Rule kinds:

| Kind | Example | Result |
|---|---|---|
| `jsonKeys` | `{"kind": "jsonKeys", "keys": ["password"]}` | `"password":"x"` becomes `"password":"***"` (any case, nested up to three deep) |
| `fixTags` | `{"kind": "fixTags", "tags": [554]}` | `554=x` becomes `554=***` |
| `regex` | `{"kind": "regex", "pattern": "token=[A-Za-z0-9]+", "replacement": "token=***"}` | the match is replaced |

A line a rule fails on is stored as `[masking failed]` with `hsm_masking_failed: true`, never with its text. The sensor `.logs/<application>/<log>/Credentials in logs` counts lines that still look like they hold a credential after the rules.

---

## Delivery-bound retention

**A log file on a host exists only to be delivered.** This holds on Linux and on Windows.

| The file | What happens |
|---|---|
| Delivered in full | Deleted once it has not changed for the **quiet period**: the policy's `minRetentionSecs`, default 3600 s. |
| Not delivered | Kept for the **retention of its storage class**, which the server sends. Meanwhile Vector keeps trying to send it. |
| Not delivered and unchanged for longer than that retention | Deleted too. The agent writes the source, file, size, age, retention and reason to its log, and counts it in the sensor `Product logs/Undelivered files deleted`. By then the store would no longer keep its lines anyway. |

"Delivered" means the store answered 2xx for every line: Vector's read position equals the file's size, in one source only, and no other file starts with the same first line.

Rules that always hold:

- The policy switch `deleteUndelivered` (default `true`). With `false`, an undelivered file stays on that host for good.
- Files are deleted only below the policy's `deletionRoots`. Outside the conventional root, the source must also allow it (`deleteUploaded`).
- A file that a process holds open for writing is never deleted.
- A hard-linked file, a link, or a file the agent could not fully survey is never deleted.
- A retention below `minRetentionSecs` is raised to it. A class whose retention is under one day gets no folder sources: the server skips them.
- The agent checks every 5 minutes. A file that changes during its delete is put back (Linux) or kept (Windows).

**HSM's own log** has its own setting: `Logs:RetentionDays` (environment `Logs__RetentionDays`), default 7, `0` = no limit. Set it equal to the retention of the store's class that HSM's own log goes to.

**After a delete, the store holds the only copy.** If you need logs for longer than the store's retention, back up the store (VictoriaLogs partition snapshots; see the [VictoriaLogs documentation](https://docs.victoriametrics.com/victorialogs/)).

### The hidden-name rule (Linux)

To delete a file safely, the Linux agent first renames it to `.<name>.hsm-deleting` (or `-1` to `-7`) in the same folder, checks it again, and then removes it. It prefers a hidden name that no source pattern matches. When every free hidden name matches a pattern (the conventional root's `/var/log/hsm/*/*/*` matches them all), it uses one all the same: Vector knows a file by its first line, not its name, so it does not read the renamed file again (owner decision A, 2026-12-07). One exception: when **another** source would read the hidden name but not the original file, the file is kept and its source shows `deletion off`. Two remedies, on that other source, which `--explain` and the source's comment also print:

1. Add to its exclude a mask that ends in `*.hsm-deleting*` and points at the file's folder, written relative to that source's own folder: the file's folder relative to the source's folder, then `/*.hsm-deleting*`. For a source of `/var/log/hsm/myapp` and a file in `/var/log/hsm/myapp/main`, that is `main/*.hsm-deleting*`; for the conventional root, `myapp/main/*.hsm-deleting*`. `*.hsm-deleting*` alone fits only a file in the source's own folder. The exclude drops only the hidden names, so nothing else the source reads changes. Write it without a leading dot: HSM refuses a mask part that starts with `.` and has a wildcard, and `*` matches the leading dot anyway.
2. Narrow its include so it no longer matches `.<name>.hsm-deleting*`, for example end it with `*.log` instead of `*`. It then stops reading whatever the narrowed include drops.

The Windows agent renames nothing.

---

## Troubleshooting

### Why is a file not deleted? (Linux)

```bash
sudo hsm-linux-probe-logs --explain
```

It is read-only: it renames, deletes and writes nothing. It prints the policy, the configuration version, each file source, and one line per file:

```
file <source> <path>: size <bytes>, unchanged for <N> s, links 1, checksum <c>, read position <source> at <p>: <verdict>
```

The verdict is `DELETE` (delivered and quiet), `DELETE UNDELIVERED: … why` (past its retention), or `KEEP <reason>: <hint>`. The common reasons:

| `KEEP` reason | Meaning | What to do |
|---|---|---|
| `ChangedRecently` | Delivered, but changed within the quiet period. The hint says "goes in about N s". | Wait. |
| `OpenForWriting` | A process holds it open for writing. | Normal for the current log file. It goes after the writer closes it. |
| `NotFullyRead { position, size }` | The store has not acknowledged all of it. | Check the store and `Errors`. It goes after its retention. |
| `NoReadPosition` | Vector has no read position for it: nothing is acknowledged. | As above. |
| `ReadInSeveralSources` | Its first line has read positions in more than one source: two sources read it, or (before Linux agent 0.18.3) the read positions of a source whose id changed were left behind (#2102). | Let one source read it. Since 0.18.3 the agent removes the read positions of a source deleted from the configuration at the next apply (or helper start); a source only switched off keeps them. Otherwise it goes after its retention. |
| `RepeatedFirstLine` | Another file starts with the same line; Vector reads only one of them. | Start files with a unique line. |
| `LineTooLong` | A line of 4 MiB or more, which Vector discards. | It goes after its retention. |
| `HiddenNameReadByOtherSource { source }` | See [the hidden-name rule](#the-hidden-name-rule-linux). | Add to that source's exclude a mask ending in `*.hsm-deleting*` for the file's folder, written relative to that source's folder; or narrow its include. |
| `OutsideRoot` | Not below a `deletionRoots` entry, or outside the conventional root without `deleteUploaded`. | Fix the policy or the source. |
| `HardLinked` | The file has more than one name. | Never deleted. |
| `SurveyIncomplete` | The survey could not see every file; a `survey doubt:` line says what. | Nothing is deleted in such a pass. Fix the doubt. |

For an undelivered reason the hint says when the file goes ("deleted once unchanged for longer than its retention of R s, in about N s"), or "deleteUndelivered is false: kept for good".

`--explain` sees the host's mount view. To see exactly what the helper's unit sees:

```bash
sudo nsenter -t "$(systemctl show -p MainPID --value hsm-linux-probe-logs)" -m hsm-linux-probe-logs --explain
```

The Windows agent has no `--explain`. Use its log and its sensors.

### The status file (Linux)

`/run/hsm-linux-probe-logs/status.json` (`root:hsm-probe`, 0640) is rewritten every 30 s. It holds:

- `vector`: `running`, `errorsTotal`, `discardedEventsTotal`;
- `configuration`: `version`, `complete`, `problem`;
- `lag`: `undeliveredBytes`, `oldestUndeliveredSecs`, and `incomplete` when the survey could not see every file;
- `sources`: the state of each source, with a `detail`;
- `deletedTotal` and `undeliveredDeletedTotal` since the helper started, `lastUndeliveredDeleted`;
- `problems`.

The helper's journal: `journalctl -u hsm-linux-probe-logs`. Each undelivered file deleted is one line, `deleted undelivered <path> of source '<source>' (<size> bytes, unchanged for <N> s, retention <R> s): <why>`.

### Source states

The sensor `Product logs/Sources/<source>` shows one of:

| State | Meaning |
|---|---|
| `ok` | Applied; its files are read and deleted by the rule. |
| `repeated first line` | Some of its files start with the same line; Vector reads only one of them. |
| `deletion off` | The agent cannot tell its delivered files (or cannot delete at all). Its files go only after their retention, or never. The comment says why. |
| `line too long` | A file has a line over the limit, which Vector discarded. The file goes after its retention. |
| `undelivered deleted` | The last deletion pass deleted an undelivered file. Until the next pass. |
| `not applied` | The server's configuration for it was refused; the last good one runs. |
| `error` | The agent could not look at its files. |

### A container that resends one line

A container whose `json-file` log is damaged can make Vector's `docker_logs` loop: it ships the same error line about 66 times a second, without end ([#2101](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/issues/2101)). The signs: `Product logs/Errors` far above normal, and the container's `.logs/<container>/…/Lines` very high with one distinct message. The source state stays `ok`. Add the container to `excludeNames` of the containers source until its log is repaired.

---

## Sensors

### On each host (the agent posts them every minute)

Under the agent's module node, folder `Product logs`:

| Sensor | Meaning |
|---|---|
| `Vector running` | Bool; Timeout when the status is missing or older than 90 s. |
| `Undelivered bytes` | Bytes of complete lines the store has not acknowledged yet. |
| `Oldest undelivered` | Seconds the oldest of them has waited. Alert above 3600 s, hourly, warning icon. This is where a broken delivery shows first. |
| `Errors` | Vector's errors in the last minute, failed or refused requests included. |
| `Discarded events` | Events Vector discarded in the last minute. |
| `Undelivered files deleted` | Files deleted without delivery in the last minute. Error with the last file in the comment when above 0; alert above 0, hourly. |
| `Configuration` | `<version> applied`, or Error with what was not applied. |
| `Sources/<source>` | The source's state (above). |

`Undelivered bytes` and `Oldest undelivered` turn Error with `survey incomplete, …` when the agent could not see every file.

### On the server (from the store)

For every product with logs, per stream, under `.logs/<application>/<log>/`:

| Sensor | Meaning |
|---|---|
| `Lines` | Lines in each 5-minute window. |
| `Bytes` | Bytes of the lines' messages in the window: the message text only, before the store compresses it. |
| `Last line` | Time from the last line to the end of the window. |
| `Rule failures` | Lines a parsing or masking rule failed on. |
| `Credentials in logs` | Lines of the last hour that still look like a credential. Error above 0. |

The server's own product has `Log store/<class>/Available`, `Dropped lines`, `Free disk` and `Stored` for each class.

### `.probe/Docker/Containers without log size limit` (Linux)

A container with the `json-file` log driver and no `max-size` has a log file that grows until the container is removed. Nothing in HSM deletes it.

- Int: how many containers of the monitored services have no limit. Status always Ok.
- The comment names them, `<container> (<project>/<service>)`, at most 20, then `and N more`.
- Default alert: value > 0 sends a warning (⚠) notification, once per change.
- A container whose log driver is not reported is named separately, after `; log driver not reported for:`.

To fix it, set `max-size` for `json-file`, or use the `local` driver. Do it per container (`logging:` in the compose file) or for the daemon (`log-opts` in `/etc/docker/daemon.json`). The daemon's setting applies only to containers created after the change: recreate the old ones.

---

## Watching log sizes in VictoriaLogs

Run LogsQL in the store's web UI. In the bundled store it is at `https://<HSM address>/logs/<class>/select/vmui/`, behind HSM's sign-in. The **Product logs** page, Store tab, also shows lines per day and, on request, volumes per name, application and log.

Lines and message bytes per application and log, last day:

```
_time:1d {product="MyProduct"} | stats by (application, log) count() lines, sum_len(_msg) bytes | sort by (bytes desc)
```

The same per hour, last week:

```
_time:7d {product="MyProduct"} | stats by (_time:1h, application, log) count() lines, sum_len(_msg) bytes
```

The largest products, last day:

```
_time:1d | stats by (product) count() lines, sum_len(_msg) bytes | sort by (bytes desc) | limit 20
```

Per host:

```
_time:1d {product="MyProduct"} | stats by (host) count() lines, sum_len(_msg) bytes
```

One message repeated many times (a loop such as #2101):

```
_time:1h {product="MyProduct"} | stats by (application, log, _msg) count() hits | sort by (hits desc) | limit 5
```

`sum_len(_msg)` counts message bytes before compression. The disk the store uses is in its own `/metrics`. In the bundled store, read it from inside the compose network:

```bash
docker compose exec app wget -qO- http://logs-short:9428/logs/short/metrics \
  | grep -E '^vl_(data_size_bytes|rows_ingested_total|bytes_ingested_total)'
```

- `vl_data_size_bytes{type="storage"}` and `{type="indexdb"}`: what the data takes on disk. HSM shows their sum as `Log store/<class>/Stored`.
- `vl_rows_ingested_total`: lines taken in since the store started.
- `vl_bytes_ingested_total`: bytes taken in since the store started. HSM does not read this one; check that your VictoriaLogs version has it.

The ADR measured 40 to 90 MB of disk per GiB of raw log lines.
