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

For the download button to bake in the right URL, set the **Agent connection URL** under
*Configuration → Agent* (the externally-reachable Sensor-API base, e.g. `https://hsm.company.com`).
Behind Docker/NAT the server cannot infer this. When blank, it falls back to the request host and its
port — 443 when the host carries none; the retired 44330/44333 ports are never written into a bundle.
Use a scheme + host (+ optional port) only — a **path prefix is not
supported** (a reverse proxy must expose the Sensor API at the host root, not under a sub-path), and the
prefix is dropped rather than baked into a config that would not connect.

## Install — manual

From the build artifact (or any copy of the exe):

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
hsm-agent --install --vector-from <dir>  also install or update the agent's Vector from <dir> (Administrator)
hsm-agent --uninstall          stop + remove the service and the agent's Vector (Administrator)
hsm-agent --check-update       print the installed version and the server's (Administrator; see "Update")
hsm-agent --update             install the version the server offers (Administrator; see "Update")
hsm-agent --allow-logs-folder <folder>  allow the agent's Vector to read <folder> for product logs (Administrator)
hsm-agent --add-product-key    add the access key of another product this agent may serve, read from stdin (Administrator)
hsm-agent --config <path>      use a config file other than the default
(no arguments)                 service mode — used by the Windows SCM
```

## Keys of other products (product logs)

An agent sends its own product's logs. The host's administrator may also list the access keys of other
products whose logs this agent is to serve; the server can never add one. From an **Administrator** prompt:

```
hsm-agent --add-product-key
Access key of the other product (not shown): ********-****-****-****-************
hsm-agent: added the key on line 1 of C:\ProgramData\HSM Agent\product-keys.txt; the agent checks it within a minute, nothing to restart
```

- The key is read from stdin (typed without echo, or piped: `Get-Content key.txt | hsm-agent --add-product-key`),
  never from the command line, which other processes on the host can see and shells keep.
- The keys live in `%ProgramData%\HSM Agent\product-keys.txt`, one per line (`#` starts a comment),
  beside `config.json`: only SYSTEM and the Administrators can open the folder. At most 20 keys.
- With product logs on (`productLogs.enabled`), the agent checks each key against the server at start,
  hourly and when the file changes, and posts the sensor `Product logs/Other products`: `serves also:
  A, B`, or a problem by line number (`a key in <file> line 2: the server does not know this key`). No
  key is ever shown, logged or posted. To remove a key, delete its line in the file (as Administrator).
- Each product the check finds with `canSendLogs` is shipped through this agent's Vector (since 0.9.14):
  right after every check and about once a minute the agent fetches that product's log configuration
  with that product's own key (never its own) and applies it beside its own. The sensor then says what
  became of each product: `; Billing: applied <version>`, or why not (`not fetched: ...; <version> stays
  in effect`, `the server refuses the key (403): ...; not shipped`, `nothing to send`). A product Vector
  will not run with is refused alone; the agent's own product and the others go on. A key removed from
  the file removes its product, with its logins and read positions, at the next check.
- Two products cannot read the same Windows Event Log channel through one Vector: the second one's
  event source is refused ("claimed by multiple components"), and the agent's own product always keeps
  the channel.

## Uninstall

Run **`uninstall.cmd`** (self-elevating), or `hsm-agent.exe --uninstall`. This first removes the agent's
Vector (the `HsmVector` service), then stops and deletes the `HSMAgent` service and removes the Event
Log source; the agent's service is removed even when removing Vector fails, and the exit code says so. The `%ProgramData%\HSM Agent` data/log folder is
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
- **`--update`** downloads the version the server offers when it is newer, stops the service, replaces
  the installed exe, starts the service again and waits up to 30 s until it is running (its health
  gate). If the new version does not come up, it is stopped — one that hangs while starting is
  ended — and the previous one is put back and started. The service is left as it was: running when
  it ran, stopped again when it had been stopped (the gate has to start it for a moment). A disabled
  service is refused. Waiting for the service's process to exit and ending a hung one take the
  rights the administrator's token has to a process that runs as SYSTEM; where it has none,
  `SeDebugPrivilege` is switched on for that call alone. With neither — a token a policy stripped
  of that privilege — the command says so: the update goes on without the wait, and a version that
  hangs is left running (exit 1). One `--update` at a time on a machine: a second one, started
  while the first runs, exits with 1 and changes nothing. `--config <path>` selects the config as
  in every mode;
  the service itself keeps reading `%ProgramData%\HSM Agent\config.json`.
- The same version is "already up to date". An **older** version is installed only with
  `--update --allow-downgrade` (to take back a bad release: point the server at the older agent release
  first). The agent gone back to has the self-update again. By then this version may have
  rewritten `config.json` without its `update` section, so 0.6.7 updates itself as if the switch
  was never set: set `"update": { "enabled": false }` again on a machine where it was off. (Not
  on a server whose certificate the config does not trust: 0.6.7 never updated itself there.
  0.6.6 and earlier cannot read the manifest of a server without self-update, see below.)
- **`--update` verifies the server's certificate.** For a self-signed one add `--allow-untrusted`: the
  binary is then checked by its SHA-256 alone, which came over the same connection, and the update says
  so. `--check-update` and the sensor data are not affected. The flag has no effect when the config
  does not allow untrusted certificates; the command says so. Every request goes over TLS; an `http://`
  server address too, as the agent always sends it.

Exit codes, so that a script can tell the outcomes apart:

| Code | `--check-update` | `--update` |
|---|---|---|
| 0 | up to date | updated, or already up to date |
| 10 | the server offers a newer version | — |
| 11 | the server offers an older version | older version: `--allow-downgrade` is needed |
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
  `%ProgramData%\HSM Agent\logs\hsm-agent.log` (rolled to `hsm-agent.1.log`; `.log.1` before 0.10.0).
- **Service state.** `sc query HSMAgent` should show `RUNNING` with `START_TYPE` Auto. On a crash the
  service auto-restarts (failure-actions) after a minute.
- **"Cannot connect to server".** Check `server.address`/`port` reachability from the machine, and the
  access key. If `port` is 44330 or 44333, see "Retired ports 44330 / 44333" above: the fix is `"port": 443`. For a self-signed server certificate set `server.allowUntrustedCertificate: true`; `--update` then also needs `--allow-untrusted` (see "Update").
- **Foreground debugging.** Run `hsm-agent --console` to see live log output on stderr.
- **Not started by the SCM.** Running `hsm-agent.exe` with no arguments from a console prints guidance —
  that mode is for the service manager; use `--console` for a foreground run.
