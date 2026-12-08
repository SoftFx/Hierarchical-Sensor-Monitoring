# Feature: Per-product Linux probe download (server side)

> Owner: server | Last reviewed: 2026-10-14 | Canonical: yes
> Scope: the admin-only endpoint + UI that give an operator a ready-to-run, per-product HSM Linux probe
> bundle (#1424, epic #1413, initiative `docs/initiatives/linux-docker-probe.md` §4.6). The Linux sibling of
> `../agent-download/feature.md` (Windows agent); the probe itself lives in `src/probe-linux/`.

---

## Description

An admin opens **Configuration → Downloads** (#1550), picks a product and clicks **Download Linux probe**,
or opens a product's edit page ("HSM Agent" section) and clicks **Download Linux probe** next to
**Download agent**. The server streams `hsm-linux-probe-<product>.tar.gz`. On the host:

```
tar xzf hsm-linux-probe-<product>.tar.gz && sudo ./hsm-linux-probe-<product>/install.sh
```

installs the package, places config + key (+ CA), enables the systemd unit and prints its status: the probe
is connected with no manual configuration. It is deliberately **not** a `curl … | sudo bash` one-liner: the
endpoint needs an admin session, and a token in a URL would leak a bearer credential into shell history,
proxy logs and process args (§4.3).

## Bundle contents

Every entry sits in one top-level folder `hsm-linux-probe-<product>/`, so extracting never scatters files
(a key included) into the current directory or mixes two products' bundles. `<product>` is
`LinuxProbeInstallerBundle.ShellSafeName`: product names allow `; & * ( ) #`, and the folder is typed into a
root shell, so anything outside `[A-Za-z0-9._-]` becomes `_` (runs collapsed, leading `.`/`-`/`_` dropped,
empty → `product`). The download file name uses the same form. Two products whose names reduce to the
same form (`Prod (EU)` / `Prod EU`) get the same folder name; extract each bundle in its own directory.

| Entry | Mode | Content |
|---|---|---|
| `hsm-linux-probe_<ver>_<arch>.deb` | 0644 | **Byte-identical** to the staged `probe-v*` release asset, under its release file name |
| `config.json` | 0644 | Probe schema: `hsm.address` + `hsm.port` from `AgentConnectionResolver`, `hsm.accessKeyFile` = `/run/credentials/hsm-linux-probe.service/access-key` (the unit's `LoadCredential=` path), and the layout spelled out: **`computerName: ""`, `module: ".probe"`** — no computer node, module node `.probe` (#1493, #1496; one product = one host). Written explicitly, not left to the probe's defaults, which were `LinuxProbe` before 0.6.0 and empty in 0.6.0 (#1495). **No key.** With Configuration → Agent → *Report top processes by CPU* (`AgentConfig.EnableTopCpuProcesses`) also the agent's top-level `topCpu` block, the same object the agent bundle writes (`AgentInstallerBundle.TopCpuBlock`: `enabled:true, periodMs:60000, minPercent:1.0, count:10`; #1479) |
| `access-key` | 0600 | The product key from `AgentKeySelector` (same selection as Windows), newline-terminated |
| `server-ca.pem` | 0644 | Optional, the server's leaf certificate (public part only); see *TLS* |
| `hsm-linux-probe_<ver>_<arch>.deb.sig` | 0644 | Optional (#2117): the package's release signature, **byte-identical** to the staged `.sig`; there only when the server stages one |
| `hsm-release-1.pub.pem` | 0644 | Optional (#2117): the release key of the repository, beside the `.sig` — what `install.sh` checks the signature against |
| `install.sh`, `uninstall.sh` | 0755 | LF line endings; shellcheck-clean |

All entries are ustar entries owned by uid/gid 0; the archive is built in memory with
`System.Formats.Tar` + `GZipStream` at `CompressionLevel.Fastest` (the `.deb`, the bulk of it, is already
compressed).

## Invariants

- **Admin-only.** `[AuthorizeIsAdmin]` on `GET /api/agent/linux-installer`; the button renders only for admins, and
  the Downloads menu entry and page are admin-only (see `../agent-download/feature.md` → *Downloads page*).
- **The package is installed only with a valid release signature (#2117, ADR-0028).** Whoever takes over
  the server must not run their own code on a host through a bundle. Every `probe-v*` release carries
  `<deb>.sig` (RSA PKCS#1 v1.5 over SHA-256 of the package, made with a key no HSM server holds). The
  server hands it on and decides nothing (`ReleaseSignature`, see `../agent-download/feature.md` →
  *Invariants*); the bundle carries the `.sig` with the release key, and `install.sh` checks the
  signature with `openssl dgst -sha256 -verify hsm-release-1.pub.pem -signature <deb>.sig <deb>` before
  anything on the host is changed — before the first directory is made, before `apt-get` runs. Without
  a valid one — none in the bundle, a changed package, another key — it exits with 1 and says which; a
  host without `openssl` is refused the same way, with what to install. `HSM_PROBE_ALLOW_UNSIGNED=1`
  skips the check for a package built from source, and the script says so. The script and the key come
  from the server like the rest of the archive: against a server taken over stands the operator's own
  check with the repository's `keys/verify-release.sh`, which the install hint and the RUNBOOK name.
  Pinned by `ReleaseSignatureBundleCheckTests.LinuxArchive_InstallsOnlyWhatTheKeyOfTheArchiveSigned`
  (the shipped check, cut out of the archive and run by Git for Windows' bash and openssl on a signature
  .NET made with the test key) and `LinuxProbeInstallerBundleTests.TarGz_CarriesSignatureAndKey_OnlyWhenGiven`
  / `InstallScript_ChecksTheSignatureBeforeAnythingIsChanged`.
- **The key is never in `config.json`**, never an argument, never echoed. install.sh moves it with
  `install -m 0400 -o root -g root` to `/etc/hsm-linux-probe/access-key` (the unit's `LoadCredential=` source)
  and then `shred -u`s the extracted copy.
- **The .deb is served byte-identical** to the release (package signatures/checksums stay valid).
- **No allow-untrusted switch.** The probe always verifies peer + hostname; trust for a self-signed server
  comes from `server-ca.pem` in the system store.
- **HTTPS only.** The probe's config parser rejects `http://`, so an `http://` resolved address is answered
  with 400 and a pointer to Configuration → Agent → *Agent connection URL*, instead of a bundle that never
  connects. The Downloads page shows that text in place of the Linux button.
- **Not staged ⇒ 503** with a clear message (no web root, no `wwwroot/probe/`, no `.deb`, or more than one).
  The Downloads page applies the same rule and shows that message instead of the button, with the version
  read from the staged package name (`LinuxProbeInstallerBundle.PackageVersion`).
  This is checked first, so a server built without a staged package (empty pin, or staging skipped) reports
  the missing package rather than its default certificate.
- **Never cacheable.** The response carries a bearer credential: `Installer` and `LinuxInstaller` are
  `[ResponseCache(NoStore = true, Location = None)]`, the `ProductController` convention. The agent's
  update endpoints (`GET /api/agent/version`, `GET /api/agent/exe`) stay cacheable.

## TLS: when `server-ca.pem` ships

`LinuxProbeServerCa.Decide(serverTerminatesTls, isBundledDefault, hasCertificate)` — pure, tested:

The input is **whose TLS the probe will verify**, not merely whether the download hop was encrypted
(`LinuxProbeServerCa.ServerTerminatesClientTls`): a Kestrel handshake counts as this server's TLS *unless*
the request arrived through a configured trusted proxy. In the reference deployment (`docker-compose.yml`,
#1427) Caddy terminates the client's TLS with a public certificate and re-encrypts to Kestrel, which still
serves the bundled default — so the Kestrel handshake there is the proxy hop, not the probe's. The proxy hop
is recognised the one way the server tells a trusted proxy: `ConnectionPeerMiddleware.CameThroughTrustedProxy`,
true when the connection's own peer address is one of `Kestrel.TrustedProxies` (recorded before
`UseForwardedHeaders` replaces it). Request headers do not enter the decision. The web Downloads page
(`AgentController.LinuxInstaller`) and the agent-installer API and MCP tool
(`InstallerRequestContext.CameThroughTrustedProxy`) use it alike.

- **Include** when Kestrel itself terminated the client's TLS with an admin-configured certificate. Content: the public part
  (`ExportCertificatePem`) of the **same `X509Certificate2` instance Kestrel installed at startup**
  (`ServerCertificateConfig.Certificate`), with `IsBundledDefault` recorded when that instance was loaded.
  A certificate saved in settings but not yet applied by a restart is therefore ignored, and the `.pfx` is
  not re-read per download.
  Only the leaf: an issuing CA that a `.pfx` may also carry would become a system-wide trust anchor for every
  host the probe machine talks to, while the leaf vouches only for this server. A CA-issued leaf alone
  verifies because libcurl sets OpenSSL's partial-chain flag by default, and the collector keeps libcurl's
  TLS defaults. This was checked on Debian 13 (curl 8.14.1 / OpenSSL 3.5): a leaf issued by a private CA
  answered 200 both as `--cacert` and from the system store after `update-ca-certificates`.
- **Refuse (400)** when Kestrel serves the bundled `default.server.pfx`. That file ships in the repository
  with its private key, so installing it as a trust anchor would let anyone impersonate any name in its SAN
  to every TLS client on the host. The message names both ways out: configure a server certificate and
  restart, or front HSM with the bundled Caddy and set `Kestrel__TrustedProxies`. Windows solves the same
  case with the process-scoped `allowUntrustedCertificate`, which the probe deliberately does not have.
- **Omit** behind a TLS-terminating proxy (the bundled Caddy, #1411/#1427, or any plaintext hop): the
  certificate the probe verifies is the proxy's, which is publicly trusted (Let's Encrypt) — nothing of
  HSM's needs shipping, and the bundle is produced normally. This is the reference compose deployment.
- **Omit, reported** when the certificate cannot be loaded: the download still succeeds, and the server logs
  a warning that the probe will only connect if that certificate is already trusted on its host. In practice
  Kestrel would not have started with an unloadable certificate.

| Deployment | Decision |
|---|---|
| **Reference compose stack** (Caddy + `Kestrel__TrustedProxies`, HSM on the bundled default) | Omit — bundle works out of the box against Caddy's public certificate |
| Direct HSM (`docker-compose.direct.yml`, bare metal) with an admin-configured certificate | Include — that leaf ships |
| Direct HSM on the bundled default certificate | 400, naming both ways out (configure a certificate, or front HSM with the bundled Caddy and set `Kestrel__TrustedProxies`) |

**Known limit: the decision is read from the admin's download hop, not from the probe's route.** Both ports
sit behind the same listener and the same proxy in every shipped topology, so they agree there. A hand-built
split (proxy in front of the site port only, sensor port exposed directly with a self-signed certificate)
would omit a CA the probe does need; that operator installs the certificate on the probe host by hand. An
explicit admin setting, or probing the resolved address, is the fix if such a topology ever ships.

## install.sh / uninstall.sh

install.sh (`set -euo pipefail`, refuses non-root, one `hsm-linux-probe_*.deb` expected next to it):

0. Checks the package's release signature (#2117) before anything is changed on the host — see the
   invariant above. The first line that touches the host is step 1.
1. Places `config.json` in `/etc/hsm-linux-probe/` as is, **only if none exists** (or with
   `--force-config`). No host name is written into it (#1493 removed the former `"auto"` → host-name
   substitution: the tree has no computer node any more). Places the key if the bundle still has it; a
   re-run after the key was consumed keeps the installed one.
   An `EXIT` trap, armed just before the key is copied, shreds the extracted copy on every exit path, a
   failing copy included.
2. `apt-get update` (a failure only warns: an unreachable mirror is not fatal by itself), then `apt-get install -y ./hsm-linux-probe_*.deb ca-certificates` with
   `--force-confold`, so the config written in step 1 is kept (from probe 0.3.1 the package ships no
   conffile at all — postinst only seeds a missing config — and the flag stays as belt and braces).
   Config and key go in **before** the package so the unit's first start already finds them.
   `ca-certificates` is installed always: the probe verifies the server against the system trust store in
   every case, including behind a public-CA proxy where no `server-ca.pem` ships, and minimal hosts lack it.
3. With `server-ca.pem`: copies it to `/usr/local/share/ca-certificates/hsm-server.crt`, runs
   `update-ca-certificates`, and prints the certificate's expiry date.
   **Top CPU processes (#1479), every bundle:** the drop-in
   `/etc/systemd/system/hsm-linux-probe.service.d/top-cpu.conf` (`[Service] ProtectProc=default`)
   **follows the config actually installed on the host** after step 1 — the bundle's, or the existing
   one that was kept — not the bundle's switch. The unit's `ProtectProc=invisible` hides every process
   but the probe's own from `/proc`, and the top-CPU sensors read `/proc/<pid>/stat` of every process.
   The check is POSIX `tr`/`grep` over the config with its newlines removed (the `topCpu` block holds no
   nested object; whitespace, key order and CRLF do not matter); no `python`/`jq`, no probe CLI. Only a
   **top-level** block counts, the only one the probe reads (#1507). The pattern
   (`LinuxProbeInstallerBundle.TopCpuEnabledPattern`) matches balanced nested objects up to three levels
   deep before the key and treats a JSON string as one token, escaped quotes included. A `{` or `}` inside
   a string value (an exclude pattern, say) therefore cannot unbalance the match, and `"topCpu"` spelled
   inside a string is not a key (#1515). A config nested deeper than three levels before the key reads
   as "off", the safe side.

   | Installed config | Bundle switch | Result |
   |---|---|---|
   | `topCpu.enabled: true` (fresh install from an enabling bundle, or a kept config that enables it) | on or off | drop-in written; prints `Top CPU processes: on in …` — **the host config wins** over a bundle with the switch off |
   | no enabled `topCpu` block, or unreadable / unrecognised (the safe side) | on | no drop-in; a WARNING: the existing config was kept and does not enable it, top CPU stays off until `install.sh --force-config` (or a hand edit of the `topCpu` block plus the drop-in, RUNBOOK "Top CPU processes") |
   | no enabled `topCpu` block | off | no drop-in; an existing one is removed (and said so), restoring `ProtectProc=invisible` |

   As for the agent, an existing config kept without `--force-config` does not gain `topCpu`.

   **Top disk I/O processes (#1547; opt-in, unadvertised), every bundle**, after `systemctl daemon-reload` (so the package's
   units are known): when the config installed on the host enables the **top-level** `topDiskIo`
   block, `systemctl enable` + `restart` **`hsm-linux-probe-io.service`** (`TopDiskIoUnit`) — the root
   helper the package ships disabled, which alone holds `CAP_DAC_READ_SEARCH` + `CAP_SYS_PTRACE`, reads
   `/proc/<pid>/{stat,io}` and writes `/run/hsm-linux-probe-io/snapshot` for the unprivileged probe;
   the step is one comment line and prints nothing on a host that never enabled the helper, except a
   WARNING when the block is on and the unit is missing (a package older than 0.9.0; the install goes
   on). Otherwise, when the helper was enabled or running, it runs `systemctl disable --now` and prints
   one neutral line (`Stopped and disabled hsm-linux-probe-io.service (not enabled in …/config.json).`),
   so an operator who enabled it by hand sees that the re-run turned it off; it then deletes
   `/run/hsm-linux-probe-io` either way. The probe never gets a drop-in or a
   capability for this. The check is the top-CPU one for the key `"topDiskIo"`
   (`LinuxProbeInstallerBundle.TopDiskIoEnabledPattern`, sharing the top-level prefix and the
   enabled-block suffix with `TopCpuEnabledPattern`): top level only, strings as tokens, nested deeper
   than three levels = off. There is **no server switch**: the bundle's `config.json` never carries
   `topDiskIo`, so there is no bundle-switch WARNING — the operator enables the block in the host
   config and re-runs `install.sh` without `--force-config` (RUNBOOK "Advanced").
4. `systemctl enable --now hsm-linux-probe`, then `restart` (a reinstall picks up the new key/config/CA).
5. Waits 3 s, prints `systemctl status --no-pager`, exits non-zero if the unit is not active. On success it
   reminds the operator that the downloaded `.tar.gz` still contains the key and should be deleted: the script
   cannot know where the archive is, and the archive keeps the browser's/scp's default permissions.

**Certificate renewal.** Because only the leaf is trusted, renewing the server certificate (a new leaf) stops
every installed probe from verifying the server. The procedure is: after the renewal, download the bundle again
and re-run `install.sh` on each host. That replaces `hsm-server.crt` and keeps the config and key. A
probe-scoped CA file (`ca_file` → `CURLOPT_CAINFO`, initiative §4.1) would allow trusting a private issuing CA
without making it system-wide; it is not on this PR's path.

uninstall.sh: disables and stops the unit, `apt-get purge`s the package, shreds the installed key (as
install.sh shreds the extracted one), removes the config (incl.
`.dpkg-dist`/`.dpkg-old`) and CA file, refreshes the trust store (plain `update-ca-certificates`, not
`--fresh`, so hand-made links in `/etc/ssl/certs` survive), removes the `top-cpu.conf` drop-in (the
package's `postrm` does too from probe 0.7.0), and disables the top disk I/O helper
`hsm-linux-probe-io.service` before the purge (the package's `prerm` does too, 0.9.0). It never
contacts the HSM server — the sensor history stays.

## Tree root: no computer node, module node `.probe` (#1493, #1496)

Owner decisions 2026-09-29: one product = one host, so the probe has no computer node; its module node
stays and is `.probe`. The product root holds `.computer/…` and `.probe/` (with `.module/…` and
`Docker/…`). The probe's `hsm.computerName` defaults to empty and `hsm.module` to `.probe`; the bundle's
`config.json` writes both keys with those values (`"computerName": ""`, `"module": ".probe"`), so the
layout does not depend on the probe's defaults: a `probe-release.txt` pinned to an older probe (whose
`module` defaulted to `LinuxProbe` before 0.6.0, and to empty in 0.6.0) still gets this layout (#1495). The
former `computerName: "auto"` and its install-time host-name substitution are removed. A host installed
from an older bundle keeps its `computerName`/`module` until its config is replaced or edited;
re-installing with `install.sh --force-config` writes the new config and so moves that host's tree to the
default layout, `.computer/…` and `.probe/…` (the old nodes, alerts and TTL state stay behind). Setting
other values is accepted but not recommended.

**One product per host.** With no host node, a second host installed from the same product's bundle writes
into the same `.computer/…` and `.probe/…` sensors: values interleave and `Service alive`
stays green while either host is up. Nothing on the server can tell the two apart, so the rule is stated
where the bundle is taken and used — the Edit Product download help text and an `install.sh` note. The Windows
agent bundle is unchanged (`<MACHINE>/HSM Agent/.module`).

## Staging: `probe-release.txt`

Same model as `agent-release.txt` (see `../agent-download/feature.md` → *Packaging*):

| Pin state | Staging | Guards | Endpoint |
|---|---|---|---|
| Empty or missing (no `probe-v*` release yet) | skipped, build green | inactive | 503 |
| `X.Y.Z` | `gh release download probe-vX.Y.Z` → exactly one `.deb`, named `hsm-linux-probe_X.Y.Z_<arch>.deb` (#1418) → SHA-256 check against its `.deb.sha256` → the release signature checked with `keys/verify-release.sh` against the repository's key (#2117) → the `.deb` and its `.sig` staged in `wwwroot/probe/` | Windows publish output and Docker image must hold exactly one non-empty `hsm-linux-probe_*.deb`, with a non-empty `.sig` | serves the bundle |

**Single architecture, deliberately.** Staging, both guards and the endpoint expect exactly one `.deb`, and
every host gets that package. When #1418 publishes more than one architecture, this becomes an `?arch=`
parameter and a per-arch staging pick; until then a second asset fails the build loudly instead of shipping
the wrong package.

The staged `.deb` is **not** served as a static file: `UseStaticFiles()` runs with the default content-type
provider, which does not map `.deb` (unlike `/agent/hsm-agent.exe`), so `/probe/<name>.deb` answers 404. The
drop-point's `README.md` is served, which is harmless. Everything per-product comes only from the admin endpoint.

Paths: `scripts/stage-linux-probe.sh` (both `server-build.yml` legs) and `scripts/local-docker-build.ps1`.
The staged `.deb` and its `.sig` are gitignored (`wwwroot/probe/.gitignore`). The release is published by
`.github/workflows/probe-release.yml` (#1418: tag == `src/probe-linux/Cargo.toml` workspace version,
plain `X.Y.Z` sorting above every earlier `probe-v*`, built and install-smoked in `debian:13`, asset
+ `sha256sum`-format `.sha256` + its `.sig` since #2117, `--latest=false`; see
`../../integrations/linux-probe/feature.md` →
*Release channel*). Shipping a newer probe = merge the version bump, push the `probe-v*` tag, then
bump `probe-release.txt` in a one-line PR. The first release, `probe-v0.8.1`, was published on
2026-10-06 (owner decision: the download must work; the hold is lifted for the probe channel only),
the pin named `probe-v0.13.0` from server 3.43.0 (#1733; the collector session by default, ADR-0019),
and names `probe-v0.14.0` since #2117 — the first release whose `install.sh` checks a signature.

## Key components

| Component | Location |
|---|---|
| Endpoint `GET /api/agent/linux-installer?productId=…` | `HSMServer/Controllers/AgentController.cs` (`LinuxInstaller`) |
| Bundle builder (config, scripts, tar.gz, staged-package pick, address check; pure) | `HSMServer/Model/Agent/LinuxProbeInstallerBundle.cs` |
| Release signature (#2117): the staged `.sig`, `Verify`, the embedded key | `HSMServer/Model/Agent/ReleaseSignature.cs` |
| CA decision + public leaf export | `HSMServer/Model/Agent/LinuxProbeServerCa.cs` |
| Whether the certificate Kestrel loaded is the bundled default | `ServerConfiguration/Sections/ServerCertificateConfig.cs` (`IsBundledDefault`) |
| Button | `Views/Product/EditProduct.cshtml` — "HSM Agent" section (admin-only) |
| Downloads page card (#1550) | `Views/Downloads/Index.cshtml`; page logic in `Model/Agent/DownloadsViewModel.cs` (`DownloadsPageBuilder`) — see `../agent-download/feature.md` → *Downloads page* |
| Drop-point | `HSMServer/wwwroot/probe/` (README + gitignore) |
| Tests | `tests/HSMServer.Core.Tests/LinuxProbeInstallerBundleTests.cs` (layout + top-level folder, byte-identical .deb, key only in `access-key`, config schema, `topCpu` off/on and equal to the agent bundle's, the `top-cpu.conf` step deciding from the installed config (warning only from an enabling bundle) and removed by uninstall, the top disk I/O step (top-level-only `topDiskIo` pattern, never matched by a generated config; `hsm-linux-probe-io.service` enabled and restarted only from an enabling host config after `daemon-reload`, stopped, disabled and its snapshot deleted otherwise and by uninstall, no output but a WARNING for a package without the unit, no drop-in and no capability for the probe), tar modes/ownership, script content incl. the key-cleanup trap) + `LinuxProbeDownloadLogicTests.cs` (staged-package pick, HTTPS check, CA decision matrix, leaf-only public export, bundled-default refusal, admin guard, 503 paths, full bundle via the controller with and without Kestrel TLS, behind the trusted proxy and from a direct client with an `X-Original-For` header) + `Controllers/AgentInstallerApiControllerTests.cs` (the same two cases through the agent-installer API) |

`install.sh`/`uninstall.sh` were also checked with shellcheck and smoke-run in a systemd `debian:13`
container against a throwaway dummy `.deb` (fresh install from an empty apt index, non-root refusal, key
shredded after a failed install, re-run idempotency, `--force-config`, uninstall twice) when #1424 landed; that run is manual, not a CI lane.

## Contract with the probe package (#1415 / #1418)

Nothing in the build ties the two sides together: a rename on the probe side would still produce a bundle
that installs cleanly and never sends a value. These must move in lockstep with the probe; they were
re-verified against probe 0.8.1 before the first non-empty `probe-release.txt` (2026-10-06):

| Symbol | Here | Probe side |
|---|---|---|
| Package name `hsm-linux-probe`, asset `hsm-linux-probe_<ver>_<arch>.deb` + `.deb.sha256` | install/uninstall scripts, staging, guards | `packaging/build-deb.sh`, `probe-release.yml` (#1418) |
| Unit `hsm-linux-probe.service` | `install.sh` / `uninstall.sh` | `packaging/hsm-linux-probe.service` |
| `LoadCredential=access-key:/etc/hsm-linux-probe/access-key` → `/run/credentials/hsm-linux-probe.service/access-key` | `AccessKeyCredentialPath`, `install.sh` | the unit |
| Config `/etc/hsm-linux-probe/config.json`, keys `hsm.address/port/accessKeyFile/computerName/module` (`computerName` `""`, `module` `.probe`, #1493, #1496, #1495) | `BuildConfigJson` | `config.rs` (the same values are its defaults; `probe.rs` `collector_options` leaves an empty segment out) |
| https-only address | `ValidateServerAddress` | `config.rs` validation |
| Top-level `topCpu { enabled, periodMs, minPercent, count }` (#1479) | `BuildConfigJson` (`AgentInstallerBundle.TopCpuBlock`) | `config.rs` `TopCpuConfig` |
| Drop-in `hsm-linux-probe.service.d/top-cpu.conf` lifting `ProtectProc=invisible` | `install.sh` (decides from `"topCpu": { … "enabled": true }` in the installed config) / `uninstall.sh` (`TopCpuDropIn`) | the unit's `ProtectProc=invisible`, `deb/postrm`; the key names in `config.rs` `TopCpuConfig` |
| Unit `hsm-linux-probe-io.service` (the root helper of top disk I/O, shipped disabled) for the top-level `topDiskIo { enabled, periodMs, minBytesPerSec, count }` block (#1547) | `install.sh` (enables/restarts it from `"topDiskIo": { … "enabled": true }` in the installed config, disables it otherwise; the bundle never writes the block) / `uninstall.sh` (`TopDiskIoUnit`) | `packaging/hsm-linux-probe-io.service`, `build-deb.sh`, `deb/prerm` + `postinst`; `config.rs` `TopDiskIoConfig` and the helper's `top_disk_io()` (same keys) |

**Verified on a real host since.** The `debian:13` smoke test of #1424 ran against a dummy `.deb` in a Docker
Desktop container, where systemd applied no per-unit mount namespacing, so `LoadCredential=` never
materialized. The trial packages were then installed on a real Debian 13 host through the server-generated
bundle, exactly as an operator would, and the probe connected through the `LoadCredential=` hand-off to the
`hsm-probe` user (initiative §9).

## Out of scope (follow-up)

- A dedicated, separately-revocable per-download key (shared follow-up with the Windows agent).
