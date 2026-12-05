# Product logs (#2034): delivery from a host straight to the store — findings

> Findings of the direct-delivery prototype, kept as evidence for ADR-0026. The prototype itself (compose files, configurations, scripts and the raw outputs named below as `results/*.txt`) is not in the repository; it is on the branch `prototype/2034-direct-to-store`, folder `prototypes/product-logs/direct/`.


Throw-away prototype, not for merge. A host Vector posts newline-delimited JSON straight to the store's proxy, which checks a login and forces the tenant from it. Every verdict comes from a real run; raw output is in `results/*.txt`.

**Versions:** Vector 0.63.0 (`timberio/vector:0.63.0-debian`); VictoriaLogs v1.55.0 with `-retentionPeriod=30d -futureRetention=2d -inmemoryDataFlushInterval=1s`; Caddy 2.11.4 with `basic_auth` and the tenant (`AccountID`, `ProjectID`) forced from the login.

**Host sink under test** (`vector/sinks/90-sink-store.yaml`): `http`, `json` codec, `newline_delimited` framing, zstd, acknowledgements, memory buffer of 1000 events with `when_full: block`, batches of at most 1 000 000 bytes or 1000 events or 1 s, `retry_strategy: {type: all}`, basic auth, uri `/insert/jsonline?_stream_fields=product,application,log,host&_msg_field=message&_time_field=timestamp`.

## Q1. Delivery — the read position moves only after the store's 2xx; at-least-once

`results/q1_delivery.txt`, `results/q1_delivery_one_stack.txt`

- Store stopped (the proxy answers 502), proxy down, a wrong password on the store side (401), each with a Vector restart during the failure: 60 of 60 lines, 0 missing, 0 duplicates. The file's checkpoint stayed at the last acknowledged position throughout. Recovery needed nothing.
- **A changed sink does not reload while it is retrying.** A configuration change to a sink with a request in retry logs `Reloading running topology` and never `Vector has reloaded`, until Vector is restarted. After the restart all lines arrive (60 of 60).
- Store hung longer than the request timeout (VictoriaLogs paused 45 s, timeout 30 s): the lines were stored 3 times. Delivery is at-least-once; duplicates come only from timeouts against a stalled store. A request timeout of 60–120 s makes them rarer.

## Q2. What the store answers with a 4xx, and what it drops with a 200

`results/q2_insert_probes.txt`, `results/q2_vector_4xx.txt`, `results/q2_vl_help.txt`

**Whole request refused by `/insert/jsonline`:**

- 400: an `AccountID` or `ProjectID` that is not a uint32; `_stream_fields` containing `=` or `}`; `extra_fields` without `=`; a bad `debug` value; an unknown `Content-Encoding`; ingestion switched off (`-insert.disable`).
- 405: a method other than POST. 429: storage read-only (disk full). 503: the concurrency limit reached.
- From the proxy: 401 (login), 404 (path not routed), 413 (body over its limit).

**Line level:**

- 400 only when **every** line of the request is bad: invalid JSON, not an object, a time that does not parse. A mixed batch gets 200 and its bad lines are dropped without a word.
- No request size limit: a 64 MiB body was accepted.
- Dropped silently with a 200: a line over 256 KiB, a line with more than 1000 fields, a time older than the retention or later than `-futureRetention`, `debug=1`, the form content type, a zstd header on a body that is not zstd.

**What that does to a host with `retry_strategy: all`:**

- A request whose only line has a time that does not parse is refused for ever and blocks the whole sink: lines of other files did not get through (0 of 3) until Vector was restarted.
- A proxy body limit below the batch size: 413 for ever, while VictoriaLogs had already kept a prefix of each attempt — 545 duplicate lines in 15 s.
- An event larger than `batch.max_bytes` is sent alone, not dropped.

## Q3. Silent drops on the host and in the store; the guard

`results/q3_silent_drops.txt`, `results/q3_silent_drops_first.txt`, `results/q3b_overlong.txt`, `results/q3c_repeat.txt`

