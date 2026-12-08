# Feature: HSM Agent (Windows service)

> Owner: agent | Last reviewed: 2026-12-04 | Canonical: yes
> Scope: The standalone **HSM Agent** product (`src/agent/`) — an always-on Windows service that hosts the native collector and streams this computer's metrics to an HSM server with zero client-side configuration. This feature owns the service host, config, and logging; it owns NO wire behavior (that all lives in `collector/` + `integrations/native-collector`).

---

## Description

The HSM Agent is a separate, CLR-free product **built on top of** the native collector
(`hsm_collector_cpp`, epic #1093). It is a probe: install it on a machine, it runs as an auto-start
Windows service (`HSMAgent`), snapshots the host (CPU/RAM/disks/network + the collector's own
self-sensors), and streams to an HSM server. Tracked by epic #1167.

The agent only *hosts* an already-proven pipeline: live HTTP transport (#1165, `UseHttpTransport`) and
Windows PDH/Win32 live readers (#1164, `InstallWindowsMetricSources`). `examples/windows-monitor` is
the console-shaped predecessor; `AgentRuntime` is its productionized, service-managed form.

**Pure-native, runs anywhere.** The agent and its installation are 100% C++ — no .NET runtime on the
target machine, no C#/MSI installer. Install is the exe's own `--install` (SCM registration). The
first version monitors the **standard host sensors only**; there is intentionally **no plugin system**
(extra sources are added later, separately, not via a config-declared plugin layer).

**Killer UX — zero client configuration.** An admin downloads a per-product config bundle from the HSM
web UI; the bundle carries the server address + access key in a `config.json`, and the client runs the
(byte-identical, pre-built) C++ exe which self-installs. The only server-side part is serving a
zip — never a .NET installer. (Server-side download = W6/W7, follow-up.)

**Foundation status (this feature's current extent):** W1–W3 + the logging half of W4 — a runnable,
self-installing, auto-start service that streams the standard host catalog, plus the W8 build/packaging
lane (CI artifact + install scripts + docs). Out of scope here (own follow-up PRs): the server-side
per-product config download + zip bundle (W6/W7), and full E2E CI (W9 — wiring the artifact into the
server image + the install→data→stop run). A plugin system is **not** planned for v1.

---

## Invariants

- **Signed-exe invariant.** The single `hsm-agent.exe` is byte-identical across every download; all
  per-install/per-product data (server address, key, identity, sensor groups) lives in a separate
  `config.json`. The PE is never patched — preserving Authenticode (no SmartScreen/AV breakage). The
  agent enforces this structurally by reading config from a file, never from embedded bytes.
- **Self-contained exe.** The Windows build is statically linked (`x64-windows-static` triplet +
  static CRT, forced in `src/agent/CMakeLists.txt`): the bundle ships one `hsm-agent.exe` with no
  libcurl/zlib DLLs or VC++ redistributable, so it runs on a clean machine. curl uses Schannel (no
  OpenSSL). This is what keeps the single-exe bundle (above) actually runnable after download.
- **No wire distortion.** The agent adds no payload behavior; it calls the collector's public API
  (`AddAllComputerSensors`/`AddAllModuleSensors`/`UseHttpTransport`/`InstallWindowsMetricSources`).
  All wire/parity contracts remain the collector's.
- **Single instance.** A named mutex (`Global\HSMAgent`) prevents a console run and the service from
  double-sending. (Best-effort: a non-elevated user who cannot create a Global object simply skips the
  guard rather than being blocked.)
- **Bounded, crash-resistant lifecycle.** The collector runs on a worker thread, never the SCM
  dispatcher thread. A server outage never bubbles an exception out of the worker (the collector's
  bounded retry queue + a `try/catch` around the runtime loop); the service stays up. A *fatal* error
  returns non-zero so the SCM failure-actions restart it.
- **Config validation refuses bad input loudly.** Blank/missing `server.address` or `server.accessKey`,
  or an out-of-range `port`, make the agent refuse to start, logging the reason to the Event Log + file
  log (not silently degrade).

## Service model

- SCM service `HSMAgent`, **Automatic (Delayed)** start, auto-restart on crash (restart after 60s,
  reset after a day). Installed via `--install` (needs elevation); removed via `--uninstall`.
- `main()` dispatches on argv: `(no args)` → SCM dispatcher (`StartServiceCtrlDispatcherW` →
  `ServiceMain` → `RegisterServiceCtrlHandlerExW`, status machine
  `START_PENDING → RUNNING → STOP_PENDING → STOPPED`); `--console` → foreground run with a Ctrl-C
  handler (debugging); `--install`/`--uninstall` → SCM management; `--check-update`/`--update` → the
  manual update (see "Update"); `--config <path>` → override.
- **Bare launch outside the SCM (#1559).** Started by hand with no mode (typically a double-click on the
  downloaded exe), `StartServiceCtrlDispatcherW` fails with `ERROR_FAILED_SERVICE_CONTROLLER_CONNECT`
  (1063). The agent prints one stderr line and exits **2** — unchanged for scripted callers. Before
  #1559 that was all, so the console window flashed and closed, which looked like a crash. Now, on an
  **interactive** launch it also shows a `MessageBoxW` (`MB_OK | MB_ICONINFORMATION | MB_SETFOREGROUND` (the last flag keeps the box in front of a Windows Terminal console window, which belongs to another process), title
  "HSM Agent") saying what the exe is, to install it by running `install-hsmagent-service.cmd` from
  the downloaded bundle as Administrator, `hsm-agent.exe --console --config <path>` for a foreground
  run, the log folder `%ProgramData%\HSM Agent\logs`, and to see the bundle's `README.txt`.
  "Interactive" means all of: a non-zero session (`ProcessIdToSessionId`; the SCM runs in session 0),
  a visible window station (`GetProcessWindowStation` + `GetUserObjectInformationW(UOI_FLAGS)` has
  `WSF_VISIBLE`), and stdin **and** stdout on a real console (`GetFileType == FILE_TYPE_CHAR` plus
  `GetConsoleMode`, so `> NUL` also counts as redirected). Scripts and CI redirect at least one of
  these and never block on the box. An explicit `--service` never shows it. `main` shows the box only
  after closing the single-instance mutex (`Global\HSMAgent`): the operator may leave it open while
  running the install script, and a service started meanwhile must not find the mutex taken (exit 3).
  The text comes from the pure `BuildInteractiveLaunchMessage` (`src/launch_hint.cpp`, unit-tested);
  the detection and the box are `ShowLaunchHintIfInteractive` in `src/service/windows_service.cpp`.
- On-disk layout: exe at `%ProgramFiles%\HSM Agent\` of the install script's shell (normally
  `C:\Program Files\HSM Agent\`; a 32-bit shell puts it under `Program Files (x86)`, W7). `--update`
  works on whatever folder the service's exe is in (#1812). Config at
  `%ProgramData%\HSM Agent\config.json`; logs at `%ProgramData%\HSM Agent\logs\hsm-agent.log` + the
  Windows Application Event Log (source `HSMAgent`, registered at install).

## Data directory access (issue #1279)

`config.json` holds the product access key in cleartext — a bearer credential (the `Key` header) that
is enough to post data as the product and to pull `GET /api/agent/exe`. `%ProgramData%` hands every new
subfolder an inheritable `BUILTIN\Users` read ACE, so before #1279 any local user could read the key.

- **Admin-only DACL, Administrators as owner.** `%ProgramData%\HSM Agent` carries a **protected**
  DACL (`SE_DACL_PROTECTED`, inheritance from `%ProgramData%` blocked) with exactly two ACEs:
  `NT AUTHORITY\SYSTEM` and `BUILTIN\Administrators`, full control, `(OI)(CI)` — `icacls` shows
  nothing else. No `Users`, `Authenticated Users`, `Everyone` or `CREATOR OWNER`. The same call
  makes `BUILTIN\Administrators` the **owner**: an owner keeps an implicit `WRITE_DAC` whatever the
  DACL says, and `Users` may create folders in `%ProgramData%`, so a dir pre-created by a non-admin
  could otherwise be re-opened by that user. Built from well-known SIDs (`CreateWellKnownSid`), never
  account names, so it works on localized Windows. Helper: `ApplyAgentDirectoryDacl`
  (`src/agent/src/dir_acl.cpp`, `SetNamedSecurityInfoW` with `OWNER_SECURITY_INFORMATION` +
  `PROTECTED_DACL_SECURITY_INFORMATION`). If the owner change is refused (e.g. an unelevated
  `--console` run: `ERROR_INVALID_OWNER`), the DACL is still applied and the owner failure is
  reported.
- **The directory is hardened, not the file.** Files get their rights by inheritance from the data dir.
  The directive-driven config rewrite (`WriteAgentConfig`: write `config.json.tmp` in the same dir,
  then `std::filesystem::rename` = `MoveFileExW(REPLACE_EXISTING)` over `config.json`) keeps the
  tightened rights: the temp file is created inside the hardened dir, so it inherits SYSTEM +
  Administrators, and a same-volume rename keeps the moved file's security descriptor. A per-file ACE
  would have been dropped by that rewrite; the inherited ones cannot be.
- **The temp file is always created fresh.** Before #1279 `Users` could add files to the data dir, so
  any local user could plant `config.json.tmp` and stay its owner. Hardening replaces only inherited
  ACEs, so such a file would keep its owner and explicit ACEs; opening it with `trunc` and renaming it
  would carry that descriptor onto `config.json` together with the key. `WriteAgentConfig` therefore
  deletes any existing `config.json.tmp` first, and **fails the rewrite** (logged, no restart) if it
  cannot, rather than write the key into a file it did not create.
- **`logs\` gets the same treatment.** The log never contains the key, but it does carry host,
  process and service names. `logs\` receives its own protected copy of the same DACL and owner, so it
  stays closed even if someone later loosens the data dir by hand.
- **Junctions and symlinks are refused.** If the data dir or `logs\` is a reparse point (a non-admin
  could pre-create either as a link to a directory of their choosing), `ApplyAgentDirectoryDacl`
  changes nothing and reports "refusing to change the security of … it is a reparse point", and
  `EnsureDirectories` does not create `logs\` through a linked data dir. The install script aborts
  before `icacls` when `%DATA_DIR%` is one. The fix is to remove the link and reinstall.
- **Self-heal on every start.** `EnsureDirectories()` creates both dirs and re-applies the owner + DACL
  on every service start (and on `--console` and `--install`). It is idempotent. The agent owns these
  ACLs: an operator-added ACE on either dir is removed at the next start. **Upgrade path:** an agent
  installed before #1279 (0.5.x, data dir and `config.json` inheriting `Users` read) is repaired on the
  first start of the new binary, whether it arrives by `hsm-agent.exe --update` (which restarts the
  service) or by the install script run again. `SetNamedSecurityInfoW` re-propagates the new
  inheritable ACEs to existing children, so `config.json` and the log files are tightened in place and
  their contents are untouched. Only inherited ACEs are replaced; the owner of existing child files is
  not reset. An explicit ACE someone put on `config.json` itself survives (out of scope).
- **Rotate the key after upgrading a pre-#1279 host.** The repair closes the hole from that start on,
  but on every host that ran a pre-#1279 agent the key was already readable by every local user,
  possibly for months. Operators should **rotate the product access key** (issue a new key,
  re-download the bundle, update `config.json` on each machine) once the fleet runs the fixed agent.
- **Failure is loud, never fatal (rule #6).** If the owner or DACL cannot be applied, each failure is
  logged at Error level to the file log and the Event Log (service) or to stderr + the file log
  (`--console`, `--install`). The service still starts, because it must still read its config. A
  non-elevated `--console` run cannot hand ownership to Administrators and, against an installed data
  dir, also hits `ACCESS_DENIED` on the DACL (and can no longer read the default config — by design).
  Run console mode elevated.
- **Install scripts.** `install-hsmagent-service.cmd` (the static copy in `src/agent/packaging/` and
  the server-generated copy in the download bundle, which must stay identical) first checks the
  **release signature** of the exe (#2117): `powershell.exe … verify-release.ps1 -File hsm-agent.exe
  -Signature hsm-agent.exe.sig -PublicKeyPem hsm-release-1.pub.pem`, and the exe is run for the first
  time only after that. Without a valid one it installs nothing and exits with 1, through a label to an
  `exit /b 1` of its own (inside a parenthesized batch block with lines after it, `exit /b` does not
  hand its code to the caller); `HSM_AGENT_ALLOW_UNSIGNED=1` skips the check, for an exe built from
  source. CMake copies the verifier and the key the build was given into `packaging/` next to the exe;
  the signature of a build from source is made by hand (`keys/README.md`). Then it
  runs
  `icacls "%DATA_DIR%" /setowner *S-1-5-32-544` and then
  `icacls "%DATA_DIR%" /inheritance:r /grant *S-1-5-18:(OI)(CI)F /grant *S-1-5-32-544:(OI)(CI)F`
  (icacls cannot combine `/setowner` with `/grant`) **before** copying `config.json` in. That removes
  the inherited `Users` read, so a fresh config is not readable by users. It is not airtight on its
  own: `/grant` adds to the DACL rather than replacing it, so an explicit ACE someone added to the dir
  by hand survives until `--install` (later in the same script) and every service start re-apply the
  exact DACL; and on a reinstall the existing `config.json` keeps any explicit ACE of its own.
- **Out of scope:** DPAPI/CNG encryption of the key at rest (the service must read it unattended, so
  machine-scoped encryption only moves the secret away from non-admins, which the ACL already does);
  per-download revocable agent keys; `%ProgramFiles%\HSM Agent` rights (admin-write / user-read by
  default, the binary is not a secret); resetting the owner of files already inside the data dir (the
  only one the agent writes into, `config.json.tmp`, is recreated instead); a dir **and** `config.json`
  both planted by a non-admin before the very first install (the script keeps an existing config).

## Config schema (`config.json`)

Parsed by a small dependency-free recursive-descent JSON reader (`src/config.cpp`) — the collector
exposes no general parser and the epic mandates minimal deps. Platform-agnostic so the parser is unit
tested on every CI lane. Only `server.address` + `server.accessKey` are required; everything else
defaults. Maps onto `CollectorOptions` + runtime group gates:

- `server.{address,port=443,accessKey,allowUntrustedCertificate}` → connection options (443 since #1590; server-generated bundles always carry the resolved port). A `port` of 44330/44333 is accepted but watched — see "Retired server port". `allowUntrustedCertificate` is the sensor data's; `--update` takes it only with `--allow-untrusted` (see "Update").
- `server.transport` (`"session"` default since agent 0.6.0, ADR-0019; `"http"` before; #1668, agent 0.5.51) → `UseHttpTransport()` or `UseSessionTransport()`. Any other value refuses to start: a typo must not select the other transport. On `session` the collector sends nothing over the HTTP routes and does not fall back to them. Server directives (#1198) ride on the response headers of data POSTs over HTTP; on the session the server pushes them (collector session step 5, with a native collector and a server that have it): the agent's `X-Agent-Version` travels with the upgrade, the directives reach the same `on_server_directive` handler (on the collector's session thread instead of its worker thread), the whole set comes when the session opens, a changed directive within 15 s, and the whole set again every 5 minutes. So a directive the agent could not apply is sent again about every 5 minutes on a session (about every 15 s over HTTP, where every answer repeats the directives). Against a server older than step 5, or with a collector library older than it, an agent on the session gets no directive: remote sensor-group switches do not arrive.
- `identity.computerName` (`"auto"`/blank → `GetComputerNameExW` physical DNS host name) → `computer_name`;
  `identity.module` → `module`.
- `sensors.{computer,system,disk,network,module,process}` — `computer` is the umbrella host bundle;
  `system`/`disk`/`network` are finer subsets used **only when `computer` is false**; `module` =
  collector self-sensors; `process` is opt-in.
- `periods.collectMs` → `package_collect_period_ms`. `productVersion` → module-sensor version.
- `topCpu.{enabled=false,periodMs=60000,minPercent=1.0,count=10}` — opt-in "top processes by CPU"
  (issue #1175). Validated only when enabled (period/count > 0, minPercent ≥ 0).
- There is no `update` section any more (#2026). A `config.json` written before may still carry one:
  the parser ignores keys it does not know, so the config loads unchanged, and the section
  disappears at the next rewrite of the file. An agent of 0.6.7 or earlier reads the section as
  its switch of the self-update: gone back to such a version after a rewrite (the install script
  of an older bundle; `--allow-downgrade` reaches no version older than 0.6.8, see "Update"), it
  finds none, and its self-update is what it is
  without one — on, where the agent has it at all (0.6.7 on a server whose certificate it
  trusts; the rest is under "Update"). The guide says to set the switch off again on a machine
  where it was off.

## Update (#2026, #2117)

The agent never updates itself. It does not poll the server, reacts to no update directive, and
cannot be made to replace its own binary from the server: the server serves the binary and nothing
more, so a compromised server cannot push code to the fleet. An administrator updates a machine by
hand, with one command, over SSH, RDP, PowerShell Remoting, PSExec or an orchestrator. (Until agent
0.6.7 the agent polled `GET /api/agent/version` and replaced itself when the server allowed it, epic
#1174; the `update` config section, the server's `Agent.AutoUpdateEnabled` switch and the
`update-available` directive went with it. An agent of 0.6.7 reads the manifest of this server as
well — `updateEnabled` is optional for it — and goes to 0.6.8 by itself at its next daily check, its
last self-update; one with `allow_untrusted_certificate` never ran the self-update and needs the
install script. An agent up to 0.6.6 requires the field ("cannot parse version manifest") and stops
updating itself as soon as this server is live: it is updated with the install script run again, or
from the previous server first. 0.6.8 is the first version with the two commands.)

```
hsm-agent.exe --check-update
hsm-agent.exe --update [--allow-downgrade] [--allow-untrusted]
```

Both need elevation, as `--install` does (the config with the access key is admin-only, and so is
control of the service), refuse when the `HSMAgent` service is not installed, and take
`--config <path>` as every mode does. Both read the server address and the access key from the
config, fetch `GET /api/agent/version` (WinHTTP) and compare its version with `HSM_AGENT_VERSION`,
major, then minor, then patch (`JudgeUpdate`, `src/agent/src/version.cpp`, unit-tested). A text that
is not `x.y.z`, and nothing else but whitespace around it, is an error: an agent is never versioned
otherwise, and a pre-release taken for its number (`0.6.8-rc1` as 0.6.8) would be installed as the
release, which would then be "already up to date".

**`--update` verifies the server's certificate, whatever the config says.** The binary it installs
runs as SYSTEM, and the SHA-256 it is checked against comes over the same connection: an
unverified connection would prove nothing about the binary. `allowUntrustedCertificate` is taken
for one update only with `--allow-untrusted` on the command line (`SkipsCertificateChecks`), and
the download then says so on the console and in the Event Log. Without the flag a server whose
certificate is not trusted is not reached, and the refusal names the flag. With the flag and a
config that does not say the certificate may be untrusted, the flag has no effect, and the command
says so. `--check-update`
changes nothing and honours the config setting, as the sensor data does.

**`--update` installs nothing that is not a release (#2117, ADR-0028).** The manifest and the
SHA-256 come from the server, as the binary does, so a server taken over could serve a program of
its own with a hash of its own. Every agent release carries a detached signature made with a
private key that is in no HSM server (`keys/README.md`), and the manifest names it: `signature`,
the base64 of the release's `hsm-agent.exe.sig`. After the hash, the staged file's SHA-256 is
checked against that signature with the release key this agent was built with — RSA PKCS#1 v1.5,
verified by CNG (`BCryptVerifySignature`). The key, a DER SubjectPublicKeyInfo, and the signature
are decoded from base64 and the key is imported by `release_signature.hpp`; the SHA-256 of the
file is `Sha256` (`sha256.hpp`), and `SignatureIsTrustedBy` in `update_checks.hpp` decides. No
signature in the manifest, one that is not base64, one made with another key, one over other
bytes: refused as a hash mismatch is, with what was wrong said, and the service is not stopped
for it. `--check-update` says of a manifest without a signature that `--update` would refuse.

The key is in no source file. CMake reads the PEM that `HSM_AGENT_RELEASE_PUBLIC_KEY` names and
generates `agent/release_key.hpp` from it, as a list of trusted keys (one today; a rotation adds
one, `keys/README.md`). The default is `keys/hsm-release-1.pub.pem`, the production key, and a
configure that does not find it stops: only a release is built with it. A build that is not a
release passes the test key, `keys/test/hsm-release-test.pub.pem`
(`agent-windows-build.yml`, `scripts/local-docker-build.ps1 -IncludeAgent`, and the commands in
`src/agent/README.md`); what it builds refuses every binary a release lane signs.
`hsm-agent.exe --version` ends in `release key <fingerprint>`, the SHA-256 of the key's DER in
lower-case hex, which is what tells an agent built with another key apart and what the release
lane compares with the key of the repository.

**Nothing under `kOldestInstallableVersion` is installed, `--allow-downgrade` or not.** The floor
is 0.6.8, the first version with the check above: an agent that old installs any binary its
server serves, so one is not sent back to it from a server. `JudgeUpdate` answers `BelowFloor`
before it looks at the flag: `--check-update` exits 11 and says that `--update` does not install
it, `--update` exits 1 and names the install script of that release as the way back.

Every request goes over TLS whatever scheme `server.address` names, the retired-port probe as
well: `HttpGet` has no other transport (`server_http.cpp`), and an `http://` address is sent over
TLS as the collector sends it. The requests go to `server.port` as the collector's data does too: a
port written into `server.address` is dropped, not taken (`ParseServerUrl`), as the collector's
endpoint builder drops it. Taken, it would have the commands ask a port nothing listens on after
the retired-port migration, which rewrites `port` and leaves the address.

**The installed exe is the binary the `HSMAgent` service is registered with, wherever the agent is
installed.** The install directory is the directory of that exe, never `%ProgramFiles%` by
assumption (#1812): a 64-bit service installed under `Program Files (x86)` sees the other folder as
`%ProgramFiles%`, staged its download there, and was left without an update. Both commands must be
run as that exe and refuse any other — one taken from a downloaded bundle — with exit 1 before
anything else (`Prepare`). The version they compare is the one built into the exe that runs them, so
only the installed exe's answer is the installed agent's, and only the service's own binary can be
swapped under the service. `--update` keeps the previous binary as its rollback target only because
it is the image its own process runs under (see the start-up cleanup below). To move an agent from a
bundle, run the bundle's install script.

`--config <path>` selects the config the command reads: the server address and the access key it
talks to. The service goes on reading its own `%ProgramData%\HSM Agent\config.json`. A path that
names another server, or another key, updates from that server what the service does not talk to.

- **`--check-update`** prints the installed and the offered version and changes nothing, so a fleet
  can be inventoried over SSH without restarting anything. It writes to the console only, never to
  the Event Log: an inventory run must not show up as errors in the Windows Error Logs.
- **`--update`** is synchronous: the process itself stops the service, swaps the file, starts the
  service, waits for the health gate, prints the result and returns. The commands are
  `update_command.cpp`; what the download is checked against — the manifest, the certificate policy,
  the staged file's SHA-256 and its release signature — is `update_checks.hpp`, a library of its own so that the tests drive
  the checks; what follows — the stop, the swap, the gate, the rollback — is `ApplyStagedUpdate` in
  `apply_update.cpp`, a library of its own that reaches the service only through the `ServiceControl`
  seam (#1812), so the tests run it against a scripted service.
  It goes as far as the swap when the server's version is newer, or older with `--allow-downgrade` (a
  bad release taken back: the server is pointed at the older agent release first):
  1. The service is the one the swap reaches, and the swap reaches the exe that runs the command.
     The binary registered for `HSMAgent` must be that exe — one entry of one directory, which is
     what the swap renames (`IsExe`): the same path, or the same file (`SameFile`) in the same
     directory under the name the directory holds. Another spelling of the installed exe counts: a
     short name, a path through a junction to its folder. A hard link is the same file under another
     entry, and a file symlink the same file through another: renamed, only the entry the command
     runs would move, and the service would go on starting the old binary from its own, under a
     health gate that passes on it — so neither is taken for it. The binary of a registration is
     found the way Windows
     finds it when the service starts (`ExeOfServiceBinaryPath`): what is between the quotes when
     it is quoted; otherwise the first piece of the text that names a file, the shortest first, a
     folder not counting. `.exe` is added to a name without an extension, as Windows adds it. A
     registration that is not fully qualified — a bare name, a path without its drive — is found
     through the search path of the service's own account and is never taken for the installed exe
     (`ServiceBinaryIs`, the one decision of the check). A service registered with another binary
     would go on running that one and the health gate would pass on it, so both commands refuse such
     a registration with exit 1 before anything else, and `--update` asks once more once the binary
     is staged (`RunsExe`), for a registration changed meanwhile: still nothing is changed. A
     check that cannot tell is not taken for a yes. So is a service whose start type is disabled
     refused, before anything is downloaded: the gate could not start the new version, and a good
     release would be reported as a bad one on every machine that has it so. The message says to
     enable the service first. One reader of the registration, `ReadServiceRegistration`, serves
     both — the commands, for the binary and the start type, and `RunsExe`: it asks the SCM for the
     registration's size before reading it (a call with no buffer fails with
     `ERROR_INSUFFICIENT_BUFFER` by design) and asks again for a buffer that turned out too short.
  2. Download `GET /api/agent/exe` with the `Key` header, verify the SHA-256 against the manifest's,
     then the release signature over that SHA-256, and
     stage the file as `hsm-agent.new.exe`, next to the installed exe (`UpdateFiles`). A mismatch
     installs nothing: the staged file is removed (`StageDownloaded`).
     The staged file is held open, without sharing, until the service is stopped (`StagedFile`): a
     service started again meanwhile cannot delete it as a leftover.
  3. Stop the service through the SCM (`SERVICE_CONTROL_STOP`, the same graceful `RequestStop()` the
     agent always had) and wait for `STOPPED`, at most 60 s — and for the process of the service to
     exit: until it does, the previous process still holds the single-instance mutex, and a start in
     that window fails the gate. The stop is asked for again every half second while the service
     cannot take it yet: one still starting (`START_PENDING`) takes it once it runs.
     The process is opened for two rights, each as the administrator's token can get it — the
     command runs as an administrator, the service as LocalSystem, and what the process grants that
     account is the machine's to say (`OpenServiceProcess`: asked plainly, and, refused for access,
     once more with `SeDebugPrivilege` switched on for that call alone): one handle to wait for its
     exit (`SYNCHRONIZE`), one to end it (`PROCESS_TERMINATE`). What cannot be had is said where
     it is missed, with its error: the service is started again without the wait, and a process
     hung in `START_PENDING` is left running — said of a process that could not be opened for that
     and of one that refuses being ended alike — and the update ends in exit 1 then, not a rollback.
  4. Rename `hsm-agent.exe` to `hsm-agent.old.exe`, then `hsm-agent.new.exe` to `hsm-agent.exe`.
     Renames, never deletes: the command runs the installed binary itself, which Windows lets be
     renamed but not removed while it runs.
  5. Start the service and wait 30 s for `SERVICE_RUNNING` (the health gate), said to the log before
     the wait, as it happens. Only a start made by the command counts (`StartOnTheBinaryInPlace`): a
     service already running was started by something else since it was stopped — a restart helper
     that a directive spawned, the SCM's recovery — on whichever binary was in place at that moment,
     and is stopped and started once more, so that what reaches the gate is known to be the new
     binary. The wait for `RUNNING` ends at once when the service stops instead: there is nothing
     left to wait for. If the service does not get to `RUNNING`, stop it — asked for 15 s, again
     while it is still starting; a process still hung in `START_PENDING` when the time is up is ended,
     it failed the gate; one that is stopping gets 30 s more — put the previous binary back, remove
     the failed one, and start the previous version again, from a start of the command, with up to
     three tries (each one stopped first when it does not come up; what was started on the last try is
     not stopped — it is the version the administrator had, and it may still come up). The gate
     passes the moment `SERVICE_RUNNING` is seen: a
     version that reports it and stops right after is not caught by the command; the service's own
     recovery actions restart it. A service that was stopped before the update is stopped again once
     the gate is passed: the update leaves the machine as its administrator had it.

Exit 2 promises that the machine is as it was: the previous binary in place and running when it ran
before. It is 1 when that is not so, and the message says what is left. The previous binary was gone
or could not be put back: the new one stays as `hsm-agent.exe` — a version that did not pass the
gate is still what the service is registered with. The new version could not be stopped for the
rollback: the previous binary is put back for the next start of the service, the new one stays as
`hsm-agent.new.exe` while it runs, and it runs on until someone stops it. The previous version was
not running after three tries: what was started on the last try is not stopped, and the message says
what the service is doing then, read once more for it (`HowTheServiceWasLeft`) — "start it by hand"
only of one that is stopped, "still starting" of one that is. The service's state could not be read
before the stop: nothing is changed — it decides what the update must leave the service like, and a
state that cannot be read is not taken for "running". The failed
binary is removed with the rollback (it does not run then); one that cannot be removed is removed
at the next start of the service.

The server's version equal to the installed one is "already up to date": nothing is changed. An
older one without `--allow-downgrade` is refused: nothing is changed. One under the floor is refused
with it, exit 1. A failure before the swap
leaves the agent as it was: the staged file is removed, and a service that was running before the
command is started again.

| Exit code | `--check-update` | `--update` |
|---|---|---|
| 0 | up to date | updated, or already up to date |
| 10 | the server offers a newer version | — |
| 11 | the server offers an older version, one under the floor included | the server offers an older version: `--allow-downgrade` is needed (one under the floor is 1) |
| 1 | error | error, the agent is not touched — or not as it was, and the message says what is left: the previous binary could not be put back, the new version would not stop for the rollback, or the previous one would not start again |
| 2 | — | the new version did not pass the health gate, was rolled back, and the previous version runs again (when it ran before) |

Code 2 is apart from 1 so that an orchestrator sees "the new version is bad" and not "something
failed". It is returned when the new version did not start at all or did not reach `RUNNING`, and
the previous one is back in charge. A misspelt argument is 1 as well when `--update` was asked for:
it is not an outcome of the update. So are two different mode flags in one command
(`--check-update --update`): one mode per command, where the last one used to win. What `--update`
does to the binary and the service also goes to the Application Event Log.

On every start `AgentRuntime::Run()` removes what an update can leave behind, with one function of
`paths` (`RemoveUpdateFile`: a plain delete, which waits for nothing). A `hsm-agent.new.exe` goes
first, as the run begins: staged by an update
that never got to its swap, or a failed binary that could not be removed. One that `--update` still
holds, without sharing, cannot be opened by the delete and is left where it is, so a service started
meanwhile does no harm (tested: a held file survives, one let go of goes). `hsm-agent.old.exe`, the
previous binary and the rollback target, goes only once the run reports `RUNNING` (#1812): until
then the command may still roll back to it. It survives
the start that follows the swap itself, because the `--update` process still runs under that name —
which is why the command must be the installed exe: a copy run from elsewhere does not hold it, and
the new version would delete its own rollback target before the health gate — and goes at the next
start, or before the next swap.

**The release channel is unchanged.** The agent ships as a GitHub Release: push an `agent-v<version>`
tag matching `project(HsmAgent VERSION …)` and `agent-release.yml` builds, smokes, and publishes
`hsm-agent.exe` + its SHA-256 + its release signature (#1298, #2117). Servers pin that release in `agent-release.txt` and stage it
into `wwwroot/agent/` (`server/agent-download/feature.md`); `GET /api/agent/version` and
`GET /api/agent/exe` serve it. What `--update` installs is what the server's pin names.

## Server directive channel (issue #1198)

The server piggybacks `X-Hsm-Directive` response headers on data-POST responses to push config to the
agent without extra polling. The agent advertises its build via an `X-Agent-Version` request header;
directives are emitted on **both** the typed value endpoints and the `/list` batch endpoint — the
agent's real data path, so emitting only on the typed endpoints means it never sees them. The server
sends no update directive: an agent is updated by an administrator (#2026, see "Update").
- `sensor-disable:<group>` / `sensor-enable:<group>` (groups: computer/system/disk/network/module/
  process, mapped by `SensorGroupFlag` — the single source of truth shared with its unit test) —
  re-sent on **every** response while the group stays toggled, so the agent acts **only when the flag
  actually changes**: it rewrites `config.json`, then **restarts the service to apply it** (the
  collector's sensor set is fixed at `Start`). A graceful (exit-0) stop is *not* auto-restarted by the
  SCM, so the agent spawns a detached **`--restart-service`** helper — the no-swap twin of `--update`
  (wait for `STOPPED` → `StartService`) — *before* `RequestStop()`. Unchanged groups
  are ignored so it never restart-loops; if several groups change in one response only the first
  spawns the helper (which re-reads the fully-updated config), the rest just record their flag. If the
  helper can't be spawned the agent does **not** stop (so it never strands itself down) and retries on
  the next re-send.
- Toggling a product's sensor groups (server `ProductController.UpdateSensorGroups`) is gated by the
  **ProductManager** role on that product, like every other product mutation.

## Retired server port (issues #1655, #1696)

Before #1590 the server answered on 44330 (Sensor API) and 44333 (Web UI); #1696 removed the last
aliases of them, so only 443 answers. An agent installed against the old scheme keeps
`server.port: 44330` in `config.json`, and a connection that never reaches the server leaves no trace
there: the agent is the only place that can say what is wrong, and it must not fail silently.

- **Which ports.** Exactly 44330 and 44333 (`IsRetiredServerPort`, `include/agent/retired_port.hpp`).
  Any other port — 443, a custom one — is never probed or changed: such a config behaves as before.
- **At every start** with a retired port the agent logs a notice naming the port, 443, the file to
  edit and the service to restart.
- **While running** it checks 30 s after start and then every 5 min
  (`AgentRuntime::WaitForStopWatchingRetiredPort`, on the runtime's own thread in place of the plain
  stop wait). The verdict is the pure `JudgeRetiredPort`, fed by one probe (`ProbeServerPort` in
  `src/agent/src/agent_runtime.cpp`, over the WinHTTP helpers of `src/agent/src/server_http.cpp`):
  `GET /api/sensors/testConnection` returns 200 over https under the config's certificate policy, 2 s
  timeouts set on the request handle; https even for an `http://` address, because the agent's
  collector never enables plaintext and sends such an address over https too; no WinHTTP proxy, because
  the collector's libcurl transport ignores the machine-wide WinHTTP proxy — but libcurl does follow
  `HTTPS_PROXY`/`ALL_PROXY` from the service environment and the probe does not, so on such a host the
  probe goes direct while the data goes through that proxy; and for 443, the move target,
  the answer must carry the `X-Hsm-Server` header that only an HSM server's testConnection sets — a
  bare 200 from another service on 443 of a host whose HSM is pinned to an old port and merely down
  must not take its agents), asked lazily and in a fixed order. What to do with the verdict —
  the confirmation, the next delay and the hourly throttling below — is the pure `NextRetiredPortStep`
  (`retired_port.cpp`, unit-tested); the runtime only probes and carries the step out:
  1. the retired port answers → keep it. This covers a proxy-less server pinned to the old port
     (`Kestrel.Port`) and an operator's own port mapping; 443 is not even asked.
  2. the retired port is dead and 443 answers, **on two checks in a row** (the confirming one a
     minute after the first) → **move**: rewrite `config.json` with `port: 443` (`WriteAgentConfig`,
     the directive rewrite), spawn the `--restart-service` helper, stop. The collector's endpoint is
     built once at `Start`, so the new port needs a fresh process — the same persist-then-restart
     sequence as a sensor-group directive. The confirmation exists because the move is one-way (443
     is not a retired port, so nothing watches it afterwards): a server pinned to the old port that is
     merely restarting must not lose its agents to something else answering on 443 of that host. If
     the rewrite or the helper fails, the agent stays up, logs an Error naming the manual fix (hourly),
     and retries at every check.
  3. the retired port is dead and 443 answers 200 **without** the marker (an HSM server older than
     the marker, or another service) → nothing changes; an hourly Error says so and names the manual
     fix. Any answer on the retired port itself, marked or not, keeps it (case 1).
  4. neither answers → nothing changes; an Error is logged hourly (the collector already logs every
     failed send).
- **Service only.** The move needs the config path the run was loaded from (`SetServiceConfigPath`,
  set by the service host). A `--console` run has none and only reports (an hourly Error with the value
  to set): a foreground run must not rewrite a file it may not own, nor bounce a service it is not. Its
  start and "nothing answers" notices say so instead of promising a self-move.
- **What the move writes.** `MoveConfigToStandardPort` reads `config.json` back and changes only the
  port, and only while the file still names the address and port the probes ran against; an operator
  who has since pointed it elsewhere is left alone (hourly Error: restart to apply). A file that already
  says 443 for the probed host counts as moved without a rewrite, so a restart helper that failed to
  start is retried at the next check. Every setting the
  config models keeps the value the file has now (a new key, a directive's flag whose restart failed);
  the file is regenerated from the parsed config, like the directive rewrite, so keys the parser does
  not know and the layout are not kept. A file that does not load is left untouched and the manual fix
  is reported instead.
- **Two writers of config.json.** The sensor-group directive handler (collector thread) and the move
  (runtime thread) both write `config.json`, unsynchronised. They cannot overlap: a directive arrives
  only in the response to a data POST, and the move happens only after the configured port stopped
  answering on two checks in a row. The move site records this.
- **Stopping.** The probes run on the runtime's thread between two waits for the stop signal. A stop
  that arrives during a probe waits for that probe only (2 s per WinHTTP phase; a refused connection
  measured ~4 s on a dual-stack `localhost`), and the second probe is skipped. The service's stop wait
  hint (16 s) covers that probe plus the collector's bounded drain. At a system shutdown Windows may
  cut the drain short if a probe was in flight; stop-time data loss is accepted (the stop must never
  hold up the host).
- **Log levels.** The agent log has no warning level. The start notice and the move are Info (a
  working or self-healed state); "nothing is being delivered" is Error, which also reaches the Windows
  Event Log.
- **Limits.** The probe proves that *an* HSM server answers on 443 of the same host, not that it
  knows this agent's access key. The marker (`X-Hsm-Server: 1`, exactly that value) is a "not a
  stranger" check, not authentication: anything that controls 443 of the configured host can send it,
  and after the move every data POST carries the access key there. An HSM server older than the marker (before #1696) on 443 is not
  recognised, so its agents are not moved and get the hourly "answers on 443, but not as an HSM
  server" Error instead (case 3). The header name lives on both sides (`SensorsController.ServerMarkerHeader`,
  `kServerMarkerHeader` in `retired_port.hpp`), each pinned to the literal by a test. Only an agent that already runs this code can move: an older agent has
  to be updated by hand (`docs/hsm-agent.md`, "Retired ports 44330 / 44333"): by the install script
  run again, since it has no `--update` of its own. `--update` installs what
  `src/server/HSMServer/agent-release.txt` pins, so a server release that drops the old ports is only
  safe for old agents once that pin names an agent release carrying this code.

## Top processes by CPU (issue #1175)

Opt-in (`topCpu.enabled`). A dedicated thread in `AgentRuntime` (started after `Start()`, joined
before `Stop()`, waits on the same `cv_` so it exits the moment stop is requested) runs every
`periodMs`:
1. `WindowsCpuSampler` (`src/cpu_top.cpp`, `#ifdef _WIN32`) enumerates processes (`CreateToolhelp32Snapshot`
   + `GetProcessTimes`), diffs each PID's CPU time against the previous tick, and aggregates by exe name
   into CPU% **of the whole machine** (÷ logical-core count).
2. `SelectTopN` (portable, unit-tested) keeps names `>= minPercent` and returns the busiest `count`.
3. Each survivor's % is posted to a lazily-created `Top CPU processes/<exe>` Double sensor (cached by
   name). Names not in the top list that tick get **no value** → natural gaps in their series.
   The distinct-name set is **capped at `max(count * 8, 64)`** in both collectors (the server sensor
   registry is permanent, with no delete API): once the cap is reached, newly seen process names are
   skipped so a churn-heavy host can't grow the namespace without bound or exhaust the global MaxSensors.

The sensor description carries the process's full exe path; for a protected/system process whose path
the OS denies (e.g. `vmmemWSL`, `System`), it shows `**Path:** _(system process — path unavailable)_`
instead of an empty line, in both collectors. The managed collector caches that denial (an empty path
entry) so `MainModule` is probed once per name rather than throwing every tick.

Aggregating by exe name (not PID, not PDH `#n` suffix) keeps a stable sensor identity over time.
**Out of scope:** browser tab/site attribution (needs browser-level instrumentation; tracked separately).

## Logging

`AgentRuntime` installs a fan-out `SetLogger`: the **rolling file** sink takes every line
(`%ProgramData%\HSM Agent\logs\hsm-agent.log`, size-rolled to `.1`); the **Event Log** sink takes
Error-level lines (plus explicit service start/stop INFORMATION entries). Console mode also mirrors to
stderr. The collector's own dedup window keeps a flapping server from spamming the log.

> Note: the Event Log source points `EventMessageFile` at the exe, which has no embedded message table,
> so the Event Viewer shows the inserted text with a generic wrapper note. A dedicated message resource
> is a cosmetic follow-up.

## Verification

- Portable unit tests (`tests/agent_tests.cpp`, name-dispatched, 22 cases — the config parser (a
  config that still carries the retired `update` section included) + topCpu config + the update
  commands' version comparison with and without `--allow-downgrade`
  (`agent_update_version_judged_with_and_without_downgrade`) + the sensor-group directive name↔field
  map + the interactive-launch message text,
  `agent_launch_hint_message_guides_the_operator` + the retired-port rules, `agent_retired_port_*`:
  which ports are retired, the verdict for every probe outcome including "no probe for a port that is
  not retired", that every notice names the fix (and that a `--console` run's notices promise no
  self-move), and the watcher step: a move only on the second `SwitchToStandard` in a row, any other
  verdict in between resets it, a console run never moves, failures are reported once per 12 checks;
  and the move's write: only the port changes in the file as it is now, a file repointed to another
  port or host since start is not touched, an unreadable file is left alone, a missing one is not
  created)
  — run on every platform, registered in `ctest`.
- Windows-only data-dir ACL tests (#1279, same exe, 4 cases).
  - `agent_dir_acl_is_protected_system_and_admins_only` drives the real `EnsureDirectories()` against
    a redirected `%ProgramData%` seeded with the pre-#1279 state (data dir handing `Users` read down to
    `config.json` and `logs\`). Across two consecutive "starts" it checks: protected DACL, exactly
    SYSTEM + Administrators `(OI)(CI)(F)` explicit on both dirs, and no wide ACE left on the existing
    files. Elevated, it also checks that both dirs are owned by Administrators (or SYSTEM) with no
    error; unelevated, it checks that the owner change is refused with exactly one owner error per dir
    while the DACL is still applied (the fallback path).
  - `agent_dir_acl_admin_reads_and_rewrites_config` needs an elevated process and exits 77
    (CTest *skipped*) otherwise. Same seeded dir plus a planted `config.json.tmp` carrying an explicit
    marker ACE. It checks that the existing config survives byte-identical, the agent can still read
    it, and a `WriteAgentConfig` rewrite succeeds and lands with only the inherited SYSTEM +
    Administrators ACEs, owned by Administrators. It runs on the elevated GitHub runner.
  - `agent_config_rewrite_replaces_planted_temp_file` (unelevated, plain scratch dir): a planted
    `config.json.tmp` with an explicit marker ACE is replaced, not reused (the marker never reaches
    `config.json`); a stale temp file that cannot be deleted (held open) fails the rewrite and leaves
    `config.json` untouched.
  - `agent_dir_acl_refuses_reparse_points` (unelevated: junctions need no privilege). It runs on a
    `mklink /J` junction and checks that `ApplyAgentDirectoryDacl` refuses it with the reparse-point
    error. `EnsureDirectories` with the data dir planted as a junction reports that one error and
    creates no `logs\` behind it. With `logs\` planted as a junction, the data dir is still hardened
    and `logs\` is refused. Each time the target's owner + DACL (SDDL) stay unchanged.
- Windows-only test of the update's service check (#2026, same exe):
  `agent_service_binary_path_names_the_exe`, its answers checked against what `CreateProcess`
  starts for the same text. `ExeOfServiceBinaryPath` on what the installer writes (a quoted path
  with spaces), on a quoted path with arguments after it, on a quote that is never closed, and on a
  quoted name without its extension; on unquoted text against real files — with arguments, without
  the extension, in a folder whose own name holds `.exe`, with spaces, with a shorter `Program.exe`
  file next to it that Windows starts instead and with that name as a folder, which it skips; and on
  a registration that names no file or gives a bare name. `SameFile` on one file spelled with a dot
  segment, through the parent folder and with the folder's short name, and on another file and a
  missing one. `ServiceBinaryIs`, the decision of `--update`: the installed exe in quotes, with
  arguments, unquoted, without its extension and with forward slashes is accepted, and another file
  of the same folder is not; a bare name, a bare name in quotes and a path without its drive are
  not either, with the current folder holding the installed exe — as it does when `--update` is
  run from the install folder. `IsExe` is the half of that decision which both commands apply to the
  exe that runs them (`Prepare`): it must be the service's binary, wherever the agent is installed.
  The same file is not the same exe: a hard link to it, in another folder and under another name
  beside it, is the same file and not the same entry; the folder's short name, and a junction to the
  folder, name the same entry. A file symlink — under another name, and under the same name in
  another folder — is checked where one can be made (elevated, or with Developer Mode; the test says
  when it skips that). Checked on a machine first, not from the documentation alone: for a hard link
  the file id is the same, and the folder's or the name is not; for a junction, the folder's is.
  `DirectoryOfPath`, the folder of a path for that comparison, keeps the separator on the root of a
  drive (`C:\`): a bare `C:` is the current directory of the drive, which is another folder for
  every process.
  `IsFile` is what tells the rollback whether the previous binary is still there.
- Windows-only test of the agent's HTTP client (#2033): `agent_server_http_speaks_tls_only`. A
  plain TCP listener on the loopback stands in for the server: what `HttpGet` sends it opens with
  a TLS handshake record and carries no request line in clear text, from a session that verifies
  the certificate and from one that would accept any. `ParseServerUrl` gives an `http://` address
  the same host and port as an `https://` one, and the config's port whatever port the address
  names (dropped, as the collector drops it; a bracketed IPv6 literal keeps its colons).
- Windows-only tests of the update's core (#2026, same exe; 15 cases, `agent_apply_update_*`), through
  the `ServiceControl` seam of #1812: `ApplyStagedUpdate` runs on a temp directory with an install
  exe ("old") and a staged one ("new"), against a scripted service whose every answer the test sets.
  The swap and the start on the new binary; nothing staged changes nothing (the service is neither
  stopped nor started); a service that does not stop is left as it is; a rename that fails starts the
  old binary again; a start that fails and a health gate that fails roll back with exit 2, the failed
  binary removed; the previous version gets up to three tries after a rollback, and when it never
  runs the exit code is 1 with what the service is doing then — "start it by hand" of one that is
  stopped, "still starting" of one that is; a service registered with another binary, or one
  that cannot be told, is refused before anything is touched; a new version that cannot be stopped is
  not reported as rolled back (1, "may still be running"); a service stopped before the update is
  stopped again after the gate; one whose state cannot be read is left alone, nothing changed; one
  started again by something else in between is stopped and
  started once more; a rollback on a stopped service starts nothing.
  `agent_update_paths_follow_running_exe` pins the install directory to the running exe, whatever
  `%ProgramFiles%` says.
- Windows-only test of what a start removes of an update's files (#2026, #2033):
  `agent_update_start_removes_what_is_not_held`. `RemoveUpdateFile` leaves a file that is held
  without sharing, as `--update` holds its staged one, and does not wait for it; lets go of, the
  file goes; the previous binary goes when asked; nothing there, nothing removed. So a service
  started between the stop and the swap cannot take the staged binary. Where the runtime makes
  its two calls — the staged file as the run begins, the previous binary after `RUNNING` — is
  read, not tested.
- Windows-only tests of the checks on what `--update` installs (`update_checks`, #2026, #2033), driven
  as they are — what a later change to them would otherwise get past CI:
  `agent_update_manifest_needs_a_version_and_a_hash` (both there and both said: no SHA-256, no
  version, an empty one, one that is not a string, no answer, a proxy's page are refused);
  `agent_update_certificate_is_checked_unless_accepted` (`Refused` never skips the checks, whatever
  the config says; `AsTheConfigSays` skips them only when the config allows it);
  `agent_update_staged_binary_is_hashed_and_removed_on_a_mismatch` (the staged file is what was
  downloaded and held without sharing; a download of many read chunks is hashed whole; another
  hash is refused with both hashes said and nothing left staged or held; an empty download and a
  file that cannot be written are refused). With the hash comparison removed, the policy inverted
  and the manifest's SHA-256 made optional, each fails.
- Windows-only tests of the release signature (#2117), driven as they are:
  `agent_update_nothing_below_the_first_version_that_checks` (the floor is 0.6.8; 0.6.7, 0.6.0,
  0.5.99 and 0.0.1 are under it with and without `--allow-downgrade`, the floor itself is
  installed, and a version equal to the installed one is up to date wherever it lies);
  `agent_update_manifest_carries_the_signature` (the manifest's `signature` is read wherever in the
  text it lies, and is optional: a manifest without it, with an empty one or with one that is not
  a string is a manifest with no signature); `agent_update_base64_is_decoded_strictly`
  (`DecodeBase64` decodes the padded and the unpadded form, skips whitespace, and refuses what is
  not base64 — nothing, whitespace alone, a character outside the alphabet, something after the
  padding, padding cut short, nothing but padding);
  `agent_update_signature_of_a_trusted_key_is_trusted` and
  `agent_update_signature_of_another_key_or_other_bytes_is_refused` (`VerifyReleaseSignature` and
  `SignatureIsTrustedBy` on a signature of the SHA-256 of `abc` made by openssl with the test key:
  trusted through the manifest's base64, from the first key of the list and from one behind
  another; refused with another key, over other bytes, with a bit changed, shortened, lengthened,
  or a file of 1025 bytes in its place, and with text that is not base64; a key that is no DER and
  an empty list are `CannotCheck`, which the commands refuse as "cannot be loaded");
  `agent_update_staged_binary_is_installed_only_with_a_release_signature` (`StageDownloadedTrusting`:
  a signature of a trusted key stages the file; without a signature, with a changed one, one of
  another key, or text that is not a signature the download is refused, said why, and nothing is
  left staged or held); `agent_release_key_is_the_one_the_build_was_given` (the agent carries
  exactly the key `HSM_AGENT_RELEASE_PUBLIC_KEY` named, its fingerprint is the SHA-256 of that
  DER, and the key loads in CNG — built with the test key, its signature is trusted the whole way
  from the PEM through CMake). The signature tests take their key from `keys/test/`, so they pass
  in a release lane, which is built with the production key, as well.
- Windows-only test of reading a service's registration from the real SCM, the one call of the
  update that looks at a real service (#2026, #2033): `agent_update_reads_a_real_service_registration`.
  It reads the `EventLog` service's (`ERROR_SUCCESS`, a binary, a start type) and sees it through
  `RunsExe` as another binary than the test's own exe; a handle opened without
  `SERVICE_QUERY_CONFIG` reads nothing (`ERROR_ACCESS_DENIED`, and `RunsExe` cannot tell), and so
  does a handle that is no service's. Against the reader that took the sizing call for a failure —
  error 122 on every call, with which both commands refused always — it fails.
- Windows-only tests of how the service's process is opened (#2033, the PR's tenth review: both
  rights were asked for in one open, as they were when the code was the service's own helper and
  ran as SYSTEM; as an administrator the open can be refused as a whole, which took the wait for the
  process to exit and the end of a hung one away without a word):
  `agent_update_privilege_is_switched_on_for_a_moment` (`ScopedPrivilege`: a privilege the token
  holds and keeps off is on while the scope lives and off again after — one every token keeps off
  stands in for `SeDebugPrivilege`, which only an elevated token holds; one the token lacks is not
  switched on and answers `ERROR_NOT_ALL_ASSIGNED`; exits 77 on a token with no privilege that is
  off) and `agent_update_process_the_dacl_refuses_is_opened_by_privilege` (`OpenServiceProcess`:
  this very process, with a DACL of no ACE for the moment, stands in for one that grants the
  account nothing. A right the process grants is had plainly; a process that is none answers
  `ERROR_INVALID_PARAMETER`; the refused right then: a token that holds `SeDebugPrivilege` — the
  elevated CI runner — gets the handle, and is refused it again once the call is over, so the
  privilege is not left on; a token without it — an unelevated run — is refused with
  `ERROR_ACCESS_DENIED`. The DACL is put back, and the right is had plainly again.) With the
  privilege asked for off instead of on, never switched off again, `enabled()` answering yes
  whatever happened, a privilege the token lacks reported as had, the plain open skipped and the
  error of a refused open lost, each fails unelevated. Not told apart unelevated: which error a
  refused retry answers. Read, not tested: what `ScmServiceControl` says when it cannot wait for
  the process or end it — that needs a running service this process may stop and a process it
  cannot open; the manual scenario below checks that the line is absent on a machine where all
  can be had.
- **CI build lane (W8):** `.github/workflows/agent-windows-build.yml` — windows-latest, vcpkg curl,
  configures + builds `src/agent` Release with warnings-as-errors, runs the agent's `ctest` (the whole
  suite, the Windows-only tests of this section included), and uploads
  the bundle payload (`hsm-agent.exe` + `config.json` template + `install-hsmagent-service.cmd`/`uninstall-hsmagent-service.cmd`)
  as an artifact — the exe signed with the test key and with `verify-release.ps1` and the key beside it,
  so that its install script, which installs nothing unsigned, takes it (#2117; the lane is built
  with the test key, see "Update").
- **Bare-launch smoke (#1559):** the same lane runs the exe with no arguments and stdout/stderr
  redirected to files; it must exit 2 with the "not started by the service control manager" stderr
  line within 30 s (a message box on a redirected run would hang it, so the step fails instead).
- **Service smoke (W9):** the same lane then exercises the real SCM lifecycle on the admin runner —
  `--install` → `sc qc HSMAgent` shows `AUTO_START` → a `--console` run survives an unreachable server
  (no crash) → `--uninstall`. The lane first seeds a pre-#1279 data dir (plain `mkdir` + a
  `config.json`, inheriting `Users` read, owner set to NETWORK SERVICE as a stand-in for a non-admin
  owner). After `--install` and again after the console run it runs `icacls` on the data dir, `logs\`,
  `config.json` and the log file. It fails on any `BUILTIN\Users` / `Everyone` / `Authenticated Users`
  ACE (by name or SID `S-1-5-32-545` / `S-1-1-0` / `S-1-5-11`), on an inherited `(I)` ACE or a
  non-Administrators/SYSTEM owner on either dir, or if `config.json`'s contents changed. The release
  lane (`agent-release.yml`) runs the identical smoke step. The exe is also staged into the server
  image by `server-build.yml` (copied into `wwwroot/agent/` before publish) so the download serves a
  real bundle.
- **Manual scenario of the update's service path (#2026, #2033):** `scripts/agent-update-smoke.ps1`,
  by hand, from an elevated PowerShell on a machine with the build installed and a test server (one
  that no other agent uses) offering a newer version. The seam tests decide; this runs the real SCM:
  `ScmServiceControl`, the stop, the gate and the rollback against a real `HSMAgent` service. The
  server answers `GET /api/agent/version` and `GET /api/agent/exe` from `wwwroot/agent/hsm-agent.exe`
  and `version.txt`, read at every request, so staging is replacing files, not restarting anything.
  Every file staged there as `hsm-agent.exe` needs its `hsm-agent.exe.sig` beside it, signed with
  the key the installed agent trusts (#2117 — the test key of a build from source; the script's help
  names the command that signs).
  - `-Scenario Update -NewExe <the staged file> -SignatureFile <its .sig>`: exit 0, the command's
    log says the release signature was verified, the installed binary byte-identical to the
    staged one (SHA-256), the service as it was before — running, or stopped again after the gate.
    `hsm-agent.old.exe` stays until the next start of the service. In every scenario nothing in
    the command's output says that it could not wait for the service's process to exit: on a
    machine whose administrator is granted neither right to the service's process nor
    `SeDebugPrivilege`, that line is what to look for.
  - `-Scenario Rollback`: the server stages a program that is no service (`whoami.exe` will do),
    signed the same way, as a newer version. Exit 2, the previous binary back by its SHA-256, the
    failed one gone, and the service as it was before.
  - `-Scenario Unsigned`: as Update, with no `hsm-agent.exe.sig` on the server. Exit 1, what it says
    names the release signature and says that nothing is changed, the installed binary and its
    version are the ones from before, the service is as it was before — and, when it ran, still as
    the process from before, a refused download being refused before the stop —
    `hsm-agent.new.exe` is not left behind, and `hsm-agent.old.exe` is as it was before.
  Each run first sees that a copy of the exe is refused and that `--check-update` answers 10, then
  reports, never repairs. Not covered by any scenario: `ScmServiceControl` itself (the wait for the
  process to exit, the end of a process hung in `START_PENDING`), the outcomes that end in exit 1
  after the swap against a real service, and the two refusals before the download (a service
  registered with
  another binary, a disabled service). Open, for a run to show: after a rollback on a service that
  was stopped before, the refused version died, and the SCM's recovery action (restart a minute after
  a failure) may start the service again.
- Live E2E mirrors the already-proven collector recipe (#1166): against a Dockerized
  `hsmonitoring/hierarchical_sensor_monitoring:latest`, the host sensors land in the tree under
  `<computer>/.computer/...` for the key's product. In HTTP mode `SentCount()` stays 0 (in-memory
  recorder only) — verify via `POST /api/sensors/history`, not `SentCount`.

## Pointers

- Host pipeline it consumes: `integrations/native-collector` (RAII API), `collector/*` (wire/parity).
- Epic: #1167. Builds on epic #1093 + PR #1166 (#1164/#1165).
