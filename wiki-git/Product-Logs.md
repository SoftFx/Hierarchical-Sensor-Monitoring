# Product Logs

> You need HSMServer 3.46.36 or later (the **Configuration** menu has **Product logs**) and, on each host, the HSM Linux agent 0.18.14 or later or the HSM Windows agent 0.9.14 or later. The server may offer an older agent for download, so check on the host: `hsm-linux-probe --version` or `hsm-agent.exe --version`.

The log files of your applications, from all your hosts, end up in one place where you can search them. You say once, in HSM, what each application writes and how to read it. HSM then sets up the hosts.

This page is for the administrator of HSM and of the hosts. A developer whose application should report its own logs reads [DataCollector Product Logs](DataCollector-Product-Logs).

| Word | Meaning |
|---|---|
| **Store** | The log database that keeps the lines, VictoriaLogs. HSM can run it for you. |
| **Agent** | The HSM agent on a host. It runs **Vector**, the program that reads the files and sends the lines to the store. |
| **Module** | One part of a product that writes logs, such as `Api`. It has one log folder on a host. |
| **Kind** | One sort of log file in that folder, such as `event`: a name and a file mask. The page calls it a **category**. |
| **Parsing** | How the lines of a kind are read: where a record starts, and which fields to take out of it. Optional. |
| **Product type** | A named set of modules and kinds. Products that run the same software share one. |

---

## First setup

The example: the product `Billing` runs on the Linux host `web-1`. Its module `Api` writes `*.log` files to `/srv/billing/api`.

You need to be an HSM administrator and root on the host. HSM runs with Docker Compose, as in [Installation](Installation), and the host reaches it over HTTPS.

### 1. Start the store

On the HSM server, in the folder with `docker-compose.yml`:

1. Add two lines to `.env`. If it already has a `COMPOSE_PROFILES` line, add `product-logs` to that line after a comma.

   ```
   COMPOSE_PROFILES=product-logs
   HSM_LOGS_MODE=bundled
   ```

2. In `Config/appsettings.json`, find the section `LogStore`, which the server wrote at its first start. Change its `Mode` from `Off` to `Bundled` and leave the rest.
3. Run `docker compose up -d`.

*It worked when* the sensor `Log store/short/Available` of the product **HSM Server Monitoring** is true, about 2 minutes later.

### 2. Say what the module writes

Open **Configuration → Product logs**.

1. Tab **Logs of a type**: click **+ New type**, enter `billing` (lowercase) and click **Create**. The new type opens.
2. Click **+ Add module** under the tree, enter `Api` and click **Add**, then **+ category** at the module.
3. In the card on the right enter the category `event` and, in **Files to read**, the mask `*.log`. Only `.log` and `.csv` files are read.
4. Click **Save**.

