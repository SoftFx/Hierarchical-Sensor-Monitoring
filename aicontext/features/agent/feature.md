# Feature: HSM Agent (Windows service)

> Owner: agent | Last reviewed: 2026-12-08 | Canonical: yes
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
  DACL (`SE_DACL_PROTECTED`, inheritance from `%ProgramData%` blocked) with exactly two ACEs
  for people: `NT AUTHORITY\SYSTEM` and `BUILTIN\Administrators`, full control, `(OI)(CI)`. From 0.10.0 a
  third one lets Vector (`NT SERVICE\HsmVector`) pass through this one folder, inherited by nothing, so
  `config.json` stays closed to it (*The agent's own logs*, below). No `Users`, `Authenticated Users`, `Everyone` or `CREATOR OWNER`. The same call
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
  stays closed even if someone later loosens the data dir by hand. From 0.10.0 Vector may read it and the files in it.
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
  the server-generated copy in the download bundle, which must stay identical) runs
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
- `productLogs.{enabled=false}` — product logs (#2040, part W2 step 5): when true the agent fetches its
  host configuration, applies it to Vector, deletes log files by the delivery-bound retention and posts `Product logs/*` (see
  "Product logs: the runtime"). Off by default: nothing of it runs, the `log-configuration` directive is
  ignored.
- There is no `update` section any more (#2026). A `config.json` written before may still carry one:
  the parser ignores keys it does not know, so the config loads unchanged, and the section
  disappears at the next rewrite of the file. An agent of 0.6.7 or earlier reads the section as
  its switch of the self-update: gone back to such a version after a rewrite (`--allow-downgrade`,
  or the install script of an older bundle), it finds none, and its self-update is what it is
  without one — on, where the agent has it at all (0.6.7 on a server whose certificate it
  trusts; the rest is under "Update"). The guide says to set the switch off again on a machine
  where it was off.

## Update (#2026)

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
  the staged file's SHA-256 — is `update_checks.hpp`, a library of its own so that the tests drive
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
     stage the file as `hsm-agent.new.exe`, next to the installed exe (`UpdateFiles`). A mismatch
     installs nothing: the staged file is removed (`StageDownloaded`).
     The staged file is held open, without sharing, until the service is stopped (`StagedFile`): a
     service started again meanwhile cannot delete it as a leftover.
     Everything that changes anything is one at a time on a machine: the checks above and the
     version fetch say what to do and change nothing, so they run with no lock held, and before
     the download a lock file (`UpdateLock`, `update.lock` of the data directory) is taken and
     held open, without sharing, to the end — a second `--update` is refused with exit 1 before
     anything is changed. It would stage its binary
     under the first one's swap — the staged file is let go of there — and stop the service under
     its health gate, which reports a good version as failed and puts the previous one back. The
     lock is deleted as its handle closes, so an update that died leaves nothing to be cleared,
     and it lives in the data directory, whose access admits only SYSTEM and Administrators
     (#1279): a lock any local user could create would let one unprivileged account hold it
     forever and refuse every update with a claim that another update runs. A lock that cannot be
     taken at all — a token the data directory keeps out, the directory gone — is refused as that,
     with its error, and not taken for another update's. `--check-update` takes none: it changes
     nothing, and is not serialized either — one run during an `--update` is served by whichever
     binary is in place as its process starts, and reports that version.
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
     the failed one (it goes back to `hsm-agent.new.exe` and is removed from there; one that cannot
     go there, the name being taken by a file something else holds, is overwritten by the previous
     one instead — the removal it would get — and not reported as left behind), and start the
     previous version again, from a start of the command, with up to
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
older one without `--allow-downgrade` is refused: nothing is changed. A failure before the swap
leaves the agent as it was: the staged file is removed, and a service that was running before the
command is started again.

| Exit code | `--check-update` | `--update` |
|---|---|---|
| 0 | up to date | updated, or already up to date |
| 10 | the server offers a newer version | — |
| 11 | the server offers an older version | the server offers an older version: `--allow-downgrade` is needed |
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
`hsm-agent.exe` + its SHA-256 (#1298). Servers pin that release in `agent-release.txt` and stage it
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

## Product logs: the agent's Vector (#2040, part W1)

Epic #2034, ADR-0026 points 11–18. The agent carries the Vector release pinned in `src/vector/vector.pin`
(one pin for both agents; the Linux agent's side is `integrations/linux-probe/feature.md`) and installs it
as a Windows service of its own. **Nothing configures or starts it yet**: the part that receives the host
configuration from the server writes the configuration, switches the service to automatic start and
starts it.

**Packaging.** `src/agent/packaging/fetch-vector.ps1 <work-dir>` downloads
`vector-<version>-x86_64-pc-windows-msvc.zip`, refuses any SHA-256 but the pinned one, checks that
`vector.exe --version` reports the pinned version, and lays out `<work-dir>\vector-<version>\` — the folder
the agent ships as `<agent dir>\vector\`: `bin\vector.exe` unmodified, `LICENSE.txt` (MPL-2.0),
`LICENSE-3rdparty.csv`, `licenses\`, and a `NOTICE.txt` written by the script (unmodified build, the
source tag `https://github.com/vectordotdev/vector/tree/v<version>`, the archive's SHA-256). The Windows
archive has no NOTICE of its own (the Linux one has); its `config\` examples and README are not shipped.
`agent-release.yml` publishes that folder as `hsm-agent-vector.zip` (+ `.sha256`) beside `hsm-agent.exe`;
`agent-windows-build.yml` puts it into the bundle artifact as `vector\`. **Not yet:** the server's
per-product zip (`AgentInstallerBundle`) and `server-build.yml` staging do not carry `vector\` — that is a
server-side follow-up once an agent release with the asset exists; the generated install script already
handles the folder.

**Layout** — apart from any Vector installed by other means (Vector's own `vector service install` uses
the service name `vector`; the MSI `C:\Program Files\Vector`):

| What | Where |
|---|---|
| binary + licences | `<agent dir>\vector\` (`%ProgramFiles%\HSM Agent\vector\`) |
| service | `HsmVector`, `NT SERVICE\HsmVector` (since W2 step 4, below; W1 registered LocalSystem), own process, **manual start**, restart on failure after 5 s / 5 s / 60 s (count reset after a day; a non-zero exit counts) |
| command line | `"<agent dir>\vector\bin\vector.exe" --config-dir "%ProgramData%\HSM\vector\config" --config-dir "%ProgramData%\HSM\vector\local" --watch-config --threads 2` (never `--dangerously-allow-env-var-interpolation`; the second folder since #2118 part 8, below) |
| state | `%ProgramData%\HSM\vector\` (the configuration Vector runs and the store's write logins live there): `%ProgramData%\HSM` and the folder are owned by Administrators with a protected SYSTEM + Administrators DACL; the folders inside have the zone DACLs of W2 step 4 (below), everything else owned by Administrators with only the ACEs it inherits (see **State directory** below) |
| configuration | `%ProgramData%\HSM\vector\config\` (written by the agent only, a later part) |
| local configuration | `%ProgramData%\HSM\vector\local\` (#2118 part 8): a Vector configuration an administrator of the host writes by hand; the agent creates the empty folder and never writes or deletes in it. Vector reads it with `config` and reloads on a change in either; the agent validates it with its own files and reports it (the **local folder** under Validate below). Kept by `--uninstall`, like `data` |
| data | `%ProgramData%\HSM\vector\data\` (read positions, buffers; the base configuration, a later part, sets `data_dir` to it) |


**Why manual start and not automatic (deviation from ADR-0026 point 18's "auto start"):** with an empty
configuration directory Vector exits at once; an automatic service would fail and be restarted on every
boot. The Linux unit is installed disabled for the same reason. An update restores whatever start type the
service had.

**Lifecycle** (`src/service/vector_service.cpp`; the SCM behind `vector::ServiceManager`):

- Every `--install` first undoes a swap interrupted earlier (no `<agent dir>\vector\`, a `vector.old`
  beside it), before it looks for Vector in the bundle or beside the exe.
- A new service (`--install --vector-from <bundle>\vector`, which the install script passes when the
  bundle has `vector\bin\vector.exe`; without `--vector-from`, for a Vector already beside the exe) is
  registered after the state directory is secured and the folder copied; it is not started.
- An existing service is **suspended for the whole step**, with or without `--vector-from`:
  - first its start type and whether it was running are saved with the service (a REG_DWORD
    `HsmAgentUpdateSuspension` under its registry key, deleted with the service), then it is **disabled
    and its failure actions cleared** (a Vector that exits non-zero after its drain counts as a failure,
    and the SCM would otherwise restart whatever binary is in place in the middle of the swap), and
    stopped if running (`StopAndWait`: pending states and "cannot accept control" (1061) are waited out;
    every process the service runs in is awaited, and one that cannot be opened for waiting is polled
    for until it is gone, its still being there at the deadline an error naming why it could not be
    opened);
  - then the state directory is secured, the bundle folder replaces `<agent dir>\vector\` (copied to
    `vector.new`, swapped in via `vector.old`), the service is brought to the spec (failure actions
    back), the saved start type restored, and it is started if it was running **or its start type is
    automatic** (an automatic service found stopped is waiting out a failure-restart delay), but never
    when the saved start type is disabled (an administrator's choice, and the SCM refuses the start);
  - the record is deleted once all that succeeded. An update killed half-way leaves the service
    disabled and the record in place: the next `--install` finds the record and restores what it says,
    not the disabled state it sees.
  - A step that fails after the suspension restores failure actions, start type and running state (with
    the binary then in place) and reports every failure; the record stays until a restore succeeds.
  - A state directory that must not be used (see below) leaves the service **stopped and disabled**, and
    the error says so: Vector is not started on a directory just declared unsafe. The install after the
    administrator's fix restores it from the record.
- `vector.old` is the only copy of the previous Vector during the swap: it is deleted only once `vector\`
  is in place, and a failed move back is reported with where the previous copy is. Each rename of the
  swap (`vector` to `vector.old`, `vector.new` to `vector`, the move back, and undoing an interrupted
  swap) is **retried while it fails with access denied (5) or a sharing violation (32)**: just after the
  stop Windows may still hold `vector.exe`'s image section, and an antivirus or the indexer may hold a
  freshly copied or just run exe for a moment. Waits of 100 ms doubling, the last cut to the budget
  (100, 200, 400, 800, 1600, 3200, 3700 ms: eight attempts in 10 s); a lock still there then fails the
  step with the rename's error and "still failing after 10 s of retries", the installed Vector left in
  place. Any other error fails at once. A rename that needed retries leaves a line in the install log. The data and config
  folders are never emptied. Without Vector in the bundle or beside the exe nothing is done.
- **Exit codes** (`include/agent/exit_codes.hpp`): `--install` and `--uninstall` return 1 when the
  agent's own service step fails, and **3** (`kExitVectorStepFailed`) when it succeeded and only the
  Vector step failed. The install script (`install-hsmagent-service.cmd`, and the copy the server
  generates, `AgentInstallerBundle.BuildInstallScript`) aborts on any other non-zero code, but on 3 it
  still starts HSMAgent, then says the Vector step failed and exits 3: metrics do not stop because the
  log shipper, not in use yet, could not be installed (a loose `%ProgramData%\HSM`, a handle held in a
  state dir that must be rebuilt, a stop timeout).
- `--uninstall` clears the failure actions of a running `HsmVector` before stopping it (so it is not
  restarted if it exits non-zero), stops and deletes it, deletes the Vector folder the service was registered with
  (`...\vector` of its quoted `...\vector\bin\vector.exe`; never the folder beside an exe run from an
  agent bundle, and none when no service is registered), its `vector.old` and `vector.new` siblings, and
  the config folder; it keeps the data folder (a reinstall does not re-send every file still on the
  host); since W2 step 4 also `shared` (the logins), `metrics`, `staging`, `handover` and `applied.json`
  (and `incoming` since #2113),
  and HsmVector's ACEs are taken back from `data` and `HSM\logs` (below); the agent's own service is
  removed even if the Vector step fails. The agent has no purge mode,
  so the data folder stays until an administrator deletes `%ProgramData%\HSM\vector`.
- Every SCM handle is opened with the rights its calls need (`vector::operation_access`); bringing the
  service to the spec needs `SERVICE_START` besides `SERVICE_CHANGE_CONFIG`, because failure actions that
  restart the service require it. The fake SCM of the unit tests refuses a call opened without the
  documented rights.
- `%ProgramData%` is the known folder (`SHGetKnownFolderPath(FOLDERID_ProgramData)`, `ProgramDataDir()`
  in `paths.cpp`), not the `ProgramData` environment variable, which an elevated caller's environment
  could point at a folder a user controls; the agent's own data dir (`%ProgramData%\HSM Agent`) uses it
  too.
- `hsm-agent.exe --update` (#2026) swaps only `hsm-agent.exe`; a new Vector arrives through the install
  script.

**State directory** (`include/agent/vector_state_acl.hpp`, `HardenVectorState`, run by every
`--install` before the config and data folders are created). Any user may create folders in
`%ProgramData%`, and the configuration there is run by Vector (a configuration can run commands; the agent
that writes it is LocalSystem), so:

- `%ProgramData%\HSM` and `HSM\vector`, when missing, are created with their final security (owner
  Administrators, protected DACL of SYSTEM + Administrators full control): there is no moment in which
  another user can reach into them.
- A reparse point (junction, symbolic link, mount point) at `HSM`, `HSM\vector` or anywhere inside it is
  refused, and nothing is followed: every check and change goes through a handle on the entry itself
  (`FILE_FLAG_OPEN_REPARSE_POINT`), and the DACLs are written with `SetKernelObjectSecurity`, which does
  not walk the tree the way `SetNamedSecurityInfo` propagates. A file with more than one name (a hard
  link) is refused too: securing it would change the security of its other names.
- A pre-existing `HSM`, `HSM\vector` or entry inside it owned by anyone but SYSTEM or Administrators is
  refused with its path and owner: a user created it and may have written a configuration; the
  administrator inspects and deletes it. Content SYSTEM or an administrator wrote is kept (a user cannot
  make Administrators the owner of a file), so the config folder is not emptied.
- A pre-existing DACL that grants anyone else rights is judged by what a handle opened under it could
  still do, because changing a DACL does not revoke a handle already open:
  - `HSM` granting others any add, write, delete or security right is **refused** (delete it, keeping
    `vector\data` if the read positions matter, and install again). It is not rebuilt: it is the parent
    of whatever else lands under `HSM`.
  - Inside, a folder that lets others only add entries or write attributes (what the default
    `%ProgramData%` DACL hands Users on folders) makes the whole state directory be **rebuilt**: `vector`
    is moved aside to `vector.untrusted[.N]`, a new `vector` created with its final security, every
    folder created anew and every trusted file moved over through the handle it was checked by, so no
    handle opened in an old folder reaches the new tree; the emptied old folders are removed, and what a
    user added meanwhile stays behind in the old tree. NTFS does not rename a folder with anything open
    inside it, so a handle a user holds inside the old tree stops the rebuild before anything changes:
    refused, "close it (restart the machine if unsure) and install again" (fail closed; a user can
    delay the install this way, not get into the new tree).
  - A folder that lets others delete, rename or change security, or a file that lets them write its
    content, is **refused**: a rebuild could not trust what it would move.
- Then `HSM` and `HSM\vector` get owner Administrators and the protected DACL, the folders Vector uses
  their zone DACLs (W2 step 4, below), and every other entry inside owner Administrators and only the
  ACEs it inherits (explicit ACEs are dropped).
  A folder is secured before it is listed, so nothing is added to it unseen.
- **`local` is a leaf** (#2118 part 8): the folder itself is checked (not a reparse point, its owner),
  judged and given the read-zone DACL like the other state folders, but the walk never goes into it:
  nothing inside is checked, rewritten or refused, and a rebuild moves the folder whole through its
  handle, as it moves a file. What an administrator keeps there (a junction, a second name, a loosened
  DACL, his own account as owner) is his; the agent's apply judges each file before Vector gets it and
  holds HSM's changes while one is not trusted (*The local folder* below), and never fails the install
  over it. Every DACL is marked
  auto-inherited (`SE_DACL_AUTO_INHERITED`, set by a second `SetKernelObjectSecurity` with
  `SE_DACL_AUTO_INHERIT_REQ`; creation and a plain set drop the mark): without it what is created later
  (the install's `config` and `data`, Vector's own files) got the ACEs as explicit ones, not inherited,
  as the first elevated smoke showed.
- An entry that disappears while the tree is walked (deleted or renamed since it was listed, or with a
  delete still pending: `STATUS_DELETE_PENDING`, which Win32 reports as access denied, is told apart
  through `RtlGetLastNtStatus`) is skipped; any other failure to open one, a real access denial
  included, is an error.


**Fingerprint and checkpoints.** The agent has no reader of its own: Vector's fingerprint and
`checkpoints.json` are read by the shared Rust crate linked into the exe (`fingerprint.rs`,
`checkpoints.rs` of `src/probe-linux/hsm-linux-probe-logs`, the Windows layer below; the rules are in
`aicontext/features/integrations/linux-probe/feature.md`). ADR-0026 point 13's check against the
pinned Vector is that crate's `tests/bundled_vector.rs`, run against the pinned `vector.exe` by the CI
and release lanes (**Tests** below).

## Product logs: the Windows layer (#2040, part W2 step 3)

What applies the host configuration, deletes log files by the delivery-bound retention and reports both on Windows is the
shared Rust crate `src/probe-linux/hsm-linux-probe-logs` (the Linux helper's algorithm: `apply`,
`files::Survey`, `rule`, `report`) with its Windows layer `src/win/`, linked into the agent as the
static library `hsm-agent-logs-ffi` (C ABI `include/hsm_agent_logs.h`: `hsm_logs_open`,
`hsm_logs_pass`, `hsm_logs_readings`, `hsm_logs_sensor_table`, `hsm_logs_free`, `hsm_logs_close`;
`hsm_logs_host_configuration_version`; every entry point catches a panic and returns an error). Linked
into `hsm-agent.exe` and run by the product-logs worker since step 5 (below); step 4 made the folders and
the SCM callbacks.

- **Opens** (`win/handles.rs`): a file below a read or deletion root is opened name by name with
  `NtCreateFile` relative to the previous folder's handle and `FILE_OPEN_REPARSE_POINT`; any reparse
  point on the way counts as a link and is never followed. Paths that name a file in more than one way
  are refused as text: alternate data streams, 8.3 names, a trailing dot or space, UNC, `\\?\`, `\\.\`,
  `..`, device names, drive-relative. Names compare without case, as NTFS does.
- **Survey** (`win/files.rs`): Vector's glob finds the names; identity is `FILE_ID_INFO` (volume + 128-bit
  id); size, times, link count and the fingerprint come from one handle. A name reached through a link
  under a read root turns deletion off for its whole source (Vector follows it, the agent does not):
  since 0.9.0 none of its files counts as delivered, so each goes only after its retention.
- **Delete** (`win/deletion.rs`): one handle with `DELETE | FILE_READ_DATA | FILE_READ_ATTRIBUTES |
  SYNCHRONIZE` sharing read only, so any writer (or another holder of `DELETE`) makes the open a
  sharing violation (kept), and while it is held nobody can rename the file out of the root (a rename
  needs `DELETE`; NTFS also refuses to rename a folder with an open file below it, checked by the tests);
  through it the same id, one link, the surveyed size and mtime, the age (the delivery-bound
  retention, ADR-0026 point 12 amendment 2026-12-07, since 0.9.0: a delivered file older than the
  quiet period, the policy's `minRetentionSecs`; an undelivered one, with `deleteUndelivered`, older
  than its retention, never less than the quiet period), the same fingerprint, no line of at least
  `max_line_bytes` (for a delivered file; one with such a line is undelivered), not read-only, and a
  final path (`GetFinalPathNameByHandleW`) under the deletion root's own final path; then
  `FileDispositionInfoEx` with `DELETE | POSIX_SEMANTICS`, so the name goes while Vector still holds
  its handle. No POSIX delete (before Windows 10 1709, not NTFS): the file is kept and the source says
  "deletion unsupported". Nothing is renamed, so there is no journal.
- **Writes** (`win/writes.rs`): a temp file in the target folder, `FlushFileBuffers`, then a POSIX
  rename through its handle (`FileRenameInfoEx`, replace + POSIX semantics, so a reader holding the old
  file open sharing delete does not stop it), falling back to `MoveFileExW(REPLACE_EXISTING |
  WRITE_THROUGH)`. Never moved from staging: a moved file keeps its old ACL. Vector's configuration
  is written in `incoming` (config's ACL, below) and then moved into `config` with the same rename,
  all files back to back, so Vector's `--watch-config` sees neither a temp file nor half a set (#2113;
  the portable algorithm in the Linux probe's `apply`). Windows has no flush of a folder's entries:
  the moves are not followed by one.
- **Validate** (`win/validate.rs`): `vector.exe validate --no-environment --resolve-secrets` with a
  restricted token (`DISABLE_MAX_PRIVILEGE`, low integrity), in a job object (kill on close, 512 MiB,
  no breakaway), with an empty environment and a 60 s timeout. Every validate takes the `local` folder
  too (`--config-dir`), as Vector loads it.
- **The local folder** (#2118 part 8, ADR-0026 point 15 as amended): each apply first judges
  `local`. It must be trusted: the folder, its component folders and its files not reparse points, no
  file with a second name (a hard link), owned by SYSTEM, the Administrators group or a member of it
  (on a client edition an administrator's new file is owned by his own account; membership as Authz
  computes it, nested groups included) or the agent's own account, and with no allow ACE that gives
  anyone else a write, delete or security right (`win/policy_file.rs` `check_entry`; the policy file
  itself keeps the stricter rule, group only). Membership is looked up only for an account SID
  (`S-1-5-21-…`, `S-1-12-…`), once per SID for the life of the agent process, since Authz may ask a
  domain controller and the check runs every pass: a verdict once reached stands until the agent
  restarts (an administrator demoted meanwhile stays trusted until then). A lookup that fails (a
  controller that does not answer) is not kept: the entry is not trusted that pass (`not trusted:
  <path>: membership of <SID> could not be checked: <error>`), and the next pass tries again. Each folder is judged before it is listed and each file
  before it is opened, and a file is opened without following a reparse point, so nothing behind a
  linked component folder is read; `--install` (`PrepareVectorState`) sets the read-zone DACL on the
  folder on every install and upgrade, not only when it creates it, and never walks into it (*State
  directory* above). A trusted folder is validated with the set the apply would reach: `local` is
  blamed only when that set validates without it and fails with it, so a local file reading a source
  HSM sends in the same configuration is not held. When `local` is what fails (not trusted, or Vector
  refuses it), the apply changes nothing (no file written, no reload, no restart: Vector keeps running
  its last good configuration, its own reload of a broken file refused), every change the server sent
  is refused as `held: the local Vector configuration is invalid: <why>` (`not trusted: <path>: its
  DACL lets someone other ...`, or Vector's first error line), and a change in the folder (a file
  added, removed or edited, its content checksum included, or its trust) makes the next pass apply
  again. If a narrowed policy has just stopped Vector for a file it no longer allows, a hold starts
  Vector again with what is left only when `local` is trusted (the hold is for a file of it that does
  not validate with the set the apply reaches) and Vector can load what is left with it. A folder that
  is not trusted or cannot be read never gets Vector started on it, even when it would load: Vector
  would run its content with the store's logins. Otherwise Vector stays stopped and the state says
  so. A configuration with no
  file is not held: Vector stops. The state goes to the server as the comment of `Product
  logs/Configuration` (`Local Vector config on this host: N files, valid. Not managed by HSM.` or `...,
  invalid: <error>. Not managed by HSM. Vector keeps its last good configuration; HSM's changes wait
  until it is fixed.`, `Vector is stopped` in place of the middle sentence when it is), and the sensor
  is Error while it is invalid. The portable code is the Linux probe's
  `apply/local.rs`; the two agents share it.
- **Service** (`win/service.rs`): `HsmVector` through the agent's SCM code (callbacks in
  `hsm_logs_host_t`); a service an administrator disabled is never started, stopped into manual or
  restarted. Reload: Vector has no `SIGHUP` on Windows, so the base file is rewritten (same bytes) for
  `--watch-config`; the `Applier` confirms it from `vector_reloaded_total` or restarts.
- **Policy file** (`win/policy_file.rs`, `%ProgramData%\HSM\logs-policy.json`): read only when it is a
  regular file with one name, not a reparse point, owned by SYSTEM or Administrators, and no other SID
  has write, append, delete, `WRITE_DAC` or `WRITE_OWNER` in its DACL; otherwise nothing is applied or
  deleted. Missing: the defaults (ship nothing).
- **Metrics** (`win/metrics.rs`): Vector's `file` sink writes `metrics\metrics-%Y%m%d%H.json` (UTC
  hours); a reading is fresh for 10 s, files older than 2 h are deleted.
- **Sensors**: the Linux table with Windows wording (`sensors::WINDOWS`); the golden
  `tests/contracts/product-logs/sensors.json` is rendered by Rust, and the agent's C++ checks its own
  table against it (step 4).
- **Tests**: `cargo test -p hsm-linux-probe-logs -p hsm-agent-logs-ffi` on Windows (CI:
  `product-logs-windows.yml`); with `HSM_VECTOR_BIN=<vector.exe>` and `--include-ignored`,
  `tests/windows_vector.rs` runs the real Vector for Windows, and `tests/bundled_vector.rs` (ADR-0026
  point 13) runs it over plain, CRLF, duplicate-first-line, too-short, `lines: 2`, header-skip and
  over-long files and requires every checkpoint to be one the agent predicts, at the file's size. The
  agent lanes (`agent-windows-build.yml`, `agent-release.yml`) run `bundled_vector.rs` and
  `windows_vector.rs` against the pinned `vector.exe` they fetch, and the library's ignored tests
  (on Windows the elevated policy-file case) on their elevated runner; without the binary the
  Vector tests fail, not skip. With the newline dropped
  from the checksum it fails with 8 mismatches. A junction in Vector's data folder is not a source
  (`checkpoints.rs`, Windows).

## Product logs: Vector's account and the folders' security (#2040, part W2 step 4)

ADR-0026 point 18 as amended 2026-12-05. `include/agent/vector_acl.hpp` (the descriptors as SDDL, pure),
`vector_state_acl.hpp` (applying them through handles, as the **State directory** above),
`vector_service.cpp` / `vector_service_win.cpp` (the account), `vector_logs_host.hpp` (the SCM callbacks).

**Account.** `HsmVector` runs as the virtual account `NT SERVICE\HsmVector` (SID `S-1-5-80-2248615491-
3012399216-2707963910-2726264947-1420143837`, `RtlCreateServiceSid`; no password, nothing to manage), with
`SERVICE_CONFIG_REQUIRED_PRIVILEGES_INFO` = `SeChangeNotifyPrivilege` only (the SCM strips every other
privilege from its token) and an **unrestricted** service SID type (needed for the virtual account; a
write-restricted SID is the experiment of the elevated smoke, not shipped). It may read the Application and
System Event Logs through their default channel DACLs, which give read to service logons (`SU`); Security
is not readable, and `eventLogChannels` is empty by default (the elevated end-to-end smoke, step 7 below,
runs an Application source as this account). A new service is created, then given the SID type, the privileges and
the account (`ChangeServiceConfigW`, no password); an update (`Reconfigure`) does the same, so a W1
LocalSystem Vector becomes `NT SERVICE\HsmVector` in place by the next `--install`.

**The state directory's zones.** Every folder below has a **protected** DACL with explicit inheritance
(`OICI`), owner Administrators; files and subfolders inside only inherit. `SY` = SYSTEM, `BA` =
Administrators, `VS` = `NT SERVICE\HsmVector`:

| Folder | DACL | Vector |
|---|---|---|
| `HSM` | `D:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)` | nothing (traverse only, through `SeChangeNotifyPrivilege`; `%ProgramData%` lets every account open it) |
| `HSM\vector` | + `(A;;0x1200a9;;;VS)`, on the folder itself, not inherited | read and execute of the folder: Vector expands `--config-dir` as a glob, which opens every folder on the way, and does not start without it (1067 in the first elevated CI run; modify or read and execute on this folder alone let it run, list and read attributes without the rest did not). It sees the names in the folder, nothing in `staging`, `handover` or `applied.json` |
| `config`, `local`, `incoming`, `shared` | + `(A;OICI;0x1200a9;;;VS)` | read and execute: the configuration; the administrator's own configuration (#2118 part 8: the folder only; the install never walks into it, and its entries keep what the administrator gave them, judged by the apply instead); where it is written before it is moved into `config` (#2113: a moved file keeps its ACL, so `incoming` has `config`'s); the logins (`shared\secrets.json`, the `file` secret backend) |
| `data`, `metrics` | + `(A;OICI;0x1301bf;;;VS)` | modify (no `WRITE_DAC`, `WRITE_OWNER`, delete of the folder itself): read positions, buffers, its internal metrics |
| `staging`, `handover`, `applied.json` | inherited SY + BA only | nothing: the candidate configuration and its logins before validation, the host configuration the agent fetched, what the last pass applied |

Missing zone folders are created with their DACL by every `--install`. In `data` and `metrics` an
entry owned by `VS` (Vector created it) and `VS`'s ACE are expected; anywhere else an entry `VS` owns,
or a grant to it, is judged like any other account's (refused). A file found where a zone folder
belongs is refused. The validate child (`win/validate.rs`) needs no grant of its own: it is the agent's
token (SYSTEM) restricted, so SYSTEM's ACE still applies, and a low-integrity process may read a file
whose label is the default (medium, no-write-up only) — proven with the real Vector, and refused once
`shared\secrets.json` gets a no-read-up label (`tests/windows_agent_state.rs`).

**`%ProgramData%\HSM\logs`**, the conventional root of product logs, created by `--install` (its own
DACL set again when present; nothing below it touched):

```
O:BA D:PAI (D;;0x4;;;VS) (A;OICI;FA;;;SY) (A;OICI;FA;;;BA) (A;;0x1200ad;;;AU) (A;OICIIO;FA;;;CO) (A;OICI;0x1200a9;;;VS)
```

- `(A;;0x1200ad;;;AU)`: Authenticated Users may list and traverse the root and **create subfolders**
  (`FILE_ADD_SUBDIRECTORY`), on the root only: no files in the root itself, nothing inherited.
- `(A;OICIIO;FA;;;CO)`: whoever creates a folder (CREATOR OWNER) gets full control of it and of what is
  below it; nobody else has any inheritable write, so an account cannot write into, delete or rename
  another account's folder or files.
- `(A;OICI;0x1200a9;;;VS)`: Vector reads everything below. `(D;;0x4;;;VS)`: the virtual account is an
  Authenticated User too, and must not create folders it would then own.
- SYSTEM and Administrators full; deletion of delivered files is the agent's (LocalSystem) job.
- `--install` sets the root's own DACL only (a handle that follows no link); folders created before
  keep what they inherited then.
- Read roots outside this folder are given an ACL only by `hsm-agent --allow-logs-folder <folder>`,
  run by the host's administrator from an elevated prompt (#2118 part 7; never by the service, never
  on the server's word). Vector expands each `include` as a glob, so the account must be able to open
  every folder on the path, not only the last one (a folder under a user profile is not reachable).

**`hsm-agent --allow-logs-folder <folder>`** (#2118 part 7; `include/agent/allow_logs_folder.hpp`,
`GrantVectorRead` and `ReplacePolicyFile` in `vector_state_acl.hpp`): the one action that allows a
folder of product logs on the host. Unelevated it says so and changes nothing (exit 1). Then:

1. The policy edit is the Rust core's (`hsm_logs_allow_read_root`, the one the Linux agent's
   `--allow-folder` makes; `aicontext/features/server/product-logs/feature.md` → *Allowing a folder*): a
   folder a listed root covers changes nothing ("already allowed"); a relative folder, an 8.3 name, a
   UNC path or the agent's own folders (`%ProgramData%\HSM\vector`, `%ProgramData%\HSM Agent`, and
   any folder above them) are refused.
2. Every folder of the way is opened itself (`FILE_FLAG_OPEN_REPARSE_POINT`) and checked before
   anything changes: a missing folder, a file or a junction / symbolic link / mount point refuses, and
   so does a folder whose resolved path (`GetFinalPathNameByHandle`) is not its own path in long names
   (a junction or substituted drive on the way, one put there after the command started included).
   The handles stay open until the end, and every ACE is set through its folder's handle, so nothing
   put in a folder's place meanwhile gets it.
3. `NT SERVICE\HsmVector` is added to the DACLs the folders have (nothing of theirs removed):
   `(A;OICI;0x1200a9;;;VS)` on the folder, set with `SetSecurityInfo` on its handle, which passes it on
   to what is already below (its protection kept as it was); `(A;;0x1000a0;;;VS)` (traverse, read
   attributes, synchronize: not list, so HsmVector sees no sibling's name) on each folder above it up
   to the drive's root, the drive's root excluded (Windows gives Users read of it). Bypass traverse
   checking is not enough there: Vector's glob reads the attributes of each named folder of the way,
   which needs read attributes on that folder or list on its parent (checked on this machine with the
   glob crate: a folder whose DACL and whose parent's give nothing stops it, read attributes alone
   lets it through). Set through the folder's handle (`SetKernelObjectSecurity` with `SE_DACL_AUTO_INHERIT_REQ`: its inherited ACEs
   kept, nothing below walked). A folder that already has the ACE is left alone and the output says so.
4. The policy file is replaced: written beside it as `logs-policy.json.allow.tmp` with its security
   (`PolicyFileSddl`), then moved over it (`MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH`); the
   existing file is checked as `WritePolicyFile` checks it. Vector's read is granted first, so
   `readRoots` never names a folder Vector cannot read. Nothing restarts: the worker reads the policy on
   every pass (30 s), and a changed policy applies the configuration again.

**`hsm-agent --allow-system-log`** (#2034, 0.11.0; `AllowSystemLog` in `allow_logs_folder.cpp`): the one action that
lets Vector read the computer's own log. Elevated only, like `--allow-logs-folder`; it takes no other argument and
nothing the server sends calls it. The Rust core's `hsm_logs_allow_system_log` adds the missing ones of `System` and
`Application` to `eventLogChannels` of `%ProgramData%\HSM\logs-policy.json`, every other key kept, and the file is
replaced as above; a policy that allows both already is not written ("already allowed; nothing to do"). No ACL is
set: `NT SERVICE\HsmVector` reads both channels with the rights Windows gives every service account (the elevated
smoke reads them as that account). Nothing restarts; the next pass applies the source. `Security` is never read.

**The computer's own log on Windows** (#2034, 0.11.0). The server sends it, for the agent's own product only, as a
`windows_event_log` source of `System` and `Application` marked `systemLog: true`; the shared crate checks that the
mark comes with exactly those channels and that `eventLogChannels` names both (`check_system_log_channels`). Until
the host's administrator runs the command, that source alone is refused with "the system log: Event Log channel
'System' is not in eventLogChannels of …": its sensor `Product logs/Sources/<id>` says `not applied` with that text and
status Ok, every other source is applied, and `Configuration` says "applied" (`FileOutcome::waits_for_system_log`; the
server shows it as a yellow wait). Any other refusal of it stays a problem. An administrator's own Event Log source
with the same channels has no mark, so its refusal is a problem as before. Vector reads a channel with one source
only, so the server leaves the computer's log out while another source of the product reads either channel
(`aicontext/features/server/product-logs/feature.md`). The stamp keeps the level, `channel`, `provider` and
`event_id`; the agent's own events (provider `HSMAgent`) are dropped while the module `agent` reads its file. The
elevated end-to-end smoke (step 5a, below) runs it on a real Event Log.

**`%ProgramData%\HSM\logs-policy.json`**, written by `--install` only when missing, from the Windows
defaults (`WindowsPolicyExample`: `sinkHosts` empty, `readRoots` and `deletionRoots` the conventional
root, `minRetentionSecs` 3600 (the quiet period; 86400 before 0.9.0, which an existing file keeps),
`deleteUndelivered` true, `eventLogChannels` empty), created with
`O:BA D:PAI(A;;FA;;;SY)(A;;FA;;;BA)(A;;FR;;;AU)`; an existing one keeps its content and gets that owner
and DACL again. A reparse point, a folder, a file with two names or one owned by anyone but SYSTEM or
Administrators is refused. `win/policy_file.rs` accepts it (checked with the descriptor the agent
builds and, elevated, with the file itself).

**Uninstall.** The service is deleted; `config`, `incoming`, `shared`, `staging`, `handover`, `metrics` and
`applied.json` are deleted; `data`, `HSM\logs` and the policy file stay. `VS`'s ACEs are taken back:
`data` becomes SY + BA only (and what Vector owned there is given to Administrators; walked while no
process runs as `VS`: the service is stopped and deleted first, and nobody else may write there), and the
logs root loses its `VS` ACEs through a handle that follows no link. **Nothing below the logs root is
walked**, at install or uninstall: it belongs to the accounts that created it, and a walk by name could
be redirected by a junction swapped in between two steps (Codex review of step 4). The inherited copies
of `VS`'s read ACE left below are inert: they name the SID of a deleted service, which no process holds
(only a service registered again under that name, by an administrator, would run with it, and the
install grants it that read anyway); the uninstall's output says so.

**SCM callbacks** (`MakeLogsHost`, for `hsm_logs_open`; called by the product-logs worker since step 5,
which wraps `start` and `restart` to prepare the state directory first, below):
`query_state` (a missing service is success with `exists` 0; a pending state counts as running),
`start` (refuses a missing or disabled service; waits up to 30 s for `SERVICE_RUNNING`, and a service
that stops again is a failure), `stop` (`StopAndWait`, 75 s), `set_start_type` (automatic or manual;
disabled is refused: that is an administrator's choice), `restart` (stop, then start and wait). They
never throw: every failure is a non-zero return with the reason in the caller's buffer, cut to fit.

**Tests.** `tests/vector_acl_tests.cpp` (`hsm_agent_vector_acl_tests`, 15 cases): every descriptor
compared as SDDL with the tables above; `ZoneOf`; the service SID; the policy example; Windows' own
`AccessCheck` over the logs root (an account creates a folder but no file in the root, owns what it
creates, cannot write another account's folder, Vector cannot create one; fail-first: an inheritable
`AU` write ACE lets one account write another's file); the zones applied as this account (fresh and in
place, `incoming` with `config`'s DACL and a file moved from it into `config` reading as one written
there, a Vector grant on `staging` refused, a file in `metrics`' place refused, the uninstall's release);
the logs root (junction refused; the release changes the root only: a folder, a file and a junction's
target below keep their descriptors byte for byte — with the earlier walk this failed) and the policy file (written once, content kept, hard link and folder
refused); the production entry point refused unelevated (1307); the callbacks against a fake SCM.
`hsm_agent_vector_tests` (35 cases) adds the account in the spec, the LocalSystem conversion and the
uninstall's deletions; its elevated case checks the zone descriptors and an HsmVector-owned file
accepted in `data`, refused in `staging`. `tests/product_logs_smoke.ps1` (with
`hsm_agent_vector_smoke_tool`, a scratch `%ProgramData%` and the service `HsmVectorSmoke`): unelevated,
the folders prepared as this account and `tests/windows_agent_state.rs` run over them (validate reads
`config` and `shared`, and not under a no-read-up label; the policy file is the defaults and passes
`policy_file.rs`); elevated, `sc qc` / `qprivs` / `qsidtype`, every descriptor, Vector as its account
copying a line from `HSM\logs` to `metrics` with a login from `shared`, the write-restricted experiment
(reported), and the uninstall leaving no `VS` ACE on `data` and the logs root and nothing below it changed; the agent's CI and
release lanes run both parts on their elevated runner (step 7). `tests/vector_service_smoke.ps1` (CI, elevated)
checks the account, privileges, SID type and zone grants of the real `HsmVector`.

## Product logs: the runtime (#2040, part W2 step 5)

`include/agent/product_logs.hpp`, `src/logs/product_logs.cpp` (the worker, the fetcher, the handover
write), `src/logs/product_logs_collector.cpp` (the collector side: the fetch, the sensors). With
`productLogs.enabled` (off by default, below) the agent does on Windows what the Linux agent's probe and
its root helper do between them, in one process:

- **Directive.** `log-configuration:<version>` (or `:none`) is recorded on the collector's thread (no
  I/O, one short lock); any other directive goes where it went before. Every request of the agent carries
  `X-Agent-Platform: windows` (also with product logs off: the header only names the platform), so the
  server composes the Windows configuration.
- **Fetch** (on the worker's own thread, mirroring `log_configuration.rs`): once the directive has held
  for 2 s, `GET /api/agent/log-configuration?platform=windows` through the collector
  (`hsm_collector_server_get`: its address, TLS settings, key, `X-Agent-Version`, `X-Agent-Platform`), at
  most 4 MiB, cancelled when the agent stops. The body is checked the way a pass reads it
  (`hsm_logs_host_configuration_version`) and must carry the wanted version; `none` is the empty
  configuration `{"version":"none"}`. On any failure what is in effect stays, and the fetch is tried again
  after 30 s, doubling to 10 min, or at once when another version comes. The server sends no ETag and the
  agent makes no conditional request; a 304 (a proxy's) counts only when the handover in place holds the
  wanted version. A problem is logged once per distinct reason (Error, so the Event Log has it) and its
  recovery once (Info).
- **Handover** (`WriteHandover`): `%ProgramData%\HSM\vector\handover\host-configuration.json` is written
  atomically: a stale temp file is deleted, never reused (so the new one gets the folder's inherited DACL),
  a new one is created (`CREATE_NEW`, write-through), flushed, then renamed over the file through its own
  handle with POSIX semantics (`FileRenameInfoEx`), so a reader holding the old file with delete sharing
  does not stop it; `MoveFileExW(REPLACE_EXISTING | WRITE_THROUGH)` where that is not supported. The folder
  must exist (made with its DACL by the install or the preparation below) and not be a reparse point.
- **Pass.** `hsm_logs_pass` (the shared crate: apply, survey, delete, Vector's state; time from
  `GetTickCount64`) runs at once on a new handover and every 30 s otherwise, with the delivery as JSON
  (wanted, handed over with its monotonic time, problem).
- **Sensors.** Every 60 s the latest status becomes the `Product logs/*` values (`hsm_logs_readings`)
  and is posted through the agent's collector. Each sensor is registered the first time it is posted, from
  the shared table (`hsm_logs_sensor_table`, the golden `tests/contracts/product-logs/sensors.json`: type,
  description, TTL, alerts); a path not in the table is refused; at most 100 `Sources/<id>` sensors (past
  the cap a new source gets none, logged once). A status older than 90 s is not posted (the passes are
  failing), so `Vector running` turns to Timeout. `Errors`, `Discarded events` and (0.9.0) `Undelivered
  files deleted` are the change of a
  total since a previous status: each reading is measured from the last status posted, except one whose
  post failed, which stays measured from its older status, so the next good post carries the failed
  interval's increments (rule 8; per sensor, as the collector posts). The Linux probe does the same
  (`Baselines` in `probe_only/product_logs.rs`). `Discarded events` leaves out the drops of the base
  file's own metric filter `hsm_metric_series` (the internal metrics the agent does not read; the same
  `metrics.rs` as on Linux).
- **Preparation while Vector is stopped.** `PrepareVectorState` (zones, `handover`, `HSM\logs`, the policy
  file) walks the state directory, so it runs only while HsmVector is stopped: when the worker starts and
  the service is stopped (or missing), and inside the `start` and `restart` callbacks right before Vector
  starts (`restart` becomes stop, prepare, start). With HsmVector running at the worker's start, the
  install's preparation is trusted. A preparation that fails blocks everything (nothing is fetched,
  written or applied into a directory declared unsafe) and is tried again every 30 s. Not covered: a start
  of HsmVector by someone else (an administrator) during the walk.
- **Isolation.** Nothing throws out of the worker: a failure of the library (an FFI error, a panic it
  caught) or of the agent's code is logged once per reason and the next step goes on; the library is
  opened again every 30 s until it opens. The worker starts once the collector has started and stops
  before the collector; its stop waits for a pass in progress.

**Build.** The library is Rust, linked into `hsm-agent.exe` (no second exe): the agent's CMake runs
`cargo build --locked --release -p hsm-agent-logs-ffi --target x86_64-pc-windows-msvc` with
`-Ctarget-feature=+crt-static` into `build/<agent>/cargo`, so the agent needs a Rust toolchain (msvc) on
the build machine and in CI (`agent-windows-build.yml` caches the registry and the target folder,
`agent-release.yml` builds clean). The exe stays self-contained (no CRT DLL); it grows from 2.1 MB to
5.4 MB (5.1 MB with LTO in the library, not enabled).

**Version:** agent 0.8.0 (the product-logs release). The native collector did not change. 0.9.0: the
delivery-bound retention (#2034, 2026-12-07): a delivered file goes after the quiet period, an
undelivered one after its retention, logged at Error by the agent (`product logs: deleted undelivered
…`, one line per file, from the status' `undeliveredDeleted`) and posted as `Product logs/Undelivered
files deleted`; `Undelivered bytes` and `Oldest undelivered` are Error with `survey incomplete, …`
while the survey cannot see every file. 0.9.1: rebuilt on the logs crate after the hidden-name decision
(ADR-0026 point 12, amended 2026-12-07: a Linux delete uses `.<name>.hsm-deleting` even when a
pattern matches it). The Windows delete renames nothing, so its behaviour does not change. 0.9.2:
rebuilt on the logs crate after the Linux "hidden name read by another source" advice changed to
one an operator can enter in HSM (an exclude mask ending in `*.hsm-deleting*`, relative to the
source's folder, or a narrower include); nothing changes on Windows. 0.9.3 (#2102): after an apply
that Vector runs, the read positions of a source that is gone (`data\src-<id>`, neither in effect,
nor in the configuration sent, nor in its `knownSources`: a source switched off keeps them; nothing
is removed when the server sends no `knownSources`, which it sends only to an agent of 0.9.3 or later)
are removed by the shared `Applier` (the Linux rules:
`linux-probe/feature.md` → *Read positions of a source that is gone*; never `buffer`, a link or a
journal cursor), so a file a source whose id changed read is no longer kept as read in several
sources; the agent logs each removal at Info (`product logs: removed the read positions src-<id>: …`,
from the status' `notes`), and a folder that cannot be removed (Vector still holding a file, for
one) is a pass problem, never a failed apply. Every later pass sweeps again with the configuration
in effect (Vector may write a dropped source's checkpoints after the reload), logging only what it
removes. 0.9.4 (#2101):
the shared crate reads, each pass, the errors Vector counts against each source
(`vector_component_errors_total{component_kind="source"}`, by error code; `reading_line_from_file`
left out, it is `line too long`): a source whose errors of one kind grew by 10 or more in one pass,
or in two passes in a row, is `error` for at least the 60 s posting period with `Vector reported <n>
read errors for it recently (<kind> x<n>, …); its own log names the file or the reason` (a single
routine error counts only in `Errors`; the rule is the Linux one, `linux-probe/feature.md` → *What
Vector does not read*), the status gets `notRead` and the problem `not read: <source>: <detail>`, and the
new sensor `Product logs/Not read` (Int, status Ok, the count with `<source>: <detail>; …` in the
comment; Instant alert > 0 hourly, warning icon) comes from the shared table and `hsm_logs_readings`
like the others (the C++ registers it from the table; no C++ change but the test). Windows has no
`docker_logs` source (the schema refuses it), so the Linux hold of a container Docker cannot read
(`linux-probe/feature.md` → *What Vector does not read*) does not apply; `file` and
`windows_event_log` errors do.

**Tests.** `tests/product_logs_tests.cpp` (`hsm_agent_logs_tests`, the real library linked):
the directive and its debounce, a failed fetch keeping what is in effect with the back-off, the 304 rule,
`none`; the fetch through a real collector against a loopback HTTP server (path, key, `X-Agent-Platform`,
`X-Agent-Version`, a 304, a body past 4 MiB refused); the handover write (a stale temp file not reused,
replaced under a reader sharing delete, kept when a holder does not share delete, a missing folder, a
junction refused); the delivery JSON the library reads; the table equal to the golden; the sensors
registered from it (alert, cap; `Not read` with its warning alert, 0.9.4); a failed post of `Errors` whose increments come with the next good post
while `Discarded events`, posted, is not repeated (fail-first: with the baseline moved on regardless, 2
instead of 7); the pass log names every undelivered file deleted, and every read-position folder removed (0.9.3); a whole run against a fake SCM and clock (open, prepare, fetch, handover,
passes, posts); a post in the step of a pass that took time, with every count kept (0.9.16); preparation only while Vector is stopped; disabled makes nothing; a library error
reported, not thrown. Fail-first: with the 304 accepted unconditionally, the stale temp file reused, no
debounce, or the plain `MoveFileExW` replace, the matching case fails. `agent_tests` adds
`agent_product_logs_config_is_off_by_default`. The agent with Vector and a server on a machine: the
elevated end-to-end smoke below.

0.9.5 (#2118): the shared crate takes `logFilesOnly` on a Windows `file` source (a product's module
folder) and then reads only `.log` and `.csv` files from it: a pattern that can name another file is
refused per file and reported `not applied` for that source (the Linux rule:
`linux-probe/feature.md` → *Module folders*); `readRoots` applies as before. No C++ change.

0.9.6 (#2118 part 3): the shared crate takes `startPattern` on a Windows `file` source and renders it
as Vector's `multiline` (`halt_before`, 1 s timeout), so a stack trace is one record; a pattern the
`regex` crate does not compile is refused per file before `vector validate`, which does not compile
it (`linux-probe/feature.md` → *Multi-line records*). `tests/bundled_vector.rs`
`a_start_pattern_makes_a_stack_trace_one_event` runs it against the fetched `vector.exe` in the
agent lanes. No C++ change.

0.9.7 (#2118 part 7): `hsm-agent --allow-logs-folder <folder>`, run elevated by the host's administrator, adds the folder to `readRoots` of `vector\policy.json` (through the shared crate's `hsm_logs_allow_read_root`) and grants `NT SERVICE\HsmVector` read of it, below; see *`hsm-agent --allow-logs-folder`* above.

0.9.8 (#2118 part 8): Vector also reads `%ProgramData%\HSM\vector\local\`, the host administrator's own configuration (a second `--config-dir`); `--install` gives it the read-zone ACL every time, and the shared crate holds HSM's changes while that folder is not trusted or does not validate (see *The local folder* above).

0.9.9 (#2118 part 4): a Windows `file` source may carry `host`, the computer that reported a
module's folder (the server composes one configuration for every Windows host of a product). The
shared crate's pass (`win::agent::WindowsAgent::pass`) takes the handed-over configuration through
`HostConfiguration::for_host(this_host_names())` before the apply, the deletion rule, the status and
the readings see it. This host's names, compared case-insensitively: `GetComputerNameExW` with
`ComputerNamePhysicalDnsHostname` (what Vector's `host` field and the agent's own computer name are)
and with `ComputerNamePhysicalNetBIOS` (what a .NET module's `Environment.MachineName` is, cut to 15
characters). A source marked with another name is left out silently (not refused, no state, the
pipeline's inputs of it removed without a prune note, its id added to `knownSources` so its read
positions stay); with no name readable every marked source is left out. The rules are the Linux
agent's: `linux-probe/feature.md` → *A module folder reported by a host*. An agent before 0.9.9
refuses the field as unknown and reports that file `not applied`. No C++ change. Tested by
`win::agent::tests::the_agent_applies_only_the_folders_marked_for_its_host` (fake Vector) and, with
the real `vector.exe`, `tests/windows_vector.rs` `vector_validates_only_this_hosts_folder` (in the
agent lanes) and `this_host_reads_only_its_own_folder_end_to_end` (delivery to a receiver; needs
`--features insecure-test-sinks`, run by hand).

0.9.10 (CI run 48289393927, the shared crate): a refusal Vector counts while the agent waits for its
reload, only of a configuration that did not load (`error_code=config_load`) while the files on disk
now validate with `local`, is no longer taken for the change's (Vector's own folder watch may have
reloaded an earlier state of `local`); the wait goes on for the reload of the change. A file rolled
back reports the version kept (the one in effect before), not an empty one. The rules are the Linux
agent's 0.18.10: `linux-probe/feature.md` → the reload confirmation. No C++ change.

0.9.11 (#2118 part 5b): a newer bundled native collector, which adds `hsm_collector_report_log_folder_with_kinds`. The agent does not call it; nothing else in the agent changes.

0.9.12 (#2118 part 6a, "one agent, many products"): the keys of other products this agent may serve.
`%ProgramData%\HSM Agent\product-keys.txt` (beside `config.json`, so under the same SYSTEM and
Administrators only DACL as the agent's own key) lists them, one per line. While product logs are on,
the worker checks each against the server (`GET /api/agent/key`, through a collector made for the check
with the agent's address, port and TLS settings and that key, never started; at most one key per worker
step) at start, hourly, 5 minutes after a check that got no answer and when the file changes (looked at
once a minute), and posts `Product logs/Other products` (`serves also: A, B`, then `; a key in <file>
line N: <problem>`; Error when there is a problem). Parsing, judgement and text are the shared Rust code's
(`hsm_logs_product_keys_parse` / `_report` / `_add`, the Linux agent's 0.18.12 too); `hsm_logs_free`
now overwrites a string before freeing it. `hsm-agent --add-product-key` (elevated) reads the key from
stdin, without echo on a console, applies the folder's DACL (refusing when it cannot), and replaces the
file through a temporary one in the same folder; a key already there changes nothing, the agent's own
key and anything that is not a key are refused. No key is ever logged, printed or posted
(`include/agent/product_keys.hpp`; the rules: `aicontext/features/server/product-logs/feature.md` →
*The keys of other products on the host*).

0.9.13 (#2118 part 6c): the shared helper library is the Linux agent's 0.18.13, which ships other
products on Linux. On Windows nothing changes: the agent applies its own configuration through the
same entry points, whose read-position sweep leaves every tagged folder (`<tag>-src-*`) untouched,
and fetches no other product's configuration yet (part 6c-2).

0.9.14 (#2118 part 6c-2): the agent ships the other products, as the Linux agent does. After every
check of the keys and every 60 s plus up to 15 s of jitter, a thread of its own (`OtherProducts`,
`include/agent/other_products.hpp`; never the product-logs worker, so a slow server holds up no pass or
post) fetches each served product's configuration with that product's key (`GET
/api/agent/log-configuration?platform=windows&as=additional`, through a collector made for the request
with the agent's address, port and TLS settings and never started; neither the agent's key nor its
headers are sent) and hands the answers to the shared Rust rounds (`hsm_logs_shipper_*`: the Linux
agent's `shipper`, with its rules for failures, renames, the restart, the redaction and the 4 MiB
limit), which write `additional-configurations.json` beside the own handover. The worker runs a pass as
soon as a round changed it; the pass applies the products beside the own configuration with the
Linux agent's rules (the shared `configure` step: refused alone, added back, held, swept with their
read positions), and `Product logs/Other products` says what became of each product, names only. The
agent's own files are tried first: a product that claims what Vector lets only one component have
(an Event Log channel the own configuration reads) is refused, never the own configuration. The
shared library is the Linux agent's 0.18.14.

0.9.15 (#2034, master merged into the product logs branch): the bundled native collector is 0.20.0. It is
master's 0.19.0, whose log folder report no longer holds back a registration (the agent reports no folder
itself), plus `hsm_collector_server_get`, the GET the agent already used. From master's 0.6.9: one `--update`
at a time on a machine, and a rollback that overwrites a failed binary it cannot move aside (both above).
The shared library is the Linux agent's 0.18.15.

0.9.16 (#2118): when the clock (`GetTickCount64`, which moves every 10 to 16 ms) moved on during a pass, the post of
the `Product logs` sensors in the same step was skipped, with `the last good pass is 18446744073709551 s old:
nothing is posted` in the agent's log, and the counts (`Errors`, `Discarded events`, `Undelivered files deleted`)
from the post before it to the next good one were lost. The age of the last good pass (over 90 s nothing is posted) and the periods of the passes and posts
are now measured between the starts of the worker's steps; the clock read after the pass is gone. A
`log-configuration` directive that arrives while a step is under way waits its 2 s like any other; before, that
step fetched it at once. The Linux agent has neither fault (its differences never go below zero), so it did not
change.

0.10.0 (#2118): the agent's own logs are shipped like a module's (next section). The bundled native collector is
0.21.0; the shared library is the Linux agent's 0.20.0.

0.11.0 (#2034): the computer's own log (`hsm-agent --allow-system-log` and *The computer's own log on Windows*,
above). The shared library is the Linux agent's 0.21.0. A server before 3.46.27 sends no such source.

## The agent's own logs (#2118, 0.10.0)

With `productLogs.enabled` the agent reports `%ProgramData%\HSM Agent\logs` as the folder of the module `agent`
of its own product, at every start (`ReportLogFolderFor`; the computer name is the one the product logs compare).
The server reads it through "HSM Agent template" (`aicontext/features/server/product-logs/feature.md`).

- **Allowed by default, for the own product only.** The folder is a read root whatever `logs-policy.json` says. A
  configuration of another product that reads it is refused on the host, also with wildcards from a folder above
  it that the host's administrator allowed.
  It is no deletion root: the agent rolls its log itself.
- **Vector's rights.** `NT SERVICE\HsmVector` may read `logs\` and pass through the data directory, nothing else.
  The account's SID is computed from the service name, so the rights are there before the service is.
- **The roll.** At 5 MB `hsm-agent.log` becomes `hsm-agent.1.log` (before 0.10.0 `hsm-agent.log.1`, a name `*.log`
  does not match, so the lines Vector had not read at a roll were lost). Vector knows the file by its content and
  goes on from its position. One rolled file is kept: a Vector stopped over two rolls loses the older lines. An old
  `hsm-agent.log.1` is removed at the first roll. When the file cannot be moved (another program holds it), the
  agent goes on appending to it and tries again after another 5 MB.
- **No loop.** The agent logs changes of the product logs, not amounts; Vector's own log is in another folder.

## Product logs: CI and the elevated end-to-end smoke (#2040, part W2 step 7)

The agent's lanes (`agent-windows-build.yml` per PR, `agent-release.yml` before a release) run on
GitHub's Windows runner, which is elevated. After ctest they run:

1. `cargo test -p hsm-linux-probe-logs` against the pinned `vector.exe`: `tests/bundled_vector.rs`
   (ADR-0026 point 13), `tests/windows_vector.rs` (the Windows golden applied by the `Applier`, the
   restricted `vector validate` refusing or taking a file), and the library's ignored tests (on
   Windows the elevated `win::policy_file` case);
2. the agent's service smoke and `tests/vector_service_smoke.ps1` (as before);
3. `tests/product_logs_smoke.ps1`, both parts (Vector's account and every folder descriptor through
   `hsm_agent_vector_smoke_tool`, service `HsmVectorSmoke`, scratch `%ProgramData%`);
4. `tests/product_logs_e2e_smoke.ps1`, the product logs end to end. The build lane runs it on the bundle
   it uploads (`staging`), the release lane on a bundle laid out the same way from its build. From 0.10.0 it also checks the agent's own
   log: the report of its folder, its lines in the store although the policy does not list the folder, and no right
   of Vector on `config.json`.

**The end-to-end smoke.** It refuses to run outside GitHub Actions (unless `-ThisMachineIsDisposable`) or
unelevated: it installs services, trusts a certificate machine-wide and deletes files.

- **Server and store: a stub, not the HSM server.** `tests/product_logs_e2e_stub.py` (Python standard
  library) is the agent's server over plain HTTP: it answers the collector's `/api/sensors/*` posts with
  the `X-Hsm-Directive: log-configuration:<version>` header, records the `Product logs/` values, and
  serves `GET /api/agent/log-configuration?platform=windows` (checking the key, `X-Agent-Platform`,
  `X-Agent-Version`). It is also the log store: VictoriaLogs' `/insert/jsonline` over HTTPS on
  `localhost` (IPv4 and IPv6), with a basic-auth write login, recording every line with its tenant.
  Its host configuration is the server's Windows golden (`host-configuration.windows.json`) with these
  changes: the sinks post to the stub with gzip (no zstd in Python's standard library); the
  `C:\Logs\Gateway` source is dropped; the conventional root's retention is one day; and the Event Log
  source comes only in the second version. Masking, parsing, routing, the guard and the stamps are the
  golden's. Why not the real server: on the runner it would need a build with the web front end, Kestrel
  TLS, a `LogStore` section of mode `Existing` with a write login file, and a product, key and
  Windows source created through the API. That is many minutes and parts that never ran together
  locally. The server's composition is covered by its own golden tests.
- **The certificate.** The smoke makes a CA and a `localhost` server certificate that the CA signs. The
  CA goes into `LocalMachine\Root` for the run and is removed afterwards. Vector for Windows trusts the system's root store (schannel), and a host
  configuration may carry no TLS settings.
- **Steps and assertions** (each failure names what was expected, then the diagnostics are printed:
  `sc` queries, the agent's log, the stub's records, the state directory without the logins, Vector's
  internal metrics, the SCM events):
  1. **A W1 install.** `HsmVector` is registered as LocalSystem (manual start, W1's command line), with
     Vector beside the exe and W1's protected state directory. The policy file names the stub's store
     and the Application and System channels. The bundle's `install-hsmagent-service.cmd` runs with
     `productLogs.enabled`, as an operator runs it (stdin empty, so `pause` returns).
  2. **Conversion and folders.** `sc qc` shows `NT SERVICE\HsmVector` and the command line, `sc qprivs`
     shows `SeChangeNotifyPrivilege` only, `sc qsidtype` shows unrestricted. Every folder's owner and
     DACL equal what `vector_acl.hpp` builds (state dir, `config`, `incoming`, `shared`, `data`, `metrics`,
     `staging`, `handover`, `HSM\logs`, the policy file), `HSM` is protected SY + BA, and the policy
     content is kept.
  3. **Fetch and apply.** The fetch came with `platform=windows`, `X-Agent-Platform`, `X-Agent-Version`
     and the key, and none was refused. `handover\host-configuration.json` and `applied.json` carry the
     version, the config files are written, and HsmVector is automatic and running.
  4. **Files under `HSM\logs\smoke-app\main\`.** Every line is in the store with module `smoke-app`
     and kind `main` (taken from the path), the golden's product, tenant `7:0` and the write login, and
     no carriage return. A read position at each file's size is seen in `checkpoints.json`.
     `delivered.log` (dated three days back) is deleted while the smoke holds a reader that shares
     delete: the name goes at once only with a POSIX delete. `held.log` (also old, with an open writer
     that writes nothing) is kept over two passes and deleted once the writer closes. `fresh.log`,
     delivered but within the quiet period (the smoke's policy sets `minRetentionSecs` 86400), is kept.
  5. **Sensors.** `Configuration` is `<version> applied`, `Vector running` is true, `Sources/src-root` is
     `ok`, and every path of the shared table is posted.
  6. **A second version with `source-events.json`.** It is fetched and applied, and HsmVector runs
     (reported: reloaded in place or restarted). An Application event written with `eventcreate` (one
     every 10 s until it arrives, since only new events are read and Windows refused a write once) reaches
     the store with module `windows` and kind `events`: Vector reads the Event Log as `NT SERVICE\HsmVector`.
  7. **Uninstall.** `uninstall-hsmagent-service.cmd` leaves no HSMAgent, no HsmVector and no Vector beside
     the exe. `HSM\logs`, the policy file and `data` stay, the logs root and `data` have no HsmVector ACE,
     and the module's folders (descriptors) and `fresh.log` (content) are unchanged.
  8. **The agent's log.** No `[ERROR]` line from this smoke's install to its uninstall; the lines are printed.
     None is expected: the stub answers everything the agent asks. Lines an earlier smoke of the job left in the
     same log (its agent ran against a dead address) are not looked at. A log without the start of this smoke's
     agent fails too.
- **Verified locally (unelevated)**: the stub against curl and a real Vector run as a user (TLS, basic
  auth, gzip, tenants). The smoke's certificate chain is verified by Vector with the CA given as
  `ca_file`; the CA itself is trusted through the machine's root store only on the runner. The stub's two host configurations are applied by the crate's `Applier` with the
  real `vector validate`. The rendered pipeline is run by Vector over a scratch conventional root and
  delivers the lines with the expected module, kind and product, the carriage return stripped, a
  password masked, the read position at the file's size, and an Application event. The script's helper
  functions were checked too. The services, the account, the ACLs, the deletion and the uninstall run
  only on the elevated runner.

## Logging

`AgentRuntime` installs a fan-out `SetLogger`: the **rolling file** sink takes every line
(`%ProgramData%\HSM Agent\logs\hsm-agent.log`, size-rolled to `hsm-agent.1.log`); the **Event Log** sink takes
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
- Windows-only tests of the update's core (#2026, same exe; 16 cases, `agent_apply_update_*`), through
  the `ServiceControl` seam of #1812: `ApplyStagedUpdate` runs on a temp directory with an install
  exe ("old") and a staged one ("new"), against a scripted service whose every answer the test sets
  and a hook into its health gate, for what happens on the machine meanwhile.
  The swap and the start on the new binary; nothing staged changes nothing (the service is neither
  stopped nor started); a service that does not stop is left as it is; a rename that fails starts the
  old binary again; a start that fails and a health gate that fails roll back with exit 2, the failed
  binary removed; the previous version gets up to three tries after a rollback, and when it never
  runs the exit code is 1 with what the service is doing then — "start it by hand" of one that is
  stopped, "still starting" of one that is; a service registered with another binary, or one
  that cannot be told, is refused before anything is touched; a new version that cannot be stopped is
  not reported as rolled back (1, "may still be running"); a failed binary that cannot be moved
  back to `hsm-agent.new.exe`, the name being held by another file meanwhile, is overwritten by the
  previous one and not reported as left behind; a service stopped before the update is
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
  `ERROR_ACCESS_DENIED`. The DACL is put back, and the right is had plainly again.) The CI
  runner's token has `SeDebugPrivilege` switched on from the start — its first run there skipped,
  the test's process being opened whatever the DACL said — so the test switches it off for its
  case, and back on after. With on and off swapped, the privilege never switched back,
  `switched()` answering yes whatever happened, a privilege the token lacks reported as switched,
  the plain open skipped and the error of a refused open lost, each fails unelevated. Not told
  apart unelevated: which error a refused retry answers. Read, not tested: what `ScmServiceControl`
  says when it cannot wait for the process or end it — that needs a running service this process
  may stop and a process it cannot open; the manual scenario below checks that the line is absent
  on a machine where all can be had.
- Windows-only test of one `--update` at a time (#2033, the PR's eleventh review: nothing kept two
  apart between the stop and the swap): `agent_update_one_update_at_a_time`. A second `UpdateLock`
  taken while one lives is `HeldByAnother`; let go of, it is `Taken` again, and nothing is left at
  the name — the file is deleted as its handle closes. A lock whose directory is not there is
  `NotTaken` with the open's error — not `HeldByAnother`, which would be read as another
  `--update` running.
- **CI build lane (W8):** `.github/workflows/agent-windows-build.yml` — windows-latest, vcpkg curl,
  configures + builds `src/agent` Release with warnings-as-errors, runs the agent's `ctest` (the whole
  suite, the Windows-only tests of this section included), and uploads
  the bundle payload (`hsm-agent.exe` + `config.json` template + `install-hsmagent-service.cmd`/`uninstall-hsmagent-service.cmd`) as an
  artifact.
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
- **Product logs runtime (#2040, W2 step 5):** `hsm_agent_logs_tests`, 14 cases, listed in its section
  above.
- **Product logs end to end (#2040, W2 step 7):** the CI and release lanes run the real-Vector cargo
  tests, `tests/product_logs_smoke.ps1` and `tests/product_logs_e2e_smoke.ps1` on the elevated runner;
  see "Product logs: CI and the elevated end-to-end smoke".
- **Product logs (#2040):** `tests/vector_tests.cpp` (`hsm_agent_vector_tests`, 35 cases; the step-4
  cases are listed in its section above, with `hsm_agent_vector_acl_tests`): the lifecycle against a fake SCM that enforces the
  documented access rights and can "kill" the install after any call (fresh install registers without
  starting; Reconfigure opens with `SERVICE_START`; an update saves the record, disables the service
  and clears its failure actions before the stop, so nothing can start it during the swap, replaces
  after the stop, then restores spec, start type and running state and deletes the record, keeping
  config and data; a stopped manual service stays stopped, a stopped automatic one is started, a
  running one an administrator disabled is stopped and stays disabled, not started; an
  install killed after the disable is finished by the next one, which restores automatic and starts;
  an unsafe state dir leaves the service stopped and disabled with the record kept; a failed stop or
  reconfigure restores everything; an interrupted swap keeps `vector.old` and is undone even when the
  bundle has no Vector; no Vector in the bundle is otherwise a no-op; uninstall removes all but data,
  `vector.old` and `vector.new` included, twice, and deletes the folder the service ran from, never a
  bundle's copy; the state dir comes from the known folder, not the environment); the swap's renames
  against scripted errors and a virtual clock (access denied and a sharing violation waited out with
  100 ms doubling; a lasting lock fails after eight attempts over 10 s with the time in the error and
  the installed Vector intact, a failed move in moved back; any other error tried once) and against a
  real handle (`vector.exe` held open without `FILE_SHARE_DELETE`, closed on the first failed rename); `StopAndWait`
  against a fake port with a virtual clock (pending states and 1061 waited out; a process that cannot
  be opened polled until gone, or reported with the open error); the state directory, run as the
  default owner of the test process standing in for Administrators (a root owned by another account is refused; a junction
  at the root, the state dir, `config` or deep in `data` is refused and its target untouched; an entry
  owned by another account is refused; a hard-linked file is refused; add-only rights for others are
  rebuilt into new folders with the files' identities kept, a handle on `vector` left on the old
  object, a handle inside refusing with nothing changed; delete, security or file-write rights for
  others, and any on `HSM`, are refused; an entry deleted or delete-pending mid-walk is skipped while a
  real access denial is an error; what is created after a fresh, in-place or rebuilt hardening inherits
  the ACEs and every DACL is marked auto-inherited; elevated only, skipped otherwise: owner and DACLs exactly as
  described, explicit ACEs gone, a rebuild under Administrators). The fingerprint and checkpoints
  against the real pinned `vector.exe` are the Rust crate's `tests/bundled_vector.rs`, which the CI and
  release lanes run (see the Windows layer's **Tests**). `tests/vector_service_smoke.ps1` (CI and release, elevated runner only) registers the
  service from the fetched folder, checks `sc qc` (`NT SERVICE\HsmVector`) / `sc qprivs` / `sc qsidtype` /
  `sc qfailure` / the owner and ACL of `HSM`, the state dir, `config` and `data` (HsmVector's grants),
  `HSM\logs` and the policy file, starts it with a minimal configuration, updates it while running (start type,
  failure actions, the secured state dir and the deleted suspension record checked), and uninstalls it
  (no HsmVector ACE left on `data` and `HSM\logs`).
- **Manual scenario of the update's service path (#2026, #2033):** `scripts/agent-update-smoke.ps1`,
  by hand, from an elevated PowerShell on a machine with the build installed and a test server (one
  that no other agent uses) offering a newer version. The seam tests decide; this runs the real SCM:
  `ScmServiceControl`, the stop, the gate and the rollback against a real `HSMAgent` service. The
  server answers `GET /api/agent/version` and `GET /api/agent/exe` from `wwwroot/agent/hsm-agent.exe`
  and `version.txt`, read at every request, so staging is replacing two files.
  - `-Scenario Update -NewExe <the staged file>`: exit 0, the installed binary byte-identical to the
    staged one (SHA-256), the service as it was before — running, or stopped again after the gate.
    `hsm-agent.old.exe` stays until the next start of the service. In either scenario nothing in
    the command's output says that it could not wait for the service's process to exit: on a
    machine whose administrator is granted neither right to the service's process nor
    `SeDebugPrivilege`, that line is what to look for.
  - `-Scenario Rollback`: the server stages a program that is no service (`whoami.exe` will do) as a
    newer version. Exit 2, the previous binary back by its SHA-256, the failed one gone, and the
    service as it was before.
  Each run first sees that a copy of the exe is refused and that `--check-update` answers 10, then
  reports, never repairs. Not covered by either: `ScmServiceControl` itself (the wait for the process
  to exit, the end of a process hung in `START_PENDING`), the outcomes that end in exit 1 after the
  swap against a real service, and the two refusals before the download (a service registered with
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
