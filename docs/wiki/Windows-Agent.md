# Windows Agent

For: administrator · Applies to: server 3.46+, HSM Agent 0.6+

The HSM Agent is a Windows service that reports the machine it runs on: CPU, memory, disks, network
and its own state. You download a ready bundle for a product from the web UI, run one script as
Administrator, and the machine appears in the product's tree. It needs no .NET.

**Before you start:**

- a product, and an administrator account on HSM to download the bundle;
- administrator rights on the Windows machine;
- the machine can reach `https://<HSM_DOMAIN>` on port 443 and trusts its certificate.

## Steps

1. **Check the address the bundle will use.** Open **Configuration → Settings**, tab **Agent**.
   **Agent connection URL** is the address written into the bundle; when it is empty, the address
   you opened the web UI by is used. For a self-signed server certificate, turn on **Allow untrusted
   server certificate** here too.
2. **Download the bundle.** Open **Configuration → Downloads**, choose the product and download the
   Windows agent. An AI agent can get a one-time link instead: `get_agent_installer` over MCP, or
   `POST /api/v1/products/{id}/agent-installer/link?os=windows`.

   The zip holds `hsm-agent.exe`, `config.json` with the server address and the product's access
   key, `install-hsmagent-service.cmd`, `uninstall-hsmagent-service.cmd` and a `README.txt`.
3. **Copy it to the machine and extract it** into one folder.
4. **Install.** Right-click `install-hsmagent-service.cmd` and choose **Run as administrator**.
   It copies the exe to `%ProgramFiles%\HSM Agent`, copies `config.json` to
   `%ProgramData%\HSM Agent` if none is there yet, registers the service `HSMAgent` with automatic
   start, and starts it.
5. **Delete the bundle.** It contains the access key.

## Check

```bat
sc query HSMAgent
```

You should see: `STATE : 4 RUNNING`. Within a minute the machine appears in the product's tree, with
its sensors under the machine's name.

## Configure

The settings are in `%ProgramData%\HSM Agent\config.json`. The folder is readable by
Administrators and SYSTEM only, so edit it as Administrator, then restart the service:
`sc stop HSMAgent`, then `sc start HSMAgent`.

| Setting | Default | Meaning |
|---|---|---|
| `server.address`, `server.port` | from the bundle, `443` | Where to send |
| `server.accessKey` | from the bundle | The product's key |
| `server.allowUntrustedCertificate` | `false` | Accept a self-signed server certificate |
| `identity.computerName` | `auto` (the host name) | The name of the machine's node |
| `sensors.computer` | `true` | CPU, memory, disks, network, OS |
| `sensors.module` | `true` | The agent's own state |
| `sensors.process` | `false` | Per-process sensors |
| `update.enabled` | `true` | Allow self-update on this machine |

## Updates

The agent checks the server once a day and updates itself when the server has a newer version and
its administrator has switched agent auto-update on (`Agent.AutoUpdateEnabled` in
`Config/appsettings.json`, off by default). To update by hand, run a new bundle's install script: it
keeps the existing `config.json`.

## Remove

Right-click `uninstall-hsmagent-service.cmd` and choose **Run as administrator**. It removes the
service and the exe. `%ProgramData%\HSM Agent` with the config and the logs stays; delete it as
Administrator if you no longer need it. The history on the server stays.

## If it fails

| Symptom | What to do |
|---|---|
| The service does not start | Read `%ProgramData%\HSM Agent\logs\hsm-agent.log` and the Application event log, source `HSMAgent`. An empty address or key stops the agent. |
| It runs but nothing arrives | Run it in the foreground from an Administrator prompt, with the service stopped: `"%ProgramFiles%\HSM Agent\hsm-agent.exe" --console --config "%ProgramData%\HSM Agent\config.json"`. Certificate and connection errors show at once. |
| It reports to the wrong server | Fix `server.address` in the config, or set **Agent connection URL** and install a new bundle. |

## See also

- [Choose a Source](Choose-a-Source)
- [Troubleshooting](Troubleshooting)
