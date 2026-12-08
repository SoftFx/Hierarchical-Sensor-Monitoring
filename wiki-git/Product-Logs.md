# Product Logs

> You need an HSM server built with epic [#2034](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/issues/2034) (no release number yet: your server has it when the **Configuration** menu has **Product logs**), and on each host the HSM Linux agent 0.18.4 or later or the HSM Windows agent 0.9.4 or later.

## What you get

The log files of your hosts end up in one place, where you can search them.
You choose what to read on one page in HSM, and HSM sets up every host for you.
Log files are deleted from the hosts once they are safely stored (or once they are too old to store), so hosts no longer fill up with old logs.
HSM shows how much each log writes, and alerts you when logs stop arriving.

---

## How it works

HSM keeps the log lines in a **store**: a log database, VictoriaLogs. HSM can run the store for you (the *bundled* store), or use a VictoriaLogs you already run (an *existing* store).

The store is split into **storage classes**. Each class keeps lines for its own time, its **retention**. The bundled store has two classes: `short` keeps lines for 60 days and `long` for 365 days, by default. You can run one or both.

Inside the store, lines are kept apart by **tenant**: a separate space, written as two numbers, `AccountID:ProjectID`. One tenant, `0:0`, is enough for most installs.

HSM does not carry the log lines itself. On each host, the HSM agent runs **Vector**, a separate log shipper that comes with the agent, as its own service: `hsm-vector` on Linux, `HsmVector` on Windows. Vector reads the logs, hides passwords in them by the rules you set, and sends them straight to the store.


```mermaid
flowchart LR
  subgraph host["A host"]
    apps["Applications<br>write logs"]
    vector["Vector"]
    agent["HSM agent"]
  end
  hsm["HSM server"]
  store[("Store<br>VictoriaLogs")]
  you["You"]
  apps -- "log lines" --> vector
  vector -- "log lines" --> store
  agent -- "fetches its settings" --> hsm
  agent -- "sets up" --> vector
  agent -- "reports state and sensors" --> hsm
  you -- "search" --> store
```

Two kinds of traffic: log lines go from Vector to the store, and the agent fetches its settings from HSM. The HSM application never handles a log line. With the bundled store, the lines still pass through the web proxy on the HSM machine (the `caddy` service), which is why the hosts send to HSM's host name. You search the store in its web UI: with the bundled store, through the link in HSM.

What Vector does is decided in HSM:

1. You say what each product's hosts read. One thing to read (a folder, some systemd units, some containers, some Windows Event Log channels) is a **source**. Products that run the same software can share their sources and rules through a **product type**: a named set of settings you give to each such product.
2. HSM turns a product's sources and rules into a **host configuration**: what to read, how to mask it, and where to send it.
3. HSM tells the agent on each host when there is a new version. The agent fetches its product's host configuration, checks it with Vector, and applies it. If Vector refuses a new one, the last one that worked keeps running.
4. Vector reads the logs, masks them and sends them to the store.
5. Once the store has every line of a file, the agent deletes the file on the host.


```mermaid
sequenceDiagram
  actor Admin as Administrator
  participant HSM as HSM server
  participant Agent as HSM agent on the host
  participant Vector
  Admin->>HSM: Save sources or rules
  HSM->>Agent: The configuration has a new version
  Agent->>HSM: Fetch the host configuration
  Agent->>Vector: Check it
  alt Vector accepts it
    Agent->>Vector: Apply it
  else Vector refuses it
    Agent->>Agent: Keep the last one that worked
  end
  Agent->>HSM: Report the version and each source's state
```

A saved change becomes a new configuration version, and HSM tells each agent the version it should run. The agent fetches it, has Vector check it, and only then applies it (on Linux its helper, `hsm-linux-probe-logs`, does the applying). Whatever happens, the agent reports back, so the **Hosts** tab and the host's sensors show whether the change arrived.

Every line in the store says whose it is: the product's name (`product`), the host (`host`), the module that wrote it (`module`) and the kind of log (`kind`). When the product has a product type, the line also carries it (`product_type`). No rule can change these fields. All lines of one product, host, module and kind form a **stream**.

Before #2118, `module` and `kind` were called `application` and `log`. Lines stored then keep the old names until their retention ends, so a query by `module` or `kind` does not find them. Only the server needs the upgrade, not the agents.

---

## Quick start: the bundled store and one Linux server

This turns product logs on for one product and one Linux server. It takes about 15 minutes.

**Before you start**

- HSM runs with Docker Compose, as in [Installation](Installation), and the Linux server reaches it over HTTPS.
- You are an HSM administrator.
- A product, here `MyProduct`, gets data from the HSM Linux agent (the package `hsm-linux-probe`, 0.18.4 or later; `hsm-linux-probe --version` prints it) on a Linux server.
- You have a personal API token: user menu, **Personal tokens**, create a token with **Read-only** left unticked. A token acts with your rights, so it must be yours as an administrator.

**1. Start the store.** On the HSM server, in the folder with `docker-compose.yml`:

- In `.env`, add these two lines. If `.env` already has a `COMPOSE_PROFILES` line, add `product-logs` to it, separated by a comma.

  ```
  COMPOSE_PROFILES=product-logs
  HSM_LOGS_MODE=bundled
  ```

  The first line starts the store. The second switches HSM and its web proxy (the `caddy` service) to it.

- In `Config/appsettings.json`, add this section at the top level, next to the other sections (mind the comma before it):

  ```json
  "LogStore": { "Mode": "Bundled", "Bundled": { "Classes": "short", "Tenants": "0:0", "PublicUrl": "" } }
  ```

  `Mode` and `HSM_LOGS_MODE` must agree: with `Mode` set to `Bundled` but no `HSM_LOGS_MODE=bundled`, HSM keeps product logs off and writes an error to its log. `PublicUrl` empty means the hosts reach the store at your HSM server's own address.

- Run `docker compose up -d`. It starts the store and recreates HSM with the new settings.

*It worked when:* within about 2 minutes, the sensor `Log store/short/Available` in the product **HSM Server Monitoring** is true. Open **Configuration → Product logs** and the **Store** tab: it lists the class `short` with its retention.

**2. Let the agent's key send logs.** The access key the agent uses needs the permission `canSendLogs`. Only an administrator can grant it, and only through the API (or the [MCP](MCP) tool `update_access_key`).

- Find the product's id: on **Configuration → Product logs**, tab **Products**, choose `MyProduct`. The address bar now ends with `product=<id>`.
- List the product's keys:

  ```bash
  HSM=https://hsm.example.com
  TOKEN=hsm_pat_v1_...
  PRODUCT=<product id>
  curl -s -H "Authorization: Bearer $TOKEN" "$HSM/api/v1/products/$PRODUCT/accessKeys"
  ```

  A key's `id` is the key text itself, so the agent's key is the one whose `id` is the key the agent was installed with. `lastIp`, the address it was last used from, helps to find it. Note its `id` and its `permissions`.

- Send the same permissions back with `canSendLogs` added. For a key with the usual agent permissions:

  ```bash
  curl -s -X PATCH -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
    "$HSM/api/v1/products/$PRODUCT/accessKeys/<key id>" \
    -d '{"permissions": ["canSendSensorData", "canAddNodes", "canAddSensors", "canSendLogs"]}'
  ```

  If the key had other permissions, list them instead of the first three.

*It worked when:* the answer lists `canSendLogs` in `permissions`. The agent needs no restart.

**3. Turn logs on for the product.** A product reads logs once it has a product type or a source of its own. A product type is the quickest; its name has nothing to do with module names. Every product that reads logs also reads one folder by convention, `/var/log/hsm` on Linux; its source is called `convention:root`.

- **Configuration → Product logs**, tab **Product types**. Under **New product type**, type the name `myapp` and click **Create**.
- Tab **Products**, choose `MyProduct`. In **Product type** choose `myapp` and click **Set**.

*It worked when:* **Effective sources** lists `convention:root`, marked `convention`. In the **Hosts** card, the first table shows the platform `linux` with the configuration `composed`: HSM has built the host configuration for Linux hosts.

**4. Set up the Linux server.** On the Linux server:

- In `/etc/hsm-linux-probe/config.json`, add at the top level `"productLogs": {"enabled": true}`. Then run `sudo systemctl restart hsm-linux-probe`.
- `/etc/hsm-linux-probe/logs-policy.json` is the host's policy file (see [The host's policy file](#the-hosts-policy-file)); the agent package creates it. Put the host name of your HSM server in `sinkHosts`: the host part of its address, `HSM_DOMAIN` in the server's `.env` (or the host of `PublicUrl` when you set one). With the bundled store, that is where the store is reached. The file then looks like this; leave the other values as they are:

  ```json
  { "sinkHosts": ["hsm.example.com"], "readRoots": ["/var/log/hsm"], "deletionRoots": ["/var/log/hsm"],
    "minRetentionSecs": 3600, "deleteUndelivered": true, "journaldUnits": [], "containers": [] }
  ```

- Run:

  ```bash
  sudo hsm-linux-probe-logs --write-unit-drop-ins
  sudo systemctl daemon-reload
  sudo systemctl enable --now hsm-linux-probe-logs
  sudo systemctl try-restart hsm-vector
  ```

  The first command writes the systemd settings that let Vector and the agent's helper see the folders the policy names. The third starts the helper, `hsm-linux-probe-logs`, which applies the host configuration and starts Vector. The last restarts Vector if it already runs.

*It worked when:* within about a minute, `MyProduct` has the folder `.probe/Product logs`. There, `Configuration` reads `<version> applied` and `Vector running` is true (Vector runs on the host). On **Configuration → Product logs**, tab **Hosts**, the server is listed with the state `current`.

**5. Write a test line.** On the Linux server:

```bash
sudo mkdir -p /var/log/hsm/myapp/main
echo "hello from $(hostname) at $(date -Is)" | sudo tee /var/log/hsm/myapp/main/test.log
```

*It worked when:*

- Click `MyProduct` in the tree. Its info panel shows **Logs: short**. The link opens the store's web UI. Run `{product="MyProduct"}` there: the line is shown, with `module` `myapp` and `kind` `main`.
- Within about 10 minutes, the product has the sensors `.logs/myapp/main/Lines` and `.logs/myapp/main/Bytes`.
- About an hour later, `test.log` is gone from the Linux server: the policy's `deletionRoots` already lists `/var/log/hsm`. Its line stays in the store for 60 days.

From now on, any application on that server that writes its logs to `/var/log/hsm/<module>/<kind>/` is shipped the same way, with no other setup.

---

## Switch it on

The quick start covers the common case. This part covers the rest.

### The store

The store is set in the `LogStore` section of `Config/appsettings.json`. `Mode` is one of:

- `Off`: no product logs. This is the default.
- `Bundled`: HSM runs the store in its own Docker Compose, as in the quick start.
- `Existing`: HSM uses a VictoriaLogs you already run. Its settings are in the [technical details](#technical-details).

Each class of the bundled store runs as its own service, `logs-short` and `logs-long`; the `product-logs` profile starts both. `Classes` says which of them HSM uses: write `"Classes": "short,long"` to use both.

The retention and the disk limit of each class are set in `.env`:

| Variable | Default | What it sets |
|---|---|---|
| `HSM_LOGS_SHORT_RETENTION` | `60d` | how long `short` keeps lines |
| `HSM_LOGS_SHORT_MAX_DISK` | `50GiB` | the most disk `short` may use |
| `HSM_LOGS_LONG_RETENTION` | `365d` | how long `long` keeps lines |
| `HSM_LOGS_LONG_MAX_DISK` | `50GiB` | the most disk `long` may use |

A change applies after `docker compose up -d`. It recreates the store and HSM.

When a class reaches its disk limit, the store drops its oldest days, for every product in that class. HSM only shows the disk limit; the store enforces it.

The retention also decides how long hosts keep a file that could not be delivered (see [When files are deleted](#when-files-are-deleted)).

### Tenants and product folders

A product's lines go to the tenant of the HSM folder the product is in (the folder in the product tree, not a folder on disk). A product folder without its own tenant uses the store's first tenant, `0:0` in the quick start.

To give a product folder another tenant:

- With the bundled store, add the tenant to `Tenants` in `Config/appsettings.json`, separated by a comma (`"0:0,7:0"`), and run `docker compose up -d`. HSM creates a store login for it. Then run `docker compose restart caddy` so the web proxy loads that login; this briefly cuts the agents' open connections.
- On the **Products** tab, choose a product in that folder, fill in **Tenant of the folder** (`AccountID:ProjectID`) and click **Set**.

Do it before the folder's products read logs. After that the tenant is locked, because stored lines cannot move to another tenant.

### The access key

The agent fetches its host configuration with its product's access key. That configuration holds the store's login, so the key needs the permission `canSendLogs`. A new key does not have it.

Only an administrator can grant or remove `canSendLogs`, through the API (step 2 of the quick start) or the MCP tool `update_access_key`. The access key page on the site keeps the permission when you edit a key, but cannot grant it.

### Each host

**Linux.** Do step 4 of the quick start. The helper writes to the journal: `journalctl -u hsm-linux-probe-logs`.

**Windows.**

- In `%ProgramData%\HSM Agent\config.json`, add at the top level `"productLogs": {"enabled": true}`. Restart the agent's service, `HSMAgent`.
- In `%ProgramData%\HSM\logs-policy.json`, put the host name of your HSM server in `sinkHosts`. The agent reads this file again every 30 seconds; nothing needs a restart.
- Vector runs as the account `NT SERVICE\HsmVector`. It can read `%ProgramData%\HSM\logs`. For any other folder you add to `readRoots`, grant that account read access to the folder and to every folder above it.

*It worked when:* the product has the folder `<computer name>/HSM Agent/Product logs`, where `Configuration` reads `<version> applied`, and the **Hosts** tab lists the host as `current`.

### The host's policy file

Each host has a local policy file: `/etc/hsm-linux-probe/logs-policy.json` on Linux, `%ProgramData%\HSM\logs-policy.json` on Windows. It says what this host allows. HSM cannot widen it, only stay inside it. Its main keys:

- `sinkHosts`: the store hosts Vector may send to. Until it names the store's host, the host sends nothing.
- `readRoots`: the folders sources may read.
- `deletionRoots`: the folders the agent may delete in.
- `deleteUndelivered` and `minRetentionSecs`: see [When files are deleted](#when-files-are-deleted).
- `journaldUnits` and `containers` (Linux), `eventLogChannels` (Windows): what those sources may read.

Each key holds a list of text values, except `deleteUndelivered` (`true` or `false`) and `minRetentionSecs` (a number). The Linux file of the quick start is an example.

On Linux, after every change to the policy, run:

```bash
sudo hsm-linux-probe-logs --write-unit-drop-ins && sudo systemctl daemon-reload \
  && sudo systemctl try-restart hsm-linux-probe-logs hsm-vector
```

### Where you manage it

Everything is on the page **Configuration → Product logs**. Only administrators see it. The same can be done through the management API under `/api/v1` and through the [MCP](MCP) tools.

Every change is recorded in the **Journal**, under the kind `productLogs`.

A change reaches the hosts usually within a minute. Until a host has applied it, the **Hosts** tab shows it as `behind`.

---

## Choose what to read

```mermaid
flowchart LR
  conv["Conventional folder<br>app folder / log folder / file"]
  folder["Another folder<br>a folder source"]
  journal["systemd units, Linux<br>a journal source"]
  cont["Docker containers, Linux<br>a containers source"]
  evt["Event Log channels, Windows<br>a windowsEventLog source"]
  vector["Vector<br>masks the lines"]
  streams[("Streams in the store<br>product, host,<br>module, kind")]
  conv --> vector
  folder --> vector
  journal --> vector
  cont --> vector
  evt --> vector
  vector --> streams
```

Each thing a host can read is a source. Whatever the source, Vector masks its lines and they land in the store as streams, named by product, host, module and kind. In the conventional folder the module and the kind are the two folders above the file; for a container the module is the container's name and the kind its stream (`stdout` or `stderr`); for the other sources you set them on the source's card.


### The conventional folder

Every product that reads logs reads one folder by convention, the **conventional root**:

| Host | Folder |
|---|---|
| Linux | `/var/log/hsm/<module>/<kind>/<file>` |
| Windows | `%ProgramData%\HSM\logs\<module>\<kind>\<file>` |

The two folders above a file name its module and its kind. An application that writes its logs there needs no other setup. This is what the quick start used.

### Product types

A product type is created on the **Product types** tab and given to a product on the **Products** tab. Its settings are in sections: **Rules**, **Sources**, **Masking**, **Sensors from logs** and **Saved queries**.

A type's sources are in its **Sources** section. Every product of the type reads them. To leave one out for one product, untick it under **Sources of the product type** on the **Products** tab.

**Which storage class a log goes to.** In the **Rules** section of a type, **Storage classes** has routes: a module and a kind (wildcards allowed) and the class they go to. The first route that matches wins. A log that no route matches goes to the type's **Default class (lines no route picks)**, set in the same card, or else to the store's first class. Click **Save rules** to keep the change. The class is chosen per module and kind, never per line, so one file has one retention.

### A folder outside the conventional root

Add a source of kind `folder`. On the **Products** tab, under **Own sources**, choose `folder` and click **Add source**. The card asks for:

- **Module** and **Kind**: the names its lines are stored under (`module` and `logKind` in the API, where a source's `kind` is the kind of source).
- **Path**: the folder, as an absolute path.
- **File masks** and **Exclusions**: which files to read and which to skip, one per line, relative to the folder. A `*` matches within one folder level: `*.log` reads the folder's own files, and `archive/*.log` the files of its `archive` folder.
- **Delete uploaded files**: whether the agent may delete its files once delivered.

Then click **Save sources**.

For example, an application that writes `/opt/billing/logs/*.log` and a noisy `debug.log` you do not want:

| Field | Value |
|---|---|
| Kind | `folder` |
| Module | `billing` |
| Kind | `main` |
| Path | `/opt/billing/logs` |
| File masks | `*.log` |
| Exclusions | `debug.log` |
| Delete uploaded files | ticked |

The host's policy must allow the folder: add `/opt/billing/logs` to `readRoots`. For the agent to delete there, also add it to `deletionRoots`. On Linux, then run the commands of [The host's policy file](#the-hosts-policy-file). On Windows, also grant `NT SERVICE\HsmVector` read access to the folder (see [Each host](#each-host)).

The agent only ever deletes files a source reads. Here, `debug.log` and any other file the masks do not name are never touched.

*It worked when:* once the host has applied the change, the card shows the source's id (`id …`), and the host has a sensor for it, `.probe/Product logs/Sources/src-…` on Linux, named after that id. It reads `ok`, and `{product="MyProduct", module="billing"}` finds its lines. If the policy does not allow the folder, that sensor reads `not applied` with the reason.

The same through the API. The call replaces the product's whole list, so send the sources you keep too, each with its `id` field as `GET /api/v1/products/<id>/logs` returns it in `sources`. A new source has no id: HSM gives it one. `disabledTypeSourceIds` lists the ids of the type's sources this product leaves out.

```bash
curl -s -X PUT -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  "$HSM/api/v1/products/$PRODUCT/logs/sources" -d '{
  "sources": [
    {"kind": "folder", "module": "billing", "logKind": "main",
     "path": "/opt/billing/logs", "include": ["*.log"], "exclude": ["debug.log"],
     "deleteUploaded": true}
  ],
  "disabledTypeSourceIds": []
}'
```

On Windows, write the path with a drive letter: `D:\Logs\Billing`.

A part of a mask (the piece between two slashes) that starts with a dot cannot hold a wildcard: `.*` is refused. Name such hidden files in full.

### systemd units (Linux)

Add a source of kind `journal` and list the units, one per line in **Units**. Through the API: `{"kind": "journal", "module": "myapp", "logKind": "journal", "units": ["myapp.service"]}`. HSM never ships the whole journal. The host's policy must allow the units in `journaldUnits`.

### Containers (Linux)

Every product has a second conventional source, `convention:containers`, for the output of Docker containers. It ships nothing until you name the containers:

- On the **Products** tab, under **Own sources**, choose **all containers (change or switch off)** and click **Add source**. This adds the conventional containers source to the list so you can edit it.
- In **Container names**, list name prefixes, one per line. In **Excluded names**, list the ones to leave out.
- Tick **Enabled** and click **Save sources**.

The module of each line is the container's name, and its kind the stream (`stdout` or `stderr`). The host's policy must allow the prefixes in `containers`. A name made only of the letters `a` to `f` and digits is refused, because it would also match container ids.

A product type can have a `containers` source of its own instead.

### Windows Event Log

Add a source of kind `windowsEventLog` and list its channels. The host's policy must allow them in `eventLogChannels`.

### Switching a source off, and removing it

Vector remembers how far it has read each file, per source: the source's **read positions**.

- **Switching a source off** keeps them: untick **Enabled**, or untick a type's source for the product. When you switch it on again, it reads on where it stopped.
- **Removing a source** removes them. If you add it back later, it reads its whole folder again from the start, and those lines are stored a second time.

Each source has an **id**, shown on its card. The id names the read positions on the host. The page keeps the ids for you. Through the API, read the sources first (`GET /api/v1/products/<id>/logs`), edit them, and send them back with their ids. A source sent without an id keeps its old id when HSM finds the one stored source it stands for: first a source with exactly the same settings, then the only source of the same type with the same module and kind. If it finds none, or more than one, the source gets a new id and is read again from the start. So you may change a source's settings without its id, but not its module or kind in the same save.

If someone else saved the same list while you edited it, saving shows "Changed by someone else" and keeps your draft.

---

## Hide passwords

**Masking** replaces secrets in log lines with `***`. Vector masks every line first, on the host, before it does anything else with it. So a secret a rule catches never leaves the host, and is never written to disk by Vector (Vector holds container lines in a buffer on disk while it sends them).

No masking rule exists until you add one. There are two lists of masking rules:

- **Masking of all types** runs first, for every product, with or without a type.
- **Masking of this type** runs next, for the products of that type.

To add a rule: tab **Product types**, choose a type, section **Masking**. Both lists are there; **Masking of all types** is the same list whichever type you open. Under the list you want, choose the kind and click **Add masking rule**, fill in the rule, then click **Save rules** (for the type's list; it saves the type's whole rule set, its **Rules** section too) or **Save the masking of all types**. If there is no product type yet, create one first, or use the API (`PUT /api/v1/logs/maskingRules`).

A rule is one of three kinds:

| Kind | Fill in | Example | What it does |
|---|---|---|---|
| JSON keys | **Keys, one per line** | `password` | `"password":"x"` becomes `"password":"***"`, in any case, also nested |
| FIX tags (FIX protocol messages) | **Tag numbers, one per line** | `554` | `554=x` becomes `554=***` |
| Regular expression | **Pattern** and **Replacement** | `token=[A-Za-z0-9]+` and `token=***` | the match is replaced |

Patterns use the regular expression syntax of Vector (Rust's `regex`).

For example, with the regular expression rule above, the line

```
login ok user=tester token=Ab12Cd34
```

is stored as

```
login ok user=tester token=***
```

*It worked when:* the host's `Configuration` sensor shows a new version `applied`, and new lines show `***`.

Masking applies to new lines only. A secret already stored stays until its class's retention ends; to remove it at once, delete those lines on the **Deletion** tab (preview first, then **Delete these lines**).

If masking cannot handle a line (a JSON value nested more than three levels deep under a masked key), the line is stored as `[masking failed]` and marked `hsm_masking_failed: true`. Its text is never stored.

HSM also checks the stored lines for anything that still looks like a credential. It counts them in the sensor `.logs/<module>/<kind>/Credentials in logs`, which turns Error when it finds one.

---

## Read the logs

With the bundled store, a product's info panel (click the product in the tree) shows **Logs:** with one link per storage class. The link opens the store's web UI, already limited to that product's logs. Anyone who can see the product in HSM can read its logs.

The web UI takes LogsQL queries. Some to start with:

All lines of the product in the last hour:

```
_time:1h {product="MyProduct"}
```

Lines with the word `error` from one module in the last day:

```
_time:1d {product="MyProduct", module="billing"} error
```

The lines of one host, newest first:

```
_time:1h {product="MyProduct", host="linux-server-1"} | sort by (_time desc)
```

With an existing store, use that store's own web UI.

---

## Watch the sizes

**In HSM.** For every stream, HSM adds sensors under the product, in `.logs/<module>/<kind>/`:

- `Lines` and `Bytes`: how many lines and how many bytes of message text arrived in each 5-minute window;
- `Last line`: how long ago the last line came;
- `Rule failures`: lines a parsing or masking rule failed on;
- `Credentials in logs`: see [Hide passwords](#hide-passwords).

The **Store** tab of the Product logs page shows each class's retention, disk limit, disk use and lines per day. Click **Load volumes** for lines and bytes per stored product name, module and kind.

The product **HSM Server Monitoring** has `Log store/<class>/` sensors for each class: whether it is available, its free disk, what it stores, and lines it dropped.

**In the store.** Lines and bytes per module and kind, last day:

```
_time:1d {product="MyProduct"} | stats by (module, kind) count() lines, sum_len(_msg) bytes | sort by (bytes desc)
```

The largest products, last day:

```
_time:1d | stats by (product) count() lines, sum_len(_msg) bytes | sort by (bytes desc) | limit 20
```

`bytes` here is the message text before the store compresses it. On disk, plan for 40 to 90 MB per GiB of raw log lines.

---

## When files are deleted

A log file on a host exists only to be delivered. This holds on Linux and on Windows.

| The file | What happens |
|---|---|
| The store has all of it | Deleted once nothing has written to it for an hour (the *quiet period*). |
| The store does not have all of it | Kept, and Vector keeps trying to send it, for as long as its storage class keeps lines. |
| Still not delivered after that | Deleted too, because the store would no longer keep its lines anyway. The agent writes this to its log (Linux: `journalctl -u hsm-linux-probe-logs`) and counts it in the sensor `Product logs/Undelivered files deleted`. |

```mermaid
flowchart TD
  file["A file a source reads"] --> allowed{"May the agent delete it?<br>see the rules below"}
  allowed -- no --> kept["Kept"]
  allowed -- yes --> stored{"Does the store have all of it?"}
  stored -- yes --> quiet{"Nothing written to it<br>for the quiet period,<br>1 hour by default?"}
  quiet -- yes --> deleted["Deleted"]
  quiet -- no --> later["Kept for now"]
  stored -- no --> old{"Too old for its storage class<br>to keep its lines?"}
  old -- no --> retry["Kept, Vector keeps sending it"]
  old -- yes --> policy{"deleteUndelivered<br>in the host's policy?"}
  policy -- "true, the default" --> gone["Deleted, logged and counted in<br>Undelivered files deleted"]
  policy -- false --> kept
```

A file is deleted only when the agent may touch it and either the store has all of it, or it is too old for the store to keep its lines anyway. The agent asks these questions again every 5 minutes, so a file that is kept now can go later.

These rules always hold:

- The agent deletes only files a source reads, and only in the folders the host's policy lists in `deletionRoots`. Outside the conventional root, the source must also allow it (**Delete uploaded files**).
- A file a process holds open for writing is never deleted. So the current log file stays until its writer closes it.
- A file with more than one name (a hard link), a link, or a file the agent could not fully check is never deleted.
- The agent checks every 5 minutes.
- To keep undelivered files for good on one host, set `"deleteUndelivered": false` in its policy file.
- The quiet period is set by the policy's `minRetentionSecs` (despite its name), 3600 seconds by default.

A storage class whose retention is shorter than a day cannot take folder sources: HSM leaves them out, and the **Hosts** tab lists them under **Skipped sources**.

**After a delete, the store holds the only copy.** If you need logs for longer than the store keeps them, back up the store (VictoriaLogs partition snapshots; see the [VictoriaLogs documentation](https://docs.victoriametrics.com/victorialogs/)).

**HSM's own log.** HSM deletes its own old log files by age: the setting `Logs:RetentionDays` (in `Config/appsettings.json`, or the environment variable `Logs__RetentionDays`), 7 days by default, `0` for no limit. If an agent on the HSM server ships HSM's own log folder, set this to the retention of the class those lines go to, so the files are not deleted before the store has them.

**The hidden name (Linux).** To delete a file safely, the Linux agent first renames it to a hidden name, `.<name>.hsm-deleting`, checks it once more, then removes it. Sometimes another source of the product would read that hidden name. Then the file is kept, and the sensor of the file's own source, `Product logs/Sources/<source>`, reads `deletion off`. Its comment names the other source and the exclusion mask to add to it. The Windows agent renames nothing.

---

## Something is wrong

```mermaid
flowchart TD
  start["Logs do not arrive"] --> listed{"Configuration → Product logs,<br>Hosts tab: is the host listed?"}
  listed -- no --> fetch["It never fetched its configuration: check the key's<br>canSendLogs and productLogs in the agent's config;<br>on Linux, that hsm-linux-probe-logs is enabled"]
  listed -- yes --> state{"State current?"}
  state -- no --> problem["not applied: Problems says why,<br>for example the store's host is not in sinkHosts.<br>behind or unknown: wait a minute, then check the agent"]
  state -- yes --> skipped{"Is your source under<br>Skipped sources?"}
  skipped -- yes --> reason["The reason is next to it"]
  skipped -- no --> sensors{"Host sensors: Vector running,<br>Oldest undelivered small, Not read 0?"}
  sensors -- no --> vector["Vector is down or cannot reach the store:<br>read Errors and Configuration"]
  sensors -- yes --> sources{"Sources/&lt;source&gt; ok?"}
  sources -- no --> comment["Its comment says why;<br>Problems on the Hosts tab says it too"]
  sources -- yes --> query["Lines arrive: check the query,<br>and the .logs sensors of the stream"]
```

Look in this order: the **Hosts** tab first, then the host's own sensors, then the sensors of each source and stream. The sections below explain each step.


### Start with the Hosts tab

**Configuration → Product logs**, tab **Hosts**, lists every host that reports its logs. A healthy Linux server looks like this:

| Host | Product | Platform | Version | State | Problems | Skipped sources | Last seen |
|---|---|---|---|---|---|---|---|
| linux-server-1 | MyProduct | linux | 3f2a9c1d0e8b7a65 | current |  | convention:containers: No container names to include: the Linux agent ships only containers given by name (or name prefix). | 07.12.2026, 10:42:00 |

- **State** `current`: the host runs the latest configuration. `behind`: it runs an older one. `not applied`: it got a configuration it could not apply; **Problems** says why. `unknown`: it has not reported a version.
- **Problems**: why a configuration was not applied, and every source of the host that is not `ok`, as `<source>: <state> — <reason>`, in red for `error`. A source the host stopped reporting more than 5 minutes ago is not shown.
- **Skipped sources**: sources the host's configuration leaves out, with the reason: a source of the other platform, or one that is not complete yet. Here the containers source is left out because no container names are set, which is expected.
- A host that never fetched its configuration is not listed. Check the key's `canSendLogs` and `productLogs` in the agent's config; on Linux, that `hsm-linux-probe-logs` is enabled. A host whose policy does not list the store's host in `sinkHosts` is listed as `not applied`, and **Problems** names the host.

The **Products** tab, card **Hosts**, shows the same for one product, plus the configuration HSM composed for each platform.

### Read the host's sensors

Each host posts sensors every minute, in the folder `Product logs` under the agent's node of the product: `.probe/Product logs` for the Linux agent, `<computer name>/HSM Agent/Product logs` for the Windows agent.

- `Oldest undelivered`: how long the oldest unsent line has waited. It alerts above an hour. A broken delivery shows here first.
- `Undelivered bytes`, `Errors`, `Discarded events`: Vector's backlog and its trouble.
- `Undelivered files deleted`: files deleted without delivery (see above).
- `Not read`: how many sources or containers Vector does not read now; the comment names them. It alerts while it is above 0, once an hour (see below).
- `Vector running`: whether Vector runs. It turns to Timeout when the agent stops reporting.
- `Configuration`: the version applied, or what was not applied.
- `Sources/<source>`: the state of each source. Anything but `ok` has a comment that says why.

### A file is not deleted (Linux)

Run:

```bash
sudo hsm-linux-probe-logs --explain
```

It only reads: it changes nothing on the host. For each file it prints one line that ends with `DELETE` or `KEEP <reason>: <hint>`. The hint says what to do, or when the file will go.

### A file is not deleted (Windows)

The Windows agent has no `--explain`. Read the `Sources/<source>` sensors and their comments, and the agent's log: `%ProgramData%\HSM Agent\logs\hsm-agent.log`, or the Windows Application Event Log, source `HSMAgent`.

### Vector does not read a source or a container

Sometimes Vector keeps failing to read something: a file it cannot open, a journal it cannot read, a container whose log is damaged. The agent watches Vector's read errors. When the errors of one source keep growing (by 10 or more in half a minute, or in two half-minutes in a row), it reports that source as not read. A single error, for example on a log rotation, only counts in `Errors`.

You then see it in three places:

- the source's sensor `Sources/<source>` turns `error`, and its comment says what is not read;
- the host's sensor `Not read` shows how many sources or containers are not read, with their names in its comment, and alerts;
- the **Problems** column of the **Hosts** tab lists the source with the same reason.

It clears about a minute after the errors stop. For a file, the comment does not name it: Vector's own log does (on Linux, `journalctl -u hsm-vector`).

**A container whose log is damaged (Linux).** When Docker cannot read a container's log file, it answers each request with one error line, and Vector asks again at once: about 66 times a second, without end ([#2101](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/issues/2101)). The Linux agent stops this by itself. It stops reading that one container: the container is *held*. Every other container is read on. The comment of the containers source reads:

```
container shop-web (3e8c907de623) is not read: Docker cannot read its log and answers with an error line (21548 times in one pass); not read until it is recreated, its log file changes, or 2026-12-07 20:25 UTC
```

While a container is held, HSM gets no lines from it. The hold ends by itself when the container is removed or recreated, when its log file is replaced (rotated or cut), or at the time shown, an hour later. A container held again within a day is held twice as long each time, up to a day. To read it again sooner, fix the cause and recreate the container.

The Windows agent reports sources it does not read in the same way. It has no containers to hold.

### Containers without a log size limit (Linux)

The Linux agent has a sensor `.probe/Docker/Containers without log size limit`. It counts the containers whose Docker log has no size limit: their log grows until the container is removed, and nothing in HSM deletes it. The comment names them. A warning is sent when the count goes above 0.

To fix it, give the container's `json-file` log a `max-size`, or use the `local` log driver. Do it per container (`logging:` in the compose file) or for all new containers (`log-opts` in `/etc/docker/daemon.json`). The daemon's setting applies only to containers created after the change, so recreate the old ones.

---

## Technical details

Store settings, API, field rules, policy keys, limits and the `--explain` reasons: [product logs](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/blob/feature/2034-product-logs/aicontext/features/server/product-logs/feature.md), [troubleshooting reference](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/blob/feature/2034-product-logs/aicontext/features/server/product-logs/troubleshooting.md), [the store](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/blob/feature/2034-product-logs/aicontext/features/server/log-store/feature.md), [the Linux agent](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/blob/feature/2034-product-logs/aicontext/features/integrations/linux-probe/feature.md), [the Windows agent](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/blob/feature/2034-product-logs/aicontext/features/agent/feature.md), [ADR-0026](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/blob/feature/2034-product-logs/docs/decisions/0026-product-logs-vector-and-victorialogs-set-up-by-hsm.md).
