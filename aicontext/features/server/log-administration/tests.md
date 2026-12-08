# Tests: product logs administration page

> Owner: server | Last reviewed: 2026-12-06 | Canonical: yes

The page of #2043 (step 8.3: the shell, Products and Names; step 8.4: the Product types tab; step 8.5: the rules preview; step 8.6: the Store and Hosts tabs; step 8.7: the Deletion tab) and the seams of step 8.1. The seams' own matrix is in `feature.md` (Tests); this file covers the page.

## Controller (`Controllers/ProductLogsControllerTests.cs`)

Over the real log model, cache and configuration database, with a cookie `User` as the caller:

- **Administrators only, twice.** The controller derives from `BaseController` (`[Authorize]`), carries `[AuthorizeIsAdmin]`, and nothing on it or its actions is `[AllowAnonymous]`. The attribute answers a viewer 401 and lets an administrator in. A viewer let past it is refused every action by the seam (403, `forbidden`), nothing changes, no journal record, and the token evaluator is never asked.
- **Every action, administrator.** Every action answers 200 without the token evaluator, and every journal record names the web user (`InitiatorInfo.AsUser("web-admin")`). A reflection test keeps the operations table equal to the controller's actions.
- **Antiforgery.** Every action declares an HTTP verb (an action without one would answer POST unchecked); every action that is not a GET carries `[ValidateAntiForgeryToken]`; nothing carries `[IgnoreAntiforgeryToken]`. Every GET changes nothing (no record, same snapshot).
- **The REST envelopes.** For an invalid tenant, a padded name, an unknown type, an unknown source kind (`sources[1].kind`), a short folder tenant and an invalid tenant on remove, the page and `/api/v1` answer the same status (422), `error` and `details` keys.
- **409.** A sources draft read before someone else saved is the same 409 body as REST (`changed meanwhile`) and changes nothing; so is one whose type changed since (`expectedTypeRevision`); read again, the same draft saves.
- **The picker.** `Products` lists a typed product with its type and logs in use, and an idle one without.
- **The page.** `Index("products", id)` selects the product; `NAMES` opens the names tab; no tab or an unknown one opens `modules`, and an unknown product selects nothing. The Playwright `admin_page_access` spec checks that the page from the menu opens on `modules` with `modules`, `kinds` first in the strip, and that the Products tab still opens by a click. The initial JSON of a product named `<img src=x onerror=alert(1)>…` has no `<` or `>` (`<` escapes) and parses back to the name.
- **Attach and remove.** A name added with a tenant (the Attach of a store name) is a name of the product and in `Names`; removing it with its tenant takes it away.
- **The Product types tab (8.4).** The operations table holds its reads (`Store`, `MaskingRules`, `ProductTypeSensors`, `ProductTypeQueries`, `ProductQueryLinks`, `HostRules`) and writes (`CreateProductType`, `UpdateProductType`, `DeleteProductType` of a type no product has, `SetProductTypeSources`, `SetProductTypeRules`, `SetMaskingRules`, `SetProductTypeSensors`, `SetProductTypeQueries`), so the admin-only, antiforgery, journal and GET-changes-nothing tests above cover them; the snapshot also holds the revisions of the masking of all types and of the type's sensors and queries.
  - **422 as REST:** rules refused by the model (`parsingRules[0].steps[0].pattern`, `parsingRules[1].steps[0].values`, `maskingRules[0].pattern`, `classRoutes[0].class`, `defaultClass`) and by the mapper (`parsingRules[0].steps[1].kind`), type sources (`sources[0].include`), the masking of all types (`rules[1].kind`), sensors (`sensors[0].periodMinutes`, `sensors[1].name`), queries (`queries[0].name`, `queries[1].query`) and a bad type name: the page and `/api/v1` answer the same status, `error` and keys, and nothing is journaled.
  - **The store's dry run:** a store that refuses every query is the 422 of REST under `sensors[0].filter` (with the store's message) and `queries[0].query`; a count saved under a name and then sent as an average is the 422 under `sensors[0].stat` ("Rename it"); a store that cannot be reached saves and names the sensor and the query in `unchecked`.
  - **409 as REST:** the rules, the type's sources, the masking of all types, the sensors and the queries read by the page and saved by someone else meanwhile: each stale write is the same 409 body as REST (`changed meanwhile`), journals nothing and changes nothing; read again, the rules and the masking save.
  - **Query links:** without a type a product has none; with a bundled store behind the gate, each saved query (ids `query-1`, `query-2`, names as data) has one link per class in tenant `0:0`, the query limited to the product (scope `product`) and `path` a relative `/logs/<class>/select/vmui/#/?query=` holding the encoded query, never the absolute address; a query with a union pipe is scope `type`; a store other than the bundled one gives no links.
  - **Deep link:** `Index("types", null, type, "SENSORS")` opens the type and the `sensors` section, also in the JSON block; a type name in another case selects nothing and an unknown section opens `rules`.
  - **Fail-first:** without `[ValidateAntiForgeryToken]` on `SetProductTypeRules`, without `[HttpGet]` on `Store`, without the cookie seam on `SetProductTypeQueries`, with the catalog's absolute vmui address as `path`, or with `?type=` taken unchecked, these tests fail.

