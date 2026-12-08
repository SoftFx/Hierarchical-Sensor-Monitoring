# Feature: Product logs: the store connection

> Owner: server | Last reviewed: 2026-12-05 | Canonical: yes
> Scope: where product logs are stored and how HSM reaches the store (#2036, step 1 of epic #2034, ADR-0026 points 5, 6, 20, 23, 24): the `LogStore` settings section, the write and read addresses, logins and tenants of each storage class, the bundled store in compose (VictoriaLogs per class behind HSM's Caddy), and the read client (health, the names found, the store's drop counters). The log model that uses it is `aicontext/features/server/product-logs/feature.md` (#2037); the plan is `docs/initiatives/product-logs.md`.

---

## Overview

HSM does not carry log lines (ADR-0026, point 4): Vector on each host sends them straight to VictoriaLogs. HSM knows the store for two reasons: to tell the hosts where and with which login to write (step 3 composes it into the host configuration), and to read the store itself (the names found, health, what the store dropped). This feature is that knowledge and the read client.

Off by default. A server without the `LogStore` section, or with `"Mode": "Off"`, has no store: every log feature is off, no request is made, and the bundled compose services do not run. That is also the state of every server before this feature.

## Settings: the `LogStore` section of `Config/appsettings.json`

`Mode`: `Off` (default), `Existing` or `Bundled`. The section never holds a password: a login names a file in `Config/LogStoreSecrets/` (`LogStoreSecretFolder`: a name is letters, digits, `_` and `-`, so no path can be formed; trailing whitespace of the file is dropped).

### Existing: a VictoriaLogs that already runs elsewhere

```json
"LogStore": {
  "Mode": "Existing",
  "Existing": {
    "AllowUntrustedCertificate": false,
    "Classes": [
      {
        "Name": "short",
        "WriteUrl": "https://logs.example.com",
        "ReadUrl": "",
        "QueryUrl": "https://logs.example.com/short",
        "UiUrl": "",
        "NameField": "product",
        "Retention": "60d",
        "Write": { "User": "hsm-writer", "PasswordSecret": "short-write" },
        "Read": { "User": "hsm-reader", "PasswordSecret": "short-read" },
        "Delete": { "User": "hsm-deleter", "PasswordSecret": "short-delete" },
        "Tenants": [
          { "AccountId": 0, "ProjectId": 0, "StreamFields": "product,host,module,kind" },
          { "AccountId": 7, "ProjectId": 0, "StreamFields": "service",
            "Write": { "User": "tenant-7", "PasswordSecret": "short-write-7" } }
        ]
      }
    ]
  }
}
```

- A class is a store address: `WriteUrl` is where hosts post (`/insert/jsonline` is appended), `ReadUrl` where HSM reads (empty: `WriteUrl`). Both are absolute http(s) addresses with an optional path prefix, no query and no login.
- `QueryUrl` and `UiUrl` (#2042) are what readers outside HSM are given in the log catalog (`aicontext/features/server/log-catalog/feature.md`): `QueryUrl` the address they query (empty: `ReadUrl`, which is often an address inside HSM's network; neither set: no address is published, never `WriteUrl`), `UiUrl` the store's web UI for a person (empty: none). Both are absolute http(s) addresses without a query; an address with a user part is never shown to readers. The bundled store has neither: it is read from outside only through HSM's read gate (#2039, `aicontext/features/server/log-read-gate/feature.md`), which the catalog gives instead.
- Its proxy decides who may write which tenant. The settings model that as class → tenants → write login: a tenant's `Write`/`Read`/`Delete` replace the class's (`Delete`, optional since step 8.7 of #2043: the login HSM deletes by filter with; without it the class or tenant cannot be deleted from), so a proxy that chooses the tenant by login is described with one write login per tenant (ADR-0026, point 24). An agent receives only the logins of its folder's tenant (step 3).
- `StreamFields` (comma-separated) are exactly the stream fields the tenant's lines already use (ADR-0026, point 2); `NameField` holds the log name (point 1). A `StreamFields` that lists both `application` and `log` and neither `module` nor `kind` (the stamped fields before #2118) is rewritten at startup to `module` and `kind` in place, kept by the settings resave, with a startup warning naming the change; any other list is left as set.
- `Retention` as the store's `-retentionPeriod` (`60d`, `1y`, `4w`; a bare number counts months): agents keep a file that was not delivered that long (the delivery-bound retention). Empty or unreadable: unknown (an unreadable value is a startup warning, not an error).
- The hosts' sinks to an existing store send compressed bodies (zstd; ADR-0026, point 5). That is the host configuration's business (step 3); nothing of it is configured here.
- `AllowUntrustedCertificate`: HSM's reads skip certificate verification (a store with its own CA). The hosts' setting is their own.

### Bundled: VictoriaLogs in the HSM compose deployment

```json
"LogStore": { "Mode": "Bundled", "Bundled": { "Classes": "short,long", "Tenants": "0:0", "PublicUrl": "" } }
```

Plus two lines in `.env` (`aicontext/architecture/docker.md`, "Product logs"): `COMPOSE_PROFILES=product-logs` starts the stores, `HSM_LOGS_MODE=bundled` switches HSM and its Caddy to them. Compose passes `HSM_LOGS_MODE` to both, so they cannot disagree: `Mode = Bundled` without it is an error (logs off), and Caddy opens no write route without it, whatever login files are left in the folder (turning the store off closes the routes instead of leaving them open, or answering 502 under `/logs/<class>/` once the store is gone). `HSM_LOGS_MODE=bundled` with another `Mode` is a startup warning. For each class and tenant:

| | |
|---|---|
| Write address | `https://<HSM_DOMAIN>/logs/<class>` (`PublicUrl` replaces `https://<HSM_DOMAIN>`) |
| Write login | user `tenant-<account>-<project>`, password in `Config/LogStoreSecrets/logs-<class>-<account>-<project>` (`LogStoreConfig.BundledWriteLogin`) |
| Read address | `http://logs-<class>:9428/logs/<class>`, inside the compose network, no login; also where HSM deletes (the stores run with `-delete.enable`; Caddy answers 404 to `/logs/<class>/delete/*`, step 8.7) |
| Stream fields, name field | `product,host,module,kind`; `product` |
| Retention | `HSM_LOGS_<CLASS>_RETENTION` (compose passes the short and long values to the app as well as to the stores); without it 60d for `short`, 365d for `long` |
| Disk cap | `HSM_LOGS_<CLASS>_MAX_DISK` (the store's `-retention.maxDiskSpaceUsageBytes`; compose passes it to the app too, #2043); without it 50GiB. The app only shows it (`LogStoreTarget.MaxDisk`, `GET /api/v1/logs/store`): a value that is not a size (bytes, or a number with `KB`…`PB` or `KiB`…`PiB`) is a startup warning, without the value, and shown as unknown; logs stay on. An existing store's disk cap is unknown |

- **HSM creates the write logins** at startup, before it listens (`LogStoreStartup.Prepare`): a missing file gets 24 random bytes, base64url, mode 0600 on Linux, written through a temporary file and moved without overwrite, so a file the operator wrote is kept. Each creation is logged with the advice to restart Caddy.
- **HSM's Caddy is the write gate** (`caddy/Caddyfile`, snippet `hsm-logs-write`): the entrypoint reads `Config/LogStoreSecrets` (mounted read-only), hashes each `logs-<class>-<a>-<p>` with bcrypt (cost 8: the passwords are long and random) into the basic-auth accounts of the class and maps each user to its tenant. The route of a class admits only `POST /logs/<class>/insert/jsonline` (every other path under `/logs/<class>/` answers 404), checks the login, **sets `AccountID`/`ProjectID` to the login's tenant** (a host's own headers or query arguments are replaced or ignored, so a login of tenant A cannot write into tenant B), **sets the query arguments `_stream_fields=product,host,module,kind`, `_msg_field=message`, `_time_field=timestamp`** and removes the `VL-Stream-Fields`, `VL-Msg-Field` and `VL-Time-Field` headers (the bundled store's fields are fixed, ADR-0026 point 2: a host that names none still writes `product` as a stream field the name listing reads, and no host makes a field of its choice a stream field), drops the query argument `extra_fields` and the `VL-Extra-Fields` and `Authorization` headers, and has no body limit (a host's batch is up to 1 MB, a single event may be larger: ADR-0026, point 6). A class without login files, and every class unless `HSM_LOGS_MODE=bundled`, has no route at all (`hsm-logs-off`): its path goes to the app like any other. Another value of `HSM_LOGS_MODE` is logged by the entrypoint and keeps the routes off; Caddy still starts, because it fronts the whole server.
- **HSM's Caddy is also the read route** of every class that has a write route (#2039, `aicontext/features/server/log-read-gate/feature.md`): the query endpoints and vmui under `/logs/<class>/select/`, for the readers the app's read gate (`GET /logs-gate`) lets in, with the gate's tenant and filter forced into every request. Readers never get a login of the store. A path that is not canonical (`//`, `/.`, a `%` escape) is 404 under `/logs/<class>/`, write route included.
- A login added while Caddy runs (a tenant added to `Tenants`) is loaded by `docker compose restart caddy` or the entrypoint-wrapped reload; both cut every proxied WebSocket.
- **Removing a tenant (or a class) means deleting its files** `Config/LogStoreSecrets/logs-<class>-<a>-<p>` and restarting Caddy: Caddy builds its logins from the files, not from the settings, so a tenant removed from `Tenants` keeps writing while its file is there. At each start `Prepare` warns once per such file (`LogStoreStartup.FindStaleWriteLogins`: a file named like a write login that is no configured class and tenant's); it deletes nothing.
- `Classes` may name only `short` and `long`, a subset or both: only these have a compose service `logs-<class>`, a write route in Caddy's entrypoint and a retention variable. Another name is an error (logs off).

### Validation and fallback

`LogStoreConfig.Bind` never throws and `Resolve` collects every problem; any problem switches logs off with one `Error` line at startup naming them, and the server starts. Checked: class names (`^[a-z][a-z0-9-]{0,31}$`; bundled: `short` or `long`), field names (no `=`, `}` or `,`), addresses, duplicate classes, tenants and stream fields, a `:` in a user, secret names, tenants as two uint32 numbers, an address for the bundled store. A value of the wrong type (`"Mode": "bundeld"`, `"AccountId": "x"`) cannot be bound: the section is then written back exactly as the file held it (`UnboundSection`), so `ServerConfig`'s resave on every start never replaces an operator's typo with the defaults. The binder skips a list entry it cannot convert without a word; `FindDroppedEntry` notices it, so that entry is kept too.

Downgrade: an older server does not know the section and drops it on its resave; re-enter it after upgrading again. The secret files and the store data stay.

## The read client (`ILogStoreClient`, `VictoriaLogsClient`)

A typed `HttpClient` (`AddLogStore`). Singletons hold it for the server's lifetime (`ConfiguredLogStore`, the startup check), so the factory never rotates its handler; the primary handler is a `SocketsHttpHandler` that renews its connections every 5 minutes (`LogStoreStartup.CreatePrimaryHandler`, `PooledConnectionLifetime`), so a store whose name now resolves elsewhere is found again, and `AllowUntrustedCertificate` accepts any certificate through `SslOptions.RemoteCertificateValidationCallback`. Each call has its own timeout (health 5 s, queries 30 s); answers above 8 MB are refused. The tenant goes in the `AccountID`/`ProjectID` headers, the read login as basic auth. Expected failures are a status, never an exception: `MissingSecret`, `Unreachable`, `Timeout`, `Unauthorized` (401/403), `Refused` (another 4xx: the store cannot parse the query), `Busy` (429, 503), `BadStatus`, `InvalidResponse`. No message holds a password.

- `GetHealthAsync`: bundled: `/health`, then a read of the last minute's field names (address, login and tenant together); existing: the read only (a proxy may not route `/health`).
- `GetFieldValuesAsync` / `GetNameValuesAsync`: the values of a field with their line counts (`stream_field_values` when the field is a stream field of the tenant, else `field_values`), `Truncated` when as many came back as were asked for. `GetTenantNameValuesAsync` adds up the classes of a tenant; one class that cannot be read fails the answer, so a name never looks gone because its store was away.
- `GetDropCountersAsync`: `/metrics` of the class's instance: `vl_rows_dropped_total` by `reason` and `vl_too_long_lines_skipped_total`, the lines the store answered 200 for and then dropped (ADR-0026, point 20); from the same answer (#2038) the free and total space of the data volume (`vl_free_disk_space_bytes`, `vl_total_disk_space_bytes`), what the data takes (`vl_data_size_bytes`, storage and index added up) and whether the storage turned read-only (`vl_storage_is_read_only`). Per instance, not per tenant. An existing store's proxy must let the read login reach `/metrics`.
- `QueryAsync` (#2041): a LogsQL statistics query as a POST form to `/select/logsql/query` (the query, `extra_filters` or `extra_stream_filters` with the names in scope, so a long scope is no URL), answered as NDJSON rows of text values, at most the rows asked for (`Truncated` past them), with the caller's timeout. Used by the sensors from logs (`aicontext/features/server/log-sensors/feature.md`) and their dry run.
- The delete client (`ILogStoreDeleteClient`, the same class, step 8.7 of #2043): `StartDeleteAsync` posts the form `filter` to `/delete/run_task` in the target's tenant and answers the task id; `GetDeleteTasksAsync` reads `/delete/active_tasks` (every tenant's tasks with their tenants, normalized filter and start time: the store does not scope it by tenant); `StopDeleteAsync` posts `/delete/stop_task?task_id=` (digits only, checked before any request). An existing store is called with the class's or tenant's optional `Delete` login (`LogStoreTarget.Delete`; `CanDelete` is true for the bundled store or with that login); the bundled store at the read address with no login. What deletes and who may is in `aicontext/features/server/log-administration/feature.md` ("The Deletion tab").
- `GetStreamsAsync` (#2042): `/select/logsql/streams` with the query `*` over a time range, the streams of the tenant with their line counts (`hits`), each stream's `{field="value",...}` parsed into its fields (Go's quoting, as VictoriaLogs writes it; a stream that does not parse is skipped); `Truncated` when as many came back as were asked for.

At startup, with a store configured, `LogStoreStartupCheck` reports each class and tenant once after 10 s: reachable or why not, latency, drops so far.

### Diagnostic sensors (#2038)

With a store configured, `LogStoreSensorsService` samples each class's instance every 5 minutes (first after a minute), through the first tenant of the class and its read login, into the self-monitoring product (`LogStoreSensors`, created on a class's first sample). Each class's last sample is also kept in memory by `LogStoreUsage` for the Store tab of the administration page and `logs/store` (`disk`; a failure by its status only; `aicontext/features/server/log-administration/feature.md`):

| Sensor | Value | Status and alert |
|---|---|---|
| `Log store/<class>/Available` | Bool; the comment is the latency or why not | Error while the instance does not answer, its drop counters cannot be read (drops would be silent), its `/metrics` has none, or its storage is read-only; alert on the change to Error |
| `Log store/<class>/Dropped lines` | Int: every `vl_rows_dropped_total` reason plus `vl_too_long_lines_skipped_total`, since the store started; the comment names the reasons above 0 | Error, with an alert, in the sample in which it grew; a restarted store counts from 0, so a count below the last sample is Error when above 0 (a drop since the restart) and Ok at 0; the first sample after the server started is the baseline, Ok (its drops may predate the start and are shown in the value and comment, not raised again; the last count is not persisted) |
| `Log store/<class>/Free disk` | Double, GB; the comment gives the volume's size | — |
| `Log store/<class>/Stored` | Double, GB | — |

A class that fails is logged and the next one is sampled. The values go through the self-monitoring collector, like the server's other sensors.

### Sensors from logs (#2041)

With a store configured, `LogSensorsService` reads statistics of every class and tenant every minute (streams every 5 minutes, the credentials check every 15 over the last hour, the log-based sensors of the product types on their own periods) and posts them into the products' `.logs` sensors, with its own self-monitoring under `Log store/Sensors from logs`. Tuned by the optional `LogStore:Sensors` keys; a key out of range is warned and the defaults run, logs stay on. See `aicontext/features/server/log-sensors/feature.md`.

### The observed streams (#2042)

`LogStreamInventory` keeps what the log catalog shows as observed: with a store configured, `LogStreamInventoryService` (a hosted service; first after a minute, then hourly) reads the streams of the last 7 days of every class and tenant (`GetStreamsAsync`, at most 10 000 streams each) and groups them by (name, module, kind), the hosts' lines added up. A class and tenant that fails keeps its last read (and the time of it); one that fails before any read is listed as unavailable with the status only (`the streams could not be read (<status>)`, never the message, which may hold an address), so the catalog tells "not read yet" from "the store refuses the read"; when none answers the last snapshot is kept whole. A tenant whose stream fields lack the name field, `module` or `kind` cannot tell logs apart from its streams: it is marked unavailable and not asked. The inventory keeps the values as the store has them; the catalog shows only names that are plain names.

### What the log model reads (#2037)

`ConfiguredLogStore` implements the log model's `ILogStoreSettings` and `ILogStoreNameSource` by forwarding to `LogStoreOptions` and the client: `DefaultTenant` (the first tenant), `StorageClasses` (the classes in the order of the settings), `DefaultClass` (the first class), `RetentionOf(class)`, `Tenants`, `IsConfigured` (logs on). `GetNameValuesAsync(tenant, window)` is `GetTenantNameValuesAsync` over the last `window`, at most `NameLimit` (10 000) names per class (more is logged as cut off); a failed read is a `LogStoreUnavailableException` with the status, which the hourly listing logs before going on with the next tenant. `AddProductLogs` registers one instance for both interfaces when the `LogStore` section turns logs on, otherwise `UnconfiguredLogStore` as before.

## Tests

- `src/tests/HSMServer.Core.Tests/LogStore/`: `LogStoreConfigTests` (defaults, existing and bundled targets, one login per class and tenant, retention, the disk cap of a bundled class (the compose variable and default, the sizes the store takes, a value that is no size warned and unknown, unknown for an existing store), every validation error, an address with a login refused without quoting it, the unbound section written back; `QueryUrl` and `UiUrl`: fallback, validation, a user part), `VictoriaLogsClientTests` (requests, headers, login, statuses, size limit, timeouts, drop counter and disk parsing, the tenant's names over its classes, the streams and their Go-quoted fields), `LogStoreSensorsTests` (each class sampled once through its first tenant; nothing with the store off; dropped lines Error with an alert when grown, the first sample as an Ok baseline, a restarted store at 0 (Ok) and above 0 (Error); unavailable when the store does not answer, its counters cannot be read or are missing, or its storage is read-only; the disk), `LogStoreSecretFolderTests` (names, trimming, generation, mode 0600), `LogStoreRetentionTests`, `LogStoreStartupTests` (the login files of removed tenants and classes, the connection handler), `ConfiguredLogStoreTests` (the forwarding, the window, a failure as an exception). `LogStreamInventoryTests` (grouping by name, module and kind; each class under its own name field; a failure keeps the last read, per class and whole; a throwing client; a tenant whose stream fields cannot tell logs apart is not asked; truncation). `ProductLogsApiControllerTests`: the hourly listing attaches the store's names read through the adapter and the real client; `AddApplicationServices` resolves the adapter when logs are on and `UnconfiguredLogStore` otherwise.
- `caddy/test.sh`: without logins the adapted configuration has no log route; with logins but `HSM_LOGS_MODE` unset, empty, `off` or anything else, none either; with logins and `bundled` exactly the gate above on both sites, bad file names and empty files skipped, no password in the configuration; the read route is in `aicontext/features/server/log-read-gate/tests.md`.
- `caddy/test-log-store.sh`: the real `docker-compose.yml` with the profile, the Caddy image under test, the stores and a stub app: a line posted with the login is found in its tenant; no login, a wrong password, another tenant's password and an unknown user get 401; forged tenant headers or query arguments lose in both directions; `extra_fields` and `VL-Extra-Fields` are dropped; a line posted without `_stream_fields`, and one naming other stream, message and time fields in the query and the headers, both land with the fixed fields (their products are `stream_field_values` of `product`, the host's field is no stream field, the message is found by word); a batch above 1 MB passes whole; GET, metrics, health and other insert APIs answer 404, select with a write login 401 (the read gate knows no write login); the class without logins falls through to the app; the drop counters are on `/metrics`; with `HSM_LOGS_MODE` then removed and Caddy recreated (store running, login files present) the write path goes to the app and nothing reaches the store.
