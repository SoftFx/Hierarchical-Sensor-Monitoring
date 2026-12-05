# Tests: product logs administration page

> Owner: server | Last reviewed: 2026-12-05 | Canonical: yes

The page of #2043 (step 8.3: the shell, Products and Names) and the seams of step 8.1. The seams' own matrix is in `feature.md` (Tests); this file covers the page.

## Controller (`Controllers/ProductLogsControllerTests.cs`)

Over the real log model, cache and configuration database, with a cookie `User` as the caller:

- **Administrators only, twice.** The controller derives from `BaseController` (`[Authorize]`), carries `[AuthorizeIsAdmin]`, and nothing on it or its actions is `[AllowAnonymous]`. The attribute answers a viewer 401 and lets an administrator in. A viewer let past it is refused every action by the seam (403, `forbidden`), nothing changes, no journal record, and the token evaluator is never asked.
- **Every action, administrator.** Every action answers 200 without the token evaluator, and every journal record names the web user (`InitiatorInfo.AsUser("web-admin")`). A reflection test keeps the operations table equal to the controller's actions.
- **Antiforgery.** Every action declares an HTTP verb (an action without one would answer POST unchecked); every action that is not a GET carries `[ValidateAntiForgeryToken]`; nothing carries `[IgnoreAntiforgeryToken]`. Every GET changes nothing (no record, same snapshot).
- **The REST envelopes.** For an invalid tenant, a padded name, an unknown type, an unknown source kind (`sources[1].kind`), a short folder tenant and an invalid tenant on remove, the page and `/api/v1` answer the same status (422), `error` and `details` keys.
- **409.** A sources draft read before someone else saved is the same 409 body as REST (`changed meanwhile`) and changes nothing; so is one whose type changed since (`expectedTypeRevision`); read again, the same draft saves.
- **The picker.** `Products` lists a typed product with its type and logs in use, and an idle one without.
- **The page.** `Index("products", id)` selects the product; `NAMES` opens the names tab; an unknown tab or product opens products with nothing selected. The initial JSON of a product named `<img src=x onerror=alert(1)>…` has no `<` or `>` (`<` escapes) and parses back to the name.
- **Attach and remove.** A name added with a tenant (the Attach of a store name) is a name of the product and in `Names`; removing it with its tenant takes it away.

## Views (`Views/EncodedOutputViewTests.cs`)

- `Views/ProductLogs/Index.cshtml` renders a product, folder and type named `<img src=x onerror=alert(1)>` plus `</script><script>alert(2)</script>`: no `<img src=x`, one `</script>` only (the block's own), the antiforgery input, and the JSON block parses back to the exact name.
- `Views/Home/_MetaInfo.cshtml` of a product shows `administerLogs_<id>` to an administrator and not to a viewer.

## REST twin (`Controllers/ProductLogsApiControllerTests.cs`)

- `GetProducts` is in the service's operations table: it takes the seam, a cookie administrator reads it, a cookie viewer is refused.
- A product's sources listing `convention:root` (switched off) and `convention:containers` (with names) are saved with the origin `convention`, and an entry with another id that claims `convention` on the wire is an administrator's; the effective sources carry the listed conventional ones; the MCP twin maps the same. A type's sources listing `convention:root` are refused under `sources[0].id` only.

## Playwright (`src/tests/Autotests/product_logs/`)

- `admin_page_access.spec.ts`: an administrator opens the page from Configuration; a placeholder tab says "coming" and moves `?tab=`; `?tab=names` opens Names; a POST without the token is 400; a viewer has no menu item, gets 401 for the page and for `Products`.
- `names_sources.spec.ts` (serial, one product): the product page's "Administer logs" deep-links the product; a name `<img src=x onerror=alert(1)>…` shows as text on both tabs with no `img` element and no alert, its product link opens the Products tab, and it is removed; a folder source without a mask gets `is-invalid` on its mask field, then saves and appears in the effective sources; a draft saved after another write gets "Changed by someone else", keeps the typed value, and Reload drops it; the conventional root added from the kind select is saved switched off and shows so in the effective sources; with the first product's type request held (`page.route`) and its answer given a source in flight, picking a second product and then releasing the held answer leaves the second product's name, picker and (empty) sources on the page, and Save sends the second product's id with its own empty list (red on the bundle before the selection generation: the first product's source appeared).

Run against a local server: see `aicontext/architecture/testing.md` (E2E).
