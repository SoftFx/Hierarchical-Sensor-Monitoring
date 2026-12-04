# Product logs, step 0 (#2035): the server side — findings

> Findings of the step-0 prototype, kept as evidence for ADR-0026. The prototype itself (compose files, configurations, scripts and the raw outputs named below as `results/*.txt`, `scripts/`, `configs/`, `tool/`) is not in the repository; it is on the branch `prototype/2035-server`, folder `prototypes/product-logs/server/`.


Throw-away prototype, not for merge. Plan: `docs/initiatives/product-logs.md` (branch `feature/2034-product-logs`). Raw outputs: `results/*.txt`; one script per test in `tests/` (`tests/run_all.sh`).

**Versions:** `caddy:2.11.4-alpine`, `timberio/vector:0.63.0-debian`, `victoriametrics/victoria-logs:v1.55.0`, `python:3-slim` (Python 3.15.2) for the stub app.

## 1. Ingest gate — yes

- A Vector `http` sink can send the key as bearer, basic or a custom header; all three reached the stub app through Caddy `forward_auth`.
- No key 401, wrong key 401, key without the logs flag 403, app down 502; nothing stored in any of these cases.
- Spoofed headers do not survive: Caddy 2.11.4 removes a client header listed in `copy_headers` even when the app's answer leaves it out.
- The app receives the request headers, not the body.

## 2. Transport — `http` sink (NDJSON, zstd) into the intake's `http_server` source

- zstd, gzip and no compression each delivered 200 of 200 lines.
- The gRPC `vector` sink cannot carry a key (no `auth`, `request.headers` ignored): the app answered 401 and the sink dropped the data instead of retrying; over TLS it also failed with an HTTP/2 error.

## 3. Stamping — yes, with two conditions

- The intake must use `log_namespace: true`. With the default namespace a body field with the header's name wins over the header, so a sender could set its own product. With the Vector namespace a sender's `product` is overwritten.
- A tenant per line works through a templated `AccountID` header; Vector 0.63 accepts it only with `dangerously_allow_unconfined_template_resolution: true`.

## 4. Acknowledgement — partly

- An intake with end-to-end acknowledgements to the store answers only after the store took the lines (~1.3 s per request).
- Store down longer than the host's 30 s timeout: every line stored 3 times (301 rows, 101 unique).
- An intake set to give up quickly answers 400, the same status as a malformed body; the host treats 400 as final and drops the batch (100 of 100 lost).
- **What worked: a disk buffer on the intake's store sinks.** The host got 200 in 0.2 s; after a 60 s store outage plus an intake restart, 101 of 101 lines arrived, no duplicates.
- VictoriaLogs answers 200 for lines it then discards: timestamps outside the retention window, lines over 256 KiB, bodies sent with the form content type.
- A 200 is not durable at once: killing VictoriaLogs 10 s after a 200 lost all 10,000 rows; 15 s was safe; with `-inmemoryDataFlushInterval=1s` the window was ~2 s.

## 5. Read gate — the forced filter held against everything tried

- Own `extra_filters` in the URL, a POST form body or a multipart body (VictoriaLogs ANDs them with the forced one); `OR`, `NOT`, `union`, `join` (the subquery is filtered too), `in(subquery)`; every select endpoint including `tail`; tenant headers, `X-Hsm-*` headers, path traversal, `//`.
- Only the query API and vmui are routed; anything else under the prefix (`/insert`, `/delete`, `/internal`) gets 404.
- Limits: the filter is capped by `-search.maxQueryLen` (16 KB): a reader with 5001 products got 400; about 700 names fit. A reader can run very heavy queries (a `join` counted 2.27 M rows), so query limits must be set.
- What the gate depends on: the path allowlist, removing the client's `extra_filters`/`extra_stream_filters` before adding the forced one, and the app ignoring client-sent `X-Hsm-*` and tenant headers.

## 6. vmui behind the proxy — yes, checked in a browser

- `short` with `-http.pathPrefix` and `long` behind a Caddy prefix strip, at one address: both load and run queries.
- vmui takes the tenant from `accountID`/`projectID` in its URL and sends it as headers; VictoriaLogs returns the tenant it served and vmui switches to it (a reader whose only products are in tenant 7 opened vmui at 0:0 and landed on 7:0).
- Two tenants: the app accepts a requested tenant if the reader has products there and returns that tenant's filter; vmui's tenant field or a link with `accountID=` switches.
- vmui calls `/select/tenant_ids`; the gate answers it with the reader's own tenants (prototyped).
- Not checked: vmui's tenant drop-down with two tenants listed.

## 7. Store operations

- Retention cannot change without a restart (SIGHUP only flushes). A day can be dropped at runtime by detaching its partition (and re-attached).
- Backup: partition snapshots, 0.84 s to create; restore into a fresh instance gave 1 M of 1 M rows, a row written after the snapshot absent — consistent.
- Restart with 1 M rows: ~0.9 s until healthy.
- Delete by filter: 1.1 s for 333k rows, asynchronous, disk 17.4 MB → 11.8 MB, other products untouched.

## Contradictions with the initiative document

1. "The intake acknowledges after the store accepted" gives duplicates during outages, or loss with a fail-fast intake; a store's 200 is neither final nor durable. Acknowledging at the intake's disk buffer gives no loss and no duplicates.
2. Headers into fields are safe only with `log_namespace: true`.
3. Environment variables in configuration need `--dangerously-allow-env-var-interpolation` in 0.63.
4. The read filter has a size cap (16 KB by default).
5. Delete by filter was fast here (~1 s), not slow.
6. Retention needs a restart, but days can be detached at runtime.
7. The read gate must answer `/select/tenant_ids` itself.

## Not verified

A full intake disk buffer (back-pressure, which would bring duplicates back), vmui's tenant drop-down with two tenants, a slow app on the ingest gate.
