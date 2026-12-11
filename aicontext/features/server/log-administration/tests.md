# Tests: product logs administration page

> Owner: server | Last reviewed: 2026-12-11 | Canonical: yes

The page of #2043 (step 8.3: the shell, Products and Names; step 8.4: the Product types tab; step 8.6: the Hosts tab) and the seams of step 8.1. The seams' own matrix is in `feature.md` (Tests); this file covers the page.

## Controller (`Controllers/ProductLogsControllerTests.cs`)

Over the real log model, cache and configuration database, with a cookie `User` as the caller:

- **Administrators only, twice.** The controller derives from `BaseController` (`[Authorize]`), carries `[AuthorizeIsAdmin]`, and nothing on it or its actions is `[AllowAnonymous]`. The attribute answers a viewer 401 and lets an administrator in. A viewer let past it is refused every action by the seam (403, `forbidden`), nothing changes, no journal record, and the token evaluator is never asked.
- **Every action, administrator.** Every action answers 200 without the token evaluator, and every journal record names the web user (`InitiatorInfo.AsUser("web-admin")`). A reflection test keeps the operations table equal to the controller's actions.
- **Antiforgery.** Every action declares an HTTP verb (an action without one would answer POST unchecked); every action that is not a GET carries `[ValidateAntiForgeryToken]`; nothing carries `[IgnoreAntiforgeryToken]`. Every GET changes nothing (no record, same snapshot).
- **The REST envelopes.** For an invalid tenant, a padded name, an unknown type, an unknown source kind (`sources[1].kind`), a short folder tenant and an invalid tenant on remove, the page and `/api/v1` answer the same status (422), `error` and `details` keys.
- **409.** A sources draft read before someone else saved is the same 409 body as REST (`changed meanwhile`) and changes nothing; so is one whose type changed since (`expectedTypeRevision`); read again, the same draft saves.
- **The picker.** `Products` lists a typed product with its type and logs in use, and an idle one without.
- **The page.** `Index("products", id)` selects the product; `NAMES` opens the names tab; no tab or an unknown one opens `modules`, and so do `store` and `deletion`, the tabs that left the page (#2034), and an unknown product selects nothing. The Playwright `admin_page_access` spec checks that the page from the menu opens on `modules` with `modules`, `kinds` first in the strip, and that the Products tab still opens by a click. The initial JSON of a product named `<img src=x onerror=alert(1)>…` has no `<` or `>` (`<` escapes) and parses back to the name.
- **Attach and remove.** A name added with a tenant (the Attach of a store name) is a name of the product and in `Names`; removing it with its tenant takes it away.
- **The Product types tab (8.4).** The operations table holds its reads (`Store`, `MaskingRules`, `ProductTypeSensors`, `HostRules`) and writes (`CreateProductType`, `UpdateProductType`, `DeleteProductType` of a type no product has, `SetProductTypeSources`, `SetProductTypeRules`, `SetMaskingRules`, `SetProductTypeSensors`), so the admin-only, antiforgery, journal and GET-changes-nothing tests above cover them; the snapshot also holds the revisions of the masking of all types and of the type's sensors.
  - **422 as REST:** rules refused by the model (`parsingRules[0].steps[0].pattern`, `parsingRules[1].steps[0].values`, `maskingRules[0].pattern`, `classRoutes[0].class`, `defaultClass`) and by the mapper (`parsingRules[0].steps[1].kind`), type sources (`sources[0].include`), the masking of all types (`rules[1].kind`), sensors (`sensors[0].periodMinutes`, `sensors[1].name`) and a bad type name: the page and `/api/v1` answer the same status, `error` and keys, and nothing is journaled.
  - **The store's dry run:** a store that refuses every query is the 422 of REST under `sensors[0].filter` (with the store's message); a count saved under a name and then sent as an average is the 422 under `sensors[0].stat` ("Rename it"); a store that cannot be reached saves and names the sensor in `unchecked`.
  - **409 as REST:** the rules, the type's sources, the masking of all types and the sensors read by the page and saved by someone else meanwhile: each stale write is the same 409 body as REST (`changed meanwhile`), journals nothing and changes nothing; read again, the rules and the masking save.
  - **Deep link:** `Index("types", null, type, "SENSORS")` opens the type and the `sensors` section, also in the JSON block; a type name in another case selects nothing and an unknown section opens `rules`.
  - **Fail-first:** without `[ValidateAntiForgeryToken]` on `SetProductTypeRules`, without `[HttpGet]` on `Store`, without the cookie seam on a write, or with `?type=` taken unchecked, these tests fail.

