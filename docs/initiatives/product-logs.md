# Initiative: Product logs in HSM

> Owner: shared | Last reviewed: 2026-12-05 | Status: Draft for owner review | Canonical: no

Epic: #2034. Steps 0 to 9 of the work breakdown are issues #2035 to #2044, in that order. Integration branch: `feature/2034-product-logs`. Step 0 is decided in ADR-0026 (`docs/decisions/0026-product-logs-vector-and-victorialogs-set-up-by-hsm.md`); where this plan and the ADR differ, the ADR wins.

## In short

**What a person gets**

1. An application does nothing for its logs: a container prints to standard output, a service writes its files.
2. What to read is set in HSM, on the product's page: folders, Windows events, the system journal, containers. Only HSM administrators set it.
3. Logs belong to a product by its **name**: every line carries the name of its product, and "the logs of a product" are the lines with that name. A product may have several names, for example the one its logs already carry in the store.
4. On the hosts the HSM agent installs and looks after everything. Nobody goes to a host.
5. Log files on a host follow the **delivery-bound retention** (ADR-0026, point 12, amendment 2026-12-07): a file exists on a host only to be delivered, so it goes soon after the store has all of it; one that never reached the store is kept as long as the store keeps that log, then deleted too, with a log line and a sensor.
6. How logs are masked and parsed, and which fields are taken out, is set in HSM in one place; every host of the product type applies it.
7. How long a log is kept is chosen in HSM: each log goes to a storage class with its own retention.
8. People read logs in the VictoriaLogs web UI opened from HSM; an AI agent asks HSM where the logs are.
9. Alerts on logs ("the log went silent", conditions on its content) go to Telegram like sensor alerts.

**What is built**

- **HSM server**: the log names and the source list of a product, masking, parsing and class-routing rules per product type, the standard host configuration generated from them for each agent, the connection to VictoriaLogs, sensors made from logs, an administration page, a log catalog for AI agents. HSM configures; no log byte reaches its application.
- **Agents (Windows and Linux)**: install and update Vector, receive the standard host configuration from the server (sources, rules, store addresses, write logins, retention), report the state of each source, the rule version applied and the health of Vector, and remove log files by the delivery-bound retention.
- **Ready-made tools, configured by HSM**: Vector on the hosts, which masks, parses and sends straight to the store; VictoriaLogs as the store.

**What is not in this epic**

- A log store or a file reader of our own.
- Any change to the DataCollector; a Python package.
- A log viewer of our own.
- A separate retention for every product.

**In what order**

1. A prototype of the whole chain on one host.
2. HSM connects to the VictoriaLogs that already runs: reading, alerts, catalog. Nothing changes in how logs are written.
3. Hosts move to the agent-installed Vector, which sends straight to the store, one host at a time.
4. Rules and the administration page in HSM.

## Problem

A developer who wants an application to be supportable has to arrange several things separately: metrics, crash dumps, logs, where each is stored, how long it is kept, who can read it and who is told when something goes wrong. HSM already takes sensor values, tables (ADR-0021) and large files such as dumps (ADR-0022) off the developer's hands. Logs are the missing kind of data.

Today logs are shipped by Vector, configured by hand on every host, to a log server that knows nothing about HSM products. Vector reads and ships well; what hurts is everything around it:

| What hurts today | Requirement | How it is met |
|---|---|---|
| Uploaded log files are never deleted and pile up on the host | A file leaves the host by itself soon after it was uploaded; one that never was leaves after the time the store keeps its log, with a log line and a sensor | The agent applies the delivery-bound retention (ADR-0026, point 12); the retention comes from the server |
| Vector does not know where the logs are; someone writes the folders into its configuration on every host | Nobody tells it | One folder by convention and the output of all containers |
| When a log format changes, the parser is updated on every server separately | One place to change parsing, a new field without touching hosts | Rules live on the HSM server per product type; the server sends them to every host of the type |

## End Goal

The developer thinks about support as little as possible, and everything works out of the box:

- an application in a container prints to standard output and does nothing else;
- an application on a host writes its log files into the folder HSM names;
- sensors, files and dumps go through the DataCollector or a few HTTPS calls, as today.

HSM does the rest: **routing** (whose logs these are, where they are stored, who may read them), **auto-deletion** (on the host and on the server) and **alerts** through the existing alert and Telegram path.

HSM is the control panel over ready-made tools. Vector reads, processes and ships, VictoriaLogs stores and searches, and HSM decides whose logs these are, who reads them, how they are masked and parsed and when an alert is sent. HSM writes no code of its own for reading files, shipping or storing text, and no log byte reaches the HSM application.

### Reference cases (owner's examples)

**A small utility in Docker.** A Python utility that visits web sites, does something there and sends a Telegram notification on success; it runs as a container on a server, for a short time. It needs logs, images, sensors, TTL and alerts. It should print to standard output for logs, make one call each for a value and an image, and leave TTL, the alert and the Telegram message to HSM.

**Large long-running services.** They use both components: the collector inside the service for sensors, tables and dumps, and the agent on the host for host sensors and, through Vector, for the log files the service writes.

## Decisions already taken (owner, 2026-12-04)

