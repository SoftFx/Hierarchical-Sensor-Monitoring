# Choose a Source

Pick by what you want to watch: a whole machine, your own application, or a script.

| You want to watch | Use | You need | Page |
|---|---|---|---|
| CPU, memory, disks and network of a Windows machine | HSM Agent | Administrator rights on the machine | [Windows Agent](Windows-Agent) |
| The same on a Debian host, plus its Docker containers | HSM Linux probe | root on a Debian 13 amd64 host | [Linux Probe](Linux-Probe) |
| Your .NET application's own numbers: queue length, last error, connection state | HSMDataCollector | .NET 8 or .NET Framework 4.7.2 | [.NET Collector Quick Start](DotNet-Collector-Quick-Start) |
| Your C++ application's own numbers | Native collector | C++17, the `hsm-collector` vcpkg port | [C++ Collector](Cpp-Collector) |
| Anything else: a script, a cron job, another language | Sensor API | Any HTTPS client | below |

You can combine them: an agent for the machine and a collector inside the application, sending to
the same product or to separate ones.

Some data has only one way in: rows with several numbers go through a collector, see
[Table Sensors](Table-Sensors), and so do crash dumps, see
[Large Files and Dumps](Large-Files-and-Dumps). Log files of applications are collected by the agent or
the probe, see [Product Logs](Product-Logs) (not released yet).

## What they have in common

- Every source sends with an **access key** of one product. Create one key per source, so that one
  source can be blocked on its own, see [Access Keys](Access-Keys).
- A source pushes values to HSM. HSM does not poll or scrape anything.
- The first value sent to a new path creates the sensor.

## The Sensor API in one command

```bash
curl -s -o /dev/null -w "%{http_code}\n" -X POST https://<HSM_DOMAIN>/api/sensors/double -H "Key: <ACCESS_KEY>" -H "Content-Type: application/json" -d '{"path":"backup/duration_min","value":42}'
```

You should see: `200`, and the sensor `backup/duration_min` in the product.

Other endpoints take other types: `/api/sensors/bool`, `/int`, `/string`, `/timespan`, `/version`,
`/file`, and `/list` for many values in one request. Every request carries the access key in
the `Key` header. Without a key, `GET /api/sensors/testConnection` tells you whether the server is
reachable. All endpoints and fields: [Sensor API](Reference-Sensor-API).

## See also

- [Concepts](Concepts)
- [Troubleshooting](Troubleshooting)
