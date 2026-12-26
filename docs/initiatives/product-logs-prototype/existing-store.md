# Product logs, step 0 (#2035): logs that already exist, and measurements — findings

> Findings of the step-0 survey, kept as evidence for ADR-0026. Read-only queries against two running VictoriaLogs servers (v1.53.0), read-only reading of the Vector configurations that ship to them, and a local measurement. Names of servers, products and hosts are left out; values are described by their role.

## 1. Which field names the product, per tenant (last 24 h)

Two tenants held data.

**Tenant A — applications' logs, 76.0 M lines**

- Stream fields: `instance, ip, product, module, kind`.
- `product` names the product on 100% of lines (0 lines empty). Three values: two products (72.0 M and 4.07 M lines) and one value used for Windows events of the hosts (1 867 lines), which is not a product.
- `module` is the application, `kind` the log type.
- The host is in three fields: `instance` (stream field, a logical machine name set by hand or from a host-name map in the shipper's configuration), `ip` (stream field), `host` (ordinary field, the computer name, 100% of lines).
- Other fields are produced by parsing on the hosts (level, file, thread, logger, type, protocol fields, counters, event-log fields, database fields).

**Tenant B — the HSM server's own log, 14.7 M lines (and 3.0 M lines on a second server)**

- Stream fields: `logger`, plus `env` on one server.
- **No field names a product, a service or a host**: 100% of lines carry none; the tenant (and `env`) is the only identity.
- Fields: `level, logger, file, thread, trace` (`trace` on 54% of lines on one server).

Consequence: an existing tenant can already carry the name field (`product`) as a stream field; another carries none. If the intake added a stream field to a tenant whose lines do not have it, every existing stream would split from its new lines (VictoriaLogs identifies a stream by its stream fields), so in an existing tenant the intake keeps that tenant's stream fields.

## 2. Vector configurations in use

**HSM server shipper** (the same on two servers; one of them was not running):

- `file` source: the server's log file and its rotated archives; read from the beginning, files older than 7 days ignored, lines up to 1 MiB, oldest first.
- Multi-line records joined: a record starts at a line beginning with a timestamp (`yyyy-MM-dd HH:mm:ss.ffff|`).
- One remap: a regex splits the NLog layout into time, thread, level, logger, message, trace; a line that does not match gets level `UNKNOWN`; host, message, timestamp and source type removed.
- `http` sink to the store's JSON-lines endpoint with stream field `logger`, gzip, basic auth from a secrets directory, batches of 1000 events or 2 s, a 1 GiB disk buffer that blocks when full; the tenant is forced by the store's proxy from the login (one copy sends tenant headers itself).
- A second sink sends Vector's own metrics to a metrics store.

**Applications' shipper (tenant A)**, one configuration for every Windows host:

- About 15 `file` sources (application logs of several kinds, a reverse proxy, a database, a TLS tunnel) and a `windows_event_log` source for System and Application.
- One remap per source family: `product` set as a constant; `module` from the folder or service name; `kind` from the file or log type; `instance` and `ip` from environment variables or a host-name map in the file; per-format parsing (a trading protocol, counters, quotes); **passwords masked on the host**.
- `http` sink with stream fields `instance, ip, product, module, kind`, tenant headers, gzip, batches of 1000 events or 2 s, a 1 GiB disk buffer that blocks when full, plus a metrics sink.

What a standard configuration must reproduce for old and new lines of a log to be one stream: exactly the stream fields of the tenant with the same values (for tenant A the `product` values become log names of HSM products; `instance` keeps its logical names).

## 3. Disk use of a running store

Read from `/metrics` and `/flags` of the store holding tenants A and B:

- Retention 30 days, 26 daily partitions; 23.46 GB on disk for 1.256 B rows: about 0.9 GB a day, about **18.7 bytes a row**.
- 616.5 GB of raw input: compression about 26×, about **38 MB of disk per GiB of raw input** in settled daily partitions.
- Rows a day: tenant A 7.5–81 M (about 70 M now), tenant B 0.4–27 M; average about 880 lines/s, the busiest hour about 1 900 lines/s.

## 4. Local measurement

- Versions: `victoriametrics/victoria-logs:v1.55.0`, `timberio/vector:0.63.0-debian`.
- Sample: 15 minutes of tenant A, 942 554 lines, 1 080 246 210 bytes (1.006 GiB) of JSON lines, about 1.15 KB a line. Deleted after the measurement.
- Chain: a replayer → intake Vector (`http_server` with acknowledgements → a remap → `http` sink to the JSON-lines endpoint, same stream fields, batches of 1000 or 1 s) → VictoriaLogs. All lines arrived, no errors.

**Disk:** 90.7 MB after a flush and a forced merge: about **84 MiB (88 MB) per GiB of raw input** for one fresh 15-minute part (11.9×, 96 bytes a row). Settled daily partitions of the running store reach about 38 MB per GiB (section 3).

**CPU and memory** (`docker stats`, 100% = one core, 120 s per rate, 32 parallel senders; other prototype stacks ran on the same 24-core machine, so CPU is approximate):

| lines/s | intake CPU mean / p95 | intake memory | VictoriaLogs CPU mean / p95 | VictoriaLogs memory mean / max | mean request latency |
|---|---|---|---|---|---|
| idle | 0% | 171 MiB | 0% | 8 MiB | – |
| 1 000 | 1.1% / 1.4% | 241 MiB | 1.7% / 4.2% | 134 / 259 MiB | 458 ms (waits for the 1 s batch) |
| 5 000 | 2.5% / 4.4% | 254 MiB | 4.2% / 10.5% | 244 / 560 MiB | 58 ms |
| 20 000 | 14.3% / 16.6% | 319 MiB | 24.9% / 34.1% | 626 / 763 MiB | 13 ms |
| burst ~94 000 | ~300% peak | 483 MiB | ~430% peak | 846 MiB | 25 ms |

With acknowledgements a sender needs parallel requests: one sender posting in sequence waits for the sink's batch (about 1 s) and reached only 92 lines/s.
