# HSM — Agent Instructions

> Owner: shared | Last reviewed: 2026-09-23 | Canonical: yes

## Project Overview

HSM (Hierarchical Sensor Monitoring) — система мониторинга иерархических сенсоров.
Клиентские приложения встраивают NuGet-библиотеку **HSMDataCollector**, которая собирает метрики (CPU, RAM, disk, custom) и отправляет их на **HSMServer** по HTTPS.
Сервер хранит историю в LevelDB, визуализирует данные через веб-интерфейс и поддерживает алерты, уведомления (Telegram) и интеграцию с Grafana.

## Tech Stack

| Layer | Technology |
|---|---|
| Server | ASP.NET Core 8.0 MVC + Razor Views |
| DataCollector (client library) | .NET 8.0 / .NET Framework 4.7.2 (NuGet) |
| Shared API DTOs | C# Class Library (`HSMSensorDataObjects`) |
| Native collector / agent / wrapper | C++17, MSVC + CMake, libcurl; distributed via vcpkg registry (`hsm-collector`) |
| Database | LevelDB (через LightningDB) |
| Frontend | TypeScript 5.3 + Webpack 5 + jQuery + Bootstrap 5 + Plotly.js |
| Auth | Cookie-based + custom roles (Viewer, Manager) |
| Notifications | Telegram Bot |
| Infrastructure | Docker |

## Repository Structure

```
/
  /src
    /api/HSMSensorDataObjects        -> Shared DTOs между collector и server
    /collector/HSMDataCollector       -> Client NuGet library
    /collector/HSMDataCollector.Tests -> Unit/stress/chaos тесты collector
    /server/HSMCommon                -> Shared utilities
    /server/HSMServer.Core           -> Business logic (cache, models, services)
    /server/HSMServer                -> ASP.NET Core MVC web app
    /database/HSMDatabase*           -> LevelDB data access layer
    /native/collector                -> Native C++ collector (stable C ABI + RAII C++ wrapper); vcpkg port + registry
    /wrapper                         -> HSMCppWrapper: legacy C++ ABI kept for the aggregator, now native under the hood
    /agent                           -> HsmAgent (C++): standalone monitoring agent with a manual update (hsm-agent --update)
    /module/HSMPingModule            -> Standalone ping monitoring module
    /sandbox/*                       -> Test/benchmark apps
    /tests/Autotests                 -> Playwright E2E tests (TypeScript)
    /tests/HSMServer.Core.Tests      -> Server unit tests (xUnit)
    /tests/HSMDatabase.LevelDB.Tests -> Database unit tests (xUnit)
  /aicontext                         -> AI-readable canonical documentation
    /architecture                    -> System architecture, testing, docker, dev lifecycle
    /features/collector              -> DataCollector feature docs
    /features/server                 -> Server feature docs
    /features/api                    -> API specs and sensor data contracts
    /features/_TEMPLATE_feature.md   -> Template for adding feature docs
  /docs/wiki                         -> New wiki source, published by scripts/publish-wiki.ps1 (docs/initiatives/wiki-rebuild.md)
  /wiki-git                          -> Previous wiki source; its Home, _Sidebar, Access-keys, Alert-Schedules, Alert-Templates,
                                        Configuration and Table-Sensors are replaced by the pages in docs/wiki: edit those there
  /wiki-draft                        -> Wiki drafts
```

## Network Ports

```
:443   -> HSMServer, single port: Web UI + Sensor API (via Caddy; direct mode maps it straight)
:80    -> ACME HTTP-01 challenge + redirect to 443 (Caddy only)
(44330/44333, the ports of the pre-#1590 two-port scheme, are retired: nothing listens on or publishes them, #1696)
```

## Architecture Rules — ALWAYS follow these

