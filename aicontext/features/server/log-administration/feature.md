# Feature: Product logs: the administration page

> Owner: server | Last reviewed: 2026-12-05 | Canonical: yes
> Scope: the web page administrators use to run product logs (#2043, step 8 of epic #2034) and the backend seams it stands on. Step 8.1 added the seams; step 8.3 the page with its Products and Names tabs. The other tabs come in steps 8.2 and 8.4 to 8.7 (the plan is in the comments of issue #2043).

---

## Overview

Product logs are administered through `ProductLogsAdministrationService` (`aicontext/features/server/product-logs/feature.md`), which the REST controller and the MCP tools already call with an API token. The admin page (`/ProductLogs`) calls the same service, with the web session instead of a token. Step 8.1 gave the service what the page needs:

1. **A cookie seam** (`IProductLogsAccess`), so a web administrator is let in without an API token, while `/api/v1` and `/mcp` stay bearer-only.
2. **`expectedRevision` on every whole-list write**, so two administrators editing the same list do not overwrite each other: the page keeps the draft on a 409.
3. **A read of the store's setup** (`GET /api/v1/logs/store`, `get_log_store`), so the page can show the storage classes, their retention and disk cap without reading the settings file.

Step 8.2 added the saved queries of a product type (`GET`/`PUT /api/v1/logProductTypes/{name}/queries`, `get_log_product_type_queries` / `set_log_product_type_queries`), on the same seam, with `expectedRevision`, the store's dry run and the journal of the log-based sensors; the log catalog gives them to readers. Their rules are in `aicontext/features/server/product-logs/feature.md` ("Saved queries").

Step 8.3 added the page itself: one page with six tabs (Products, Names, Product types, Store, Hosts, Deletion). Products and Names work; the other four say they are coming.

### The Products tab

- **The picker** lists every root product with its folder, its product type, whether its logs are in use (a type, a name beyond its own, or a source) and whether its stored row cannot be read. It reads `ProductLogsAdministrationService.GetProducts`, a page-only read (no REST route or MCP tool yet). A filter narrows it by any of these words.
- **Product type**: a select of the types; setting one drops an unsaved sources draft after a confirmation, since the type decides which type sources exist.
- **Tenant of the folder**: the folder's own tenant, or empty for the shared default. A product in no folder has nothing to set.
- **Log names**: the product's names with tenant, origin and who added them. A name is added with an optional tenant (empty: the folder's) and removed by its row; the product's own name has no remove button.
- **Own sources**: edited as a list, one card per source with the fields of its kind (lists one per line). The kind select also offers the conventional root and all containers: either is listed once, switched off, with its kind fixed and (for the root) no path; enabling it again or narrowing its masks or names changes the conventional source instead. **Sources of the product type**: a checkbox per source of the type; unchecked ids are sent as `disabledTypeSourceIds`, and an id the type no longer has stays listed until it is unchecked. Both go in one `SetProductSources` with `expectedRevision` and `expectedTypeRevision`, the revisions the draft was read at.
  - A 409 shows "Changed by someone else" with the server's message and a Reload button; the draft stays on the page until the administrator reloads.
  - A names write made on the page while the draft is dirty moves the draft's base revision on only when the write's answer is exactly one revision later (only the page's own change happened). Any other change keeps the old base, so the save answers 409 rather than overwrite it.
- **Effective sources**: what the hosts read (own, the type's, the conventional ones).
- **Hosts** (`logs/hosts`): one row per platform (linux, windows) with its configuration's state (and the reason when it is not composed), version, files and the sources it skipped with why; then each host with its platform, its version (current for its platform or not), whether it applied it, its problem and the state of each of its sources. A 503 (no host configuration served) shows as a banner in the card.

- **One product at a time.** Picking a product clears the panel until the new one is read, and advances a selection generation. Every async step (the product, its type, its folder tenant, its hosts, and the answer of each write) captures the generation before it awaits and drops its answer when it changed, so a slow answer for the product picked before never lands on the one picked after, and a save always goes to the product on the page. Two answers for the same product apply in revision order. The product list and the Names tab drop a load that a newer one overtook.

### The Names tab

- Every log name, with its tenant, product (a link that opens the product on the Products tab) and origin, filtered by name or product.
- The names of deleted products, one row per product, with Release (all its names at once).
- The names the last store listing found that are attached to no product, each with a product picker and Attach, which is `AddLogName` with the store name and its tenant. A note says when the store is not configured or not listed yet.

### Errors on the page

- A 400 or 422 maps each `details` key to the elements of the card that carry the same `data-error-key` (`sources[0].include`, `name`, `tenant`, `productType`, `disabledTypeSourceIds`); they get `is-invalid` and the message under them. A key no field carries goes to the product's error summary.
- `unreadableRows` of a product or a folder tenant shows as a warning banner: what is shown is not what is stored, and a change is refused.
- A failed read (including 503) shows in the page's banner. An ended session or a lost administrator role (a redirect or 401) asks to reload the page.

## Invariants

- **Administrators only, reads included, on every path.** `IProductLogsAccess` has `CanRead` and `CanWrite`; every public method of `ProductLogsAdministrationService` takes it as an optional last argument (a reflection test pins this).
  - Without it the service uses `TokenProductLogsAccess`: the server-settings rule of the token evaluator (`AuthorizeServerSettingsRead` / `Write` through `TryResolveCaller`). An administrator's token reads; a read-write one writes. A cookie principal is refused, as before.
  - `CookieAdminAccess(user)` is the page's twin. It reads the web user's `IsAdmin` each time it is asked, not when it is built, so a role taken away applies at once. A web session has no read-only form: an administrator reads and writes. The token evaluator is not asked, so a page request records no token security event.
  - `ProductLogsApiController` and `ProductLogsMcpTools` never pass a seam. A cookie on `/api/v1` gets nothing, so the routes carry no CSRF exposure.
- **The page is administrators only twice.** `ProductLogsController` carries `[AuthorizeIsAdmin]` (on top of `BaseController`'s `[Authorize]`), and every action passes `CookieAdminAccess(CurrentUser)`. A viewer gets 401 from the attribute; one let past it would get the service's 403. The Configuration menu item and the product page's "Administer logs" link are shown to administrators only (`UserRoleHelper.IsProductLogsPageAllowed`).
- **Every action that is not a GET checks the antiforgery token** (`[ValidateAntiForgeryToken]`; the page sends the `RequestVerificationToken` header from `@Html.AntiForgeryToken()`), and the GETs change nothing. A reflection test pins that every action declares a verb and that every non-GET one validates the token.
- **The page answers the REST envelopes.** Each action is one service call rendered by `ToActionResult`, so its 403, 404, 409, 422 and 503 carry the same `error`, `message` and `details` keys as `/api/v1` (rule 4: no logic in the controller).
- **Data from outside is text.** Log names, store names (any holder of a write login can write any name), source paths and descriptions reach the page as JSON only: the initial data is a `<script type="application/json">` block serialized by System.Text.Json with its default encoder (`<` and `>` are `\u003C` and `\u003E`), and the scripts render with `textContent`, text nodes and `setAttribute` (`dom.ts` refuses `on*`, `style` and non-relative URLs). Links are relative paths with `encodeURIComponent`; there is no iframe.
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
| `GET /ProductLogs?tab=&product=` | `ProductLogsController.Index`, `Views/ProductLogs/Index.cshtml`, `ProductLogsPageViewModel` | The page; `tab` is one of `products`, `names`, `types`, `store`, `hosts`, `deletion` (anything else opens `products`); `product` selects a root product (an unknown id selects nothing) |
| Page reads (GET): `Products`, `Product?productId`, `Hosts?productId`, `ProductTypes`, `ProductType?name`, `FolderTenant?folderId`, `Names?orphaned`, `StoreNames` | `ProductLogsController` | Cookie and administrator; the DTOs of `/api/v1`. `Products` answers `ProductLogsListItemDto[]` `{productId, productName, folderId, folderName, productType, logsInUse, unreadable}` |
| Page writes (POST, antiforgery): `SetProductType`, `AddLogName`, `RemoveLogName` (`{name, tenant}` in the body), `SetProductSources`, `SetFolderTenant`, `ReleaseOrphanedNames` | `ProductLogsController` | The request DTOs of `/api/v1` with the ids in the query |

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
| `src/server/HSMServer/Controllers/ProductLogsController.cs` | The page and its JSON actions |
| `src/server/HSMServer/Model/ProductLogsPage/ProductLogsPageViewModel.cs` | The tab, the selected product and the initial JSON |
| `src/server/HSMServer/Views/ProductLogs/Index.cshtml` | The tab shell, the Products and Names panes, the placeholders |
| `src/server/HSMServer/wwwroot/src/ts/product-logs/` | `api.ts` (fetch, antiforgery header, envelope), `dom.ts` (text-only helpers), `errors.ts` (422 keys to fields, banners), `products.ts`, `names.ts`, `index.ts` (tabs, deep links); imported by `wwwroot/src/index.js` |

## Storage / Persistence

None of its own. The revisions are those already stored with each product, type and the masking rules of all types.

## UI / Operator Visibility

`/ProductLogs`, admin only: Configuration → Product logs, or "Administer logs" next to the vmui links of a product or sensor page (shown to administrators even when the store is off, as the page also sets names and sources). Every change made there is in the Journal with the web user as the initiator.

## Dependencies

- Depends on: `product-logs/` (the model and the service), `log-store/` (the options and the disk cap), `log-catalog/` (the read path).
- Used by: the admin page (`ProductLogsController`).

## Tests

The matrix is in `tests.md` next to this file. In `src/tests/HSMServer.Core.Tests/`:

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
- `Controllers/ProductLogsControllerTests.cs` and `Views/EncodedOutputViewTests.cs`: the page (see `tests.md`).

## Known Issues / Limitations

- The Product types, Store, Hosts and Deletion tabs are placeholders: rules preview, the saved-query editor, volumes, hosts across products and deletion by filter are later steps (the saved queries have their backend, step 8.2).
- `GetProducts` (the picker) has no REST route or MCP tool.
- A product's revision covers its whole log model, so a sources draft is refused after a change of the product's names or type too. The page then reads the product again.
