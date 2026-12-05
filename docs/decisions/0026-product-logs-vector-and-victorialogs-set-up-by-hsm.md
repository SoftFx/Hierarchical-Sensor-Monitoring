# ADR-0026: Product logs: HSM configures Vector on the hosts, which send straight to VictoriaLogs; a log belongs to a product by name

**Status:** Accepted
**Date:** 2026-12-04
**Revised 2026-12-05:** HSM configures Vector only; the intake and the ingest gate are removed.
**Supersedes:** —

---

## Context

HSM takes sensor values, tables (ADR-0021) and large files (ADR-0022) off the developer's hands; logs are the missing kind of data. The plan of the epic (#2034) is `docs/initiatives/product-logs.md`. Its owner's decisions are fixed there and not repeated here: no log store or file reader of our own; Vector reads, processes and ships on the hosts; VictoriaLogs stores and searches; HSM (the server and the agents) configures Vector, so that nothing is edited on a host, and is not in the data path; a log file leaves a host only after it reached the store and only after the time the store keeps it; log sources and rules are set in HSM by administrators; the first delivery changes nothing in the DataCollector.

Step 0 (#2035) built a throw-away prototype of the whole chain to settle what the documentation of the two tools does not. Four parts ran on 2026-12-04, each with real runs:

- the host side on Linux, in Docker (`docs/initiatives/product-logs-prototype/host-linux.md`);
- the host side on Windows, as a normal user (`docs/initiatives/product-logs-prototype/host-windows.md`);
- the server side: the receiving end of a host's delivery, the store, the read gate and the web UI (`docs/initiatives/product-logs-prototype/server.md`);
- the logs that already exist in a running VictoriaLogs, the Vector configurations in use, and measurements on about 1 GiB of real log lines (`docs/initiatives/product-logs-prototype/existing-store.md`).

The prototype code is not merged; it stays on the branches `prototype/2035-host-linux`, `prototype/2035-host-windows` and `prototype/2035-server`. The findings are summarized below with the numbers this decision rests on. Where a point says what a later step **must** do, that behaviour is a requirement of this decision, not something step 0 ran. A second prototype measures delivery from a host straight to VictoriaLogs; the settings it fixes are marked `TBD (direct-delivery prototype)` below.

Versions tested: Vector 0.63.0, VictoriaLogs v1.55.0, Caddy 2.11.4.

## Decision

### The link between a product and its logs

1. **A log belongs to a product by name.** The field that holds the name is a setting of the store connection: `product` in a bundled store; in an existing store the field its lines already carry. A product has a list of log names; the read filter, the catalog and the sensors use the list. The standard host configuration writes the product's first log name into that field on every line. In the existing store that was surveyed, the larger tenant already carries `product` on every line, as a stream field; the tenant of the HSM server's own log carries no name at all.
2. **Stream fields are a setting of the store connection, per tenant.** A bundled store uses `product`, `host`, `application`, `log`. In an existing tenant the host writes exactly the stream fields that tenant already uses and writes any other field as an ordinary field. Adding a stream field to a tenant would split every existing stream from its new lines, because VictoriaLogs identifies a stream by its stream fields.
3. **One tenant per host.** All logs of a host belong to the product of its agent, so to one tenant (the tenant of the product's folder). The sink sends it as a fixed header, or the store's proxy forces it from the write login where the store does that. No templated tenant header is needed (Vector accepts one only with `dangerously_allow_unconfined_template_resolution`).

### From the host to the store

4. **HSM configures Vector and is not in the data path.** No log byte and no per-request call reaches the HSM server. Each host processes its own lines and sends them straight to the store. The HSM server is a small machine; VictoriaLogs may run on any server; processing happens where the logs are produced (owner, 2026-12-05).
5. **Transport:** one Vector `http` sink per storage class, newline-delimited JSON, zstd, to that class's VictoriaLogs JSON-lines endpoint, with the stream fields of point 2 as the endpoint's stream-fields parameter.
6. **Authentication to the store** is the store's own reverse proxy (any proxy; Caddy in the bundled form) with a write login per storage class, and per tenant where the store forces the tenant from the login.
   - HSM keeps the write logins in its store settings, in secret files, never in `appsettings.json`. It sends them only to agents whose access key has the "may send logs" flag, which only an HSM administrator grants, and the agent writes them into Vector's `file` secret backend (a file only the service can read, 0600 on Linux).
   - The HSM access key is never sent to the store.
   - **Trust:** a host holding the write login can write lines under any product name. This is the same trust as the hand-made host configurations have today. Isolation between products is on the read side (point 21).
7. **The acknowledgement chain:**
   - Files on the host: the files sink has end-to-end acknowledgements, a **memory** buffer and `retry_strategy: {type: all}`. The file itself is the durable buffer. Only in this configuration does Vector's read position of a file move after the receiver answered 2xx: with a disk buffer it moves on the write into the buffer, and with the default retry a 4xx drops the lines and the position later moves past them. Both were shown on Linux against a stand-in receiver; on Windows the disk-buffer case was shown. Step 5 repeats the memory-buffer configuration on Windows, and both systems against VictoriaLogs itself.
   - Container output on the host: a separate sink per class with a disk buffer (the Docker source has no acknowledgements). Buffer size: `TBD (direct-delivery prototype)`.
   - The 2xx comes from VictoriaLogs itself, through its proxy. VictoriaLogs makes a 200 durable after its in-memory flush: about 15 s by default, about 2 s with `-inmemoryDataFlushInterval=1s`, which the bundled store uses. Files are deleted months later, so for files this window does not matter. For container output it is an accepted loss window when the store crashes.
   - The host must never cause a 4xx because of content. With `retry_strategy: all`, one batch the store never accepts would stop the host's whole files pipeline. Lines are encoded by Vector as JSON and sent with the JSON-lines content type; a batch stays under the store's request limit (batch size and request size: `TBD (direct-delivery prototype)`). A refused login (401, 403) is retried for ever: the host keeps its files and the lag alert fires.
   - The host guards what the store would silently drop. VictoriaLogs answers 200 for such lines and then discards them (step 0). A line over the store's 256 KiB is cut on the host at `TBD (direct-delivery prototype)` bytes and marked. The file source has its own limit, `max_line_bytes` (100 KiB by default, under the store's), and Vector discards a longer line on the host; its value, and how a longer line is kept rather than lost: `TBD (direct-delivery prototype)`. A line whose time is outside the retention window of its class gets the time it was read, and its own time is kept in another field (the window the host applies: `TBD (direct-delivery prototype)`).
   - With acknowledgements a sender needs parallel requests: one sender in sequence reached about 90 lines/s. Request concurrency and timeout: `TBD (direct-delivery prototype)`.
8. **"Delivered" means the store answered 2xx.** That is the moment a host may count a file's lines as uploaded.

### Processing on the host

9. **The pipeline on each host:** source → masking rules → parsing rules → fields → class routing → one `http` sink per storage class.
   - **Masking runs first.** Vector buffers only at its sinks, so every rule runs before any buffer: an unmasked credential is never written to a host's disk buffer and never leaves the host.
   - **Parsing rules** add fields. The message is stored as it is after masking. A line a rule cannot parse is kept as text and counted.
   - **Fields set by the standard host configuration and never produced by a rule:** `product` (the product's first log name, written into the store's name field), `product_type`, `host`, `application`, `log`. They are set after the rules, so a rule cannot set or change them. `application` and `log` come from the path under the conventional root, and for other sources from what the source names (the container, the channel, the unit).
   - **Class routing** picks the storage class per application and log, never per line, so a file has one retention.
   - Multi-line records are joined at the source by one generic rule (not tried in step 0). On Windows the trailing carriage return of each line is removed on the host.
10. **Rules live in HSM, per product type.** Masking, parsing and class-routing rules are edited by HSM administrators (REST, MCP and the journal; later the administration page). The server checks a rule set before it uses it. It turns the rules, the product's log sources, the store addresses, the write logins and the retention into the standard host configuration of each agent, versions it, and sends it through the existing server-to-agent channel. The agent validates each file (point 15), keeps the last good one, and reports per source and per rule version whether it applied. A new field needs no visit to a host: the change reaches every host of the product type by itself. A host may run an older rule version for a while (offline, or not yet applied); the server shows which version each host applied.

### Deletion on the host

11. **The agent deletes files; Vector never does.** No source uses `remove_after_secs`. It ignores delivery (files were removed while the receiver answered 500, was unreachable or hung, and their lines were lost on the next restart); it deletes a file whose writer still holds it open on both systems (on Windows when the writer shares delete, losing every later line); it deletes a new file whose first line repeats an older file's, unread. Switching it off while delivery is unhealthy loses the lines of the window before the agent reacts.
12. **The agent deletes a file only if all of these hold:**
    1. Vector's read position for the file's fingerprint exists in exactly one source and equals the file's size;
    2. no other file on the host has the same fingerprint;
    3. the file was last changed longer ago than the period the server sent (the retention of the log's storage class);
    4. no process holds the file open for writing:
       - on Linux a scan of `/proc/*/fd`, matched by device and inode, that counts only descriptors `/proc/<pid>/fdinfo/<n>` shows open for writing (`O_WRONLY` or `O_RDWR`), because Vector itself keeps a read descriptor on every file it follows and a plain scan would never let a file go (step 0 did not see this because Vector ran in another container);
       - on Windows an open with `GENERIC_READ | DELETE` access that shares read and delete only (`FILE_SHARE_READ | FILE_SHARE_DELETE`), which fails while any writer holds the file and is not disturbed by Vector's own handle;
    5. the files sink is the one of point 7, written by the agent;

    and the check and the delete are made safe against a writer that opens the file in between:
    - on Windows the agent keeps the handle of condition 4 open: Vector's read handle allows it and every writer, present or future, is refused. It checks size and change time through that handle and deletes the file through it (`FileDispositionInfoEx`) with POSIX semantics (`FILE_DISPOSITION_FLAG_POSIX_SEMANTICS`), so the name is gone at once although Vector still holds the file. An exclusive open, with no sharing, always fails while Vector holds the file; and without POSIX semantics the name stays "delete pending" until Vector closes its handle, and an application that recreates the file meanwhile is refused;
    - on Linux the agent renames the file to a hidden name in the same folder that the source's patterns do not match (a writer that opens the old path afterwards creates a new file), checks again that no process holds it open for writing and that size and change time are unchanged, then unlinks it, or renames it back if the check fails.

    Step 5 tests this with a writer that reopens the file during the check. The file is older than the retention by then, so a writer reopening it is itself rare.
13. **The agent depends on Vector's internal checkpoint format and fingerprint** (CRC-64/ECMA-182 of the first line, newline included). The Vector version is pinned in the agent's bundle, and the bundle tests check the agent's fingerprint against checkpoints written by that Vector. A Vector update repeats the test.
14. **Repeated first lines.** With the default fingerprint, Vector reads only one of several files that start with the same line (a fixed banner, a CSV header). The agent reports such files as a state of their source. A source can be set to fingerprint more lines or to skip a header, and the agent then hashes the same bytes.

### The standard host configuration

15. **One configuration file per log source in a watched directory.** An added, changed or removed file takes effect in about a second without a restart, and read positions are kept. An invalid file is refused and the last good configuration keeps running, but **Vector does not start at all while an invalid file is in the directory**. So the agent writes a file to a staging copy, runs `vector validate --no-environment --resolve-secrets` on the base and the staging copy (without `--resolve-secrets` a reference to a secret that does not exist passes validation and then stops Vector), and only then renames the file into place; afterwards it checks that Vector reloaded. It reads that from Vector's internal metrics, served by a `prometheus_exporter` bound to loopback only and on a port other than Vector's default 9598, which a Vector installed on the host by other means may already use; Vector's API stays off. A file that does not validate is not applied, the last good one stays, and the agent reports it with the rule version it came with.
16. **No environment interpolation.** Vector 0.63 leaves `${VAR}` as text unless started with `--dangerously-allow-env-var-interpolation` (on Windows a path with `${VAR}` silently matches nothing). The agent writes absolute paths and the store addresses into the files. The write logins are kept in a file that only the service can read and referenced through Vector's `file` secret backend; a rotation rewrites that file and triggers a reload. Vector substitutes `SECRET[<backend>.<key>]` anywhere in a configuration value, VRL code and regex literals included, so the server refuses that sequence in every text an administrator enters (rules, names); otherwise a rule could copy a write login into stored lines. The agent never starts Vector with `--dangerously-allow-env-var-interpolation`, which would substitute `${VAR}` and `$VAR` inside VRL as well.
17. **A Windows Event Log channel may be in only one source.** A source may list several channels; the server refuses a source that names a channel already used by another source in effect for the product (its own or its product type's), so the agent never has to merge sources. The source works without admin rights for readable channels and is still marked beta by Vector.
18. **How Vector runs.**
    - Windows: the agent ships the official zip (about 53 MB; the MSI installs no service and adds nothing), registers `vector.exe --config-dir <dir> --watch-config` as a service itself (auto start, restart on failure, LocalSystem), as it registers itself. Vector's own `service install` leaves out `--watch-config` and starts manually. Not yet run as a service; step 5 verifies it.
    - Linux: a host process under systemd, installed by the Linux agent's package. It sees the real paths and host name, the agent can scan `/proc`, and journald needs no extra mounts. The package carries the official static (musl) build, unmodified, with its own unit `hsm-vector.service`, binary path and state directory (`/var/lib/hsm-vector`), so a Vector installed by other means (the official package's `vector.service`, `/usr/bin/vector`, `/var/lib/vector`) can run beside it. The unit is installed disabled and runs as root with no capability but `CAP_DAC_READ_SEARCH`. Running in a container was verified and works; a host process was not run, and step 5 verifies it.
    - Both: Vector's data directory (read positions and the container buffer) is kept across Vector and agent updates and never cleaned (a rule for the agent). Losing it re-sends every file still on the host (duplicates, no loss) and loses the container lines in its buffer.
19. **Containers.** Lines are complete while Vector runs, including containers that live about a second. What a container prints while Vector is stopped or restarting is not read later, and the last line of every container is delivered twice. Nothing drops the repeat: it is an accepted duplicate. Reading Docker's own log files instead would close the gap; it was not tried.

### Reading

20. **HSM reads the store with a read login per class** for its own needs: the store's health, listing the values of the name field, sensors from logs, the catalog. The read logins are kept like the write logins.
21. **Read gate:** Caddy `forward_auth` to the app, which answers with the tenant and the mandatory filter (`product` is one of the reader's log names; none for administrators). Caddy removes the client's `extra_filters` and `extra_stream_filters` and adds the forced one; VictoriaLogs joins a client's own extra filter with AND. Only the query endpoints and the web UI are routed; everything else under the prefix is 404. The filter held against every attempt to widen it: `OR`, `NOT`, `union`, `join` and `in(...)` subqueries, every select endpoint including `tail`, client tenant headers, forged gate headers, path tricks. For a store on another server the read path would go through HSM's Caddy to that store; whether the gate covers such a store, or it stays under its own access at first, is an open owner decision (initiative, open decision 13).
22. **Limits:** a query is capped by `-search.maxQueryLen` (16 KB by default, about 700 log names in a filter). The bundled store must raise it and set query duration and concurrency limits, because a reader can run very heavy queries (step 1 chooses the values).
23. **The web UI** of each storage class is served under the HSM address at `/logs/<class>/` (bundled: `-http.pathPrefix`; behind a path strip in Caddy otherwise). It takes the tenant from its URL; VictoriaLogs answers with the tenant it served and the UI follows it. The gate accepts a requested tenant when the reader has products there and answers `/select/tenant_ids` with the reader's own tenants.

### The store

24. **Two forms of the store.**
    - **Bundled:** a VictoriaLogs instance per storage class in the HSM compose deployment. Hosts write through HSM's Caddy, which admits only the JSON-lines insert endpoint of each class and checks the class's write login itself. This is the only case where log bytes pass the HSM machine, and they pass Caddy, not the app.
    - **Existing:** any address. Its proxy, logins and tenants stay as they are; HSM is given a write login per class (and tenant where needed) and a read login.
25. **Retention is per instance and needs a restart**, as planned; a day can also be dropped at runtime by detaching its partition. A storage class stays a deployment setting.
26. **Backup** uses VictoriaLogs partition snapshots: they were consistent (a row written after the snapshot was absent; all 1 M rows restored) and took under a second.
27. **Delete by filter** is an asynchronous rewrite: 1.1 s for 333 k rows in the test, other products untouched.

## Consequences

- The host side needs no change in any application and no code that reads files. What the agent gains is a small, testable deletion rule over Vector's state, the coupling to Vector's checkpoint format that point 13 contains, and the application of the host configuration the server sends.
- A file that never reaches the store is never deleted. A host whose shipping is broken keeps its files and raises the lag alert instead of losing data.
- An HSM outage does not stop log shipping: hosts keep their last good configuration and keep sending. It stops configuration changes (new sources, rules, login rotations) until HSM is back. The size of the HSM server does not bound the log volume.
- Rules run on many hosts. A bad rule set is caught by the server's checks and, on each host, by `vector validate`; a host keeps its last good configuration and reports the refusal. Hosts may run different rule versions for a while; the server shows which.
- A host holding a write login can write lines under any product name. Reading is where products are kept apart.
- Container output loses what is printed while Vector is down, and what the store held in memory when it crashed. Reading Docker's own log files with the file source and acknowledgements would close the first gap; it is not in the first delivery.
- **Measured costs** (1.006 GiB of real lines, about 1.15 KB each):
  - Disk: about 88 MB (84 MiB) per GiB of raw input in one fresh 15-minute part; about 38 MB per GiB in the settled daily partitions of a running store (30 days, 1.26 B rows, 18.7 bytes a row). Plan for 40–90 MB per GiB.
  - Vector processing of such lines with one remap: about 0.15 of a core and 320 MiB at 20 000 lines/s, about 1 % of a core at 1 000 lines/s. It runs on the hosts, each for its own lines; heavier rules cost more. VictoriaLogs at 20 000 lines/s: about 0.25 of a core and 0.6–0.8 GiB. A store taking about 900 lines/s on average needs far less.
- **Credentials are masked on the host, first in the pipeline.** A host configuration in use today masks credentials (FIX logon passwords, API keys and signatures echoed in requests) before the lines leave the host; the application writes them to its files in clear. The same masking becomes masking rules of the product type in HSM, which the server sends to every host of the type (owner, 2026-12-05). They run before any buffer, so an unmasked credential is never written to a host's disk buffer and never leaves the host. A default log-based sensor, a statistics query on the store, counts lines that still look like credentials after the rules (initiative, decision 20). A host whose configuration masks credentials moves to the standard host configuration only after its product type's masking rules are in HSM.
- The configurations in use today are the first parsing rules: one reads a log file and its rotated copies, joins records by a leading timestamp and splits an NLog layout into time, thread, level, logger, message and trace; another sets `product`, `module`, `kind`, `instance` and `ip` per source family and parses several trading-protocol formats. A host moves to the standard host configuration only when it produces the same stream fields for that host.

## Alternatives Considered

- **A receiving Vector next to HSM that processes every host's lines, behind a check of the HSM access key on each request**: every log byte and a call to the app per request on the HSM machine, which is small, while the store may be elsewhere; masking would run after the line left the host. Step 0 built it and it worked; rejected by the owner on 2026-12-05 for these reasons.
- **Vector's own removal (`remove_after_secs`), switched off by the agent while delivery is unhealthy**: loses lines in the window before the agent reacts, from files still held by their writer and from files whose first line repeats; see points 11 and 12.
- **A disk buffer for files on the host**: the read position then means "in the buffer", not "delivered", and the deletion rule would delete lines the store never had.
- **gRPC `vector` sink**: needs a Vector at the other end, carries no credentials, and drops data on a refusal.
- **A templated tenant header**: needs a setting Vector calls dangerous; a host's lines all have one tenant, sent as a fixed header.
- **Environment variables in the host configuration**: off by default, fail silently on Windows, need a restart to change.

## References

- Epic #2034, step 0 #2035; plan `docs/initiatives/product-logs.md`.
- Prototype findings: `docs/initiatives/product-logs-prototype/host-linux.md`, `host-windows.md`, `server.md`, `existing-store.md`; code on the branches `prototype/2035-*`.
- Vector: https://vector.dev/docs/ (file, docker_logs, windows_event_log, journald sources; remap and route transforms; http sink; secrets; `validate`; internal metrics).
- VictoriaLogs: https://docs.victoriametrics.com/victorialogs/ (data ingestion over JSON lines, querying with `extra_filters`, multitenancy, retention, partitions and snapshots, delete).
- ADR-0021 (tables), ADR-0022 (large files).
