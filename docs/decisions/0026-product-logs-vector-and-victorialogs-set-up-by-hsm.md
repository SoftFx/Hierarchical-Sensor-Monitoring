# ADR-0026: Product logs: Vector on the hosts and VictoriaLogs as the store, both set up by HSM; a log belongs to a product by name

**Status:** Accepted
**Date:** 2026-12-04
**Supersedes:** —

---

## Context

HSM takes sensor values, tables (ADR-0021) and large files (ADR-0022) off the developer's hands; logs are the missing kind of data. The plan of the epic (#2034) is `docs/initiatives/product-logs.md`. Its owner's decisions are fixed there and not repeated here: no log store or file reader of our own; Vector reads and ships on the hosts; VictoriaLogs stores and searches; HSM (the server and the agents) sets up both, so that nothing is edited on a host; a log file leaves a host only after it reached the server and only after the time the server keeps it; log sources are assigned in HSM by administrators; the first delivery changes nothing in the DataCollector.

Step 0 (#2035) built a throw-away prototype of the whole chain to settle what the documentation of the two tools does not. Four parts ran on 2026-12-04, each with real runs:

- the host side on Linux, in Docker (`docs/initiatives/product-logs-prototype/host-linux.md`);
- the host side on Windows, as a normal user (`docs/initiatives/product-logs-prototype/host-windows.md`);
- the server side: gates, intake, store, web UI (`docs/initiatives/product-logs-prototype/server.md`);
- the logs that already exist in a running VictoriaLogs, the Vector configurations in use, and measurements on about 1 GiB of real log lines (`docs/initiatives/product-logs-prototype/existing-store.md`).

The prototype code is not merged; it stays on the branches `prototype/2035-host-linux`, `prototype/2035-host-windows` and `prototype/2035-server`. The findings are summarized below with the numbers this decision rests on. Where a point says what a later step **must** do, that behaviour is a requirement of this decision, not something step 0 ran.

Versions tested: Vector 0.63.0, VictoriaLogs v1.55.0, Caddy 2.11.4.

## Decision

### The link between a product and its logs

1. **A log belongs to a product by name.** The field that holds the name is a setting of the store connection: `product` in a bundled store; in an existing store the field its lines already carry. A product has a list of log names; the read filter, the catalog and the sensors use the list. In the existing store that was surveyed, the larger tenant already carries `product` on every line, as a stream field; the tenant of the HSM server's own log carries no name at all.
2. **Stream fields are a setting of the store connection, per tenant.** A bundled store uses `product`, `host`, `application`, `log`. In an existing tenant the intake writes exactly the stream fields that tenant already uses and writes any other field as an ordinary field. Adding a stream field to a tenant would split every existing stream from its new lines, because VictoriaLogs identifies a stream by its stream fields.
3. **Tenant routing at the intake uses one sink per tenant**, generated from the tenants HSM knows, not a templated tenant header (which Vector accepts only with `dangerously_allow_unconfined_template_resolution`).

### From the host to the server

4. **Transport:** Vector's `http` sink, newline-delimited JSON, zstd, to the HSM address on 443, with the product's access key as a bearer token. The gRPC `vector` sink cannot carry a key and drops data on a refusal.
5. **Ingest gate:** Caddy `forward_auth` to an endpoint of the app, which refuses or answers with the values the intake stamps (the product's first log name, its type, the tenant) as response headers. Caddy copies those headers into the request and removes the same headers when a client sent them; with the app down nothing is accepted. Step 0 tested the refusals and the forged headers with a stub app.
6. **Intake:** a Vector `http_server` source with `log_namespace: true`. Only in that namespace does a header-derived field win over a body field of the same name; with the default namespace a sender could set its own `product`.
7. **The acknowledgement chain:**
   - Files on the host: the files sink has end-to-end acknowledgements, a **memory** buffer and `retry_strategy: {type: all}`. The file itself is the durable buffer. Only in this configuration does Vector's read position of a file move after the server answered 2xx: with a disk buffer it moves on the write into the buffer, and with the default retry a 4xx drops the lines and the position later moves past them. Both were shown on Linux; on Windows the disk-buffer case was shown, and step 5 repeats the memory-buffer configuration there.
   - Container output on the host: a separate sink with a disk buffer (the Docker source has no acknowledgements).
   - The intake answers 2xx once the lines are in **its own disk buffer** in front of the store. This gave no loss and no duplicates over a 60 s store outage with an intake restart. Not tested: a full intake buffer (back-pressure, which would bring duplicates back) and a power loss; step 3 sizes the buffer and shows its fill as a sensor. Answering only after the store accepted gave every line three times during a longer outage (the host's request timed out and was sent again); an intake that gives up fast answers 400, which a host with the default retry treats as final.
   - The intake must never answer 4xx because of content: a line it cannot parse is kept as text (a requirement for step 3; the prototype's intake answered 400 on a malformed body). Otherwise, with `retry_strategy: all`, one batch the server never accepts would stop the host's whole files pipeline. A refused key (401, 403) is retried for ever: the host keeps its files and the lag alert fires.
   - What the store would silently drop must be handled at the intake (a requirement for step 3; step 0 showed only that the store drops these): lines are sent with the right content type; a line over 256 KiB is cut and marked; a line whose time is outside the retention window of its class gets the arrival time, and its own time is kept in another field. VictoriaLogs answers 200 for such lines and then discards them.
   - VictoriaLogs makes a 200 durable after its in-memory flush: about 15 s by default, about 2 s with `-inmemoryDataFlushInterval=1s`, which the bundled store uses.
8. **"Delivered" means accepted into the intake's disk buffer.** That is the moment a host may count a file's lines as uploaded.

### Deletion on the host

9. **The agent deletes files; Vector never does.** No source uses `remove_after_secs`. It ignores delivery (files were removed while the server answered 500, was unreachable or hung, and their lines were lost on the next restart); it deletes a file whose writer still holds it open on both systems (on Windows when the writer shares delete, losing every later line); it deletes a new file whose first line repeats an older file's, unread. Switching it off while delivery is unhealthy loses the lines of the window before the agent reacts.
10. **The agent deletes a file only if all of these hold:**
    1. Vector's read position for the file's fingerprint exists in exactly one source and equals the file's size;
    2. no other file on the host has the same fingerprint;
    3. the file was last changed longer ago than the period the server sent (the retention of the log's storage class);
    4. no process holds the file open for writing: on Linux a scan of `/proc/*/fd`; on Windows an open for reading that shares read and delete only, which fails while any writer holds the file and is not disturbed by Vector's own handle;
    5. the files sink is the one of point 7, written by the agent;

    and the check and the delete are made safe against a writer that opens the file in between: on Windows the agent opens the file exclusively (no sharing), checks size and change time through that handle and deletes through it; on Linux it renames the file to a hidden name in the same folder (a writer that opens the old path afterwards creates a new file), checks again that no process holds it and that size and change time are unchanged, then unlinks it, or renames it back if the check fails. Step 5 tests this with a writer that reopens the file during the check. The file is older than the retention by then, so a writer reopening it is itself rare.
11. **The agent depends on Vector's internal checkpoint format and fingerprint** (CRC-64/ECMA-182 of the first line, newline included). The Vector version is pinned in the agent's bundle, and the bundle tests check the agent's fingerprint against checkpoints written by that Vector. A Vector update repeats the test.
12. **Repeated first lines.** With the default fingerprint, Vector reads only one of several files that start with the same line (a fixed banner, a CSV header). The agent reports such files as a state of their source. A source can be set to fingerprint more lines or to skip a header, and the agent then hashes the same bytes.

### The host configuration

13. **One configuration file per log source in a watched directory.** An added, changed or removed file takes effect in about a second without a restart, and read positions are kept. An invalid file is refused and the last good configuration keeps running, but **Vector does not start at all while an invalid file is in the directory**. So the agent writes a file to a staging copy, runs `vector validate --no-environment` on the base and the staging copy, and only then renames the file into place; afterwards it checks that Vector reloaded.
14. **No environment interpolation.** Vector 0.63 leaves `${VAR}` as text unless started with `--dangerously-allow-env-var-interpolation` (on Windows a path with `${VAR}` silently matches nothing). The agent writes absolute paths and the server address into the files. The access key is kept in a file that only the service can read and referenced through Vector's `file` secret backend; a key rotation rewrites that file and triggers a reload.
15. **No parsing on the host.** The base host configuration derives `application` and `log` from the path under the conventional root, joins multi-line records with one generic rule (not tried in step 0), and does nothing else. The trailing carriage return of Windows lines is removed at the intake.
16. **A Windows Event Log channel may be in only one source.** A source may list several channels; the agent merges sources that name the same channel. The source works without admin rights for readable channels and is still marked beta by Vector.
17. **How Vector runs.**
    - Windows: the agent ships the official zip (about 53 MB; the MSI installs no service and adds nothing), registers `vector.exe --config-dir <dir> --watch-config` as a service itself (auto start, restart on failure, LocalSystem), as it registers itself. Vector's own `service install` leaves out `--watch-config` and starts manually. Not yet run as a service; step 5 verifies it.
    - Linux, proposed for step 5: a host process under systemd, installed by the Linux agent's package. It sees the real paths and host name, the agent can scan `/proc`, and journald needs no extra mounts. Running in a container was verified and works; a host process was not run, and step 5 verifies it.
    - Both: Vector's data directory (read positions and the container buffer) is kept across Vector and agent updates and never cleaned (a rule for the agent). Losing it re-sends every file still on the host (duplicates, no loss) and loses the container lines in its buffer.
18. **Containers.** Lines are complete while Vector runs, including containers that live about a second. What a container prints while Vector is stopped or restarting is not read later, and the last line of every container is delivered twice. The intake is to drop the repeat by container, time and text (not tried in step 0). Reading Docker's own log files instead would close the gap; it was not tried.

### Reading

19. **Read gate:** Caddy `forward_auth` to the app, which answers with the tenant and the mandatory filter (`product` is one of the reader's log names; none for administrators). Caddy removes the client's `extra_filters` and `extra_stream_filters` and adds the forced one; VictoriaLogs joins a client's own extra filter with AND. Only the query endpoints and the web UI are routed; everything else under the prefix is 404. The filter held against every attempt to widen it: `OR`, `NOT`, `union`, `join` and `in(...)` subqueries, every select endpoint including `tail`, client tenant headers, forged gate headers, path tricks.
20. **Limits:** a query is capped by `-search.maxQueryLen` (16 KB by default, about 700 log names in a filter). The bundled store must raise it and set query duration and concurrency limits, because a reader can run very heavy queries (step 1 chooses the values).
21. **The web UI** of each storage class is served under the HSM address at `/logs/<class>/` (bundled: `-http.pathPrefix`; existing: a path strip in Caddy). It takes the tenant from its URL; VictoriaLogs answers with the tenant it served and the UI follows it. The gate accepts a requested tenant when the reader has products there and answers `/select/tenant_ids` with the reader's own tenants.

### The store

22. **Retention is per instance and needs a restart**, as planned; a day can also be dropped at runtime by detaching its partition. A storage class stays a deployment setting.
23. **Backup** uses VictoriaLogs partition snapshots: they were consistent (a row written after the snapshot was absent; all 1 M rows restored) and took under a second.
24. **Delete by filter** is an asynchronous rewrite: 1.1 s for 333 k rows in the test, other products untouched.

## Consequences

- The host side needs no change in any application and no code that reads files. What the agent gains is a small, testable deletion rule over Vector's state, and the coupling to Vector's checkpoint format that point 11 contains.
- A file that never reaches the server is never deleted. A host whose shipping is broken keeps its files and raises the lag alert instead of losing data.
- Container output loses what is printed while Vector is down. Reading Docker's own log files with the file source and acknowledgements would close the gap; it is not in the first delivery.
- **Measured costs** (1.006 GiB of real lines, about 1.15 KB each):
  - Disk: about 88 MB (84 MiB) per GiB of raw input in one fresh 15-minute part; about 38 MB per GiB in the settled daily partitions of a running store (30 days, 1.26 B rows, 18.7 bytes a row). Plan for 40–90 MB per GiB.
  - At 20 000 lines/s: the intake about 0.15 of a core and 320 MiB; VictoriaLogs about 0.25 of a core and 0.6–0.8 GiB. A store taking about 900 lines/s on average needs far less.
  - With acknowledgements a sender needs parallel requests; one sender in sequence reached about 90 lines/s.
- **Credentials are masked at the intake, not on the host.** A host configuration in use today masks credentials (FIX logon passwords, API keys and signatures echoed in requests) before the lines leave the host; the application writes them to its files in clear. With no parsing on the host, the same masking becomes a rule of the product type at the intake (owner, 2026-12-05). It runs before the intake's disk buffer, so an unmasked credential travels only over TLS and exists at the server only in the intake's memory. A default log-based sensor counts lines that still look like credentials after the rules (initiative, decision 20). A host whose configuration masks credentials moves to the standard configuration only after its masking rules are active at the intake.
- The configurations in use today are the first parsing rules: one reads a log file and its rotated copies, joins records by a leading timestamp and splits an NLog layout into time, thread, level, logger, message and trace; another sets `product`, `module`, `kind`, `instance` and `ip` per source family and parses several trading-protocol formats. A host moves to the standard configuration only when the intake produces the same stream fields for it.

## Alternatives Considered

- **Vector's own removal (`remove_after_secs`), switched off by the agent while delivery is unhealthy**: loses lines in the window before the agent reacts, from files still held by their writer and from files whose first line repeats; see points 9 and 10.
- **A disk buffer for files on the host**: the read position then means "in the buffer", not "delivered", and the deletion rule would delete lines the server never had.
- **The intake acknowledges only after the store accepted**: duplicates during outages longer than the host's timeout, loss with a fast-failing intake, and a store's 200 is not durable at once.
- **gRPC `vector` sink to `vector` source**: no way to send the key; drops data on a refusal.
- **A templated tenant header at the intake**: needs a setting Vector calls dangerous; one sink per tenant does the same.
- **Environment variables in the host configuration**: off by default, fail silently on Windows, need a restart to change.

## References

- Epic #2034, step 0 #2035; plan `docs/initiatives/product-logs.md`.
- Prototype findings: `docs/initiatives/product-logs-prototype/host-linux.md`, `host-windows.md`, `server.md`, `existing-store.md`; code on the branches `prototype/2035-*`.
- Vector: https://vector.dev/docs/ (file, docker_logs, windows_event_log, http, http_server sources and sinks; secrets; `validate`).
- VictoriaLogs: https://docs.victoriametrics.com/victorialogs/ (data ingestion, querying with `extra_filters`, multitenancy, retention, partitions and snapshots, delete).
- ADR-0021 (tables), ADR-0022 (large files).
