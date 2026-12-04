# Initiative: Product logs in HSM

> Owner: shared | Last reviewed: 2026-12-04 | Status: Draft for owner review | Canonical: no

Epic: #2034. Steps 0 to 9 of the work breakdown are issues #2035 to #2044, in that order. Integration branch: `feature/2034-product-logs`. Step 0 is decided in ADR-0026 (`docs/decisions/0026-product-logs-vector-and-victorialogs-set-up-by-hsm.md`); where this plan and the ADR differ, the ADR wins.

## In short

**What a person gets**

1. An application does nothing for its logs: a container prints to standard output, a service writes its files.
2. What to read is set in HSM, on the product's page: folders, Windows events, the system journal, containers. Only HSM administrators set it.
3. Logs belong to a product by its **name**: every line carries the name of its product, and "the logs of a product" are the lines with that name. A product may have several names, for example the one its logs already carry in the store.
4. On the hosts the HSM agent installs and looks after everything. Nobody goes to a host.
5. A log file is deleted from the host only after it has reached the server, and after the same time the server keeps it (usually 2 months). A file that was not uploaded is never deleted.
6. How logs are parsed, and which fields are taken out, is set in HSM in one place.
7. How long a log is kept is chosen in HSM: each log goes to a storage class with its own retention.
8. People read logs in the VictoriaLogs web UI opened from HSM; an AI agent asks HSM where the logs are.
9. Alerts on logs ("the log went silent", conditions on its content) go to Telegram like sensor alerts.

**What is built**

- **HSM server**: the log names and the source list of a product, parsing rules, log intake, the connection to VictoriaLogs, sensors made from logs, an administration page, a log catalog for AI agents.
- **Agents (Windows and Linux)**: install and update Vector, receive the source list and the retention from the server, report the state of each source and the health of Vector, and remove uploaded files once they are confirmed and old enough.
- **Ready-made tools, configured by HSM**: Vector on the hosts and at the server, VictoriaLogs as the store.

**What is not in this epic**

- A log store or a file reader of our own.
- Any change to the DataCollector; a Python package.
- A log viewer of our own.
- A separate retention for every product.

**In what order**

1. A prototype of the whole chain on one host.
2. HSM connects to the VictoriaLogs that already runs: reading, alerts, catalog. Nothing changes in how logs are written.
3. Hosts move to the agent-installed Vector, one at a time.
4. Parsing rules and the administration page in HSM.

## Problem

A developer who wants an application to be supportable has to arrange several things separately: metrics, crash dumps, logs, where each is stored, how long it is kept, who can read it and who is told when something goes wrong. HSM already takes sensor values, tables (ADR-0021) and large files such as dumps (ADR-0022) off the developer's hands. Logs are the missing kind of data.

Today logs are shipped by Vector, configured by hand on every host, to a log server that knows nothing about HSM products. Vector reads and ships well; what hurts is everything around it:

| What hurts today | Requirement | How it is met |
|---|---|---|
| Uploaded log files are never deleted and pile up on the host | A file leaves the host by itself, but only after it was uploaded and after the time the server keeps it | The agent allows removal only while delivery is confirmed; the period comes from the server |
| Vector does not know where the logs are; someone writes the folders into its configuration on every host | Nobody tells it | One folder by convention and the output of all containers |
| When a log format changes, the parser is updated on every server separately | One place to change parsing, a new field without touching hosts | Hosts do not parse; rules live on the HSM server |

## End Goal

The developer thinks about support as little as possible, and everything works out of the box:

- an application in a container prints to standard output and does nothing else;
- an application on a host writes its log files into the folder HSM names;
- sensors, files and dumps go through the DataCollector or a few HTTPS calls, as today.

HSM does the rest: **routing** (whose logs these are, where they are stored, who may read them), **auto-deletion** (on the host and on the server) and **alerts** through the existing alert and Telegram path.

HSM is the control panel over ready-made tools. Vector reads and ships, VictoriaLogs stores and searches, and HSM decides whose logs these are, who reads them, how they are parsed and when an alert is sent. HSM writes no code of its own for reading files, shipping or storing text.

### Reference cases (owner's examples)

**A small utility in Docker.** A Python utility that visits web sites, does something there and sends a Telegram notification on success; it runs as a container on a server, for a short time. It needs logs, images, sensors, TTL and alerts. It should print to standard output for logs, make one call each for a value and an image, and leave TTL, the alert and the Telegram message to HSM.

**Large long-running services.** They use both components: the collector inside the service for sensors, tables and dumps, and the agent on the host for host sensors and, through Vector, for the log files the service writes.

