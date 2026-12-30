# Product Logs

HSM can collect the log files of your applications from all your hosts into one place where you search
them. You say once, in HSM, what each application writes; HSM sets up the hosts.

**This feature is not in a release yet.** Your server has it when the **Configuration** menu shows
**Product logs**. Until the release, names and steps on this page can still change; follow
[the epic](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/issues/2034).

| Word | Meaning |
|---|---|
| Store | The database that keeps the log lines: VictoriaLogs. HSM can run it for you. |
| Vector | The program that reads the files and sends the lines to the store. The HSM agent or probe runs it. |
| Module | One part of a product that writes logs, such as `Api`. It has one log folder on a host. |
| Kind | One sort of log file in that folder, such as `event`: a name and a file mask. The page calls it a category. |
| Product type | A named set of modules and kinds. Products that run the same software share one. |

The HSM application never handles a log line. Vector sends the lines from the host to the store, through
the web proxy on the HSM machine when HSM runs the store. Every line carries `product`, `host`, `module`
and `kind`.

## Before you start

- You are an HSM administrator, and root or administrator on the host.
- HSM runs with Docker Compose, see [Install](Install), and the host reaches it over HTTPS.
- On the host: the Linux probe 0.18.14 or later on Debian 13, or the Windows agent 0.9.14 or later. The
  server may offer an older one, so check with `hsm-linux-probe --version` or `hsm-agent.exe --version`.

The example: the product `Billing` runs on the Linux host `web-1`. Its module `Api` writes `*.log` files
to `/srv/billing/api`.

## 1. Start the store

On the HSM server, in the folder with `docker-compose.yml`:

1. Add two lines to `.env`. If it already has `COMPOSE_PROFILES`, add `product-logs` to that line after a
   comma.

   ```ini
   COMPOSE_PROFILES=product-logs
   HSM_LOGS_MODE=bundled
   ```

2. In `Config/appsettings.json`, section `LogStore`, change `Mode` from `Off` to `Bundled`.
3. Run `docker compose up -d`.

You should see: after about 2 minutes the sensor `Log store/short/Available` of the product
**HSM Server Monitoring** is true.

## 2. Say what the module writes

Open **Configuration → Product logs**, tab **Logs of a type**.

1. Choose **+ New type**, enter `billing` and choose **Create**.
2. Choose **+ Add module** under the tree, enter `Api` and choose **Add**, then **+ category** at the module.
3. Enter the category `event` and, in **Files to read**, the mask `*.log`. Only `.log` and `.csv` files are
   read.
4. Choose **Save**.