## The rules preview (step 8.5)

`Controllers/ProductLogsApiControllerTests.Preview.cs` runs over the real log model. It uses a value `hunter2-…` that must not appear wherever the tests look for it.

- **Who and how.**
  - Both controllers carry `[ResponseCache(NoStore = true, Location = None)]`, and the preview actions do not override it.
  - A caller who is not an administrator (token or cookie) gets 403, the MCP tool refuses the same token with an error, and nothing is journaled.
  - The page action is a POST with `[ValidateAntiForgeryToken]` (pinned with every page write by `ProductLogsControllerTests.EveryActionThatIsNotAGet_ValidatesTheAntiforgeryToken`), and both preview actions are in the page's and the service's operations tables, whose tests refuse a viewer every action.
  - The action is in both authorization tables, the page's operations table and the service's seam table. It is a read: a read-only administrator token previews, and the preview's record is the only journal record a read makes.
- **Journaled as a read.** One record, `Rules preview` = `2 line(s) pasted`. It names the initiator and holds no line.
- **404 and 400.** An unknown type is 404. A draft that a save refuses is 400 with the save's keys.
- **Limits.**
  - 50 lines pass; 51 are refused under `lines`.
  - A message of exactly 32 KB passes. One that is one byte over in UTF-8, with as many characters, is refused under `lines[0].message`.
  - These are refused too: a module over 1024 characters, a line without a message, a null line, no lines, and lines sent with `fromStore`.
  - No error holds the line, and a refused preview journals nothing.
- **Never the line as sent.**
  - The rules run in this order: the type's saved masking (although the draft drops it), then the draft's own masking, then the draft's parsing on the masked text. The result is `user=bob password=*** token=[draft]`, with fields `user` and `pw = ***`. The fired rules are `masking/type`, `masking/draft` and `parsing/draft`, and the serialized answer holds no secret.
  - A credential no rule masks is redacted (`redactions: 1`).
  - A pattern .NET cannot read (`(?x)`) is one `ruleProblems` entry with kind, scope and id. The line names the failed rule; the request is not a 500.
- **The body bound.** Both preview actions carry `BoundedBody(MaxPreviewBodyBytes)`, and the bound is 14,717,440. The largest request the limits admit (50 lines whose message, module and kind are all control characters, each written as six bytes) fits the bound without the draft's share and is previewed. The filter answers 413 `payload_too_large` for 1001 bytes against 1000, with a Content-Length and chunked, and never calls the action; at 1000 bytes it calls it with the same body. **Fail-first:** a filter that only calls the action, and the page action without the attribute, fail all three.
- **The deadline.** A deadline already spent answers no line, `notPreviewed: 2` and `deadlinePassed: true`; one in time answers both lines and `deadlinePassed: false`.
- **Nothing is logged.** An NLog capture of every logger at Trace (message and exception) sees no line in any of these cases:
  - a masking rule fails every line closed;
  - a step and a parser fail;
  - one class of the store answers a line and the other fails with a message quoting it. The status is `partial`, with the failure listed as `long (0:0): InvalidResponse`.

  The wire shapes' `ToString` never prints a line.
