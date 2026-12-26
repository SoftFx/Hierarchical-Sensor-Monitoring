# Feature: Product logs: the read gate and vmui

> Owner: server | Last reviewed: 2026-12-11 | Canonical: yes
> Scope: who reads which product logs of the bundled store, and how (#2039, step 4 of epic #2034, ADR-0026 points 21 to 23): the app's read gate `GET /logs-gate`, Caddy's read route and vmui under `/logs/<class>/`, and the links from product and sensor pages. The plan is `docs/initiatives/product-logs.md`.

---

## Overview

The bundled store (`aicontext/features/server/log-store/feature.md`) has no logins of its own for readers. Readers reach it only through HSM's Caddy, at `https://<HSM_DOMAIN>/logs/<class>/`: the query API of VictoriaLogs (`/select/logsql/...`) and its web UI vmui (`/select/vmui/`). Before every such request Caddy asks the app (`forward_auth`) who reads; the app answers with the tenant and a **mandatory filter**, the LogsQL stream filter of the log names the reader may read. Caddy forces both into the request, whatever the client sent, and passes the request to the store. No log line and no byte of vmui passes through the app.

The reader is the one HSM already knows: the web session of a browser, or an HSM API token (`hsm_pat_`) for scripts and AI agents (`aicontext/features/server/api-tokens/feature.md`). Product and sensor pages link to vmui.

An existing store (`Mode = Existing`) keeps its own access: no gate, no read route, no link.

## Invariants

- **The filter is the gate's, whatever the client sends.** Caddy sets `extra_filters` of the URL to the gate's filter (replacing every value the client put there) and removes `extra_stream_filters` of the URL. VictoriaLogs ANDs every `extra_filters` and `extra_stream_filters` value it finds in the URL, a form body or a multipart body (`q.AddExtraFilters`), so a value the client sends in the body can only narrow the answer. The filter applies to every part of a query: subqueries of `in(...)`, `union`, `join`, `stream_context`, and `ignore_global_time_filter` do not reach past it.
- **The tenant is the gate's.** Caddy sets `AccountID`/`ProjectID` from the gate's answer; the store reads the tenant only from these headers (query arguments do not count).
- **Fail closed.** A gate answer of 2xx without an account and a project of 1 to 10 digits and a non-empty filter is 403 in Caddy: an empty `extra_filters` would be no filter at all. The gate unreachable is 502. A client's `X-Hsm-Logs-*` headers are removed before the gate is asked and never reach the store; `forward_auth` also deletes a client copy of each header it copies.
- **Only the allow-list.** GET, HEAD and POST on `/select/vmui`, `/select/vmui/*` and the 13 query endpoints `/select/logsql/{query, query_time_range, tail, hits, facets, stats_query, stats_query_range, field_names, field_values, stream_field_names, stream_field_values, stream_ids, streams}`; GET and HEAD on `/select/tenant_ids`, which the gate answers. Everything else under `/logs/<class>/` (the store's `/metrics`, `/health`, `/flags`, `/internal/*`, `/delete/*`, `/select/buildinfo`, `/select/vmalert/*`, other methods) is 404, and so is a path that is not canonical (`//`, `/.`, or any `%` escape before the query): Caddy's path matchers see a path cleaned, the store would get it as sent.
- **The store never sees the reader's credentials**: Caddy removes `Cookie` and `Authorization` before it.
- **`/logs-gate` is reachable only from Caddy.** It answers 404 unless the store is bundled and the request came from a trusted proxy (`ConnectionPeerMiddleware.CameThroughTrustedProxy`); Caddy answers 404 for `/logs-gate*` on both sites (the path matcher ignores case and decodes escapes).
- **Rights, checked on every request, nothing cached** (a role removed between two requests counts on the second):
  - an administrator reads every line of every tenant of the class, unnamed lines and the names of deleted products included, with the explicit filter `*`;
  - any other user reads the log names of the root products it sees (`User.IsProductAvailable`): each product's own name in its folder's tenant and every name of its log model (`ProductLogsService.GetReadableNames`); every viewer of a product reads all its logs;
  - a reader with no name in the class gets 403;
  - an HSM token reads as its live owner, a read-only token too; a revoked, expired or malformed token is 401 and is never replaced by the cookie; an access key is no credential here.
- **Tail** is allowed; rights are checked when it opens, and Caddy does not buffer it (`flush_interval -1`).
- **The answers of the read route**, the gate's included, carry `Cache-Control: private, no-store`, `X-Content-Type-Options: nosniff` and `Content-Security-Policy: frame-ancestors 'self'`, and no `Access-Control-*` header (the store answers CORS for any origin; vmui runs on HSM's own origin).
- No read audit in this step.

## Primary Workflows

| # | Workflow | Initiator |
|---|---|---|
| 1 | Open vmui of a class from a product or sensor page (signed in: vmui; not: the login page) | person |
| 2 | Query a class through `https://<HSM_DOMAIN>/logs/<class>/select/logsql/...` with an HSM token | script or AI agent |
| 3 | Answer `forward_auth`: tenant and filter, or 302, 401, 403, 404 | Caddy → app |
| 4 | List the reader's tenants for vmui's tenant switch (`/select/tenant_ids`) | vmui |

## API / Public Contracts

### `GET /logs-gate?class=<class>[&tenants=1]` (app; `[AllowAnonymous]`, not in the OpenAPI document)

Mapped only when `LogStore.Mode = Bundled` (`LogStoreStartup.MapLogReadGate`). The reader comes from the request Caddy forwards: an `hsm_pat_` bearer anywhere in `Authorization` (authenticated explicitly through the `HsmApiToken` scheme; the token decides alone), else the web session. The tenant asked for is the forwarded `AccountID`/`ProjectID` (vmui sends the tenant it shows); a tenant the reader has no name in, or none, gives the reader's first tenant, the store's default tenant first. Every answer has `Cache-Control: no-store`.

| Status | When | Headers |
|---|---|---|
| 200 | The reader may read the class | `X-Hsm-Logs-Account`, `X-Hsm-Logs-Project`, `X-Hsm-Logs-Filter`; with `tenants=1` also `X-Hsm-Logs-Tenants`, the JSON of `/select/tenant_ids` for the reader's tenants of the class |
| 302 | Anonymous page load (`Sec-Fetch-Mode: navigate` or `Accept` with `text/html`) | `Location: /Account/Index?ReturnUrl=<the forwarded X-Forwarded-Uri>`; a URI that is not a local path (`//`, `/\`, absolute, control characters) is left out. After a password sign-in the login page returns to a `/logs/` address (server 3.46.28, "Sign-in on the address of the link" below) and goes to `/Home` otherwise. |
| 401 | Anonymous otherwise; an HSM token that does not authenticate or whose owner is gone | `WWW-Authenticate: Bearer` |
| 403 | The reader has no name in the class (or its filter would not be printable ASCII) | — |
| 404 | Not bundled, not through a trusted proxy, `class` missing, repeated or unknown | — |

The filter is `LogsQlFilter.NameFilter` over the reader's names in the tenant: `{product in ("a","b")}`, names sorted and deduplicated, escaped as Go's `strconv` reads them (`\"`, `\\`, `\u00e9` for an e with an acute accent, `\U0001f600`), so it is printable ASCII and fits a header. 1000 names of 64 characters make about 67 KB, under the store's `-search.maxQueryLen=256KiB`.

`LegacyBearerGuardMiddleware.IsTokenRoutePath` lets an HSM token through on exactly this path (case ignored; `/logs-gate/x` and `/logs-gates` are not it), and `ApiTokenUsageMiddleware` counts it as a REST request of the token.

### Caddy's read route (`caddy/Caddyfile`, inside `hsm-logs-write`, image `hsmonitoring/hsm-caddy:2.11.4-11`)

Present for a class exactly when its write route is (`HSM_LOGS_MODE=bundled` and write logins of the class). In order: the hardening response headers (deferred); remove the client's `X-Hsm-Logs-*`; `forward_auth https://app:443` with `uri /logs-gate?class=<class>` copying the three headers (`header_up Host {hostport}`, the app's certificate not verified, as for the app upstream); 403 unless the account and project match `^[0-9]{1,10}$` and the filter is non-empty; `AccountID`/`ProjectID` from the gate; `uri query { extra_filters <filter>; -extra_stream_filters }`; remove `Cookie`, `Authorization` and `X-Hsm-Logs-*`; `reverse_proxy logs-<class>:9428 { flush_interval -1 }`. `/select/tenant_ids` asks the gate with `tenants=1` and answers `X-Hsm-Logs-Tenants` itself (`Content-Type: application/json`; 403 without it). No access log.

### Addresses

With the bundled store `ILogQueryAddresses` is `LogGateQueryAddresses` (`readPath: gate`): a bundled class answers `via: gate`, `url: https://<HSM_DOMAIN>/logs/<class>` (the class's write address), `ui: <url>/select/vmui/`, `auth: hsmToken`. The sensors from logs take the address of vmui from it (`aicontext/features/server/log-sensors/feature.md`) and `GET /api/v1/logs/store` its `readPath`.

### Links to vmui (`LogsUiLinks`, `Views/Home/_MetaInfo.cshtml`)

Only when the store is bundled and the product's logs are in use: one link per class written in the product's tenant, `target="_blank" rel="noopener"`, to `/logs/<class>/select/vmui/#/?query=<the product's names as a filter>&g0.range_input=..&...&accountID=..&projectID=..`. The product page opens the last hour (`g0.relative_time=last_1_hour`); a sensor page opens from an hour before the sensor's last update to five minutes after (`g0.end_input`, `g0.range_input=1h5m`, `g0.relative_time=none`), the last hour if it was never updated. The query only narrows: the gate forces the reader's own filter anyway.

**VictoriaLogs address (#2034, server 3.46.28).** One setting on the Server tab of the Configuration page, shown only while the store is bundled: "VictoriaLogs address", hint "Open logs opens the logs at this address. Empty: the address HSM is opened at." It is for an installation whose public address answers 404 for `/logs/*` and serves the logs only under a second address. Stored in the settings file as `LogsUi.Address` (`LogsUiConfig`), changed only by an administrator, written to the server log and the journal (`serverSettings`, property "VictoriaLogs address"), applied without a restart (read for every link) and kept over one. The value is an origin (`https://logs.example.com`): an absolute http or https address without a user name or password, query, fragment or path (Caddy serves `/logs/` at the root), stored without a trailing slash; anything else, `javascript:` included, is refused with its reason under the field and nothing is saved. Every link (product and sensor pages, the products grid and a product's Details) gets it as a prefix; path, query, tenant and time range stay as they are, and empty keeps the links relative, as before. It does not change where hosts write (`LogStore.Bundled.PublicUrl`), what HSM reads from, the host configuration or its version (`HostLogConfigurationServiceTests.TheVictoriaLogsAddress_MovesTheLinks_AndNoHostGetsAnotherConfiguration`). In the Existing mode a class's `UiUrl` does this job; the two are separate.

**Sign-in on the address of the link (#2034, server 3.46.28).** A reader not signed in there gets the gate's 302 to `/Account/Index?ReturnUrl=/logs/<class>/select/vmui/`; the browser keeps the link's `#/?query=...` on the sign-in page. The page carries the return in a hidden field and its script adds `location.hash` on submit; `AccountController.Authenticate` follows it only when `Url.IsLocalUrl` holds and the path, decoded, starts with `/logs/` without `.`/`..` segments, `//` or a backslash (`LogsSignInReturn`). Every other return, a missing one included, still lands on `/Home` (the cookie middleware also names partial views and POST addresses). A wrong password goes back to the sign-in page with the return and its fragment, so the next attempt lands in vmui too. Without script the reader lands in vmui without the filter. Known limit: the SSO sign-in still lands on its fixed page after sign-in.

## Confirmed facts this design rests on (2026-12-05)

From the source and image of VictoriaLogs v1.55.0 (`app/vlselect/main.go`, `logsql.go`) and Caddy 2.11.4 (`rewrite.go`, `headers.go`, `matchers.go`, `forwardauth/caddyfile.go`, `replacer.go`), checked against a running store:

- VictoriaLogs: the select endpoints are those of the allow-list plus `/select/tenant_ids`, `/select/buildinfo` and `/select/vmalert/*`; `//` in a path is merged. Every `extra_filters` value of `r.Form` (URL, form and multipart) is parsed and ANDed; `*` is a filter that keeps everything and an empty value is no filter. `/select/tenant_ids` lists every tenant of the store (and refuses a request with `AccountID`). The tenant is read only from the `AccountID`/`ProjectID` headers. Answers carry `Access-Control-Allow-Origin: *`. A tail takes no concurrency slot and has no timeout; the `timeout` argument is capped by `-search.maxQueryDuration`. vmui calls `/select/buildinfo` (a failure is only logged in the browser console), `/select/tenant_ids` and the logsql endpoints `query`, `hits`, `stats_query_range`, `field_names`, `field_values`, `stream_field_names`, `stream_field_values`, `query_time_range`, `tail`; it loads its assets from `./assets/` and routes in the URL fragment.
- Caddy: query operations run in the order rename, set, add, replace, delete (so `extra_filters` is set and `extra_stream_filters` deleted in one block); placeholder values are substituted once, not re-expanded (a name holding `{...}` stays literal); request and response header deletes accept a `prefix*` wildcard; `forward_auth` rewrites the method to GET (the body is not sent and stays for the store), adds `X-Forwarded-Method` and `X-Forwarded-Uri`, passes any non-2xx answer to the client, and on 2xx deletes the client's copy of each copied header before setting the gate's; path matchers ignore case and match the cleaned, unescaped path, while the request goes upstream as sent; `{file.*}` reads a file of at most 1 MB.

## Key Files

| File | Purpose |
|---|---|
| `src/server/HSMServer.Core/ProductLogs/Read/LogReadGate.cs` | The decision: tenant, filter and tenants of a reader in a class, or no access, or an unknown class |
| `src/server/HSMServer.Core/ProductLogs/ProductLogsService.cs` | `GetReadableNames` (`ILogReadableNames`): the names per tenant of a set of products |
| `src/server/HSMServer/LogStore/LogReadGateService.cs` | The gate's answers: reader, trusted proxy, class, 200/302/401/403/404 |
| `src/server/HSMServer/LogStore/LogStoreStartup.cs` | `MapLogReadGate`; the gate's addresses and service registered only for the bundled store |
| `src/server/HSMServer/Authentication/ApiTokenAuthorizationService.cs` | `TryResolveOwner`: the live owner of a token |
| `src/server/HSMServer/Middleware/LegacyBearerGuardMiddleware.cs`, `ApiTokenUsageMiddleware.cs` | The token passes on `/logs-gate` and is counted there |
| `src/server/HSMServer.Core/LogStore/LogQueryAddresses.cs` | `LogGateQueryAddresses` |
| `src/server/HSMServer/LogStore/LogsUiLinks.cs`, `src/server/HSMServer/Views/Home/_MetaInfo.cshtml` | The links to vmui |
| `caddy/Caddyfile` | The read route, `hsm-logs-read-headers`, `hsm-logs-gate`, the 404 on `/logs-gate*` |

## Data Flow

Browser or script → Caddy `/logs/<class>/select/...` → (canonical path? allow-listed?) → `forward_auth` GET `https://app:443/logs-gate?class=<class>` with the client's headers → app: reader (token or session) → visible root products → `GetReadableNames` → `LogReadGate.Decide` → 200 with tenant and filter → Caddy: tenant headers, `extra_filters`, credentials removed → `logs-<class>:9428` → answer streamed back with the hardening headers.

## Storage / Persistence

None.

## UI / Operator Visibility

The links on product and sensor pages; vmui itself. Token use of the gate shows in token usage monitoring (`aicontext/features/server/token-usage-monitoring/feature.md`). Caddy keeps no access log.

## Dependencies

- Depends on: the store connection and the bundled compose services (`log-store`), the log model (`product-logs`), API tokens and their authorization, the web session.
- Used by: people and AI agents reading product logs; the sensors from logs and `GET /api/v1/logs/store` (the addresses).

## Tests

See `tests.md`.

## Known Issues / Limitations

- The 67 KB filter header of a reader of 1000 products has crossed the real Caddy and store (`caddy/test-log-store.sh`, stub gate) but not a real Kestrel answer to Caddy over HTTP/2; the xUnit tests use the in-memory test server.
- An existing store (`Mode = Existing`) and a store on another server keep their own access (open decision 13).
- A customized Caddyfile copied from an image before 2.11.4-11 has the write route and no read route: reads and vmui answer 404 until it is re-merged.
- vmui's call to `/select/buildinfo` is refused (404); vmui only logs it.
- No read audit.
