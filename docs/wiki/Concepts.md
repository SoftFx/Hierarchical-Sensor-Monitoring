# Concepts

For: everyone · Applies to: server 3.46+

HSM stores **values** of **sensors**. Sensors live in a tree inside a **product**. A source sends
values with an **access key**; HSM checks each value against the sensor's **alerts** and sends
messages to **chats**. Scripts and AI agents manage all of this with an **API token**.

## The tree

```text
shop-team                      <- folder (groups products; not part of a path)
└── demo-shop                  <- product
    ├── database               <- node
    │   ├── connections        <- sensor
    │   └── query_time_ms      <- sensor
    └── api
        └── error_count
```

| Term | Meaning |
|---|---|
| Folder | A group of products. Folders carry chats, users and default settings for the products in them. A folder is not part of a path, and a product does not have to be in one. |
| Product | The root of a sensor tree: usually one application, service or machine. It owns its access keys and settings. |
| Node | A level of the tree inside a product. Nodes appear on their own from the path of a value. |
| Sensor | One stream of values of one type, at the end of a path. |

## Values

| Term | Meaning |
|---|---|
| Path | Where a value goes: the sensor's place inside its product, levels separated by `/`, such as `database/query_time_ms`. The first value sent to a new path creates the sensor and the nodes above it. |
| Value | One reading: the data, its time, a status and an optional comment. |
| Sensor type | What a sensor holds: boolean, integer, double, string, time span, version, rate, file, or a bar (the minimum, maximum, mean and count of many values over a period). A sensor keeps its type: a value of another type sent to its path is not stored. |
| Status | `Ok`, `Error`, `Warning` or `OffTime`. A source may send one with a value; an alert may set `Error`. `OffTime` marks a sensor switched off by schedule. The worst status of a sensor shows on every node above it. |
| History | All stored values of a sensor. New products keep it for 3 months by default. |

## Credentials

| Term | Meaning |
|---|---|
| Access key | Lets a source send data to one product. Each key has permissions (send data, create nodes, create sensors, read data) and can be blocked. Created per product. |
| API token | Lets a script or an AI agent manage HSM over the management API (`/api/v1`) and MCP (`/mcp`). It acts with all the rights of the user who created it; a read-only token can only read. Created by a user in the web UI under **Personal tokens**. |

The two never replace each other: an access key cannot manage HSM, and an API token cannot send
sensor values.

## Alerts

| Term | Meaning |
|---|---|
| Alert | A rule on a sensor: conditions on its values, and what happens when they are true — a message, an icon, the `Error` status. |
| Silence rule | An alert that fires when a sensor sends nothing for longer than a set time. In the API it is a TTL policy. |
| Alert template | One alert definition applied to every matching sensor of the chosen folder. |
| Alert schedule | Working hours: an alert with a schedule fires only inside them. |
| Mute | Stops a sensor's messages for a while; its values keep arriving. |
| Chat | Where messages go: a Telegram chat, a Slack channel or a Mattermost channel. |

See [How Alerts Work](How-Alerts-Work).

## Users

| Term | Meaning |
|---|---|
| Administrator | Manages the whole server: users, settings, chats, schedules. A new server has one administrator, `default`. |
| Manager | A role on a product: can change it, its keys and its alerts. |
| Viewer | A role on a product: can see it. |

## The parts of HSM

| Part | What it is |
|---|---|
| HSM server | The server: storage, alerts, web UI, APIs, MCP. Runs in Docker. |
| Sensor API | `/api/sensors`: where sources send values, with an access key. |
| Management API | `/api/v1`: where scripts and agents manage HSM, with an API token. |
| MCP server | `/mcp`: the management operations as tools for AI agents, with the same API token. |
| HSM Agent | A Windows service that reports the machine it runs on. |
| HSM Linux probe | The same for a Debian host. |
| HSMDataCollector | A .NET library your application uses to send its own values. |
| Native collector | The same for C++. |

## See also

- [Tutorial: First Alert](Tutorial-First-Alert)
- [Choose a Source](Choose-a-Source)
