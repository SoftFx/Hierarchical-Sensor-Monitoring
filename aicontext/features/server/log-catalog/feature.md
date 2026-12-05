# Feature: Product logs: the log catalog

> Owner: server | Last reviewed: 2026-12-05 | Canonical: yes
> Scope: what HSM tells a reader, a person or an AI agent, about where the logs of the products it may see are and how to query them (#2042, step 7 of epic #2034): `GET /api/v1/logs/catalog`, the MCP tool `get_log_catalog`, the guide for reading product logs, and the hourly read of the store's streams behind `observed`. The plan is `docs/initiatives/product-logs.md`.

---

## Overview

HSM does not carry log lines (ADR-0026, point 4). The catalog tells a reader where they are: for each product, the names its lines are stored under, the stores that hold them (one per storage class and tenant) with the address, API, language, tenant headers and retention of each, and the LogsQL filter of the product's names there; the class routes of its type; the applications and logs declared in HSM and observed in the store; and the fields to filter on. The reader then queries the stores itself through their own API.

Every answer carries the guide (`LogCatalogGuide`): the rules for reading product logs, AI agents first. It is the one place their text lives; `AGENT-SETUP.md` and the MCP tool's description point at it, and `guideVersion` (a hash of the text) changes with any edit.

## Invariants

- **Viewers read it, with the rights of reading the product** (decision D5): the list is silently scoped to the visible root products (`IsVisible`); one product by id goes through `AuthorizeRead`. A read-only token reads (REST; `/mcp` is closed to read-only tokens altogether). Not an administrator surface.
- **An unknown and an invisible product answer the same 404**; an unknown id (or a non-root node) is answered before the evaluator, so only the invisible one records a security event (`AuthorizationNotFound`).
- **Never a write address, a login, a secret, a source path or rule text.** The published address of an existing store is its `QueryUrl`, else its `ReadUrl`, never its `WriteUrl` (HSM's own reads fall back to it; the catalog does not): a class with neither set answers `query.url` null and `query.unavailable` "no read address is set for this class". An address with a user part is never shown either (`query.url` null, `query.unavailable` says why). The list checks sight before it builds a product's view. Parsed fields are named, never their patterns.
- **One store per storage class and tenant** holding one of the product's names, with only that tenant's names in its filter. A tenant the store does not write in has no store.
- **The read gate replaces the addresses, not the shape** (decision D1): `ILogQueryAddresses` gives each class and tenant its `{via, url, ui, auth, unavailable}`; with the bundled store it is the read gate's (`LogGateQueryAddresses`, #2039): a bundled class at `https://<HSM_DOMAIN>/logs/<class>`, vmui beside it, `auth: hsmToken`. Pinned by `TheReadGate_KeepsTheContract`.
- **A partial answer, never a refusal**: a product whose type row cannot be read still has its names, stores and declared logs; `unreadableRows` names the rows.
- **Saved queries are the type's, limited per store** (#2043): `savedQueries` holds the product type's saved queries (name, description, language, query; never their ids) for every reader of the product. `query` is as the administrator wrote it, for every product of the type. Each has one link per store of the product, in the order of `stores`, and every link carries `query`: the saved query limited to the product's lines in that store (`LogsQlFilter.ScopeQuery`): the store's `filter`, then the query's part before its first `|` outside quotes in parentheses, then its pipes: `filter (head) | pipes`. The parentheses matter: LogsQL's AND binds tighter than `or`, so the filter and a query like `error or panic` side by side would read `panic` lines of every product the credentials can read. A query that cannot be limited safely (a quoted string not closed, a `#` comment before the first pipe, parentheses in that part that close early or never close, a `union` or `join` pipe) is given as written with `scope: "type"`; otherwise `scope: "product"`. A `_time` filter in the query stays: it narrows the reader's range. The guide's `saved-queries` rule tells the reader to run `links[].query` and, composing by hand, to write `filter (query)`. For the bundled store read through the gate the link's `url` is vmui at the gate's `query.ui` (`LogsUiLinks.BuildAt`) with the link's `query`, over the last hour in the store's tenant; `url` is null for any other store, whose UI is under its own access. HSM never writes an address there that the store entry does not already give.
- **Nothing is silent**: a store's `observedAt`, `observedTruncated` and `observedUnavailable` say how far `logs[].observed` can be trusted; `observedSkipped` counts the observed applications and logs not shown because their names are not plain names.

## Primary Workflows

| # | Workflow | Initiator |
|---|---|---|
| 1 | List the catalogs of the visible products whose logs are in use, paged | person or AI agent with an API token |
| 2 | Read one product's catalog (also when its logs are not in use) | person or AI agent |
| 3 | Read the store's streams of the last 7 days, hourly | server (`LogStreamInventoryService`) |

## API / Public Contracts

`GET /api/v1/logs/catalog?productId=&page=&pageSize=` on `LogCatalogApiController`, and `get_log_catalog(productId?, limit=20, page=1)` (`ReadOnly`, `Idempotent`, `OpenWorld=false`, structured content), both over `LogCatalogReadService`. Paging uses the area's clamps (`pageSize` 1..200, default 50; a page past the end serves the last). Errors: 400 (binding), 401, 403 (policy), 404, 500.

The answer (`LogCatalogDto`; the MCP result renames `items`/`totalCount`/`pageSize` to `products`/`totalFound`/`limit`):

| Field | Meaning |
|---|---|
| `readPath` | `store` (readers go straight to the store), `gate` (the bundled store, through HSM's read gate, #2039), `none` (no way to read from outside), `off` (no store) |
| `storeConfigured`, `observedAt` | Whether a store is configured; when its streams were last read |
| `guideVersion`, `guide[{id, text}]` | The guide; ids `each-store`, `native-api`, `narrow`, `truncation`, `untrusted`, `secrets`, `retention-duplicates`, `auth`, `parsed-fields`, `saved-queries` |
| `items[]` | Per product: `productId`, `productName`, `productType`, `logsInUse`, `tenant` (of its folder), `names[{name, tenant}]` (its own name in its tenant first), `stores[]`, `classRoutes[{application, log, class}]`, `defaultClass`, `logs[{application, log, class, tenant, declared, observed, lines}]`, `observedSkipped`, `fields`, `savedQueries[{name, description, language, query, links[{class, tenant, query, scope, url}]}]` (the type's saved queries, #2043, each link with the query limited to the product in that store; empty without a type), `rulesRevision`, `unreadableRows` (the type's row or its saved queries' row when unreadable) |
| `stores[]` | `class`, `tenant`, `retentionDays`, `query{via, url, ui, api: "victorialogs", language: "logsql", auth, headers{AccountID, ProjectID}, unavailable}`, `nameField`, `streamFields`, `filter`, `observedAt`, `observedTruncated`, `observedUnavailable` |
| `fields` | `store` (`_time`, `_msg`, `_stream`, `_stream_id`), `stamped` (the name field, `product_type`, `host`, `application`, `log`), `markers` (`hsm_masking_failed`, `hsm_rule_failed`, `time_adjusted`, `original_time`, `truncated`, `original_bytes`, `parse_skipped`), `parsed[{name, step, application, log}]` (regex groups, set, rename, convert), `dynamic[{application, log, parser}]` (`json`, `logfmt`, `keyValue`) |
| `page`, `pageSize`, `totalCount`, `totalPages` | The effective paging |

`query.auth`: `storeLogin` (a read login of the store, from its operator; HSM never hands one out), `hsmToken` (at the gate), `none`. `query.headers` is always present. The filter is a stream filter (`{product in ("a","b")}`) when the name field is a stream field of the tenant, else a field filter (`"service":in("a","b")`), quoted as Go's `strconv` reads it (`LogsQlFilter`).

The golden answer is `tests/contracts/product-logs/log-catalog.json` (regenerate with `HSM_UPDATE_GOLDEN=1`).

## Key Files

| File | Purpose |
|---|---|
| `src/server/HSMServer/Model/ManagementApi/LogCatalog/LogCatalogReadService.cs` | The one engine: authorization, scoping, paging, the type of each product |
| `src/server/HSMServer/Model/ManagementApi/LogCatalog/LogCatalogBuilder.cs` | A product's catalog as a pure function of its view, type, the store, the addresses and the observed streams; the page envelope |
| `src/server/HSMServer/Model/ManagementApi/LogCatalog/LogCatalogGuide.cs` | The guide and its version |
| `src/server/HSMServer/Model/ManagementApi/LogCatalog/LogCatalogDtos.cs` | The wire shapes |
| `src/server/HSMServer/Controllers/LogCatalogApiController.cs`, `src/server/HSMServer/Mcp/LogCatalogMcpTools.cs` | The two transports |
| `src/server/HSMServer.Core/LogStore/LogQueryAddresses.cs` | `ILogQueryAddresses`, `StoreQueryAddresses` (the store's own addresses), `LogGateQueryAddresses` (the read gate's, registered for the bundled store) |
| `src/server/HSMServer.Core/LogStore/LogStreamInventory.cs`, `src/server/HSMServer/LogStore/LogStreamInventoryService.cs` | The observed streams and their hourly read |
| `src/server/HSMServer.Core/ProductLogs/LogsQl/LogsQlFilter.cs` | The name filter and LogsQL quoting |
| `src/server/HSMServer.Core/ProductLogs/LogClassRoutes.cs` | The class of an application and log, shared with the host configuration |

## Data Flow

The catalog reads the log model (`ProductLogsService.GetProduct`, `GetProductType`, `GetTypeQueries`), the store settings (`LogStoreOptions`), the query addresses and the last snapshot of `LogStreamInventory`. Declared logs are the enabled sources with an application and a log (the conventional root and unnamed containers declare none), in the product's tenant, classed by `LogClassRoutes.ClassOf` (the type's routes, then its default class, then the store's). Observed logs come from the inventory under each of the product's names in its tenant; a declared and observed log is one entry with the lines added up.

The inventory (`aicontext/features/server/log-store/feature.md`, "The observed streams") reads `/select/logsql/streams` of every class and tenant over the last 7 days, at most 10 000 streams each, first a minute after start and then hourly; a failed read keeps the previous one.

## Storage / Persistence

None. The inventory is in memory: after a restart nothing is observed until the first read.

## UI / Operator Visibility

No page (the administration page is step 8). Failures of the inventory's read are in the server log.

## Dependencies

- Depends on: the log model (`features/server/product-logs/feature.md`), the store connection (`features/server/log-store/feature.md`), the management API's token evaluator.
- Used by: AI agents and people reading product logs. The read gate (`aicontext/features/server/log-read-gate/feature.md`) supplies the bundled store's addresses.

## Tests

See `tests.md`.

## Known Issues / Limitations

- A saved query with a `#` comment before its first pipe, parentheses that do not pair there, or a `union`/`join` pipe is not limited to the product (`scope: "type"`): its link opens it as written, the read gate limiting it to the reader's names, not the product's. An existing store's saved-query links have no `url` even when it has a UI (`query.ui`): the reader opens `links[].query` there under the store's own access.
- The observed logs are at most an hour old and cover the last 7 days; a store with more than 10 000 streams in a tenant is cut off (`observedTruncated`).
- A tenant whose stream fields lack the name field, `application` or `log` cannot be inventoried (`observedUnavailable`); a class and tenant whose first streams read failed has `observedUnavailable` with the status (`the streams could not be read (Refused)`) until a read succeeds.