## The MCP SDK's logs

`Mcp/HsmMcpWireTests.Wire_NoLogOfTheSdk_HoldsAToolsArguments_UnderTheServersTraceLevel` sends a real tools/call of `get_log_product_type` with a marker as its argument through the in-memory host at Trace. No captured log holds the marker, and no `ModelContextProtocol` log is below Information. A second case adds configuration that asks for `ModelContextProtocol.Server.McpServer` at Trace (for every provider and for the capturing one) and a code filter at Trace: the same holds. **Fail-first:** without the floor in `AddHsmMcpServer`, the SDK's Trace log of the received message holds the argument.

## The Hosts tab (step 8.6)

`Controllers/ProductLogsApiControllerTests.Hosts.cs`, over the real log model:

- `logs/hosts` lists the hosts of two products with platform, versions, state, problem, skipped sources and the sources reported in another state than `ok` (#2101: a source `error` with its comment is listed, an `ok` one is not, nor one last posted an hour before the host's report), the local Vector configuration line of each host (#2118 part 8: valid on a Linux host, invalid on a Windows one, none on a host whose agent sends no comment), filtered by product, platform and state and paged; `list_log_hosts` is its twin and refuses a token that is not an administrator's. A platform, state, offset or limit out of bounds is 400 on its key; without a host configuration service it is 503.

`ProductLogsApiControllerTests` and `ProductLogsControllerTests` hold the action in their operations tables (admin only, GETs change nothing) and the service's seam table. `ProductLogsControllerTests` also opens `?tab=hosts&platform=&state=` (an unknown value is dropped) and answers the page read's 400 keys as REST.

## Playwright: `product_logs/hosts.spec.ts`

Against a local server with no reporting host: the hosts' answers are played back with `page.route`.

- **Hosts.** `?tab=hosts&platform=linux&state=behind` opens the tab with those filters and sends them (offset 0); a host and its problem with markup show as text, and a source it reports in error as `src-containers: error — <detail>` (#2101); Next asks for offset 100; changing a filter starts at offset 0 again and moves the address.
- **The server itself.** `AllHosts?limit=501` is 400 under `limit`; the Hosts tab says no host matches and the Products tab's own hosts table stays empty.

## What the removed deletion by filter left (#2034)

- `ProductLogs/StoredLogDeletionRecordsTests.cs`: the journal records of deletions an earlier build ran (`Log deletion`: a started task and one the store refused) and stopped (`Log deletion stopped`), put into a real journal database byte for byte as that build wrote them. The server lists and opens them, writes records of its own beside them, restarts, and each record is byte for byte as it was. The feature had no other rows.
- `JournalAdministrationServiceTests.ListRecords_RecordOfTheRemovedLogDeletion_*`: both records list by kind and entity and open through the journal's administration service.
- `LogStore/LogStoreConfigTests.cs`: an existing store's `Delete` logins are still read and checked (a bad secret name switches the logs off) and kept by the resave of every start.
- `caddy/test-log-store.sh`: the bundled store refuses its own `/delete/active_tasks`, `run_task` and `stop_task` (400) inside the compose network; through Caddy `/logs/short/delete/run_task`, `active_tasks`, `stop_task` (with and without `task_id`), `delete/`, `DELETE/run_task` and two `..` paths to `delete/run_task` are 404 by GET and POST, anonymous, as a reader, as an administrator and with the write login, on `hsm.example.com` and the catch-all; the class without write logins (`long`) goes to the app; the line is still there. **Fail-first:** a Caddy image with `/logs/<class>/delete/*` added to the read allow-list fails ("path /logs/short/delete/run_task: status 400, expected 404").

## Views (`Views/EncodedOutputViewTests.cs`)

- `Views/ProductLogs/Index.cshtml` renders a product, folder and type named `<img src=x onerror=alert(1)>` plus `</script><script>alert(2)</script>`: no `<img src=x`, one `</script>` only (the block's own), the antiforgery input, and the JSON block parses back to the exact name. The type to open (`typeName`, the same markup) and the section are in the block the same way, and the Product types pane is markup of the view only.
- The Hosts pane (step 8.6) is markup of the view only; the Store and Deletion panes and tabs are not on the page (#2034); no tab says "coming" any more. `?tab=hosts` carries a known platform in the JSON block and drops an unknown state. No id of the page is used twice. **Fail-first:** with the Hosts tab's first ids (`plHosts`, `plHostsBanner`, already the Products tab's per-product hosts table) the test fails; Playwright had shown the tab writing into the hidden Products table.
- `Views/Home/_MetaInfo.cshtml` of a product shows `administerLogs_<id>` to an administrator and not to a viewer.

## REST twin (`Controllers/ProductLogsApiControllerTests.cs`)

- `GetProducts` is in the service's operations table: it takes the seam, a cookie administrator reads it, a cookie viewer is refused.
- A product's sources listing `convention:root` (switched off) and `convention:containers` (with names) are saved with the origin `convention`, and an entry with another id that claims `convention` on the wire is an administrator's; the effective sources carry the listed conventional ones; the MCP twin maps the same. A type's sources listing `convention:root` are refused under `sources[0].id` only.

## Playwright (`src/tests/Autotests/product_logs/`)

- `admin_page_access.spec.ts`: an administrator opens the page from Configuration; the Store and Deletion tabs are not on it, their old addresses (`?tab=store`, `?tab=deletion`) open the page as it opens itself and their page reads are 404; `?tab=names` opens Names; a POST without the token is 400; a viewer has no menu item, gets 401 for the page and for `Products`.
- `names_sources.spec.ts` (serial, one product): the product page's "Administer logs" deep-links the product; a name `<img src=x onerror=alert(1)>…` shows as text on both tabs with no `img` element and no alert, its product link opens the Products tab, and it is removed; a folder source without a mask gets `is-invalid` on its mask field, then saves and appears in the effective sources; a draft saved after another write gets "Changed by someone else", keeps the typed value, and Reload drops it; the conventional root added from the kind select is saved switched off and shows so in the effective sources; with the first product's type request held (`page.route`) and its answer given a source in flight, picking a second product and then releasing the held answer leaves the second product's name, picker and (empty) sources on the page, and Save sends the second product's id with its own empty list (red on the bundle before the selection generation: the first product's source appeared). Releasing the names of a deleted product asks with the exact text, for a store's setup played back with `page.route`: every retention known (the longest in days), one or all of an existing store's unknown, no store, and a setup that could not be read (no days in each); cancelled, nothing is sent and the names stay; confirmed, they are released.

- `types_tab.spec.ts` (serial, one type created and deleted by the spec): a type is created from the tab (the address follows `?tab=types&type=&section=rules`); a parse rule whose pattern names no group gets `is-invalid` on its pattern and changes no revision; fixed, it saves (revision + 1) and reads back with the id the server gave; a type source's fingerprint lines `1.5` is marked and the save sends nothing until it is `3`, which reads back; rules saved after another write (a POST with the page's token at the read revision) show "Changed by someone else", keep the typed value, and Reload brings the other write (its default class); a sensor whose save is answered with the store's dry-run refusal (played back with `page.route`, no store runs locally) shows it on its filter and stays dirty, a filter with a pipe is the server's own 422 on the filter, a fixed one saves, and the same name as an average is refused on its statistic with "Rename it"; with the sensors save held (`page.route`), the sensor's fields, Add and Save are disabled and the card `aria-busy`; released, the answer is applied, the fields are enabled again holding what was sent and the draft is clean, and an edit typed then stays (red on the bundle before the lock: the field stayed enabled during the save); a drop value and a sensor name made of markup read back as text with no `img` element and no alert; the type is deleted after a confirmation that names it.

Run against a local server: see `aicontext/architecture/testing.md` (E2E).
