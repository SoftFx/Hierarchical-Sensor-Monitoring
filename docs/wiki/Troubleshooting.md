# Troubleshooting

Find the symptom below. Every answer starts with where to look.

## Where to look

| Part | Where |
|---|---|
| Server state | `docker ps`: `hsm-server` should be `healthy`. `docker logs hsm-server` is normally empty; the server writes to the files below. |
| Server log | `Logs/HSM-all-log.txt` (everything) and `Logs/HSM-error-log.txt` (errors; it appears with the first error), next to `docker-compose.yml` |
| Certificates and proxy | `docker logs hsm-caddy` |
| The server watching itself | The product **HSM Server Monitoring** in the web UI |
| Windows agent | `%ProgramData%\HSM Agent\logs\hsm-agent.log`, and errors in the Windows Application event log |
| Linux probe | `journalctl -u hsm-linux-probe`, and `/var/log/hsm-linux-probe/` |
| Is the server reachable | `curl -s -o /dev/null -w "%{http_code}\n" https://<HSM_DOMAIN>/api/sensors/testConnection` should print `200` |

## The server

| Symptom | Cause and fix |
|---|---|
| `hsm-server` stays `starting` or becomes `unhealthy` | The server opens its port only after loading the database. A large or old database can take minutes. Watch `Logs/HSM-all-log.txt` for `Now listening`. |
| `hsm-caddy` is missing after `docker compose up` | Caddy starts only after the server is healthy. Wait for `healthy`, then run `docker compose up -d` again. |
| The browser shows no certificate, or a certificate error | `docker logs hsm-caddy` names the reason. For `letsencrypt-http` the name must resolve to the host and ports 80 and 443 must be reachable from the internet. For `letsencrypt-dns` check the provider token. See [Install](Install). |
| Everyone is signed out after an update | Normal once when updating from a version before sessions were kept in `Config`. Do not delete `Config/DataProtection-Keys`, or it happens on every update. |

## Sending data

| Symptom | Cause and fix |
|---|---|
| `406` from `/api/sensors/...` | The answer names the reason. `AccessKey doesn't have CanAddNodes, CanAddSensors`: the key may send data, but not create the sensor. `Key is invalid`: the key is wrong, or belongs to another server. `sensor "..." is Double, a value of type Integer is refused`: the path already holds a sensor of another type; send that type, or use another path. |
| `200` from `/api/sensors/list`, but a value is not in the history | The answer of `/list` names the refused values and the reason under their paths, also when the status is `200`. Read it. |
| `400` from `/api/sensors/list` | The body is not valid. The `type` of each item is a number (for example `2` for a double), not a name. |
| A source cannot connect at all | Old clients use port 44330 or 44333. Those ports are retired: HSM serves everything on 443. Set the client's port to 443. The .NET package 3.5 and older default to 44330: set `Port = 443`, or update the package. |
| A .NET or C++ collector connects, but nothing arrives | It uses one WebSocket connection, and something on the way blocks it. Let WebSockets through, or set the collector to plain requests, see [.NET Collector Lifecycle and Diagnostics](DotNet-Collector-Lifecycle-and-Diagnostics#how-it-connects). |
| A source refuses the certificate | With a `self-signed` certificate, the client must trust Caddy's CA or allow untrusted certificates. The Windows agent: **Allow untrusted server certificate** in **Configuration → Settings**, tab **Agent**, before you download it. The Linux probe: install the CA certificate on the host. |
| An installed agent reports to the wrong address | The bundle carries the **Agent connection URL** (**Configuration → Settings**, tab **Agent**), or the address the bundle was downloaded from when that is empty. Set the URL and download the bundle again. |

## Alerts and messages

| Symptom | Cause and fix |
|---|---|
| A message arrives about a minute late | A chat collects messages and sends them together, 60 seconds by default. Change **Messages delay** on the chat's page. |
| No Telegram messages at all | Check **Configuration → Settings**, tab **Telegram**: **Enable messages** must be on (a new server has it off), and **Current Bot Status** must be `Running`. On the chat's page, **Send test Telegram message** shows whether delivery works. |
| No messages from one sensor | The sensor may be muted, the alert disabled, or outside its schedule. A rule without a destination changes the icon or status only. |
| A silence rule does not fire at night | It has a schedule. Outside working hours it stays quiet and fires at the start of the next window if the sensor is still silent. |

## API and MCP

| Symptom | Cause and fix |
|---|---|
| `401` from `/api/v1` or `/mcp` | The token is missing, revoked or mistyped. The header is `Authorization: Bearer <API_TOKEN>`. |
| `403` from `/mcp` with a valid token | The token is read-only. MCP needs a read/write token. |
| `404` for something you can see in the web UI | The token's owner has no role on that product. An object you may not see answers the same as one that does not exist. |
| `403` on a write | The owner's role is not enough: product changes need Manager, chats and schedules need an administrator. |

## See also

- [Install](Install)
- [How Alerts Work](How-Alerts-Work)
- [Chats](Chats)