1. HSM is the single place for sensors, tables, large files and logs.
2. No own text store is written. VictoriaLogs is the storage and search engine: either bundled in the HSM compose deployment or an existing instance HSM is pointed at.
3. Vector stays as the program that reads and ships logs on hosts. The HSM agent installs it and watches it. Nothing is edited per host.
4. The three shortcomings in the table above are the requirements.
5. Log files on a host follow the delivery-bound retention (ADR-0026, point 12).
6. Parsing is changed centrally from the HSM server; a new field must not need a visit to the hosts. The rules are kept in HSM and run on the hosts: a change reaches every host of the product type by itself.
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
20. Secrets do not belong in logs, but where an application still writes them the host masks them with the masking rules of the product type, kept in HSM, as the hand-made host configurations do today (owner, 2026-12-05). Masking runs first in the host's pipeline, before any buffer, so an unmasked credential is never written to a host's disk buffer and never leaves the host. A default log-based sensor per product, a statistics query on the store, counts lines that still look like credentials after the rules, and its alert tells the developers to stop logging them.
21. HSM only configures Vector: no log byte and no per-request call reaches the HSM application. Each host masks, parses, sets the fields and routes its own lines, and sends them straight to the store of their class. In the bundled form the store and its Caddy route run on the HSM machine, so log bytes pass that machine, never the app process. The HSM server is a small machine, the store may run on any server (in production likely not next to HSM), and processing belongs where the logs are produced (owner, 2026-12-05).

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
host (one product: the product of its agent)
  container output ----+
  /var/log/hsm/...  ---+--> Vector (standard host configuration, installed by the HSM agent)
  sources set in HSM --+      mask -> parse -> fields -> class routing
                              |  one http sink per storage class: NDJSON, zstd, the class's write login
                              v
