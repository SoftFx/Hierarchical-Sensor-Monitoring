# Feature: Dashboard access

> Owner: server | Last reviewed: 2026-12-28 | Canonical: yes
> Scope: who may read a dashboard, a panel and a source, and who may change a dashboard (#2212): the rule, the surfaces it covers (the list, the page, the panel partial, the feeds and the top menu), the lookups the controller resolves ids through, and what a refused request looks like. How a panel gets its sources is `dashboards/feature.md`.

---

## Overview

A dashboard is a process-wide object, like the tree: the dashboard storage holds every dashboard, with sources of every product. Before #2212 no action of `DashboardsController` asked who the caller was. Any signed-in user, a self-registered account with no role on any product included, could open and change every dashboard; could read the sensors of any product through a dashboard, by id or through the scan of a template like `*/*/*`, which listed their full paths; and could change the layout for everyone. The page had hidden its edit controls from non-admins since April 2024; the request was never checked.

Two rules, the two the rest of the web UI holds (`web-ui-access/feature.md`):

1. **Reading is open to every signed-in user and filtered by the products they have a role on.** A Viewer sees of a dashboard the lines of their products; an account without a role sees no dashboard.
2. **Changing a dashboard is the admins' alone.** Every mutation carries `[AuthorizeIsAdmin]`, which the page's controls always assumed.

## Invariants

### What a user may read

- A **source** is visible to a user who is an admin or holds any role, Viewer or Manager, on the root product of its sensor. This is the rule the tree is built by, taken from `UserTreeAccess.IsRootProductVisibleTo`; roles are held per root product, so a role on a nested node counts for nothing here either.
- A **panel** is visible to a user who is not an admin when it has at least one visible source, and a **dashboard** when it has at least one visible panel. One that has nothing to show them is not shown to them at all: it is neither in the list nor in the top menu, and its address is answered like an unknown one.
- **An admin sees every dashboard and panel as it is, an empty one too.** A panel just added, or one whose template has matched nothing yet, is the admin's to fill: hiding it would take away its **Edit** entry, which is in the panel itself.
- **The rule is applied per request, to what is handed out.** Nothing of a dashboard changes when it is read. A role taken away holds from the next request on, as in the tree.
- **A view model is built for a viewer.** `DashboardViewModel` and `PanelViewModel` take the signed-in user and carry the panels and sources they may see, and nothing else: the history loaded for the page is that of those sources, and the last update of a panel is read off them only. The templates of a panel belong to its editor and are carried for an admin only.
- **The feeds carry the visible sources only.** `GetPanelUpdates` answers the `{id, update}` pairs of the sources the user sees; a panel with none is answered like an unknown panel. `Source` answers the updates of one source, and a source the user cannot see is answered like an unknown one.
- **A refused id is answered exactly like an unknown id**, and nothing of it is named: the page of a dashboard with nothing visible for the user redirects to the list as an unknown id does; the panel partial of a panel the user sees no source of is 400, like an unknown panel. The redirect names the action (`RedirectToAction(nameof(Index))`): a relative `Dashboards` sent from `/Dashboards/{id}` is resolved by the browser to `/Dashboards/Dashboards`, which is no route.
- The sources a subscription adds by itself (`dashboards/feature.md`) are not filtered: they are added on the thread of the cache for every product, with no user involved. The filter sits where a dashboard is read.

### What a user may change

- **Every mutating action of `DashboardsController` carries `[AuthorizeIsAdmin]`** and answers 401 to everyone else: making a dashboard (`CreateDashboard`), saving its settings and its panels' places (`EditDashboard` POST), removing it (`RemoveDashboard`); making a panel (`GetPanel` with a dashboard id), its editor page (`AddDashboardPanel`), saving, moving, removing it (`SaveDashboardPanel`, `UpdatePanelSettings`, `RemovePanel`), the layouts (`Relayout`); adding a source by a sensor id (`GetSource`), changing and removing sources (`UpdateSource`, `DeleteSource`, `DeleteSources`); and the templates, the scan over every product included (`AddTemplate`, `UpdateTemplate`, `DeleteTemplate`, `ApplyTemplate`, `GetResultOfApplying`, `CancelApplying`, `ApplySources`). The editor's form of a source (`GetSourceSettings`) is theirs too: it renders what the client posts, and one thing more, the name of the folder whose id the client posts (`_SourceSettings`).
- **The reading actions stay open to every signed-in user:** the list (`Index`), the page (`EditDashboard` GET), the panel partial (`GetPanel` with a dashboard and a panel id) and the feeds (`GetPanelUpdates`, `Source`).
- **The page offers the controls by the same rule.** For anyone but an admin the list says **View** instead of **View/Edit** and has no **Add dashboard** and no **Remove**; the dashboard page has no **Edit**, no **Add panel**, no layout buttons and no panel menu; the period select is disabled. The edit mode of the page (`isModify=true` in the link) is the admin's too: the model carries it as false for everyone else, and the page's script takes it from the model, not from the link.
- **The panel script changes nothing for a read-only viewer.** It wires the panel's menu, and saves the place of a panel, only when the menu is rendered, which it is for an admin only (`_Panel.cshtml`, the `.action-button` marker). Before #2212 every page load of every viewer sent the coordinates of every panel, and the script stopped with an error on the menu it did not find.

## Primary Workflows

| # | Workflow | Initiator |
|---|---|---|
| 1 | A Viewer opens **Dashboards**: the list holds the dashboards that have a source of their products, the page shows the panels with such a source, with those lines and their history | operator |
| 2 | An account without a role opens **Dashboards**: the page says there are none, and the top menu lists none | operator |
| 3 | An admin creates and edits dashboards as before | administrator |
| 4 | A role is taken away: from the next request on the lines of that product are gone; a dashboard that had no other visible source leaves the list and the menu | administrator |

## API / Public Contracts

| Contract | Location | Notes |
|---|---|---|
| `DashboardAccess` | `src/server/HSMServer/Dashboards/DashboardAccess.cs` | The rule: `IsVisibleTo(user)` on a `PanelDatasource`, a `Panel` and a `Dashboard`; `VisibleSources(user)`, `VisiblePanels(user)`. Static, no state |
| `DashboardViewModel(dashboard, folders, viewer, isModify)`, `PanelViewModel(panel, dashboardId, folders, viewer)` | `src/server/HSMServer/Model/Dashboards/` | The viewer is a required argument: there is no way to build a model from a dashboard or a panel without saying who looks at it. The parameterless constructors stay for the binding of `SaveDashboardPanel`'s form and carry nothing of the server |
| The reading actions of `DashboardsController` | `src/server/HSMServer/Controllers/DashboardsController.cs` | Resolve ids through `TryGetVisibleBoard`, `TryGetVisiblePanel`, `TryGetVisibleSource`; the storage's plain lookups are for the admins' actions |

No route, DTO or storage format changes. The JSON of `GetPanelUpdates` and `Source` keeps its shape; for a non-admin the list has fewer items.

## Key Files

| File | Purpose |
|---|---|
| `src/server/HSMServer/Dashboards/DashboardAccess.cs` | The visibility rule, for the three things a dashboard is made of |
| `src/server/HSMServer/Controllers/DashboardsController.cs` | `[AuthorizeIsAdmin]` on every mutation; the reading actions look up through the visible lookups |
| `src/server/HSMServer/Model/Dashboards/DashboardViewModel.cs`, `PanelViewModel.cs` | Built for a viewer: the visible panels and sources only, templates for an admin only |
| `src/server/HSMServer/Views/Shared/_DashboardMenu.cshtml` | The dashboards of the top menu: the ones the user may see, and no list to open when there is none |
| `src/server/HSMServer/Views/Dashboards/Index.cshtml`, `EditDashboard.cshtml` | The controls by role; "No dashboards" for an empty list |
| `src/server/HSMServer/wwwroot/src/ts/dashboard.panel.ts` | `Panel.canEdit`: the menu and the place of a panel are the admins' |

## Storage / Persistence

None. The stored dashboards are not changed and carry no access information: the author (`AuthorId`) is shown in the list and grants nothing.

## UI / Operator Visibility

- A Viewer's **Dashboards**: only the dashboards with a line of their products, each with the panels that have one; on a panel, only those lines. The page is read-only.
- An account without a role: **Dashboards** says "No dashboards"; the top menu has the **Dashboards** link and no list.
- A user who opens the address of a dashboard they may not see lands on the list, as for a dashboard that does not exist.

## Dependencies

- Depends on: `web-ui-access/feature.md` (`UserTreeAccess.IsRootProductVisibleTo`, `[AuthorizeIsAdmin]`); the sensor tree for the root product of a sensor.
- Used by: the dashboards pages, their partials and feeds, and the top menu of every page.

## Tests

- `src/tests/HSMServer.Core.Tests/Controllers/DashboardsControllerAccessTests.cs` — over a real cache and a real `DashboardManager` (`Dashboards/DashboardAccessTree.cs`: two products, two boards, five users): the list, the page, the panel partial and both feeds for a Viewer, for a Manager of the product, for a Viewer of the other product, for an account with no role and for an admin; the last update read off the visible sources; a refused id answered like an unknown one, the page by a redirect to the list's action; the edit mode for an admin only; the role taken away; every action of the admins, `GetSourceSettings` included, refused to every non-admin and open to an admin, the gate run the way MVC runs it; every action of the controller either a reading action or behind `[AuthorizeIsAdmin]`; an admin still edits.
- `src/tests/HSMServer.Core.Tests/Views/DashboardViewsTests.cs` — the compiled views rendered through `ViewRenderer`: the top menu, the list and the dashboard page for a Viewer, an account with no role and an admin; the lines the page's JSON carries; the controls by role.

## Known Issues / Limitations

- The name and description of a dashboard, and the names of the panels a user sees, are written by admins and are shown to everyone who sees one source of the dashboard.
- The type and the unit a panel is initialised with (`MainSensorType`, `MainUnit`) are those of the first source ever put on it, a visible one or not. They are a type and a unit, not a value.
- `EditDashboard` POST with the id of a dashboard that does not exist still fails with an unhandled exception (`TryUpdate` of a null board); since the action is the admins', it is left as it was.
- The Playwright suite has no spec for the read-only dashboard page: it needs a running server. The manual check on DEV: as a Viewer, open a dashboard with a line of another product; as an account with no role, open **Dashboards**; and open the address of a dashboard the user may not see, and one that does not exist, and see both land on the list.
