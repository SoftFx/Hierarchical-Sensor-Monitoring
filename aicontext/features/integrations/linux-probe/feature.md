# Feature: Linux Probe (`hsm-linux-probe`)

> Owner: integrations | Last reviewed: 2026-12-13 | Canonical: yes
> Scope: The systemd-hosted Linux host probe in `src/probe-linux/` — a Rust process that hosts the native collector through its stable C ABI. Owns the host wiring (config, secrets, logging, lifecycle, packaging), the sensor set it registers, and the acquisition of its probe-only sensors; owns no wire semantics.

---

## Description

The probe (epic #1413, workstream #1415) reports a Debian host into an existing HSM server. It is
**plumbing, not a sensor library**: metric acquisition lives in the shared native collector
(`src/native/collector`), which the probe hosts through `hsm_collector.h`. This is the third native
host of that collector, after `src/agent` (Windows service) and `src/wrapper` (aggregator).

Three crates under `src/probe-linux/`:

| Crate | Role |
|---|---|
| `hsm-collector-sys` | Hand-written FFI declarations for the ABI subset the probe uses; builds the collector with CMake (`HSM_COLLECTOR_HTTP=ON`) and links it |
| `hsm-collector` | Safe RAII wrapper: `Collector`, typed sensor handles, alert builders, log sink |
| `hsm-linux-probe` | The binary: config, secrets, logging, signals, lifecycle, sensor registration, probe-only sources (`src/probe_only/`) |

**No computer node; the module node is `.probe`** (owner decisions 2026-09-29, #1493 and #1496:
one product = one host). The product root holds `.computer/…` (the host) and `.probe/` with
`.module/…` and `Docker/…` — the .NET layout with an empty `ComputerName`. `hsm.computerName` is
empty and `hsm.module` is `.probe` by default; the server bundle writes both with these values, so
its layout does not depend on the shipped probe's defaults (#1495). Other values are
accepted, not recommended. Linux probe only — the Windows agent keeps
`<MACHINE>/HSM Agent/.module`.

The probe registers **two separately pinned sets**:

1. **The parity set** — exactly what the managed `HSMDataCollector` registers on Linux
   (`UnixSensorsCollection.AddAllDefaultSensors`), 15 paths. The full parity table — every path,
   type, unit, alert, posting cadence and whether a live value arrives, captured from both
   collectors against one fake Sensor API — is the contract, and lives in
   [`src/probe-linux/README.md`](../../../../src/probe-linux/README.md); pinned by
   `probe::tests::the_registered_set_is_exactly_the_managed_unix_default_set`.
2. **The probe-only set** (#1476) — sensors the owner agreed one by one that exist **only in the
   Linux probe**, never in the shared collector catalog and never on Windows (moving one into the
   catalog is a separate, later decision). Host: `.computer/Logical cores`,
   `.computer/CPU temperature` (computer-level; a 5-minute bar of one sample a minute — 5 s until
   the owner decision of 2026-10-05). Pinned by `PROBE_ONLY_SET` in
   `probe::tests::the_registered_set_is_the_parity_set_plus_the_probe_only_set` ("nothing more,
   nothing less"), their registration and alerts by
   `probe::tests::probe_only_sensors_register_their_agreed_shape_and_alerts`. Sources, periods,
   alerts and costs: README "Probe-only sensors".
   **Disks** (#1481, part of the probe-only set) — seven sensors per mounted real filesystem under
   `.computer/Disks monitoring/`, named like the Windows per-drive sensors with a name for the
   letter (`root` for `/`, else the last mount-path segment; collisions → the whole path with
   `/` → `_`, then a counter; the mount point → name map is persisted in
   `$STATE_DIRECTORY/disk-names.json`, so a mount point's name never changes, restarts included;
   the name follows the mount point, not the device):
   `Free space on <name> disk` (MB, EMA, no absolute-size alert), `… disk %`,
   `Free inodes on <name> disk %`, `Average disk write speed on <name> disk` (MBytes_sec bar from
   `/proc/diskstats` of the whole disk), its mirror `Average disk read speed on <name> disk`
   (#1506: "sectors read" of the same samples, the same bar) and `Written per day on <name> disk` (#1485, once a day
   since #1498: decimal GB written to that whole disk during one local day, from the same counter,
   **posted once** in the day's last 30 s — TTL 26 h, a day that ended while the probe was down is
   not posted (logged once); a value whose post failed while others went out, and a measured disk
   with no mounted filesystem in the window, are logged with the disk, the day and the total;
   the mount-point identity counts only mounted filesystems; from 0 at midnight; the day and the counters persist in `$STATE_DIRECTORY/disk-written.json`
   with the boot id and each disk's identity — WWID/serial, else its mount points — so a restart
   continues the day, a reboot keeps the day (only for the same physical disk) but not the
   counters — the probe takes a final `/proc/diskstats` reading when it stops (0.8.2, #1507), so
   a clean shutdown loses only what is written after the probe stopped — and a disk renamed by the kernel never inherits another disk's day) and its mirror
   `Read per day on <name> disk` (#1506: "sectors read" from the same `/proc/diskstats` line of
   the same 5-s reads — no new I/O — posted with it; one ledger record per disk carries both
   totals with one shared day/baseline/identity/boot id, so every rule above applies to both; the
   read fields are additive `serde(default)`, so a 0.7.0 ledger loads and its read day starts at
   the first sample; an unposted day is logged once per disk in one line naming both totals).
   One constant, `DISK_SAMPLE_PERIOD` (5 s), governs the sampling of every disk counter. Block-backed types only, deduplicated by source device,
   re-scanned every 10 min (new mounts register at runtime; removed ones time out; every 5-min
   sample re-checks the mount table first; automounted and over-mounted filesystems are skipped —
   `ProtectHome=yes` unmounts a separate `/home` from the service's namespace, so it is not
   reported; logged once at WARN when `/etc/fstab` lists it). The archives
   are `statvfs`'d directly — measured not to wake sleeping disks; nothing under a mount is ever
   opened, listed or read. Pinned for demo-server (4 filesystems, 28 paths) by
   `DISKS_DEMO_SET`, built from captured `mountinfo`/`diskstats`/sysfs
   (`probe_only/disks/fixtures/`). The managed-parity `Free space on disk` (+ prediction) is a
   different sensor and untouched.
3. **The Docker Compose tree** (#1416, part of the probe-only set) — up to eleven sensors per
   Compose service under `.probe/Docker/<project>/<service>/`: `CPU` and `Memory used %` (5-minute bars
   of one sample a minute, `samplePeriodSec` — 5 s until the owner decision of 2026-10-05; CPU as
   % of the whole host; the memory limit is stated in the `Memory used %`
   description and follows a changed limit), `Disk written per hour` (decimal MB the service's
   containers wrote to block devices in one UTC clock hour, from the cgroup write counters in the
   same stats; sent just after the hour, once — the comment names the window; a clock stepped
   back at most three sample periods into the hour just posted keeps the running hour, a larger
   step resets it, and the posted hour is never posted twice (#1489); the running hour survives
   a probe restart through the state file; a running container whose cgroup lists no device yet
   counts as 0 written once some container on the host has listed a write counter, so its idle
   hour posts 0 instead of a gap, while a host that lists none (Docker Desktop) gets no sensor
   (#1574); no alert, EMA statistics), `Service status` (the Windows
   `ServiceControllerStatus` enum and its alert), `Health` (only where a healthcheck exists),
   `Restart count` (posted on change) and `OOM killed` (latched 24 h). Source: the Docker Engine
   API over its Unix socket (`probe_only/docker/`). Services present at start register before
   Start; later ones at runtime. A service first seen as a completed one-shot job (every
   container Exited (0), restart policy `no`) is not monitored until it runs.
   **Memory sensors (#1818, probe 0.14.0; no alerts):** `Own memory` (DoubleBar, MB = MiB, 5-minute
   bars; cgroup v2 `anon + shmem`, cgroup v1 `total_rss` (+ `total_shmem`) from the same Engine API
   stats, replicas summed; no page cache) registers with `CPU`. The others read the container's
   cgroup v2 files (`/sys/fs/cgroup/system.slice/docker-<id>.scope/` or `…/docker/<id>/`, readable
   under the unit's `ProtectControlGroups=yes`; no new privilege, no new Engine API call; only a hex
   id from the daemon's list goes into the path) on the stats thread: `Memory pressure %`
   (DoubleBar, Δ`memory.pressure` `some total` µs / Δt × 100, worst replica, CPU's skip rules;
   registered when the file is readable), `Memory limit hits per hour` (Int count, Δ`memory.events`
   `max` summed over replicas, the `Disk written per hour` accumulator — sent just after the UTC
   hour, persisted, baselines on first sample / restart / recreate / reset; registered when
   `memory.events` is readable **and** the service has a memory limit) and `Swap used` (DoubleBar
   MB, `memory.swap.current` summed; registered once a replica has had swap in use — remembered in
   the state file, so it re-registers after a restart and reports 0 too). `OOM killed` is also
   latched when `memory.events` `oom_kill` grew between two samples of one container start (a kill
   inside a running container); that baseline is in memory, so a kill while the probe is down is
   seen only when it ended the container. cgroup v1 (Docker Desktop on WSL2), rootless Docker: no
   cgroup directory → `Own memory` only, one INFO line per container. Pinned for demo-server's
   captures (12 Compose containers, 11 monitored services; cgroup fixtures `demo/cgroup-t0|t1`,
   102 paths with the host sensor below) by `DOCKER_DEMO_SET`.
   **Containers without log size limit (#2034, probe 0.14.0):** one Int (count) sensor per host,
   `.probe/Docker/Containers without log size limit`, beside the project nodes (a name with spaces
   cannot be a project segment). Registered once the daemon answers (before Start when it answers at
   prime). At every state poll the inspect the poll already makes is classified
   (`probe_only/docker/log_limit.rs`): driver `json-file` without a `max-size` option is unlimited
   — its file under `/var/lib/docker/containers/` grows until the container is removed and nothing
   in HSM deletes it; `local` (rotates, 20 MB × 5 by default), `json-file` with `max-size`, and the
   drivers that write no growing host file (`journald`, `syslog`, `fluentd`, `gelf`, `awslogs`,
   `splunk`, `none`, …) are not. The daemon's `log-opts` defaults are merged into
   `HostConfig.LogConfig` at create (moby `mergeAndVerifyLogConfig`), so the inspect is what the
   container runs with; a default added later reaches only new containers. Counted: every container
   of the monitored services (not excluded ones, unlabelled under `composeOnly`, one-offs or
   completed jobs), exited ones included. Posted **only when the set changes** (and once after each
   probe start; the set is not persisted): value = how many, status always Ok, the comment naming
   them `<container> (<project>/<service>)` (sorted, at most 20, then `and N more`, the same limit again for the ones not reported; none at 0).
   The default alert, value > 0, sends a warning (⚠) notification with no status change, the
   pattern of the other Docker warnings (the server has no Warning status: a posted Warning would
   be stored as Error); it fires once per posted value above 0 (a change of the set, or the post
   after a probe start), not hourly. No TTL. A failed post is posted again at the next poll. A container whose inspect fails, or answers without
   `LogConfig.Type` (logged once), keeps its last known limit; one never read is not counted and is
   named after the others, `; log driver not reported for: <names>`, so the count is visibly
   incomplete and never a confident 0, while the known containers are still reported. A change of
   that unknown set is posted too. No log size sensor: `/var/lib/docker` is root-only and the probe holds no
   capability, and the Engine API reports no log size.
4. **Top CPU processes** (#1479, part of the probe-only set; `probe_only/top_cpu/`) —
   `.computer/Top CPU processes/<name>`, the Windows agents' sensor family, **wire-identical** to
   `cpu_top.cpp`/`RunTopCpuLoop` and `WindowsTopCpuMonitor.cs` so alert templates carry over: Double,
   `Percents`, TTL 5 min, `EnableGrafana`, no statistics/alert, description `Top **<count>** CPU
   consumers by % of machine CPU` + a path line; % of the whole host summed per name; names at or above
   `minPercent`, busiest `count`, ties by name, one post per `periodMs`; at most `max(count × 8, 64)`
   names ever. Only `DisplayUnit` differs (`0` through the C ABI vs Windows `null`; the server reads it
   for Rate sensors only). **Probe-only by the owner's rule for this epic** (new Linux sources live in
   the probe; a later move into the shared catalog must mirror a managed Unix implementation over the
   same `/proc` source per rule #10, with a conformance scenario per rule #9). Source:
   `/proc/<pid>/stat` `utime+stime` deltas over `/proc/stat`'s total (Total CPU's total), stat split
   at the last `)`, identity `(pid, starttime)`; name = field 2 (= `/proc/<pid>/comm`, ≤ 15 bytes),
   normalized to the server's template-wildcard charset, kernel threads by the part before `/`
   (`kworker/…` → `kworker`). A `comm` of exactly 15 bytes (#1573, probe 0.10.0) is extended to
   the first candidate whose basename is longer and starts with it and is no interpreter
   (`hsm_linux_probe_io::procstat::extended_name`/`is_interpreter`): the top disk I/O helper's
   name for the same `(pid, starttime)` (from the `exe` link), the `exe` link, then argv[0]
   (absolute or relative; only argv[0], the arguments are never read) — `valheim_server.` →
   `valheim_server.x86_64`; a script keeps its cut name (its `exe`/argv[0] is the interpreter).
   A renamed name is logged once per name and run (INFO); the old sensor goes to Timeout. The
   description's path line is the `exe` link, or — for another
   user's process, whose link the unprivileged probe cannot read — argv[0] from `/proc/<pid>/cmdline`
   when absolute (only argv[0], cut at NUL and whitespace; the arguments never), else a note.
   **Off unless the top-level `topCpu` block enables it** (the agent's
   block and defaults). Every sensor registers at runtime, so none is in the pinned sets. Needs the
   `top-cpu.conf` drop-in (`ProtectProc=default`) to see other processes; without it, or under any
   `hidepid`, it runs on what it sees and says so in one INFO line. Cost: ≈ 1 440 records/day per
   name that stays ≥ 1 %. Details: README "Top CPU processes".
5. **Top disk I/O processes** (#1547, opt-in, unadvertised; probe-only set; `probe_only/top_disk_io/`) —
   `.computer/Top disk writers/<name>` and `Top disk readers/<name>` (Double, `MBytes_sec`, 1 MB =
   1024², every `periodMs` 60 s: names at or above `minBytesPerSec` 1 MiB/s, the fastest `count` 10,
   TTL 5 min, `EnableGrafana`) and `Written per day by process/<name>` / `Read per day by
   process/<name>` (Double, decimal GB, the top `count` names by the day's total, posted once in the
   day's last 30 s, TTL 26 h). **Two processes:** reading another user's `/proc/<pid>/io` needs
   `CAP_DAC_READ_SEARCH` + `CAP_SYS_PTRACE` (a 0400 file whose read is also ptrace-gated; either
   alone reads `EACCES` — measured), and a holder of both can read the whole host filesystem via
   `/proc/<pid>/root`, so the probe holds neither. The root helper **`hsm-linux-probe-io`** (crate
   `src/probe-linux/hsm-linux-probe-io`, unit `hsm-linux-probe-io.service`, in the same `.deb`,
   disabled; `User=root Group=hsm-probe`, only those two capabilities, `PrivateNetwork`, no address
   families, `ProtectProc=default`, syscall filter without `ptrace`/`process_vm_*`/
   `open_by_handle_at`/`@privileged`/`@resources`) reads `topDiskIo.enabled/periodMs` from the
   config (exits 0 when off) and every `periodMs`, plus once in the day's last 30 s, reads every
   `/proc/<pid>/{stat,io}`, every thread's `task/<tid>/io` and, for a 15-byte `comm`, the `exe`
   link, and replaces `/run/hsm-linux-probe-io/snapshot` atomically (`0640 root:hsm-probe`; format
   version 2 since 0.10.0: header `hsm-linux-probe-io 2 seq= mono_ns= wall_ms= kind=regular|final`,
   lines `pid start ppid kthread sigchld_ignored read write reaped_read reaped_write cminflt name`
   — reaped = `io` minus the live threads' (exited threads + reaped children, `signal->ioac`),
   `cminflt` = stat field 11 (grows only with a reap; a process with a reaped part has its stat
   re-read after its `io`), name = comm or its `exe` full name, percent-escaped; the probe also
   reads version 1, without the split). The probe ticks
   every 5 s and consumes each new snapshot once: regular → speeds (interval from the snapshots'
   monotonic times), any in the day's last 30 s → the day's post. A missing/unreadable/stale (> 3
   periods) snapshot (judged by the age of the last good one; the helper unit keeps it across restarts with `RuntimeDirectoryPreserve=yes`; `install.sh` with the block off, `uninstall.sh` and `postrm` delete it, since it lists every process) is one WARN per outage naming the unit, nothing posted; recovery one
   INFO. Counters: `write_bytes` / `read_bytes` (block I/O, not `wchar`/`rchar`;
   `cancelled_write_bytes` not subtracted) over top CPU's process table and name rule (the stat
   parser and `read_processes` live in the helper crate, re-exported; `sensor_name`), identity
   `(pid, starttime)`; unlike top CPU a process started since the previous snapshot — and younger
   than every process it held — is credited with its whole counters (they start at 0); unknown
   counters keep the previous ones. The kernel adds a reaped child's whole counters to its parent's
   before it removes the pid, so each vanished process's last-seen counters are subtracted from its
   reaper (its parent at the previous snapshot if alive, else the first live ancestor up the chain;
   `hsm_linux_probe_io::scan::receiver`, shared); the helper re-reads every such receiver's `io`
   after its scan so the jump is in the same snapshot whatever the read order, and a process reaped
   between its `stat` and `io` reads counts as vanished; a remainder that does not fit is tried once
   more, then dropped (debug line); a reaper ignoring `SIGCHLD` (stat field 33, `sigignore`) autoreaps and is not
   corrected. **Attribution (#1572, 0.10.0):** a process's delta is split into its children's —
   the growth of its reaped part over an interval in which its `cminflt` grew (else exited
   threads', i.e. its own), capped at the delta, take-backs out of it first — and its own. The
   children's rest goes to the names of the vanished processes a snapshot saw whose reaper walk
   ends at it (shared by their last measured interval, else their own lifetime counters; none of
   them when both are 0), and when there are none (or none moved anything) to
   **`children of <reaper>`** (no parentheses: not in the
   template-wildcard charset) — never to the reaper's name; such names get no path line. A
   version-1 snapshot, a kernel thread or unreadable threads: no split (the old rule). Known
   limits (README "Limits"): a process too short-lived to be read has no name of its own (it is
   `children of <reaper>`, or part of a seen sibling's share in the same interval); the split among
   several vanished processes is an estimate; a thread exiting in a reap interval counts as
   children's; an orphan whose parent died first in
   the same interval is taken back from its grandparent (the real reaper shows it a second time);
   an `SA_NOCLDWAIT` reaper is cut by its children's counters. The day follows `Written per day on
   <disk>` (post window, after-post bytes to the next day, missed day logged once, never an invented
   0) but is **in memory only**: a restart starts the day afresh (the comment says since when).
   **Off unless the top-level `topDiskIo` block enables it**; no server switch; `install.sh` enables
   and restarts the helper from an enabling host config and stops/disables it otherwise
   (`uninstall.sh` and `prerm` disable it). Every sensor registers at runtime. Not in the
   shared catalog, so no Windows counterpart and no conformance scenario. Details: README "Top disk
   I/O processes".
6. **Network** (#1711, probe 0.11.0; `probe_only/network/`) — the Windows hosts'
   `.computer/Network/…` sensors on the same paths, **on unless `probe.network.enabled` is
   `false`**:
   - **TCP counters.** `Connections Established Count`, `Connection Failures Count` and
     `Connections Reset Count` are the collector's own catalog rows. The probe registers them
     through `hsm_collector_add_default_sensor` (`Collector::network_counter_sensor`), so the
     registration is the Windows one byte for byte. It feeds them once a minute from
     `/proc/net/snmp` `Tcp:` `CurrEstab` / `AttemptFails` / `EstabResets`, which are the RFC 1213
     counters PDH reads on Windows. Linux keeps one TCP MIB for IPv4 and IPv6, so these are
     already the sum.
   - **Deltas** (`AttemptFails`, `EstabResets`) follow the managed `ConnectionsDifferenceSensor`:
     the first read is the baseline, nothing is posted for a minute in which the counter did not
     move (hence TTL never), a counter that went down becomes the new baseline, and a failed read
     keeps the baseline. `Connections Established Count` has TTL 5 min and shows when the source
     stops.
   - **Speed bars.** `<iface>/Received MB,sec` and `<iface>/Sent MB,sec` copy
     `RunNetworkSpeedLoop`'s registration: DoubleBar, `MBytes_sec`, EMA, KeepHistory 90 days,
     TTL 5 min, Grafana on, the same description. They are 1-minute bars of samples taken every
     10 s from `/proc/net/dev` octets. A direction gets a sensor when it first moves at least
     0.005 MB/s. An interface seen for the first time, or one whose counter went down, gives no
     value for that interval, and a failed read drops the baseline. They register at runtime, so
     they are not in a pinned set.
   - **Two wire differences** from Windows, both because a custom bar created through the C ABI
     cannot express them: the bar is posted when it closes (Windows also posts the open bar every
     15 s), and it registers `Alerts: null` instead of `[]`.
   - **Interfaces.** By default only physical ones (`/sys/class/net/<if>/device`), because
     Docker's `veth` names change with every container recreate. `probe.network.interfaces`
     patterns replace that rule. Loopback is never reported, and at most 32 interfaces get
     sensors.
   - **Rule #10.** It binds one path to one mechanism per OS. Across OSes the meaning carries
     over (the same MIB counters). A managed Unix implementation, if ever written, must read the
     same files.
   - **Link health** (Linux only, `network/health.rs`), per reported interface: `Link up` (Bool,
     AggregateData, from `operstate`, `unknown` → `carrier`; checked every 10 s, posted on change
     and every 5 min, TTL 15 min; created the first time the interface is seen up; an interface that
     leaves `/proc/net/dev` is posted down once, then left to the TTL), and
     `Carrier changes` / `Errors` / `Drops` (Int, Count: per-minute deltas of `carrier_changes`
     and the `/proc/net/dev` rx + tx `errs` / `drop` columns, posted only when non-zero, no TTL,
     created on the first non-zero minute).
   - **Wi-Fi signal** (Linux only, `network/wifi.rs`): `Signal dBm`, a 1-minute DoubleBar of 10 s
     samples from `/proc/net/wireless` (a row exists only while associated, so no TTL; a value
     without the kernel's "updated" `.` and a non-dBm level are skipped). The `link` quality column
     is not reported (#1731): on cfg80211 it is the signal plus 110, clamped to 0–70. BSSID, channel and
     channel width need nl80211 and are not reported (owner's decision in #1711: no netlink
     dependency). A missing `/proc/net/wireless` is silent on a host without Wi-Fi.
   - **Reachability** (opt-in, `probe.network.reachability`, off by default; `network/
     reachability.rs`): every 5 s a TCP connect (`std` `connect_timeout`, 1.5 s, both targets in parallel; no ICMP) to the
     lowest-metric IPv4 default gateway of `/proc/net/route` on `gatewayPort` (53) and to
     `internet` (`1.1.1.1:443`). `Reachability/<Gateway|Internet>/Connect time ms` (DoubleBar,
     ms, no TTL) and `Connect failures` (Int, per minute, 0 included, TTL 5 min). A refused
     connect is an answer from the gateway only; no default route is a gateway failure; a
     point-to-point default route or an unreadable route file skips the gateway attempt, and a
     minute with no attempt posts no `Connect failures`. Registered before Start (`REACHABILITY_SET`).
   - **Not built:** `Connection failures rate` (needs a Rate type in the Rust wrapper).
   - Pinned by `NETWORK_SET` and `network::tests::the_tcp_sensors_are_the_windows_catalog_rows`.

Probe-only sensors go through the collector's public sensor API, so wire format, queuing,
batching, retry and TLS stay the library's; only the acquisition (a sysfs read, a `statvfs`, an
Engine API call) and the schedule live in the probe.

**Alerts.** The wrapper binds the collector's alert DSL: `Collector::alert(kind)` →
`AlertBuilder` (conditions, notification / scheduled notification, icon, `sensor_error`,
confirmation / inactivity period, `disabled`) → `attach_alert` on any sensor handle. An alert is
part of the sensor's registration: before Start it rides the Start batch; while the collector runs
(collector 0.9.1) attaching re-records the registration and the live transport re-posts it, which
is how a sensor created at runtime (a Compose service seen after start) gets its alerts. Attaching
is refused only while the collector stops. HSM alerts
can only raise a sensor to Error; a "warning" is a notification with the ⚠ icon and no status
change, as in the managed Total CPU / Free RAM defaults. Enum state sensors use
`Collector::enum_sensor_with_options` (collector 0.9.0) — EnumOptions + SensorOptions, the managed
`Service status` shape; `aggregate_data` must be set explicitly (it is not defaulted to true).

**Configuration.** `probe.hostSensors.{enabled, cpuTemperature}`,
`probe.disks.{enabled, exclude, writeSpeed}` (`exclude`: mount-point patterns with `*`) and
`probe.docker.{enabled, socket, composeOnly, samplePeriodSec, oomLatchHours, exclude}` (`exclude`:
`project/service` patterns with `*` wildcards, not monitored and dropped from the state),
`probe.network.{enabled, interfaces}` (`interfaces`: interface-name patterns with `*`; empty = the
physical interfaces), switches all
default `true` (and the `exclude` lists empty), so a config without those sections turns everything
on. The host switches covered the disk sensor before 0.4.0, so while `probe.disks.enabled` is unset a
`hostSensors.enabled: false` or the deprecated `hostSensors.disk: false` still disables the disks
(an upgrade never switches them back on); an explicit `probe.disks.enabled` wins.
`topCpu.{enabled, periodMs, minPercent, count}` sits at the **top level**, not under `probe` — HsmAgent's
block, keys, defaults (`false`, 60000, 1.0, 10) and checks — so the server writes one block for both
bundles (#1479). `topDiskIo.{enabled, periodMs, minBytesPerSec, count}` (#1547; `false`, 60000,
1048576, 10; checked only when enabled) sits at the top level too; one under `probe` is ignored, as the
install bundle's top-level-only check ignores it.

**Packaging.** `src/probe-linux/packaging/build-deb.sh <version>` builds the `.deb` in a plain
`debian:13` container (layout `/usr/bin`, `/lib/systemd/system`, the skeleton at
`/usr/share/hsm-linux-probe/config.example.json` — **no conffile** since 0.3.1: postinst seeds
`/etc/hsm-linux-probe/config.json` only when it is absent, so no upgrade stops at a prompt or touches
the operator's file; purge removes it; `Depends:
libcurl4t64, ca-certificates, libc6, libstdc++6, libgcc-s1`, checked against the binary's shared
libraries). A fresh install creates the `hsm-probe` user and does not start the unit; an upgrade
restarts it if it was running (prerm leaves a `/run` marker, postinst starts it). Docker socket
access is a drop-in (`hsm-linux-probe.service.d/docker.conf`, `SupplementaryGroups=docker`) that
postinst writes (fresh install / the upgrade from before 0.3.0 only, so an operator's removal sticks) through
`/usr/lib/hsm-linux-probe/docker-access.sh` only where a `docker` group
exists — never in the unit, which would then not start on a host without one. The package also
ships `/usr/lib/tmpfiles.d/hsm-linux-probe.conf` (#1418): the probe rolls its log file daily and
never deletes one, so `systemd-tmpfiles-clean.timer` deletes log files not written for 30 days.
`packaging/smoke-deb.sh` install-smokes a package in a clean `debian:13` (apt-resolved Depends,
`--version`, user + seeded config, run against an unreachable server and SIGTERM, reinstall over an
edited config, purge); the `deb` job of `probe-linux.yml` runs build + smoke on every probe PR.

**Release channel (#1418)** — the `agent-v*` model (`../../server/agent-download/feature.md` →
*Packaging*). The probe version is `[workspace.package] version` in `src/probe-linux/Cargo.toml`
(what `--version` and `.probe/.module/Version` report). Pushing `probe-v<X.Y.Z>` runs
`.github/workflows/probe-release.yml`, which fails unless the tag equals that version, is a plain
`X.Y.Z` (a semver pre-release would sort above the release in dpkg, and git refs cannot carry `~`)
and sorts above every released `probe-v*` (apt refuses a lower version as an upgrade); it builds
with `build-deb.sh` in `debian:13`, runs `smoke-deb.sh`, and publishes
`hsm-linux-probe_<X.Y.Z>_amd64.deb` + `.deb.sha256` with `--latest=false` from a job that alone holds
`contents: write`, then re-asserts the "Latest" badge on the newest `server-v*` release and watches
it for ~30 s (GitHub moved it to `probe-v0.8.1` a moment after a read-and-decide check had passed;
#1507 — `agent-release.yml` does the same). `workflow_dispatch` is a dry run (build, smoke, artifact; no release). The server ships
the release named in `src/server/HSMServer/probe-release.txt` (`../../server/linux-probe-download/feature.md`
→ *Staging*). Trials are `~trialN` (local) or `~ci` (CI artifact) and sort below the release.
Operating the package — install, upgrade, rollback, retention, the sleeping-disk acceptance check,
measured cost — is `src/probe-linux/RUNBOOK.md`.

**Product logs: the bundled Vector (#2040, probe 0.15.0)** — part L1 of step 5 of epic #2034
(ADR-0026, `docs/decisions/0026-product-logs-vector-and-victorialogs-set-up-by-hsm.md`). The package
ships the Vector release pinned in `src/vector/vector.pin` (version + SHA-256 of the Linux musl
archive and the Windows zip, one pin for both agents): `packaging/fetch-vector.sh` downloads it
and refuses another hash, `build-deb.sh` packages the binary unmodified as
`/usr/lib/hsm-linux-probe/vector/vector` with its licence and notice files under
`/usr/share/doc/hsm-linux-probe/vector/`, and the unit `hsm-vector.service` (installed disabled,
`ConditionPathExists=/var/lib/hsm-vector/config/00-base.json`, root with only
`CAP_DAC_READ_SEARCH`, state in `/var/lib/hsm-vector/{config,data,shared}`). Own unit name,
binary and directories, so a Vector installed by other means runs beside it. Upgrade: prerm stops a
running Vector with a `/run` marker, postinst starts it again; remove deletes `config/` and
`shared/secrets.json` (the log store's login); purge deletes `/var/lib/hsm-vector`. Nothing configures or
starts Vector yet: the server's log settings, the configuration writer, deletion and the sensors
are later parts of #2040. The crate `hsm-linux-probe-logs` holds what the deletion rule will rest on:
`fingerprint` (Vector 0.63's `first_lines_checksum`, CRC-64/ECMA-182 via the `crc` crate Vector uses,
with `lines`, `ignored_header_bytes`, `max_line_bytes`, the two-byte gzip check; gzip files are
`Compressed`, never delivered, so since 0.18.0 deleted only after their retention) and `checkpoints` (`<data_dir>/<source>/checkpoints.json`, version
"1" only, `u64` checksums parsed exactly; any other format is an error, so nothing is deleted).

**Product logs: the root helper and the sensors (#2040, probe 0.16.0)** — part L2 of step 5. A new
binary in the same crate, `hsm-linux-probe-logs` (feature `helper`, on by default; the probe links
the crate with `default-features = false` and uses only `status`), runs as root under
`hsm-linux-probe-logs.service` (installed disabled; no `User=`, since `User=root` with
`NoNewPrivileges=yes` makes systemd drop `CAP_SETUID`; bounding set `CAP_DAC_READ_SEARCH
CAP_DAC_OVERRIDE CAP_FOWNER CAP_SYS_PTRACE CAP_CHOWN CAP_SETUID CAP_SETGID CAP_KILL`, `AF_UNIX`
only and no IP, `ProtectSystem=strict` + `ReadWritePaths=/var/lib/hsm-vector` + the policy's deletion roots
bound writable from their view by the `policy.conf` drop-in (below), `SystemCallFilter=@system-service ~ptrace process_vm_readv
process_vm_writev` with `EPERM`, `MemoryMax=512M`). `CAP_SYS_PTRACE` is needed: the kernel gates
another user's `/proc/<pid>/fd` links and `fdinfo` on ptrace access, which `CAP_DAC_READ_SEARCH`
does not give (checked under systemd: `EACCES` without it). The sandbox limits the helper's own
mistakes, not a helper under an attacker's control: uid 0 with `AF_UNIX` can still ask systemd over
D-Bus for anything, and `CAP_SYS_PTRACE` can write `/proc/<pid>/mem` with `ptrace()` filtered; the
helper's defence is its input (a structured handover under a root-owned policy). Why a separate root helper: the probe has no
capability and `MemoryMax=64M` (`vector validate` needs 100–230 MiB), cannot write
`/var/lib/hsm-vector`, manage units, read other processes' `/proc/<pid>/fd` or delete other users'
files; `hsm-linux-probe-io` has no network and runs no child. Input:
`/var/lib/hsm-linux-probe/product-logs/host-configuration.json` (`host_config`: `{version, files:
[{name, version, spec}], secrets}`; `spec` is the structured schema below; secret values 1–1024
printable ASCII without `"`, `\` or `SECRET[`); read only as a regular file (`O_NOFOLLOW|O_NONBLOCK`,
fstat) owned by root or `hsm-probe` with no group/other bits, at most 16 MiB. The probe writes it
(part L3, below); a handover the helper cannot read or refuses as a whole is named in its status
(`handover`), and so is a local policy that is not good (nothing is applied then).

*Why structured (security review of L2, 2026-12-05).* With Vector JSON as the handover, whoever
writes the host configuration had unconfined root: an `exec` secret backend runs during `vector
validate --resolve-secrets`, `exec`/`lua` run programs, `remap.file` and a `file` source plus a sink
read and ship any file, VRL `http_request`/`dns_lookup` reach the network, `api`/`data_dir`/`proxy`/TLS
files redirect Vector. Now the helper generates every Vector file itself (`schema`), checks it
against a root-owned local policy (`policy`), runs Vector as `hsm-vector` and `vector validate` as
`hsm-vector-validate`, and works on deletion folders through descriptors.

*The handover schema (`schema::FileSpec`; step 3, the server's part, sends exactly this).* One
`spec` per file, camelCase, unknown fields refused at every level:

```json
{
  "sources": {
    "<id>": { "type": "file", "include": ["/var/log/hsm/app/*/*.log"], "exclude": [],
              "maxLineBytes": 4194304, "retentionSecs": 604800, "deleteOutsideRoot": false,
              "globMinimumCooldownMs": 1000 },
    "<id>": { "type": "journald", "includeUnits": ["app.service"], "excludeUnits": [] },
    "<id>": { "type": "docker_logs", "includeContainers": [], "excludeContainers": [],
              "includeImages": [], "includeLabels": [], "startPattern": "<regex>",
              "module": { "product": "<guid>", "containers": [ { "name": "shop-api",
                          "prefix": false, "enteredAt": "2026-12-15T10:00:00.0000000Z" } ] },
              "leaveOut": [ { "source": "<module source id>",
                              "containers": [ { "name": "shop-api", "prefix": false } ] } ] }
  },
  "transforms": {
    "<id>": { "type": "remap", "inputs": ["<id>"], "source": "<VRL>",
              "dropOnAbort": true, "dropOnError": false, "rerouteDropped": false },
    "<id>": { "type": "route", "inputs": ["<id>"], "route": { "<output>": "<VRL condition>" },
              "rerouteUnmatched": false },
    "<id>": { "type": "filter", "inputs": ["<id>"], "condition": "<VRL condition>" }
  },
  "sinks": {
    "<id>": { "type": "http", "inputs": ["<id>", "<route id>.<output>"],
              "uri": "https://<sink host>[:port]/insert/jsonline?...",
              "auth": { "strategy": "basic", "user": "SECRET[store.<key>]", "password": "SECRET[store.<key>]" },
              "headers": { "AccountID": "0", "ProjectID": "0" },
              "compression": "none|gzip|zstd", "buffer": "memory|disk" }
  }
}
```

Rules: ids `^[a-z0-9][a-z0-9_-]{0,63}$`, not `hsm_*`/`hsm-*` (the base file's; a duplicate across
files is left to `vector validate` of the whole set), at most 256 components a file; `inputs` name components or `<route>.<output>`
(no wildcards; other files' components allowed), and `<remap>.dropped` of a remap with
`rerouteDropped: true`; the three remap booleans are optional, rendered as `drop_on_abort`,
`drop_on_error`, `reroute_dropped` only when sent (Vector's defaults otherwise: true, false,
false). The server's masking remap uses `dropOnError` + `rerouteDropped` so a runtime error sends
the line to `<id>.dropped` (a later remap marks it "masking failed") instead of passing it on
unmasked; with `dropOnAbort` left at true an aborted line goes there too. File patterns (include and exclude) plain
absolute (no `.`, `..`, `//`), and no part that starts with `.` and has a wildcard (`.*`, `.?`,
`.[..]`, `.{a,.}`): the `glob` crate Vector uses matches such a part against `.` and `..`, so
`/var/log/hsm/.*/.*/.*/etc/x` climbed out of the read root (re-review, 2026-12-05); each under a
policy `readRoots` entry up to its first wildcard; `journald` needs at least one unit (the whole
journal is never shipped) and every `includeUnits` entry must match a policy `journaldUnits` pattern
(as Vector reads it: `.service` added to a name without a dot); `docker_logs` needs at least one
`includeContainers` entry (every container is never shipped), each a container name starting with
a policy `containers` prefix and not all hex; since 0.18.18 a `docker_logs` source may carry `startPattern` (rendered as on a file source,
below), `module` (a module source: `product` a lower-case GUID, 1 to 256 `containers`, each a valid
container name once, `prefix`, `enteredAt` as `YYYY-MM-DDTHH:MM:SS.fffffffZ`, the names exactly those
of `includeContainers`) and `leaveOut` (at most 256 names in all, each entry a source id other than its own with at
least one valid name): both are read by the claims (below) and rendered as nothing of their own.
`leftOut` (`{container: {name, prefix}, to: "<source id>"}`, at most 256 exact names) and `found`
(since 0.19.0, the containers read, below) are the helper's own; the server never sends them, and
what it did send there is replaced; an id ending in `__files`, `__parse`, `__parts`, `__line`, `__lines`,
`__records` or `__files_<12 hex digits>` is refused (the rendering makes those); `auth` is `basic {user, password}` or `bearer {token}`, each
exactly `SECRET[store.<key>]`; `SECRET[` and `{{` appear nowhere else; headers are 1–64 of
`[A-Za-z0-9-]` and not `Host`, `Authorization`, `Proxy-Authorization`, `Connection`,
`Content-Length/Type/Encoding`, `Transfer-Encoding`; the URI is `https://host[:port][/path?query]`
with no user part, and its host must pass `Policy::check_sink`; every VRL text (remap source, route
and filter conditions) is at most 64 KiB, has no control characters but line breaks and tabs, and
calls none of `log`, `assert`, `assert_eq`, `http_request`, `dns_lookup`, `reverse_dns`,
`get_env_var`, `get_secret`, `set_secret`, `remove_secret`, `validate_json_schema`, `parse_proto`,
`encode_proto`, `parse_etld`, `parse_groks`, `find_enrichment_table_records`,
`get_enrichment_table_record`, `get_vector_metric`, `find_vector_metrics`,
`aggregate_vector_metrics` (a regex over the call form — the name, an optional `!`, `(`, with
spaces or comments between — so a `.log` field or a comment passes; the VRL 0.63 functions that
reach the network, the environment, secrets, files or Vector's internals, and those that write
event contents to Vector's own log, i.e. the journal: `log()` copied events there in the
re-review). Not closed: the error message of a failing fallible call (`parse_json!(.message)`)
can still quote part of an event into Vector's log. The
helper renders the rest: file sources `read_from: beginning` (Vector's default checksum
fingerprint); http sinks
`method: post`, `encoding.codec: json`, `framing: newline_delimited`, request timeout 60 s, batch
1 MB / 1000 events / 1 s, acknowledgements on, `retry_strategy: all`, buffer `memory` 1000 events
or `disk` 1 GiB, both `when_full: block` (ADR-0026 point 7). Nothing else can be expressed: no
`exec`, `lua`, `remap.file(s)`, `proxy`, `tls`, `docker_host`, `journalctl_path`,
`journal_directory`, `extra_args`, and no top-level `secret`, `data_dir`, `api`,
`enrichment_tables`, `schema`, `provider` or `tests`.

*Module folders (`logFilesOnly`, since 0.18.5, #2118).* A `file` source the server marks
`logFilesOnly: true` (the folder of a product's module: `aicontext/features/server/product-logs/feature.md`
→ *The module-folder path*) reads only the built-in extensions `schema::LOG_FILE_EXTENSIONS`, `.log`
and `.csv`, which the configuration cannot widen: an include pattern whose file name (after the last
`/` or `\`) does not end with one of them in any case, has nothing before it, or holds `[`, `]`, `{` or
`}` refuses the source's file (`only files ending with .log or .csv are read from a module's folder`),
reported `not applied` for that source while the rest is applied. The mark is not rendered into
Vector's file; `readRoots` applies as to any source. An agent before 0.18.5 refuses the field as
unknown, the same way.

*Multi-line records (`startPattern`, since 0.18.6, #2118 part 3).* A `file` source may carry
`startPattern`, the regex a record starts with (the server sets it on a module's source whose
kind's parsing has one). It is rendered as Vector's `multiline` on that source: `start_pattern` and
`condition_pattern` both the pattern, `mode: halt_before` (a line that matches starts a record, the
lines up to the next one that matches join it, a line before the first match is a record of its
own) and `timeout_ms: 1000` (`schema::MULTILINE_TIMEOUT_MS`: the last record of a file that stopped
growing is sent one second after its last line; the lines of one record are written at once). The
helper checks it (`schema::check_start_pattern`): 1 to 2000 characters, no control characters, no
`SECRET[`, and a regex the `regex` crate compiles. That last check is the only one before Vector
runs it: `vector validate` accepts a `multiline` whose pattern does not compile, and Vector then
stops at start with a configuration error (exit 78), which would stop every source of the host. A
refused pattern refuses its source's file alone (`not applied` with the reason). Vector's `file`
source has no limit on a joined record (its `max_line_bytes` holds per line); the guard of the
shared pipeline cuts a record too long for the store. An agent before 0.18.6 refuses the field as
unknown, per file.

*The local folder (`/var/lib/hsm-vector/local`, since 0.18.8, #2118 part 8; ADR-0026 point 15 as
amended).* The host administrator's own Vector configuration, beside HSM's: `hsm-vector.service`
passes it as a second `--config-dir`, so Vector loads both and its `--watch-config` reloads on a change
in either. postinst creates it empty when it is missing and sets the folder itself (not what is in
it) to root:hsm-vector 0750 on every configure; a link there is left alone (the probe refuses it); the
probe never writes or deletes in it; remove keeps it, purge deletes it. Vector loads the
folder's top-level `*.toml`, `*.yaml`, `*.yml` and `*.json` and its `sources/`, `transforms/`,
`sinks/`, `enrichment_tables/` and `tests/` folders (`apply/local.rs` lists the same). The policy does
not apply to it (it is the administrator's; root writes it), and it is not checked for conflicts by HSM:
Vector's own validate does that across the two folders (a duplicate component id, a second
`data_dir`).
Each apply pass first checks that the folder is trusted: the folder, its component folders and its
files not links, no file with a second name (a hard link: its other name may be anywhere), owned by
root (or the probe's own uid, for the tests) and not writable by group or others; otherwise it fails as
`not trusted: <path> is writable by group or others (mode 777)` (or `is a link`, `has 2 names (a hard
link)`, `is not root's (uid N)`, `is not a regular file`) without a validate. Each folder is judged
before it is listed and each file before it is opened, and only a regular file is opened
(`O_NOFOLLOW|O_NONBLOCK`), so the probe, as root, never reads past `local` through a linked component
folder or blocks on a FIFO or a device; the first thing not trusted ends the check. A trusted folder is validated with the set
the apply would reach (`--config-dir local`; with no file in it, no validate): the folder is blamed
only when that set validates without it and fails with it, so a local sink reading a source HSM sends
in the same configuration is not held, and when HSM's own set fails without it the
folder is not judged that pass. When the folder is what fails (not trusted, or the set without it
validates), nothing is changed: no
file written, no reload, no restart, so Vector keeps running its last good configuration (it refuses
its own reload of the broken file, `reload aborted`, and a restart would not start); every file the
server sent is reported as it was applied, or refused `held: the local Vector configuration is
invalid: <why>` with its last good version kept. Each pass compares the folder's snapshot (names,
sizes, times, a CRC-64 of each file's content, and whether it is trusted) with the last one, so fixing
the folder applies again at the next tick. The
state is the comment of the `Configuration` sensor: `Local Vector config on this host: N files, valid.
Not managed by HSM.`, or `..., invalid: <first error line>. Not managed by HSM. Vector keeps its last
good configuration; HSM's changes wait until it is fixed.` with the sensor Error. If a narrowed
policy has just stopped Vector for a file it no longer allows, the hold starts Vector again with what
is left only when the folder is trusted (the hold is for a file of it that does not validate with the
set the apply reaches) and Vector validates what is left with it. A folder that is not trusted or
cannot be read never gets Vector started on it, even when it would load (Vector would run its content
with the store's logins); then, or when the rest does not validate with the folder, Vector stays
stopped and the comment says `Vector is stopped` instead. Vector runs only
while HSM sends a configuration, so the folder is read only then: a configuration with no file is not
held by it (Vector stops, and the folder is neither validated nor reported).

*A module folder reported by a host (`host`, since 0.18.9, #2118 part 4).* Modules report their
log folder per host, and the server composes one configuration per platform for every host of a
product, so a generated `file` source carries `host`: the computer that reported the folder
(optional; 1 to 253 of `A-Z a-z 0-9 . _ -`, starting with a letter or digit, the server's rule;
another shape refuses the file, as does `host` on a source that is not `file`). It is never rendered
into Vector's file. The helper takes the configuration in through
`host_config::HostConfiguration::for_host(this_host_names())` before anything else sees it (the
apply, the read-position sweep, the deletion rule's sources, the status and sensors, and
`--explain`), so all of them see the same set:

- The host's names (`host_config::this_host_names`), compared case-insensitively (ASCII):
  `gethostname` (what Vector's `host` field carries) and its first label, before the first `.` (a
  .NET application on Linux reports `Environment.MachineName`, that label). A name that cannot be
  read is left out; with none, no name matches and every source marked with a host is left out.
- A file whose spec has a `file` source with a valid `host` that matches none of them is left out
  as if the server had not sent it: not refused, no `not applied`, no `Sources/<id>` state, no prune
  note. Every input of the files that stay naming one of its components (`<id>` or any
  `<id>.<output>`: the source, a stamp, a route's outputs, a remap's `.dropped`, the parsing's
  `p-<key>-out`) is removed, so the shared `pipeline.json` reads the other sources without a
  `no longer reads` note on every other host; a transform or sink left with no input by that goes
  too, and a file left with no component goes. With `knownSources` present the left-out sources join
  it (up to its 1 024), so their read positions stay for when the host's name comes back. The
  configuration's version is the server's, unchanged.
- A source marked with this host's name, or not marked, goes on unchanged.

An agent before 0.18.9 refuses the field as unknown (`deny_unknown_fields`): it reports that
folder's file `not applied` and applies the rest; there is no version gate.

*The agent's own logs (#2118, 0.20.0).* With `productLogs.enabled` the agent reports the folder of its own log as
the module `agent` of its own product, at every start (`report_log_folder_for`, before the collector starts; the
computer name is the one the product logs compare). The server reads it through "HSM Agent template"
(`aicontext/features/server/product-logs/feature.md`).
- **The log file is on by default.** `logging.directory` left out is `/var/log/hsm-linux-probe` (the shipped
  configuration has always named it); `null` switches the file off, and nothing is reported then. The journal gets
  the same lines as before. A file that cannot be opened is a warning in the journal, as before.
- **Allowed by default, for the own product only.** `/var/log/hsm-linux-probe` is a read root whatever
  `logs-policy.json` says (it is not written there; `--allow-folder` answers "covered"), and Vector's view has it.
  `Policy::check_read_by` refuses a source of another product (its ids carry a product tag) that reads it, also
  with wildcards from a folder above it that the host's administrator allowed (`platform::may_reach`). It is no deletion root: `systemd-tmpfiles` deletes files after 30 days, shipped or not. A
  `logging.directory` elsewhere is reported as it is and needs `--allow-folder` like any folder.

*The computer's own log (#2034, 0.21.0).* The server sends it, for the agent's own product only, as a `journald`
source with `wholeJournal: true` and no units. The helper takes it only for an untagged (own) component and only
when `journaldUnits` holds `*` itself (`Policy::check_whole_journal`: a narrower pattern does not allow it, however
many units it matches); it renders `since_now: true` with `journalctl` arguments for every boot, merged, so the first
read starts at new lines and a restart or a reboot goes on from Vector's cursor without loss or repeat (Vector's own
`current_boot_only: false` is refused with systemd 250 to 257; the arguments were tried with systemd 245, 249, 252,
257 and 263). Until allowed, that source alone is refused with "the system log: '*' is not in journaldUnits of …":
its sensor says `not applied` with the text and status Ok, every other source is applied and `Configuration` says
"applied" (`policy::is_system_log_not_allowed`, `FileOutcome::waits_for_system_log`; the server shows a yellow wait);
any other refusal stays a problem. `sudo hsm-linux-probe-logs --allow-system-log` (root only, no other action with it,
nothing the server sends calls it) adds `*` to `journaldUnits`, keeps every other key, writes the drop-ins and runs
`systemctl daemon-reload` and `systemctl try-restart hsm-linux-probe-logs hsm-vector`; run again it changes nothing.
The stamp keeps the level (from `PRIORITY`), `unit`, `program` (the kernel's lines say `kernel`) and `pid`; the agent's
own lines (unit `hsm-linux-probe.service`) are dropped while the module `agent` reads its file. A product's own
journald source of some units runs beside it (two journald sources validate together).
- **No loop.** The agent logs changes of the product logs, not amounts; Vector's log goes to the journal.

*The local policy (`policy`; `/etc/hsm-linux-probe/logs-policy.json`, root 0644, seeded by postinst
from `packaging/logs-policy.example.json`).* `{sinkHosts: [], readRoots: ["/var/log/hsm"],
deletionRoots: ["/var/log/hsm"], minRetentionSecs: 3600, deleteUndelivered: true, journaldUnits: [],
containers: []}` are
the defaults (also for a missing file): nothing is shipped, no journal unit and no container may
be read. `journaldUnits` are glob patterns over unit names (`app-*.service`; unit name characters
plus `*?[]`), `containers` are container name prefixes (`[A-Za-z0-9_.-]`, first alphanumeric). The
configuration can only narrow it: a sink host not listed, a pattern outside `readRoots`, a journal
unit or container filter the policy does not cover refuses the file (since 0.18.0 a retention below
`minRetentionSecs` is raised to it, not refused); deletion needs the file under a `deletionRoots` entry, and outside `/var/log/hsm` also
the source's `deleteOutsideRoot`. Roots are plain absolute (checked on the text: an interior `.` is
refused too) printable ASCII without space, quote, `\`, `%` or `:` (they become `BindPaths=` and
`BindReadOnlyPaths=`). A policy that is not a regular root-owned file writable by root only, or does
not parse, makes the helper apply and delete nothing. `--write-unit-drop-ins` (postinst runs it)
writes two drop-ins under `/etc/systemd/system` (`--unit-folder`): `hsm-linux-probe-logs.service.d/
policy.conf` (`BindPaths=-/run/hsm-linux-probe-view/delete/<root>:<root>` per outermost deletion
root) and `hsm-vector.service.d/policy.conf` (Vector's view of the host, below). After editing the
policy: run it again, `systemctl daemon-reload`, `systemctl try-restart hsm-linux-probe-logs
hsm-vector`; until then every pass reports a drop-in that differs from what the policy makes
("… does not match …"), and a unit systemd has not reloaded (`NeedDaemonReload`) or that started
before its drop-in or the policy last changed (`ActiveEnterTimestamp`, whole seconds; "… runs with
what … said before it changed: run `systemctl try-restart …`"): a drop-in on disk is not what a
running unit has. `--allow-folder <folder>` (#2118 part 7, 0.18.7; root only) is that whole edit for one
read folder in one action: the Rust core's `policy::allow_read_root` (shared with the Windows agent's
`--allow-logs-folder`) appends it to `readRoots` unless a root covers it, keeping every other key; a
folder that does not exist or that `view::open_root` would leave out of Vector's view (a link on the
way, a parent another user may write) is refused first; then the file is replaced atomically (keeping
the mode and owner of the file it replaces; a new one is root's, 0644), the drop-ins written, and `systemctl daemon-reload` and `systemctl try-restart
hsm-linux-probe-logs hsm-vector` run. Vector needs no file permission for it (`CAP_DAC_READ_SEARCH`);
a covered folder changes nothing unless the drop-ins are out of date; the agent's own folder (below) is covered always. `packaging/smoke-deb.sh` runs it
on the installed package (a recording `systemctl`). **Owner decision (2026-12-05):** sink hosts come from this file only; the server does
not sign configurations. A signature would protect only against a forged server, which TLS
already rules out, and a compromised server holding the key could sign anything; the local file
limits even a compromised server. `Policy::check_sink(host)` is the single check every sink passes.

Modules:
- `apply` — ADR-0026 points 15–16 and 18: render each file from its spec (refused before validate
  when the schema or the policy says no), stage it, `vector validate --no-environment
  --resolve-secrets --config-json` on `00-base.json` + staging with a cleared environment, as
  `hsm-vector-validate` with Vector's gid (supplementary groups dropped; never Vector's uid, see the
  third review below), in its own process group, killed after 60 s;
  rename into place; keep the last good file. *Vector's folder sees the set whole* (#2113): Vector watches `config/` (`--watch-config`) and
  reloads about 200 ms after any change there, a temp file too. Every new or changed file, the base
  file with them, is written (temp file, fsync, rename) in `incoming/`, beside `config/`; then all of
  them are moved into `config/` back to back, the gone ones removed, and `config/` synced once. Before,
  each file was written in `config/` itself: on a slow disk a temp file or the first file of a change
  waiting for the next one's fsync made Vector reload a set that was not the one applied, and that
  reload confirmed the apply (a reload that would block, behind a sink in retry, was reported as done).
  A rollback writes the last good files back the same way. A refusal is reported with its version and only
  Vector's error lines (`x …`, `error[E…]`), every quoted text in them replaced by `…` unless it is
  a plain lower-case name, at most six lines and 600 characters, secret values redacted: Vector
  echoes refused VRL and the content of files it was made to read. A file in effect that the
  policy no longer allows (`schema::check_rendered`) stops Vector and is removed; since 0.18.18 the
  inputs of the files left that named something of it go too (`prune`), before any change is tried, so
  Vector starts again with whatever is still allowed, for every product, and a set an earlier helper
  left broken on disk is mended.
  *One refused source does not stop the others* (`prune`): the server sends one file per source and
  one shared `pipeline.json` whose first transform reads every source's stamp. Before validate, every
  input that names nothing in the set aimed at (a source refused by the schema or policy, one the
  server no longer sends, a typo) is taken out of the component reading it; a transform or sink left
  with no input goes too, and so on to a fixpoint. The outputs counted are a component's id,
  `<route>.<output>`, `<route>._unmatched` unless `rerouteUnmatched: false`, and `<remap>.dropped`
  with `rerouteDropped: true`. Then all the changes are tried at once on top of the set in effect
  (0.18.18: products removed together while another drops a source each need the others gone), and
  one by one only when that is refused; if
  Vector refuses a file, the refused files that no other refused file reads from are taken as the
  cause, leave the set aimed at (their last good version, if any, stays in it), and the rest is pruned
  and tried again (rounds, at most one per file). The report carries `pruned` (file → "'<id>' no
  longer reads '<input>' (not in effect)" / "'<id>' dropped: none of its inputs is in effect"); the
  file is applied without them, the pass is not complete, and the problem sensor lists the notes. A
  file left with no component at all is refused ("nothing of it is left to run: …") and removed from
  effect like a file no longer sent; per source, a refused source file shows as not applied with
  its reason. Config, incoming and
  staging folders `root:hsm-vector` 0750, files 0640 (a moved file keeps its owner, group and mode;
  `incoming/` is in the helper's `ReadWritePaths=/var/lib/hsm-vector` and not in Vector's view); `secrets` writes
  `/var/lib/hsm-vector/shared/secrets.json` `root:hsm-vector` 0640 atomically (`shared/`,
  `root:hsm-vector` 0750, is made before the helper listens); the data folder is created
  for `hsm-vector` 0700 and never changed afterwards (Vector's unit has `StateDirectory=
  hsm-vector/data`). `00-base.json` = data dir, `file` secret backend `store`, API off,
  `internal_metrics` (every 2 s) → a `filter` keeping the six series the helper reads → a `socket`
  sink in unix mode (JSON lines, healthcheck off, memory buffer of 1000 dropping the newest) to the
  helper's `/var/lib/hsm-vector/shared/metrics.sock`. The helper listens there (`metrics::SocketMetrics`):
  it replaces only a socket at that path, makes it `root:hsm-vector` 0660 in a folder only root
  writes, reads only connections whose `SO_PEERCRED` uid is `hsm-vector`'s (at most 4, lines up to
  64 KiB), keeps the latest value per series from the newest connection, and counts a reading as
  current while a line came within 10 s; before a start or restart it forgets what it had. No TCP
  port: the re-review showed anyone binding the old `127.0.0.1:59598` first made every change
  unconfirmed and rolled back. Checkpoint
  files in Vector's (now Vector-owned) data folder are read `O_NOFOLLOW|O_NONBLOCK`, regular files
  of at most 64 MiB. Vector is started (first files), stopped (none) or its reload confirmed from
  `vector_reloaded_total` vs `vector_component_errors_total{error_code=config_load|reload}`; changed
  logins alone → SIGHUP (`systemctl kill --kill-whom=main --signal=SIGHUP`). Unconfirmed in 30 s → restart (a sink in retry never
  finishes reloading, direct.md Q1); refused or not back after a restart → the last good set is put
  back, and each file rolled back reports the version kept (the one in effect before; before 0.18.10
  the report said an empty one, while `applied.json` kept the right one). Vector's own folder watch
  reloads too, on any change in `config` or `local`, and a count reaches the helper up to one sample
  (2 s) later, so a refusal counted during the wait may be of what was on disk before the change (an
  administrator's broken `local` file, fixed since). Since 0.18.10 a refusal that is only of a
  configuration that did not load (`error_code=config_load`) while the files on disk now validate
  with `local` is not taken for the change's: the wait goes on for its reload. A refusal of another
  kind (a component that did not build, which `validate` does not see) or of a set that does not
  load still rolls back. A pass that changes nothing touches nothing Vector watches: the helper sets
  the group and mode of its folders only when they differ (before 0.18.10 every pass did, and the
  `chmod` of `config` made Vector reload; with a broken `local` file that reload was refused, and the
  next apply took the refusal for its own, CI run 48289393927).
  `applied.json` records what is in effect, with the spec of each file (0.18.18); an incomplete apply
  is retried every 5 min. Since 0.18.18:
  - *Logins that go* stay until the last file in effect that names them is gone: a file refused in the
    pass that changes its product's logins keeps its last good version and the logins of that version,
    and every other product's change is applied. A file that names a login not sent is refused alone
    (`it names the login '<key>', not sent`); before, the logins of the whole host were refused.
  - *A handover that is missing or unreadable when the helper starts* (the own product's missing, or
    the others' unreadable) changes nothing of those products: each file in effect stays as it is,
    also when `applied.json` is of an agent before 0.18.18 and holds no specs. Until the handover is
    back their sources leave no container to another product's, are not listed as `Sources/<id>`, and
    their files are not deleted, so a container may be read twice meanwhile (said as `read twice`). The
    version of such another product is not known (`applied ?`). A narrowed policy still takes what it no longer allows. A missing file
    of the *others'* means there are none, so theirs go, as before.
  - *What counts as a product's last good configuration* (the one it goes back to when Vector refuses
    the next, or is tried for another product) is the one Vector ran with last: when a file of that was
    refused, its files in effect as they are (`its files in effect stay`). One the `local` folder held
    never counts.
  - *A Vector that does not come up at a start* goes back to the files in effect before, as it
    does after a restart; with none before, it stops and the files that never ran go, so the other
    products start without them (a process still up after the wait may only be slow: it and its files
    stay). Not covered: an own configuration that validates but that
    Vector exits with, when nothing ran before it: the other products wait for it to be fixed.
  - A product left out for a moment, while the helper looks for the one Vector does not run with,
    keeps its read positions.

  **Read positions of a source that is gone** (#2102, since 0.18.3; `apply::remove_stale_checkpoints`):
  after an apply that Vector runs (started, reloaded, restarted, stopped or unchanged; never after
  a rollback or a failure), every folder `data/src-<id>` whose source is neither in effect, nor in the
  configuration sent (a source sent but refused by the policy or by Vector keeps its folder), nor in
  its `knownSources` (the product's sources this host does not run now: switched off, switched off
  from the type, skipped by the server for a reason that may pass; they keep their folders) is
  removed: a position kept for a gone source counted as one more source reading the file
  (`ReadInSeveralSources`), so a file read by a source whose id changed was never deleted (the field
  host's `src-15c4…`, `src-a0e4…`). Only real folders named `src-` (no link), never `buffer` or
  anything else of the data folder, and never one holding a journald cursor (`checkpoint.txt`): a
  journal source added back without it reads the whole journal again, and a cursor blocks no
  deletion. Each removal is a journal line (`removed the read positions src-<id>: its source is no
  longer configured`; the Windows agent gets the same lines in the status' `notes` and logs them); a folder that cannot be removed is a problem in `status.json` (and the
  journal) with the reason, never a failed apply. Every later pass sweeps again with the
  configuration in effect (`Applier::sweep_checkpoints`, a listing of the data folder): a `file`
  source Vector drops writes its checkpoints once more on shutdown, on a blocking task that can
  finish after the reload is confirmed, so such a folder goes at the next pass; a pass that removes
  nothing logs nothing, and a folder that could not go is tried again there. The apply
  runs at every helper start, so an upgrade cleans up what earlier ids left. A configuration without
  `knownSources` (a server older than this agent, or the probe's own `none`) removes nothing: such a
  server cannot say which sources are switched off rather than gone. A source switched off and on
  again reads on where it stopped; only a source deleted from the configuration and added back later
  reads its folder or archive from the start. `knownSources` is checked with the envelope (at most
  1 024 component ids, `host_config::check`); the server sends it only to an agent of 0.18.3 or later
  (the envelope refuses unknown fields).
- `deletion` (+ `topology`, `files`, `writers`, `rule`) — ADR-0026 points 11–13, all six conditions of
  point 12, under the **delivery-bound retention** (point 12, amendment 2026-12-07; since 0.18.0),
  fail closed. A delivered file (`rule::delivered`): the read position of the fingerprint in exactly
  one source equals the size; the fingerprint is unique on the host (never delivered otherwise);
  mtime older than the quiet period (the policy's `minRetentionSecs`, default 3600 s; before 0.18.0
  the source's retention); an undelivered one (`rule::expire`, with the policy's `deleteUndelivered`,
  default true) once its mtime is older than its retention (the source's, never less than
  `minRetentionSecs`), reported as an `ExpiredFile` (source, path, size, age, retention, why) that
  the helper writes to its journal and to `status.json` (`undeliveredDeleted`,
  `undeliveredDeletedTotal`, `lastUndeliveredDeleted`); every other condition below holds for both:
  no writer by `/proc/*/fd` matched on (dev, inode) with `fdinfo` flags `O_WRONLY|O_RDWR`;
  the sink is the acknowledged files sink (http, acks on, memory buffer blocking, `retry_strategy:
  all`; source `read_from: beginning`, no `ignore_checkpoints`/`remove_after_secs`/`encoding`, `\n`
  delimiter, a `data_dir`); no line of `max_line_bytes` or more (the policy's limit must equal the
  source's; a file with one is undelivered); the file is under a policy deletion root. The writer scan reads `fdinfo` flags first and `stat`s only
  writable descriptors, on a thread given up after 60 s (a stuck scan is a doubt, and no new scan
  starts while it hangs). The parent folder is opened with `openat2(O_PATH|O_DIRECTORY,
  RESOLVE_BENEATH|RESOLVE_NO_SYMLINKS|RESOLVE_NO_MAGICLINKS)` beneath its deletion root (where
  `openat2` is `ENOSYS`, the same open as a walk of `openat(O_PATH|O_DIRECTORY|O_NOFOLLOW)` one name
  at a time with `.`/`..` refused: the helper's unit has `RestrictSUIDSGID=yes`, whose seccomp
  filter cannot read `struct open_how` and so fails every `openat2` with `ENOSYS` — found in the
  field test on Debian 13 / systemd 257, missed by CI, which never runs the helper in its unit), its
  `/proc/self/fd` path must equal the folder, and every later step is `fstatat`/`renameat2`/
  `unlinkat` on that descriptor (`folder`), so a folder swapped for a link meanwhile sends nothing
  elsewhere. The hidden name is written to the journal `/var/lib/hsm-vector/deleting.json`
  (`{folder, hidden, original, dev, ino, source}`; `source` is absent in journals written before it
  was kept) before the rename and cleared after the unlink or the rename back. *Putting back*
  (PR #2055 review, 2026-12-05): the deleter loads the journal when it is made, so a delete never
  writes over entries of an earlier run, and every pass with a good policy (with or without
  sources) first puts back what the journal names, before it deletes anything; a pass that put a
  file back deletes nothing (its survey did not see that file). A file goes back under its own name
  when that is free (`renameat2(RENAME_NOREPLACE)`, folder opened beneath its deletion root as
  above, dev/inode must still match); when a new file has taken the name (a writer that held the
  file appended to it after the rename and then created the name anew), under the first free
  `<stem>.restored-<n><ext>` or `<name>.restored-<n>` (n ≤ 99) that exactly the sources reading the
  original name read (include as a glob walk matches it, no exclude), so Vector ships the bytes it
  had not read and the usual rule applies to it later; a word of its own, so a rotation that numbers
  its files never renames over it. An entry leaves the journal only when its file is back, gone, or
  its hidden name is another file now (left alone); otherwise (name taken and no readable name, the
  folder not openable — a root's view not bound, a link — or outside the policy's deletion roots)
  it stays journaled, the status carries a problem naming it, and its source (or the sources reading
  its name) shows `error` with the reason, every pass until it goes back. The helper logs what it
  put back. A journal that does not parse or cannot be read is never written over: nothing is
  hidden or deleted (each surveyed file kept with the reason) until it can be read. *Durability*:
  the journal is written and its folder synced before the hiding rename (and synced again when the
  file is removed); after a rename back (to either name) or the unlink, the log folder is synced
  (`fsync` of `.` opened from the folder's checked descriptor) before the entry leaves the journal,
  so a power loss cannot leave a hidden file the journal forgot; a sync that fails keeps the entry,
  and a later pass that finds the hidden name gone drops it once the folder syncs. Then
  `renameat2(RENAME_NOREPLACE)` to `.<name>.hsm-deleting[-n]`, n = 1..7 when taken: a free name
  no source pattern matches (as a glob walk or as a whole path) first; when there is none — a
  pattern whose last part is a bare `*`, such as the conventional root's `/var/log/hsm/*/*/*`,
  matches all of them — the first free one all the same (ADR-0026 point 12, owner decision
  2026-12-07: Vector knows a file by its fingerprint, not its name, so it does not read the renamed
  file again; `tests/vector_host.rs` `a_delivered_file_renamed_to_its_hidden_name_is_not_read_again`
  pins it on the bundled Vector). Vector keeps read positions per source, so a name is used only
  when every source that would read it (an include matched as Vector walks a glob, one component
  per `*`, and no exclude: `Guard::reads`, as `reading_sources`) also reads the original path;
  the looser match (`*` across `/`) only orders the preference for a pattern-free name. When
  another source would read every free one, the file is kept as
  `HiddenNameReadByOtherSource { source }` and its source shows `deletion off` naming that source
  and the remedy (`rule::hidden_name_remedy`; `--explain` prints the same): add to that source's
  exclude a mask ending in `*.hsm-deleting*` that points at the file's folder (named in the
  message), written relative to the source's own folder as every HSM mask is — the helper does not
  know that folder, so under the conventional root it gives the mask relative to `/var/log/hsm` as
  an example; the exclude only drops the hidden names. Or narrow its include, which also drops
  whatever the narrowed include no longer matches. HSM refuses an absolute mask and a part that
  starts with `.` and has a wildcard, such as `.*.hsm-deleting*` (`ProductLogsValidator.CheckMasks`,
  `schema::check_pattern`); the mask's leading `*` matches the dot in Vector and in
  `Guard::excludes`. Only when all eight names are taken is
  the file kept, as `Kept::Error`. Then re-scan writers, compare dev/inode/size/mtime and ctime (the survey's ctime before the rename,
  the rename's own ctime after it; ctime catches a same-length rewrite with mtime restored and is
  never an age), unlink or rename back. Outside `/var/log/hsm` only with `deleteOutsideRoot` and a
  policy root. Symlinks, hard
  links, gzip, unknown settings and any survey doubt keep the files. Every 5 min. The survey
  (`files`) follows no link, as Vector's view does not (third review): a matched name counts only
  when its folder opens beneath a policy read root with `RESOLVE_BENEATH|RESOLVE_NO_SYMLINKS`
  (`Folder::try_open_beneath`, so no folder in the middle of the path can be swapped for a link)
  and the name itself is a regular file there (`fstatat` without following); a link anywhere is
  passed over, not a doubt. It opens the file on that folder `O_NOFOLLOW|O_NONBLOCK` (a FIFO
  swapped in is never waited on), requires a regular file with the device and inode it looked at
  (otherwise a doubt), and reads the fingerprint and the end of the unread complete lines from that
  one descriptor.
- `explain` — `hsm-linux-probe-logs --explain` (#2034, field test 2026-12-07; since 0.18.1), read-only diagnosis
  of why a file stays: most `Kept` reasons reach neither `status.json` nor the journal. It takes
  the service's `--policy`/`--host-configuration`/`--state-dir`/`--vector` and defaults, reads the
  policy, the host configuration (its `policies_of`, as a helper that applied it), the
  configuration in effect (`apply::topology_in` of `<state>/config`) and the survey, and calls
  `Deleter::explain`, which shares the pass's own steps — `Deleter::decide` (survey doubts, the
  rule, the long-line check, the writer scan) and `Deleter::prepare` (deletion root, folder opened
  beneath it, the file still the surveyed one) plus the hidden name a pass would pick
  (`chosen_hidden_name`, the order `hide` tries; a line notes when that name matches a pattern) — and stops before
  the journal and the rename; a pass is `decide`, then per file `prepare` + journal + rename, so the
  two cannot drift. The journal is loaded, never put back or written: `recover`'s own `put_back`
  runs with a rename that only looks (`dry_rename`, `AlreadyExists` when the target exists) and no
  folder sync, and when it would move any entry, the next pass deletes nothing, as `run` does —
  each file line reads `KEEP in the next pass …; the pass after it: <verdict>` and the summary counts
  0 deleted (Codex review). Only with `--policy`/`--host-configuration`/`--state-dir`/`--vector`:
  combined with `--write-unit-drop-ins`, `--prepare-view` or `--clear-view`, which are dispatched
  first and change the host, it is refused with exit 2. Prints the policy values, the
  configuration version, each source (patterns, checkpoint folder, server retention and line limit
  against the configuration's, deletion blockers), server retentions no source has, the journal
  entries, survey and deletion doubts, the sources whose checkpoints were read, one line per file
  (source, path, size, seconds unchanged, links, checksum, every read position, then `DELETE`,
  `DELETE UNDELIVERED: …why` or `KEEP <Kept as Debug>: hint` with when it would go) and a summary;
  exit 0, stdout. Root like the service; outside the unit it sees the host's mount view (README:
  `nsenter -m` into the unit's). Tests: `tests/explain.rs` (the host tree unchanged by inode, size,
  mode, mtime, ctime and bytes; a pass afterwards deletes exactly what it said; the binary as root),
  unit tests of the lines in `explain.rs`.
- `status` — `/run/hsm-linux-probe-logs/status.json` (`root:hsm-probe` 0640: the unit's `Group=hsm-probe` and `UMask=0027`) every 30 s: Vector running (active + metrics
  answer), errors (component errors + `vector_http_client_errors_total` + responses ≥ 400; retries
  are not component errors), discarded events (every `component_discarded_events_total` but that
  of the base file's metric filter `hsm_metric_series`, `metrics::METRIC_FILTER_ID`, which drops
  every internal metric the helper does not read — about 10 000 a minute on a field host, no line
  lost; a class route's unmatched lines, dropped on purpose too, still count, and so do the lines of
  a container skipped on purpose because only the start of its name matches), lag (bytes of complete unread lines, age of the oldest
  since it was first seen behind; `lag.incomplete`, the first survey doubt and how many more, when
  the survey could not see every file — the two numbers then count only what it saw), configuration
  version/complete/problem, per-source state, the undelivered files deleted. Problems: a survey
  doubt reads `survey incomplete: …` (the lag counts only what it saw, nothing is deleted); a doubt
  of the deletion pass's own (the writer scan, a folder it could not reopen) reads `deletion
  skipped: …`.
- **Container logs are read as files** (#2208, since 0.19.0; `containers`, `docker_files`, `unpack`,
  `view`). Vector has no Docker socket and no docker group, which are as good as root. The server
  still sends `docker_logs` with container names, never a path; root's helper finds the containers
  and renders the source as Vector's `file` source over Docker's own json-file logs, so a container's
  log has a read position on disk like any file: lines written while Vector was stopped, across
  rotations, and the last lines of a container that was made again are read, each once (a Vector
  killed with SIGKILL sends up to the last second again, as for files).
  - *Finding them* (`Containers`). Root reads `/var/lib/docker/containers/<id>/config.v2.json` (name,
    image, labels, time of creation) and `hostconfig.json` (logging driver, `max-size`, `max-file`,
    `compress`); nothing else of them is kept or logged, they hold the container's environment. A
    module source takes its names exactly or by prefix, any other source by prefix;
    `excludeContainers`, `includeImages` and `includeLabels` as `docker_logs` took them (names only, no
    longer ids; of several labels all must match, as with `docker_logs`). The folder is looked at every 500 ms (a `stat` per container); when what a source
    reads changed, a pass runs at once and the new configuration is applied as any other.
    **Limit: a container created and removed within about 2 seconds is not read** (the look,
    `vector validate` and the second Vector waits after a change take that long; up to 4 seconds when
    another change is being applied at that moment). A service that crashes at start and is restarted by its restart
    policy keeps its container and its file, so every line of it is read however short it lives.
    A container Docker deleted stays in the configuration for 5 seconds and then as long as Vector
    has a file of it open (`/proc/<pid>/fd`; an hour at most, while the log store does not answer):
    its last lines can be read through that open file only. While a new version of a source is
    refused, the version in effect goes on with the containers of now.
  - *What is rendered* (`docker_files::render`). The source `x` becomes one `file` source for each
    container, `x__files_<short id>` (explicit paths, oldest first: `<id>-json.log.<n>` for each file
    the rotation keeps, 999 at most, `<id>-json.log`, and the unpacked copies; `x__files` with a path
    that does not exist while there is none), and the transforms `x__parse` (Docker's JSON to message, stream and time;
    lines before *since* dropped; NUL bytes a host crash leaves before a line taken off; a line that is
    not Docker's kept as it is), `x__parts` (a line over 16 KB, which Docker cuts, is one again),
    `x__line`, with a start pattern `x__lines` and `x__records`, and last `x` itself with the fields
    `docker_logs` gave (`container_name`, `container_id`, `image`, `label.*`, `container_created_at`,
    `stream`, `timestamp`). Whatever reads `x` is unchanged. A source for each container because a
    changed source is closed and opened again: with one source for all, the last lines of a container
    that `docker compose up` removes were lost when another container's change was applied at that
    moment. The read positions are in `data/x__files_<short id>/` and go when the container is
    deleted; the status and the read errors name the source `x`.
  - *Since when.* A source reads a name from the time the name came into it, not what Docker kept from
    before. The time is kept per source and name in `/var/lib/hsm-vector/container-sources.json`
    (format `hsm-container-sources` v1), so a container made while the helper did not run is read
    whole, and one made again goes on. A name taken out of the source is forgotten. On the first run
    after an agent before 0.19.0, for the names that one read, it is two seconds before
    its Vector was stopped (postinst leaves that time in `/var/lib/hsm-vector/upgraded`; else systemd's),
    as systemd 257 killed it with up to a batch unsent: the upgrade leaves no gap, and stores up to
    those two seconds twice. A file that cannot be read is a line in the journal
    and everything is read from now on.
  - *Compressed rotation* (`compress: "true"`). Vector would read a rotated file again from its `.gz`,
    and not read one that was compressed before it was finished; so it never gets a `.gz`, and the
    helper unpacks each one it still needs into `/var/lib/hsm-vector/shared/unpacked/<id>/`. It looks
    when Docker's folder of the container changes (each tick) and at every pass. Under root, over files
    a container can influence: no link is followed, the unpacked size is counted before a byte is
    written (the gzip trailer is not believed), at most 1 GiB per file and 2 GiB in all, and 1 GiB of the
    disk stays free. A copy goes once every source has read it (the furthest position per source is
    kept in `unpacked/unpacked.json`, since Vector forgets one a minute after a file is deleted). What
    is too large, damaged (after three passes) or waits for room makes the source `error` with the
    file and the reason; what Docker deleted before it was unpacked, or is no longer wanted, is a
    line in the journal with the bytes not read. **Limit:** when the helper does not run for more than
    a minute while Docker compresses a file Vector has read, that file is sent again.
  - *What is not read is said.* The source is `error`, in `notRead` and `problems`, with: `container
    <name> (<id12>) is not read: its logging driver is '<driver>', and only json-file keeps the log
    where the agent reads it`; `its containers are not read: Docker keeps its containers in <data-root>
    …` (from `/etc/docker/daemon.json`: `data-root`, `graph`, `userns-remap`); `… /var/lib/docker/containers
    does not exist …`, or is a link or another user could replace it; `… Vector does not see …`; `this
    version of Docker keeps the container's folder for root alone` (before 20.10). A name with no
    container says nothing, as before. The data root is not taken from a `--data-root` argument of the
    daemon: the folder then does not exist, and that is said.
  - *Docker installed, or its folder made again, after Vector started*: Vector's view is made when it
    starts, so the helper restarts it once for that folder. It compares Docker's folder with the one
    in the running Vector's root (`/proc/<pid>/root`); the mounts of the view do not reach its own
    mount namespace.
- **What Vector does not read** (#2101, since 0.18.4; `metrics::ReadErrors`,
  `report::{ReadErrorTracker, not_read_sources, mark_not_read}`, `containers`). Field test
  2026-12-07: one container's damaged json-file log (NUL bytes) made Docker answer every
  `GET /containers/{id}/logs` with one error frame (`Error grabbing logs: invalid character '\x00'
  …`, stream type 3, no timestamp) and close; Vector 0.63's `docker_logs` shipped the line, failed
  to parse its timestamp and asked again at once from the same `since`, about 66 times a second
  for 8.5 hours: 1 979 525 copies in the store, about 2 million lines of Docker's own journal,
  `errorsTotal` 1 976 802 — and every source `ok`, `problems []`. Since 0.19.0 Vector asks Docker
  nothing, so that loop cannot happen and the *hold* of 0.18.4 (an exclude of the container for a
  time, `unread-containers.json`) is gone; what is left is the general rule:
  - *Signal.* Each pass the helper takes, per source, the growth of every
    `vector_component_errors_total{component_kind="source"}` series since the last pass, keyed by
    `component_id`, `error_code` (else `error_type`) and `container_id` when there is one; the
    first sight of a series is its baseline, a lower value (Vector restarted) counts from 0, and
    `reading_line_from_file` is left out (it is the `line too long` state). The errors are one
    reading of their own (`MetricsSource::read_errors`, checked for freshness under the same lock
    as the series): without a current reading (no metrics connection, or one that just closed)
    nothing is measured and the baselines stay (Codex review). A series missing from a reading
    and back later is a new baseline, never growth: Vector may have restarted in between, with a
    counter above the old one (Codex re-review). At most 4 096 series have a baseline. The metric filter
    already passed `component_errors_total`; nothing new is read.
  - *State* (`report::NotReadJudge`). A source is one Vector does not read when a series of its
    read errors (source, kind, container) grew by 10 or more in one pass, or grew in two passes in
    a row (PR #2113 review). A single routine error, such as a file that fails once, raises nothing and
    counts only in `Errors`. Such a source gets `error` (after its own reason when it was `error`
    already), its detail `Vector reported <n> read errors for it recently (<kind> [(container
    <12-char id>)] x<n>, …); its own log names the file or the reason` (n: this pass, plus the
    previous one when it grew in both); `status.json` gets `notRead` (`{source, container?,
    detail}`) and `problems` one `not read: <source>: <detail>` per entry. It stays so for 60 s
    (`sensors::PERIOD`) after it was last found so: the passes run every 30 s and the probe reads
    the status every 60 s, so the probe sees every finding.
  - *One container, two products (#2118; 0.18.17, simplified in 0.18.18).* The server composes each
    product alone, so on a host whose agent ships several products (part 6c) a container two
    `docker_logs` sources name would be read twice. `claims::decide` writes into each such source
    what it leaves out for another one (`leftOut`), inside the one apply and before anything is in
    place:
    1. *Only clean products share.* A product is clean when every file sent for it will be in effect
       in the version sent, its pipeline included: nothing refused (by the checks, the policy or
       Vector), kept, or not removed. Any other product takes no container from anybody and leaves
       none to anybody, its own `leaveOut` included: its sources read what they were sent to read,
       possibly twice. The applier decides as if every product were clean, stages and validates,
       and when a product proves not to be, decides again without it and stages again. Nothing is
       written before that ends, so Vector never runs with a container left out whose reader is not
       in effect.
    2. *Between products* the strongest source that names a container reads it: a module source
       (`module`, server 3.46.22) before any other, of two the one that listed it first (the
       earlier `enteredAt`, then the lower product id); then the other sources, the agent's own
       product's first, then by tag. A containers convention (`src-containers`,
       `<tag>-src-containers`) takes nothing, and neither does a source that does not read all of
       its containers: one with `includeImages`, `includeLabels`, any `excludeContainers` entry, or a drop (`abort`) in the remap of a source that is no
       module's.
    3. *Within a product* a source leaves out the names of its `leaveOut` that the module source
       listed there lists; a name it does not list is ignored.
    4. A source that would leave out more than 256 exact names leaves out none of them, nor
       anything else.

    A module source names a container exactly or by a prefix, any other source by prefixes. Since
    0.19.0 the source itself drops what it leaves out, names and prefixes alike, in its last
    transform (`if hsm_c == "shop-api" || starts_with(hsm_c, "shop-job-") { abort }`), whatever reads
    it; its read positions go on meanwhile, so a source that takes a container back goes on from
    there: nothing is lost or read twice. (0.18.18 to 0.18.20 used `exclude_containers` and a guard in
    the one remap that read the source.) Not covered: folders, journal units, two
    agents on one host.

    *A file that stays* because its new version is refused is rendered again from its spec without
    what it left out (`applied.json` keeps the spec of every file in effect, `specs`), so it never
    leaves a container out for a reader that is gone, also after a restart of the helper.

    *What is said* is worked out after the apply, from the files in effect (`claims::said`): two
    sources that can read one container, neither leaving it out, both say `read twice` with the
    name and the other source's product; a source that leaves a container to another product
    (a convention excepted) is `notRead`, so its state is `error`: `read by product <name>, which
    listed it first: …` (two module sources), `…, whose module lists it: …`, or `read by product
    <name>: …`. Over-reporting is possible when images or labels keep two sources apart.
  - *A source is `ok` only* when its file is in effect in the version sent, so are its product's
    other files that carry no source (the pipeline), and Vector runs with them (0.18.18). A source
    without an outcome, or of a product left out, is `not applied`. The worst state wins; the
    detail names first what is read twice, then what another product reads, in the words above
    alone; the rest (what else is not read, the reason of the state) follows on a new line, which
    the server never shows to another product.
  - *Per-source sensors (0.18.18).* The probe posts `Product logs/Sources/<id>` for the own
    product's sources, then for every source of the other products (the tagged ids), so the server
    shows each product what this host does with its sources. The Windows agent posts its own
    product's only, has no `read twice`, and its sensor table
    (`tests/contracts/product-logs/sensors.json`) names neither. At most `sensors::MAX_SOURCES` =
    100 sources have a sensor, the own product's first (`sensors::within_budget`); a source that is
    gone gives its place up, though its container is still held. The sources left out are named in
    the probe's log (WARN, on a change) and in the comment of `Configuration`, after the `local`
    folder's line: `N of this host's log sources have no state sensor (at most 100, the agent's own
    product first): <five ids> and M more.`
  - *Upgrade to 0.18.18.* Server first, then the agent: no step on the host, no file to migrate.
    Server 3.46.22 sends an agent up to 0.18.17 the configuration without module containers, byte
    for byte the one before, and the modules say `needs agent`. Agent 0.18.18 with a server 3.46.19
    or 3.46.20 gets module container sources without `module`: they take nothing, and containers
    they share with another source are read twice and said. A file an agent before 0.18.18 applied
    has no spec in `applied.json`: while its new version is refused it stays exactly as it is, with
    the names 0.18.17 left out of it. A package built by CI is `0.18.18~ci…` for `dpkg`, but the
    agent in it says `0.18.18` and is served as that version.
  - *The other products' containers need 0.18.19.* 0.18.18 stated no `X-Agent-Version` when it
    fetched another product's configuration, so it got module containers for its own product only.
  - *Rollback.* Agent back to 0.18.17: its helper refuses the container files handed over to 0.18.18
    (unknown fields) until the agent has fetched the configuration without module containers, in its
    next round; then the product's other container sources read them, if one names them. It ignores
    `specs` in `applied.json`. Server back to 3.46.20: the next fetch brings the form without
    `module`, as above.
  - *Covered:* every error Vector 0.63 counts against a source component, whatever its code — file
    (`reading_line_from_file` aside), journald, docker_logs (per container), and on the Windows
    agent `file` and `windows_event_log`; only the docker loop was reproduced end to end. *Not
    covered:* which file a file-source error was about (the
    metric has no file label: the detail sends to Vector's own log); Vector's log lines (the
    helper does not read Vector's journal); a source that stops without counting an error.
- Probe side: `probe_only/product_logs.rs`, on with the top-level `productLogs.enabled`; posts every
  60 s `<module>/Product logs/Vector running` (Bool, TTL 5 min), `Undelivered bytes` (Int, saturates
  at `i32::MAX`), `Oldest undelivered` (Int s, Instant alert > 3600 hourly, warning icon; both Error
  with `survey incomplete, counts only the files it could see: …` in the comment while
  `lag.incomplete` is set — field test 2026-12-07: a survey with only doubts posted a confident 0),
  `Errors` and `Discarded events` (per-minute deltas; none after a helper restart; `Discarded events`
  also counts the lines of containers skipped on purpose because only the start of their name
  matches), `Undelivered
  files deleted` (since 0.18.0: Int delta like `Errors`, Error with the last file in the comment
  when above 0, Instant alert > 0 hourly, error icon), `Not read` (since 0.18.4, #2101: Int, how
  many sources and held containers Vector does not read now, status Ok, the comment `<source>:
  <detail>; …` for at most 20 then `; and <n> more`; Instant alert value > 0 hourly, warning icon,
  `[$product]$path: Vector does not read $value log source(s) or container(s): $comment`),
  `Configuration` (String, Error
  when incomplete), `Sources/<id>` (String state, detail in the comment, at most 100, the own
  product's first; `undelivered deleted` until the next deletion pass). A status older
  than 90 s posts nothing but `Host`. A counter whose post failed (registration or add) keeps its increments: it
  stays measured from the status it was measured from then, so the next good post carries the failed
  interval too, while a counter that was posted moves on (rule 8; per counter, the same as the Windows
  agent's `PostBaselines`); a stale or unreadable status resets both.
- **`Host`** (String, since 0.18.16, #2118; no alert): the host's name, so the server's card of a
  product's hosts can name this one although the probe has no computer name in its path. The first of
  `host_config::this_host_names()`: the full `gethostname`, what Vector's `get_hostname()` stamps
  into `host` of each line and the helper compares a source's `host` with. Posted every 60 s with the
  others but before the status is read, so also while the helper is away, and a server that lost the
  value has it again within a minute; equal values aggregate into one. An empty or unreadable name
  posts nothing, logged once. The unit's `ProtectHostname=yes` gives the probe its own copy of the
  name, as it does Vector: after a rename of the host each shows the new one once restarted. It is the
  probe's own sensor, not in the table shared with the Windows agent, which has its computer name in
  every path. Two hosts on one product's key overwrite it, like every other sensor (one product per
  host).
- **Fetch and handover (part L3).** With `productLogs.enabled` the probe states `X-Agent-Version`
  (its own version) and `X-Agent-Platform: linux` on every request to the server (before Start,
  `hsm_collector_set_extra_request_header`), which is what makes the server send it directives at
  all, and records the server's `log-configuration:<version>` / `log-configuration:none`
  (`hsm_collector_set_server_directive_handler`; over HTTP the `X-Hsm-Directive` headers of a data
  answer, over a session the server's pushes). The directive handler only records the latest one
  (`probe_only/log_configuration.rs`, `Inbox`); a source of its own (1 s tick) acts on it once it has
  held for 2 s (a burst costs one fetch), fetches `GET
  /api/agent/log-configuration?platform=linux` through the collector (`hsm_collector_server_get`,
  collector 0.20.0: the collector's own address, TLS settings, request timeout, `Key` and extra
  headers; libcurl only, no HTTP or JSON code of the probe's), at most **4 MiB** (a quarter of the helper's 16, for
  the memory budget below), checks it with the
  helper's own parser, and writes it atomically to
  `$STATE_DIRECTORY/product-logs/host-configuration.json` (folder 0700, created when missing and
  refused when it is a link or another user's; file `O_EXCL|O_NOFOLLOW` temp, 0600, fsync, rename,
  folder fsync). `none` is handed over as `{"version":"none","files":[],"secrets":{}}`, so the
  helper stops Vector rather than keeping the last configuration. The same version again, a version
  already in the file at start, or a 304 while the file holds the wanted version (checked as the
  helper reads it) fetches or writes nothing; any other 304 (the server sends none: a proxy) counts
  as a failure ("unexpected 304"). Any other answer, no answer, a
  body over the limit or one that is not a configuration keeps the file in effect and is retried
  after 30 s, doubling to 10 min, at once for a new version; a stop request cancels a transfer within
  about a second. Every failure is a WARN once per reason and shows in `Configuration`.
  *Memory budget:* the probe runs under `MemoryMax=64M` and resides in 5–20 MiB; a fetch holds the
  collector's buffer (grown geometrically, up to 2x the body), the copy handed to Rust (made while
  that buffer lives), then the text and its parsed form: about 5x the body, 20 MiB at 4 MiB, 80 MiB
  at 16 (an OOM-kill and a crash loop on the same directive, every probe sensor down). The server
  composes far less: one `pipeline.json` whose rule transforms are capped at 256 KiB per host
  (`ProductLogsValidator.MaxHostRulesBytes`; 28 KB in the golden contract) plus about 0.5 KB per
  source, at most 100. A larger one is "not fetched: … larger than 4194304 bytes" in
  `Configuration`, and the one in effect stays. The server's own guard
  (`HostConfigurationSchema.MaxConfigurationBytes`) is still 16 MiB.
- **`Configuration`** always starts with a version (the server's `ParseReport` reads it): `<v>
  applied` from the helper; otherwise Error with, first that applies, (1) `<wanted> not fully
  applied: not fetched: <reason>; tried again in N s; <v> is in effect` (or `nothing is in
  effect`), also for a directive that names no version; (2) `<handed over> not fully applied:
  hsm-linux-probe-logs.service did not take it: <the helper's handover reason>`; (3) `<handed over>
  not fully applied: hsm-linux-probe-logs.service has not taken it (see its journal)` when a helper
  pass that began after the write reports another version; (4) the helper's own `not fully
  applied: <problem>`.
- `hsm-vector.service` now runs `--threads 2` (and from 0.19.0 with `MALLOC_CONF=narenas:2`: about 1.2 MB a container instead of 14 on 24 CPUs, ADR-0026) as the system user `hsm-vector` (postinst creates it)
  with `AmbientCapabilities=CapabilityBoundingSet=CAP_DAC_READ_SEARCH` (inherited by the `journalctl`
  it runs), `StateDirectory=hsm-vector/data`: it cannot ask systemd over D-Bus to manage units
  (non-root, no polkit grant) or write its configuration. **It never has the Docker socket or the
  docker group** (#2208, since 0.19.0; the group is root-equivalent): postinst removes
  `hsm-vector.service.d/docker.conf`, which earlier packages wrote, on every configure, and
  `docker-access.sh` takes no second argument any more. *What Vector sees* (re-review, 2026-12-05: with
  `CAP_DAC_READ_SEARCH`, a link `ln -s /root/x /var/log/hsm/app/evil.log` by a local user owning a
  log folder, or a linked folder matched by a wildcard, shipped root-only files): the unit starts
  from `TemporaryFileSystem=/:ro` and binds read-only `/usr`, `/lib`, `/lib64`, `/bin`, `/sbin`,
  `/etc/ssl/certs`, `resolv.conf`, `nsswitch.conf`, `hosts`, `localtime`, `ld.so.cache`, `passwd`,
  `group`, `/var/lib/hsm-vector/config`, `/var/lib/hsm-vector/local` (from 0.18.8) and `/var/lib/hsm-vector/shared` (the logins and the
  metrics socket; not `staging/`, `applied.json` or `deleting.json`), and read-write only
  `/var/lib/hsm-vector/data`; `/proc` (`ProtectProc=invisible`, and its own PID namespace,
  `PrivatePIDs=yes`), `/dev` (`PrivateDevices`) and a private `/tmp` as before.
  `hsm-vector.service.d/policy.conf` adds `BindReadOnlyPaths=-/run/hsm-linux-probe-view/read/<root>:
  <root>` per outermost read root, `/var/log/journal`, `/run/log/journal` and `/etc/machine-id` only
  when `journaldUnits` is not empty, and Docker's containers folder,
  `BindReadOnlyPaths=-/run/hsm-linux-probe-view/read/var/lib/docker/containers:/var/lib/docker/containers`,
  only when `containers` is not empty. That folder also holds each container's configuration with its
  environment, root's and 0600, which `CAP_DAC_READ_SEARCH` would read; so the view binds it
  *idmapped* (`view.rs`): root's group on disk is Vector's group there and root has no id, and the
  kernel does not apply the capability to a file whose owner has no id in the mount. Vector opens the
  logs (0640, gid 0) and cannot open the configuration or list a folder (0710). It needs Linux 5.14
  (5.12 without `nosymfollow`) and a file system with idmapped mounts (ext4, xfs; btrfs from 5.15).
  Where that fails the folder is bound plainly, read-only, and the journal of `hsm-vector-view` says
  so: Vector could then read those files too. `/root`, `/etc/shadow`, `/etc/ssl/private`, `/etc/hsm-linux-probe`,
  `/var/lib/hsm-linux-probe`, `/home` are absent. `ProtectSystem=` and `ProtectHome=` are off: with
  `ProtectSystem=strict`, systemd 257 ignored `TemporaryFileSystem=/`. Without the policy drop-in
  Vector sees no log folder (fail closed).

  *Third review (2026-12-05), reproduced under systemd 257 against the 0.16.0 trial package.* (1)
  `vector validate` ran as `hsm-vector` in the helper's namespace (the whole host, read-only); Vector,
  the same uid with `CAP_DAC_READ_SEARCH`, passed `ptrace_may_access` and read any host file through
  `/proc/<validate pid>/root/...` behind a planted link. Now validate runs as `hsm-vector-validate`
  (postinst; group `hsm-vector`, which reads the logins), the helper refuses to start when that user
  is missing or has Vector's uid, and Vector's unit has `PrivatePIDs=yes`: no process outside the
  unit, not even one of its own uid, is in its `/proc`. (2) A link under a read root reached every
  other bind of Vector's view: the logins (the store password shipped as log lines), `staging/`,
  `applied.json`, `deleting.json`, the raw journal (past `journaldUnits`). Now each outermost root is
  bound from a *view* root makes before the unit starts (`hsm-vector-view.service`, a static oneshot
  unit `hsm-vector.service` requires and is ordered after, `PartOf=` it, running
  `hsm-linux-probe-logs --prepare-view read`, `view::prepare`; not an `ExecStartPre=+` of Vector's
  unit: under systemd 257 those run inside `TemporaryFileSystem=/:ro` too, where `/run` is
  read-only): `/run/hsm-linux-probe-view/{read,delete}/<root>` (folders
  0700 root), a bind of the root's checked `O_PATH` descriptor (through `/proc/self/fd/N`), remounted
  `nosymfollow,nosuid,nodev,noexec` (and `ro` for read). The unit's own bind keeps those flags (a
  bind copies its source mount's), and a remount from inside the unit is refused (`EPERM`), so
  Vector follows no link under a read root at all. **Trade-off, accepted:** an application's own
  links inside its log folders are not followed either (a log file that is a link is not shipped,
  and is never deleted). Its `ExecStop=… --clear-view read` (on every stop or restart of Vector) takes the view away (`MNT_DETACH`,
  deepest first, then only empty folders on the same device; nothing is removed recursively). The
  helper's deletion roots use the same scheme (`hsm-linux-probe-logs-view.service`, `--prepare-view delete`, `BindPaths=` instead of
  `ReadWritePaths=`, which followed a link). (3) A root whose parent a local user can write could be
  swapped for a link (`rmdir logs; ln -s /etc logs`) and Vector then saw `/etc` after a restart.
  `view::open_root` now walks the root from `/` with `O_PATH|O_NOFOLLOW`: a root is used only when
  no component is a link and every folder above it is root's and not group/other writable (a sticky
  folder aside; then the component must be root's). The root itself may belong to anyone: only its
  parent decides who can replace it. A root that fails is not bound (its unit sees nothing there),
  `--write-unit-drop-ins` names it, and every pass reports it ("readRoots '…': another user could
  replace …; Vector does not see it" / "deletionRoots …: nothing is deleted in it"). Because the
  bind is of the descriptor that was checked, a swap after the start changes nothing until the next
  start, which checks again. (4) Stale units are reported as above. (5) The survey's middle-of-path
  swap is closed as above. Mounts below a root are not part of the view (the bind is not recursive).
  A
  stuck reload ignores SIGTERM, so the restart ends with systemd's SIGKILL after
  `TimeoutStopSec=75s`. The unit stops Vector itself (`ExecStop=`, since 0.19.0: SIGTERM, then it
  waits for the process): with `PrivatePIDs=yes` systemd 257 does not take Vector for its child and
  without that killed it at once on every stop and restart, so up to a second of lines was sent twice
  (seen in a container with systemd 257.13). Packaging: helper binary and unit in the .deb, `/var/lib/hsm-vector`
  `root:hsm-vector` 0750 on every configure, the policy seeded once, both `policy.conf` drop-ins
  written from it, upgrade markers; prerm clears both views, remove deletes `applied.json`,
  `staging/`, `shared/` (logins and metrics socket), the views' empty folders (left in place if
  anything is still mounted there), the handover folder, the helper's status and the drop-ins (`deleting.json` stays until purge); purge
  deletes the policy.
  The release helper refuses to run if built with the test-only feature `insecure-test-sinks`
  (plain HTTP to 127.0.0.1 for the tests' receiver). Tests: `tests/deletion.rs` (each condition
  alone, a writer opening during the check, a line appended during it, a reopen after the rename,
  policy narrowing, a folder that is a link, a folder swapped during the delete, a held file whose
  name was taken; root only, see below; and, for any user since they scan only their own process,
  putting back: a journal left under a policy that did not parse outliving the next delete, a name
  taken during the delete and before a restart, an entry whose folder cannot be opened or is
  outside the roots kept and retried, no readable name kept and reported every pass, a journal that
  does not parse), `src/deletion.rs` (hidden names, the journal on disk, the names a file goes back
  under), `tests/
  apply.rs` (fakes; a spec outside the schema never reaches the validator, group ownership, a
  narrowed policy, a source refused by the policy or by Vector leaving the shared pipeline running,
  a pipeline with no source left refused and removed), `src/prune.rs`, `tests/contract.rs` (the
  server's golden `tests/contracts/product-logs/host-configuration.json`, or
  `HSM_HOST_CONFIGURATION_CONTRACT`, through the envelope check, the schema, a permissive policy
  (its read roots, journal units and `containers: ["gateway-"]`) and pruning: every file renders
  but an unfiltered container source, and a pruning note is allowed only for what read a refused
  file; a missing golden file fails the test; the server's module containers golden
  `host-configuration.module-containers.json`, or `HSM_MODULE_CONTAINERS_HOST_CONFIGURATION_CONTRACT`, the
  same way with `containers: ["gateway-", "shop-"]`: its three `source-container-*` files are
  `docker_logs` sources the helper takes), `src/schema.rs` (about 50 refusals), `tests/vector_host.rs` (real Vector,
  `#[ignore]`, run by `build-deb.sh` with `--features insecure-test-sinks`: every schema component
  accepted by real Vector (the remap drop options and a `.dropped` input included), the golden
  configuration rendered and pruned validates, a source with VRL Vector refuses leaves the shared
  pipeline started on the other, refusals quote nothing, an `exec` secret backend that does run when given
  to validate directly (positive control) never runs from a spec (marker file absent), start, folder
  reload, SIGHUP reload of rotated logins, stop, stuck reload → restart, a start and a reload
  confirmed with `127.0.0.1:59598` held by someone else, a delivered file deleted and nothing else
  even with its folder swapped for a link), `src/files.rs` (no file reached through a link, a
  linked folder or a linked root is surveyed, a FIFO swapped under a matched name never blocks the
  survey), `src/view.rs` (who can replace a folder, a root that is a link refused and a missing one
  skipped, mountinfo escapes, and as root a view that follows no link and goes away cleanly),
  `src/service.rs` (stale unit), `src/metrics.rs` (another uid's peer never read), `src/writers.rs`
  (this process's descriptors through a `/proc` of its own; as root the whole `/proc`).
  *Root-only tests* (CI runs `cargo test` as a user other than root): what needs root is
  `#[ignore]`d with the reason — the tests of `tests/deletion.rs` that scan the real `/proc` (the
  writer check reads every process's `/proc/<pid>/fd` and a refused one fails the scan, so as
  another user a "file kept" test would pass for the wrong reason; its putting-back tests scan a
  `/proc` of their own process only and run as any user), the view's mount test and the whole-`/proc` writer scan —
  and the probe-linux job's step "Test what needs root" runs them through `sudo` with
  `HSM_ROOT_TESTS=1` (a test that cannot mount then fails rather than skips); `build-deb.sh` runs
  them too (`--include-ignored`, root in its container, where the mount test says it skipped).
  A systemd-as-PID-1 run of the package (by hand, not CI) confirmed Vector's uid, capabilities and
  docker group (it had one before 0.19.0), that it reads a root 0600 file and the journal, that `hsm-vector` gets "Access
  denied" stopping a unit, the helper's write sandbox and seccomp, and that the folder and deletion
  tests pass under the helper's syscall filter. The re-review's scenarios were run the same way
  against an HTTPS log store counting arrivals: links to `/root` (file and folder) and a `..` glob
  written straight into Vector's folder (a schema hole) delivered 0 events, a normal file, the
  allowed journal unit and the allowed container were delivered, an other unit and an other
  container were not, the review's handover (`.*` parts, `log()`, `ssh.service`) was refused,
  changes applied with the old port squatted, and the FIFO swap did not stop the helper.
Its test `tests/bundled_vector.rs` (`#[ignore]`, needs `HSM_VECTOR_BIN`) runs the real binary over
files covering every fingerprint rule and requires every checkpoint to be one the agent predicts,
at the file's size; `build-deb.sh` runs it against the binary it packages (ADR-0026 point 13). The
same test runs on Windows against the pinned `vector.exe` in the Windows agent's CI and release lanes
(`agent-windows-build.yml`, `agent-release.yml`): the Windows agent links this crate and has no reader
of its own.
`smoke-deb.sh` checks the binary's version against the pin, that it is static, its components
(`file`, `docker_logs`, `journald`, `remap`, `route`, `filter`, `http`, `internal_metrics`,
`socket`), that `vector validate --no-environment` accepts a configuration of the
standard shape (masking, fields, class routing, one `http` sink per storage class straight to the
log store with the login from the `file` secret backend, files acknowledged with a memory buffer and
`retry_strategy: all`, containers on a disk buffer, metrics to a unix socket) and refuses a broken
one, `systemd-analyze verify` of the units, that they are not enabled, the `hsm-vector-validate`
user, the shared folder's and metrics socket's owner and mode, both drop-ins from the default policy
(Vector: `/var/log/hsm` only, from its view), `PrivatePIDs=`, the narrowed state binds, the view
commands in both units, and remove/purge (logins, views).

**The crate is platform-aware (#2040, part W2 step 2; no behaviour change, no version bump).** The
Windows agent (part W2) will run the same helper code, so the crate reads paths by a runtime
`platform::PathFlavor` (Posix or Windows) rather than by `cfg`: `platform.rs` holds the path rules
(case-aware `is_under`, plain absolute paths, and the Windows folder, mask, channel and event-query
checks mirroring the server's `HostConfigurationSchema`); `policy` and `schema` parse and check by
the host's flavor (a Windows policy has `eventLogChannels` and no `journaldUnits`/`containers`; a
`windows_event_log` source and a file source's `root` are refused on Linux, `journald` and
`docker_logs` on Windows; `tests/contract.rs` renders the server's Windows golden too). `apply/` is
a portable `Applier` over a `StateFs` trait, with the Linux state folder, owners and modes, the
metrics socket and `vector validate` in `apply/unix.rs`. The sensor table and the readings
(`sensors.rs`: paths, units, TTL, descriptions, the `Oldest undelivered` alert, `Readings`) moved
from the probe into the crate so both agents post the same sensors (rule 10); the probe only posts
them. Linux output is byte-identical: the rendered golden, the base file, the policy drop-ins and
every refusal message were compared before and after.

Linux is the only supported target. The initiative is
[`docs/initiatives/linux-docker-probe.md`](../../../../docs/initiatives/linux-docker-probe.md).

---

## Invariants

- **No probe-local reimplementation of any sensor the collector has.** A second implementation next
  to the managed one is the divergence class rules #9/#10 forbid. A probe-only sensor must not
  shadow a parity path (the pinned test checks it) and exists only by explicit owner agreement.
  Top CPU processes (#1479) is not such a reimplementation: the collector's top-CPU source is
  Windows-only (its enable call refuses Linux), so the probe adds the Linux acquisition and matches
  the Windows wire shape. Nor is Network (#1711): the collector has the TCP and interface-speed
  sensors but reads them only on Windows; the probe registers the TCP catalog rows itself and feeds
  them, and matches the speed bars' wire shape.
- **Probe-only sources are isolated.** Each registers its sensors (with their alerts) before Start
  and then samples on a thread of its own, so a read blocked on a hung filesystem cannot stall
  another source; every sample runs under `catch_unwind`; a failed read is skipped and logged
  once until it recovers — never posted as a value (no 0 for "unknown"). So that a source which
  stops producing is visible on the server, every probe-only sensor carries a TTL — three periods
  (15 min) for the 5-minute sensors, 48 h (one missed day) for the daily `Logical cores` — and
  turns to Timeout. Every `statvfs` — at registration and when sampling — runs on a helper
  thread with a 5 s deadline, and a filesystem whose last `statvfs` is still blocked is not asked
  again, so a hung mount can neither hold up Start nor stall the other disks.
- **The unit hides other processes (`ProtectProc=invisible`) unless top-CPU is on.** Only the
  `top-cpu.conf` drop-in sets `ProtectProc=default`: the server bundle's `install.sh` writes it when
  the config installed on the host enables `topCpu` and removes it otherwise (a kept config wins over
  the bundle's switch; an enabling bundle over a kept config without the block warns instead);
  `uninstall.sh` and `postrm` remove it. Top-CPU reads only `/proc/stat`,
  `/proc/<pid>/stat`, the `/proc/<pid>/exe` link and — when that link is denied, once per new sensor,
  and once per process with a 15-byte `comm` (its full name, #1573) — argv[0] of `/proc/<pid>/cmdline`
  (never the arguments, never `environ`); with top disk I/O on, also the helper's snapshot.
- **The probe holds no capability, ever.** Top disk I/O (#1547) does not change that: the only
  privileged piece of the package is the root helper `hsm-linux-probe-io.service`, which holds
  `CAP_DAC_READ_SEARCH` + `CAP_SYS_PTRACE` (bounding set; nothing else), reads only
  `/proc/<pid>/{stat,io}`, `/proc/<pid>/task/<tid>/io`, the `/proc/<pid>/exe` link of a 15-byte
  `comm` and the config's `topDiskIo` block, has no network, and writes one file,
  `/run/hsm-linux-probe-io/snapshot` (`0640 root:hsm-probe`), which the probe reads as a member of
  `hsm-probe`. It runs only where `install.sh` enabled it from an enabling host config. With both
  capabilities a process could read the whole host filesystem via `/proc/<pid>/root`; that is why
  they stay with the helper and its narrow job. Its syscall filter is `@system-service` minus
  `open_by_handle_at process_vm_readv process_vm_writev ptrace @privileged @resources`
  (`process_vm_*` are in `@system-service` via `@ipc`, `ptrace` and `open_by_handle_at` are not —
  `systemd-analyze syscall-filter`, debian:13, systemd 257).
- **Stop is bounded around the sources.** On SIGTERM the sources are signalled and waited for at
  most 2 s; stuck ones are named in the log, the collector drains anyway, and the process then
  exits without joining a thread that is still blocked in a read.
- **The process node is the fixed `.module/Process process`**, as in HsmAgent — one HSM alert
  template applies to every native host (#1429, closed by-design). It is never named per process.
  `Process ThreadPool thread count` is omitted: a native process has no CLR thread pool.
- **Metric-fed sensors are registered only when the build can feed them.** The host catalog and the
  process sensors are driven by the collector's metric-source factory; without the Linux metric
  sources (#1414, cargo feature `linux-default-sensors`) they would be permanently empty nodes, so
  the probe skips them and says so at startup.
- **The ABI mirrors are checked against the real header at build time.** `hsm-collector-sys/build.rs`
  compiles `static_assert`s over `hsm_collector.h` for the size, alignment and every field offset of
  each mirrored struct, and pins the header version against the linked library. A collector that
  appends a struct field — a MINOR bump under `src/native/collector/CLAUDE.md` — fails the probe
  build instead of silently corrupting the stack.
- **No panic crosses the C ABI.** Every `extern "C"` callback body is wrapped in `catch_unwind`.
- **Sensor handles cannot outlive their collector** — they borrow it, so the use-after-free the raw
  ABI allows is a compile error.
- **The access key is never in the config, in argv, in a log or in an error message.** It is read at
  startup from `hsm.accessKeyFile` (relative = a systemd `LoadCredential=` credential, resolved
  against `$CREDENTIALS_DIRECTORY`), and every in-process copy is wiped after the collector takes it.
- **Transport is HTTPS-only.** Config validation accepts `https://<host>` or a bare host; the wrapper
  deliberately does not expose the ABI's `allow_untrusted_server_certificate`.
- **`hsm.transport` picks requests or the collector session (#1668, probe 0.12.0).** `session` (default since 0.13.0, ADR-0019; `http` before) or `http`;
  anything else is a config error, never a silent default. On `session` the collector
  keeps one `wss://` WebSocket to the session endpoint, sends nothing over the HTTP routes and does
  not fall back to them. Collector side: `aicontext/features/collector/http-client/feature.md`.
- **Values dropped by the collector's bounded stop drain are logged at WARN** (the collector reports
  them at debug), per rule #8.
- **A release is exactly the source it names.** The `probe-v*` tag, the workspace version, the
  package version and the asset name are one string, released versions only ever sort upwards, and
  the server stages only the asset of the pinned version whose SHA-256 matches, serving it
  byte-identical.
- **The probe does not wake sleeping disks.** On a mount it calls only `statvfs`; it never opens,
  lists or reads under one, never reads a disk temperature input, and skips automounts. The
  acceptance check (`smartctl -n standby` before and 15 min after start) is in the runbook.
- **The Docker source only reads.** Its HTTP client has no method but `GET` and builds requests from
  a closed set of four Engine API endpoints (container ids validated as hex); the socket is
  root-equivalent, so this is enforced by construction and review. Each call is bounded (1.5 s,
  under the 2 s source stop wait).
- **The Docker source never invents a value.** A skipped CPU delta (first sample, counter reset, new
  container id, interval outside ½…3× the period), a failed or timed-out inspect/stats call, or an
  unreachable daemon posts nothing — never 0, `false` or a stale state — and is logged once per
  condition; one wedged container never blanks the other services. `Containers without log size
  limit` names a container whose limit was never read (failed inspect, no log driver) as not
  reported instead of counting it, so a container is never dropped from the list, or counted as
  limited, for lack of an
  answer.
- **Docker identity is the Compose `(project, service)`,** not the container: nodes survive
  recreate (and restarts: each node is remembered and re-adopted), a restart count never goes
  down, an OOM latch survives recreate, and `docker compose run` one-offs are not replicas. State
  is `$STATE_DIRECTORY/docker-state.json`, written atomically and only on change (the running
  `Disk written per hour` accumulator at most every 5 minutes, at each posted hour and on stop).
- **An hourly total is posted once, for the hour that just ended.** It is written to the state
  file right after posting (no double post after a restart). The hour that has just ended is
  posted on the first tick after it, also when that tick is the first after a restart (its bytes
  were measured); an older hour is dropped with an INFO line; an hour without a single measured
  delta is skipped, never 0. A sample read after the boundary in a tick that rolled before it
  waits for the next tick, so no write of a new hour is credited to the old one.

---

## Related

- `integrations/native-collector/feature.md` — the C++/C ABI surface the probe consumes.
- `agent/feature.md` — the Windows host of the same collector; the probe mirrors its wiring order.
- `collector/` — all wire semantics, and the semantics of every parity sensor; the probe adds none
  (its probe-only sensors are plain instant/bar sensors on the collector's public API).
