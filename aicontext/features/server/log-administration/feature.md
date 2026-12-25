# Feature: Product logs: the administration page

> Owner: server | Last reviewed: 2026-12-11 | Canonical: yes
> Scope: the web page administrators use to run product logs (#2043, step 8 of epic #2034) and the backend seams it stands on. Step 8.1 added the seams; step 8.3 the page with its Products and Names tabs; step 8.4 the Product types tab; step 8.6 the Hosts tab.

---

## Overview

Product logs are administered through `ProductLogsAdministrationService` (`aicontext/features/server/product-logs/feature.md`), which the REST controller and the MCP tools already call with an API token. The admin page (`/ProductLogs`) calls the same service, with the web session instead of a token. Step 8.1 gave the service what the page needs:

1. **A cookie seam** (`IProductLogsAccess`), so a web administrator is let in without an API token, while `/api/v1` and `/mcp` stay bearer-only.
2. **`expectedRevision` on every whole-list write**, so two administrators editing the same list do not overwrite each other: the page keeps the draft on a 409.
3. **A read of the store's setup** (`GET /api/v1/logs/store`, `get_log_store`), so the Product types tab can offer the storage classes and show their retention and disk cap without reading the settings file. It answers from the settings of the server; the store is not asked.

Step 8.2 (the saved queries of a product type), the Store tab of step 8.6 and step 8.7 (deletion of stored lines by filter) moved to the branch `feature/2034-first-design-extras` (owner, 2026-12-10); see `aicontext/features/server/product-logs/feature.md` ("Moved to").

Step 8.3 added the page itself, with its Products and Names tabs; step 8.4 the Product types tab and step 8.6 the Hosts tab. With the two simple tabs of #2118 the page has six: Logs of a product, Logs of a type, Products, Names, Product types, Hosts.

### The simple tabs: Logs of a product, Logs of a type (#2118)

Under the module table of **Logs of a product**, the card **Hosts that ship this product's logs** (#2118 part 6d, `shipping-hosts.ts`, `shippingHosts` of the `Hosts` action): a row per host with Applied, Refused or Waiting, what it means in one sentence, and when its agent last reported ("2 minutes ago", the time in the title; "Silent for 3 hours" after 10 minutes). Without a host: "No agent ships this product's logs yet." and what to do. It never says which product's agent it is (`aicontext/features/server/product-logs/feature.md`, part 6d).

Two tabs placed first, before Products; `/ProductLogs` with no `?tab=` (or an unknown one) opens **Logs of a product** (owner, 2026-12-08), and every other tab stays reachable by its own link: `?tab=modules` and `?tab=kinds`, driven by `module-logs.ts` over the page actions `ProductModules` (GET), `SetProductModules` and `SetProductTypeModules` (POST, antiforgery), which call the same administration service as the REST routes. **Logs of a product**: a product picker and its module table, Module | Where the logs are | State (server 3.46.21: each module's root folder and containers, the type's default container greyed with Change, own entries with Reset to default), with "+ Add module", Remove and Save (the folders and the module containers with the revision they were read at; 422 field keys `modules[i].module` / `.folder` and `containers[i].name` mark the field). **Logs of a type**: a type picker, the tree module -> kind (+ Module, + Kind, Remove), and the kind editor: name, Reads from (Files: the mask under `<module folder>/`; Container: `<module containers>`), the module's default container while it has a container category, the parsing picker with "used by N kinds", "New parsing" (a copy for this kind alone), the parsing's name, start pattern and VRL (editing them changes the parsing for every kind that chooses it), and Save (the whole tree; parsings no kind chooses are dropped). A "State of" picker reads one product of the type and shows each module's state and the hosts reading each kind. The kinds applications declare (part 5c) are shown read-only in the tree with the origin `application`, from the product in "State of" or, with none chosen, from every product of the type; one that a kind set here of the same name overrides is marked so (its Override disabled), and a hint under the tree states the rule. Override on a declared kind (part 5d) adds it to the draft as a kind set here of the same module and name (the module too, when the tree has none), with the declared mask and its start pattern and VRL as a parsing (one of the tree with the same start pattern and VRL, or a new `<module>-<kind>`), opened in the kind editor; Save writes it as any tree edit, and it then wins on every product of the type under the same source ids, so hosts keep their read positions. Switch off on a declared kind (part 5e) puts it on the draft's list of switched-off kinds (greyed, marked "switched off", with Switch on only; disabled with the reason where the tree has a kind of the name, which wins anyway); Save writes the list with the tree, and the kind is then read on no product of the type, its read positions kept, so Switch on and Save read it again where the hosts stopped. Switched-off kinds no product shown declares now are listed under the tree, each with Switch on. On Logs of a product each declared kind of a reported row shows its own state, or that the type's kind overrides it, or that the type switched it off. Reopening a tab keeps an unsaved draft. The model and states: `aicontext/features/server/product-logs/feature.md` → *The module-folder path*.

### The Products tab

- **The picker** lists every root product with its folder, its product type, whether its logs are in use (a type, a name beyond its own, or a source) and whether its stored row cannot be read. It reads `ProductLogsAdministrationService.GetProducts`, a page-only read (no REST route or MCP tool yet). A filter narrows it by any of these words.
- **Product type**: a select of the types; setting one drops an unsaved sources draft after a confirmation, since the type decides which type sources exist.
- **Tenant of the folder**: the folder's own tenant, or empty for the shared default. A product in no folder has nothing to set.
- **Log names**: the product's names with tenant, origin and who added them. A name is added with an optional tenant (empty: the folder's) and removed by its row; the product's own name has no remove button.
- **Own sources**: edited as a list, one card per source with the fields of its kind (lists one per line). The kind select also offers the conventional root and all containers: either is listed once, switched off, with its kind fixed and (for the root) no path; enabling it again or narrowing its masks or names changes the conventional source instead. **Sources of the product type**: a checkbox per source of the type; unchecked ids are sent as `disabledTypeSourceIds`, and an id the type no longer has stays listed until it is unchecked. Both go in one `SetProductSources` with `expectedRevision` and `expectedTypeRevision`, the revisions the draft was read at.
  - A 409 shows "Changed by someone else" with the server's message and a Reload button; the draft stays on the page until the administrator reloads.
  - A names write made on the page while the draft is dirty moves the draft's base revision on only when the write's answer is exactly one revision later (only the page's own change happened). Any other change keeps the old base, so the save answers 409 rather than overwrite it.
- **Number fields** take whole numbers only: `1.5`, `2e3` or a word marks the field `is-invalid` with "A whole number." and leaves the draft as it was (the page never sends a value the administrator did not type); a save refuses to send while such a mark is on the page. The same holds on the Product types tab (`fields.ts`).
- **Effective sources**: what the hosts read (own, the type's, the conventional ones).
- **Hosts** (`logs/hosts`): one row per platform (linux, windows) with its configuration's state (and the reason when it is not composed), version, files and the sources it skipped with why; then each host with its platform, its version (current for its platform or not), whether it applied it, its problem and the state of each of its sources. A 503 (no host configuration served) shows as a banner in the card.

- **One product at a time.** Picking a product clears the panel until the new one is read, and advances a selection generation. Every async step (the product, its type, its folder tenant, its hosts, and the answer of each write) captures the generation before it awaits and drops its answer when it changed, so a slow answer for the product picked before never lands on the one picked after, and a save always goes to the product on the page. Two answers for the same product apply in revision order. The product list and the Names tab drop a load that a newer one overtook.

### The Names tab

- Every log name, with its tenant, product (a link that opens the product on the Products tab) and origin, filtered by name or product.
- The names of deleted products, one row per product, with Release (all its names at once). The question before a release says that the next product that takes a released name can read the old product's log lines until their retention ends. When the store's setup (`Store`) gives the retention of every class, it adds the longest one in days, rounded up; with an unknown one (an existing store may have none set), no store, or a setup that could not be read, it adds nothing. It never gives a date: `aicontext/features/server/product-logs/feature.md` (Invariants) says why.
- The names the last store listing found that are attached to no product, each with a product picker and Attach, which is `AddLogName` with the store name and its tenant. A note says when the store is not configured or not listed yet.
- After an Attach (or a Release), the product open on the Products tab is read again when it is the one changed, as this page's own write: a dirty sources draft stays, and its base revision follows only when the answer is exactly one revision later.

### The Product types tab (step 8.4)

- **The picker** lists every type with the number of its products. **New product type**: a name and a description (`CreateProductType`; 422 under `name`, `description`). The open type shows its revision and its products, its **description** (`UpdateProductType`) and **Delete the type** after a confirmation (`DeleteProductType`; a type products still have answers 409, shown in the type's summary). A created or deleted type updates the type select of the Products tab.
- **Sections**, deep-linked as `?tab=types&type=<name>&section=rules|sources|masking` (`ProductLogsPageViewModel` keeps a type only when it is one of the types, compared exactly, and opens `rules` for any other section):
  - **Rules.** The parsing rules as a structured editor: each rule's id, module and kind globs and its steps in order, one row per step with the members of its kind (`parse` with its parser, source and, for `regex`, pattern; `set` with field, value or source and a `key=value` lookup table; `rename`; `convert` with its target; `timestamp` with its strptime format; `drop` with its values). Rules and steps move up and down. **Edit as JSON** switches the parsing rules to a text area, the fallback for anything the editor does not show; the page opens in it when the stored rules hold a step kind or a member the editor does not know, and goes back only when the JSON parses as an array the editor covers. **Storage classes**: the class routes (module and kind globs, class) and the default class, as selects of the store's classes from `Store` (`GET logs/store`), or text fields while the store is off. **What is not kept**: every `drop` step (module and kind of its rule, field, values), whose values are edited in place, removed ("Keep these lines", taking the rule when it was its only step) or added as a new rule of one drop step. **What a product's hosts get**: the transforms the saved rules make for a product of the type (`HostRules`, the `hostRules` read). All of it, with the type's own masking, is one write, `SetProductTypeRules` with `expectedRevision`.
  - **Sources.** The type's sources as a list of the Products tab's source cards (`sources.ts`, shared), without the conventional ones (they belong to products). `SetProductTypeSources` with `expectedRevision`.
  - **Masking.** The type's own masking rules (FIX tags, JSON keys, a regular expression and its replacement), saved with the rules; and the **masking of all types**, its own whole-list write (`SetMaskingRules` with its own revision, after a confirmation, since it applies to every product), with the unreadable-row banner of `MaskingRules`.
- **Drafts and revisions.** Every section is a whole-list draft with the revision it was read at, sent back as `expectedRevision`. A 409 shows "Changed by someone else" with the server's message and a Reload; the draft stays until the administrator reloads. The rules, the sources and the description share the type's revision: after one of them is saved, another dirty draft's base moves on only when the answer is exactly one revision after the base it was saved against. A 422 maps each key to the field that carries it; a type's rules write marks fields in both the Rules section and the type's masking. Picking a type advances a selection generation, as on the Products tab, and drops answers for the type picked before; switching with a dirty draft asks first.
- **An editor is locked while its write is out.** A save (or Create, Set, Add, Delete) disables the fields and buttons of its editor (`aria-busy` on it) until the answer is applied, on both tabs (`whileSaving` in `dom.ts`): the answer replaces the draft, so an edit typed meanwhile would be lost, and a second click cannot send the write twice. Only the controls the lock disabled are enabled again; a control the page itself enables or disables meanwhile (the folder tenant of a product without a folder, Add of what is not kept in raw JSON) goes through `setEnabled` and ends as the page asked.

### The Hosts tab (step 8.6)

- Every host that reports its log configuration, across products and platforms, one row each: host, product (a link to it on the Products tab), platform, the version it reports and the current one of its platform, its state, its problems, the sources its platform's configuration skips (with the reason) and when it last reported. It is `AllHosts` (`GET logs/hosts`, `list_log_hosts`).
- The Problems cell (#2101): the host's configuration problem, then each source the host reports in a state other than `ok` (`sourceProblems`, from its `Product logs/Sources/<component id>` sensors), as `<source>: <state> — <detail>`, red for `error`; a source sensor last posted more than 5 minutes before the host's `Configuration` is one the host no longer runs (removed or renamed: the server keeps its sensor) and is left out (PR #2113 review). Last, on its own line, the host's local Vector configuration (#2118 part 8, `localConfig`): the comment of the host's `Configuration` sensor when it starts `Local Vector config on this host:`, e.g. `Local Vector config on this host: 2 files, valid. Not managed by HSM.` (grey), or `..., invalid: <first error line>. Not managed by HSM. Vector keeps its last good configuration; HSM's changes wait until it is fixed.` (red, `localConfigValid` false). The Hosts tab and not "Logs of a product": the folder is a host's, and the Hosts tab is the one with a row per host (the other lists a product's modules). Nothing for an agent before Linux 0.18.8 or Windows 0.9.8, which sends no comment. A source Vector does not read, or a docker source with a container it no longer reads, shows there, e.g. `src-containers: error — container shop-seq (5d20c97e41ab) is not read: its logging driver is 'local', and only json-file keeps the log where the agent reads it` (#2208).
- The state: `current` (it applied the version composed now), `behind` (it applied another version, or one of no known platform), `notApplied` (it reported a version it did not apply), `unknown` (no version).
- Filters by product, platform (`linux`, `windows`, `unknown`) and state, a page of 100 at a time with Previous and Next; the filters are in the address (`?tab=hosts&product=&platform=&state=`).
- Only hosts that reported are listed: a product without reporting hosts has no row.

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
- **Data from outside is text.** Log names, store names (any holder of a write login can write any name), source paths, descriptions, type names, rule text, patterns and values reach the page as JSON only: the initial data is a `<script type="application/json">` block serialized by System.Text.Json with its default encoder (`<` and `>` are `\u003C` and `\u003E`), and the scripts render with `textContent`, text nodes and `setAttribute` (`dom.ts` refuses `on*`, `style` and non-relative URLs; only an Open logs link may be absolute, http or https, because the setting "VictoriaLogs address" makes it so: `setLogsAddress`). Links are relative paths with `encodeURIComponent`; there is no iframe.
- **The journal names the person.** Writes through the cookie seam are journaled with the web user's name, the way token writes name the token's owner (`ChangeSetRecorder.InitiatorOf` reads both).
- **A stale revision changes nothing.** The whole-list writes are a type's rules and sources, a product's sources, and the masking rules of all types. `ProductLogsService` compares `expectedRevision` with the stored revision under its lock. A difference is the 409 the type's rules already answered ("changed meanwhile … read it again"). Absent means no check.
  - The revisions are those the reads already return. A product's is the revision of its whole log model: a change of its type or names also makes a sources draft stale.
  - A product's sources also take `expectedTypeRevision`: its `disabledTypeSourceIds` name sources of its type, and a change of the type (its sources, rules or description) advances only the type's revision. `GET products/{id}/logs` returns `productTypeRevision` for the page to echo back. A product without a type refuses any value (409); absent means no check.
- **The hosts read changes nothing and is bounded.** It is paged (at most 500 rows). An invalid `platform`, `state`, `offset` or `limit` is a 400 with that key.
- **The store read never carries an address, a login, a user part or a secret.** `LogStoreDtoMapper` builds the answer field by field from `LogStoreOptions`; a target's addresses and logins have no field to land in.
- **Nothing of HSM deletes lines from the store.** There is no client, route, MCP tool or page for it, and the bundled stores run without `-delete.enable`, so they refuse their delete API (400) even inside the compose network; Caddy answers 404 to `/logs/<class>/delete/*` for everyone (`caddy/test-log-store.sh`). A line leaves the store with its class's retention or disk cap.
- **No log holds an MCP tool's arguments.** `AddHsmMcpServer` floors the `ModelContextProtocol` log categories at Information (`McpLogFloor`). Below it the SDK writes whole JSON-RPC messages, tool arguments included, through its "...Sensitive" log variants. The floor is not a logging filter: it wraps the application's `ILoggerFactory`, so no configuration (a more specific category, a provider's own level) turns it back on.

## API / Public Contracts

| Contract | Location | Notes |
|---|---|---|
| `IProductLogsAccess`, `TokenProductLogsAccess`, `CookieAdminAccess` | `src/server/HSMServer/Model/ManagementApi/ProductLogs/ProductLogsAccess.cs` | The seam; the twins are internal, for the page's controller in the same assembly |
| `expectedRevision?` on `SetProductLogSourcesRequestDto`, `SetLogProductTypeSourcesRequestDto`, `SetLogMaskingRulesRequestDto` | `ProductLogsDtos.cs`; MCP `set_product_log_sources`, `set_log_product_type_sources`, `set_log_masking_rules` | Optional and additive; joins the existing ones on the type's rules and sensors |
| `expectedTypeRevision?` on `SetProductLogSourcesRequestDto`; `productTypeRevision` on `ProductLogsDto` | `ProductLogsDtos.cs`; MCP `set_product_log_sources`, `get_product_logs` | Optional and additive: the type's revision the disabled ids were chosen against |
| `GET /api/v1/logs/store`, MCP `get_log_store` | `ProductLogsApiController.GetLogStore`, `ProductLogsMcpTools.GetLogStore`, `LogStoreDtos.cs` | Read rights. `{mode, readPath, defaultClass, classes[{name, retentionDays, maxDisk, nameField, streamFields, tenants[{tenant, streamFields}]}]}`, from the settings only |
| `GET /api/v1/logs/hosts?productId=&platform=&state=&offset=&limit=`, MCP `list_log_hosts` | `ProductLogsApiController.GetLogHosts`, `ProductLogsMcpTools.ListLogHosts`, `LogHostsDtos.cs` | Step 8.6. Read rights; `limit` 1 to 500 (default 100). `{total, offset, limit, hosts[{productId, productName, host, platform, version, currentVersion, applied, state, configuration, problem, status, skippedSources[{sourceId, reason}], sourceProblems[{componentId, sourceId, state, detail}], localConfig, localConfigValid, lastSeen}]}`; `localConfig` (#2118 part 8) is the host's local Vector configuration line as the agent wrote it, `localConfigValid` whether it validates (both null when the agent reports none); `sourceProblems` (#2101) are the host's sources reported in a state other than `ok`; 503 when the server serves no host configuration |
| `GET /ProductLogs?tab=&product=` | `ProductLogsController.Index`, `Views/ProductLogs/Index.cshtml`, `ProductLogsPageViewModel` | The page; `tab` is one of `modules`, `kinds`, `products`, `names`, `types`, `hosts` (none or anything else, the `store` and `deletion` of earlier builds included, opens `modules`); `product` selects a root product (an unknown id selects nothing) |
| Page reads (GET): `Products`, `Product?productId`, `Hosts?productId`, `ProductTypes`, `ProductType?name`, `FolderTenant?folderId`, `Names?orphaned`, `StoreNames` | `ProductLogsController` | Cookie and administrator; the DTOs of `/api/v1`. `Products` answers `ProductLogsListItemDto[]` `{productId, productName, folderId, folderName, productType, logsInUse, unreadable}` |
| Page writes (POST, antiforgery): `SetProductType`, `AddLogName`, `RemoveLogName` (`{name, tenant}` in the body), `SetProductSources`, `SetFolderTenant`, `ReleaseOrphanedNames` | `ProductLogsController` | The request DTOs of `/api/v1` with the ids in the query |
| `GET /ProductLogs?tab=types&type=&section=` | `ProductLogsController.Index`, `ProductLogsPageViewModel.TypeName`, `Section` | Step 8.4: `type` opens a type (only one of the types, compared exactly); `section` is one of `rules`, `sources`, `masking` (anything else opens `rules`) |
| Page reads of the types tab (GET): `Store` (the Names tab reads it too), `MaskingRules`, `HostRules?productId` | `ProductLogsController` | The service's reads |
| `GET /ProductLogs?tab=hosts&product=&platform=&state=`; page read (GET) `AllHosts?productId&platform&state&offset&limit` | `ProductLogsController`, `ProductLogsPageViewModel.HostPlatform`, `HostState` | Step 8.6: the filters of the Hosts tab (a value the list does not know is dropped); the read is the service's, with the REST 400 keys |
| Page writes of the types tab (POST, antiforgery): `CreateProductType`, `UpdateProductType?name`, `DeleteProductType?name`, `SetProductTypeSources?name`, `SetProductTypeRules?name`, `SetMaskingRules` | `ProductLogsController` | The request DTOs of `/api/v1`; the same 422 keys and 409 as REST. `CreateProductType` answers 200 with the type (REST: 201), `DeleteProductType` 200 with it (REST: 204) |

The fields of `logs/store`:

- `mode` is `off`, `existing` or `bundled`.
- `readPath` is how readers outside HSM reach the store (`store`, `gate`, `none`, `off`).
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
| `src/server/HSMServer/Model/ManagementApi/ProductLogs/LogStoreDtos.cs` | The wire shape of the store's setup and its mapper |
| `src/server/HSMServer/Model/ManagementApi/ProductLogs/LogHostsDtos.cs` | Step 8.6: the hosts list of all products |
| `src/server/HSMServer.Core/ProductLogs/ProductLogsService.cs` | The revision checks of the whole-list writes |
| `src/server/HSMServer/ServerConfiguration/Sections/LogStoreConfig.cs` | `MaxDiskVariable`, the disk cap read for display |
| `src/server/HSMServer/Controllers/ProductLogsController.cs` | The page and its JSON actions |
| `src/server/HSMServer/Model/ProductLogsPage/ProductLogsPageViewModel.cs` | The tab, the selected product and the initial JSON |
| `src/server/HSMServer/Views/ProductLogs/Index.cshtml` | The tab shell and the panes (the Hosts tab's ids are `plAllHosts*`, as `plHosts*` are the Products tab's) |
| `src/server/HSMServer/wwwroot/src/ts/product-logs/` | `api.ts` (fetch, antiforgery header, envelope), `dom.ts` (text-only helpers), `errors.ts` (422 keys to fields, banners), `fields.ts` (labelled fields with their 422 keys; whole numbers only), `lists.ts`, `sources.ts` (the source cards of both tabs), `masking.ts`, `rules.ts`, `products.ts`, `names.ts`, `types.ts` (the Product types tab), `hosts.ts` (step 8.6), `index.ts` (tabs, deep links); imported by `wwwroot/src/index.js` |

## Storage / Persistence

None of its own. The revisions are those already stored with each product, type and the masking rules of all types.

## UI / Operator Visibility

`/ProductLogs`, admin only: Configuration → Product logs, or "Administer logs" next to the vmui links of a product or sensor page (shown to administrators even when the store is off, as the page also sets names and sources). Every change made there is in the Journal with the web user as the initiator.

## Dependencies

- Depends on: `product-logs/` (the model and the service), `log-store/` (the options and the disk cap), `log-read-gate/` (the read path).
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
- `LogStore/LogStoreConfigTests.cs`: the disk cap.
- `Swagger/ManagementApiSwaggerTests.cs`: the status codes of `logs/store`.
- `Mcp/HsmMcpServerRegistrationTests.cs`, `Mcp/HsmMcpWireTests.cs`: the tool count (78) and names; the SDK logs no tool argument under the server's Trace level.
- `Controllers/ProductLogsApiControllerTests.Hosts.cs`: the Hosts tab's read (step 8.6, see `tests.md`).
- `Controllers/ProductLogsControllerTests.cs` and `Views/EncodedOutputViewTests.cs`: the page, its Product types tab included (see `tests.md`).
- `ProductLogs/StoredJournalRecordsTests.cs`: the journal records of the removed features of earlier builds (see `tests.md`).

## Known Issues / Limitations

- The hosts list is built from each product's host states in memory on every read, then filtered and paged; it is not indexed.
- `GetProducts` (the picker) has no REST route or MCP tool.
- The structured step editor covers the step kinds and members of today's model; anything else (a new member, a kind the page does not know) is edited as JSON.
- A product's revision covers its whole log model, so a sources draft is refused after a change of the product's names or type too. The page then reads the product again.
