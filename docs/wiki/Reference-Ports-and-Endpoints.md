# Ports and endpoints reference

HSM serves everything on one HTTPS port, 443. With the bundled Caddy, port 80 also answers, for the
redirect to HTTPS and for certificate issuance.

## Ports

| Port | Who listens | What for |
|---|---|---|
| 443 | Caddy, in front of the server | Everything: web UI, Sensor API, collector sessions, management API, MCP, downloads |
| 80 | Caddy | Redirect to 443; Let's Encrypt HTTP-01 challenge |
| 44330, 44333 | nobody | Retired: the ports of servers before 3.41.8. From server 3.43.0 nothing answers on them. Point old clients at 443. |

Without Caddy (`docker-compose.direct.yml`), the server publishes 443 itself and nothing listens on 80.
Inside the container the server listens on `Kestrel.Port` (443), see
[Server Settings](Reference-Server-Settings).

## Endpoints

All under `https://<HSM_DOMAIN>`.

| Path | Credential | What for | Reference |
|---|---|---|---|
| `/` | sign-in | Web UI | |
| `/api/sensors/...` | access key, header `Key` | Sending values, reading history with a key that may read | [Sensor API](Reference-Sensor-API) |
| `/api/sensors/testConnection` | none | Is the server reachable: answers `200` | |
| `/api/sensors/session` | access key | Collector session: one WebSocket per collector, used by the Windows agent, the Linux probe and current collectors | |
| `/api/v1/...` | API token, header `Authorization: Bearer` | Management API | [Management API](Reference-Management-API) |
| `/mcp` | read/write API token | MCP server, Streamable HTTP | [MCP Tools](Reference-MCP-Tools) |
| `/api/swagger` | none | Browsable description of the APIs | |
| `/swagger/<server version>/swagger.json` | none | The same as an OpenAPI document; its path is listed in `/api/swagger/index.js` | |
| `/grafana/JsonDatasource/...` | access key that may read | Grafana data source | [Grafana](Grafana) |
| `/api/agent/version` | none | The agent version this server offers, read by `hsm-agent.exe --check-update` | [Windows Agent](Windows-Agent) |
| `/api/agent/...` (other) | access key, or a one-time link | Agent and probe downloads | [Windows Agent](Windows-Agent), [Linux Probe](Linux-Probe) |

A proxy in front of HSM must pass WebSockets on `/api/sensors/session`: the Windows agent, the Linux
probe and current collectors send everything through it.

## See also

- [Install](Install)
- [Troubleshooting](Troubleshooting)