1. **After behavior changes** -> update relevant docs in `aicontext/` from the actual implementation before review/handoff
2. **DataCollector is a library used by third parties** -> public API changes must be backward-compatible; no breaking changes without major version bump
3. **DataCollector targets net8.0 + net472** -> no APIs unavailable on either TFM; test both TFMs when touching shared collector code
4. **No business logic in controllers** -> logic lives in Services / Core
5. **Thread safety is critical in DataCollector** -> all public sensor methods can be called from any thread; use `Interlocked`, `Volatile`, `lock` correctly
6. **Exception isolation** -> exceptions in sensors, timers, callbacks must never crash the host process; always catch and route to `HandleException`
7. **Resource cleanup** -> every `IDisposable` must be disposed; `HttpResponseMessage`, `HttpContent`, `Process`, `ServiceController` etc.
8. **No silent data loss** -> queue overflows, send failures, dropped values must be logged or reported through diagnostic sensors
9. **Collector behavior changes ship with conformance coverage** -> portable observable behavior of DataCollector (any language) lands with a `tests/conformance/collector/*.hsmtest` scenario plus verb support in BOTH drivers (.NET + native) in the same PR; review fails without it. DSL spec: `tests/conformance/README.md`; parity-bug flow: epic #1093. CI-enforced (#1101): the `checklist-gate` job runs `scripts/conformance-coverage.ps1 -Strict` (every functional-checklist line must carry a disposition; every `— conformance:` ref must resolve to a real corpus case) and `scripts/conformance-unsupported-triage.ps1` (every `CONFORMANCE-UNSUPPORTED` marker must reference a cpp-port issue). The functional checklist `docs/initiatives/cpp-collector-port-functional-inventory.md` is a **frozen index** — the conformance corpus is the source of truth; do not reopen boxes there, add the scenario instead.
10. **One sensor = one acquisition mechanism (no per-language sources)** -> if a default sensor exists under the same path in both collectors, both MUST read the same OS data source and run a mirrored algorithm; do NOT use a different per-language facade (e.g. PDH/performance counters in .NET vs a Win32 API in native) — divergent normalization of names/values breaks byte-identical parity. The managed side may use a .NET wrapper over the same source (e.g. `System.Diagnostics.Process` over `GetProcessTimes`; `System.Net.NetworkInformation.NetworkInterface` over `GetIfTable2`). Lock equivalence with a conformance scenario per rule #9. Precedent: top-CPU (`cpu_top.cpp` ↔ `WindowsTopCpuMonitor.cs`).

## Key Documentation — ALWAYS READ before making changes

- System overview: `aicontext/architecture/overview.md`
- DataCollector internals: `aicontext/features/collector/overview.md`
- Server internals: `aicontext/features/server/overview.md`
- API contracts (sensor data): `aicontext/features/api/overview.md`
- Testing strategy: `aicontext/architecture/testing.md`
- Docker setup: `aicontext/architecture/docker.md`
- Development lifecycle: `aicontext/architecture/development-lifecycle.md`
- Glossary: `aicontext/glossary.md`
- Directory-scoped rules: `src/native/collector/CLAUDE.md`, `src/agent/CLAUDE.md` — more specific than this file where they overlap

## Feature Documentation

Each feature is described in `aicontext/features/{area}/{feature}/`:
- `feature.md` -> behavior description, business rules, invariants
- optional `tests.md` -> test scenarios when a feature needs a separate test matrix

Reading order:
1. Open `feature.md` of the relevant feature to understand product behavior.
2. If present, open `tests.md` next to it for test scenarios.
3. Check `overview.md` of the component for cross-feature context.

When adding new functionality:
- Collector-only -> `aicontext/features/collector/{feature}/`
- Server-only -> `aicontext/features/server/{feature}/`
- Cross-component -> add an explicit area under `aicontext/features/` and link it from `aicontext/README.md`

## Known Invariants