Leave **Parsing** for later: without it every line is stored as it is. When you want it, **A record starts with** takes a regular expression for the first line of a record, so that a stack trace stays with its error. **VRL** takes a short script in [Vector's language](https://vector.dev/docs/reference/vrl/) that fills fields. The [developer's page](DataCollector-Product-Logs#net) has an example of both.

### 3. Give the product its type and the folder

1. Tab **Logs of a product**: choose `Billing` at the top. Next to **Product type** click **change**, choose `billing` and click **Set**.
2. Click **+ Add module folder**. Enter the module `Api` and the folder `/srv/billing/api`. Click **Save**, which appears in the card's last row once you change something.

The row now says `Waiting for hosts`.

**If the application reports its folder itself**, do not add the row: it appears by itself, with `Application` and the host under **Set by**. If the application also declares its kinds, you need neither step 2 nor a type.

### 4. Create a key for the agent

On the page **Product logs** click **Details** of `Billing`, then **Log key**. The site shows the key and the command for the host. The key only gets the log settings: it cannot send sensors. The same key serves every host of `Billing`.

Keep it like a password: with it, anyone can get the store's login for writing logs. An agent can create such a key with the [MCP](MCP) tool `create_access_key` and the permission `canSendLogs`.

Only administrators see log keys on the page **Access keys**.

**To replace the key on a host** without storing lines twice: add the new key, delete the line of the old one in the keys file (`/etc/credstore/hsm-linux-probe.product-keys`, or `%ProgramData%\HSM Agent\product-keys.txt`), restart the probe or agent, and only then block the old key on the server.

### 5. Set up the host

Each host's agent has a product of its own, here `web-1`, and serves `Billing` besides it. If the host has no agent yet, create the product `web-1`, click **Download Linux probe** (or **Download Windows agent**) on that product's page, and install the package.

**On Linux.** The supported system is Debian 13. See [Ubuntu](#ubuntu) before you use that.

1. In `/etc/hsm-linux-probe/config.json` add at the top level `"productLogs": {"enabled": true}`, and run `sudo systemctl restart hsm-linux-probe`.
2. In `/etc/hsm-linux-probe/logs-policy.json` put the host name of your HSM server into `sinkHosts`: `"sinkHosts": ["hsm.example.com"]`. The host sends logs nowhere else.
3. Allow the folder, start the log service, and add the key. The last command asks for the key of step 4.

   ```bash
   sudo hsm-linux-probe-logs --allow-folder /srv/billing/api
   sudo systemctl enable --now hsm-linux-probe-logs
   sudo hsm-linux-probe-logs --add-product-key
   ```

The folder must exist. Every folder above it must belong to root, and only root may write there; the log folder itself may belong to the application.

**On Windows**, for example with the folder `D:\Logs\Billing\Api`:

1. The package from the server does not contain Vector. Take `hsm-agent-vector.zip` from the [release](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/releases) of the same agent version and unpack it. Put its folder `vector` beside `install.cmd` before you run that. If the agent is installed already, run this in PowerShell as administrator: `& "$env:ProgramFiles\HSM Agent\hsm-agent.exe" --install --vector-from <unpacked folder>\vector`.
2. In `%ProgramData%\HSM Agent\config.json` add at the top level `"productLogs": {"enabled": true}`, and restart the service `HSMAgent`.
3. In `%ProgramData%\HSM\logs-policy.json` put the host name of your HSM server into `sinkHosts`.
4. In PowerShell as administrator, allow the folder and add the key of step 4:

   ```powershell
   & "$env:ProgramFiles\HSM Agent\hsm-agent.exe" --allow-logs-folder 'D:\Logs\Billing\Api'
   & "$env:ProgramFiles\HSM Agent\hsm-agent.exe" --add-product-key
   ```

Allowing a parent folder, such as `/srv/billing`, covers every module that logs below it later. HSM cannot allow a folder from the server. That is on purpose: whoever breaks into the server still cannot read other files of your hosts.

#### Ubuntu

Ubuntu is not supported yet ([issue 2194](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/issues/2194)):

- **22.04:** the package does not install.
- **24.04:** the agent starts but delivers nothing, because its default connection needs a newer libcurl. The setting `"transport": "http"` has not been tried there.
- **26.04:** the package installs; it has not been tested in full.

On 24.04 and 26.04 folders below `/var/log` are refused, because Ubuntu lets the group `syslog` write there. Other folders, such as `/srv/billing/api`, can be used.

### 6. Check it

On **Logs of a product**, the row of `Api` becomes `Read`, usually within a few minutes. Then click `Billing` in the product tree. Its info panel shows **Logs:** with the link **short**, which opens the store's web page with the lines of `Billing`. (The button **Open logs** in the module's row does not work yet.)

### What the states mean

On **Logs of a product**, each module has a state, with the reason under it:

| State | Meaning | What to do |
|---|---|---|
| `Read` | A host reads the folder. | Nothing. |
| `Waiting for hosts` | No host has said yet that it reads the folder. | Wait a few minutes, then look at the card below. |
| `Not allowed on this host` | The host's administrator has not allowed the folder. | On that host, run the command the row shows. |
| `No kinds` | Nobody said which files to read. | Add a kind for the module on **Logs of a type**. |
| `Problem` | A host cannot read a kind, for example because its VRL does not compile. Other kinds are still read. | Read the reason in the row. |
| `Not sent` | HSM sends the folder to no host. | Read the reason in the row. |
| `Refused` | An application reported a folder it may not report: [the conventional folder](#the-conventional-folder), a folder above it or one in it. No host reads it through this row. | Click **Remove**. The agent reads that folder for its own product without a row. For another product, add the folder by hand if it must be read. |

Below the table, the card **Hosts that ship this product's logs** lists the hosts whose agent serves the product:

| State | Meaning |
|---|---|
| `Applied` | The host runs the current configuration. |
| `Waiting` | The host has not applied the newest configuration yet. |
| `Refused` | The host cannot apply it. **What it means** says why: a folder or the store's address is not allowed there, or the key is blocked. |

If a host is missing from the card, its agent does not have the product's key. `Silent for …` means that its agent stopped reporting. The card shows the host's name; `Unnamed host` is an agent that does not send one, an older version. A folder that an application on such a host reports stays `Waiting for hosts`, even when it is read.

### A second product on the same machine

`Reports` also runs on `web-1`. The agent is already there, so you only:

1. do steps 2 to 4 for `Reports`;
2. on `web-1`, allow its folder and add its key, with the same two commands as in step 5.

One agent takes the keys of up to 20 other products.

### A second machine

`Billing` also runs on `web-2`. Do step 5 there, with the same key of `Billing`. The agent on `web-2` needs a product of its own, `web-2`. On Linux, the rule is one product per host for the agent's own key: two agents with the same one write to the same sensors and appear as one row.

A folder you enter on **Logs of a product** is read on every host that serves the product. A folder an application reports is read on the host that reported it.

---

## How it works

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
  apps -- "log files" --> vector
  vector -- "log lines" --> store
  agent -- "fetches its settings" --> hsm
  agent -- "sets up" --> vector
  agent -- "reports state and sensors" --> hsm
  you -- "search" --> store
```

1. From the modules, kinds and rules of a product, HSM makes a **host configuration**: what to read, what to hide, where to send it.
2. The agent fetches it, has Vector check it, and applies it. If Vector refuses a new one, the last one that worked keeps running.
3. Vector reads the files, hides passwords by your rules and sends the lines to the store. The HSM application never handles a log line. With the bundled store the lines pass through the web proxy on the HSM machine, which is why the hosts send to HSM's host name.

Every line says whose it is: `product`, `host`, `module` and `kind`, and `product_type` when the product has a type. The lines of one product, host, module and kind form a **stream**. (An early build stored `application` and `log` instead of `module` and `kind`; lines stored then keep the old names.)

### What an application reports, and what you set

An application with an HSM collector can report its log folder and declare its kinds. You have the last word:

- **The folder.** Enter a folder for the same module on **Logs of a product**. Your row wins, on every host. The kinds the application declared are not used then, so the type must have them.
- **A kind.** On **Logs of a type**, declared kinds are marked `application`. **Override** copies one into the type, where you can change it. **Switch off** stops reading it on every product of the type. Then click **Save**.
- **A row nobody needs.** Rows do not disappear by themselves. Click **Remove**. A row an application reported goes at once, and comes back if the application reports its folder again. A row you entered goes when you click **Save**.

---

## More settings

### The store

The section `LogStore` of `Config/appsettings.json` sets the store. `Mode` is one of:

- `Off`: no product logs. This is the default.
- `Bundled`: HSM runs the store in its own Docker Compose. `.env` must then have `HSM_LOGS_MODE=bundled`; otherwise HSM keeps product logs off and writes an error to its log.
- `Existing`: HSM uses a VictoriaLogs you already run. Its settings are in the [technical details](#technical-details).

The store has **storage classes**. Each keeps lines for its own time, its **retention**. The bundled store has `short` and `long`. Lines go to `short`, unless you [choose another class](#which-storage-class-a-log-goes-to). `Bundled.PublicUrl` is the address the hosts send to; empty means your HSM server's own address.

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

Inside the store, lines are kept apart by **tenant**: a separate space, written as two numbers, `AccountID:ProjectID`. One tenant is enough for most installs.

A product's lines go to the tenant of the HSM folder the product is in (the folder in the product tree, not a folder on disk). A product folder without its own tenant uses the store's first tenant, `0:0` by default.

To give a product folder another tenant:

- With the bundled store, add the tenant to `Tenants` in `Config/appsettings.json`, separated by a comma (`"0:0,7:0"`), and run `docker compose up -d`. HSM creates a store login for it. Then run `docker compose restart caddy` so the web proxy loads that login; this briefly cuts the agents' open connections.
- On the **Products** tab, choose a product in that folder, fill in **Tenant of the folder** (`AccountID:ProjectID`) and click **Set**.

Do it before the folder's products read logs. After that the tenant is locked, because stored lines cannot move to another tenant.

### The host's policy file

Each host has a local policy file: `/etc/hsm-linux-probe/logs-policy.json` on Linux, `%ProgramData%\HSM\logs-policy.json` on Windows. It says what this host allows. HSM cannot widen it. Its main keys:

- `sinkHosts`: the store hosts Vector may send to. Until it names the store's host, the host sends nothing.
- `readRoots`: the folders that may be read. The command that allows a folder adds it here and sets up everything else it needs.
- `deletionRoots`: the folders the agent may delete in.
- `deleteUndelivered` and `minRetentionSecs`: see [When files are deleted](#when-files-are-deleted).
- `journaldUnits` and `containers` (Linux): which systemd units and containers may be read.

Each key holds a list of text values, except `deleteUndelivered` (`true` or `false`) and `minRetentionSecs` (a number).

Windows reads a change within 30 seconds. On Linux, after a change by hand, run:

```bash
sudo hsm-linux-probe-logs --write-unit-drop-ins && sudo systemctl daemon-reload \
  && sudo systemctl try-restart hsm-linux-probe-logs hsm-vector
```

### Your own Vector configuration on a host

For something HSM does not offer, put Vector configuration files of your own into the folder `local` on the host: `/var/lib/hsm-vector/local` on Linux, `%ProgramData%\HSM\vector\local` on Windows. Vector runs them beside HSM's, and HSM never changes them. While they contain an error, the agent changes nothing on the host and reports the error.

### Where you manage it

Everything is on the page **Configuration → Product logs**. Only administrators see it. The same can be done through the management API under `/api/v1` and through the [MCP](MCP) tools. An AI agent can write a template and its scripts for you: see [Setting up product logs](MCP#setting-up-product-logs).

The page shows two tabs, **Logs of a product** and **Logs of a type**. The other tabs (**Products**, **Names**, **Product types**, **Hosts**) are hidden for now: they still work, and open by their address, `/ProductLogs?tab=products`, `?tab=names`, `?tab=types` and `?tab=hosts`. The sections below that name them mean those addresses.

Under the card **Hosts that ship this product's logs**, **Host details** (folded) shows the agents of the product itself: each one's platform, version, whether it applied the configuration, its problem and its sources (how many are `ok`, the others by name), and for each platform how many sources its configuration leaves out. Hover over a count to see the list.

**Sources set in Advanced settings.** A product can also read logs through sources: journal units, containers, a folder such as `/var/log`, and the conventional folder. They are set on the **Products** tab, which **Advanced settings** opens. Both tabs show them, read-only:

- On **Logs of a product** each source is a row under its module, with what it reads, **Set by** `On the server` or `HSM convention`, and its state. A long list of units or containers is cut; hover over it to see all.
- On **Logs of a type**, for the product chosen in **State of** (it opens at the type's first product), the sources are modules and categories of the tree, marked `source`. Click one to see what it reads and its state. **Change in Advanced settings** opens the product's sources.

A source that names no module, such as the conventional folder or the containers, is shown under a module named after the product: a product without modules has one default module. So a product with no folder of its own still shows one module, never an empty table.

Every change is recorded in the **Journal**, under the kind `productLogs`.

A change reaches the hosts usually within a minute. Until a host has applied it, the card **Hosts that ship this product's logs** shows it as `Waiting`.

### Shown on the page, but not working yet

Four things on the tabs **Logs of a product** and **Logs of a type** are drawn in grey with a small italic mark and do nothing. They show what may come later. The name under **Windows events** is an example, not your data.

| On the page | Its mark | Until it works |
|---|---|---|
| The button **Open logs** next to the product's name | `not working yet` | Use the links in the product's info panel, see [Read the logs](#read-the-logs) |
| `— lines today` in the title of a category's card | `not working yet` | Nothing is counted. The dash means "not known", not zero |
| **Modules only on a product**, under the tree | `not working yet` | Open **Logs of a product** for each product of the type |
| **Windows events**, with the example category `system`, in the tree | `not in the first version`, `example` | This version has no setting for it on the page |

The page has no **Check** button for a parsing: a start pattern or VRL that does not work is found by the hosts, which report it per source.

---

## Other ways to read logs

Modules and kinds cover most applications. This part is for the rest: files the agent should delete after delivery, systemd units and containers. Each is a **source**, on the tab **Products**. Read a folder in one way only: read in two ways, its lines are stored twice.

A source can also belong to a product type: the **Sources** section on the tab **Product types**. Every product of the type reads it. To leave it out for one product, untick it under **Sources of the product type** on the tab **Products**.

### The conventional folder

Every product that reads logs also reads one folder by convention, the **conventional root**:

| Host | Folder |
|---|---|
| Linux | `/var/log/hsm/<module>/<kind>/<file>` |
| Windows | `%ProgramData%\HSM\logs\<module>\<kind>\<file>` |

The two folders above a file name its module and its kind. An application that writes there needs no row and no kind.

- The agent deletes the files there once they are stored: see [When files are deleted](#when-files-are-deleted).
- **If the agent serves more than one product, it reads this folder for its own product only** (server 3.46.12 or later). For another product use a folder of its own. If it must read this one, add it by hand: tab **Products**, **Own sources**, **the conventional root (change or switch off)**, **Add source**. Enter a mask for that product's modules, for example `billing/*/*`; without one the product gets the lines of every application that writes there.
- An application cannot report this folder, a folder above it or one in it, because it holds the logs of every product of the host. The server refuses the report, and the application gets the reason in `Collector errors` (server 3.46.13 or later). You can still enter such a folder by hand, but a folder below it is better left to the agent: with a row, its lines can be stored twice.

### A folder the agent cleans up

Use a source of kind `folder` when the agent should delete the files after delivery, or when you need to leave files out. On the **Products** tab, under **Own sources**, choose `folder` and click **Add source**. The card asks for:

- **Module** and **Kind**: the names its lines are stored under (`module` and `logKind` in the API, where a source's `kind` is the kind of source).
- **Path**: the folder, as an absolute path.
- **File masks** and **Exclusions**: which files to read and which to skip, one per line, relative to the folder. A `*` matches within one folder level: `*.log` reads the folder's own files, and `archive/*.log` the files of its `archive` folder.
- **Delete uploaded files**: whether the agent may delete its files once delivered.

Then click **Save sources**.

For example, an application that writes `/opt/billing/worker/*.log` and a noisy `debug.log` you do not want:

| Field | Value |
|---|---|
| Kind | `folder` |
| Module | `worker` |
| Kind | `main` |
| Path | `/opt/billing/worker` |
| File masks | `*.log` |
| Exclusions | `debug.log` |
| Delete uploaded files | ticked |

On the host, allow the folder as in [step 5](#5-set-up-the-host). For the agent to delete there, also add it to `deletionRoots` in [the host's policy file](#the-hosts-policy-file).

The agent only ever deletes files a source reads. Here, `debug.log` and any other file the masks do not name are never touched.

*It worked when* `{product="Billing", module="worker"}` finds its lines in the store. If not, see [Something is wrong](#something-is-wrong).

The same through the API. The call replaces the product's whole list, so send the sources you keep too, each with its `id` field as `GET /api/v1/products/<id>/logs` returns it in `sources`. A new source has no id: HSM gives it one. `disabledTypeSourceIds` lists the ids of the type's sources this product leaves out.

```bash
HSM=https://hsm.example.com
TOKEN=<your personal API token>     # user menu, Personal tokens, with Read-only not ticked
PRODUCT=<id of Billing>             # "id" in the answer of GET /api/v1/products
curl -s -X PUT -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  "$HSM/api/v1/products/$PRODUCT/logs/sources" -d '{
  "sources": [
    {"kind": "folder", "module": "worker", "logKind": "main",
     "path": "/opt/billing/worker", "include": ["*.log"], "exclude": ["debug.log"],
     "deleteUploaded": true}
  ],
  "disabledTypeSourceIds": []
}'
```

On Windows, write the path with a drive letter: `D:\Logs\Billing\Worker`.

A part of a mask (the piece between two slashes) that starts with a dot cannot hold a wildcard: `.*` is refused. Name such hidden files in full.

### systemd units (Linux)

Add a source of kind `journal` and list the units, one per line in **Units**. Through the API: `{"kind": "journal", "module": "scheduler", "logKind": "journal", "units": ["scheduler.service"]}`. HSM never ships the whole journal. The host's policy must allow the units in `journaldUnits`.

### Containers (Linux)

Every product has a second conventional source, `convention:containers`, for the output of Docker containers. It ships nothing until you name the containers:

- On the **Products** tab, under **Own sources**, choose **all containers (change or switch off)** and click **Add source**. This adds the conventional containers source to the list so you can edit it.
- In **Container names**, list name prefixes, one per line. In **Excluded names**, list the ones to leave out.
- Tick **Enabled** and click **Save sources**.

The module of each line is the container's name, and its kind the stream (`stdout` or `stderr`). The host's policy must allow the prefixes in `containers`. A name made only of the letters `a` to `f` and digits is refused, because it would also match container ids.

A product type can have a `containers` source of its own instead.

**How the Linux agent reads them (from 0.19.0).** It reads the log files Docker writes itself, from their read positions, like any log file. Lines written while Vector was stopped, before a rotation, or by a container that was made again under the same name are not lost. Vector has no access to the Docker socket. The limits:

- Only Docker's `json-file` logging driver (its default) and Docker's default folder `/var/lib/docker` are read. For anything else the source turns `error` and says why.
- A container that is created *and removed* within a few seconds can be missed. A service that crashes at start and is restarted by Docker keeps its container, so all its lines are read.
- A container is read from the time its name came into the product. What it logged before is not sent.

### Which storage class a log goes to

On the tab **Product types**, in the **Rules** section of a type, **Storage classes** has routes: a module and a kind (wildcards allowed) and the class they go to. The first route that matches wins. A log that no route matches goes to the type's **Default class (lines no route picks)**, set in the same card, or else to the store's first class. Click **Save rules** to keep the change. The class is chosen per module and kind, never per line, so one file has one retention.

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

*It worked when* new lines show `***`, usually after a minute.

Masking applies to new lines only. A secret already stored stays until its class's retention ends: HSM cannot delete lines from the store. Change a password that reached the logs.

If masking cannot handle a line (a JSON value nested more than three levels deep under a masked key), the line is stored as `[masking failed]` and marked `hsm_masking_failed: true`. Its text is never stored.

---

## Read the logs

With the bundled store, a product's info panel (click the product in the tree) shows **Logs:** with one link per storage class. The link opens the store's web UI, already limited to that product's logs. Anyone who can see the product in HSM can read its logs. The button **Open logs** on the tab **Logs of a product** does not work yet.

The web UI takes LogsQL queries. Some to start with:

All lines of the product in the last hour:

```
_time:1h {product="Billing"}
```

Lines with the word `error` from one module in the last day:

```
_time:1d {product="Billing", module="worker"} error
```

The lines of one host, newest first:

```
_time:1h {product="Billing", host="web-1"} | sort by (_time desc)
```

With an existing store, use that store's own web UI.

---

## Watch the sizes

**In HSM.** For every stream, HSM adds sensors under the product, in `.logs/<module>/<kind>/`:

- `Lines` and `Bytes`: how many lines and how many bytes of message text arrived in each 5-minute window;
- `Last line`: how long ago the last line came;
- `Rule failures`: lines a parsing or masking rule failed on.

The **Rules** section of a product type (tab **Product types** of the Product logs page) names each class with its retention and disk limit.

The product **HSM Server Monitoring** has `Log store/<class>/` sensors for each class: whether it is available, its free disk, what it stores, and lines it dropped.

**In the store.** Lines and bytes per module and kind, last day:

```
_time:1d {product="Billing"} | stats by (module, kind) count() lines, sum_len(_msg) bytes | sort by (bytes desc)
```

The largest products, last day:

```
_time:1d | stats by (product) count() lines, sum_len(_msg) bytes | sort by (bytes desc) | limit 20
```

`bytes` here is the message text before the store compresses it. On disk, plan for 40 to 90 MB per GiB of raw log lines.

---

## When files are deleted

**HSM never deletes the files of a module's folder**, as long as that folder is not below the conventional root. The application, or you, must clean them up.

This part is about the conventional root and the sources with **Delete uploaded files**. Their files exist only to be delivered, on Linux and on Windows alike.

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

**HSM's own log.** The product "HSM Server Monitoring" has the built-in template "HSM Server template": it reads the output of the container `hsm-server`, the name in the shipped compose files, which also turn that output on (`Logs__Console=true`). Two steps are yours, once, on the server's machine: allow the container in the agent's policy file (`hsm-server` in `containers`, see [The host's policy file](#the-hosts-policy-file)), and add a key of "HSM Server Monitoring" that may send logs (`sudo hsm-linux-probe-logs --add-product-key`). If your container has another name, change it in the template's module `server` and allow that name. Everybody who may see the product "HSM Server Monitoring" may then read this log, and it names users, products and addresses: check who has access to it first. HSM without Docker is not read this way. HSM deletes its own old log files by age: the setting `Logs:RetentionDays` (in `Config/appsettings.json`, or the environment variable `Logs__RetentionDays`), 7 days by default, `0` for no limit. If an agent on the HSM server ships HSM's own log folder, set this to the retention of the class those lines go to, so the files are not deleted before the store has them.

**The hidden name (Linux).** To delete a file safely, the Linux agent first renames it to a hidden name, `.<name>.hsm-deleting`, checks it once more, then removes it. Sometimes another source of the product would read that hidden name. Then the file is kept, and the state of the file's own source is `deletion off`. Its comment names the other source and the exclusion mask to add to it. The Windows agent renames nothing.

---

## Something is wrong

Look in this order:

1. **The module's row and the card below it** on **Logs of a product**. [What the states mean](#what-the-states-mean) says what to do.
2. **The host is not in the card.** Check, on the host, that the product's key is added, that the key has `canSendLogs`, that `productLogs` is enabled in the agent's `config.json`, and on Linux that `hsm-linux-probe-logs` is enabled.
3. **The row says `Read`, but no lines come.** `Read` means that the host runs the configuration. It does not mean that the folder has files. Check the folder, the mask, and that the application writes new lines.
4. **Still no lines.** Read [the host's sensors](#read-the-hosts-sensors): whether Vector runs, and how long lines wait for the store.

### What you see for which product

An agent reports in full about its **own** product: on the **Hosts** tab, and with a sensor for each source. About the other products it serves, such as `Billing` in the first setup, it reports one state per product: in the card **Hosts that ship this product's logs**, and in the sensor `Product logs/Other products` of its own product, which also gives the reason.

### The Hosts tab

**Configuration → Product logs**, tab **Hosts** (`/ProductLogs?tab=hosts`, hidden for now), lists every agent that reads logs for its own product, by its host name. A healthy Linux server looks like this:

| Host | Product | Platform | Version | State | Problems | Skipped sources | Last seen |
|---|---|---|---|---|---|---|---|
| web-1 | web-1 | linux | 3f2a9c1d0e8b7a65 | current |  | convention:containers: No container names to include: the Linux agent ships only containers given by name (or name prefix). | 07.12.2026, 10:42:00 |

- **State** `current`: the host runs the latest configuration. `behind`: it runs an older one. `not applied`: it got a configuration it could not apply; **Problems** says why. `unknown`: it has not reported a version.
- **Problems**: why a configuration was not applied, and every source of the host that is not `ok`, as `<source>: <state> — <reason>`, in red for `error`. A source the host stopped reporting more than 5 minutes before its last report is not shown, nor one the current configuration no longer has.
- **Skipped sources**: sources the host's configuration leaves out, with the reason: a source of the other platform, or one that is not complete yet. Here the containers source is left out because no container names are set, which is expected.
- A host that never fetched its configuration is not listed. Check the key's `canSendLogs` and `productLogs` in the agent's config; on Linux, that `hsm-linux-probe-logs` is enabled. A host whose policy does not list the store's host in `sinkHosts` is listed as `not applied`, and **Problems** names the host.

The **Products** tab, card **Hosts**, shows the same for one product, plus the configuration HSM composed for each platform; so does **Host details** under the hosts card on **Logs of a product**.

### Read the host's sensors

Each host posts sensors every minute, in the folder `Product logs` under the agent's node of its own product: `.probe/Product logs` for the Linux agent, `<computer name>/HSM Agent/Product logs` for the Windows agent.

- `Oldest undelivered`: how long the oldest unsent line has waited. It alerts above an hour. A broken delivery shows here first.
- `Undelivered bytes`, `Errors`, `Discarded events`: Vector's backlog and its trouble.
- `Undelivered files deleted`: files deleted without delivery (see above).
- `Not read`: how many sources or containers Vector does not read now; the comment names them. It alerts while it is above 0, once an hour (see below).
- `Vector running`: whether Vector runs. It turns to Timeout when the agent stops reporting.
- `Configuration`: the version applied, or what was not applied.
- `Other products`: the same for each other product the agent serves.
- `Sources/<source>`: the state of each source of the own product. Anything but `ok` has a comment that says why.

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

**A container that is not read (Linux).** The comment of the source names the container and the reason, for example:

```
container shop-web (3e8c907de623) is not read: its logging driver is 'local', and only json-file keeps the log where the agent reads it
```

The other containers are read on. Recreate the container with the `json-file` driver; the source is `ok` again within a minute.

The Windows agent reports sources it does not read in the same way. It reads no containers.

### Containers without a log size limit (Linux)

The Linux agent has a sensor `.probe/Docker/Containers without log size limit`. It counts the containers whose Docker log has no size limit: their log grows until the container is removed, and nothing in HSM deletes it. The comment names them. A warning is sent when the count goes above 0.

To fix it, give the container's `json-file` log a `max-size`. (The `local` log driver has a limit too, but product logs cannot read it.) Do it per container (`logging:` in the compose file) or for all new containers (`log-opts` in `/etc/docker/daemon.json`). The daemon's setting applies only to containers created after the change, so recreate the old ones.

---

## Technical details

Store settings, API, field rules, policy keys, limits and the `--explain` reasons: [product logs](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/blob/feature/2034-product-logs/aicontext/features/server/product-logs/feature.md), [troubleshooting reference](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/blob/feature/2034-product-logs/aicontext/features/server/product-logs/troubleshooting.md), [the store](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/blob/feature/2034-product-logs/aicontext/features/server/log-store/feature.md), [the Linux agent](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/blob/feature/2034-product-logs/aicontext/features/integrations/linux-probe/feature.md), [the Windows agent](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/blob/feature/2034-product-logs/aicontext/features/agent/feature.md), [ADR-0026](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/blob/feature/2034-product-logs/docs/decisions/0026-product-logs-vector-and-victorialogs-set-up-by-hsm.md).
