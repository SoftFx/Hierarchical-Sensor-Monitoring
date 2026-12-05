# Feature: Product logs: the server model and rules

> Owner: server | Last reviewed: 2026-12-05 | Canonical: yes
> Scope: what HSM keeps about the logs of products and how administrators change it (#2037, step 2 of epic #2034, ADR-0026): the product type and log names of a product, the log sources of products and product types, the masking, parsing and class-routing rules of each type, the masking rules of all types, the log tenant of a folder, the names found in the store, the `canSendLogs` key permission, and the Vector transforms the rules make for the host configuration. The plan is `docs/initiatives/product-logs.md`.

---

## Overview

HSM does not carry log lines. Vector on each host reads the logs, masks, parses, picks the storage class and sends straight to VictoriaLogs; HSM only configures it (ADR-0026, point 4). This feature is the server's half of that configuration: the model administrators edit and the transforms generated from it. Composing a host's whole configuration (sources, sinks, write logins, retention) and sending it to the agent is step 3; running Vector on the hosts is step 5; the store connection is step 1 (`aicontext/features/server/log-store/feature.md`): with a store configured, the store seams are `ConfiguredLogStore` (the store's default tenant, storage classes, retention and names). Without one the server runs with an unconfigured store (`UnconfiguredLogStore`): everything here can be edited, the default tenant is `0:0`, there are no storage classes, and the hourly listing of the store's names does nothing.

Everything is administered by HSM administrators only, through `/api/v1` and `/mcp` (step 8 adds a page), and every change is recorded in the journal under the kind `productLogs`.

## Invariants

- **A log belongs to a product by name** (ADR-0026, point 1). A root product has a list of log names: its own name first (never stored as an entry, never removable), then the names it was given (`administrator`), kept from a rename (`formerName`), kept when its folder moved to another tenant (`formerTenant`) or found in the store (`store`). An entry may name a tenant (`AccountID:ProjectID`); without one it is in the tenant of the product's folder.
- **One namespace for product names and log names.** A log name belongs to one product: the cache holds every root product name and every log name in one map (`ITreeValuesCache.TryClaimLogName`, `GetNameHolder`), so adding a log name another product holds (as its name or a log name) is refused (409), and creating or renaming a product to a name held as a log name is refused with "already in use by another product (as its name or as one of its log names)".
- **A rename of a product with logs in use keeps the old name.** Logs in use: the product has a type, a source or a log name (`ProductLogs.HasLogs`). Every rename of such a root product adds the old name as a `formerName` entry in the tenant its lines are in, so a read finds old and new lines together; the cache keeps the claim it already has on the product's own name through the rename, so no other product takes the old name in between. A product without logs in use keeps nothing: its old name is free at once, it locks no folder tenant, and after it is deleted its name can be created again. Renaming back to a name kept for the same tenant removes that entry (it is the own name again). A move to a folder of another tenant, for a product whose logs are in use, keeps the old tenant as a `formerTenant` entry.
- **Logs in use**: a product has a product type, a log name entry or a source of its own (`ProductLogs.HasLogs`). Its own name is then claimed too.
- **A deleted product's names stay reserved (orphaned)** when its logs were in use: they still name stored lines, so no other product may take them until an administrator releases them (`DELETE /api/v1/logs/names/orphaned/{productId}`, `release_orphaned_log_names`).
- **A folder's log tenant is locked once its products have logs in use**: stored lines cannot move to another tenant, so the change is refused (409) naming the products. A folder without a tenant of its own uses the store's default tenant.
- **Rules exist per product type**, plus one list of masking rules for all types. A product type (lower-case letters, digits, `-`, `_`, up to 64) has its own log sources, masking rules, parsing rules, class routes and default class, replaced as a whole, with a revision (`expectedRevision` refuses a change made over a newer set). A type that a product has cannot be deleted; a deleted product (its names kept as orphaned) does not hold its type.
- **Structured rules only, checked statically on the server** (`ProductLogsValidator`). There is no free VRL: every value an administrator writes reaches the generated program as an escaped string or regex literal, never as code. **No administrator text holds `SECRET[`** (ordinal): Vector replaces `SECRET[backend.key]` anywhere in its configuration text, literals included, with a secret of the host (and stops on a key it does not have), so the validator refuses it in every value, replacement, pattern, table key and value, drop value, timestamp format, source path, mask, channel, event filter, container filter and log name, and the generator's `Str` / `Regex` throw on it as a second guard (a product name holding it makes the generation fail). The server does not run Vector; each host runs `vector validate` before a configuration takes effect (step 5). A refused rule set leaves the previous one in force.
  - Masking rules: `fixTags` (FIX tag numbers whose values are masked: a tag at the start of the text, after `SOH` or `|`, or at the start of any line of a multi-line record; a value ends at the next separator or line end), `jsonKeys` (JSON keys, any case, whose values of any kind become `"***"`: strings, numbers, `true`/`false`/`null`, arrays and objects nested up to three deep, also in JSON written inside a JSON string (`\"apiKey\":\"x\"`, pretty-printed too). A JSON message holding a `\u` escape or a `\"` is masked in its canonical form (its formatting changes): the JSON written in its strings is decoded, masked and written back, down to three strings deep, so a key spelled with escapes is found at every level. Fail closed: a line still holding a masked key (at any escape depth, `\u00XX` escapes decoded) whose value is not `"***"` — JSON four strings deep, a non-JSON text with an escaped key, a value nested deeper than three — goes to the masking-failed marker. After every dynamic parse step (`json`, `logfmt`, `keyValue`) the parsed fields are masked by the same keys (of all types and of the line's type) at any depth; parsed fields that cannot be masked (by the same fail-closed check) are not merged and the rule fails on the line. The message text of a logfmt or key-value line is masked by `regex` rules only), `regex` (pattern and replacement).
  - Parsing rules: application and log globs (`*`, `?`) and steps `parse` (`regex` with named groups, `json`, `logfmt`, `keyValue`), `set`, `rename`, `convert`, `timestamp`, `drop`.
  - Class routes: application and log globs to a storage class, first match wins; the type's default class, then the store's, for the rest.
  - **The cost of a regular expression is bounded** (`LogRegexBudget`), since Vector compiles every one on every host (Rust's engine copies what a counted repetition repeats, and a Unicode class is a large automaton: about 20 MB per `\w{180}` was measured). Per pattern: a counted repetition is at most 64 (`{n}`, `{n,m}`, `{n,}`); one never holds another; a Unicode class (`\w`, `\d`, `\s` and their negations, `\b`/`\B`, `\p{..}`, `.`, a negated class) under a counted repetition above 16 is refused unless Unicode is off (`(?-u)`); its Unicode weight (each Unicode class times the counted repetitions that copy it) is at most 64. Per host, the masking rules of all types plus one type's masking and regex parse steps, and the patterns the generator writes for JSON keys (`LogVrlGenerator.JsonKeyMaskingPatterns`: 9 per `jsonKeys` rule, and `JsonKeyParsePatterns`: 6 per dynamic parse step of a type with JSON keys, each holding all the keys): at most 64 regular expressions, 16384 pattern characters and a Unicode weight of 256; and the generated transforms of those rules (`hostRules`, as JSON) are at most 256 KiB (lookup tables and JSON keys weigh most). A type's rules are checked against the masking of all types, and a change to the masking of all types against every type (422 under `rules` / `maskingRules`).
- **No rule produces or changes the fields that say whose line it is**: `product`, `product_type`, `host`, `application`, `log` (`ProductLogsValidator.StampedFields`). Nor the message, the time (only a `timestamp` step sets it), the rule-failure and masking-failure markers or the VictoriaLogs `_`-fields (`ReservedFields`). Three guards: the validator refuses a step that writes one (a regex group named after one included); the dynamic parsers drop those keys; both compare a name trimmed and lower-cased, so `Product`, `HOST`, `_MSG` or ` product ` are refused or dropped too; the last component of the parsing stage sets them again from a snapshot taken before masking.
- **A rule reads only the message, the stamped fields and what its own earlier steps produced** (the groups of a regex parse, every name after a dynamic parse, the fields a `set`, `rename` or `convert` wrote); never another field of the source (a journald `_CMDLINE`, Windows `event_data`, container labels), which the masking does not see. The validator refuses a `source` (parse, set, rename, timestamp) or a read `field` (convert, drop) that is none of these. In the generated program a rule that reads such a field keeps what it produced in a local object (`hsm_r`) and reads from it, so after a dynamic parse a name the parser did not produce reads as null, not as the source's field; a field it produced with a null value is present (`exists` reads the keys of `hsm_r`). A `rename` of a field to itself is refused (it would delete the field).
- **Masking runs first on the host**, before any buffer or sink (ADR-0026, point 9): only the masking stage may take the source as its input. The masking of all types runs first, then the masking of the line's type. The message is stored as it is after masking.
- **A masking failure is never a silent drop and never passes the raw text** (repo rule 8). The masking remap reroutes a line it fails on to a second component, which replaces the message with `[masking failed]`, sets `hsm_masking_failed: true` and keeps the stamped fields; the line goes on, so it is stored, counted and visible. Parsing skips such a line.
- **A parsing rule that fails on a line leaves the line as text** and sets the marker field `hsm_rule_failed`, so it is counted.
- **Class routing picks the class per application and log, never per line**, so a file has one retention.
- **`canSendLogs` (key permission, value 32)**: bit 16 is left meaning nothing, because keys carrying it are in databases (it was `CanUseGrafana` in server 3.16.3, whose default keys were stored as 31, and servers 2.11.6..2.12.2 stored their default keys as 16); such a key reads and is edited exactly as before and never gains the log permission. 32 was never written by any release. only an agent whose key has it receives the host log configuration, which carries the store's write logins (step 3 sends it). Only an administrator may grant or remove it, through the management API; a manager who re-permissions a key keeps the key's own bit, and the web form keeps it too. It is not part of `FullPermissions` (the four older flags, 15), so a new default key gets no log configuration until an administrator grants it. The HSM access key itself never reaches the store.
- **Rows of its own.** The model is never stored in `ProductEntity` or `FolderEntity`: a server that predates it rebuilds those entities on edit and would drop new fields. **No write path replaces or removes a row that failed to read or parse**: a row the database cannot read, and one that reads but does not parse (a folder tenant that is not `AccountID:ProjectID`, a product or type row the mapper refuses), is logged with its key and marked unreadable at load. Every change to it (the masking rules of all types, a folder's tenant, a product type, a product's log model, releasing a deleted product's names) is the 409 naming the row, until an administrator repairs or removes it in the database. Reads say so instead of answering an empty list or the default tenant: `unreadableRows` with the keys on the masking rules, the folder tenant (whose `tenant` is then null) and the product's log model (its own row, its folder's tenant, its type); a product type whose row is unreadable is a 503 naming the row, never a 404. The host rules of a product whose masking, own or type row is unreadable are not given (503).
- **One lock, database first**: every change runs under the service's lock, writes the database (synced; a failed write throws and nothing is published) and only then changes the memory and raises `RulesChanged` / `SourcesChanged` for step 3.

## Primary Workflows

| # | Workflow | Initiator |
|---|---|---|
| 1 | Create a product type, set its masking, parsing and class rules, give it to products | Administrator (REST or MCP) |
| 2 | Add the name a product's logs were already stored under, in their tenant | Administrator |
| 3 | List the names the store holds; the equal ones are attached by the hourly listing, the rest are attached by hand | Background service; administrator |
| 4 | Set the log sources of a product or a type: folders, Windows Event Log channels, journal units, containers; switch off a conventional source (`convention:root`, `convention:containers`) or a type's source for one product | Administrator |
| 5 | Set a folder's tenant before its products have logs | Administrator |
| 6 | Release the names a deleted product left | Administrator |
| 7 | Read the transforms a product's rules make for its hosts, with their revision | Administrator; step 3 |
| 8 | Grant `canSendLogs` to the key of a product's agent | Administrator |

## API / Public Contracts

All under `api/v1`, `ProductLogsApiController`, administrators only on every action (`AuthorizeServerSettingsRead` / `Write`: a read-only token of an administrator reads; a non-administrator gets 403 on reads too). Errors use the area's contract: 422 with field-keyed details (item-indexed, e.g. `parsingRules[0].steps[1].kind`), 409 for a conflict with the state, 404 for an unknown product, type or folder. Kinds, origins and parsers are camelCase strings on the wire. MCP tools are a thin rendering of the same `ProductLogsAdministrationService`.

| REST | MCP tool | Notes |
|---|---|---|
| `GET products/{id}/logs` | `get_product_logs` | Type, names (own name first, origin `ownName`), own sources, disabled type sources, effective sources, tenant, revision |
| `PUT products/{id}/logs/type` | `set_product_log_type` | `{productType}`; empty: none |
| `POST products/{id}/logs/names` | `add_product_log_name` | `{name, tenant?}`; another product's name 409, own name 422 |
| `DELETE products/{id}/logs/names?name=&tenant=` | `remove_product_log_name` | Without a tenant, in every tenant |
| `PUT products/{id}/logs/sources` | `set_product_log_sources` | `{sources, disabledTypeSourceIds}`; kinds `folder`, `windowsEventLog`, `journal`, `containers` |
| `GET products/{id}/logs/hostRules` | `get_product_log_host_rules` | `{productId, revision, transforms}`: the Vector transforms of the masking, parsing and class-routing stages |
| `GET logs/names?orphaned=` | `list_log_names` | Every log name with its product; `orphaned` for deleted products |
| `DELETE logs/names/orphaned/{productId}` | `release_orphaned_log_names` | `{productId, released}` |
| `GET logs/storeNames` | `list_store_log_names` | The last hourly listing: `{isConfigured, listedAt, names[{tenant, name, lines, productId}]}` |
| `GET` / `PUT logs/maskingRules` | `get_log_masking_rules` / `set_log_masking_rules` | The masking rules of all types, with a revision |
| `GET` / `POST logProductTypes` | `list_log_product_types` / `create_log_product_type` | 201 with Location |
| `GET` / `PATCH` / `DELETE logProductTypes/{name}` | `get_log_product_type` / `update_log_product_type` / `delete_log_product_type` | PATCH changes the description; DELETE 204, 409 while a product has the type |
| `PUT logProductTypes/{name}/sources` | `set_log_product_type_sources` | Sources every product of the type reads |
| `PUT logProductTypes/{name}/rules` | `set_log_product_type_rules` | `{parsingRules, maskingRules, classRoutes, defaultClass, expectedRevision?}` replaced as a whole |
| `GET` / `PUT folders/{id}/logTenant` | `get_folder_log_tenant` / `set_folder_log_tenant` | `{folderId, tenant, isDefault}`; 409 once the folder's products have logs in use |
| access keys `permissions: ["canSendLogs"]` | `create_access_key` / `update_access_key` | Administrators only; see Invariants |

## Key Files

| File | Purpose |
|---|---|
| `src/server/HSMServer.Core/ProductLogs/ProductLogsModel.cs` | The model: `ProductLogs`, `LogNameEntry`, `LogSource`, `LogProductType`, rules, `LogTenant` |
| `src/server/HSMServer.Core/ProductLogs/ProductLogsService.cs` | The one write path: names, sources, types, rules, masking of all types, folder tenants, rename/move/delete following, store-name attaching, journal, `GetRuleSet` |
| `src/server/HSMServer.Core/ProductLogs/ProductLogsValidator.cs` | The static checks: names, globs, limits, stamped and reserved fields |
| `src/server/HSMServer.Core/ProductLogs/Vrl/LogVrlGenerator.cs` | Rules to Vector transforms (remap and route), revision, `LogVrlOptions` |
| `src/server/HSMServer.Core/ProductLogs/ILogStore.cs` | The store seams `ILogStoreSettings`, `ILogStoreNameSource`; `UnconfiguredLogStore`; `AgentLogConfig` for step 3 |
| `src/server/HSMServer.Core/Cache/TreeValuesCache.cs` | The shared namespace of product names and log names |
| `src/database/HSMDatabase.AccessManager/DatabaseEntities/ProductLogs/ProductLogsEntities.cs` | The stored rows |
| `src/server/HSMServer/Model/ManagementApi/ProductLogs/ProductLogsAdministrationService.cs` | The admin gate and the envelopes, shared by REST and MCP |
| `src/server/HSMServer/Model/ManagementApi/ProductLogs/ProductLogsDtos.cs`, `ProductLogsDtoMapper.cs` | Wire shapes and the string kinds |
| `src/server/HSMServer/Model/ManagementApi/ProductLogs/ProductLogsStoreNames.cs` | The hourly listing of the store's names (`ProductLogsStoreNamesService`) and its last result |
| `src/server/HSMServer/Controllers/ProductLogsApiController.cs`, `src/server/HSMServer/Mcp/ProductLogsMcpTools.cs` | The two transports |
| `src/server/HSMServer/Extensions/ApplicationServiceExtensions.cs` (`AddProductLogs`) | Registrations with the unconfigured store |

## Data Flow

The generated transforms, in the order the host runs them (ids with the default prefix `hsm_logs_`):

1. `mask`: snapshots the stamped fields into the metadata `%hsm_stamp`, then applies the masking rules of all types and of the line's type. A line it fails on leaves by its `dropped` output.
2. `mask_failed`: takes `mask.dropped`, sets the message to `[masking failed]` and `hsm_masking_failed: true`, keeps the stamped fields.
3. `parse`: takes both, applies the parsing rules of the line's type, chosen by its `product_type`, application and log; skips a line whose masking failed.
4. `restamp`: sets the stamped fields again from the snapshot.
5. `route`: the class of the line's application and log into the metadata `%hsm_class` (the type's class routes, then its default class, then the store's).

`LogVrlGenerator.All` returns these five with their revision (a hash of the transforms). `ClassRouter` makes the `class` route transform with one output per storage class (`class.<name>`, and `class._unmatched`); step 3 adds it with the store's classes and puts the whole between the sources (which stamp `product`, `product_type`, `host`, `application`, `log`) and one `http` sink per storage class.

The hourly listing (`ProductLogsStoreNamesService`, a hosted service) asks the store for the values of the name field in each tenant over the last 7 days, attaches each value equal to a product's name to that product (`store` origin), keeps the result for `GET logs/storeNames` and logs a failure. A tenant the store cannot list is logged and skipped. The service also makes the model load at startup, so the names it reserves are claimed before a product can be created or renamed.

## Storage / Persistence

Configuration database (LevelDB), rows of their own: `ProductLogs_<productId>`, `LogProductType_<type name>`, `FolderLogTenant_<folderId>` and one `LogSettings_` row (the masking rules of all types). JSON values; additive. A server that predates the feature ignores them.

## UI / Operator Visibility

No page yet (step 8). Changes are in the Journal under the kind `productLogs`; the transforms are visible through `hostRules`; the store listing through `logs/storeNames`. Failures of the listing and of following a product's rename or deletion are in the server log.

## Dependencies

- Depends on: the cache (`TreeValuesCache`: root products, the name namespace, rename/move/delete events), the configuration database, the journal, the management API's authorization.
- Used by: step 3 (host configuration composition and delivery), step 4 (read gate: the log names of a reader's products), step 6 (sensors from logs), step 7 (log catalog), step 8 (administration page).

## Tests

See `tests.md`.

## Known Issues / Limitations

- The generator is not wired into anything yet: step 3 composes it with the sources and sinks. The name field is written as `product` in the transforms; ADR-0026 makes it a store-connection setting, which step 3 must apply.
- No rule preview and no `rules/test` operation: both come with step 8. The server checks rules statically only; whether a rule set compiles and runs is checked by `vector validate` on each host (step 5) and by the tests that run Vector (`HSM_VECTOR_TESTS=1`).
- A masking failure is caused only by a `jsonKeys` rule meeting a masked key whose value nests more than three deep (proven in Vector); the general marker path is proven by inserting a line at the marker component.
- The list of product types (`GET logProductTypes`) leaves out a type whose row cannot be read; reading it by name answers the 503 naming the row. An unreadable row is repaired outside HSM: the server never writes over it.
- The web access-key form keeps a key's `canSendLogs` bit but cannot grant it; it has no unit test of its own.