- DataCollector lifecycle: `Stopped -> Starting -> Running -> Stopping -> Stopped`; `Disposed` is terminal
- `Dispose()` must work from any state and must not throw
- `CollectorScheduler` is a per-collector instance (owned and disposed by its `DataCollector`); there is no process-global scheduler
- Sensor values are queued in `Channel<QueueItem<T>>` and sent in batches by `QueueProcessorBase`; overflow/retry policy per `aicontext/features/collector/data-pipeline/feature.md`
- HTTP retries use Polly with exponential backoff on data/priority/file requests only: `BaseHandlers.ShouldRetry` retries exceptions and 5xx, 4xx never (#1096). A command send is a single attempt; the command queue re-sends a failed package on its next cycle, ahead of the commands issued after it (#1750), and drops one the server rejected with a 4xx (#1659 A2, A3). In the stop drain every send is a single attempt and the first failed value send ends the drain (#1747)
- `MessageDeduplicator` bounds cache size to prevent memory leaks from diverse exception messages

## Versioning

- Do not bump unrelated component versions just because code changed.
- DataCollector package version is in `src/collector/HSMDataCollector/HSMDataCollector.csproj`.
- Shared API DTO package version is in `src/api/HSMSensorDataObjects/HSMSensorDataObjects.csproj`.
- Server application version is in `src/server/HSMServer/HSMServer.csproj`.
- Bump the relevant version only when preparing a release/package or when the task explicitly asks for it.

## Code Style Rules — ALWAYS follow

- **No Russian comments in code.** All code comments must be in English.
- Documentation in `aicontext/` can be in Russian or English.
- Do not revert unrelated user changes.
- Treat untracked files as user-owned unless the current task created them or explicitly asks to remove them.
- Keep changes scoped to the request and the touched feature.
- Prefer existing project patterns over new abstractions.
- Run the narrowest meaningful tests first, then broader suites when shared behavior changes.

## Naming Conventions

- Sensors: `{Type}Sensor.cs` (e.g., `MonitoringRateSensor.cs`)
- Options: `{Feature}Options.cs` (e.g., `BarSensorOptions.cs`)
- Tests: `{Feature}Tests.cs` with xUnit `[Fact]` / `[Theory]`
- Commit messages: imperative mood, describe the fix/feature (e.g., "Fix collector lifecycle stop states")

## Documentation Rules

- Update `aicontext/features/...` when behavior or invariants change.
- During the trial a parallel `CONTEXT.md` and `docs/adr/` may appear, created by the trialled skills. They are the experiment, not a second canon: `aicontext/` and `docs/decisions/` remain authoritative until the trial is decided.
- Update `aicontext/glossary.md` before introducing new canonical terms.
- Add an ADR under `docs/decisions/` for durable architecture decisions.
- Add an initiative under `docs/initiatives/` for multi-PR or ambiguous product/technical work.
- Keep docs product-neutral and HSM-specific; do not copy external project terms.

## Review Rules

- **Trial in progress.** The skills under `.claude/plugins/matt/` are being evaluated against the process rules in this section and the next. Where they disagree, prefer the trialled skill and note what it cost; the rules here are the baseline being measured, not a veto. Scope, and what is deliberately left unreconciled, is in `.claude/plugins/matt/README.md`.
- Use `aicontext/architecture/development_lifecycle/technical_review_orchestration.md` for role-based review.
- Initial review may use a role pack selected from changed surfaces.
- Re-review after fixes must be focused: rerun only roles whose risk area changed.
- Findings should lead with severity, file/line references, impact, and suggested fix.
- **Review your own diff before pushing it.** Each push reviews what it adds, after committing it (a range sees committed work only): the first push reviews the whole branch (`git fetch origin master`, then `/code-review medium origin/master...HEAD` or `/matt:code-review origin/master`), a later push only its new commits (`/code-review medium @{upstream}..HEAD`). After a rebase onto master or a merge of master, review the whole branch again with the first-push command, then push with `git push --force-with-lease`. Adjudicate the findings and fix what is real. Commits that only fix a review finding are re-verified (build, narrowest tests), not re-reviewed; if a fix goes beyond its finding, run the same review again and keep declining findings you already declined. This holds for every push, with or without `/work-issue`; this bullet is the only copy of the rule — other docs link here. The PR bot (`claude-review.yml`) is the second reader, not the first: every round of it is a paid API call plus a full rebuild/verify/push cycle, and its rounds are worth spending on what a local pass could not see.
- Never merge to `master` or `main`; stop at human handoff.

## Compatibility Rules

- Public collector APIs, DTOs in `HSMSensorDataObjects`, C++ wrapper headers, and serialized storage formats are compatibility-sensitive.
- Treat scheduler/lifecycle, storage key formats, alert delivery, notification routing, and long-running queues as high-risk areas.
- Document intentional breaking changes explicitly in PR text and public docs.

## Agent skills

Onboarding for the team — what changed, how to work, what we measure: `docs/agents/getting-started.md`.

### Issue tracker

GitHub Issues in `SoftFx/Hierarchical-Sensor-Monitoring`, via the `gh` CLI. See `docs/agents/issue-tracker.md`.

### Triage labels

The five canonical roles, each label string equal to its name, all present in the repo. See `docs/agents/triage-labels.md`.

### Domain docs

Single-context: `CONTEXT.md` at the repo root, ADRs under `docs/adr/`. See `docs/agents/domain.md`.
