# Feature: Product logs: the administration page

> Owner: server | Last reviewed: 2026-12-05 | Canonical: yes
> Scope: the web page administrators use to run product logs (#2043, step 8 of epic #2034) and the backend seams it stands on. This is a stub: step 8.1 added the seams; the page itself comes in steps 8.2 to 8.7 (the plan is in the comments of issue #2043).

---

## Overview

Product logs are administered through `ProductLogsAdministrationService` (`aicontext/features/server/product-logs/feature.md`), which the REST controller and the MCP tools already call with an API token. The admin page calls the same service, with the web session instead of a token. Step 8.1 gave the service what the page needs and nothing the page shows yet:

1. **A cookie seam** (`IProductLogsAccess`), so a web administrator is let in without an API token, while `/api/v1` and `/mcp` stay bearer-only.
2. **`expectedRevision` on every whole-list write**, so two administrators editing the same list do not overwrite each other: the page keeps the draft on a 409.
3. **A read of the store's setup** (`GET /api/v1/logs/store`, `get_log_store`), so the page can show the storage classes, their retention and disk cap without reading the settings file.

Step 8.2 added the saved queries of a product type (`GET`/`PUT /api/v1/logProductTypes/{name}/queries`, `get_log_product_type_queries` / `set_log_product_type_queries`), on the same seam, with `expectedRevision`, the store's dry run and the journal of the log-based sensors; the log catalog gives them to readers. Their rules are in `aicontext/features/server/product-logs/feature.md` ("Saved queries").

## Invariants

- **Administrators only, reads included, on every path.** `IProductLogsAccess` has `CanRead` and `CanWrite`; every public method of `ProductLogsAdministrationService` takes it as an optional last argument (a reflection test pins this).
  - Without it the service uses `TokenProductLogsAccess`: the server-settings rule of the token evaluator (`AuthorizeServerSettingsRead` / `Write` through `TryResolveCaller`). An administrator's token reads; a read-write one writes. A cookie principal is refused, as before.
  - `CookieAdminAccess(user)` is the page's twin. It reads the web user's `IsAdmin` each time it is asked, not when it is built, so a role taken away applies at once. A web session has no read-only form: an administrator reads and writes. The token evaluator is not asked, so a page request records no token security event.
  - `ProductLogsApiController` and `ProductLogsMcpTools` never pass a seam. A cookie on `/api/v1` gets nothing, so the routes carry no CSRF exposure. The page will add `[AuthorizeIsAdmin]` and antiforgery on its own actions (step 8.3).
- **The journal names the person.** Writes through the cookie seam are journaled with the web user's name, the way token writes name the token's owner (`ChangeSetRecorder.InitiatorOf` reads both).
- **A stale revision changes nothing.** The whole-list writes are a type's rules, sources, log-based sensors and saved queries, a product's sources, and the masking rules of all types. `ProductLogsService` compares `expectedRevision` with the stored revision under its lock. A difference is the 409 the type's rules already answered ("changed meanwhile … read it again"). Absent means no check.
  - The revisions are those the reads already return. A product's is the revision of its whole log model: a change of its type or names also makes a sources draft stale.
  - A product's sources also take `expectedTypeRevision`: its `disabledTypeSourceIds` name sources of its type, and a change of the type (its sources, rules or description) advances only the type's revision. `GET products/{id}/logs` returns `productTypeRevision` for the page to echo back. A product without a type refuses any value (409); absent means no check.
- **The store read never carries an address, a login, a user part or a secret.** `LogStoreDtoMapper` builds the answer field by field from `LogStoreOptions`; a target's addresses and logins have no field to land in. `deletionAvailable` is false until deletion by filter (step 8.7).

## API / Public Contracts

| Contract | Location | Notes |
|---|---|---|
| `IProductLogsAccess`, `TokenProductLogsAccess`, `CookieAdminAccess` | `src/server/HSMServer/Model/ManagementApi/ProductLogs/ProductLogsAccess.cs` | The seam; the twins are internal, for the page's controller in the same assembly |
| `expectedRevision?` on `SetProductLogSourcesRequestDto`, `SetLogProductTypeSourcesRequestDto`, `SetLogMaskingRulesRequestDto` | `ProductLogsDtos.cs`; MCP `set_product_log_sources`, `set_log_product_type_sources`, `set_log_masking_rules` | Optional and additive; joins the existing ones on the type's rules and sensors |
| `expectedTypeRevision?` on `SetProductLogSourcesRequestDto`; `productTypeRevision` on `ProductLogsDto` | `ProductLogsDtos.cs`; MCP `set_product_log_sources`, `get_product_logs` | Optional and additive: the type's revision the disabled ids were chosen against |
| `GET` / `PUT /api/v1/logProductTypes/{name}/queries`, MCP `get_log_product_type_queries` / `set_log_product_type_queries` | `ProductLogsApiController`, `ProductLogsMcpTools`, `LogSavedQueriesDtos.cs` | Step 8.2: the type's saved queries, `{queries, expectedRevision?}`; 422 by item and for a query the store refuses, `unchecked` for those it could not check in time, 409 for a stale revision, 503/409 for an unreadable row |
| `GET /api/v1/logs/store`, MCP `get_log_store` | `ProductLogsApiController.GetLogStore`, `ProductLogsMcpTools.GetLogStore`, `LogStoreDtos.cs` | Read rights. `{mode, readPath, defaultClass, classes[{name, retentionDays, maxDisk, nameField, streamFields, tenants[{tenant, streamFields}], deletionAvailable}]}` |

The fields of `logs/store`:

- `mode` is `off`, `existing` or `bundled`.
- `readPath` is the log catalog's: how readers outside HSM reach the store (`store`, `gate`, `none`, `off`).
- `defaultClass` is the first class of the settings.
- Per class:
  - `retentionDays` is null when unknown.
  - `maxDisk` is the bundled store's disk cap as compose passes it (`HSM_LOGS_<CLASS>_MAX_DISK`, display only); null for an existing store.
  - `streamFields` are those of the class's default (first) tenant; each tenant's own are under `tenants`.

## Key Files

| File | Purpose |
|---|---|
| `src/server/HSMServer/Model/ManagementApi/ProductLogs/ProductLogsAccess.cs` | The access seam and its two implementations |
| `src/server/HSMServer/Model/ManagementApi/ProductLogs/ProductLogsAdministrationService.cs` | Takes the seam on every method; `GetStore` |
| `src/server/HSMServer/Model/ManagementApi/ProductLogs/LogStoreDtos.cs` | The store's wire shape and its mapper |
| `src/server/HSMServer.Core/ProductLogs/ProductLogsService.cs` | The revision checks of the whole-list writes |
| `src/server/HSMServer/ServerConfiguration/Sections/LogStoreConfig.cs` | `MaxDiskVariable`, the disk cap read for display |

## Storage / Persistence

None of its own. The revisions are those already stored with each product, type and the masking rules of all types.

## UI / Operator Visibility

No page yet. The planned page is one `/ProductLogs` page with tabs (products, names, product types, store, hosts, deletion), admin only. The plan is in the comments of issue #2043.

## Dependencies

- Depends on: `product-logs/` (the model and the service), `log-store/` (the options and the disk cap), `log-catalog/` (the read path).
- Used by: the admin page (steps 8.2 to 8.7).

## Tests

In `src/tests/HSMServer.Core.Tests/`:

- `Controllers/ProductLogsApiControllerTests.cs`:
  - Every service method takes the seam.
  - A cookie administrator reads and writes every method without the token evaluator, and the journal names him. A cookie non-administrator gets 403 everywhere and nothing changes.
  - The role is read when asked. Without the seam a cookie user is refused.
  - A stale `expectedRevision` on each whole-list write is the rules' 409 and changes nothing; a matching one saves; an absent one is not checked. The MCP twins take it.
  - A product's disabled type sources saved after its type's sources changed (`expectedTypeRevision`) are the same 409; matching revisions save; an `expectedTypeRevision` for a product without a type is 409. The MCP twin takes it.
  - `logs/store` off, bundled and existing, never with an address, login or secret. Its MCP twin. `AddApplicationServices` gives the service the store's options and read path.
  - The saved queries of a type (step 8.2) are in both authorization tables and take the seam; their own tests are listed in `aicontext/features/server/product-logs/tests.md`.
- `LogStore/LogStoreConfigTests.cs`: the disk cap.
- `Swagger/ManagementApiSwaggerTests.cs`: the status codes of `logs/store` and of the saved queries.
- `Mcp/HsmMcpServerRegistrationTests.cs`, `Mcp/HsmMcpWireTests.cs`: the tool count (78) and names.

## Known Issues / Limitations

- The page itself does not exist yet (step 8.3 on). Rules preview, volumes, hosts across products and deletion by filter are later steps; the saved queries have their backend (step 8.2) and no editor yet.
- A product's revision covers its whole log model, so a sources draft is refused after a change of the product's names or type too. The page then reads the product again.