- **From the store.**
  - One query per class of the products' tenant. Each query:
    - takes its target (and so the read login) from the options;
    - asks for `maxRows` 50;
    - has `Start`/`End` set to the 24 hours before the clock, and the 5 s timeout;
    - has `| limit 50 |` in the query;
    - has the type's product in the scope and not another product.
  - The answer holds the newest 50 lines of both classes, newest first and masked.
  - Two lines over 32 KB are left out and counted.
  - It is journaled as `50 line(s) from the store`.
  - A type without products reads nothing (`noNames`).
  - A store that never answers is cut at the reader's deadline (`unavailable`, each class `deadline`).
  - With 2000 long names (more than 16 chunks in each of two classes), the reader sends exactly 16 queries and reports one failure, `2 class(es) not read in full (at most 16 queries per preview)`. **Fail-first:** before the fix it built every chunk first and reported 94 entries, one per chunk left.
  - Without a store the status is `off`.
- **Fail-first.** These tests fail with any of these changes:
  - the reader logs the store's message;
  - the answer echoes the line;
  - 100 rows are asked for;
  - the draft's masking replaces the saved one;
  - the byte limit is removed.

`Mcp/HsmMcpWireTests.Wire_NoLogOfTheSdk_HoldsAToolsArguments_UnderTheServersTraceLevel` sends a real tools/call of `preview_log_product_type_rules` with a marker line through the in-memory host at Trace. No captured log holds the marker, and no `ModelContextProtocol` log is below Information. A second case adds configuration that asks for `ModelContextProtocol.Server.McpServer` at Trace (for every provider and for the capturing one) and a code filter at Trace: the same holds. **Fail-first:** without the floor in `AddHsmMcpServer`, the SDK's Trace log of the received message holds the line; with a logging filter in its place (the first fix), the configuration case holds it.

`ProductLogs/LogRulePreviewBudgetTests.cs` covers the engine's time:
- 20 steps whose pattern runs past a 1 ms limit on an 8 MB line: three timeouts are noted, then the line is shown as its masking failed with the rest of its rules not run.
- 400 steps that each scan the 8 MB line, with a 50 ms budget: the budget stops the line between its steps (`OperationCanceledException`).
- A budget already spent previews nothing.

**Fail-first:** with the engine as before (a budget it ignores), all three fail: 18 timeouts noted, and the 400 steps ran for 13 s without stopping.

`ProductLogs/RustRegexTests.cs` covers:

- the translations: `(?P<`, `$` to `\z`, `(?m)`, POSIX classes, `\pL`, `\x{..}`, `(?-u:\d)`;
- the refusals: `(?x)`, `(?U)`, `\Z`, `\<`, set operations, `(?-u:.)`, `(?-u:\D)`, duplicate names, astral code points;
- a replacement reads `${name}`, Rust's group numbers, `$$` and a missing group as Rust does.

`ProductLogs/LogRulePreviewParityTests.cs` needs `HSM_VECTOR_TESTS=1` and runs Vector 0.63 in Docker. It has 54 cases. The preview and `vector test` (on the generated configuration) each run every line, and the whole events are compared. The cases are:

- text rules: masking by regex, JSON keys and FIX tags, every parser, set, rename, convert, drop, class routes, failure paths, and a CRLF line;
- timestamps: 14 formats and failures;
- replacements: named, numbered, case-insensitive, empty matches;
- JSON-key masking: 16 cases, nested and escaped JSON.

The credentials redaction, the one intended difference, has its own test: the preview redacts the value and Vector keeps it.

## The Store and Hosts tabs (step 8.6)

`LogStore/LogStoreUsageTests.cs` runs `LogStoreUsage` over a fake store client and clock:

- **The queries.** Volumes are one query per tenant of the class, `stats by ("<name field>", module, kind) count() lines, sum_len(_msg) bytes | sort by (bytes desc) | limit 1001`, with the window's `Start`/`End` and `maxRows` 1000; the window is `1h`, `24h` or `7d` only. The lines per day are `stats by (_time:1d) count()` over the retention plus a day, added up over the tenants, with the oldest day that has a line; a class without a known retention goes back 400 days.
- **Cache and single flight.** An answer is kept 10 minutes per class and window, then read again; a failed one is not kept. Three callers of the same read share one query per tenant. A class runs one read at a time (`MaxInFlight` 1) while another class is not held up. A caller that gives up does not cancel the read the others share.
- **Deadline and bounds.** A read past its deadline is `timeout` ("not read within 0.2 s") and its class answers the next read. 1001 rows of a tenant are cut to 1000 with `truncated`. A tenant the store refuses is `7:0: Refused`, without the store's message. With the store off nothing is asked.

`LogStore/LogStoreSensorsTests.EachClassesSample_IsKeptForTheStoreTab_AndAFailureByItsStatusOnly`: each class's sample reaches `LogStoreUsage`, a failure by its status only.

`Controllers/ProductLogsApiControllerTests.StoreHosts.cs`, over the real log model:

- `logs/store` shows each class's last disk sample, and with `hits` its lines per day and oldest day, without the store's message.
- `logs/volumes` links each name to the product that reads it in its tenant (a name `<img src=x onerror=alert(1)>…` attached to none has no product); a window that is not one of three is 400 under `window` and asks the store nothing; with no store the answer is empty and the window a day.
- `get_log_store` (with `includeHits`) and `get_log_volumes` answer what the service does, and refuse a token that is not an administrator's.
- `logs/hosts` lists the hosts of two products with platform, versions, state, problem, skipped sources and the sources reported in another state than `ok` (#2101: a source `error` with its comment is listed, an `ok` one is not, nor one last posted an hour before the host's report), the local Vector configuration line of each host (#2118 part 8: valid on a Linux host, invalid on a Windows one, none on a host whose agent sends no comment), filtered by product, platform and state and paged; `list_log_hosts` is its twin. A platform, state, offset or limit out of bounds is 400 on its key; without a host configuration service it is 503.

`ProductLogsApiControllerTests` and `ProductLogsControllerTests` hold the new actions in their operations tables (admin only, GETs change nothing) and the service's seam table. `ProductLogsControllerTests` also opens `?tab=hosts&platform=&state=` (an unknown value is dropped) and answers the page reads' 400 keys as REST.

**Fail-first.** With each change below, the named tests fail (red, then restored):

- volumes not shared (`CallersAskingForTheSameRead…`); no gate per class (`OneQueryOfAClass…`); no cache (`AnAnswer_IsKept…`, `TheStore_ShowsEachClassesLastDiskSample…`); no deadline (`AReadPastItsDeadline…`); the store's message in a failure (`ATenantTheStoreRefuses…`, `TheStore_Shows…`);
- the admin check dropped from the volumes and hosts reads (`ACallerWhoIsNotAnAdministrator…`, `AViewerPastTheAttribute…`, `TheVolumesAndStoreMcpTools…`); names mapped without their tenant (`TheVolumes_GiveEachNameItsProduct…`); no row cap (`TheRowsOfATenant_AreBounded…`, `TheVolumes_AreOneServerBuiltQuery…`).

## Playwright: `product_logs/store_hosts.spec.ts`

Against a local server with no log store: the store's and the hosts' answers are played back with `page.route`.

- **Store.** The classes show retention, max disk, the disk sample and the oldest day kept. No `Volumes` request is made until **Load volumes**; then the rows show, a store name `<img src=x onerror=alert(1)>…` as text (no `img` element, no alert), its product a link, and the window sent is the one chosen.
- **Hosts.** `?tab=hosts&platform=linux&state=behind` opens the tab with those filters and sends them (offset 0); a host and its problem with markup show as text, and a source it reports in error as `src-containers: error — <detail>` (#2101); Next asks for offset 100; changing a filter starts at offset 0 again and moves the address.
- **The server itself.** Without a store the Store tab and Load volumes say the store is not configured; `AllHosts?limit=501` and `Volumes?window=2h` are 400 under their keys; the Hosts tab says no host matches and the Products tab's own hosts table stays empty.

## Playwright: `product_logs/rules_preview.spec.ts`

The spec is serial; it creates one type and deletes it at the end.

- **A draft over pasted lines.** An unsaved draft rule `user=(?P<user>[a-z]+)` is previewed over two pasted lines and gives two results. The summary says approximation.
  - The first line's fields hold `"user": "bob"`; its credential is redacted and is not on the page.
  - The second line, `<img src=x onerror=alert(1)>user=eve-…`, shows its message as typed, with no `img` element and no alert.
  - Nothing is saved: the draft is still dirty at the same revision.
- **The lock.** With the request held (`page.route`), the rules pane is `aria-busy`, and Preview, the lines, Save and Add rule are disabled. Released, the result is shown and they are enabled.
- **The limits.** 51 lines are refused on the page without a request. A line over 32 KB is the server's error naming `lines[0].message`.

## Deletion by filter (step 8.7)

`LogStore/LogStoreDeletionsTests.cs` (the core, over fake read and delete clients and a fixed clock):

- The filter per class and tenant is `{product in (…)} AND module:=… AND kind:=… AND _time:[from, to) AND (extra)`; without a window everything up to now, rounded down to the second; an end after now is now; `from` after `to` is 422 under `from`.
- No product or name: 422 under `name`, nothing planned. An extra filter with `|` (bare, in double, single or back quotes), `SECRET[` (any case), unbalanced or closing parentheses (`x) OR (*`), an unclosed quote, `_time` or `#` is 422 under `extra`; one of 4 KB is taken, one byte more refused.
- An existing store's class without a delete login is 409 and listed as unavailable without asking the store; with one it is planned. The store off is 409; an unknown class 422.
- The preview counts each task with the read login, gives the groups and a token, and deletes nothing. A task the store did not count gets no token and is named by its status only, also in the server log (`WarnCapture`: the store's message is absent). Nothing to delete gets no token.
- The token runs exactly its deletion once (a second run is 422). Another extra, no extra, another module, kind, name, class, an earlier start, a later end or the window left out: 422 and nothing starts, and the refused attempt does not spend the token. Another user, an expired token, a tampered MAC or count, garbage, an empty token and one of another key (another process): refused.
- A task the store refused to start is answered by its status; the others run.
- The list keeps the tasks whose tenants are all the class's own, asks each store instance once, and names a failed listing by tenant and status. A stop of an id that is not a running task of the class's tenants (another tenant's, an unknown id, a non-numeric id, an unknown class) is 404 and the store is not asked to stop; a running one is stopped with the target of its tenant; a stop while the tasks cannot be listed is 409.

`LogStore/VictoriaLogsClientTests.cs`: `run_task` posts the form `filter` under `/logs/<class>/delete/` with the tenant headers and the delete login; `active_tasks` of the bundled store is read without a login and parsed (tenants, filter, start time); `stop_task` sends `task_id` in the query and a non-numeric id is refused before any request; an answer without a task id and a refused call are failures by status.

`LogStore/LogStoreConfigTests.cs`: a class delete login and a tenant's own; none means `CanDelete` false; a bad secret name switches the logs off; the bundled store can delete without a login.

`Controllers/ProductLogsApiControllerTests.Deletion.cs` (the service over the real log model):

- A product's deletion deletes its own display name in its tenant and the name it was given in `7:0`, each task with the extra; the run starts both, is journaled once per task with the administrator, the product and "42 line(s) counted at the preview; filter {…}", and no group name (what the store read).
- A store name is deleted in its tenant or in every tenant and class.
- No product or name, both, a tenant with a product, an unknown tenant, a refused extra: 422; an unknown product 404 (preview and run); nothing is counted or journaled.
- A token previewed by one cookie user is refused to another (422 under `confirmationToken`, nothing starts or is journaled), then taken by the same user over the bearer route (the token binds the user, not the credential), once.
- The store's words are in no answer and no journal: a count refused is `refused` with no token, a start refused is a 409 naming the status and journaled as "not started (Refused)" on the global entry ("product logs").
- An existing store without a delete login: preview 409, `deletionAvailable` false in the list and in `logs/store`, the store not asked. With one: true, and the login is never shown. The bundled store: true. Without a store: preview 409, stop 404, the list `mode: off`.
- The list shows the class's own running task only; a stop of another tenant's task, an unknown id or an unknown class is 404 and journals nothing; a stop of its own is journaled with class, tenant, task and filter.
- MCP `preview_log_deletion` answers the counts with no token and no expiry; without a name it is refused; with read rights only it is refused before the store is asked; there is no run or stop tool.

The REST and page operations tables hold the four new actions (preview, run and stop are writes; the list is a read), so a non-administrator is refused each, a read-only token reads the list only, GETs change nothing and every POST validates the antiforgery token. `ManagementApiSwaggerTests` pins their status codes; the MCP tool count is 82.

`caddy/test-log-store.sh`: the store's own `/delete/active_tasks` answers 200 inside the compose network (so a 404 through Caddy is Caddy's); `/logs/short/delete/run_task`, `active_tasks`, `stop_task` (with and without `task_id`), `delete/`, `DELETE/run_task` and two `..` paths to `delete/run_task` are 404 by GET and POST, anonymous, as a reader, as an administrator and with the write login, on `hsm.example.com` and the catch-all; the class without write logins (`long`) goes to the app; no task was started and the line is still there.

**Fail-first.** With each change below the named tests fail (red, then restored):

- no `|` check: the three quoted-pipe cases of `AnExtraFilterThatCouldWidenTheDeletion_IsRefused`; no `SECRET[` check: its two `SECRET[` cases; `CheckFilter` skipped: its parentheses, quote, `_time` and `#` cases and the 4 KB test;
- the user left out of the MAC: `ATokenOfAnotherUser_IsRefused`, `ATokenPreviewedByOneUser_IsRefusedToAnother…`; the filters left out: eight cases of `ATokenOfAnotherDeletion_IsRefused_AndNothingStarts`; no expiry check: `AnExpiredToken_IsRefused`; no used-token check: `ThePreviewsToken_RunsExactlyThatDeletion_OnceAndOnlyOnce`, `ATokenPreviewedByOneUser…`;
- a stop that does not look the id up among the class's tasks: `AStopOfAnIdThatIsNotARunningTaskOfTheClassesTenants_IsNotFound…` (3 cases), `AStopOfARunningTaskOfTheClass…`, `TheList_ShowsTheRunningTasks…`; `CanDelete` always true: the existing-store tests of the core, the config, the list and `logs/store`; no names check: `WithoutAProductOrAStoreName_NothingIsPlanned`;
- a Caddy image with `/logs/<class>/delete/*` added to the read allow-list: `caddy/test-log-store.sh` fails ("path /logs/short/delete/run_task: status 400, expected 404").

## Playwright: `product_logs/deletion.spec.ts`

Against a local server with no log store: the store's answers are played back with `page.route`.

- **Preview and confirm.** A store name of markup, a tenant, a class and an extra are sent with the antiforgery header; the counts, the groups (`<img …> / api / main: 40`) and the filter show as text with no `img` element and no alert; **Delete 42 line(s)** sends the same request with the window the preview answered and its token; the outcome names the task, and the list read again shows it running and among those started from this server. The class without deletion is named.
- **A change drops the confirmation.** After a preview, typing in the form hides the confirmation and says to preview again; a preview with a task not counted offers none.
- **A refused extra** (422 under `extra`) marks its field and shows the message; **Stop** sends the class and the task id.
- **The server itself.** Without a store the tab says so and Preview is disabled; `PreviewDeletion` without the antiforgery token is 400; `Deletions` answers `mode: off`.

## Views (`Views/EncodedOutputViewTests.cs`)

- `Views/ProductLogs/Index.cshtml` renders a product, folder and type named `<img src=x onerror=alert(1)>` plus `</script><script>alert(2)</script>`: no `<img src=x`, one `</script>` only (the block's own), the antiforgery input, and the JSON block parses back to the exact name. The type to open (`typeName`, the same markup) and the section are in the block the same way, and the Product types pane is markup of the view only.
- The Store and Hosts panes (step 8.6) are markup of the view only, and so is the Deletion pane (step 8.7: its preview, run and running-task ids are there); no tab says "coming" any more. `?tab=hosts` carries a known platform in the JSON block and drops an unknown state. No id of the page is used twice. **Fail-first:** with the Hosts tab's first ids (`plHosts`, `plHostsBanner`, already the Products tab's per-product hosts table) the test fails; Playwright had shown the tab writing into the hidden Products table.
- `Views/Home/_MetaInfo.cshtml` of a product shows `administerLogs_<id>` to an administrator and not to a viewer.

## REST twin (`Controllers/ProductLogsApiControllerTests.cs`)

- `GetProducts` is in the service's operations table: it takes the seam, a cookie administrator reads it, a cookie viewer is refused.
- A product's sources listing `convention:root` (switched off) and `convention:containers` (with names) are saved with the origin `convention`, and an entry with another id that claims `convention` on the wire is an administrator's; the effective sources carry the listed conventional ones; the MCP twin maps the same. A type's sources listing `convention:root` are refused under `sources[0].id` only.

## Playwright (`src/tests/Autotests/product_logs/`)

- `admin_page_access.spec.ts`: an administrator opens the page from Configuration; the Deletion tab shows its Preview and moves `?tab=`; `?tab=names` opens Names; a POST without the token is 400; a viewer has no menu item, gets 401 for the page and for `Products`.
- `names_sources.spec.ts` (serial, one product): the product page's "Administer logs" deep-links the product; a name `<img src=x onerror=alert(1)>…` shows as text on both tabs with no `img` element and no alert, its product link opens the Products tab, and it is removed; a folder source without a mask gets `is-invalid` on its mask field, then saves and appears in the effective sources; a draft saved after another write gets "Changed by someone else", keeps the typed value, and Reload drops it; the conventional root added from the kind select is saved switched off and shows so in the effective sources; with the first product's type request held (`page.route`) and its answer given a source in flight, picking a second product and then releasing the held answer leaves the second product's name, picker and (empty) sources on the page, and Save sends the second product's id with its own empty list (red on the bundle before the selection generation: the first product's source appeared).

- `types_tab.spec.ts` (serial, one type created and deleted by the spec): a type is created from the tab (the address follows `?tab=types&type=&section=rules`); a parse rule whose pattern names no group gets `is-invalid` on its pattern and changes no revision; fixed, it saves (revision + 1) and reads back with the id the server gave; a type source's fingerprint lines `1.5` is marked and the save sends nothing until it is `3`, which reads back; rules saved after another write (a POST with the page's token at the read revision) show "Changed by someone else", keep the typed value, and Reload brings the other write (its default class); a sensor whose save is answered with the store's dry-run refusal (played back with `page.route`, no store runs locally) shows it on its filter and stays dirty, a filter with a pipe is the server's own 422 on the filter, a fixed one saves, and the same name as an average is refused on its statistic with "Rename it"; a saved query is saved and reads back as `query-1`, and of the links answered (played back) only the relative `/logs/` path becomes a link, a `javascript:` and an absolute address do not; with the sensors save held (`page.route`), the sensor's fields, Add and Save are disabled and the card `aria-busy`; released, the answer is applied, the fields are enabled again holding what was sent and the draft is clean, and an edit typed then stays (red on the bundle before the lock: the field stayed enabled during the save); a drop value and a query name made of markup read back as text with no `img` element and no alert; the type is deleted after a confirmation that names it.

Run against a local server: see `aicontext/architecture/testing.md` (E2E).
