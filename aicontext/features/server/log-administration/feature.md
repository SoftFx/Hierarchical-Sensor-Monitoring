# Feature: Product logs: the administration page

> Owner: server | Last reviewed: 2026-12-06 | Canonical: yes
> Scope: the web page administrators use to run product logs (#2043, step 8 of epic #2034) and the backend seams it stands on. Step 8.1 added the seams; step 8.3 the page with its Products and Names tabs; step 8.4 the Product types tab; step 8.5 the rules preview; step 8.6 the Store and Hosts tabs; step 8.7 the Deletion tab (deletion of stored lines by filter, decision D4 in the comments of issue #2043).

---

## Overview

Product logs are administered through `ProductLogsAdministrationService` (`aicontext/features/server/product-logs/feature.md`), which the REST controller and the MCP tools already call with an API token. The admin page (`/ProductLogs`) calls the same service, with the web session instead of a token. Step 8.1 gave the service what the page needs:

1. **A cookie seam** (`IProductLogsAccess`), so a web administrator is let in without an API token, while `/api/v1` and `/mcp` stay bearer-only.
2. **`expectedRevision` on every whole-list write**, so two administrators editing the same list do not overwrite each other: the page keeps the draft on a 409.
3. **A read of the store's setup** (`GET /api/v1/logs/store`, `get_log_store`), so the page can show the storage classes, their retention and disk cap without reading the settings file.

Step 8.2 added the saved queries of a product type (`GET`/`PUT /api/v1/logProductTypes/{name}/queries`, `get_log_product_type_queries` / `set_log_product_type_queries`), on the same seam, with `expectedRevision`, the store's dry run and the journal of the log-based sensors; the log catalog gives them to readers. Their rules are in `aicontext/features/server/product-logs/feature.md` ("Saved queries").

Step 8.3 added the page itself: one page with six tabs (Products, Names, Product types, Store, Hosts, Deletion). Step 8.4 made the Product types tab work, step 8.6 the Store and Hosts tabs and step 8.7 the Deletion tab.

### The simple tabs: Logs of a product, Logs of a type (#2118)

Two tabs placed first, before Products; `/ProductLogs` with no `?tab=` (or an unknown one) opens **Logs of a product** (owner, 2026-12-08), and every other tab stays reachable by its own link: `?tab=modules` and `?tab=kinds`, driven by `module-logs.ts` over the page actions `ProductModules` (GET), `SetProductModules` and `SetProductTypeModules` (POST, antiforgery), which call the same administration service as the REST routes. **Logs of a product**: a product picker and its module table, Module | Log folder | Set by | State, with "+ Add module folder", Remove and Save (the whole table with the revision it was read at; 422 field keys `modules[i].module` / `.folder` mark the row's field). **Logs of a type**: a type picker, the tree module -> kind (+ Module, + Kind, Remove), and the kind editor: name, mask, the parsing picker with "used by N kinds", "New parsing" (a copy for this kind alone), the parsing's name, start pattern and VRL (editing them changes the parsing for every kind that chooses it), and Save (the whole tree; parsings no kind chooses are dropped). A "State of" picker reads one product of the type and shows each module's state and the hosts reading each kind. The kinds applications declare (part 5c) are shown read-only in the tree with the origin `application`, from the product in "State of" or, with none chosen, from every product of the type; one that a kind set here of the same name overrides is marked so (its Override disabled), and a hint under the tree states the rule. Override on a declared kind (part 5d) adds it to the draft as a kind set here of the same module and name (the module too, when the tree has none), with the declared mask and its start pattern and VRL as a parsing (one of the tree with the same start pattern and VRL, or a new `<module>-<kind>`), opened in the kind editor; Save writes it as any tree edit, and it then wins on every product of the type under the same source ids, so hosts keep their read positions. Switch off on a declared kind (part 5e) puts it on the draft's list of switched-off kinds (greyed, marked "switched off", with Switch on only; disabled with the reason where the tree has a kind of the name, which wins anyway); Save writes the list with the tree, and the kind is then read on no product of the type, its read positions kept, so Switch on and Save read it again where the hosts stopped. Switched-off kinds no product shown declares now are listed under the tree, each with Switch on. On Logs of a product each declared kind of a reported row shows its own state, or that the type's kind overrides it, or that the type switched it off. Reopening a tab keeps an unsaved draft. The model and states: `aicontext/features/server/product-logs/feature.md` → *The module-folder path*.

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

### The rules preview (step 8.5)

What the hosts would make of lines with a product type's rules, before they are saved: the Preview card of the rules section, `POST /api/v1/logProductTypes/{name}/rules/preview` and the MCP tool `preview_log_product_type_rules`, all on `ProductLogsAdministrationService.PreviewProductTypeRulesAsync`.

- **Input.** `rules` is the draft in the shape of `PUT .../rules` (`expectedRevision` ignored; null previews the saved rules). Exactly one of `lines` (at most 50, each `message` at most 32 KB in UTF-8, `module` and `kind` at most 1024 characters) and `fromStore: true`. A refused request is 400 with field keys (`lines`, `lines[i].message`, and the keys a save of the draft would answer); its messages name the limit, never the line.
- **The rules that run** (`ProductLogsService.GetPreviewRules`): the masking of all types and the type's saved masking always, then the draft's masking rules that are not among the saved ones (scope `draft`). A draft can add masking but never take the masking in force away from what the preview shows. The draft's parsing rules, class routes and default class replace the saved ones. The draft is checked as a save checks it. An unreadable type row or masking row is a 503, since a preview without them could show what they mask.
- **From the store** (`LogPreviewStoreReader`, ADR-0026 point 4 as amended by D1):
  - It reads the names of the type's products (`GetReadableNames`), and per tenant every class with its read login.
  - It sends one query per class and name chunk. A query covers the last 24 hours, newest first, `limit 50`, and asks only for `_time`, `_msg`, `module`, `kind`, host and the name field.
  - Each query must answer within 5 s. A preview sends at most 16 queries, all within 10 s.
  - The name chunks are built one at a time, so none is built past the cap. The classes the cap or the deadline cuts are one `failures` entry with their count, such as `2 class(es) not read in full (at most 16 queries per preview)`, never one entry per chunk.
  - It keeps the newest 50 rows of all answers. A line over 32 KB is left out and counted.
  - `store.status` is one of:
    - `ok`;
    - `off`: no store;
    - `noNames`: no product of the type has names;
    - `partial`;
    - `unavailable`.
  - A class that did not answer is listed by its status only, never by the store's message, which may quote what it read.
  - A store line is already masked by the rules in force when it was written. It can show what a draft adds, not what a new masking rule would have caught at the time.
- **The engine** (`LogRulePreview`, D2) is a .NET twin of `LogVrlGenerator`, step by step, in the host's order:
  1. The masking. A failure fails the line closed with the marker, as the host does.
  2. The preview's own credentials check (`CredentialPatterns`). What still looks like a credential is redacted and counted in `redactions`. The host does not run this check.
  3. The parsing, on the masked text.
  4. The restamp.
  5. The class routes.
  - **Patterns.** `RustRegex` translates them: `(?P<` becomes `(?<`, `$` becomes `\z` outside multi-line mode, and POSIX classes and flags are mapped. They run with `RegexOptions.NonBacktracking` and a 250 ms timeout.
  - **Time.** A pattern past its timeout is noted on the line (a masking rule fails the line closed, a step fails its rule, a glob is no match). At the third on one line (`MaxTimeoutsPerLine`), the rest of the line's rules are not run and it is shown as its masking failed. The whole preview's 20 s deadline is the engine's budget: it is checked before every masking rule, parsing rule, step, glob, class route and JSON string the masking decodes, so a line costs at most one pattern's timeout past it.
  - **Refused constructs.** A construct the two engines would read differently is refused and listed in `ruleProblems` with the rule's kind, scope and id. These are `(?x)`, `(?U)`, `\Z`, `\<`, nested or set-operation classes, an astral code point, and `.` or a negated class under `(?-u)` (which Vector refuses). A masking rule with a problem fails its lines closed; a parsing rule with one is marked failed.
  - The answer says `engine: "dotnet", approximate: true`.
  - Every rule whose module and kind match a line runs, in order. The page's text said "the first rule" before; the generated VRL never did that.
- **The answer**, per line:
  - `message`: masked, never the line as sent;
  - `fields`: what the rules produced;
  - `rules[{kind, scope, id, count}]`;
  - `ruleFailed`, `maskingFailed`, `dropped`, `class`, `redactions`, `notes`.

  Besides the lines, `notPreviewed` counts the lines left when the whole preview's 20 s deadline passed (the line it cut among them), and `deadlinePassed` says it passed. The lines answered are those done before it.
- **The body is bounded before it is bound.** `[BoundedBody(MaxPreviewBodyBytes)]` on the REST and page actions refuses a larger body with 413 `payload_too_large`, and the action never runs. A Content-Length over it is refused at once; a chunked body is read into memory up to it. The bound is 14,717,440 bytes (about 14 MiB, against Kestrel's 50 MiB):
  - 50 lines of at most 209,152 bytes of JSON each: a message byte takes at most 6 (a control character written as `\u0001`), a UTF-16 unit of the module or kind at most 6, and 256 bytes of keys;
  - 4 MiB for the draft. A draft the preview accepts passes a save's checks, so its host's transforms are at most 256 KiB (`MaxHostRulesBytes`) and hold the values it carries; the per-field limits alone bound nothing useful (200 rules of 50 steps with 2000-character patterns are over 100 MB);
  - 64 KiB for the rest.

  The MCP tool is not covered: `/mcp` carries every tool's JSON-RPC body under Kestrel's limit.
- **Nothing is kept.**
  - Administrators only. It is a read, so a read-only administrator token may preview.
  - `Cache-Control: no-store`: both controllers carry `[ResponseCache(NoStore = true)]`.
  - Journaled as a read: `Rules preview`, with `N line(s) pasted` or `from the store`, never a line.
  - No line is logged at any level.
  - The request and answer types are classes whose `ToString` names the type and counts only, because MVC writes action arguments at Trace.
  - `AddHsmMcpServer` floors the `ModelContextProtocol` log categories at Information (`McpLogFloor`). Below it the SDK writes whole JSON-RPC messages, tool arguments included, through its "...Sensitive" log variants (a wire test shows it). The floor is not a logging filter: it wraps the application's `ILoggerFactory`, so an SDK logger is never enabled below Information, and no configuration (a more specific category, a provider's own level) turns it back on.
- **The page.** The Preview card under "What is not kept" works as follows:
  - It takes pasted lines (one per row, with one module and kind for all of them) or "Recent lines from the store".
  - It sends the draft on the page, saved or not. When the JSON editor is open, it sends the editor's text.
  - It locks the rules editor while the request is out (`whileSaving`).
  - The results are text only: each line's message and fields in `<pre>` through `textContent`, the fired rules, and badges for not kept, class, masking failed, rule failed and redactions. Rule problems appear in a warning.

### The Names tab

- Every log name, with its tenant, product (a link that opens the product on the Products tab) and origin, filtered by name or product.
- The names of deleted products, one row per product, with Release (all its names at once).
- The names the last store listing found that are attached to no product, each with a product picker and Attach, which is `AddLogName` with the store name and its tenant. A note says when the store is not configured or not listed yet.
- After an Attach (or a Release), the product open on the Products tab is read again when it is the one changed, as this page's own write: a dirty sources draft stays, and its base revision follows only when the answer is exactly one revision later.

### The Product types tab (step 8.4)

- **The picker** lists every type with the number of its products. **New product type**: a name and a description (`CreateProductType`; 422 under `name`, `description`). The open type shows its revision and its products, its **description** (`UpdateProductType`) and **Delete the type** after a confirmation (`DeleteProductType`; a type products still have answers 409, shown in the type's summary). A created or deleted type updates the type select of the Products tab.
- **Sections**, deep-linked as `?tab=types&type=<name>&section=rules|sources|masking|sensors|queries` (`ProductLogsPageViewModel` keeps a type only when it is one of the types, compared exactly, and opens `rules` for any other section):
  - **Rules.** The parsing rules as a structured editor: each rule's id, module and kind globs and its steps in order, one row per step with the members of its kind (`parse` with its parser, source and, for `regex`, pattern; `set` with field, value or source and a `key=value` lookup table; `rename`; `convert` with its target; `timestamp` with its strptime format; `drop` with its values). Rules and steps move up and down. **Edit as JSON** switches the parsing rules to a text area, the fallback for anything the editor does not show; the page opens in it when the stored rules hold a step kind or a member the editor does not know, and goes back only when the JSON parses as an array the editor covers. **Storage classes**: the class routes (module and kind globs, class) and the default class, as selects of the store's classes from `Store` (`GET logs/store`), or text fields while the store is off. **What is not kept**: every `drop` step (module and kind of its rule, field, values), whose values are edited in place, removed ("Keep these lines", taking the rule when it was its only step) or added as a new rule of one drop step. **What a product's hosts get**: the transforms the saved rules make for a product of the type (`HostRules`, the `hostRules` read). All of it, with the type's own masking, is one write, `SetProductTypeRules` with `expectedRevision`.
  - **Sources.** The type's sources as a list of the Products tab's source cards (`sources.ts`, shared), without the conventional ones (they belong to products). `SetProductTypeSources` with `expectedRevision`.
  - **Masking.** The type's own masking rules (FIX tags, JSON keys, a regular expression and its replacement), saved with the rules; and the **masking of all types**, its own whole-list write (`SetMaskingRules` with its own revision, after a confirmation, since it applies to every product), with the unreadable-row banner of `MaskingRules`.
  - **Sensors from logs.** Each sensor's name, id, unit, grouping, LogsQL filter, statistic and field, period and window, and an optional alert condition. `SetProductTypeSensors` with `expectedRevision`. The answer is the store's dry run: a refused filter is a 422 on `sensors[i].filter`; a change of value kind is the server's 422 on `sensors[i].stat` ("Rename it …"), shown on the field; a sensor the store could not check in time is named from `unchecked`; with no store the page says nothing was checked.
  - **Saved queries.** Each query's name, id, language and query text, with `SetProductTypeQueries`, `expectedRevision`, the same dry run on `queries[i].query` and `unchecked`. **Where the saved queries open**: for a product of the type, `ProductQueryLinks` gives each query per store (class and tenant) with its scope (`product`: limited to the product; `type`: given as written, so its results can hold other products' lines) and, for the bundled store, vmui as a path on HSM's own origin.
- **Drafts and revisions.** Every section is a whole-list draft with the revision it was read at, sent back as `expectedRevision`. A 409 shows "Changed by someone else" with the server's message and a Reload; the draft stays until the administrator reloads. The rules, the sources and the description share the type's revision: after one of them is saved, another dirty draft's base moves on only when the answer is exactly one revision after the base it was saved against. A 422 maps each key to the field that carries it; a type's rules write marks fields in both the Rules section and the type's masking. Picking a type advances a selection generation, as on the Products tab, and drops answers for the type picked before; switching with a dirty draft asks first.
- **An editor is locked while its write is out.** A save (or Create, Set, Add, Delete) disables the fields and buttons of its editor (`aria-busy` on it) until the answer is applied, on both tabs (`whileSaving` in `dom.ts`): the answer replaces the draft, so an edit typed meanwhile would be lost, and a second click cannot send the write twice. Only the controls the lock disabled are enabled again; a control the page itself enables or disables meanwhile (the folder tenant of a product without a folder, Add of what is not kept in raw JSON) goes through `setEnabled` and ends as the page asked.

### The Store tab (step 8.6)

- Each storage class: its retention, its max disk (`HSM_LOGS_<CLASS>_MAX_DISK`, the bundled store only), the last disk sample of its instance and its lines per day.
  - The disk sample is the one `LogStoreSensorsService` took for the class's sensors (stored, free and total bytes, read-only); the tab reads no disk itself. Before the first sample it says "not sampled yet"; an instance that did not answer shows its status only, never the store's message.
  - The lines per day are `Store?hits=true` (`GET logs/store?hits=true`, `get_log_store` with `includeHits`): one query per tenant of the class, `stats by (_time:1d) count()`, over the retention plus a day (at most 400 days). The oldest day kept is the first day with a line. The tab shows the settings at once and the lines when they come.
- **Volumes** are read only when the administrator asks: a window (1h, 24h, 7d) and **Load volumes**, which is `Volumes?window` (`GET logs/volumes`, `get_log_volumes`). Per class and tenant one query, `stats by (<name field>, module, kind) count(), sum_len(_msg)`, largest first. Each name the store holds is linked to the product that reads it in that tenant (its names, or its own display name in its own tenant); a name no product reads says so. A filter narrows the rows by name, product, module and kind.
- Every store read of the tab goes through `LogStoreUsage`, a singleton:
  - The server builds the LogsQL; the window is one of three values, so nothing the caller sends reaches the query.
  - An answer is kept for 10 minutes. Callers asking for the same read meanwhile share one query. A class runs one of its reads at a time, so a burst of different windows queues instead of stampeding the store.
  - A read has its own deadline (30 s), which a caller leaving does not cancel: the next caller gets its answer. A read past it answers `timeout`; a failed or timed-out read is not kept.
  - At most 1000 rows per tenant (`truncated` when there were more). A failure names the tenant and the store's status, never the store's message (it can carry a query or an address).

### The Hosts tab (step 8.6)

- Every host that reports its log configuration, across products and platforms, one row each: host, product (a link to it on the Products tab), platform, the version it reports and the current one of its platform, its state, its problems, the sources its platform's configuration skips (with the reason) and when it last reported. It is `AllHosts` (`GET logs/hosts`, `list_log_hosts`).
- The Problems cell (#2101): the host's configuration problem, then each source the host reports in a state other than `ok` (`sourceProblems`, from its `Product logs/Sources/<component id>` sensors), as `<source>: <state> — <detail>`, red for `error`; a source sensor last posted more than 5 minutes before the host's `Configuration` is one the host no longer runs (removed or renamed: the server keeps its sensor) and is left out (PR #2113 review). Last, on its own line, the host's local Vector configuration (#2118 part 8, `localConfig`): the comment of the host's `Configuration` sensor when it starts `Local Vector config on this host:`, e.g. `Local Vector config on this host: 2 files, valid. Not managed by HSM.` (grey), or `..., invalid: <first error line>. Not managed by HSM. Vector keeps its last good configuration; HSM's changes wait until it is fixed.` (red, `localConfigValid` false). The Hosts tab and not "Logs of a product": the folder is a host's, and the Hosts tab is the one with a row per host (the other lists a product's modules). Nothing for an agent before Linux 0.18.8 or Windows 0.9.8, which sends no comment. A source Vector does not read, or a docker source with a container it no longer reads, shows there, e.g. `src-containers: error — container lingua-seq (a864bf6c3b0f) is not read: Docker cannot read its log and answers with an error line (1980 times in one pass); not read until it is recreated, its log file changes, or 2026-12-07 16:16 UTC`.
- The state: `current` (it applied the version composed now), `behind` (it applied another version, or one of no known platform), `notApplied` (it reported a version it did not apply), `unknown` (no version).
- Filters by product, platform (`linux`, `windows`, `unknown`) and state, a page of 100 at a time with Previous and Next; the filters are in the address (`?tab=hosts&product=&platform=&state=`).
- Only hosts that reported are listed: a product without reporting hosts has no row.

### The Deletion tab (step 8.7)

Deletion of stored lines by filter, in two steps (decision D4). The bundled stores run with `-delete.enable`; HSM calls their delete API at the internal read address (`http://logs-<class>:9428/logs/<class>/delete/*`), and Caddy keeps `/logs/<class>/delete/*` at 404 for everyone (pinned by `caddy/test-log-store.sh`). An existing store is given an optional delete login per class (`Existing.Classes[].Delete`, a tenant may override it); a class or tenant without one has `deletionAvailable: false` and refuses a deletion (409).

- **What is deleted.** Exactly one of a product (its readable names, each in its own tenant: its display name in its folder's tenant and the names it was given) or one store name (in one tenant, or in every tenant of the store), optionally one storage class (default: every class), a module and a kind (exact), a window and an extra filter. The server builds one filter per class and tenant: `{<name field> in ("a", "b")} AND module:="…" AND kind:="…" AND _time:[from, to) AND (extra)`. The window is rounded down to seconds: `to` defaults to now and is capped at now, `from` defaults to the Unix epoch, and `from` must be before `to`.
- **The extra filter** is at most 4 KB and is checked as a sensor filter is (`LogSensorValidator.CheckFilter`: no control character, quotes closed, no pipe, no `_time`, no `#`, parentheses that never close the server's own), and also has no `|` anywhere, even inside quotes, and no `SECRET[` in any case (a masked value is not what was stored). It is ANDed in parentheses.
- **Preview** (`POST logs/deletions/preview`, page `PreviewDeletion`, MCP `preview_log_deletion`): per class and tenant, with the class's read login, the lines the filter matches (`| stats count()`) and the largest 100 groups by name, module and kind. Nothing is deleted or journaled. The answer echoes the window and, when every task was counted and something matches, a `confirmationToken` valid for 10 minutes. A task the store did not count answers its status only (never the store's message) and the preview has no token.
- **Run** (`POST logs/deletions`, page `RunDeletion`): the same request, the window the preview answered and its token. The server builds the filters again; the token is refused (422 under `confirmationToken`) unless it was issued by this server process for this user and exactly these tasks (class, tenant, filter), has not expired and was not used. A refused attempt does not spend it; an accepted one is spent before the store is called. Each task is started with `POST /delete/run_task` in its tenant (the delete login for an existing store) and journaled: who, class, tenant, task id or "not started (status)", the lines counted at the preview and the filter, never a line. 409 when no task started.
- **List** (`GET logs/deletions`, page `Deletions`): the store's running tasks per class (`GET /delete/active_tasks`, which lists every tenant's: only those whose tenants are all the class's own are shown; one listing per store instance), whether the class can delete, and the deletions this server started since it started (the last 50, in memory). A class without deletion is listed without asking the store.
- **Stop** (`DELETE logs/deletions/{id}?storageClass=`, page `StopDeletion`): 404 unless the id is among the class's running tasks in its own tenants (the store would stop any id of any tenant), 409 when the tasks could not be listed. Journaled. Lines already deleted stay deleted.
- **The page**: a form (product or store name with tenant, class, module, kind, from and to in UTC, extra), **Preview**, the counts per class and tenant with their groups and filters, and **Delete N line(s)** with the expiry of the confirmation. Any change to the form drops the confirmation. Below: the running deletions with **Stop**, and the deletions started from this server.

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
- **Data from outside is text.** Log names, store names (any holder of a write login can write any name), source paths, descriptions, type names, rule text, patterns and values, sensor names and filters, query names and text reach the page as JSON only: the initial data is a `<script type="application/json">` block serialized by System.Text.Json with its default encoder (`<` and `>` are `\u003C` and `\u003E`), and the scripts render with `textContent`, text nodes and `setAttribute` (`dom.ts` refuses `on*`, `style` and non-relative URLs). Links are relative paths with `encodeURIComponent`; there is no iframe. A vmui link is made only of a `path` the server answered (`ProductQueryLinks`) that is a relative path under `/logs/` with no control character or backslash (`dom.ts` `logsUiLink`); anything else is shown without a link.
- **The journal names the person.** Writes through the cookie seam are journaled with the web user's name, the way token writes name the token's owner (`ChangeSetRecorder.InitiatorOf` reads both).
- **A stale revision changes nothing.** The whole-list writes are a type's rules, sources, log-based sensors and saved queries, a product's sources, and the masking rules of all types. `ProductLogsService` compares `expectedRevision` with the stored revision under its lock. A difference is the 409 the type's rules already answered ("changed meanwhile … read it again"). Absent means no check.
  - The revisions are those the reads already return. A product's is the revision of its whole log model: a change of its type or names also makes a sources draft stale.
  - A product's sources also take `expectedTypeRevision`: its `disabledTypeSourceIds` name sources of its type, and a change of the type (its sources, rules or description) advances only the type's revision. `GET products/{id}/logs` returns `productTypeRevision` for the page to echo back. A product without a type refuses any value (409); absent means no check.
- **The Store and Hosts reads change nothing and are bounded.** Volumes and lines per day are server-built queries, shared, cached for 10 minutes, one per class at a time, under a deadline and a row cap (`LogStoreUsage`); the hosts list is paged (at most 500 rows). An invalid `window`, `platform`, `state`, `offset` or `limit` is a 400 with that key.
- **The store read never carries an address, a login, a user part or a secret.** `LogStoreDtoMapper` builds the answer field by field from `LogStoreOptions`; a target's addresses and logins have no field to land in. `deletionAvailable` (per class: any of its tenants; per tenant under `tenants`) is true for the bundled store and for a class or tenant of an existing store given a delete login (step 8.7); the login itself is never shown.
- **A deletion runs only as previewed, by the user who previewed it, once.** The token is an HMAC-SHA256 (a random key per server process) over the user (the cookie user's id, or the id of the API token's owner: the same person on both routes), the expiry, the counts and each task's class, tenant and filter. It is compared in constant time and kept as used until it expires. MCP gets the preview only and its answer carries no token: no destructive MCP tool.
- **Deletion writes rights only, administrators only.** Preview, run and stop need write rights (the preview hands out what starts a deletion); the list needs read rights. All four go through `IProductLogsAccess` like every other method.
- **The store's words stay out.** A count, start, list or stop that fails is named by tenant and status in answers, the journal and the server log; the store's message (it can quote the filter or a line) is never kept.

## API / Public Contracts

| Contract | Location | Notes |
|---|---|---|
| `IProductLogsAccess`, `TokenProductLogsAccess`, `CookieAdminAccess` | `src/server/HSMServer/Model/ManagementApi/ProductLogs/ProductLogsAccess.cs` | The seam; the twins are internal, for the page's controller in the same assembly |
| `expectedRevision?` on `SetProductLogSourcesRequestDto`, `SetLogProductTypeSourcesRequestDto`, `SetLogMaskingRulesRequestDto` | `ProductLogsDtos.cs`; MCP `set_product_log_sources`, `set_log_product_type_sources`, `set_log_masking_rules` | Optional and additive; joins the existing ones on the type's rules and sensors |
| `expectedTypeRevision?` on `SetProductLogSourcesRequestDto`; `productTypeRevision` on `ProductLogsDto` | `ProductLogsDtos.cs`; MCP `set_product_log_sources`, `get_product_logs` | Optional and additive: the type's revision the disabled ids were chosen against |
| `GET` / `PUT /api/v1/logProductTypes/{name}/queries`, MCP `get_log_product_type_queries` / `set_log_product_type_queries` | `ProductLogsApiController`, `ProductLogsMcpTools`, `LogSavedQueriesDtos.cs` | Step 8.2: the type's saved queries, `{queries, expectedRevision?}`; 422 by item and for a query the store refuses, `unchecked` for those it could not check in time, 409 for a stale revision, 503/409 for an unreadable row |
| `GET /api/v1/logs/store`, MCP `get_log_store` | `ProductLogsApiController.GetLogStore`, `ProductLogsMcpTools.GetLogStore`, `LogStoreDtos.cs` | Read rights. `{mode, readPath, defaultClass, classes[{name, retentionDays, maxDisk, nameField, streamFields, tenants[{tenant, streamFields}], deletionAvailable, disk, hits?}]}`. Step 8.6: `disk` `{sampledAt, available, status, freeBytes, totalBytes, storedBytes, readOnly}` is the class's last sample (null before it); `?hits=true` (MCP `includeHits`) adds `hits` `{status, from, to, computedAt, oldestDay, totalLines, days[{day, lines}], failures}` |
| `GET /api/v1/logs/volumes?window=1h\|24h\|7d`, MCP `get_log_volumes` | `ProductLogsApiController.GetLogVolumes`, `ProductLogsMcpTools.GetLogVolumes`, `LogStoreDtos.cs`, `LogStoreUsage` | Step 8.6. Read rights; `window` defaults to 24h, anything else is 400 (`window`). `{window, mode, classes[{name, status, from, to, computedAt, truncated, failures, volumes[{tenant, name, module, kind, lines, bytes, productId, productName}]}]}`; `status` is `ok`, `off`, `partial`, `unavailable` or `timeout` |
| `GET /api/v1/logs/hosts?productId=&platform=&state=&offset=&limit=`, MCP `list_log_hosts` | `ProductLogsApiController.GetLogHosts`, `ProductLogsMcpTools.ListLogHosts`, `LogHostsDtos.cs` | Step 8.6. Read rights; `limit` 1 to 500 (default 100). `{total, offset, limit, hosts[{productId, productName, host, platform, version, currentVersion, applied, state, configuration, problem, status, skippedSources[{sourceId, reason}], sourceProblems[{componentId, sourceId, state, detail}], localConfig, localConfigValid, lastSeen}]}`; `localConfig` (#2118 part 8) is the host's local Vector configuration line as the agent wrote it, `localConfigValid` whether it validates (both null when the agent reports none); `sourceProblems` (#2101) are the host's sources reported in a state other than `ok`; 503 when the server serves no host configuration |
| `GET /ProductLogs?tab=&product=` | `ProductLogsController.Index`, `Views/ProductLogs/Index.cshtml`, `ProductLogsPageViewModel` | The page; `tab` is one of `modules`, `kinds`, `products`, `names`, `types`, `store`, `hosts`, `deletion` (none or anything else opens `modules`); `product` selects a root product (an unknown id selects nothing) |
| Page reads (GET): `Products`, `Product?productId`, `Hosts?productId`, `ProductTypes`, `ProductType?name`, `FolderTenant?folderId`, `Names?orphaned`, `StoreNames` | `ProductLogsController` | Cookie and administrator; the DTOs of `/api/v1`. `Products` answers `ProductLogsListItemDto[]` `{productId, productName, folderId, folderName, productType, logsInUse, unreadable}` |
| Page writes (POST, antiforgery): `SetProductType`, `AddLogName`, `RemoveLogName` (`{name, tenant}` in the body), `SetProductSources`, `SetFolderTenant`, `ReleaseOrphanedNames` | `ProductLogsController` | The request DTOs of `/api/v1` with the ids in the query |
| `GET /ProductLogs?tab=types&type=&section=` | `ProductLogsController.Index`, `ProductLogsPageViewModel.TypeName`, `Section` | Step 8.4: `type` opens a type (only one of the types, compared exactly); `section` is one of `rules`, `sources`, `masking`, `sensors`, `queries` (anything else opens `rules`) |
| Page reads of the types tab (GET): `Store`, `MaskingRules`, `ProductTypeSensors?name`, `ProductTypeQueries?name`, `ProductQueryLinks?productId`, `HostRules?productId` | `ProductLogsController` | The service's reads; `ProductQueryLinks` is page-only (`GetProductQueryLinks`, no REST route or MCP tool: readers have the log catalog). It answers `ProductQueryLinksDto` `{productId, productType, queries[{id, name, links[{class, tenant, query, scope, path}]}], unreadableRows?}`, built by `LogCatalogBuilder` as the catalog gives the product's readers; `path` is `LogsUiLinks.Build` (`/logs/<class>/select/vmui/#/?query=…`, the last hour), null for a store other than the bundled one |
| `GET /ProductLogs?tab=hosts&product=&platform=&state=`; page reads (GET) `Store?hits`, `Volumes?window`, `AllHosts?productId&platform&state&offset&limit` | `ProductLogsController`, `ProductLogsPageViewModel.HostPlatform`, `HostState` | Step 8.6: the filters of the Hosts tab (a value the list does not know is dropped); the reads are the service's, with the REST 400 keys |
| `POST /api/v1/logProductTypes/{name}/rules/preview`, MCP `preview_log_product_type_rules`, page `PreviewProductTypeRules?name` (POST, antiforgery) | `ProductLogsApiController`, `ProductLogsMcpTools`, `ProductLogsController`, `LogRulesPreviewDtos.cs` | Step 8.5. Request `{rules?, lines?, fromStore}`. Answer `{engine, approximate, productType, source, lines[{module, kind, product, host, message, fields, rules[{kind, scope, id, count}], ruleFailed, maskingFailed, dropped, class, redactions, notes}], ruleProblems[{kind, scope, id, problem}], notPreviewed, deadlinePassed, store{status, windowHours, skipped, failures}}`. 400 for a refused request or draft, 404 for an unknown type, 413 (`payload_too_large`) for a body over `MaxPreviewBodyBytes` before it is bound, 503 for an unreadable row |
| `POST /api/v1/logs/deletions/preview`, MCP `preview_log_deletion`, page `PreviewDeletion` (POST, antiforgery) | `ProductLogsApiController.PreviewLogDeletion`, `ProductLogsMcpTools.PreviewLogDeletion`, `ProductLogsController`, `LogDeletionDtos.cs`, `LogStoreDeletions` | Step 8.7. Write rights. Request `{productId?, name?, tenant?, storageClass?, module?, kind?, from?, to?, extra?}`. Answer `{from, to, lines, tasks[{storageClass, tenant, filter, status, lines, groups[{name, module, kind, lines}], truncated}], confirmationToken, expiresAt}` (MCP: no token). 422 under `name`, `tenant`, `storageClass`, `module`, `kind`, `from`, `extra`; 404 for an unknown product; 409 with the store off or a class without deletion |
| `POST /api/v1/logs/deletions`, page `RunDeletion` (POST, antiforgery) | `ProductLogsApiController.RunLogDeletion`, `ProductLogsController` | Step 8.7. Write rights. The preview's request with its `from`, `to` and `confirmationToken`. Answer `{tasks[{storageClass, tenant, filter, lines, taskId, status}]}`; 422 under `confirmationToken`; 409 when no task started. No MCP tool |
| `GET /api/v1/logs/deletions`, page `Deletions` | `ProductLogsApiController.GetLogDeletions`, `ProductLogsController` | Step 8.7. Read rights. `{mode, classes[{storageClass, deletionAvailable, running[{taskId, tenants, filter, startedAt}], failures}], recent[{at, by, storageClass, tenant, taskId, lines, filter, running}]}` |
| `DELETE /api/v1/logs/deletions/{id}?storageClass=`, page `StopDeletion?storageClass&taskId` (POST, antiforgery) | `ProductLogsApiController.StopLogDeletion`, `ProductLogsController` | Step 8.7. Write rights. `{storageClass, taskId}`; 404 for an id that is not a running task of the class's tenants, 409 when they could not be listed. No MCP tool |
| `Existing.Classes[].Delete`, `Existing.Classes[].Tenants[].Delete` (`{User, PasswordSecret}`) | `LogStoreConfig.cs`, `LogStoreTarget.Delete`, `CanDelete` | Step 8.7. Optional delete login of an existing store; the bundled store needs none |
| Page writes of the types tab (POST, antiforgery): `CreateProductType`, `UpdateProductType?name`, `DeleteProductType?name`, `SetProductTypeSources?name`, `SetProductTypeRules?name`, `SetMaskingRules`, `SetProductTypeSensors?name`, `SetProductTypeQueries?name` | `ProductLogsController` | The request DTOs of `/api/v1`; the same 422 keys and 409 as REST. `CreateProductType` answers 200 with the type (REST: 201), `DeleteProductType` 200 with it (REST: 204) |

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
| `src/server/HSMServer/Model/ManagementApi/ProductLogs/LogStoreDtos.cs` | The store's wire shape and its mapper; the disk, hits and volumes shapes (step 8.6) |
| `src/server/HSMServer.Core/LogStore/LogStoreUsage.cs` | Step 8.6: the last disk sample per class, and the store reads of the Store tab (lines per day, volumes): their queries, cache, single flight, gate per class, deadline and row cap |
| `src/server/HSMServer/Model/ManagementApi/ProductLogs/LogHostsDtos.cs` | Step 8.6: the hosts list of all products |
| `src/server/HSMServer.Core/LogStore/LogStoreDeletions.cs` | Step 8.7: the filter of a deletion, its counts, the confirmation token, the start, list and stop of the store's tasks, the recent list |
| `src/server/HSMServer.Core/LogStore/ILogStoreDeleteClient.cs`, `VictoriaLogsClient.cs` | Step 8.7: `/delete/run_task`, `/delete/active_tasks`, `/delete/stop_task` |
| `src/server/HSMServer/Model/ManagementApi/ProductLogs/LogDeletionDtos.cs` | Step 8.7: the deletion wire shapes |
| `src/server/HSMServer.Core/ProductLogs/ProductLogsService.cs` | The revision checks of the whole-list writes |
| `src/server/HSMServer/ServerConfiguration/Sections/LogStoreConfig.cs` | `MaxDiskVariable`, the disk cap read for display |
| `src/server/HSMServer/Controllers/ProductLogsController.cs` | The page and its JSON actions |
| `src/server/HSMServer/Model/ProductLogsPage/ProductLogsPageViewModel.cs` | The tab, the selected product and the initial JSON |
| `src/server/HSMServer/Views/ProductLogs/Index.cshtml` | The tab shell, the panes (Store and Hosts since step 8.6; the Hosts tab's ids are `plAllHosts*`, as `plHosts*` are the Products tab's), the Deletion tab (step 8.7) |
| `src/server/HSMServer/wwwroot/src/ts/product-logs/` | `api.ts` (fetch, antiforgery header, envelope), `dom.ts` (text-only helpers, the `/logs/` link check), `errors.ts` (422 keys to fields, banners), `fields.ts` (labelled fields with their 422 keys; whole numbers only), `lists.ts`, `sources.ts` (the source cards of both tabs), `masking.ts`, `rules.ts`, `sensors.ts` (sensors, saved queries and their links), `products.ts`, `names.ts`, `types.ts` (the Product types tab), `store.ts` and `hosts.ts` (step 8.6), `deletion.ts` (step 8.7), `index.ts` (tabs, deep links); imported by `wwwroot/src/index.js` |
| `src/server/HSMServer/Model/ManagementApi/ProductLogs/LogSavedQueriesDtos.cs` | `ProductQueryLinksDto` and the page's link mapping (`ToPageLink`) |
| `src/server/HSMServer.Core/ProductLogs/Preview/LogRulePreview.cs`, `RustRegex.cs`, `VrlValues.cs`, `VrlTimestampParser.cs` | The preview's engine: the generated VRL mirrored in .NET, the Rust-to-.NET pattern translation, VRL values (JSON encoding, conversions, key-value), chrono's timestamp parsing |
| `src/server/HSMServer.Core/ProductLogs/Preview/LogPreviewStoreReader.cs` | The bounded read of recent lines for a preview |
| `src/server/HSMServer/Model/ManagementApi/ProductLogs/LogRulesPreviewDtos.cs` | The preview's wire shapes |
| `src/server/HSMServer/wwwroot/src/ts/product-logs/preview.ts` | The pasted lines and the text-only rendering of the answer |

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
- `Mcp/HsmMcpServerRegistrationTests.cs`, `Mcp/HsmMcpWireTests.cs`: the tool count (82) and names; the SDK logs no tool argument under the server's Trace level.
- `LogStore/LogStoreUsageTests.cs`, `Controllers/ProductLogsApiControllerTests.StoreHosts.cs`, `LogStore/LogStoreSensorsTests.cs`: the Store and Hosts tabs' backend (step 8.6, see `tests.md`).
- `Controllers/ProductLogsApiControllerTests.Preview.cs`, `ProductLogs/LogRulePreviewParityTests.cs`, `ProductLogs/RustRegexTests.cs`: the rules preview (see `tests.md`).
- `Controllers/ProductLogsControllerTests.cs` and `Views/EncodedOutputViewTests.cs`: the page, its Product types tab included (see `tests.md`).
- `LogStore/LogStoreDeletionsTests.cs`, `Controllers/ProductLogsApiControllerTests.Deletion.cs`, `LogStore/VictoriaLogsClientTests.cs`, `LogStore/LogStoreConfigTests.cs`; `caddy/test-log-store.sh`: deletion by filter (step 8.7, see `tests.md`).

## Known Issues / Limitations

- Deletion by filter:
  - A deletion cannot be undone; stopping one keeps what was already deleted.
  - The confirmation token and the list of deletions started from this server are in memory: a restart refuses an outstanding token (preview again) and empties the list. The journal keeps every run and stop.
  - The counts are those of the preview: lines written into the window after it are deleted too, and the journal says "counted at the preview".
  - The store deletes in the background; the page shows a task as running until the store's list no longer has it.
- The Store tab's volumes and lines per day are kept for 10 minutes: a line written meanwhile shows after that. The disk sample is as old as the store sensors' last period.
- The hosts list is built from each product's host states in memory on every read, then filtered and paged; it is not indexed.
- The rules preview is an approximation of Vector (decision 14: no Vector in the server). Besides the refused constructs above, the known differences are:
  - .NET matches UTF-16 code units, so a pattern that counts characters outside the Basic Multilingual Plane may differ.
  - Unicode classes and case folding follow .NET's tables.
  - Upper and lower case use the invariant mapping (no `ß` to `SS`).
  - A timestamp without an offset is read as UTC, while a host reads it in Vector's time zone.
  - `\b` stays Unicode under `(?-u)`.
  - Edge cases of `keyValue` escapes.

  The credentials check is the preview's own, and each line says what it did (`redactions`).
- A pasted line cannot end with a CR on the page (a text area's line break); REST and MCP take any line.
- `GetProducts` (the picker) and `GetProductQueryLinks` have no REST route or MCP tool.
- The structured step editor covers the step kinds and members of today's model; anything else (a new member, a kind the page does not know) is edited as JSON.
- A product's revision covers its whole log model, so a sources draft is refused after a change of the product's names or type too. The page then reads the product again.