## Decisions already taken (owner, 2026-12-04)

1. HSM is the single place for sensors, tables, large files and logs.
2. No own text store is written. VictoriaLogs is the storage and search engine: either bundled in the HSM compose deployment or an existing instance HSM is pointed at.
3. Vector stays as the program that reads and ships logs on hosts. The HSM agent installs it and watches it. Nothing is edited per host.
4. The three shortcomings in the table above are the requirements.
5. A log file is deleted from the host only after its content has reached the server, and when it is as old as the server's retention for it (usually 2 months). A file that has not been uploaded is never deleted.
6. Parsing is changed centrally from the HSM server; a new field must not need a visit to the hosts.
7. HSM owns the link between a product and its logs, and provides routing, auto-deletion, alerts and Telegram notifications.
8. A product has a **product type** (for example `gateway`, `backend`, `hsm`). The type describes the log format; it is not a tenant.
9. One `trace_id` must be searchable across the products a request passes through, so everything one trace crosses lives in one tenant by default; the tenants of an existing store are kept as they are.
10. Different logs are kept for different periods.
11. Reading across stores is the reader's job: HSM tells an AI agent where the logs are and which API to use; the agent queries and merges.
12. People need the VictoriaLogs web UI (vmui) as well.
13. A Python package is not part of this epic for now. A utility sends values and files by calling the HTTP Sensor API itself; its logs need no code at all.
14. Whatever an application later needs to tell the host side goes only through the HSM server (see "Later").
15. HSM is the administration panel for Vector and for VictoriaLogs: which fields are parsed, how long data is kept, and what else an administrator needs. An administrator can also open the VictoriaLogs web UI.
16. The log sources of a product are assigned in HSM: an administrator sets folders and other sources, including ones the application knows nothing about, such as Windows events. A newer DataCollector will later report its own into the same list.
17. The first delivery is made without any change to the DataCollector.
18. Only HSM administrators edit the log sources of a product.
19. A product is tied to its logs by name. Every line carries the product's name; a product may have several log names, and by these names HSM knows which lines are its logs.
20. Secrets do not belong in logs, but where an application still writes them the intake masks them with a rule of the product type, as the hand-made host configurations do today (owner, 2026-12-05). The rule runs before the intake's disk buffer, so an unmasked credential exists at the server only in the intake's memory. A default log-based sensor per product counts lines that still look like credentials after the rules, and its alert tells the developers to stop logging them.

## Non-Goals

- Code of our own that follows files, keeps positions, buffers or ships logs.
- A new connection of the collector session for logs, or a log API in the collectors.
- A log store, an index or a query language of our own; a query translator.
- A unified HSM log viewer or a server-side merge of results from several stores.
- Retention per product inside VictoriaLogs; it has one retention per instance.
- Propagating a trace id between applications.
- Changes to the format of dumps or to their path on the server (ADR-0022 stays as it is).

## Current Behavior

- **Logs**: Vector on hosts, configured by hand, ships to a log server outside HSM. The compose deployment (`app`, `caddy`) has no log store; adding one needs a new ADR.
- **Linux agent**: reads the Docker Engine API over the local socket for container sensors. **Windows agent**: embeds the native collector. Both are installed from a per-product bundle with a local configuration. The server sends directives to the Windows agent; the Linux agent takes none today.
- **Collectors**: values over the collector session; tables and large files over paired connections. No log path.
- **Product model**: no type or kind. Folders group products and carry chats, defaults and alert templates. Rights are per product.
- **Management surface**: `/api/v1` and `/mcp` behind `HsmApiToken`; a token mirrors its owner (ADR-0005).
- **Server-written sensors**: `TableFeedSensorsService` writes ordinary sensors under `.tables/` in customer products; alerts and Telegram work on them like on any sensor.
- **Python**: nothing; a script calls the HTTP Sensor API by hand.

## Proposed Direction

### Shape

```
host
  container output ----+
  /var/log/hsm/...  ---+--> Vector (standard configuration, installed by the HSM agent)
                              |  HTTPS 443, the agent's access key, disk buffer
                              v
server (compose)
  caddy --asks--> app         (key valid? which product name, which tenant)
    |
    v
  vector (intake)             (stamps the product name, applies parsing rules, picks the store)
    |
    +--> victorialogs-short
    +--> victorialogs-long

reader (vmui, AI agent) -> caddy --asks--> app (rights -> filter by product names)
                              +--> the same instances, native LogsQL API
```

### How a product is tied to its logs: by name

