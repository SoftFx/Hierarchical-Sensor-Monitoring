# HSM Agent

The **HSM Agent** is an always-on, CLR-free Windows service that monitors a computer (CPU, RAM, disks,
network) and streams the metrics to an HSM server. Drop it on a machine, it installs as an auto-start
service, connects with a per-product access key, and reports — **with zero configuration**.

It is a separate product built on top of the native collector (`src/native/collector`); the agent only
hosts it. The single signed `hsm-agent.exe` is identical across every download — all per-install data
(server address + key) lives in a separate `config.json`. Part of epic
[#1167](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/issues/1167).

## Install — one click from the server (recommended)

1. In the HSM web UI (admin), open a product's **access keys** view and click **Download agent**.
2. The download is a zip with `hsm-agent.exe`, a `config.json` already filled with this server's address
   and the product's access key, and `install.cmd` / `uninstall.cmd`.
3. On the target machine, unzip and run **`install.cmd`** (it self-elevates). Done — the `HSMAgent`
   service is installed (Automatic, Delayed), started, and connected. No questions asked.

> The server only generates and serves the zip. The actual install is the C++ exe's own `--install`;
> there is no .NET runtime requirement and no MSI/C# installer on the client.

**The release signature (from 0.6.8, #2117).** The zip carries `hsm-agent.exe.sig` too, and
`install.cmd` runs the agent for the first time only after it checked that signature against the key
that comes with the zip. Without a valid one it installs nothing. That script, the verifier and the key
come from the server like the rest of the zip, so a server that was taken over could hand out its own:
to be sure of the files, check them yourself first with a copy of `keys/verify-release.ps1` and
`keys/hsm-release-1.pub.pem` from the repository — `README.txt` in the zip has the command. Exit code 0
is a release; anything else: install nothing from that folder.

For the download button to bake in the right URL, set the **Agent connection URL** under
*Configuration → Agent* (the externally-reachable Sensor-API base, e.g. `https://hsm.company.com`).
Behind Docker/NAT the server cannot infer this. When blank, it falls back to the request host and its
port — 443 when the host carries none; the retired 44330/44333 ports are never written into a bundle.
Use a scheme + host (+ optional port) only — a **path prefix is not
supported** (a reverse proxy must expose the Sensor API at the host root, not under a sub-path), and the
prefix is dropped rather than baked into a config that would not connect.

## Install — manual

From the build artifact (or any copy of the exe). `install.cmd` of a build from source finds no
signature: sign the exe with the test key (`keys/README.md`, "Builds made from source"), or set
`HSM_AGENT_ALLOW_UNSIGNED=1` before running it, which skips the check.

1. Edit `config.json` — set at least `server.address` and `server.accessKey` (see the reference below).
2. Run `install.cmd` (elevated), or directly:
   ```
   hsm-agent.exe --install      :: register the auto-start service (Administrator)
   sc start HSMAgent
   ```

`--install` copies nothing on its own — place `hsm-agent.exe` where you want it and put `config.json`
at `%ProgramData%\HSM Agent\config.json` (the default location). The bundled `install.cmd` does both.

## Run modes

```
hsm-agent --console            run in the foreground (Ctrl-C to stop) — debugging
hsm-agent --install            register the auto-start service (Administrator)
hsm-agent --uninstall          stop + remove the service (Administrator)
hsm-agent --check-update       print the installed version and the server's (Administrator; see "Update")
hsm-agent --update             install the version the server offers (Administrator; see "Update")
hsm-agent --config <path>      use a config file other than the default
hsm-agent --version            print the version and the release key the agent trusts
(no arguments)                 service mode — used by the Windows SCM
```

## Uninstall

Run **`uninstall.cmd`** (self-elevating), or `hsm-agent.exe --uninstall`. This stops and deletes the
`HSMAgent` service and removes the Event Log source. The `%ProgramData%\HSM Agent` data/log folder is
left in place.

## Update

The agent does not update itself and cannot be made to: the server only serves the binary. An
administrator updates a machine, from an **Administrator** prompt on it (over SSH, RDP, PowerShell
Remoting or an orchestrator):

```
"%ProgramFiles%\HSM Agent\hsm-agent.exe" --check-update
"%ProgramFiles%\HSM Agent\hsm-agent.exe" --update
```

Run them **as the installed exe**: the binary the `HSMAgent` service is registered with, wherever
the agent is installed (the default folder is shown above). Run from another copy (one taken from a
downloaded archive), each exits with 1 and names that exe: it would compare that copy's version
instead of the installed agent's, and a copy cannot replace the binary the service runs.

- **`--check-update`** prints the installed version and the one the server offers, and changes nothing
  — a fleet can be inventoried with it.
- **`--update`** downloads the version the server offers when it is newer, checks that it is a
  release (next point), stops the service, replaces the installed exe, starts the service again and
  waits up to 30 s until it is running (its health gate). If the new version does not come up, it is
  stopped — one that hangs while starting is ended — and the previous one is put back and started.
  The service is left as it was: running when it ran, stopped again when it had been stopped (the
  gate has to start it for a moment). A disabled
  service is refused. Waiting for the service's process to exit and ending a hung one take the
  rights the administrator's token has to a process that runs as SYSTEM; where it has none,
  `SeDebugPrivilege` is switched on for that call alone. With neither — a token a policy stripped
  of that privilege — the command says so: the update goes on without the wait, and a version that
  hangs is left running (exit 1). `--config <path>` selects the config as in every mode;
  the service itself keeps reading `%ProgramData%\HSM Agent\config.json`.
- **`--update` installs nothing that is not a release.** Every agent release carries a signature
  made with a private key that is in no HSM server (#2117). The server hands out the binary, its
  SHA-256 and that signature together, so it cannot pass off a program of its own: after the
  SHA-256, the binary's signature is checked against the release key this agent was built with. One
  without a valid signature — none served, one of another key, a binary changed after it was signed —
  is refused: exit 1, nothing is changed, and the service is not even stopped. `--version` names the
  key the agent trusts. A server that stages no `hsm-agent.exe.sig` (one of a version before this
  check) offers no signature: `--check-update` says that `--update` would refuse.
- The same version is "already up to date". An **older** version is installed only with
  `--update --allow-downgrade` (to take back a bad release: point the server at the older agent release
  first), and never one older than 0.6.8, the first version that checks the signature: one that old
  installs whatever its server serves, so it is not gone back to from a server — the install script
  of that release does it. The agent gone back to has the self-update again, and this version may have
  rewritten `config.json` without its `update` section, so 0.6.7 updates itself as if the switch
  was never set: set `"update": { "enabled": false }` again on a machine where it was off. (Not
  on a server whose certificate the config does not trust: 0.6.7 never updated itself there.
  0.6.6 and earlier cannot read the manifest of a server without self-update, see below.)
- **`--update` verifies the server's certificate.** For a self-signed one add `--allow-untrusted`. The
  update then says that the connection proves nothing about the server: the binary is checked by its
  SHA-256, which came over the same connection, and by its release signature, which the server cannot
  make. `--check-update` and the sensor data are not affected. The flag has no effect when the config
  does not allow untrusted certificates; the command says so. Every request goes over TLS; an `http://`
  server address too, as the agent always sends it.

Exit codes, so that a script can tell the outcomes apart:

| Code | `--check-update` | `--update` |
|---|---|---|
| 0 | up to date | updated, or already up to date |
| 10 | the server offers a newer version | — |
| 11 | the server offers an older version (one older than 0.6.8 too) | older version: `--allow-downgrade` is needed; one older than 0.6.8 is refused with 1, whatever the flags |
| 1 | error | error, nothing was changed; or the machine is not as it was, and the message says what is left: the previous version could not be put back or started again, or the new one would not stop for the rollback |
| 2 | — | the new version did not pass the health gate (it did not start, or did not reach RUNNING within 30 s), was rolled back; the previous version runs again |

A misspelt argument exits with 1 when `--update` was asked for, so that a script never reads a typo
as an outcome of the update. Two different mode flags in one command (`--check-update --update`) exit
with 1 too: one mode per command, where the last one used to win.

The other way to update is to download a fresh archive and run its install script again; that is also
the way for an agent older than 0.6.8, which has no `--update`. An agent of 0.6.7 still updates itself
once it finds a newer version on the server, at its daily check, and 0.6.8 is its last such update —
except one whose config accepts an untrusted server certificate: the self-update never ran there. An
agent up to 0.6.6 cannot read the version manifest of a server without self-update (#2026: it has no
`updateEnabled`, which those versions require) and stops updating itself there: update it from the
previous server first, or with the install script.

## Configuration reference

Default location `%ProgramData%\HSM Agent\config.json`. Only `server.address` and `server.accessKey`
are required; everything else has a default.

| Field | Default | Meaning |
|-------|---------|---------|
| `server.address` | — (required) | HSM Sensor API base URL, e.g. `https://hsm.company.com` |
| `server.port` | `443` | HSM server port (one port for everything since #1590; see "Retired ports" below for 44330/44333). A port written into `server.address` is ignored, for the data and for `--update` alike |
| `server.accessKey` | — (required) | per-product access key (GUID) |
| `server.allowUntrustedCertificate` | `false` | accept a self-signed server certificate (not by `--update`: see [Update](#update)) |
| `server.transport` | `"session"` | `"session"` (the default since 0.6.0): one WebSocket to the server's collector session endpoint, nothing over the HTTP routes and no fallback to them; values, files and server directives all travel on it. Needs HSMServer 3.43.0 or later. `"http"`: a request per batch, for an older server or a proxy that does not pass WebSockets. Any other value refuses to start. |
| `identity.computerName` | `"auto"` | `"auto"`/blank → the machine host name |
| `identity.module` | `"HSM Agent"` | module segment for module sensors |
| `sensors.computer` | `true` | umbrella host bundle (CPU/RAM/disks/network/OS info) |
| `sensors.system` / `disk` / `network` | `true` | finer subsets, used **only when `computer` is `false`** |
| `sensors.module` | `true` | collector self-sensors (alive / version / queue) |
| `sensors.process` | `false` | per-process sensors (opt-in) |
| `periods.collectMs` | `15000` | package collect period (ms) |
| `topCpu.enabled` | `false` | opt-in: periodic "top processes by CPU" sensors |
| `topCpu.periodMs` | `60000` | how often to sample + post the top list (ms) |
| `topCpu.minPercent` | `1.0` | skip processes below this %CPU (of the whole machine) |
| `topCpu.count` | `10` | how many of the busiest exe names to post per tick |
| `productVersion` | `"1.0.0.0"` | version reported by module sensors |

`--update` works in the folder the service's `hsm-agent.exe` is in, wherever the agent is
installed. If a new version does not pass its health gate, the previous one is put back and the
service is started again on it.

When `topCpu.enabled` is `true`, every `periodMs` the agent samples CPU usage of all processes,
aggregates by **executable name** (all `chrome.exe` instances summed), and posts the CPU% of the
busiest `count` names (that are also `>= minPercent`) to `Top CPU processes/<exe name>` Double sensors.
A name that isn't in the top list that tick gets no value — leaving a natural gap in its graph.

> Note: a sensor is created the first time an exe name reaches the top list and kept afterwards, so on a
> long-lived, busy host the number of `Top CPU processes/*` sensors grows with the number of distinct
> programs that have ever been busy. Raise `minPercent` to limit churn from short-lived spikes.

Blank/missing `address` or `accessKey`, or an out-of-range `port`, make the agent refuse to start (the
reason is logged to the Event Log and the file log).

## Retired ports 44330 / 44333

HSM servers used to answer on two ports: 44330 (Sensor API) and 44333 (Web UI). Since #1590 everything is
on **443**, and the server stack no longer publishes the old ports at all (**breaking change**, #1696).
An agent whose `config.json` still says `"port": 44330` cannot connect once the server's compose files
are upgraded, and the server cannot see a connection that never arrives.

- **Agent 0.5.50 and later** handles it. At every start it logs that `server.port` is a retired port.
  When that port stops answering and an HSM server answers on 443 (confirmed by a second check a
  minute later; a server from this release on, which marks its `testConnection` answer, so that some
  other service on 443 cannot take the agent by accident; the marker is not authentication), the
  service rewrites `config.json` to `"port": 443`,
  logs the move and restarts itself — no operator action. If neither port answers, or 443 answers but
  not as an HSM server of this release or later, it logs an error every hour and changes nothing. If
  `config.json` was edited after the agent started, the agent leaves the file alone and asks for a
  restart. A `--console` run only reports what to change.
- **Older agents** only log `Could not connect to server`. Set `"port": 443` under `"server"` in
  `%ProgramData%\HSM Agent\config.json` and restart the service (`sc stop HSMAgent`, then
  `sc start HSMAgent`), or reinstall from a freshly downloaded bundle.
- **To let older agents update themselves first** (agents up to 0.6.7, which still update themselves
  from a server that permits it): upgrade the server image to one that ships agent 0.5.50 or later
  **and still has agent self-update** — a release earlier than the one that removed it, #2026 — while
  the old ports still answer, wait until the agents report the new version (`.module/Version`), and
  only then replace the server's compose files. On a server without self-update, update the agents by
  hand first: `--update` from agent 0.6.8 on (see "Update"), the install script again for older ones.
- A server that itself listens on 44330 (no proxy, `Kestrel.Port` set to it) keeps working: the agent
  leaves a retired port alone for as long as it answers.

## Where the data lands

Computer sensors appear in the server tree under `<computer>/.computer/...` for the product the access
key belongs to (note the literal `.computer` segment). Verify via the server UI or the history API
(`POST /api/sensors/history`).

## Troubleshooting

- **Logs.** Errors go to the Windows **Application Event Log** (source `HSMAgent`); everything goes to
  `%ProgramData%\HSM Agent\logs\hsm-agent.log` (rolled to `.log.1`).
- **Service state.** `sc query HSMAgent` should show `RUNNING` with `START_TYPE` Auto. On a crash the
  service auto-restarts (failure-actions) after a minute.
- **"Cannot connect to server".** Check `server.address`/`port` reachability from the machine, and the
  access key. If `port` is 44330 or 44333, see "Retired ports 44330 / 44333" above: the fix is `"port": 443`. For a self-signed server certificate set `server.allowUntrustedCertificate: true`; `--update` then also needs `--allow-untrusted` (see "Update").
- **Foreground debugging.** Run `hsm-agent --console` to see live log output on stderr.
- **Not started by the SCM.** Running `hsm-agent.exe` with no arguments from a console prints guidance —
  that mode is for the service manager; use `--console` for a foreground run.
