# Version compatibility reference

Which server version a client needs. Current versions:
[releases](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/releases) and
[HSMDataCollector on NuGet](https://www.nuget.org/packages/HSMDataCollector.HSMDataCollector).

## What needs which server

| Feature | Server | Clients |
|---|---|---|
| Everything on port 443 | 3.41.8 or later | Old ports 44330 and 44333 answer until 3.43.0, then never |
| Collector session (one WebSocket instead of HTTP requests) | 3.43.0 or later | HSMDataCollector 4.0 and later use it by default; 3.9 and later can be set to it. HSM Agent 0.6, Linux probe 0.13 and the native collector 0.12 and later |
| Table sensors | 3.45.0 or later | HSMDataCollector 4.1, native collector 0.15.2; over the collector session only |
| Large file values (crash dumps) | 3.46.0 or later | HSMDataCollector 4.2, native collector 0.16; over the collector session only |
| Management API and MCP | see [releases](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/releases) | Any HTTP or MCP client; the tool list your client receives is authoritative |

## The .NET collector

| Package version | State | Default transport | Default port |
|---|---|---|---|
| 3.5 | Latest stable on NuGet | HTTP | 44330: set `Port = 443` |
| 4.x | Preview | Collector session | 443 |

A collector set to the collector session never falls back to HTTP. Against a server older than
3.43.0, or behind a proxy that drops WebSockets, use HTTP: `CollectorOptions.Transport = Http`.

## The Windows agent and the Linux probe

Download them from the server you will connect them to (**Configuration → Downloads**): each server
offers the versions it was released with. Installed agents update themselves when the server's
administrator allows it, see [Windows Agent](Windows-Agent).

## Before you upgrade the server

Read the release notes of every version between yours and the new one. They list the steps an
upgrade needs, such as a new `docker-compose.yml`.

## See also

- [Ports and Endpoints](Reference-Ports-and-Endpoints)
- [Choose a Source](Choose-a-Source)