- Every log line carries the field `product` with the name of the product it belongs to. This one field is the whole link: the logs of a product are the lines whose `product` is one of its names.
- A product has a list of **log names**. The first is the product's own name in HSM, present without anyone setting it. An administrator adds others: the name under which the product's logs are already stored, the names of several services that make up one product, a former name.
- A log name belongs to one product. Product names in HSM are already unique; the same check covers the added names, because the name decides who may read the lines.
- New lines are stamped by the intake with the first name of the product the access key belongs to. A sender cannot set or change the field.
- Renaming a product does not touch stored lines: the old name stays in the list, new lines get the new one, and a query for the product covers both.
- Everything that speaks about "the logs of a product" uses the list: the link to vmui from the product page, the filter of the read gate, the log catalog, the sensors made from logs.
- The field that holds the name is a setting of the store connection: `product` in a bundled store, and in an existing store the field its lines already use. The intake writes the name into that field and every query filters on it, so old and new lines of a product are found together. Below, `product` stands for that field.
- With an existing store HSM lists the values found in that field, attaches those equal to a product name by itself and shows the rest to the administrator to attach or leave. Nothing is rewritten in the store.

### On the host: one standard configuration

Every host gets the same base Vector configuration. The server address and the access key come from the agent's own configuration, and the list of what to read comes from HSM (next section). Nobody edits anything on a host.

Two sources are always there, with no setting at all (containers and files); the rest of the base configuration is fixed as well:

- **Containers**: Vector's Docker source collects the standard output and error of all containers through the Docker socket, with the container name, image and labels on every line.
- **Files**: one root folder by convention, for example `/var/log/hsm/<application>/<log>/` on Linux and `%ProgramData%\HSM\logs\<application>\<log>\` on Windows. One pattern over the root covers every application; the application and log names are taken from the path. A container writes there through a volume.
- **Deletion**: the agent removes a file, Vector never does. A file goes when all of it has been confirmed by the server, it has not changed for at least the retention of the storage class of that log, no process holds it open for writing, and no other file has the same fingerprint (ADR-0026, points 9 and 10). HSM sends the period to the agent with the source list, so a host keeps a file at least as long as the server keeps its lines, and longer while it is written or not yet delivered.
- **Delivery**: files are sent with acknowledgements, a memory buffer and retries on every refusal, so Vector's read position of a file moves only after the server took its lines and the file itself is the buffer; container output goes through a disk buffer. The server counts lines as taken once they are in the intake's disk buffer (ADR-0026, point 7).
- **No parsing on the host.** The only processing is deriving the application and log from the path and joining multi-line records with one generic rule. New applications are advised to write one JSON object per line, which needs neither joining nor parsing.

**The agent's part**: install the pinned Vector version from its bundle, run it as a service (Windows: a service the agent registers; Linux: a systemd unit), write each configuration file only after `vector validate` accepted it, keep the access key in a secrets file, update and remove it with the agent, and publish its health as sensors (running, lines sent, errors, how far it lags). An alert on the lag is part of the delivery.

All logs of a host belong to the product of that host's agent, as container sensors do today.

### Log sources of a product, set in HSM

A product has a list of **log sources**, kept in HSM and shown on the product's page. This is where "what to read" lives; the agent only carries it out.

| Kind of source | What is set | Example |
|---|---|---|
| Folder | Path, name masks, exclusions, whether uploaded files are deleted | The log folder of a service that cannot move to the conventional root |
| Windows Event Log | Channels and an event filter | Errors and warnings of `Application` and `System` |
| System journal (Linux) | Units | One service's journal |
| Containers | Which containers, by name, image or label | Everything except a noisy sidecar |

A source can come from three places, and they all end in the same list:

1. **An HSM administrator adds it**, for one product or for a product type, so that every installation of that type gets it. This is the first delivery, and it covers anything the application itself knows nothing about, such as Windows events.
2. **The conventional root and container output** are present on every host without being listed.
3. **A new DataCollector reports its own folders** (later). They appear in the same list marked as reported by the application; an administrator can switch one off or change it, and the administrator's setting wins.

From the list to the host, only through the server: the server sends each agent the sources of its product; the agent writes one Vector configuration file per source into Vector's configuration folder and removes the file when the source is removed; Vector reloads by itself. The agent reports back per source and host whether it is being read, how many lines came in, and what is wrong (folder missing, access denied, channel not found), and HSM shows that next to the source.

**The first delivery changes nothing in the DataCollector** (owner's decision): no new package, no new native collector release. Everything is in the server, the agents and the Vector configuration.

### Versions in the field: an old collector with a new agent

A DataCollector is built into an application and stays at the version the application shipped with, often for years. The agent updates itself. So the usual host has an old collector and a new agent, and the design must hold in that combination:

**Nothing in logs depends on the collector.** Everything new lives in the agent, the standard Vector configuration and the server. An application with a collector of any age, or with none, gets its logs collected the same way.

| On the host | Server | Result |
|---|---|---|
| Any collector or none, new agent | New, logs on | Logs are collected |
| Any collector, old agent | New | As today: nothing changes until the agent updates |
| New agent | Old, or logs off | Shipping stays off: the agent starts Vector only when the server says it takes logs |
| New agent that updated itself on a host installed long ago | New | The server switches shipping on with a directive; nobody visits the host |

Consequences:

- A service whose logs are not in the conventional folder gets its folder from the product's source list in HSM, whatever its collector is.
- The same holds for dumps. An application with a collector too old to upload large files, or with none, puts dumps into a folder under the root and the agent uploads them with the large-file function it already contains.
- A feature that needs a new collector may only add convenience on top of something that already works without it.

### On the server: intake, rules, stores

- **Ingest gate**: Caddy asks a small endpoint of the app whether the access key may send logs; the app answers with the product's first log name and the tenant. Caddy passes the request on with these as trusted values. A plain script without Vector can post lines to the same address with its key.
- **Intake**: a Vector instance inside the compose deployment. It answers a host once the lines are in its disk buffer, never refuses a line because of its content (an unparsable line is kept as text), and stamps every line with fields the sender cannot set (`product`, `product_type`, `host`, `application`, `log`), applies the parsing rules and writes to the store chosen by the rules. Log bytes do not pass through the app process.
- **Stores**: one VictoriaLogs instance per **storage class**, each with its own retention and disk cap, not published outside the compose network. First delivery: two classes; a rule sends an application's log to the long one, everything else goes to the short one. The class is chosen per application and log, never per line, so a file has one retention.
- One tenant for the installation by default, so `trace_id` search works across products. A tenant number is stored on the folder (default: the shared one) because logs cannot be moved between tenants later.

### The store: bundled or already existing

HSM works with VictoriaLogs in either of two ways, chosen in the server settings:

- **Bundled**: the instances run in the HSM compose deployment, as drawn above. For a fresh installation.
- **Existing**: HSM is given the address of a VictoriaLogs that already runs elsewhere, with a login to write and a login to read. Nothing is installed there and no data is moved. Its shippers, tenants, logins, retention and web UI keep working exactly as before; HSM becomes one more writer and one more reader.

With an existing store:

- A product finds its stored logs by its log names; HSM also keeps the tenant where they are. Tenants are taken as they are; a reader who needs a trace across tenants queries each, as across storage classes.
- Reading stays under that server's own access system at first. HSM links to its web UI and uses its read login for the catalog and for sensors from logs. Putting reading behind HSM's rights is a separate, later decision.
- The intake runs next to HSM in both cases and writes to whichever store is configured, so hosts always send to the HSM address.

### Parsing is changed in one place

Rules are kept on the HSM server, per product type, and selected by the application name. HSM generates the intake configuration from them; the intake picks up the change by itself, without a restart, and applies it to new lines from all hosts at once.

A new field can be had in two ways, neither of which touches a host:

| | In the query | In a rule |
|---|---|---|
| How | LogsQL extracts it while reading (`extract`, `extract_regexp`, `unpack_json`, `unpack_logfmt`) | A rule on the server extracts it at intake |
| Old logs | Yes, the raw line is stored | No, only lines received after the change |
| Cost | Paid on every query | Paid once |
| Use | An investigation, a first version of an alert | A field used all the time |

Three conditions keep this safe:

- the raw line is always stored untouched, so a wrong rule loses structure and never data;
- a rule is checked against sample lines before it is applied; a rule that fails on a line leaves that line as text and counts it; a configuration that does not validate is not applied and the last good one stays;
- the fields that say whose line it is (`product`, `product_type`, `host`, `application`, `log`) are set by the intake and are never produced by a rule.

### Readers

- **Read gate**: Caddy asks the app, which resolves the principal (web session or API token), computes the products it may read and answers with a mandatory filter: `product` is one of the log names of those products. Where those products lie in more than one tenant the answer is a filter per tenant; step 0 settles how vmui chooses the tenant. No answer means no access.
- **People**: the VictoriaLogs web UI (vmui) of each class is served at the HSM address under the HSM login, for example `/logs/short/select/vmui`. It is the full vmui, not a reduced view. It is opened directly or from a product or sensor page with the product, application and time range filled in.
- **Administrators** get vmui with no product filter: every product, every field, any LogsQL query. What nobody gets is the port of VictoriaLogs itself, because it has no login of its own.
- **AI agents**: a log catalog in `/api/v1` and `/mcp` returns per product: the streams that exist, the query address and query language of each class, retention, common fields and the saved queries of the product type. The agent uses the native query API with its token, queries each class and merges by time.

### Administration in HSM

HSM is the administration panel for both tools, Vector and VictoriaLogs. An administrator works on one page of HSM and does not edit their configurations.

| What the administrator sets or sees | How it takes effect |
|---|---|
| The log names of a product, and the names found in the store that belong to no product | At once, for reading; new lines get the product's first name |
| The log sources of a product or product type: folders, Windows event channels, journal units, containers; the state of each source on each host | Within seconds on every host of the product; nobody visits a host |
| Which fields are parsed, per product type and application, with a preview on recent lines | At once, for new lines (intake rules) |
| How long a log is kept: the storage class of each application or log | At once, for new lines (intake routing) |
| What is not kept at all: drop a level or a noisy application, limit a product's rate | At once (intake rules) |
| Saved queries and log-based sensors of a product type | At once |
| Who writes how much: volume per product, application and log; disk used and oldest day kept per class | Read from the stores |
| Health of the host side: Vector on each host, its lag and errors | Read from sensors |
| Deleting stored logs by filter (a leaked secret, a removed product) | An explicit action with confirmation; slow, because the store rewrites data |
| The retention and disk cap of a storage class itself, and the number of classes | A deployment setting (`.env`), applied by recreating that container; HSM shows it and does not change it |

The last row is the limit: VictoriaLogs takes its retention when it starts, and the HSM app does not restart containers. So "keep this log longer" is done by moving it to another class, which is immediate; changing what a class means is a deployment change.

### Sensors and alerts from logs

No new sensor type. A background service (same pattern as `TableFeedSensorsService`) asks the store on a period and writes ordinary sensors into the product:

- **Stream sensors**, created automatically: lines per period for every (application, log) the store has seen. A TTL policy on such a sensor is the "log went silent" alert, and its page links to the log in vmui.
- **Log-based sensors**: a saved statistics query with a period, defined in the product type. Existing policies, folder alert templates, schedules and chats apply.
- **The pipeline itself**: store disk, intake rate, rejected requests, lines a rule failed on, and Vector health per host are diagnostic sensors, never silent gaps.

### Another store later (for example Elasticsearch)

Not planned. With Vector as the intake, writing to another store is one more output in the generated configuration. Reading is the expensive part: another query language for every saved query, and a read gate designed around what that store offers. To keep the option cheap, the log catalog names the query language of each store, saved queries carry the name of their language, and field names in the HSM contract are neutral.

### Later, only if the first delivery shows the need

- A service that must have its logs in its own product on a shared host.
- A new DataCollector that reports its own log folders and log format into the product's source list, and offers a call that returns the conventional folder. A convenience over what an administrator can already set in HSM.
- A Python package for utilities: one line each for a value, a file and a sensor registration, sent before the process exits. Postponed by the owner; it is independent of everything in this epic.

A source reported by a collector needs matching an application to its host, and a source of one product read by the agent of another needs a rule for which agent may read for which product. Neither is built before it is needed.

## Introducing it where VictoriaLogs and HSM already run

The rule for every phase: both systems keep working with what they hold today, and the phase can be undone by removing a setting.

| Phase | What changes | What stays untouched | Undo |
|---|---|---|---|
| A. Upgrade HSM | An ordinary server release. New fields on products and access keys are additive; with no store configured the log features are off | Every product, sensor, key, alert, chat and history; VictoriaLogs is not touched at all | Previous server version |
| B. Connect the existing store, read only | The address and read login in HSM settings; the field that holds the name; products attached by name to the logs the store already holds | Shippers, tenants, logins, retention and web UI of the store | Remove the setting |
| C. Sensors and alerts from logs | Stream sensors and log-based sensors appear in the products; alerts go to the existing chats | The store only receives queries | Disable the sensors |
| D. Intake next to HSM | A write login for the intake on the store; one host at a time switches its Vector to the standard configuration and the HSM address, side by side with the old one until the results match | Hosts not yet switched ship as before; old data stays where it is | Switch the host back |
| E. Rules and administration from HSM | Parsing moves from host configurations into HSM rules | Stored logs; their fields do not change retroactively | Previous rule set |
| F. Optional | Reading behind HSM's rights; one tenant for new data; more storage classes | Decided one by one, none is required | — |

Phases A to C change nothing in how logs are written, so they carry the least risk and already give alerts, the catalog and links. The standard configuration of phase D must produce the same stream fields as the hand-made configurations it replaces, otherwise old and new lines of one log look like different streams; the inventory of step 0 fixes this.

## Open decisions (owner)

| # | Question | Recommendation |
|---|---|---|
| 1 | The conventional folders. | `/var/log/hsm/<application>/<log>/` and `%ProgramData%\HSM\logs\<application>\<log>\`. |
| 2 | All logs of a host go to the product of that host's agent. | Yes for the first delivery; a service's own product is in "Later". |
| 3 | Which containers are read. | All that the agent already monitors. Their output becomes readable by everyone who sees the host's product. |
| 4 | Storage classes and their retention. | A `short` class of 2 months (the default) and a `long` class of 365 days, configurable. |
| 5 | Who may read a product's logs. | Everyone who may see the product, as with large files. |
| 6 | Query address for readers: through the HSM gate, or VictoriaLogs directly. | Through the gate; direct access has no authorization. |
| 7 | Where parsing rules live. | In HSM's own storage, edited on the administration page and through REST and MCP with the journal, so that an AI agent acting for an administrator can add a field. Files in the server's configuration folder only as the shipped defaults. |
| 8 | Is the log store part of the HSM backup? | Off by default; when on, VictoriaLogs partition snapshots (consistent and fast in step 0). The host keeps its files as long as the server keeps the log, so for file logs the server is not the only copy; container output has no such second copy beyond Docker's own rotation. |
| 9 | How we know it works. | No Vector configuration is edited by hand on any host for a month, and an AI agent investigates one real incident using HSM alone. |
| 10 | Dumps of applications with an old collector or none: a dumps folder under the root, uploaded by the agent. | Yes; it then becomes a step of its own after step 5 (no step owns it until decided). The agent already contains the large-file function. |
| 11 | Deletion of uploaded files in a folder assigned in HSM (outside the conventional root). A wrong mask would delete files that are not logs. | Off until switched on for that source; on by default only under the conventional root. |
| 12 | Secret masking. | **Decided 2026-12-05:** masking rules at the intake, per product type, before the disk buffer; a warning sensor for what no rule masked (decision 20). |

## Work Breakdown

| Step | Scope | Notes |
|---|---|---|
| 0 | Prototype and ADR | Done: ADR-0026 and `docs/initiatives/product-logs-prototype/`. Vector was run on Windows as a normal process, not as a service; the service and the Linux host process are verified in step 5. Planned scope: One chain end to end on a Linux Docker host: standard host configuration, ingest gate, intake, one store, vmui behind the read gate; and on one Windows host: Vector as a service, a file held open by its writer, one Event Log channel. Settles the unverified points below; takes an inventory of the Vector configurations in use and turns them into the standard configuration and the first rules; chooses how "never delete what was not uploaded" is enforced on the host; finds the field that holds the product name in the stored logs; measures disk per GiB of real logs and the load of the intake. Output: ADR, glossary terms. |
| 1 | Store connection and intake | The store setting in both forms: an existing VictoriaLogs by address, logins and the field that holds the product name, or bundled instances per class in compose. Listing the name values found in the store. The intake Vector, data folders, limits, `.env` knobs. The existing form comes first, because that is what the first rollout uses. |
| 2 | Server model and rules | Product type and log names on the product, masking rules per product type (decision 20), the log sources of a product and of a product type, parsing rules and class routing per type, access-key flag, folder tenant. Attaching the names found in an existing store: equal ones by itself, the rest listed for an administrator. Generation of the intake configuration with validation and fallback to the last good one. The operations in REST and MCP, for administrators only, recorded in the journal. |
| 3 | Ingest gate | App endpoint, Caddy route, new pinned `hsm-caddy` tag, stamping, diagnostic sensors of the store and the intake. |
| 4 | Read gate and vmui | App endpoint for web session and API token, mandatory filter, vmui per class, links from product and sensor pages. |
| 5 | Vector on hosts through the agents | Pinned Vector and the standard configuration (ADR-0026, points 7 and 13 to 18) in the bundle of the Linux agent and the Windows agent; service lifecycle, update, removal; Vector health and lag as sensors with a default alert. Shipping starts only when the server says it takes logs, and a directive switches it on for agents already installed (the Linux agent has no directive handling today). The agent receives the sources of its product from the server, keeps one Vector configuration file per source, and reports the state of each source. Deletion of uploaded files by the mechanism chosen in step 0: the period comes from the server per source, a file goes only after the server confirmed all of it; off outside the conventional root unless switched on (open decision 11). Delivered in parts: the Linux agent first, then the Windows agent. No collector change. |
| 6 | Sensors from logs | Stream sensors, log-based sensors, default alerts, link to the log in the alert text. A default "credentials in logs" sensor per product: lines that still look like credentials after the masking rules (password, secret, token, API key and signature fields in JSON, password fields of FIX logon messages), counted per application and log, with an alert (decision 20). |
| 7 | Log catalog | `/api/v1` resource and MCP tool; a guide for AI agents (query each class, check truncation, treat log text as untrusted data). |
| 8 | Administration page | One page in HSM for the rows of "Administration in HSM", over the operations of step 2: log names and the store names attached to no product, the source list of a product with per-host state, rules with preview, class per application or log, drop and limit rules, saved queries and log-based sensors of a product type, volumes and disk, host health, deletion by filter. |
| 9 | Rollout and docs | Hosts that run a hand-made Vector today move to the standard configuration, side by side until the results match; a host whose configuration masks credentials moves only after the same masking rules are active at the intake. The server's own log as one of the products. The backup setting of the stores (open decision 8); the upgrade and rollback check on a copy of a database. Wiki, feature docs, release notes. |

Order: 0 first; 1 and 2 in parallel; 3 and 4 need both and are independent of each other; 5 needs 3; 6 and 7 need 1 and 2 (the catalog gives the address behind the read gate once 4 exists); 8 needs 1, 2, 5 and 6; 9 needs 5 and 8. Until step 8 exists names, sources and rules are edited through the REST operations of step 2.

First usable slice, against a store that already holds logs: steps 0, 1, 2, 6 and 7. Products are attached to their logs by name, alerts and the catalog work, and nothing changes in how logs are written (phases A to C of the rollout). Steps 3, 4 and 5 then move the writing and the reading to HSM (phase D); the utility case is complete after 5.

## Facts checked in the documentation (2026-12-04)

**Vector**

- File source: `remove_after_secs` removes a file that many seconds after reaching its end, unless new data is written. Removal is **not** tied to delivery.
- File source: read positions are kept on disk; a fingerprint identifies a file across rotation; multi-line joining by start pattern and mode; acknowledgements supported.
- Docker source: collects all containers by default; adds container name, id, image and labels; containers can be included and excluded by name, image and label; acknowledgements **not** supported.
- An agent on each host that only forwards and a central instance that processes is a documented and recommended layout.
- The configuration is reloaded on change (`--watch-config`) and can be split across the files of a directory (`--config-dir`).
- Windows: an MSI installer exists (step 0: it installs no service and adds nothing over the zip, which is what the agent ships).
- Windows Event Log source: exists, marked beta, Windows only; channels and an XPath event filter; read position kept across restarts; a source lists several channels, but a channel may be in only one source (step 0).
- System journal source: stable; by unit; read position kept; needs `journalctl` and the journal group.
- File source: several include patterns and an exclusion list; `remove_after_secs` is set per source, so one folder can be cleaned and another left alone.
- A configuration directory with one file per component is supported, the file name being the component id.
- Per-source counters of received events are available as internal metrics and can be exposed for a local scraper.
- Sending to VictoriaLogs is documented, with the tenant in request headers.

**VictoriaLogs**

- A query addresses exactly one tenant; there is no cross-tenant query.
- Retention is per instance only.
- All query endpoints accept `extra_filters` and `extra_stream_filters`, applied to every subquery.
- Fields can be extracted at query time; the documentation advises parsing at ingestion for fields used often. Nothing in the pages read describes parsing inside VictoriaLogs at ingestion.
- Deletion by filter exists behind a flag; it rewrites stored data and is not meant for routine use.

**Settled in step 0**

Every point that was left open here was tried in the prototype; the answers, with numbers, are in ADR-0026 and in `docs/initiatives/product-logs-prototype/`. Still not run: Vector as a Windows service and as a Linux host process (step 5), a full intake disk buffer, the web UI's tenant list with two tenants, a slow app behind the ingest gate.

## Risks

- **A third-party program on customer hosts.** Version pinned and checked in the bundle, licence confirmed in step 0, updates owned by the agent release.
- **The agent reads Vector's internal state.** The deletion rule relies on Vector's checkpoint file and its fingerprint of a file's first line, both internal. The Vector version is pinned, and the bundle tests check the agent's fingerprint against real checkpoints; every Vector update repeats them.
- **Files that start with the same line.** With the default fingerprint (the first line) Vector reads only one of them (a fixed banner, a CSV header). The agent reports it as the source's state; such a source fingerprints more lines or skips the header.
- **An invalid configuration file stops Vector from starting.** The agent validates every file before it enters the watched folder.
- **A host keeps a file the server never took.** Shipping broken for longer than the retention means files pile up instead of being lost; the lag sensor and its alert are what surface it.
- **Stored lines that carry no product name, or one name used by what are two products in HSM.** They cannot be attached by name. Step 0 counts them in the existing store; such lines stay readable to administrators only until their shipper is switched to the standard configuration.
- **Hosts keep a log as long as its storage class does** (2 months by default, up to a year for the long class). The disk a service needs for its logs grows to that; the host's free-space sensor and alert already exist.
- **Container output has no acknowledgements.** What a container prints while Vector is stopped or restarting is never read, and the last line of every container arrives twice (the intake drops the repeat). Docker's own log file on the host remains the fallback, with Docker's rotation.
- **The server tells a privileged agent what to read.** Whoever can edit a product's sources can have any readable file of its hosts uploaded into that product, and with deletion switched on, removed. Editing is limited to HSM administrators (owner's decision), every change is in the journal, and deletion outside the conventional root is off unless switched on per source.
- **The Windows Event Log source of Vector is marked beta.** It worked in step 0 without admin rights, without loss or duplicates across a restart and a crash; a channel may be in only one source.
- **Names on a host are trusted.** Any process on the host can write into another application's folder under the root. Product fields are safe; the application name inside one host is not.
- **The intake is one point.** A bad rule set must never stop intake: validation before applying, fallback to the last good configuration, raw line always kept.
- **One generic multi-line rule will join some records wrongly.** The raw text is still stored; JSON lines avoid the problem.
- **Isolation inside one tenant rests on the read gate.** Fail-closed gate, authorization matrix tests, Caddy configuration tests; a tenant per folder remains available. In step 0 no way around the forced filter was found. The filter has a size limit (about 700 names by default), raised in the bundled store; query duration and concurrency limits are set, because a reader can run very heavy queries.
- **Shared disk and retention.** One noisy product can push everyone's old logs out when the disk cap of a class is reached. Per-product volume sensors and alerts.
- **Log content.** Logs may contain secrets and are attacker-influenced text. HSM does not redact them; readers and AI agents treat them as data. vmui shares the origin with the HSM UI.
- **Compatibility-sensitive changes**: persisted product and access-key fields, bundle contents of both agents, compose files of existing installs, the Caddy image and app endpoints that must match.

## Verification

- Step 0 prototype kept as a compose integration test: a line printed in a container and a line written under the root are found in the store with the right product fields.
- Gate tests: wrong key, key without the flag, foreign product, stamped fields cannot be overridden; names, sources and rules are refused to a non-administrator, by session and by token; anonymous, viewer, manager, administrator, read-only and read-write token for reading; Caddy configuration tests for refused and rewritten requests.
- Isolation: lines sent with the key of product A are not returned to a principal of product B; one `trace_id` written by two products is found by one query.
- Rules: a changed rule takes effect without touching a host; a rule that fails leaves the line as text and counts it; an invalid rule set is refused and the previous one stays.
- Link by name: a product with two log names shows the lines of both and of no other product; in an existing store, lines written before HSM and lines written through the intake are found by one query; a name cannot be given to a second product; after a rename old and new lines are found together; a reader without rights to a product gets none of its names in the filter.
- Host: a file older than the retention is removed only if the server confirmed all of it; with the server unreachable nothing is removed however old; a file whose last lines are still in the buffer is not removed; a file being written is never removed; Vector stopped or lagging raises the sensor and the alert; agent install, update and removal leave no Vector behind.
- Sensors from logs: a stream sensor appears by itself, its TTL alert fires on silence and reaches a test chat; a store outage raises the diagnostic sensor.
- Agent installation end-to-end smoke extended on Linux and Windows.
- Sources: a folder added in HSM is read on every host of the product without touching a host; removing it stops the reading; a missing folder or a denied access shows as that source's state; a Windows event channel added in HSM delivers events.
- Version matrix: an application built with the oldest supported collector, and one with none, next to a new agent: logs arrive. A new agent against a server without the log feature: Vector is not started. An agent that updated itself: shipping starts after the directive.
- Side-by-side run with a hand-made Vector on one host before it is replaced.
- Upgrade and rollback on a copy of a production database: every product, sensor, key and alert is the same after the upgrade, and the previous server version still starts on that database after the new one has run.
- Existing store: after phases B and C its shippers, logins and web UI behave as before, and the only new traffic is queries from HSM.
- Measured numbers from step 0 recorded in the ADR.
- Docs: glossary terms (product type, storage class, log intake, standard host configuration, stream sensor, log-based sensor, log catalog) in `aicontext/glossary.md` before use; feature docs updated with each step.