Without parsing, every line is stored as it is. To keep a stack trace together with its error, enter a
regular expression for the first line of a record in **A record starts with**. **VRL** takes a script in
[Vector's language](https://vector.dev/docs/reference/vrl/) that takes fields out of a line.

## 3. Give the product its type and folder

On the tab **Logs of a product**:

1. Choose `Billing`. Next to **Product type** choose **change**, then `billing` and **Set**.
2. Choose **+ Add module folder**, enter the module `Api` and the folder `/srv/billing/api`, and choose
   **Save**.

You should see: the row of `Api` with the state `Waiting for hosts`.

An application can also report its folder itself through its HSM collector. Its row then appears without
you, with `Application` under **Set by**.

## 4. Create a key for the hosts

On the page **Product logs** choose **Details** of `Billing`, then **Log key**. The site shows the key and the
command for the host. The key only gets the log settings: it cannot send sensors. The same key serves every
host of `Billing`.

Keep it like a password: whoever has it can get the store's login for writing logs. An agent can create such
a key with the MCP tool `create_access_key` and the permission `canSendLogs`.

Only administrators see log keys in **Access keys**.

**To replace the key on a host** without storing lines twice: add the new key, delete the line of the old one in
the keys file (`/etc/credstore/hsm-linux-probe.product-keys`, or `%ProgramData%\HSM Agent\product-keys.txt`),
restart the probe or agent, and only then block the old key on the server.

## 5. Set up the host

The probe or agent on the host has a product of its own, here `web-1`, and serves `Billing` besides it. If
there is none yet, install it for the product `web-1`: [Linux Probe](Linux-Probe) or
[Windows Agent](Windows-Agent).

### Linux

1. In `/etc/hsm-linux-probe/config.json` add at the top level `"productLogs": {"enabled": true}`, and run
   `sudo systemctl restart hsm-linux-probe`.
2. In `/etc/hsm-linux-probe/logs-policy.json` put the name of your HSM server into `sinkHosts`:
   `"sinkHosts": ["<HSM_DOMAIN>"]`. The host sends logs nowhere else.
3. Allow the folder, start the log service and add the key. The last command asks for the key of step 4:

   ```bash
   sudo hsm-linux-probe-logs --allow-folder /srv/billing/api
   sudo systemctl enable --now hsm-linux-probe-logs
   sudo hsm-linux-probe-logs --add-product-key
   ```

The folder must exist. The folders above it must belong to root, and only root may write there.

### Windows

1. The server's bundle does not contain Vector. Take `hsm-agent-vector.zip` from the
   [release](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/releases) of the same agent version,
   unpack it, and put its folder `vector` next to `install.cmd` before you run that. For an agent that is
   already installed, run in PowerShell as Administrator:

   ```powershell
   & "$env:ProgramFiles\HSM Agent\hsm-agent.exe" --install --vector-from <UNPACKED_FOLDER>\vector
   ```

2. In `%ProgramData%\HSM Agent\config.json` add at the top level `"productLogs": {"enabled": true}`, and
   restart the service `HSMAgent`.
3. In `%ProgramData%\HSM\logs-policy.json` put the name of your HSM server into `sinkHosts`.
4. Allow the folder and add the key of step 4:

   ```powershell
   & "$env:ProgramFiles\HSM Agent\hsm-agent.exe" --allow-logs-folder 'D:\Logs\Billing\Api'
   & "$env:ProgramFiles\HSM Agent\hsm-agent.exe" --add-product-key
   ```

A folder can be allowed only on the host itself, never from HSM. Whoever breaks into the server still
cannot read other files of your hosts. Allowing a parent folder, such as `/srv/billing`, covers every
module that logs below it.

## 6. Check

On **Logs of a product** the row of `Api` becomes `Read`, usually within a few minutes. Choose `Billing` in
the tree: its panel shows **Logs:** with the link **short**, which opens the store with the lines of
`Billing`.

| State of a module | What to do |
|---|---|
| `Read` | Nothing. A host reads the folder. |
| `Waiting for hosts` | Wait a few minutes, then look at the card **Hosts that ship this product's logs** below. |
| `Not allowed on this host` | Run the command the row shows on that host. |
| `No kinds` | Add a category for the module on **Logs of a type**. |
| `Problem`, `Not sent` | Read the reason in the row. |
| `Refused` | The application reported a folder it may not report. Choose **Remove**; add the folder by hand if it must be read. |

**One more product on the same host:** do steps 2 to 4 for it, then allow its folder and add its key on the
host. **One more host:** do step 5 there with the same key, and with a product of its own for the probe or
agent.

## Containers and system logs

A host can also send logs that are not files. On **Logs of a type** choose **+ Add source**, enter a module
and a category, choose the kind of source, name what to read and choose **Save**. Every product of the type
reads it. Then allow the same names in the host's `logs-policy.json`:

| Source | Host | Key in `logs-policy.json` |
|---|---|---|
| Containers | Linux | `containers`: the beginnings of container names |
| Journal units | Linux | `journaldUnits`: systemd units |
| Windows Event Log | Windows | `eventLogChannels`: channels, such as `Application` |

The Windows agent takes the changed file within 30 seconds. On Linux, apply it:

```bash
sudo hsm-linux-probe-logs --write-unit-drop-ins
sudo systemctl daemon-reload
sudo systemctl try-restart hsm-linux-probe-logs hsm-vector
```

## Read the logs

Anyone who can see the product in HSM can read its logs through the **Logs:** link. The store takes
[LogsQL](https://docs.victoriametrics.com/victorialogs/logsql/) queries:

```text
_time:1h {product="Billing"}
_time:1d {product="Billing", module="Api"} error
_time:1h {product="Billing", host="web-1"} | sort by (_time desc)
```

For every log HSM adds sensors under `.logs/<module>/<kind>/`: `Lines`, `Bytes`, `Last line` and
`Rule failures`. Put rules on them as on any sensor, see [Silence Rules](Silence-Rules) and
[Value Rules](Value-Rules).

## Hide passwords

A masking rule replaces secrets with `***` on the host, before a line is sent. There is none until you add
one.

Open `https://<HSM_DOMAIN>/ProductLogs?tab=types`, choose a product type and its section **Masking**. Under
**Masking of all types** or **Masking of this type** choose a kind of rule and **Add masking rule**, then
save.

| Kind of rule | Example | Result |
|---|---|---|
| JSON keys | `password` | `"password":"x"` becomes `"password":"***"` |
| FIX tags | `554` | `554=x` becomes `554=***` |
| Regular expression | pattern `token=[A-Za-z0-9]+`, replacement `token=***` | `token=Ab12` becomes `token=***` |

Rules change new lines only, and HSM cannot delete lines from the store. Change a password that has
reached the logs.

## How long logs are kept

The store has two storage classes, `short` and `long`. Lines go to `short` unless a product type says
otherwise. Change the limits in `.env`, then run `docker compose up -d`:

| Variable | Default | What it sets |
|---|---|---|
| `HSM_LOGS_SHORT_RETENTION` | `60d` | How long `short` keeps lines |
| `HSM_LOGS_SHORT_MAX_DISK` | `50GiB` | The most disk `short` may use |
| `HSM_LOGS_LONG_RETENTION` | `365d` | How long `long` keeps lines |
| `HSM_LOGS_LONG_MAX_DISK` | `50GiB` | The most disk `long` may use |

At its disk limit a class drops its oldest days, for every product in it.

**Files on the host.** HSM never deletes the files of a module's folder: the application, or you, must clean
them up. One folder is different: `/var/log/hsm/<module>/<kind>/` on Linux and
`%ProgramData%\HSM\logs\<module>\<kind>\` on Windows. Files there are read without steps 2 and 3, but
only for the product whose own key the probe or agent uses, and that key needs `canSendLogs` too. A file
there is deleted when the store has all of it and nothing has written to it for an hour. A file that could
not be delivered is deleted too, once it is older than its class keeps lines. To keep such files, set
`"deleteUndelivered": false` in the host's `logs-policy.json`.

## If it fails

| Symptom | What to do |
|---|---|
| The host is not in the card **Hosts that ship this product's logs** | On the host check that the key is added and has `canSendLogs`, that `productLogs` is enabled in `config.json`, and on Linux that `hsm-linux-probe-logs` runs. |
| The host is `Refused` in that card | **What it means** names the reason: a folder or the store's address is not allowed on the host, or the key is blocked. |
| The row says `Read`, but no lines come | `Read` means that the host runs the configuration. Check the folder and the mask, and that the application writes new lines. |
| Still no lines | Look at the sensors in `.probe/Product logs` (Linux) or `<COMPUTER>/HSM Agent/Product logs` (Windows) of the host's own product: `Vector running`, `Oldest undelivered`, `Errors`, `Not read`. |
| Product logs stay off, and the server's log has an error | `Mode` is `Bundled`, but `.env` has no `HSM_LOGS_MODE=bundled`. |
| A file is not deleted on Linux | `sudo hsm-linux-probe-logs --explain` prints the reason for each file and changes nothing. |

## See also

- [Linux Probe](Linux-Probe)
- [Windows Agent](Windows-Agent)
- [Access Keys](Access-Keys)
- [Troubleshooting](Troubleshooting)
