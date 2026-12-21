# Initiative: Rebuild the HSM wiki for external users and AI agents

> Owner: shared | Last reviewed: 2026-12-21 | Status: every planned page is written, merged in #2214 and published to the GitHub wiki on 2026-12-16; 43 old pages were removed the same day; open: `Product-Logs` stays out of the menu until epic #2034 reaches master, then check it again | Canonical: yes

## Problem

The public wiki grew page by page alongside the code. Explanations, instructions and reference are
mixed on one page, and hand-copied reference facts drift from the code: while writing the new README
(PR #1971) three errors were found that would mislead a newcomer or an AI agent — the NuGet package
name, the menu path for changing the password, and the type format of a batch send.

The readers are now external users, and the first reader of a page is often an AI agent that sets
HSM up or works with it for a person.

## Goals

- A wiki organised around the reader's tasks, written from scratch and checked against the code.
- Every page answers one question, with the answer in its first lines.
- Every instruction says what the reader should see after each step and how to check it.
- Reference that can be produced from the code is produced from the code.

## Non-Goals

- Internal design documentation: that stays in `aicontext/`, `docs/decisions/` and `docs/initiatives/`.
- A second language. The wiki is English only.
- Rewriting the existing wiki page by page. The new wiki is written from scratch; old pages are
  retired when the new ones replace them.

## Current Behavior

- The README (PR #1971) and `AGENT-SETUP.md` were rewritten for external users and AI agents.
- The existing wiki source lives in `wiki-git/`; it is not used as a source for the new pages.

## Proposed Direction

### Principles

1. **Four kinds of pages, never mixed:** Learn (a guided path to a result), How-to (one task per
   page), Reference (exact facts), Concepts (how it works).
2. **One page answers one question.** The answer comes first, then steps and details.
3. **Every step has an expected result and a check.**
4. **Reference is generated from the code** where possible: the management API (swagger), MCP tools,
   alert message variables, sensor types, server settings.
5. **No version or reading-time header on pages** (decided 2026-11-30): versions change with every
   release. A fact that holds only from some version says so in the sentence where it matters.
6. **The source lives in the repository** (`docs/wiki/`), goes through PRs and review, and is
   published to the GitHub wiki. Page files use GitHub wiki names (`Page-Name.md`) and wiki-style
   links (the page name without `.md`), so the folder can be pushed to the wiki as is.
7. **Written for AI agents first, people second:** meaning lives in text, never only in images;
   commands are complete and copyable; placeholders look the same everywhere (`<HSM_DOMAIN>`);
   steps only a person can do are marked **USER**; no hidden instructions.

### Page template

```text
# <Task or question>
Before you start: ...
<The answer in one to three sentences>
## Steps — numbered, each with its expected result
## Check — how to confirm it works
## If it fails — common errors and what to do
## See also
```

### Structure

**1. Start**

| Page | Content | Wave |
|---|---|---|
| Home | What HSM is; routes by role: administrator, developer, automation | 1 |
| Concepts | Product, node, sensor, path, value, status, access key, API token, alert, chat, folder | 1 |
| Tutorial: Getting Started | Install (with an AI agent or by hand) → product → values → history → chat → value rule → silence rule → mute → AI agent | 1 |
| Set Up With an AI Agent | `AGENT-SETUP.md` and what the person does | 3 |

**2. Run the server** (administrator)

| Page | Content | Wave |
|---|---|---|
| Install | Docker Compose and certificate modes | 1 |
| Configuration | The Configuration menu and every tab of Settings | 3 |
| Upgrade and Roll Back | Updating, rolling back, what to read before an update | 3 |
| Users, Roles and SSO | Viewer, Manager, administrator; OpenID Connect | 3 |
| Security Checklist | Default password, tokens, keys, network | 1 |
| Storage and Retention | History period, sealed history, disk use | 3 |
| Backups and Restore | Backups and restore | 3 |
| Self-Monitoring | The HSM Server Monitoring product | 3 |
| Troubleshooting | Health check, certificates, logs, common errors | 1 |

**3. Send data** (developer and integrator)

| Page | Content | Wave |
|---|---|---|
| Choose a Source | Choice table: agent, probe, libraries, REST | 1 |
| Access Keys | Making, permissions, blocking | 3 |
| Windows Agent | Install, configure, update, remove | 1 |
| Linux Probe | The same for Debian | 1 |
| .NET Collector Quick Start | The first lines of code | 1 |
| .NET Collector Sensors | Sensor types and default sensors | 3 |
| .NET Collector Lifecycle and Diagnostics | Start and stop, queues, collector logs | 3 |
| C++ Collector | vcpkg, C ABI, RAII wrapper | 3 |
| Table Sensors | Table sensors | 3 |
| Large Files and Dumps | Large files and dumps | 3 |
| Product Logs | Log files of applications in one place; the feature is not released yet (epic #2034) | after 3 |
| Sensor Paths, Moves and Aliases | Renaming and moving without losing history | 3 |

**4. Alerts and notifications**

| Page | Content | Wave |
|---|---|---|
| How Alerts Work | Evaluation, statuses, silence, confirmation, repeat | 1 |
| Value Rules | Rules on values | 3 |
| Silence Rules | TTL rules | 3 |
| Alert Templates | One rule for many sensors | 3 |
| Alert Schedules | Working hours, YAML | 3 |
| Mute | Muting a sensor | 3 |
| Chats | Telegram, Slack, Mattermost | 1 |
| Alert Cookbook | Ready recipes: service silent, CPU high for 10 minutes, errors grow, disk running out | 3 |

**5. Look at data**

| Page | Content | Wave |
|---|---|---|
| Web UI Tour | Tree, filters, context menu, sensor page, product page | 3 |
| Folders and Products | The Products page: adding, settings, folders, moving, removing | 3 |
| Dashboards | Built-in dashboards | 3 |
| Grafana | Grafana data source | 3 |
| Export History | CSV export | 3 |

**6. Automate** (scripts and AI agents)

| Page | Content | Wave |
|---|---|---|
| API Tokens | Creating, rights, read-only, revoking | 3 |
| Management API Guide | Principles, paging, dry run, errors; link to swagger | 3 |
| Connect an MCP Client | Configuration for common MCP clients | 1 |
| Agent Recipes | Investigate an incident, install agents on many machines, set alerts for a product, roll back a change | 3 |
| Journal and Rollback | The change journal and rollback | 3 |

**7. Reference** (generated or checked against the code)

| Page | Content | Wave |
|---|---|---|
| Sensor API | Data ingestion endpoints | 2 |
| Management API | Generated from swagger | 2 |
| MCP Tools | Generated from the code | 2 |
| Sensor Types and Statuses | Types and statuses | 2 |
| Alert Conditions and Message Variables | Conditions and template variables | 2 |
| Server Configuration | Every `appsettings` section | 2 |
| Limits and Defaults | Batch size, history period, token quotas | 2 |
| Ports and Endpoints | Ports and addresses | 2 |
| Version Compatibility | Which server, collector and agent versions work together | 2 |
| Glossary | Terms | 2 |

**8. For contributors** — architecture, build, tests, releases: short pages that point to
`aicontext/` without repeating it. Wave 3.

## Work Breakdown

| Step | Scope | Notes |
|---|---|---|
| 1 | Wave 1: the 13 pages the README needs | `docs/wiki/`, facts checked against the code |
| 2 | Publishing `docs/wiki/` to the GitHub wiki | `scripts/publish-wiki.ps1`, run by hand (2026-11-30); see Publishing |
| 3 | Wave 2: reference pages | Six generated by `scripts/wiki-reference.py`, four written by hand; a CI check is open |
| 4 | Wave 3: the remaining pages | Alerts, Automate, then the other 20 pages together with a refresh of all earlier pages against `master` |
| 5 | Keeping the pages current | `scripts/wiki-freshness.py`; see below |
| 6 | Retire the old pages | Done 2026-12-16: 43 pages removed, their addresses open Home. The last one, `Product-Logs`, is rewritten as a page of this wiki. `McpWikiUrl` in `ViewConstants.cs` still links to the removed page `MCP`: it should link to `Connect-an-MCP-Client` |
| 7 | Check `Product-Logs` when epic #2034 reaches master | The page was written from `feature/2034-product-logs` (server 3.46.20) and not tried on a server. Because this wiki describes the latest release only, no other page links to it since 2026-12-21; it opens by its address. When the epic lands: check its steps, drop "not in a release yet", link it from `_Sidebar`, `Home`, `Choose-a-Source`, `Linux-Probe` and `Windows-Agent`, add **Product logs** to the menu table of `Configuration`, delete the older copy `wiki-git/Product-Logs.md` that the epic's branch carries, and map the page to the feature's own documents in `sources.json` |

## Wave 1 verification (2026-11-30)

Checked on throwaway servers and containers, not on a shared stand:

| Page | How it was checked |
|---|---|
| Install | Fresh Docker Compose install from the published `docker-compose.yml` and `.env.example` (images `latest` = server 3.46.0, `hsm-caddy:2.11.4-9`), `self-signed` mode on spare ports; folders, health, certificate issuer, `testConnection` |
| Security Checklist, Tutorial | Web UI: password change under Configuration → Users (the old password stops working), Add product, Add folder with a product, Access keys copy, folder Chats tab; management API calls of the tutorial, the rule fires and sets `Error` |
| .NET Collector Quick Start | `dotnet add package` installs 3.5.0; the page's code built for net8.0 and ran against the server; sensors appeared |
| Windows Agent | One-time link (second use 404), bundle contents, `config.json`, the untrusted-certificate setting baked into a new bundle; the agent ran with `--console` and its own config (the machine runs its own HSMAgent service, so the install script was not run) |
| Linux Probe | Debian 13 amd64 container with systemd: CA install, `install.sh`, `uninstall.sh`; the probe binary connected and registered its sensors |
| Connect an MCP Client | Claude Code command and `.mcp.json` format checked against the Claude Code docs; VS Code against its docs (the Copilot native format); Cursor's MCP docs could not be reached, so Cursor has no section |
| Troubleshooting, Concepts, How Alerts Work, Chats | Status codes and behaviours on a server built from master on 2026-11-27 (3.44 label) and 3.46.0 |

Not checked: Telegram end to end (needs a real bot), Slack and Mattermost webhooks, the Windows
install script and service, `systemctl` start of the probe (a container cannot provide
`LoadCredential=`).

## Wave 2: reference pages

Reference pages carry the prefix `Reference-`, so they never collide with pages of the old wiki
(`Server-Configuration`, `Glossary` and others exist there).

| Page | Source |
|---|---|
| Reference-Sensor-API | Generated: the server's OpenAPI document (tag `Sensors`), field table and enums by hand in the script |
| Reference-Management-API | Generated: the OpenAPI document, paths under `/api/v1` |
| Reference-MCP-Tools | Generated: `tools/list` of the MCP server; areas by tool name in the script |
| Reference-Sensor-Types-and-Statuses | Generated: `SensorType` and `SensorStatus` in `src/api`; public names and meanings in the script, which fails on a new member |
| Reference-Alert-Conditions | Generated: the property matrix, operation table and message variables the MCP tool schemas carry |
| Reference-Server-Settings | Generated: `Config/appsettings.json` of a fresh server; meanings in `scripts/wiki-reference/settings.json`, and the script fails on a key without one |
| Reference-Limits-and-Defaults | By hand, from the code and the settings |
| Reference-Ports-and-Endpoints | By hand |
| Reference-Version-Compatibility | By hand, from the release notes |
| Reference-Glossary | By hand, the public subset of `aicontext/glossary.md` |

Regenerating needs a fresh server of the version to document:

```bash
docker run -d --name hsm-ref --user 0 -p 127.0.0.1:8443:443 hsmonitoring/hierarchical_sensor_monitoring:<version>
docker cp hsm-ref:/app/Config/appsettings.json appsettings.json
# create a read/write API token in the web UI (default/default on a fresh server), then:
HSM_API_TOKEN=... python3 scripts/wiki-reference.py --server https://127.0.0.1:8443 --insecure --appsettings appsettings.json
```

`--check` reports out-of-date pages without writing; `--dump-dir` and `--input-dir` save and reuse the
inputs without a server. A CI job that runs the check on every release needs a server image in the
pipeline; it is left open.

Descriptions in the OpenAPI document and the MCP schemas are written for developers and agents; the
script removes issue and ADR references from them. Better wording belongs in the code, where it also
improves `/api/swagger` and the tool descriptions agents read.

## Keeping the pages current

The wiki is a hybrid (decided 2026-12-15). Explanations, instructions and recipes are written by hand.
Reference is generated. For the exact API of one server the pages link to that server: `/api/swagger`
and the MCP tool list always match its version.

Hand-written pages go stale silently, so `scripts/wiki-freshness/sources.json` records for every page
what it describes: the feature documents in `aicontext/`, and the code that holds exact names, labels
and defaults. `scripts/wiki-freshness.py` lists the pages whose sources changed between two refs, with
the commits. Before a release:

1. `python3 scripts/wiki-freshness.py --since server-v<previous release>` lists the pages to look at.
2. An AI agent or a person reads the commits under each page and corrects the page, or finds that
   nothing has to change.
3. `scripts/wiki-reference.py` regenerates the reference pages from the new server.
4. A person reviews the changes as a normal PR.
5. After the release the wiki is published, so that it describes the released version.

`python3 scripts/wiki-freshness.py --check` fails when a page is missing from the map, or a path in the
map no longer exists. The script points at pages; it cannot tell whether a page is right.

## Publishing

`scripts/publish-wiki.ps1` copies the pages of `docs/wiki/` at a git ref (default `origin/master`, so only
merged pages) to the GitHub wiki. Without `-Apply` it only prints the plan.

The wiki is also edited by hand, so the script keeps a list of the pages it published
(`.docs-wiki-pages` in the wiki repository) and touches only those:

- a page it owns is updated freely, unless somebody edited or deleted it in the wiki since the last
  publish: that is a conflict too, and the change goes into `docs/wiki/` first;
- a page that exists but is not owned, and differs, is a conflict: it is replaced only when named in
  `-Overwrite`, and owned from then on;
- a page is deleted only with `-Prune`, and only when it is owned, not edited in the wiki since, and
  no longer in `docs/wiki/`;
- every other page of the wiki is never touched;
- the ref must contain the commit the wiki was last published from, so that an outdated checkout does not
  put older pages back; `-AllowOlder` does that on purpose.

The first publish (2026-12-16) replaced seven pages written by hand: `Home`, `_Sidebar`, `Access-Keys`
(there as `Access-keys`), `Alert-Schedules`, `Alert-Templates`, `Configuration` and `Table-Sensors`. The other
43 old pages were removed the same day, and `Product-Logs` is rewritten here. The last commit of the old wiki is
`a0ad001b0`; reverting everything after it in a clone of the wiki brings the old wiki back.

```powershell
./scripts/publish-wiki.ps1                                      # dry run of what is merged
./scripts/publish-wiki.ps1 -Overwrite <pages> -Apply            # publish, replacing the named conflicts
./scripts/publish-wiki.ps1 -Apply                               # later: publish new and owned pages
```

Pushing needs write access to the repository (the wiki shares it).

## Decisions

- Source in the repository, published to the GitHub wiki by `scripts/publish-wiki.ps1` run by hand (2026-11-30).
- English only (2026-11-27).
- Hand-written explanations, generated reference, links to the server for its exact API (2026-12-15).
- The wiki describes the latest release only and is published together with it; a documentation site
  with versions can come later (2026-12-15).

## Open Questions

- Whether a CI job on `master` should run the script later.
- Generating reference from the code needs a script and a CI step: agree on it with the team.

## Risks

- Hand-written pages drift from the code; the freshness map shows where to look, but only if it is
  run before each release.

## Verification

- Every fact on a page is checked against the code on `master` or on a live server.
- Every command is run on a throwaway server where possible; what was not run is listed in the PR.
- All links resolve after publishing.
