# Feature: Per-product HSM Agent download (server side)

> Owner: server | Last reviewed: 2026-11-19 | Canonical: yes
> Scope: The server endpoints + UI that hand an operator or an orchestrator a ready-to-run, per-product
> HSM Agent bundle (epic #1167 W6/W7 — the admin cookie flow; #1788 — the management-API/`MCP` flow of the
> agent-installation initiative, incl. the one-time download link). The agent product itself (the C++
> Windows service) is `agent/feature.md`. The Linux sibling (**Download Linux probe**, `.tar.gz` +
> `install.sh`, #1424) is `../linux-probe-download/feature.md`.

---

## Description

An admin opens **Configuration → Downloads** (#1550), picks a product and clicks **Download Windows agent**,
or opens a product's edit page ("HSM Agent" section) and clicks **Download agent**; the server streams a zip
containing the byte-identical signed `hsm-agent.exe` + a generated `config.json` (this server's address
+ the product's access key) + silent `install-hsmagent-service.cmd`/`uninstall-hsmagent-service.cmd`
(`AgentInstallerBundle.InstallScript`/`UninstallScript`) + a `README.txt` (#1559). The client runs `install-hsmagent-service.cmd` as
Administrator → the
**C++ exe self-installs** as an auto-start Windows service and connects — zero configuration.

**The server only generates + serves the zip.** It is NOT an installer: the client-side install is the
pure-native exe's own `--install`. No .NET runtime, no C#/MSI installer is produced or required.

## Invariants

- **Signed-exe invariant.** The bundled `hsm-agent.exe` is served **byte-identical** to the published,
  signed binary. Only `config.json` is generated per product — the PE is never patched (Authenticode).
  Pinned by `AgentInstallerBundleTests.Zip_KeepsExeByteIdentical`.
- **Admin-only (the cookie flow).** `[AuthorizeIsAdmin]` on the endpoint; the UI button renders only for `User.IsAdmin`, and the
  **Downloads** menu entry and page are admin-only too (`UserRoleHelper.IsDownloadsPageAllowed`, `[AuthorizeIsAdmin]`
  on `DownloadsController`).
- **The management-API flow (#1788)** — same bundle, different gate and hand-over: `GET /api/v1/products/{id}/agent-installer?os=windows|linux`
  streams it under the management bearer to the owner holding the ProductManager role (a read-only token suffices — the
  bundle discloses a credential that level can already read); `POST …/agent-installer/link` answers a ONE-TIME
  short-lived (~10 min) download link `{url, expiresAt, fileName, size, sha256}` whose redemption endpoint
  (`GET /api/agent/installer-download?token=…`, anonymous — the token in the URL is the single-use credential) needs no
  Authorization header, so an MCP orchestrator curls the bundle on the target machine without the management bearer
  (ADR `docs/adr/0001-provision-not-push.md`). The link carries the BUILT bytes: the sha256 pins exactly what the
  redemption serves. The link URL is host-absolute from the API caller's own request, never the agent
  `ExternalConnectionUrl`. See `../management-api/feature.md` and `../mcp/feature.md` (`get_agent_installer`).
- **Never cacheable.** The zip carries the product access key, so `Installer` (like the Linux probe's
  `LinuxInstaller`, #1424) is `[ResponseCache(NoStore = true, Location = None)]` — the `ProductController`
  convention. The endpoints of the agent's manual update (`version`, `exe`) stay cacheable: their
  answers carry no credential.
- **The baked key is the product's access-key GUID.** The agent sends it in the `Key` header. Selection
  prefers the product **DefaultKey** (full permissions, never expires), else any valid key with
  send-data + add-node/add-sensor permissions.
- **Security: the key at rest on the client is admin-only (#1279).** The key sits in cleartext in
  `%ProgramData%\HSM Agent\config.json`. The generated `install-hsmagent-service.cmd` makes
  Administrators the directory's owner (`icacls … /setowner *S-1-5-32-544`) and restricts it to
  SYSTEM + Administrators (`icacls … /inheritance:r /grant *S-1-5-18:(OI)(CI)F /grant
  *S-1-5-32-544:(OI)(CI)F`, by SID so it works on localized Windows) **before** copying `config.json`
  in, which removes the inherited `Users` read. Explicit ACEs someone added by hand survive `/grant`
  until `--install` and every service start re-apply the exact owner + DACL; that re-apply also
  repairs installs made before #1279. Full rules: `../../agent/feature.md` → *Data directory access*.
  The generated script must stay identical to `src/agent/packaging/install-hsmagent-service.cmd`
  (`StaticInstallScript_MatchesGenerated`); `InstallScript_RestrictsDataDirBeforeCopyingConfig` pins
  the setowner → icacls → copy order. **Keys baked into bundles installed before #1279 were readable
  by every local user on those hosts: rotate the product access key once they run the fixed agent.**
  The key is still not encrypted (DPAPI is out of scope: the service must read it unattended).

- **The bundle explains itself (#1559).** `README.txt` (`AgentInstallerBundle.BuildReadme`, plain
  ASCII, CRLF) lists every file in the zip and covers: install and uninstall (both scripts, right-click
  "Run as administrator"), the service name `HSMAgent`, the config (`%ProgramData%\HSM Agent\config.json`)
  and log (`%ProgramData%\HSM Agent\logs\hsm-agent.log` + Application Event Log) locations, that the
  data dir is restricted to SYSTEM + Administrators (#1279), a `--console --config` troubleshooting run,
  updating (`hsm-agent.exe --update` as Administrator, or the install script run again; both keep
  the existing config — the agent does not update itself, #2026), that `hsm-agent.exe` is identical for every product and only `config.json`
  differs, and the Downloads page. `Installer` passes the absolute Downloads URL with this product
  preselected (`AgentBundleOptions.DownloadsPageUrl`); without it only the menu hint is written. The
  install hint on both pages (`_WindowsAgentInstallHint.cshtml`) points at the README. Pinned by
  `Zip_ReadmeExplainsInstallLocationsAndUpdates` + `Readme_WithoutDownloadsUrl_KeepsTheMenuHint` +
  `Update_NamesTheCommandAndTheInstallScript_NotTheDeletedScript`. A bare
  double-click on the exe shows a matching message box (`../../agent/feature.md` → *Service model*).

- **Vector in the bundle (#2040, not yet).** The generated install script passes a bundle's
  `vector\` folder to `hsm-agent.exe --install --vector-from` when it holds `vector\bin\vector.exe`
  (`AgentInstallerBundle.VectorFolder`, pinned by `InstallScript_HandsTheBundledVectorToInstall`), and
  agent releases from 0.7.0 publish that folder as `hsm-agent-vector.zip`. The zip built here does not
  carry it yet: staging the asset in `server-build.yml` and adding its entries (plus the README lines and
  the MPL-2.0 notice) is a follow-up once `agent-release.txt` names a release that has it. Until then the
  script runs a plain `--install`, as before. See `../../agent/feature.md` → *Product logs*.

## Key components

| Component | Location |
|---|---|
| Download endpoint `GET /api/agent/installer?productId=…` | `HSMServer/Controllers/AgentController.cs` |
| Bundle builder (config.json + scripts + README.txt + zip; pure/testable) | `HSMServer/Model/Agent/AgentInstallerBundle.cs` |
| Server settings "Agent connection URL" + "Allow untrusted server certificate" + "Report top processes by CPU" | `HSMServer/ServerConfiguration/Sections/AgentConfig.cs` (`ExternalConnectionUrl`, `AllowUntrustedCertificate`, `EnableTopCpuProcesses`) (+ `IServerConfig`/`ServerConfig`) |
| Settings UI (Agent tab) | `Views/Configuration/_Agent.cshtml`, `Views/Configuration/Index.cshtml`, `AgentSettingsViewModel`, `ConfigurationController.SaveAgentSettings` |
| Download button | `Views/Product/EditProduct.cshtml` — "HSM Agent" section (admin-only), which also links to the Downloads page |
| Downloads page (#1550): Configuration-menu entry, product selector, Windows + Linux cards | `Views/Shared/_Layout.cshtml` (`nav_link_Downloads`), `Controllers/DownloadsController.cs`, `Views/Downloads/Index.cshtml`, `Model/Agent/DownloadsPageService.cs` + `DownloadsViewModel.cs` (`DownloadsPageBuilder`) |
| Shared UI pieces (both pages) | `Views/Shared/_WindowsAgentInstallHint.cshtml`, `_LinuxProbeInstallHint.cshtml`, `_DownloadBundleScript.cshtml` (`downloadBundle`: fetch + blob, errors as a toast) |
| Exe drop-point | `HSMServer/wwwroot/agent/hsm-agent.exe` + `version.txt` (gitignored; staged by `server-build.yml` — see *Packaging*) |
| Key selection / URL resolution (pure, testable) | `Model/Agent/AgentKeySelector.cs`, `Model/Agent/AgentConnectionResolver.cs` |
| Tests | `tests/HSMServer.Core.Tests/DownloadsPageTests.cs` (Downloads page: product order/visibility, staged state, address) + `tests/Autotests/downloads/downloads_menu.spec.ts` (e2e) + `tests/HSMServer.Core.Tests/AgentInstallerBundleTests.cs` (13: incl. topCpu on/off, static-script drift, data-dir ACL before config copy, README contents, the update naming the command and the install script) + `AgentDownloadLogicTests.cs` (13: key selection + URL resolution) |

`AgentConfig.EnableTopCpuProcesses` (admin toggle, Configuration → Agent) makes `BuildConfigJson` add a
`topCpu` block (`enabled:true, periodMs:60000, minPercent:1.0, count:10`) to the generated `config.json`,
so the downloaded agent also reports the top processes by CPU (issue #1175). Off by default; the client
agent has no UI and just runs the baked config. The Linux probe bundle honours the same switch with the
same block (`AgentInstallerBundle.TopCpuBlock`, #1479; see `../linux-probe-download/feature.md`).

## Downloads page (#1550)

The **Downloads** entry of the Configuration menu (admins only, last before the API link; moved there from
the top level because it is rarely used) opens `/Downloads`: a
filterable product list (every root product the admin sees in the tree, `TreeViewModel.GetUserProducts`,
sorted by name, the folder shown in brackets) and two cards, **Windows agent** and **Linux probe**. Each
card shows the staged version and the same install hint as the product page; its button stays disabled
until a product is chosen and then calls the unchanged `GET /api/Agent/installer` / `linux-installer`
with that product's id (`?productId=` on `/Downloads` preselects one; the product page's link passes it).
The page reads exactly what the endpoints read, with the same "not staged" rules, so a card that would get
a 503 shows the endpoint's message instead of a button:

| Card | Staged when | Version shown |
|---|---|---|
| Windows agent | `wwwroot/agent/hsm-agent.exe` exists | `wwwroot/agent/version.txt` (trimmed), else "unknown" |
| Linux probe | exactly one `hsm-linux-probe_*.deb` in `wwwroot/probe/` (`SelectStagedPackage`) | from the package name `hsm-linux-probe_<ver>_<arch>.deb` (`PackageVersion`) |

The page also shows the address both bundles bake in (`AgentConnectionResolver`, display only). When that
address is `http://` the Linux card shows the endpoint's https-only refusal text **instead of** its button
(`DownloadsViewModel.ProbeDownloadable`), since every click would be a 400. While a download is in flight its
button stays disabled (`data-busy`, set by the shared `downloadBundle`), so changing the selection cannot
start a second bundle build. The bundles themselves
are not generated by the page; key/certificate errors still arrive as the endpoints' toasts.

## Connection URL resolution

`AgentConnectionResolver.Resolve(externalUrl, sensorPort, fallbackScheme, fallbackHost)`: if the admin
set `AgentConfig.ExternalConnectionUrl`, parse it into `address` (scheme://host only) + `port`. A
**path base is NOT supported** — the native collector's endpoint builder (`hsm_http_endpoints.hpp` /
`HostOnly`) strips everything after the first `/`, so a reverse-proxy prefix could never reach the wire;
the resolver drops it rather than bake a misleading address. IPv6 literals stay bracketed
(`https://[::1]`, since `Uri.Host` brackets them). An **explicit** port is kept even when it equals the
scheme default (`:443` survives —
detected from the raw authority, not `Uri.IsDefaultPort`); only an absent port falls back to the
configured `Kestrel.SensorPort`. Behind Docker/NAT the server cannot infer its external address, so this
setting exists; when blank it falls back to the request host + the Sensor port. `AgentConfig.AllowUntrustedCertificate`
is baked into the bundle's `server.allowUntrustedCertificate` (for self-hosted / self-signed servers);
the README's "Updating" says that `--update` verifies the certificate and takes the setting only with
`--allow-untrusted` (the agent's `aicontext/features/agent/feature.md`, "Update").
The result is written into the bundle's `config.json`, which the agent maps onto `CollectorOptions`.

## Behavior notes

- If the binary is absent the endpoint returns **503** with a clear message — config/script generation +
  key/URL selection are unit-tested independently of the binary. See *Packaging* below for how the
  binary gets there.
- The generated `config.json` matches the agent's config schema; only `server.address` + `server.accessKey`
  are required, the rest defaults (`identity.computerName: "auto"`, all sensor groups on).

## Packaging: the agent is a released artifact the server references (#1266, #1298)

The agent ships through its **own release channel**, mirroring the collector's `collector-v*` model:
pushing an `agent-v<version>` tag runs `agent-release.yml`, which fails unless the tag equals
`project(HsmAgent VERSION …)`, builds `src/agent` (WERROR), runs ctest + the SCM service smoke, and
publishes a GitHub Release (`--latest=false`) with `hsm-agent.exe` + `hsm-agent.exe.sha256`.

The server names the agent it ships in one tracked line — `src/server/HSMServer/agent-release.txt`.
`hsm-agent.exe` and `version.txt` in `wwwroot/agent/` stay **gitignored staged artifacts**; every
shippable-server path downloads the pinned release, verifies the SHA-256, and stages the pair before
`dotnet publish`:

| Path | How it stages the pair |
|---|---|
| Windows zip artifact / GitHub release (`build`, windows-latest) | `gh release download agent-v<pin>` + sha check, before `dotnet publish` |
| Docker image (`publish-docker-image`, ubuntu-latest) | Same step in its own checkout (a native Windows service cannot be built there) |
| Local image (`scripts/local-docker-build.ps1`) | Same download by default; `-IncludeAgent` builds from source instead (dev override, needs vcpkg) |

**Nothing in the server pipeline compiles C++ anymore** — the server lane needs no vcpkg, and both CI
legs are byte-identical by construction (same release asset, checksum-verified). This is also the
signing seam (#1167): sign the exe in the release lane, and every consumer ships the signed bytes
untouched (byte-identical invariant).

Both legs are guarded, because a missing binary is otherwise invisible until a user clicks Download:
the Windows job fails if the publish output lacks either file, and the image job fails if
`/app/wwwroot/agent/` inside the built image lacks them (#1266 — before those guards, every container
release shipped a UI button that could only answer 503, which is what QA hit on 3.40).

**`version.txt` is derived from the pin, never hand-maintained.** `GET /api/agent/version` reads it,
and `hsm-agent.exe --update` decides on that version (#2026: it installs when the text is newer than
the agent and says "already up to date" when it is not), so a value that does not match the staged
binary next to it must never be staged. The release lane's tag==CMake guardrail makes pin == exe
version. With nothing staged, the manifest falls back to `0.0.0`.

**Shipping a newer agent:** bump `project(HsmAgent VERSION …)` in the change PR (rule in
`src/agent/CLAUDE.md`), push the matching `agent-v*` tag after merge, then bump `agent-release.txt`
in a one-line PR. Server releases in between keep shipping the previous pin.

## Out of scope (follow-up)

- A dedicated, separately-revocable per-download "agent key" (currently reuses the product DefaultKey).
- A fully-live download→install→data **CI** lane: the agent installs on Windows while the server runs as
  a Linux container, so co-locating them in one runner is fragile. The server-half (key/URL/bundle) is
  unit-tested; the agent service lifecycle (`--install`/`sc query`/`--console`/`--uninstall`) is
  CI-smoked on the windows runner; the final cross-OS "data appears after a real download+install" run
  is a documented **manual** smoke (mirrors the #1166 collector recipe).
