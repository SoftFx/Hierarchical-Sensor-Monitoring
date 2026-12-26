# Self-Monitoring

HSM watches itself: the server reports its own state to the product **HSM Server Monitoring**, which
every installation has. The values are ordinary sensors, so you can put alerts on them like on any
other.

It is switched on by default: **Configuration → Settings**, tab **Self monitoring**.

## What is there

| Node | What it tells |
|---|---|
| `.computer` | The host: CPU, free memory, free disk space and when it will run out |
| `.module` | The server process: CPU, memory, threads, version, and `Service alive`, a heartbeat every 15 seconds |
| `Backup` | The result, duration and size of the backups |
| `Database` | The size of the data, the largest sensors, failed and refused writes, sealed history |
| `Cache` | The number of sensors, and for each product the queue of incoming values: its size, requests and processing time |
| `Clients` | For each access key: requests, updated sensors and traffic. `_Total` is the sum, and shows the open collector sessions |
| `API tokens` | Use of the management API and MCP per token, and failed sign-ins |
| `Telegram Bot`, `Slack`, `Mattermost` | Messages sent, and errors |

Each sensor has a description on its page.

## What to put alerts on

Start with these. The paths are inside **HSM Server Monitoring**.

| Sensor | Alert when | It means |
|---|---|---|
| `.computer/Disks monitoring/Free space on disk prediction` | less than 7 days | The disk is filling up |
| `Backup/Backup result` | the status is Error, or it is silent | The last backup failed or did not run |
| `Database/Databases refusing writes` | greater than 0 | Values are being lost: a write failed, most often because the disk is full |
| `Database/Write failures` | it changes | The same, also when it has recovered |
| `Telegram Bot/Errors` | a new value | Alerts may not be reaching people |
| `API tokens/Authentication failures` | well above its usual value | A wrong token in a script, or someone is trying tokens |

How to make them: [Value Rules](Value-Rules), [Silence Rules](Silence-Rules).

## The server cannot report its own death

When the server or its host is down, it sends no alerts, not about itself either. Check it from
outside: let another monitoring system, or a scheduled job on another machine, request this address
and expect `200`:

```bash
curl -s -o /dev/null -w "%{http_code}\n" https://<HSM_DOMAIN>/api/sensors/testConnection
```

It needs no key. Two HSM servers can also watch each other: install the
[Windows Agent](Windows-Agent) or the [Linux Probe](Linux-Probe) on each host, connected to the other
server.

## Find out who sends too much

1. Open `Clients` and compare **Traffic In** and **Sensors updates** of the keys.
2. Open `Cache/Update Queues`: a product whose queue `Size` keeps growing sends faster than the server
   stores.
3. `Database/Top heaviest sensors` names the sensors that take the most space.

Give every source its own access key: `Clients` can only tell apart what has different keys or
collector names.

## See also

- [Storage and Retention](Storage-and-Retention)
- [Troubleshooting](Troubleshooting)
