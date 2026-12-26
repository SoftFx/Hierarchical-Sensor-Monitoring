# Version compatibility reference

Which server version a client needs. Current versions:
[releases](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/releases) and
[HSMDataCollector on NuGet](https://www.nuget.org/packages/HSMDataCollector.HSMDataCollector).

## What needs which server

| Feature | Server | Clients |
|---|---|---|
| Everything on port 443 | 3.41.8 or later | Old ports 44330 and 44333 answer until 3.43.0, then never |
| Collector session (one WebSocket instead of HTTP requests) | 3.43.0 or later | HSMDataCollector 4.0 and later use it by default; 3.9 and later can be set to it. HSM Agent 0.6, Linux probe 0.13 and the native collector 0.12 and later |
| Table sensors | 3.45.0 or later | HSMDataCollector 5.0 (preview 4.1), native collector 0.15.2; over the collector session only |
| Large file values (crash dumps) | 3.46.0 or later | HSMDataCollector 5.0 (preview 4.2), native collector 0.16; over the collector session only |
| Management API and MCP | see [releases](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/releases) | Any HTTP or MCP client; the tool list your client receives is authoritative |

## The .NET collector

| Package version | State | .NET | Default transport | Default port |
|---|---|---|---|---|
| 5.x | Stable since 5.0.0 | 8 and later, .NET Framework 4.7.2 and later | Collector session | 443 |
| 4.x | Previews only | 6 and later, .NET Framework 4.7.2 and later | Collector session | 443 |
| 3.5 | Previous stable | 6 and later, .NET Framework 4.7.2 and later | HTTP | 44330: set `Port = 443` |

**An application on .NET 6 or 7 must not take 5.x.** Version 5.0.0 installs there without an error and
sends nothing; later versions fail the build with `HSMDC0001`. Move the application to .NET 8, or stay on
3.5.

**From 3.5 to 5.x:** the server must be 3.43.0 or later, and a proxy on the way must pass WebSockets.
`Service alive` now raises an alert when the application is silent for 5 minutes.

A collector set to the collector session never falls back to HTTP. Against a server older than
3.43.0, or behind a proxy that drops WebSockets, use HTTP: `CollectorOptions.Transport = Http`.

## The Windows agent and the Linux probe

Download them from the server you will connect them to (**Configuration → Downloads**): each server
offers the versions it was released with. They do not update themselves; how to update one is in
[Windows Agent](Windows-Agent#update) and [Linux Probe](Linux-Probe#update).

## Before you upgrade the server

Read the release notes of every version between yours and the new one. They list the steps an
upgrade needs, such as a new `docker-compose.yml`.

## See also

- [Upgrade and Roll Back](Upgrade-and-Roll-Back)
- [Ports and Endpoints](Reference-Ports-and-Endpoints)
- [Choose a Source](Choose-a-Source)