store (bundled in the HSM deployment, or existing on any server)
  reverse proxy               (write login per class; HSM's Caddy in the bundled form)
    +--> victorialogs-short
    +--> victorialogs-long

HSM server (configures; no log byte reaches the app)
  app --sources, rules, store addresses, write logins, retention--> agent --> Vector's configuration folder
  app <--state per source, rule version applied, Vector health----- agent
  app --read login--> store   (health, name values, sensors from logs, catalog)

reader (vmui, AI agent) -> caddy --asks--> app (rights -> filter by product names)
                              +--> the store's instances, native LogsQL API
```

### How a product is tied to its logs: by name

- Every log line carries the field `product` with the name of the product it belongs to. This one field is the whole link: the logs of a product are the lines whose `product` is one of its names.
- A product has a list of **log names**. The first is the product's own name in HSM, present without anyone setting it. An administrator adds others: the name under which the product's logs are already stored, the names of several services that make up one product, a former name.
- A log name belongs to one product. Product names in HSM are already unique; the same check covers the added names, because the name decides who may read the lines.
- New lines are stamped on the host by the standard host configuration the server generates: `product` is the first name of the host's product. No rule can produce or change it.
- The store trusts a host that holds its write login: such a host could write lines under any name, as the hand-made configurations can today. Products are kept apart on the read side.
- Renaming a product does not touch stored lines: the old name stays in the list, new lines get the new one, and a query for the product covers both.
- Everything that speaks about "the logs of a product" uses the list: the link to vmui from the product page, the filter of the read gate, the log catalog, the sensors made from logs.
- The field that holds the name is a setting of the store connection: `product` in a bundled store, and in an existing store the field its lines already use. The host writes the name into that field and every query filters on it, so old and new lines of a product are found together. Below, `product` stands for that field.
- With an existing store HSM lists the values found in that field, attaches those equal to a product name by itself and shows the rest to the administrator to attach or leave. Nothing is rewritten in the store.

### On the host: one standard host configuration, generated by HSM

Every host gets a Vector configuration that the server generates for it: the sources of its product, the rules of its product type, and one sink per storage class with the store's address and write login. The agent's connection to HSM comes from the agent's own configuration, as today. Nobody edits anything on a host.

Two sources are always there, with no setting at all (containers and files); the rest is set in HSM (next section):

- **Containers**: Vector's Docker source collects the standard output and error of all containers through the Docker socket, with the container name, image and labels on every line.
- **Files**: one root folder by convention, for example `/var/log/hsm/<application>/<log>/` on Linux and `%ProgramData%\HSM\logs\<application>\<log>\` on Windows. One pattern over the root covers every application; the application and log names are taken from the path. A container writes there through a volume.
- **Processing**: source → masking rules → parsing rules → fields → class routing → guard → sinks (ADR-0026, point 9). Masking runs first, before any buffer, so an unmasked credential never reaches a disk buffer or leaves the host. The fields that say whose line it is (`product`, `product_type`, `host`, `application`, `log`) are set after the rules and never by a rule. Multi-line records are joined by one generic rule; on Windows the trailing carriage return is removed. New applications are advised to write one JSON object per line, which needs neither joining nor parsing.
- **Delivery**: straight to the store of each line's class, newline-delimited JSON with zstd, with the class's write login. Files are sent with acknowledgements, a memory buffer and retries on every refusal, so Vector's read position of a file moves only after the store answered 2xx and the file itself is the buffer; container output goes through a disk buffer. Delivery is at-least-once: a store that stalls past the request timeout may get a batch twice. The guard, the last step before each sink, keeps every line storable, because the store answers 200 for a line it then drops: an event over 240 KiB is cut and marked, a line whose time is outside the class's window gets the time it was read, and a line the store would refuse never blocks the sink (ADR-0026, points 7 and 9).
- **Deletion**: the agent removes a file, Vector never does, by the delivery-bound retention (ADR-0026, points 11 and 12). A file goes when all of it has been confirmed by the store, it has not changed for the quiet period (the host policy's `minRetentionSecs`, an hour by default), no process holds it open for writing, and no other file has the same fingerprint. A file that was not delivered stays for the retention of its storage class, which HSM sends to the agent with the source list, and then goes too, written to the agent's log and counted in `Product logs/Undelivered files deleted`.

**The agent's part**: install the pinned Vector version from its bundle, run it as a service (Windows: a service the agent registers; Linux: its own systemd unit), write each configuration file only after `vector validate` accepted it, keep the last good one, and restart Vector when a reload is not confirmed, keep the write logins in a secrets file only the service can read, update and remove Vector with the agent, report per source and per rule version whether the configuration applied, and publish Vector's health as sensors (running, lines sent, errors, how far it lags). An alert on the lag is part of the delivery.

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

From the list to the host, only through the server: the server puts the sources of a product into the standard host configuration of each of its agents; the agent writes one Vector configuration file per source into Vector's configuration folder and removes the file when the source is removed; Vector reloads by itself. The agent reports back per source and host whether it is being read, how many lines came in, and what is wrong (folder missing, access denied, channel not found), and HSM shows that next to the source.

**The first delivery changes nothing in the DataCollector** (owner's decision): no new package, no new native collector release. Everything is in the server, the agents and the Vector configuration.

### Versions in the field: an old collector with a new agent

A DataCollector is built into an application and stays at the version the application shipped with, often for years. The agent updates itself. So the usual host has an old collector and a new agent, and the design must hold in that combination:

**Nothing in logs depends on the collector.** Everything new lives in the agent, the standard host configuration and the server. An application with a collector of any age, or with none, gets its logs collected the same way.

| On the host | Server | Result |
|---|---|---|
| Any collector or none, new agent | New, store configured | Logs are collected |
| Any collector, old agent | New | As today: nothing changes until the agent updates |
| New agent | Old, or no store configured | Shipping stays off: the agent starts Vector only when the server sends it a host configuration |
| New agent that updated itself on a host installed long ago | New | The server sends the host configuration; nobody visits the host |

Consequences:

- A service whose logs are not in the conventional folder gets its folder from the product's source list in HSM, whatever its collector is.
- The same holds for dumps. An application with a collector too old to upload large files, or with none, puts dumps into a folder under the root and the agent uploads them with the large-file function it already contains.
- A feature that needs a new collector may only add convenience on top of something that already works without it.

### On the server: rules, host configurations, the store connection

- **Rules**: masking, parsing and class-routing rules per product type, edited by HSM administrators through REST and MCP, recorded in the journal (later on the administration page). The server checks a rule set before it uses it.
- **Host configurations**: for each agent the server generates the standard host configuration from the sources of its product, the rules of its product type, the store addresses, the write logins and the retention per source. It versions it and sends it over the existing server-to-agent channel, and shows the version and state each host reports.
- **Store connection**: per storage class the write endpoint and write login, the tenant, the stream fields, the read endpoint and read login, and the name field. Logins are kept in secret files, never in `appsettings.json`. HSM reads the store with the read login for its own needs: health, the values of the name field, sensors from logs, the catalog.
- **Stores**: one VictoriaLogs instance per **storage class**, each with its own retention and disk cap. First delivery: two classes; a rule sends an application's log to the long one, everything else goes to the short one. The class is chosen per application and log, never per line, so a file has one retention.
- One tenant for the installation by default, so `trace_id` search works across products. A tenant is stored on the folder (default: the shared one) because logs cannot be moved between tenants later. A VictoriaLogs tenant is a pair `AccountID:ProjectID`, written `0:0`; a folder's tenant cannot be changed once any of its products has log names in use.
- **The app is not in the data path**: no log byte and no per-request call reaches it. In the bundled form the store and its Caddy route run on the same machine, outside the app process. When HSM is down the hosts keep sending with their last configuration; only changes wait.

### The store: bundled or already existing

HSM works with VictoriaLogs in either of two ways, chosen in the server settings:

- **Bundled**: a VictoriaLogs instance per storage class runs in the HSM compose deployment, not published outside the compose network. Hosts write through HSM's Caddy, which admits only the insert endpoint of each class and checks the write login itself: one per class and tenant, the route forcing the tenant of the login; an agent receives only the logins of its folder's tenant. For a fresh installation. This is the only case where log bytes pass the HSM machine: they pass its Caddy and the store, never the app process.
- **Existing**: HSM is given the address of a VictoriaLogs that already runs elsewhere, with a write login per storage class (and per tenant where its proxy forces the tenant from the login) and a read login. Its proxy must not limit a request body below 1 MB, the largest batch a host sends. Nothing is installed there and no data is moved. Its proxy, shippers, tenants, logins, retention and web UI keep working exactly as before; the hosts HSM configures become more writers and HSM one more reader.

With an existing store:

- A product finds its stored logs by its log names; HSM also keeps the tenant where they are. Tenants are taken as they are; a reader who needs a trace across tenants queries each, as across storage classes.
- Reading stays under that server's own access system at first. HSM links to its web UI and uses its read login for the catalog and for sensors from logs. Putting reading behind HSM's rights is a separate, later decision (open decision 13).
- In both forms the hosts send to the store's address, never to the HSM app.

### Parsing is changed in one place

Rules are kept on the HSM server, per product type, and selected by the application name. The server puts them into the standard host configuration of every host of the product type and sends it; Vector on each host picks up the change by itself, without a restart, and applies it to new lines. A host that was offline gets the current version when it is back; the server shows which version each host applied.

A new field can be had in two ways, neither of which needs a visit to a host:

| | In the query | In a rule |
|---|---|---|
| How | LogsQL extracts it while reading (`extract`, `extract_regexp`, `unpack_json`, `unpack_logfmt`) | A rule in HSM extracts it, applied on the hosts |
| Old logs | Yes, the line is stored | No, only lines read after the host applied the change |
| Cost | Paid on every query | Paid once, on the host |
| Use | An investigation, a first version of an alert | A field used all the time |

Three conditions keep this safe:

- the line is always stored as it is after masking, so a wrong parsing rule loses structure and never data;
- the server checks a rule statically before it is sent (and an administrator may try it on sample lines in the preview, decision 14); each host validates its configuration before it takes effect, and a configuration that does not validate is not applied and the last good one stays; a rule that fails on a line leaves that line as text and counts it;
- the fields that say whose line it is (`product`, `product_type`, `host`, `application`, `log`) are set by the standard host configuration and are never produced by a rule.

### Readers

- **Read gate**: Caddy asks the app, which resolves the principal (web session or API token), computes the products it may read and answers with a mandatory filter: `product` is one of the log names of those products. Where those products lie in more than one tenant the answer is a filter per tenant; the web UI follows the tenant the gate accepts (ADR-0026, point 23). No answer means no access. For a store on another server the read path would go through HSM's Caddy to that store (open decision 13).
- **People**: the VictoriaLogs web UI (vmui) of each class is served at the HSM address under the HSM login, for example `/logs/short/select/vmui`. It is the full vmui, not a reduced view. It is opened directly or from a product or sensor page with the product, application and time range filled in.
- **Administrators** get vmui with no product filter: every product, every field, any LogsQL query. What nobody gets is the port of VictoriaLogs itself, because it has no login of its own.
- **AI agents**: a log catalog in `/api/v1` and `/mcp` returns per product: the streams that exist, the query address and query language of each class, retention, common fields and the saved queries of the product type. The agent uses the native query API with its token, queries each class and merges by time.

### Administration in HSM

HSM is the administration panel for both tools, Vector and VictoriaLogs. An administrator works on one page of HSM and does not edit their configurations.

| What the administrator sets or sees | How it takes effect |
|---|---|
| The log names of a product, and the names found in the store that belong to no product | At once, for reading; new lines carry the product's first name, set on its hosts |
| The log sources of a product or product type: folders, Windows event channels, journal units, containers; the state of each source on each host | Within seconds on every host of the product; nobody visits a host |
| Masking rules of a product type | Within seconds on every host of the product type, for new lines |
| Which fields are parsed, per product type and application, with a preview on recent lines | Within seconds on every host of the product type, for new lines |
| How long a log is kept: the storage class of each application or log | Within seconds on every host of the product type, for new lines (class routing) |
| What is not kept at all: drop a level or a noisy application, limit a product's rate | Within seconds on every host of the product type (rules) |
| Saved queries and log-based sensors of a product type | At once |
| Who writes how much: volume per product, application and log; disk used and oldest day kept per class | Read from the stores |
| Health of the host side: Vector on each host, its lag and errors, the rule version it applied | Read from sensors and agent reports |
| Deleting stored logs by filter (a leaked secret, a removed product) | An explicit action with confirmation; slow, because the store rewrites data |
| The retention and disk cap of a storage class itself, and the number of classes | A deployment setting (`.env` for the bundled store), applied by recreating that container; HSM shows it and does not change it |

The last row is the limit: VictoriaLogs takes its retention when it starts, and the HSM app does not restart containers. So "keep this log longer" is done by moving it to another class, which is immediate; changing what a class means is a deployment change.

### Sensors and alerts from logs

No new sensor type. A background service (same pattern as `TableFeedSensorsService`) asks the store on a period and writes ordinary sensors into the product:

- **Stream sensors**, created automatically: lines per period for every (application, log) the store has seen. A TTL policy on such a sensor is the "log went silent" alert, and its page links to the log in vmui.
- **Log-based sensors**: a saved statistics query with a period, defined in the product type. Existing policies, folder alert templates, schedules and chats apply.
- **The pipeline itself**: the store's disk, health and drop counters (read by HSM with its read login; a line the store answered 200 for and then dropped raises an alert), and per host Vector's health, lag, refused requests, lines a rule failed on and the rule version applied, are diagnostic sensors, never silent gaps.

### Another store later (for example Elasticsearch)

Not planned. With Vector on the hosts, writing to another store is one more sink in the generated configuration. Reading is the expensive part: another query language for every saved query, and a read gate designed around what that store offers. To keep the option cheap, the log catalog names the query language of each store, saved queries carry the name of their language, and field names in the HSM contract are neutral.

### Later, only if the first delivery shows the need

- A service that must have its logs in its own product on a shared host.
- A new DataCollector that reports its own log folders and log format into the product's source list, and offers a call that returns the conventional folder. A convenience over what an administrator can already set in HSM.
- A Python package for utilities: one line each for a value, a file and a sensor registration, sent before the process exits. Postponed by the owner; it is independent of everything in this epic.

A source reported by a collector needs matching an application to its host, and a source of one product read by the agent of another needs a rule for which agent may read for which product. Neither is built before it is needed.

## Introducing it where VictoriaLogs and HSM already run

The rule for every phase: both systems keep working with what they hold today, and the phase can be undone by removing a setting.

| Phase | What changes | What stays untouched | Undo |
|---|---|---|---|
| A. Upgrade HSM | An ordinary server release. New fields on products and folders are additive; with no store configured the log features are off | Every product, sensor, key, alert, chat and history; VictoriaLogs is not touched at all | Previous server version |
| B. Connect the existing store, read only | The address and read login in HSM settings; the field that holds the name; products attached by name to the logs the store already holds | Shippers, tenants, logins, retention and web UI of the store | Remove the setting |
| C. Sensors and alerts from logs | Stream sensors and log-based sensors appear in the products; alerts go to the existing chats | The store only receives queries | Disable the sensors |
| D. Hosts send straight to the store | A write login per storage class on the store's proxy, kept in HSM; one host at a time switches its Vector to the standard host configuration, which sends straight to the store with the write login, side by side with the old one until the results match. A host whose hand-made configuration masks credentials switches only once its product type's masking rules are in HSM | Hosts not yet switched ship as before; old data stays where it is | Switch the host back |
| E. Rules and administration from HSM | Parsing moves from hand-made host configurations into the rules of the product type | Stored logs; their fields do not change retroactively | Previous rule set |
| F. Optional | Reading behind HSM's rights for a remote store (open decision 13); one tenant for new data; more storage classes | Decided one by one, none is required | — |

Phases A to C change nothing in how logs are written, so they carry the least risk and already give alerts, the catalog and links. The standard host configuration of phase D must produce the same stream fields as the hand-made configurations it replaces, otherwise old and new lines of one log look like different streams; the inventory of step 0 fixes this.

## Open decisions (owner)

| # | Question | Recommendation |
|---|---|---|
| 1 | The conventional folders. | `/var/log/hsm/<application>/<log>/` and `%ProgramData%\HSM\logs\<application>\<log>\`. |
| 2 | All logs of a host go to the product of that host's agent. | Yes for the first delivery; a service's own product is in "Later". |
| 3 | Which containers are read. | All that the agent already monitors. Their output becomes readable by everyone who sees the host's product. |
| 4 | Storage classes and their retention. | A `short` class of 2 months (the default) and a `long` class of 365 days, configurable. |
| 5 | Who may read a product's logs. | Everyone who may see the product, as with large files. |
| 6 | Query address for readers: through the HSM gate, or VictoriaLogs directly. | Through the gate; direct access has no authorization. |
| 7 | Where rules live. | In HSM's own storage, edited on the administration page and through REST and MCP with the journal, so that an AI agent acting for an administrator can add a field; applied on the hosts. Files in the server's configuration folder only as the shipped defaults. |
| 8 | Is the log store part of the HSM backup? | Off by default; when on, VictoriaLogs partition snapshots (consistent and fast in step 0). Since the delivery-bound retention (owner, 2026-12-07) a host deletes a delivered file after the quiet period, so the store is the only copy of every log, file logs included, as it already was for container output: the store's backup is the answer to losing it. |
| 9 | How we know it works. | No Vector configuration is edited by hand on any host for a month, and an AI agent investigates one real incident using HSM alone. |
| 10 | Dumps of applications with an old collector or none: a dumps folder under the root, uploaded by the agent. | Yes; it then becomes a step of its own after step 5 (no step owns it until decided). The agent already contains the large-file function. |
| 11 | Deletion of uploaded files in a folder assigned in HSM (outside the conventional root). A wrong mask would delete files that are not logs. | Off until switched on for that source; on by default only under the conventional root. |
| 12 | Secret masking. | **Decided 2026-12-05:** masking rules per product type, kept in HSM, run on the host first in the pipeline, before any buffer; a warning sensor, a log-based statistics query, for what no rule masked (decision 20). |
| 13 | A store on another server: keep the read gate and vmui behind HSM (step 4) for it, the read path then going through HSM's Caddy to that store, or rely on the store's own access at first. | The bundled form behind the gate; a remote store under its own access at first, as for the existing form; the gate for it later, if needed. |
| 14 | Where a rule is compiled and tried on sample lines before it reaches the hosts. HSM itself does not run Vector on log data. | **Decided 2026-12-05: no Vector in the server image.** Administrators build rules from steps and the server generates the VRL, so a configuration Vector refuses is a generator bug; the CI tests run the pinned Vector (`validate`, `test`) on the generated configurations of both platforms and catch it. Trying a rule on sample lines is the administration page's preview, a .NET twin of the steps with parity tests against Vector (step 8, decision D2). A rule a host still refuses is not applied there: the host keeps its last good configuration and reports it in its Configuration sensor. Revisited only if hosts refuse rules the preview accepted (for example a regular expression .NET and Rust read differently). |

## Work Breakdown

| Step | Scope | Notes |
|---|---|---|
| 0 | Prototype and ADR | Done: ADR-0026 and `docs/initiatives/product-logs-prototype/`. Vector was run on Windows as a normal process, not as a service; the service and the Linux host process are verified in step 5. Planned scope: One chain end to end on a Linux Docker host: standard host configuration, the receiving end, one store, vmui behind the read gate; and on one Windows host: Vector as a service, a file held open by its writer, one Event Log channel. Settles the unverified points below; takes an inventory of the Vector configurations in use and turns them into the standard host configuration and the first rules; chooses how "never delete what was not uploaded" is enforced on the host (replaced on 2026-12-07 by the delivery-bound retention); finds the field that holds the product name in the stored logs; measures disk per GiB of real logs and the cost of Vector processing. Output: ADR, glossary terms. |
| 1 | Store connection | The store setting in both forms. Per storage class: the write endpoint, a write login (a secret) per tenant, the stream fields, the read endpoint and read login, the name field. Logins in secret files, never in `appsettings.json`. A reading client: the store's health and the values of the name field. The bundled form in compose: a VictoriaLogs per class (data folders, limits, `.env` knobs) and a Caddy write route per class that admits only the insert endpoint with a write login of that class, one per tenant, forces the tenant of the login and has no body limit below 1 MB (the same is a requirement on an existing store's proxy). The existing form comes first, because that is what the first rollout uses. |
| 2 | Server model and rules | Product type and log names on the product; the log sources of a product and of a product type; masking (decision 20), parsing and class-routing rules per type; folder tenant. An access-key flag "may send logs", granted by administrators only: only an agent whose key has it receives the host configuration, which carries the store's write logins. The access key itself never reaches the store. Attaching the names found in an existing store: equal ones by itself, the rest listed for an administrator. Generation of the standard host configuration (VRL) with static checks on the server (no rule writes a field of the generated configuration, sizes and shapes); trying a rule on sample lines is the preview of step 8 (decision 14). The operations in REST and MCP, for administrators only, recorded in the journal. |
| 3 | Host configuration delivery | The server composes each agent's standard host configuration: the sources of its product, the rules of its type, one sink per class with the store address, write login and tenant, the guards against the store's silent drops (ADR-0026, point 9), the retention per source. It versions it, sends it over the agent channel, and shows the version and state each host reports. Diagnostic sensors of the store, read by HSM with its read login: health, disk, and the store's drop counters with an alert. |
| 4 | Read gate and vmui | Done (#2039) for the bundled store: the app's `GET /logs-gate` answers Caddy's `forward_auth` for a web session or an HSM token (read-only tokens read, access keys never; administrators read everything with `*`, any other reader the names of the products it sees; no name in the class is 403); Caddy forces the gate's tenant and filter (`extra_filters` replaced, `extra_stream_filters` removed), strips credentials, allows only the query endpoints and vmui, answers `tenant_ids` from the gate, and fails closed (403 without a filter, 502 with the gate down); vmui on HSM's origin at `/logs/<class>/select/vmui/`; one link per class from product and sensor pages; the catalog gives `via: gate`. Image `hsm-caddy:2.11.4-11`. No read audit. An existing store keeps its own access; a remote store per open decision 13. See `aicontext/features/server/log-read-gate/feature.md`. |
| 5 | Vector on hosts through the agents | Pinned Vector and the standard host configuration (ADR-0026, points 7, 9 and 15 to 19) in the bundle of the Linux agent and the Windows agent; service lifecycle, update, removal; Vector health and lag as sensors with a default alert. Shipping starts only when the server sends a host configuration (the Linux agent has no directive handling today). The agent validates each file before it enters the watched folder, keeps the last good one, writes the write logins into Vector's secret file, and reports the state of each source and the rule version applied. Vector's metrics on loopback only, on a non-default port, its API off; Vector with `--threads 2`; a reload that is not confirmed is followed by a restart of Vector (a sink in retry never finishes reloading). Deletion of log files by the delivery-bound retention (ADR-0026, points 11 and 12): a file the store confirmed all of goes after the quiet period, one it did not after the retention the server sends per source; off outside the conventional root unless switched on (open decision 11). Delivered in parts: the Linux agent first, then the Windows agent. No collector change. Status: W1 (the Windows agent ships and runs the pinned Vector as `HsmVector`) is done; W2 step 1, the server side, is done: one host configuration per platform (`X-Agent-Platform` and `?platform=`, missing means linux), the Windows composition (folders under `root: convention` or a drive-letter path with relative masks, Event Log channels with a plain-XPath filter, no journal or containers) with its golden file `tests/contracts/product-logs/host-configuration.windows.json`, and the validator's Windows rules; the installer bundle does not carry `vector\` and a policy example yet (they need an agent release with the Vector asset and the agent's policy file). W2 step 3 is done: the Windows layer of the logs crate and the agent's C ABI `hsm-agent-logs-ffi` (`aicontext/features/agent/feature.md`). W2 step 4 is done: Vector as `NT SERVICE\HsmVector`, the zones of the state directory, `HSM\logs` and the policy file. W2 step 5 is done (agent 0.8.0, off by default: `productLogs.enabled`): the library is linked into `hsm-agent.exe`, which fetches its host configuration on the `log-configuration` directive, hands it over, runs the pass every 30 s and posts `Product logs/*`; checked by unit tests against fakes and a loopback server, not yet on a machine with Vector and a server. W2 step 6 is done: W1's C++ fingerprint and checkpoint reader is removed; the Rust crate's `tests/bundled_vector.rs` checks the fingerprint against the pinned `vector.exe` in the Windows agent's CI and release lanes (ADR-0026 point 13). W2 step 7 is done: the Windows agent's CI and release lanes also run `tests/windows_vector.rs`, the library's elevated tests, both parts of `src/agent/tests/product_logs_smoke.ps1`, and an elevated end-to-end smoke (`product_logs_e2e_smoke.ps1`). The smoke installs the agent and the pinned Vector from the bundle with its install script, converts a W1 LocalSystem `HsmVector`, and fetches the configuration from a stub server that also serves as the HTTPS log store, using the server's Windows golden with the sinks pointed at the stub. It checks the account, privileges and SID type, every folder's descriptor, the lines delivered from `HSM\logs` and from the Application Event Log, the read positions, the POSIX delete, a file with a writer kept, the sensors, and the uninstall. ADR-0026 is amended (2026-12-06: points 12, 15, 18). The smoke runs against a stub, not the HSM server. Not done: the installer bundle with `vector\` and the policy example (it needs an agent release with the Vector asset), and a run against a real HSM server and store. |
| 6 | Sensors from logs | Done (#2041): stream sensors (`Lines`, `Bytes`, `Last line`, `Rule failures` per application and log, no default alert, no TTL), the credentials check per stream every 15 minutes over the last hour (JSON keys of 6 or more characters, FIX tags 554 and 925 in logon messages, the masking rules' keys and tags; Error and an alert above 0), and the log-based sensors of a product type (`PUT logProductTypes/{name}/sensors`, `set_log_product_type_sensors`; at most 20, checked by the store before the save) with an optional alert condition. Statistics queries only, on a grid of half-open windows with persisted cursors, catch-up of a day after a downtime, backoff per class and tenant; the comment of each value links to its window in the store's UI. `GET products/{id}/logs/sensors`, `get_product_log_sensors`; self-monitoring under `Log store/Sensors from logs`. See `aicontext/features/server/log-sensors/feature.md`. |
| 7 | Log catalog | Done (#2042): `GET /api/v1/logs/catalog` and the MCP tool `get_log_catalog` on one engine, for every viewer of a product; per product its names, one store per class and tenant (query address, API, language, tenant headers, retention, the filter of its names), class routes, the logs declared and observed in the last 7 days (an hourly read of the store's streams), the fields; the guide for readers in every answer (query each store, check truncation, treat log text as untrusted data, never repeat a credential). An existing store is read at its `QueryUrl` under its own read login; the bundled store answers `via: none` until step 4, whose read gate replaces the addresses and not the shape. Saved queries come with the product types' saved queries (step 8). See `aicontext/features/server/log-catalog/feature.md`. |
| 8 | Administration page | In progress (#2043): the seams (8.1), saved queries (8.2), the page with its Products and Names tabs (8.3) and the Product types tab (8.4) are in; the rules preview (8.5) is done: `POST logProductTypes/{name}/rules/preview`, MCP `preview_log_product_type_rules` and the Preview card of the rules section run a draft over pasted lines or up to 50 recent lines from the store (decision D1, the ADR-0026 amendment), computed by a .NET twin of the generated VRL with parity tests against Vector (D2). The Store and Hosts tabs (8.6) are done: each class's retention, max disk, last disk sample, lines per day and oldest day kept; volumes per name, application and log over 1h, 24h or 7d read only when asked (`GET logs/volumes`, MCP `get_log_volumes`; server-built queries, cached 10 minutes, one per class at a time, under a deadline and a row cap, D5); the health of every host across products, filtered and paged (`GET logs/hosts`, MCP `list_log_hosts`, D6). Deletion by filter (8.7) is done: a preview counts per class and tenant what the server-built filter (names AND application AND log AND window AND (extra)) matches and answers a confirmation token (HMAC, this user, these filters, 10 minutes, once); the run starts the store's delete tasks and is journaled; running tasks are listed and stopped per class (`POST logs/deletions/preview`, `POST logs/deletions`, `GET logs/deletions`, `DELETE logs/deletions/{id}`; MCP `preview_log_deletion` only, without a token, D4); the bundled stores run with `-delete.enable` behind Caddy's 404, an existing store needs an optional delete login per class. Step 8 is complete apart from review. One page in HSM for the rows of "Administration in HSM", over the operations of step 2: log names and the store names attached to no product, the source list of a product with per-host state and rule version, masking and parsing rules with preview, class per application or log, drop and limit rules, saved queries and log-based sensors of a product type, volumes and disk, host health, deletion by filter. |
| 9 | Rollout and docs | Hosts that run a hand-made Vector today move to the standard host configuration, side by side until the results match; a host whose configuration masks credentials moves once its product type's masking rules are in HSM. The server's own log as one of the products. The backup setting of the stores (open decision 8); the upgrade and rollback check on a copy of a database. Wiki, feature docs, release notes. Done: HSM's own log retention, `Logs:RetentionDays` (environment `Logs__RetentionDays`, default 7, 0 = no limit by days) as the age limit of every NLog file target's archives beside the cap of 60, with the file names unchanged; set it to the store's retention once HSM's logs go to a store (the delivery principle of ADR-0026; `aicontext/architecture/logging.md`). |

Order: 0 first; 1 and 2 in parallel; 3 needs 1 and 2; 4 needs 1 and 2 and is independent of 3; 5 needs 3; 6 and 7 need 1 and 2 (the catalog gives the address behind the read gate once 4 exists); 8 needs 1, 2, 3, 5 and 6; 9 needs 5 and 8. Until step 8 exists names, sources and rules are edited through the REST operations of step 2.

First usable slice, against a store that already holds logs: steps 0, 1, 2, 6 and 7. Products are attached to their logs by name, alerts and the catalog work, and nothing changes in how logs are written (phases A to C of the rollout). Steps 3 and 5 then move the writing to the standard host configuration, straight to the store (phase D), and step 4 puts the reading behind HSM's rights; the utility case is complete after 5.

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

Every point that was left open here was tried in the prototype; the answers, with numbers, are in ADR-0026 and in `docs/initiatives/product-logs-prototype/`. Delivery from a host straight to VictoriaLogs, with the guard against its refusals and silent drops, ran in a separate prototype (`docs/initiatives/product-logs-prototype/direct.md`). Still not run: Vector as a Windows service and as a Linux host process (step 5); the web UI's tenant list with two tenants; the size of the containers sink's disk buffer.

## Risks

- **A third-party program on customer hosts.** Version pinned and checked in the bundle, licence confirmed in step 0, updates owned by the agent release.
- **The agent reads Vector's internal state.** The deletion rule relies on Vector's checkpoint file and its fingerprint of a file's first line, both internal. The Vector version is pinned, and the bundle tests check the agent's fingerprint against real checkpoints; every Vector update repeats them.
- **Files that start with the same line.** With the default fingerprint (the first line) Vector reads only one of them (a fixed banner, a CSV header). The agent reports it as the source's state; such a source fingerprints more lines or skips the header.
- **An invalid configuration file stops Vector from starting.** The agent validates every file before it enters the watched folder.
- **Rules run on many hosts.** A bad rule set is caught by the server's checks and, on each host, by `vector validate` before it enters the watched folder; the host keeps its last good configuration and reports the refusal. The line is stored as it is after masking, so a wrong parsing rule never loses data.
- **Rule versions differ across hosts.** A host that is offline or slow to apply runs an older version for a while, and its lines carry the older fields. The server shows which version each host applied.
- **Host CPU for rules.** On 2 CPUs, Vector with masking and parsing rules and the guard took 40 % of a core at 20 000 lines/s of about 1 KB; rules cost about 1 % of a core per 1000 lines/s and the guard about 0.35 % more. Heavier rules cost more on every host of the type. Vector runs with `--threads 2`, and its CPU is a sensor of each host.
- **Duplicates.** Delivery is at-least-once: a store that stalls longer than the request timeout gets the batch again. A timeout of 60–120 s makes it rarer.
- **A host holding the write login can write any product name.** This is the trust the hand-made configurations already have. Products are kept apart on the read side; a leaked login is rotated in HSM and reaches every host through the agents.
- **An HSM outage.** It no longer stops log shipping: hosts keep sending with their last configuration. It stops configuration changes (sources, rules, login rotations) until HSM is back.
- **A store crash loses its last seconds.** VictoriaLogs answers 200 before its data is durable; a crash (not a graceful stop) within the in-memory flush window, about 2 s with a 1 s flush interval, loses acknowledged lines of files and containers alike. Accepted.
- **An outage longer than half a retention.** The guard keeps a line's time within half the class's retention so that it survives an outage in retry; a longer outage can still make the store drop the oldest lines with a 200. The store's drop counters are a diagnostic sensor with an alert, and the lag alert (1 h) fires long before.
- **A line longer than `max_line_bytes` (4 MiB).** The file source discards it and moves on. The agent does not count a file that holds one as delivered: it reports the source as "line too long" and keeps the file for its retention, then deletes it as undelivered.
- **A host deletes a file the store never took, after its retention.** Shipping broken for longer than the retention loses those lines on the host, as the store would no longer keep them either; the lag alert (1 h) fires long before, and every such delete is in the agent's log and in `Product logs/Undelivered files deleted`. A refused write login is retried for ever with the same effect. A host owner who would rather keep such files sets `deleteUndelivered: false` in the host policy.
- **Stored lines that carry no product name, or one name used by what are two products in HSM.** They cannot be attached by name. Step 0 counts them in the existing store; such lines stay readable to administrators only until their shipper is switched to the standard host configuration.
- **Hosts keep a log as long as its storage class does** (2 months by default, up to a year for the long class). The disk a service needs for its logs grows to that; the host's free-space sensor and alert already exist.
- **Container output has no acknowledgements.** What a container prints while Vector is stopped or restarting is never read, the last line of every container arrives twice, Docker's own log file on the host remains the fallback, with Docker's rotation.
- **The server tells a privileged agent what to read.** Whoever can edit a product's sources can have any readable file of its hosts uploaded into that product, and with deletion switched on, removed. Editing is limited to HSM administrators (owner's decision), every change is in the journal, and deletion outside the conventional root is off unless switched on per source.
- **The Windows Event Log source of Vector is marked beta.** It worked in step 0 without admin rights, without loss or duplicates across a restart and a crash; a channel may be in only one source.
- **Names on a host are trusted.** Any process on the host can write into another application's folder under the root. The application name inside one host is not a security boundary.
- **An application's own archive retention can delete an archive that was never delivered.** An application that rotates its log into archives and keeps only so many of them (NLog `maxArchiveFiles`, for example) deletes the oldest archive whether or not Vector read it, so lines are lost while delivery is broken for longer than the application keeps its archives. HSM cannot prevent it; for such a source the agent's deletion stays off (the application deletes), and the lag alert is what tells that delivery is behind. HSM's own server log is such an application: its age limit `Logs:RetentionDays` should equal the store's retention (ADR-0026, point 12, amendment 2026-12-07).
- **One generic multi-line rule will join some records wrongly.** The text is still stored; JSON lines avoid the problem.
- **Isolation inside one tenant rests on the read gate.** Fail-closed gate, authorization matrix tests, Caddy configuration tests; a tenant per folder remains available. In step 0 no way around the forced filter was found. The filter has a size limit (about 700 names by default), raised in the bundled store; query duration and concurrency limits are set, because a reader can run very heavy queries.
- **Shared disk and retention.** One noisy product can push everyone's old logs out when the disk cap of a class is reached. Per-product volume sensors and alerts.
- **Log content.** Masking rules catch the credentials they know; what they miss is stored, and the warning sensor reports it. Logs are attacker-influenced text; readers and AI agents treat them as data. vmui shares the origin with the HSM UI.
- **Compatibility-sensitive changes**: persisted product and folder fields, the store settings and their secret files, the messages of the agent channel, bundle contents of both agents, compose files of existing installs, the Caddy configuration and app endpoints that must match.

## Verification

- Step 0 prototype kept as a compose integration test: a line printed in a container and a line written under the root are found in the store with the right product fields.
- Write path: a host without the write login is refused by the store's proxy and keeps its files; the HSM access key never reaches the store; the bundled Caddy route admits only the insert endpoint; Caddy configuration tests for it.
- Authorization: names, sources and rules are refused to a non-administrator, by session and by token; anonymous, viewer, manager, administrator, read-only and read-write token for reading; Caddy configuration tests for refused and rewritten read requests.
- Isolation: lines written by a host of product A are not returned to a principal of product B; one `trace_id` written by two products is found by one query.
- Rules: a changed rule reaches every host of the product type without touching a host, and the server shows the version each host applied; a rule that fails on a line leaves the line as text and counts it; a configuration that does not validate on a host is refused there and the previous one stays; a credential a masking rule covers is found neither in the host's disk buffer nor in the store.
- Link by name: a product with two log names shows the lines of both and of no other product; in an existing store, lines written by a hand-made configuration and lines written by the standard host configuration are found by one query; a name cannot be given to a second product; after a rename old and new lines are found together; a reader without rights to a product gets none of its names in the filter.
- Host: a file the store confirmed all of is removed after the quiet period; with the store unreachable a file is removed only once unchanged for longer than its retention, and the removal is logged and counted in `Product logs/Undelivered files deleted`; a file whose last lines are still in the buffer is not removed; a file being written is never removed; with the HSM server unreachable shipping goes on with the last configuration; a line over the store's limit, a line whose time is older than half the retention or does not parse, and an event with more than 900 fields are found in the store, cut, re-timed or kept as text, and the sink keeps moving; a file holding a line longer than `max_line_bytes` is kept for its retention and its source shows "line too long"; a line the store drops is counted by the drop-counter sensor and raises its alert; Vector stopped or lagging raises the sensor and the alert; agent install, update and removal leave no Vector behind.
- Sensors from logs: a stream sensor appears by itself, its TTL alert fires on silence and reaches a test chat; a store outage raises the diagnostic sensor.
- Agent installation end-to-end smoke extended on Linux and Windows.
- Sources: a folder added in HSM is read on every host of the product without touching a host; removing it stops the reading; a missing folder or a denied access shows as that source's state; a Windows event channel added in HSM delivers events.
- Version matrix: an application built with the oldest supported collector, and one with none, next to a new agent: logs arrive. A new agent against a server without the log feature: Vector is not started. An agent that updated itself: shipping starts once the server sends its host configuration.
- Side-by-side run with a hand-made Vector on one host before it is replaced.
- Upgrade and rollback on a copy of a production database: every product, sensor, key and alert is the same after the upgrade, and the previous server version still starts on that database after the new one has run.
- Existing store: after phases B and C its shippers, logins and web UI behave as before, and the only new traffic is queries from HSM.
- Measured numbers from step 0 recorded in the ADR.
- Docs: glossary terms (product type, storage class, standard host configuration, stream sensor, log-based sensor, log catalog) in `aicontext/glossary.md` before use; feature docs updated with each step.