- The file source **discards**, not truncates, a line over `max_line_bytes`. Usually it logs and counts it; once it did so silently (a 5 MB line, a 4 MiB limit, after many preceding lines). So `max_line_bytes` is kept high (4 MiB) and a guard transform cuts the line.
- Without a guard, 4 of 13 test lines were lost while the checkpoint said they were delivered.
- **The guard** (`vector/guard/80-guard.yaml`), the last transform before the sink, after the rules:
  - time: a line whose time is missing, does not parse, is more than 29 days old or more than 1 day ahead (store: retention 30 days, `futureRetention` 2 days) gets the time it was read, with `time_adjusted=true` and its own time in `original_time` (ADR-0026 point 9 later moved the back edge to half the class's retention, because a line can wait in retry during an outage; this run used 29 days);
  - size: every event is measured as `length(encode_json(.))`. Above 245 760 bytes (240 KiB) it keeps the base fields, and the rest becomes `message` cut to 32 768 characters, with `truncated=true` and `original_bytes`. Measuring `message` alone missed a parsed line whose size was in other fields;
  - a JSON parse that would give more than 500 fields keeps the line as text (`parse_skipped`), below the store's 1000.
- With the guard every drop counter of the store stayed at 0.

## Q4. Stream fields and tenant

`results/q4_streams_tenant.txt`

- The stream `{application, host, log, product}` is the same whether the fields are named in query arguments or in `VL-*` headers. The stream id stayed the same across a Vector restart and a rewrite of the rules.
- A tenant forced by the proxy from the login always wins over tenant headers or arguments sent by the host.
- `host` is a claim of the host unless the proxy forces it: remove the `extra_fields` query argument and set `VL-Extra-Fields: host=<login>`, which needs a login per host (`caddy/Caddyfile.force`). `product` is always a claim of the host when one login serves several products.

## Q5. Cost of Vector on the host

`results/q5_summary.txt`, `results/q5_summary_cpus2.txt`, `results/q56_cpus.txt`, `results/q5_load_*.txt`

Lines of about 1 KB, 120 s per rate, CPU in % of one core. "Base" reads and sends; "rules" adds masking and parsing; "guard" adds the guard. Every line written was delivered, no lag left.

| Visible CPUs | Variant | 1 000 lines/s | 5 000 lines/s | 20 000 lines/s | Memory |
|---|---|---|---|---|---|
| 24 | base | 6.3 % | 11.1 % | 31.4 % | 270–600 MiB |
| 24 | rules | 7.4 % | 16.8 % | 51.6 % | |
| 24 | guard | 9.0 % | 19.3 % | 58.8 % | |
| 2 (cpuset) | base | 3.8 % | — | 19.1 % | 96–126 MiB average, peak about 200 MiB |
| 2 (cpuset) | rules | — | 11.7 % | — | |
| 2 (cpuset) | guard | — | — | 40.0 % | |

- Rules cost about 1 % of a core per 1000 lines/s; the guard about 0.35 % more.
- Memory follows the CPUs Vector sees: an idle Vector with 20 sources held 505 MiB on 24 CPUs and 152 MiB on 2. So Vector runs with `--threads 2`.

## Q6. Cost of `vector validate` and `vector test`

`results/q6_validate.txt`, `results/q56_cpus.txt`

- `vector validate --no-environment`: 0.10–0.19 s and about 100–230 MiB for 1 to 60 sources. A VRL error exits 78 in 0.135 s.
- Validating with the environment fails on a read-only data directory, so the staging check uses `--no-environment` (with `--resolve-secrets`).
- `vector test`: 0.14 s and 229 MiB for 1 source; 0.29 s and 319 MiB for 20 sources with 40 tests; 1.0 s and 537 MiB for 60. A failing test exits 78 with its message and the event.
- Cheap enough on every configuration a host receives, and on the server when an administrator saves a rule.

## Recommended settings

**Host:**

- File source: `max_line_bytes: 4194304`; no `remove_after_secs`.
- Rules first, the guard last.
- `http` sink: `json` codec, `newline_delimited`, zstd; acknowledgements; memory buffer of 1000 events, `when_full: block`; batch `max_bytes: 1000000`, `max_events: 1000`, `timeout_secs: 1`; `retry_strategy: {type: all}`; request timeout 60–120 s; basic auth from `SECRET[...]`; uri `_stream_fields=product,application,log,host&_msg_field=message&_time_field=timestamp`.
- Vector with `--threads 2`.
- Every value HSM writes into the configuration comes from a fixed alphabet: no `=`, `}` or `,` in stream-field names and tenant values.

**Store proxy:**

- Force the tenant from the login.
- No body limit below 1 MB.
- Optionally force `host` with a login per host.

## Not measured

- The size of the containers sink's disk buffer. The step-0 value stays: 1 GiB, `when_full: block`.
