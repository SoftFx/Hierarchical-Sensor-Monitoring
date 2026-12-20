# HSM Agent

An always-on, CLR-free Windows service that hosts the native collector
([`src/native/collector`](../native/collector)) and streams this computer's metrics (CPU, RAM,
disks, network, and the collector's own self-sensors) to an HSM server.

It is a *probe*: drop it on a machine, it installs as an auto-start service, connects with a
per-product access key, and reports — **with zero client-side configuration**. The single signed
`hsm-agent.exe` is byte-identical across every download; only the bundled `config.json` differs
(server address + key). Part of epic
[#1167](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/issues/1167).

> Status: foundation (W1–W3 + logging) + the W8 build/packaging lane (CI artifact, install scripts,
> [docs](../../docs/hsm-agent.md)). The server-side per-product config download (W6/W7) and full E2E CI
> (W9) land in follow-up PRs. The first version ships the standard host sensors only — no plugin system.

## What it monitors

With a minimal config it registers and streams the standard host catalog via
`AddAllComputerSensors()` + `AddAllModuleSensors()`, with live values read through the Windows
PDH/Win32 metric sources (`InstallWindowsMetricSources()`). Computer sensors appear in the server
tree under `<computer>/.computer/...` for the product the access key belongs to.

Optionally (`topCpu.enabled` in the config) it also posts **top processes by CPU** every minute —
per-exe-name `Top CPU processes/<exe>` Double sensors for the busiest apps (issue #1175). See the
[config reference](../../docs/hsm-agent.md#configuration-reference).

## Build

The agent links the in-tree collector with the libcurl HTTP transport, so a vcpkg toolchain (for
curl) is required for the `hsm-agent` executable.

On Windows the build is **statically linked** (`x64-windows-static` triplet + static CRT, forced by
`src/agent/CMakeLists.txt`): the downloadable bundle ships a single self-contained `hsm-agent.exe`
that runs on a clean machine with no libcurl/zlib DLLs or VC++ redistributable (curl uses Schannel,
so no OpenSSL). Don't pass `-DVCPKG_TARGET_TRIPLET` unless you intend to override this.

```sh
cmake -S src/agent -B src/agent/build/debug \
      -DCMAKE_TOOLCHAIN_FILE=<vcpkg>/scripts/buildsystems/vcpkg.cmake \
      -DCMAKE_BUILD_TYPE=Debug -DHSM_AGENT_WERROR=ON -DHSM_COLLECTOR_WERROR=ON
cmake --build src/agent/build/debug
ctest --test-dir src/agent/build/debug --output-on-failure   # config parser unit tests
```

The portable config parser (`hsm_agent_config`) and its unit tests build on every platform without
curl; only the `hsm-agent` executable is Windows + HTTP gated.

**Vector (product logs, #2040).** The agent ships the Vector release pinned in
[`src/vector/vector.pin`](../vector/vector.pin). The agent reads Vector's fingerprint and checkpoints
through the shared Rust layer linked into the exe (`src/probe-linux/hsm-linux-probe-logs`). Fetch the
pinned Vector (SHA-256 checked, any other refused) and run that layer's test against that very binary,
as the CI and release lanes do (ADR-0026 point 13):

```powershell
pwsh src/agent/packaging/fetch-vector.ps1 $env:TEMP\hsm-vector   # last line: the vector folder
cd src/probe-linux
$env:HSM_VECTOR_BIN = "<that folder>\bin\vector.exe"
cargo test --locked -p hsm-linux-probe-logs --test bundled_vector -- --include-ignored
```

Copy the fetched folder to `packaging\vector\` (git-ignored) to make `packaging\` a bundle with Vector.
On a deep checkout path vcpkg's nested build folders can exceed `MAX_PATH`; use a short build folder.

## Run

```
hsm-agent --console               run in the foreground (Ctrl-C to stop) — debugging
hsm-agent --install               register the auto-start service (Administrator)
hsm-agent --install --vector-from <dir>
                                  also install or update the agent's Vector from <dir> (service
                                  HsmVector, manual start, not started; #2040)
hsm-agent --uninstall             stop + remove the service and the agent's Vector; Vector's data
                                  in %ProgramData%\HSM\vector\data stays (Administrator)
hsm-agent --allow-logs-folder <folder>
                                  allow the agent's Vector to read <folder> (product logs, #2118;
                                  Administrator): adds it to readRoots of
                                  %ProgramData%\HSM\logs-policy.json and grants NT SERVICE\HsmVector
                                  read of it (and pass-through, not listing, of the
                                  folders above it); idempotent
hsm-agent --add-product-key       add the access key of another product this agent may serve to
                                  %ProgramData%\HSM Agent\product-keys.txt (#2118 part 6a;
                                  Administrator); the key is read from stdin, never argv
hsm-agent --check-update          print the installed version and the server's (Administrator)
hsm-agent --update                install the version the server offers when it is newer
                                  (--allow-downgrade: also an older one; --allow-untrusted: a
                                  server certificate that is not trusted) (Administrator)
hsm-agent --config <path>         override the config location
(no arguments)                    service mode — used by the Windows SCM
```

`--allow-logs-folder` is the one manual step by which a host's administrator allows a folder of
product logs (the server never does it, and never sees the list). A folder a listed root already
covers changes nothing, so allowing a parent folder covers the modules that appear under it later.
It refuses, changing nothing, a relative or missing folder, a junction or link on the way, an 8.3
short name and the agent's own folders. The agent reads the policy again within 30 s: nothing to
restart. Details: `aicontext/features/agent/feature.md` → *Vector's account and the folders' security*.

The agent does not update itself: an administrator runs `--check-update` or `--update` on the machine,
as the installed exe (a copy is refused) (#2026; both need the installed service; exit codes in
[docs/hsm-agent.md](../../docs/hsm-agent.md#update)).

Install drops the service `HSMAgent` as **Automatic (Delayed)** with crash auto-restart, and
registers the `HSMAgent` Event Log source. Logs go to the Windows **Application** Event Log
(errors) and to `%ProgramData%\HSM Agent\logs\hsm-agent.log` (everything; at 5 MB it
is rolled to `hsm-agent.1.log`, one rolled file is kept). With `productLogs.enabled` this folder is
shipped to the product's logs as the module `agent`.

## Configuration

Default location: `%ProgramData%\HSM Agent\config.json` (see
[`config.template.json`](config.template.json)).

| Field | Default | Meaning |
|-------|---------|---------|
| `server.address` | — (required) | HSM Sensor API base URL |
| `server.port` | `443` | HSM server port |
| `server.accessKey` | — (required) | per-product access key |
| `server.allowUntrustedCertificate` | `false` | accept a self-signed server cert (not by `--update`: it needs `--allow-untrusted`) |
| `server.transport` | `"session"` | `"session"` (the default since 0.6.0): one WebSocket to the server's collector session endpoint, nothing over the HTTP routes and no fallback to them; values, files and server directives all travel on it. Needs HSMServer 3.43.0 or later. `"http"`: a request per batch, for an older server or a proxy that does not pass WebSockets. Any other value refuses to start. |
| `identity.computerName` | `"auto"` | `"auto"`/blank → the machine host name |
| `identity.module` | `"HSM Agent"` | module segment for module sensors |
| `sensors.computer` | `true` | umbrella host bundle (CPU/RAM/disks/network/OS) |
| `sensors.system` / `disk` / `network` | `true` | finer subsets, used **only when `computer` is `false`** |
| `sensors.module` | `true` | collector self-sensors (alive / version / queue) |
| `sensors.process` | `false` | per-process sensors (opt-in) |
| `periods.collectMs` | collector default (15000) | package collect period |

Blank/missing `address` or `accessKey`, or an out-of-range `port`, make the agent refuse to start
(the error is logged to the Event Log and the file log).

> Note: in HTTP mode the collector's `SentCount()` stays 0 (it counts the in-memory recorder only) —
> verify delivery via the server history API (`POST /api/sensors/history`), not `SentCount`.
