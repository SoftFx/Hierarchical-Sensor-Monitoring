# HSM Linux probe (`hsm-linux-probe`)

A systemd-hosted Linux host probe that reports into an existing HSM server by **hosting the shared
native collector** (`src/native/collector`) through its stable C ABI.

Architecture and rationale: [`docs/initiatives/linux-docker-probe.md`](../../docs/initiatives/linux-docker-probe.md)
(epic #1413). This directory is workstream 2 (#1415) — the skeleton. **Operating it** (install,
upgrade, rollback, retention, the sleeping-disk acceptance check, measured cost):
[`RUNBOOK.md`](RUNBOOK.md).

## The one rule that shapes everything here

**The probe implements no sensor the collector already has.** Metric acquisition lives in the
shared collector, conformance-locked against the managed one (root `CLAUDE.md` rules #9/#10); a
probe-local reimplementation would be a permanent semantic/wire divergence.

**Two sets, pinned separately.** The probe registers exactly the sensor set the managed
HSMDataCollector registers on Linux (`UnixSensorsCollection.AddAllDefaultSensors`: computer set +
module set — the [parity contract](#parity-contract)), **plus** a set of
[probe-only sensors](#probe-only-sensors) agreed one by one with the owner. Probe-only sensors
exist only here — never in the shared collector catalog, never on Windows — and go through the
collector's public sensor API, so wire format, queuing, batching, retry and TLS stay the library's;
only the acquisition (a sysfs read, a `statvfs`, a Docker Engine API call) and the schedule live in
the probe. Backup health (#1417) is deliberately **not** a probe source: by owner decision the
host's own backup tooling posts it straight to the Sensor API, and the archive disks' capacity is
the ordinary per-filesystem disk sensors.

**The tree sits directly under the product, with no computer node** (owner decisions #1493 and
#1496 — one product = one host). The product root holds the host's `.computer/…` and the probe's
module node `.probe/`, which carries `.module/…` and `Docker/…` — the .NET layout with an empty
`ComputerName`:

```
<product>/
├── .computer/…                      host sensors (CPU, RAM, temperature, disks)
└── .probe/                          the probe (module node)
    ├── .module/…                    Service alive, Collector version/errors, Version, process, queue stats
    └── Docker/<project>/<service>/…
```

`hsm.computerName` is empty by default and `hsm.module` defaults to `.probe`; the skeleton writes
neither, and the server's install bundle writes exactly those values (`""`, `".probe"`, #1495).
Other values are still accepted, but a
`computerName` re-introduces a `<computer>/` level and another `module` renames `.probe` — **not
recommended**. This holds for the Linux probe only: the Windows agent (HsmAgent) keeps its
`<MACHINE>/HSM Agent/.module` layout.

The process node name is fixed as `.module/Process process`, the same as HsmAgent, so alert
templates apply across hosts — do not rename it. As in `src/agent`, the process sensors are
registered one by one and `Process ThreadPool thread count` is omitted (a native process has no
CLR pool); the probe posts `.module/Version` itself since the module group helper is not used.

## Parity contract

The registered set is pinned by `probe::tests::the_registered_set_is_exactly_the_managed_unix_default_set`
(the exact path list; the computer set is asserted when built with `linux-default-sensors`).

**How this table was produced.** Both collectors ran for 330 s in Linux containers against the same
fake Sensor API, and every `/commands` registration and `/list` value was captured and diffed:
the managed collector from `src/collector` via `collector.Unix.AddAllDefaultSensors(new Version(0,1,0))`
on .NET 8; the probe via `probe::tests::parity_capture` (an `#[ignore]`d audit test — rerun it with
`HSM_PARITY_ADDRESS`/`HSM_PARITY_PORT` set) linked against the #1414 collector (`4889f3f`,
collector 0.7.0) with `linux-default-sensors` on — the build the demo-server trial ran.

**Registration is byte-identical** for all 15 shared paths: `SensorType`, `OriginalUnit`,
`DisplayUnit`, `TTLs`, `KeepHistory`, `SelfDestroy`, `Statistics`, `AggregateData`, `EnableGrafana`,
`IsSingletonSensor`, `DefaultAlertsOptions`, `EnumOptions`, `Alerts` and `TtlAlerts` all match.
(`Description` is outside the byte contract by design — the managed text interpolates machine data.)
The registration carries no bar period, post period or tick; those columns are what the captured
values show. Every divergence is in value delivery.

Paths are relative to the product root: `.computer/…` there, `.module/…` under the probe's
module node `.probe/` (#1493, #1496).
TTL is "none" for every sensor except `Service alive`, which carries the inactivity alert.

| Sensor | Type · unit | Alerts / KeepHistory (both sides) | Bars / posting: managed → native | Live value: managed / native | Status |
|---|---|---|---|---|---|
| `.computer/Total CPU` | DoubleBar · % | EMA mean > 50 | 5-min bar, partial post every ~15 s (3 samples / 15 s) → 15-s bars (4 samples each), posted every ~20 s | yes / yes | **Known gap #1428** |
| `.computer/Free RAM memory` | DoubleBar · MB | EMA mean < 2 | as Total CPU | yes / yes | **Known gap #1428** |
| `.computer/Disks monitoring/Free space on disk` | Double · MB | EMA value ≤ 20480 → Error | every 5 min → every 5 min | yes / yes (values agree) | Parity |
| `.computer/Disks monitoring/Free space on disk prediction` | TimeSpan | — | every 5 min → — | yes (`00:00:00`) / **no** | **Known gap #1426** |
| `.module/Process process/Process CPU` | DoubleBar · % | — | as Total CPU | yes / yes | Intentional path (#1429); **#1428** |
| `.module/Process process/Process memory` | DoubleBar · MB | EMA mean > 30720 | as Total CPU | yes / yes | Intentional path (#1429); **#1428** |
| `.module/Process process/Process thread count` | DoubleBar | EMA mean > 2000 | as Total CPU | yes / yes | Intentional path (#1429); **#1428** |
| `.module/Process <name>/ThreadPool thread count` | DoubleBar | EMA mean > 2000 | managed only | yes / not registered | **Intentional** — no CLR pool in a native process |
| `.module/Service alive` | Bool | TTL inactivity alert → Error · 180 d | every ~15 s → every ~15 s | first `False`, then `True` / `True` from the first post | **Finding F3** |
| `.module/Collector version` | Version | 5 y | on Start and Stop → on Start | `3.5.0.0`, `Start:`/`Stop: dd/MM/yyyy HH:mm:ss` / `0.7.0`, `Start: <ISO-8601>` only | Value: intentional (independent collector version); **F4** comment/Stop; **F1** |
| `.module/Collector errors` | String | — | on error → on error | none / none (clean run) | Parity |
| `.module/Collector queue stats/Items count in package` | IntBar · count | — | 5-min bar, partial post every ~15 s → one post per 5-min bar, at its close | yes / only after 5 min | **Finding F2** |
| `.module/Collector queue stats/Package content size` | DoubleBar · KB (MB until #1459) | — | as Items count | yes / only after 5 min | **Finding F2** |
| `.module/Collector queue stats/Package process time` | DoubleBar · s | — | as Items count | yes / only after 5 min | **Finding F2** |
| `.module/Collector queue stats/Queue overflow` | IntBar · count | — | on overflow → on overflow | none / none (no overflow) | Parity |
| `.module/Version` | Version | 5 y | on Start and Stop → on Start and Stop (probe-posted) | `0.1.0`, `Start:`/`Stop: dd/MM/yyyy HH:mm:ss` / same format; the Stop post is lost to **F1** | Probe matches managed; **F1** |

**Findings that need collector work** (not fixable in the probe):

- **F1 — High.** The stop drain never delivers on a real transport. `StopWorker()` calls
  `http_transport_->Cancel()` to unblock a hung send; the flag stays set, so the `DrainQueueOnStop()`
  that follows sends through a cancelled transport ("Operation was aborted by an application
  callback") and drops everything: the stop-flushed partial bars, last-value snapshots and anything
  posted just before Stop (e.g. the `Version`/`Collector version` `Stop:` values). Observed on a
  healthy server: `Collector stop dropped 6 pending value(s)`. Every restart loses data (rule #8), and
  the #1107 "flush partial bar on Stop" contract does not hold over HTTP. The conformance corpus
  cannot see it: it runs on the in-memory sender. Present on master too.
- **F2 — Medium, #1428 family.** Non-metric bars (queue stats) keep the 5-min window but get no
  periodic partial post, so they surface only once per 5 min; the managed collector posts the
  running partial every ~15 s. Different symptom from the metric bars in #1428 (which shortened the
  window instead) — the #1428 fix should cover both. **Fixed since collector 0.7.1 (#1428):** the
  push-fed built-in bars, the queue stats included, run the metric bars' schedule — one 5-min bar
  with a partial post every 15 s — so the "only after 5 min" cells above describe the captured
  0.7.0 build, not the current one.
- **F3 — Low.** `Service alive`: the managed `CollectorAlive` posts `False` on its first tick as a
  start marker, then `True`; the native heartbeat posts `True` from the first post.
- **F4 — Low.** `Collector version` comment: the native collector writes `Start: <ISO-8601>` and no
  `Stop:` value; managed writes `Start:`/`Stop: dd/MM/yyyy HH:mm:ss`. (The version *value* differs by
  design: the native collector reports its own independent version.)

## Probe-only sensors

Sensors that exist **only in this probe** (owner decisions of 2026-09-24/29, #1476, #1481, #1416).
They are pinned separately from the parity set by
`probe::tests::the_registered_set_is_the_parity_set_plus_the_probe_only_set` (`PROBE_ONLY_SET` +
`DISKS_DEMO_SET` + `DOCKER_DEMO_SET` + `NETWORK_SET`, nothing more, nothing less, the disks and Docker sets
built from demo-server captures), and their registration shape and alerts by
`probe::tests::probe_only_sensors_register_their_agreed_shape_and_alerts` and
`docker::tests::prime_registers_the_whole_tree_before_start_with_alerts`.

*Legend for the tables below:* **warning** = a notification with the ⚠ icon and **no status
change**; **Error** = a notification that also sets the sensor to Error. **TTL** = three periods
for the 5-minute sensors (48 h, one missed day, for the daily cores value): a source that stops
producing — a read that keeps failing, a thread stuck on a hung filesystem, an unmounted disk —
turns the sensor to Timeout on the server instead of leaving its last value looking fresh.

**Sampling cadences** (owner decision 2026-10-05): Docker stats and `CPU temperature` are sampled
**once a minute** (5 s before), because their samples only feed 5-minute bars — the records/day do
not change, the bars hold 5 samples instead of 60 — while at 5 s the Docker Engine API was asked
eleven times every 5 seconds on demo-server (one stats call per running container); the disk
counters stay at 5 s (`DISK_SAMPLE_PERIOD`: a local `/proc/diskstats` read that costs nothing and
also drives the daily write/read totals), as do top-CPU (60 s), the top disk I/O helper (60 s, advanced, opt-in), the shared collector's own bars,
the heartbeat and the dispatch, which this decision did not touch.

### Host (#1476)

Computer-level (`is_computer_sensor`), so under `.computer/…` at the product root.

| Path | Type · unit | Period | TTL | Alerts (registered with the sensor) | Source | Records/day |
|---|---|---|---|---|---|---|
| `.computer/Logical cores` | Int | at start + every 24 h | 48 h | — | `sysconf(_SC_NPROCESSORS_ONLN)` (what `nproc` shows) | ≈ 2 |
| `.computer/CPU temperature` | DoubleBar · °C (no `Unit` code exists; said in the description) | a sample every 60 s into a 5-min bar (5 samples; a spike shorter than a minute may be missed by Max) | 15 min | Mean in (80, 90] → warning; Mean > 90 → **Error** | rule below | 288 |

**Alert semantics.** Every alert notifies (the managed "instant hourly" schedule: the first
notification at once, repeats hourly while it holds — the same action as the managed default
alerts). HSM alerts can only raise a sensor to **Error**; the server offers no "set Warning" action
and neither does the managed alert DSL. So a *warning* is the notification with the ⚠ icon and no
status change — exactly like the managed Total CPU / Free RAM alerts — and an *error* also sets the
sensor to Error. The warning bands stop where the error band starts, so a single reading never
sends both.

**CPU temperature source rule** (deterministic, first match wins; `probe_only/host.rs`): hwmon
`coretemp` `temp<N>_input` whose label is exactly `Package id 0` → `/sys/class/thermal` zone of type
`x86_pkg_temp` → the first thermal zone whose type contains `cpu`. Directories are visited in
numeric order. Millidegrees → °C. Only the `name`/`type`/`label` attributes of other devices are read,
never their inputs (a `drivetemp` input would wake a sleeping disk). With no source the sensor is
**not registered** (one INFO line). A failed read skips the sample — never a 0 °C — and is logged
once until it recovers.

### Disks — every mounted real filesystem (#1481)

Seven sensors per filesystem, named like the Windows per-drive sensors (`Free space on C disk`,
`Average disk write speed on C disk` in the managed and native Windows collectors) with a name in
place of the drive letter: **`root`** for `/`, else the **last segment** of the mount path; names
that collide use the whole mount path with `/` → `_` (`/srv/data` → `_srv_data`), plus `_2`, `_3`
if even that is taken. A name belongs to a mount point and, once given, is kept — across restarts
too: the mount point → name map is persisted in `$STATE_DIRECTORY/disk-names.json`
(`/var/lib/hsm-linux-probe`), so a mount that appears later never renames one that already has
history. Because the name follows the mount point, a different device mounted at a known point (a
swapped USB stick) continues that point's sensors, and a filesystem moved to another mount point
reports under that point's name. All under `.computer/Disks monitoring/`:

| Sensor | Type · unit | Period | TTL | Alerts | Source |
|---|---|---|---|---|---|
| `Free space on <name> disk` | Double · MB (whole MB), EMA | every 5 min | 15 min | — (a fixed 20 GB threshold, as on Windows, would hold a small `/boot/efi` in Error; the % sensor carries the alerts, and `/` keeps the 20 GB alert on the parity `Free space on disk`) | `statvfs` `f_bavail × f_frsize` |
| `Free space on <name> disk %` | Double · Percents | every 5 min | 15 min | [5, 10) → warning; < 5 → **Error** | `statvfs` `f_bavail / f_blocks` (what `df` shows a non-root user) |
| `Free inodes on <name> disk %` | Double · Percents | every 5 min | 15 min | < 10 → warning | `statvfs` `f_favail / f_files`; not registered when the filesystem has no inode count |
| `Average disk write speed on <name> disk` | DoubleBar · MBytes_sec, EMA | a sample every 5 s into a 5-min bar | 15 min | — (the Windows sensor has none) | `/proc/diskstats` sectors written × 512 of the **whole disk** under the filesystem, MB = 1024² |
| `Average disk read speed on <name> disk` | as the write speed | the same samples and bar | 15 min | — | `/proc/diskstats` **sectors read** × 512 from the same line (#1506), the same rate rules |
| `Written per day on <name> disk` | Double · GB (**decimal**, 10⁹ bytes, three decimals), no statistics | the same 5-s samples; **posted once a day**, in its last 30 s | **26 h** | — (owner decision) | Σ Δ `/proc/diskstats` sectors written × 512 of the whole disk during one **local day** (the host's timezone); registered wherever the write speed is |
| `Read per day on <name> disk` | as `Written per day` | as `Written per day`, posted with it | **26 h** | — | Σ Δ `/proc/diskstats` **sectors read** × 512, from the same line of the same 5-s reads (#1506); registered wherever `Written per day` is |

**Cost:** ≈ 288 × 5 + 2 ≈ **1 440 records/day per filesystem** (`Written per day`, `Read per
day`: 1/day each); demo-server has four (`root`, `wdisk`, `mediastore`, `oldlinux`) ≈ 5 770/day.

**Written per day — the midnight rules** (#1498; until 0.6.1 this was `Written today`, posted
every 5 minutes — those nodes are stale history since). Each 5-s sample adds the disk's delta to
the current local day; the first sample after local midnight starts the new day from 0. **The day
is posted once**, in its last 30 seconds (six samples, so one slow read or a late tick still lands
in it): the day's total. What is still written between the post and midnight counts towards the
next day — counted once, never lost. The ledger remembers the posted day, so a restart inside that
window does not post it twice, and a day is marked posted only when a value went out (if every post
failed, the next sample in the window tries again). What a marked day leaves unposted is logged with
the filesystem or disk, the day and its total: a value whose post failed while others went out
(ERROR, not retried), and a measured disk no mounted filesystem posts (unmounted in the window,
INFO). A day whose window was missed — the probe not
running at midnight, or running but not sampling (a suspend, unreadable `/proc/diskstats`, every
post in the window failed) — is not posted; one INFO line names it with its measured total (a day
that ended while the probe was down: at its first sample after the start, once), and the 26-hour
TTL shows the missing day as Timeout. The day only
turns forward: a clock stepped back across midnight (or a DST fall-back at local midnight) keeps
counting into the day it came from until the clock reaches the next one. A timezone change
(`timedatectl set-timezone`) applies without a restart. The first sample, a counter
that went backwards and a clock that went backwards only set a baseline; a gap longer than three
samples that crosses midnight cannot be split between the days and is dropped (a gap inside the
day counts in full). Never an invented 0: a day with no measured delta yet is not posted, and a
day whose measurement began after midnight (installed, or the probe not running at midnight) says
from when in the comment (`measured since 09:00 local time …`). The day's total and each disk's
last counter are kept in `$STATE_DIRECTORY/disk-written.json` (saved every 5 minutes, at the
day's post and on stop),
so a restart continues the day and counts what was written meanwhile. The counters restart at
boot, so the file records the boot id (`/proc/sys/kernel/random/boot_id`): after a reboot the
day continues from its saved total, but the writes between the last sample before the reboot and
the first after it are not counted. Kernel names are not stable (a reboot can swap `sda` and
`sdb`), so each disk's day also records which physical disk it belongs to — its WWID or serial
from sysfs, else the mount points on it: a different disk under a known name starts its day
afresh (with the "measured since" comment), and after a reboot a day is kept only when that
identity matches. The mount-point fallback counts only filesystems mounted now: an unmounted one
keeps its old disk name, and its mount point must not tie a new disk to the old one (#1489).
Disks not seen for more than a day are dropped from the file. One case cannot
be told apart: a removable disk without a WWID or serial swapped, within one boot, for another
such disk at the same mount point — both identities are that mount point, so the second continues
the first one's day. Two filesystems
on one disk (`mediastore`, `oldlinux` on `sdb`) both report that disk's total, and their
descriptions say so.

**Read per day** (#1506) is the exact mirror for the bytes read: the "sectors read" field of the
same `/proc/diskstats` line, taken by the same 5-s reads — no other file is read and the disk is
never asked, so a sleeping disk stays asleep. Every rule above is shared, not copied: one record
per disk in `disk-written.json` carries both totals with one day, one baseline, one identity and
one boot id, so midnight, the post window, restarts, reboots, renamed disks and clock steps treat
them alike. Its comment says `(reads before that are not counted)`. The read fields are additive:
a ledger saved by 0.7.0 loads — its written day continues, its read day starts at the first sample
(with the "measured since" comment) — and an older probe ignores them. A day that is not posted
is logged once per disk, in **one line naming both totals** (`its measured 1.024 GB written and
3.2 GB read are not posted as Written per day and Read per day`), not one line per sensor.

**Which filesystems** (`probe_only/disks/mounts.rs`): the block-backed types in
`/proc/self/mountinfo` — ext2/3/4, xfs, btrfs, vfat, exfat, ntfs3, fuseblk, f2fs; everything else
(tmpfs, overlay, squashfs, proc, sysfs, cgroup, devtmpfs, autofs, nfs, cifs, …) is skipped.
Mounts of one source device — bind mounts, sub-directory mounts, the read-only re-mounts systemd
adds in the service's namespace — are **one** filesystem (a mount hidden under a later mount on the
same path is ignored: `statvfs` only reaches the one on top), reported at a whole-filesystem mount
(`root` field `/`) when there is one, then the shortest mount point: on demo-server
`/mnt/.rw/wdisk`, `/mnt/wdisk` and `/mnt/wdisk/backup` (all `/dev/sda2`) are one `wdisk`. Once
reported, a mount point is kept while its device stays mounted there — another mount of the same
device appearing elsewhere (a backup script mounting it at a shorter path) does not move it. The set is
resolved before the collector starts and **re-scanned every 10 minutes**: a new filesystem
registers its sensors while the collector runs (collector ≥ 0.9.1 re-posts the registration,
alerts included), one that goes away stops reporting (its sensors time out) and resumes under the
same name when it comes back. Before every 5-minute sample the mount table is read again and only
filesystems mounted at that moment are `statvfs`'d — an unmounted mount point would answer for the
filesystem underneath it. **Automounted filesystems** (an `autofs` trigger on or above the path —
`x-systemd.automount` or an indirect map) are never reported: `statfs(2)` follows automount points, so polling one
would remount it after its idle unmount and wake the disk. Names and sensors are never removed, so
on a host that auto-mounts removable media under per-volume paths (`/media/<user>/<LABEL>`,
`/run/media/…`) every new stick leaves sensors behind in Timeout — add those paths to
`probe.disks.exclude` there.

**Known gap — a separate `/home` (or `/root`).** The unit's `ProtectHome=yes` makes `/home`,
`/root` and `/run/user` inaccessible in the service's namespace: systemd first **unmounts**
everything there and then over-mounts an inaccessible node (verified on demo-server with
`systemd-run -p InaccessiblePaths=/run/lock`: the original mount is gone from the unit's
mountinfo). So a real filesystem mounted there does not exist for the probe and is not reported.
The probe names it with one WARN line when `/etc/fstab` lists a real filesystem at or below such
a path (a filesystem mounted by other means — a mount unit, a script — cannot be seen at all). On such a host, `ProtectHome=read-only`
in a drop-in makes it visible (read-only; the probe never reads anything under a mount) — a
hardening trade-off left to the operator. demo-server has no separate `/home`.

**Which disk the write speed is read from** (`probe_only/disks/diskstats.rs`): the mount's
`major:minor` in `/sys/dev/block/` (falling back to the source's name in `/sys/class/block/`); a
partition is replaced by its parent disk (`sda2` → `sda`). Two filesystems on one disk
(`mediastore` on `sdb1` and `oldlinux` on `sdb5`) both carry that disk's number, and the
description says so. The first sample, a counter that went backwards and an implausible interval
(under 2.5 s or over 15 s) only set the baseline — never a 0.

**What is read — and what never is.** `/proc/self/mountinfo`, `statvfs(2)` of each reported mount
point, sysfs `uevent` files and `/proc/diskstats`. Nothing under a mount is ever opened, listed or
read. `statvfs` is answered from the superblock: **measured on demo-server (2026-09-29)**, it did
not wake the sleeping archive disks — `smartctl -n standby` reported both in STANDBY before, 5 s
after and 35 s after `statvfs` on the FUSE-NTFS `/mnt/wdisk` and `/mnt/mediastore` and the ext4
`/mnt/oldlinux`. So the archives are polled directly every 5 minutes; the earlier plan of reading
their free space from a backup-snapshot file is dropped.

**Moved in 0.4.0:** the two #1476 sensors `.computer/Disks monitoring/Free space on disk %` and
`… /Free inodes %` are now `Free space on root disk %` and `Free inodes on root disk %`. Nothing
posts to the old paths any more, and since they were registered with a 15-minute TTL they turn to
**Timeout** 15 minutes after the upgrade — expected, not a regression: **remove those two sensors
on the server** after upgrading from 0.2.x/0.3.x. The managed-parity `Disks monitoring/Free space on
disk` and its `prediction` (the .NET Unix set, `statvfs("/")`) are untouched.

**Isolation.** Each source runs on its own thread; free space and write speed are two sources.
Every `statvfs` runs on a helper thread with a 5 s deadline, and a filesystem whose previous
`statvfs` is still blocked is not asked again, so a hung FUSE daemon parks one thread and costs
only that filesystem's samples (logged once; its sensors time out). Every sample runs under
`catch_unwind`, and nothing is posted before the collector starts. On stop the sources get 2 s;
stuck ones are named, the collector drains anyway, and the process exits without joining a thread
still blocked in a read.

**Configuration** — `probe.hostSensors { enabled, cpuTemperature }` for the host sensors
(`enabled` switches off both; `Logical cores` has no switch of its own) and
`probe.disks { enabled, exclude, writeSpeed }` for the disks: `exclude` is a list of mount-point
patterns (`*` = any run of characters) matched against the mount point a filesystem is named
after, `writeSpeed: false` drops the sensors fed by `/proc/diskstats` (the write and read
speeds, `Written per day` and `Read per day`). All default on. Before 0.4.0 the host
switches covered the disk sensor, so **while `probe.disks.enabled` is not set** a
`hostSensors.enabled: false` or the deprecated `hostSensors.disk: false` still turns the disks off
— an upgrade never switches them back on; an explicit `probe.disks.enabled` always wins.

### Docker Compose services (#1416)

Everything lives under one node in the probe's module node:
`.probe/Docker/<project>/<service>/<sensor>`, e.g. `.probe/Docker/gitsrv/db/Service status`. Source: the Docker Engine API on
`probe.docker.socket` (default `/var/run/docker.sock`); every number below is in
`hsm-linux-probe/src/probe_only/docker/contract.rs`, every alert in `…/docker/alerts.rs`.

| Sensor | Type · unit | Cadence | Value | Alert (at registration) | Records/day |
|---|---|---|---|---|---|
| `CPU` | DoubleBar · % | sample every 60 s (`probe.docker.samplePeriodSec`), 5-min bar (5 samples) | % of the **whole host** (all cores = 100 %): Δ`cpu_usage.total_usage` / Δ`system_cpu_usage` × 100. Not × `online_cpus` — `docker stats` shows per-core % (up to 400 % on 4 cores) | mean > 90 for 30 min → warning notification | 288 |
| `Memory used %` | DoubleBar · % | as CPU | (`usage` − `inactive_file`) / limit × 100; no limit ⇒ of the host's `MemTotal`. **The limit is stated in the description** ("… **1024 MB** on this host", or "no memory limit is set … MemTotal (15917 MB)") and a changed limit re-registers the sensor with the new text — there is no separate limit sensor (owner decision) | mean > 90 → warning notification | 288 |
| `Service status` | Enum (the Windows `ServiceControllerStatus` options) | poll every 60 s, AggregateData | running → Running; created, restarting → StartPending; paused → Paused; exited, dead, removing → Stopped; removed → Stopped for 7 days after last seen. A service first seen as a **completed one-shot job** — every container Exited (0) under restart policy `no` — is not monitored at all (see below) | `IfValue NotEqual Running`, confirmation 5 min, notification repeated hourly — the Windows `ServiceStatusPrototype` alert byte for byte (test-pinned) | ~0 |
| `Health` | Enum {starting, healthy, unhealthy} | poll every 60 s, AggregateData | `State.Health.Status`; registered **only** where a healthcheck exists | `unhealthy` for 5 min → notification, repeated hourly | ~0 |
| `Restart count` | Int · count | poll every 60 s, **posted only on change** | cumulative `RestartCount`, carried across recreates (never goes down) | value changed (`IsChanged`, so a new service's first baseline post does not notify) → notification | ~0 |
| `OOM killed` | Bool | poll every 60 s, AggregateData; also set from the stats round | `State.OOMKilled` (a kill that ended the container), **or** the `oom_kill` line of the container's cgroup v2 `memory.events` grew between two stats samples of the same container start (a process killed inside a container that keeps running, #1818); latched true for 24 h (`probe.docker.oomLatchHours`), across recreates. The `oom_kill` baseline is in memory: a kill while the probe was not running is seen only if it ended the container | true → Error + notification | ~0 |
| `Disk written per hour` | Double · MB (decimal, 10⁶ bytes), EMA statistics | one value per clock hour (UTC), **sent just after the hour** | bytes the service's containers wrote to **block devices** in that hour: Δ `blkio_stats.io_service_bytes_recursive` op `write`, summed over devices and replicas, accumulated from the stats samples (one a minute by default). The value's time is the send time (≈ the hour's end); the comment names the window (`13:00–14:00 UTC`) and, for a partly watched hour, how much was measured. First sample / recreate (new id) / counter reset only set a baseline; an hour with no measurement is skipped, never 0. A running container that has not written yet (its list names no device) is measured as 0 written, so its idle hour posts `0` like a neighbour's (#1574). Page cache counts when flushed; tmpfs never | none (owner decision) | 24 |
| `Own memory` (#1818) | DoubleBar · MB (MiB) | as CPU | what the containers' processes hold themselves, replicas summed: cgroup v2 `anon` + `shmem`; cgroup v1 `total_rss` (+ `total_shmem` where reported) — from the same Engine API stats. **No page cache**, memory-mapped files included: what `Memory used %` holds beyond it is mostly reclaimable cache. Swapped-out memory is not in it (see `Swap used`) | none | 288 |
| `Memory pressure %` (#1818) | DoubleBar · % | as CPU | share of time some task of the container stalled waiting for memory: Δ`some total` (µs) / Δt × 100 of the container's cgroup v2 `memory.pressure` (PSI) between two samples, clamped 0…100; the **worst replica**. Skipped like CPU (first sample, counter backwards or a restart, interval outside ½…3× the period; a skipped replica skips the sample), never 0 for lack of data | none | 288 |
| `Memory limit hits per hour` (#1818) | Int · count | one value per clock hour (UTC), **sent just after the hour** — exactly as `Disk written per hour` | Δ of the `max` line of the containers' cgroup v2 `memory.events` (an allocation met `memory.max` and forced reclaim — not necessarily an OOM kill), replicas summed. Same accumulator, state-file persistence, window comment, partial-hour note and baselines (first sample / restart / recreate / counter reset) as `Disk written per hour`; an hour is posted once | none | 24 |
| `Swap used` (#1818) | DoubleBar · MB (MiB) | as CPU | cgroup v2 `memory.swap.current`, replicas summed; 0 included once registered | none | 288 |

Cost: ≈ **1 204 records/day per service** on a cgroup v2 host (four bars, two sets of 24 hourly
values and a handful of state changes; 604 before #1818), + 288 for a service that has swapped;
≈ 9 630/day for eight services. The stats sensors (`CPU`, `Memory used %`, `Own memory`) register
only for a service that has run, `Disk written per hour` only once its containers report a write
counter (or, on a host that accounts block I/O, run without having written yet: 0), `Health` only
where a healthcheck is defined, and the cgroup sensors only where their file is there (below): no
empty nodes.

**One sensor per host** sits directly under `Docker/`, beside the project nodes (a project segment
is `[A-Za-z0-9_-]` only, so a name with spaces cannot collide with one):

| Sensor | Type · unit | Cadence | Value | Alert (at registration) | Records/day |
|---|---|---|---|---|---|
| `Containers without log size limit` (#2034, 0.14.0) | Int · count | read at the state poll (every 60 s), **posted only when the set changes** (and once after each probe start) | the number of containers of the monitored services whose log driver is `json-file` **without `max-size`** (`HostConfig.LogConfig` from the inspect the poll already makes: no new Engine API call). The comment names them, `<container> (<project>/<service>)`, sorted, at most 20 and then `and N more` (the ones not reported have the same limit of their own); no comment at 0. Status always Ok | value > 0 → warning notification (`[$product]$path: $value container(s) without a log size limit: $comment`), no status change; once per posted value above 0 (a change of the set, or the post after a probe start), not repeated hourly. No TTL | ~0 |

Why: such a log file (`/var/lib/docker/containers/<id>/<id>-json.log`) grows until the container is
removed — container logs are bounded only by Docker's own rotation, and nothing in HSM deletes them.
What counts (Docker docs `engine/logging/drivers/json-file`, `…/local`, `…/dual-logging`,
`…/configure`, and the moby source): `json-file`, the daemon's default driver, rotates only when
`max-size` is set (unset it is -1, unlimited, and `max-file` alone does nothing); `local` always
rotates (20 MB × 5 by default; a negative `max-size` is refused); `journald`, `syslog`, `fluentd`,
`gelf`, `awslogs`, `splunk`, `none` … write no growing file, the remote ones keeping a rotated local
cache (20 MB × 5). The daemon's `log-driver`/`log-opts` from `/etc/docker/daemon.json` are merged
into the container's `HostConfig.LogConfig` **when it is created** (moby `mergeAndVerifyLogConfig`
in `daemon/create.go`), so the inspect shows what the container really runs with — and a default
added later reaches only containers created after the Docker restart: an older container stays
listed until it is recreated. Edges: excluded services, unlabelled containers under `composeOnly`,
one-offs and completed jobs are not counted (exited containers of a monitored service are: their
next start writes the same file); a container whose inspect fails, or answers without
`LogConfig.Type` (the daemon always fills it), keeps the limit last read for it (either is logged
once per container); one never read is not counted and is named in the comment after the others,
`log driver not reported for: <names>`, so the count is visibly incomplete — never a confident
0 — and still reports the known containers. A change of that unknown set is posted too. The set is kept in memory only. **No log size sensor:** the file is under
`/var/lib/docker/containers/<id>/` (`root:root 0710` all the way down, the file `0640 root:root`;
seen on Docker Engine 29.8), which the probe (user `hsm-probe`, group `docker`, no
capability) cannot read, and the Engine API reports no log size (`?size=true` is the container
layer, `/system/df` has no log figure).

**Memory sensors from the cgroup files (#1818).** `Memory pressure %`, `Memory limit hits per
hour`, `Swap used` and the in-container part of `OOM killed` read the container's own cgroup v2
files, `memory.pressure`, `memory.events` and `memory.swap.current`, on the stats thread in the
same round as the stats (three small sysfs reads per container). The directory is
`/sys/fs/cgroup/system.slice/docker-<id>.scope/` (systemd cgroup driver) or
`/sys/fs/cgroup/docker/<id>/` (cgroupfs driver); only a hex container id from the daemon's own
list goes into the path. The files are world-readable and the unit's `ProtectControlGroups=yes`
keeps `/sys/fs/cgroup` readable (read-only), so this needs no privilege and no Engine API call
beyond the four GETs. Registration follows the files: `Memory pressure %` once `memory.pressure`
can be read (a kernel with PSI); `Memory limit hits per hour` once `memory.events` can be read
**and** the service has a memory limit; `Swap used` once some container of the service has had
swap in use — remembered in the state file, so it registers again after a probe restart and then
reports 0 too, while a host that never swaps gets no node. A container without a cgroup v2
directory — **cgroup v1, Docker Desktop (WSL2 is cgroup v1), rootless Docker** — gets `Own memory`
only (from the stats), with one INFO line per container naming the missing directory.

**Disk written per hour — who wears the disk.** The disks' `Average disk write speed` says how
much a disk is written, not by whom; this sensor splits it by Compose service. Each stats sample
(one a minute by default) adds a container's write-counter delta to the service's current clock
hour; the hour is posted on the first tick after it ends, and the delta of the sample that spans
the boundary counts in the new hour — so up to about one sample period (60 s by default) of an
hour's writes lands in the next one. The running hour and each container's last counter live in the state
file (written at most every 5 minutes, at every posted hour and on stop), so a probe restart
continues the hour — and the writes made while the probe was down count too, when the container
and its counter survived and the hour did not change. A gap longer than three sample periods
(3 min by default) that crosses an hour boundary cannot be split between the two hours and is
dropped. The hour that has just ended is posted on the first tick after it — also when that tick is the first after a restart, since its bytes were measured;
an hour older than that (the probe was not running at the next boundary) is dropped, with an INFO
line. An hour is posted once: a clock stepped back a little into the hour just posted (at most three
sample periods, 3 min by default — an NTP step across the boundary) does not reopen it — the running
hour keeps counting, the writes made meanwhile included (#1489). A larger step back (a VM restore, a
badly set clock corrected) resets the running hour, as any step back past it does, and the hour
just posted is still never posted a second time. A skip that discards measured bytes (a clock that went backwards, a gap
across an hour) is logged once. A write through a stacked device (LVM, dm-crypt, md) is
accounted by the kernel on that device and again on the disk under it; the probe resolves the
stack in `/sys/dev/block/*/slaves` and leaves the stacked device out whenever a disk under it is
listed too. The sensor therefore reports **physical** writes: through LVM or dm-crypt a write
counts once, on the disk; through a mirror (md RAID1/10) **once per member disk**, because each
member really is written (the wear this sensor is for). A container restarted with the same id —
also while the probe was down — is recognised by its new `State.StartedAt` and only sets a
baseline (logged once), since its counter began again from 0. A host that does not account block
I/O per container reports no counter and gets no sensor: Docker Desktop (WSL2) answers an empty
list for every container. On a host that does — some container has listed a write counter since
the probe started — a running container that has not written yet (`io.stat` lists a device only
after the cgroup's first I/O on it, so a freshly created container answers `[]`) has written 0:
it is sampled as a counter of 0, so its idle hours are posted as `0` like those of a neighbour
whose list says `write 0`, not left as gaps (#1574), and its first write counts in full. A
container that is not running (`null`) is never 0. An empty list never replaces a real counter
of the same start (a removed device or a transient read must not turn the container's whole
history into one delta); a restart the state poll has reported starts again from 0. The host is
learned anew at each probe start: an idle container read before any container with a counter is
sampled from the next stats round on.

**Registration.** Before the collector starts, the source lists the daemon once and registers
every service it finds (and every service remembered as recently removed), so they ride the Start
registration with their alerts. A service that appears later is registered at runtime: the
collector (0.9.1) posts a sensor created while it runs at its next dispatch cycle, and an alert
attached right after the create call rides that registration.

Behavior at the edges:

- **Identity** is the Compose `(project, service)` from the container labels — stable across
  recreate and upgrade. Segments keep `[A-Za-z0-9_-]`, anything else becomes `_`; two names that
  normalize alike are told apart by a six-hex-digit FNV hash suffix on the newcomer (a name that
  needed no normalization keeps the plain segment). Assigned nodes never move: each service's node
  is remembered in the state file and re-adopted after a restart.
- **Unlabelled containers** (`docker run`): skipped with one log line per container while
  `probe.docker.composeOnly` is `true` (default); with `false` they appear as `Docker/_standalone/<name>`.
  **One-off containers** (`docker compose run`, `com.docker.compose.oneoff=True`) are never counted
  as replicas of their service — a leftover exited one would otherwise pin it at `Stopped`.
- **Excluded services** (`probe.docker.exclude`, owner decision): a service matching a
  `project/service` pattern (`*` matches within one segment, never across `/`) is not monitored —
  no sensors, one INFO line (`<project>/<service>: excluded by probe.docker.exclude, not
  monitored`). A service the state remembers that is now excluded is dropped from the state at
  start (no `Stopped`, no alert). Only an exclude list: whatever is not excluded is monitored.
- **Completed one-shot jobs** (owner decision): a Compose service whose containers have all exited
  with code 0 under restart policy `no` (demo's `lumina-ci/ci-image`, an image build) is a job
  that finished, not a service that stopped — no sensors, one INFO line
  (`<project>/<service>: completed job (exit 0, no restart policy), not monitored`), no config
  knob. Once such a service has a running container it is a service from then on (remembered in
  the state like any other), so its next exit is a real `Stopped`. A non-zero exit, or exit 0 under
  any other restart policy, is `Stopped` as before. An exited container whose inspect failed
  leaves the decision to the next poll.
- **Replicas:** CPU and memory usage are summed (the memory limit sum is capped at the host's
  memory); status and health are worst-of (Stopped < StartPending < Paused < Running; unhealthy <
  starting < healthy); restart counts are summed.
- **CPU is never posted as 0 for lack of data:** a container's first sample, a counter that went
  backwards, a new container id and an interval outside ½…3× the sample period (30 s…3 min by
  default) are skipped. A service with any skipped replica skips that sample, so a new or
  recreated container's first CPU value comes one sample period (a minute) after it is first seen.
- **An unreachable daemon** is logged once (an info line when there is no socket at all, an error
  with a hint on `EACCES`), retried with a backoff doubling from the sample period up to 60 s — at
  the 60 s default simply on every tick — and resumed silently;
  nothing is posted meanwhile. A failed or timed-out inspect or stats call skips that service's
  values (logged once per container) without touching the other services, and never posts a
  guess. A panic in a tick is caught and logged.
- **State** (restart baselines, last posted restart count, OOM latches, last-seen times, nodes,
  the running `Disk written per hour` and `Memory limit hits per hour` accumulators, whether a
  service has used swap) is one JSON file,
  `$STATE_DIRECTORY/docker-state.json` (`/var/lib/hsm-linux-probe`), written atomically only when
  something changed (at most hourly for last-seen; at most every 5 minutes, at each posted hour and
  on stop for the write accumulator). A missing or corrupt file means a fresh start, logged once.

**Engine API client.** A ~250-line HTTP/1.1 `GET` client over `std::os::unix::net::UnixStream`
(`docker/http.rs`) with `Content-Length`, chunked and close-delimited bodies, a 1.5 s deadline per
call covering the connect too (under the 2 s stop wait of the source threads) and a 4 MiB body cap — not the `curl` crate: the socket is local plaintext HTTP, and `curl-sys`
silently compiles its bundled libcurl when pkg-config misses the system one (two libcurls in one
process) and drags `libz-sys`/`openssl-sys` into the link line. The probe still links exactly one
libcurl, the collector's. The client can only build four requests, all `GET`: `/version`,
`/v1.45/containers/json?all=true`, `/v1.45/containers/{id}/json`,
`/v1.45/containers/{id}/stats?stream=false&one-shot=true` (container ids must be hex). The version
is pinned in the path — 1.45, the fixtures' — and negotiated down to a daemon's own (≥ 1.41, for
one-shot stats) or up to its `MinAPIVersion`.

**Socket access.** The socket (`srw-rw---- root:docker`) is root-equivalent; the probe restricts
itself to the four read-only GETs above by construction and review, not by the kernel. The unit
does **not** name the group (`SupplementaryGroups=docker` stops a unit from starting on a host
without that group); the package's postinst runs `/usr/lib/hsm-linux-probe/docker-access.sh
install`, which writes the drop-in `/etc/systemd/system/hsm-linux-probe.service.d/docker.conf` only
when `getent group docker` succeeds (and removes a stale one otherwise) — on a fresh install and on
the upgrade from before 0.3.0 only, so an operator who removed it keeps it removed across upgrades;
postrm removes it on remove/purge. After installing Docker on a host that
already runs the probe: `sudo /usr/lib/hsm-linux-probe/docker-access.sh install && sudo systemctl
daemon-reload && sudo systemctl restart hsm-linux-probe`.

**Tests** run on captures from demo-server (Docker 26.1.5, API 1.45, 12 containers in 6 Compose
projects) under `hsm-linux-probe/fixtures/docker/`: the listing, the inspects (trimmed to the
fields the probe reads — `Config.Env` and mounts dropped), two stats rounds 5.3 s apart, and three
raw HTTP responses (chunked, `Content-Length`, 404) byte for byte. The cgroup v2 memory files of the
same containers at the two rounds (`demo/cgroup-t0/`, `demo/cgroup-t1/`, one directory per container
id, the real files' format) cover a service that swaps and hits its limit, one whose process is
OOM-killed while it keeps running, one without PSI, one without any cgroup directory (the cgroup v1
shape) and the cgroupfs driver's layout.

### Top CPU processes (#1479)

The Windows agents' sensor family on Linux: `.computer/Top CPU processes/<name>`, one Double
sensor per busy process name. **Off unless the top-level `topCpu` block enables it**, exactly like
HsmAgent; the server's Configuration → Agent → "Report top processes by CPU" writes that block into
the downloaded probe bundle as it does for the agent's.

**Placement.** Probe-only by the owner's rule for this epic (new Linux sources live in the probe;
moving one into the shared catalog is a later, separate step). That move would have to mirror a
managed Unix implementation over the same `/proc` source (root `CLAUDE.md` rule #10) with a
conformance scenario (rule #9). It does not break [the one rule](#the-one-rule-that-shapes-everything-here):
the collector's top-CPU source is Windows-only (`hsm_collector_enable_top_cpu_sensors` refuses other
platforms), so on Linux there is no collector sensor to host — only its wire shape to match.

**Indistinguishable from Windows on the wire**, so alert templates written for the agents apply
unchanged — every value is copied from `cpu_top.cpp`/`RunTopCpuLoop` (HsmAgent) and
`WindowsTopCpuMonitor.cs`, which agree:

| | |
|---|---|
| Path | `.computer/Top CPU processes/<name>` (computer sensor: `<ComputerName>/.computer/…` on Windows, the product root here) |
| Type · unit | Double (instant) · `Percents` (100) |
| TTL | 5 min — a name that stops being posted turns to Timeout |
| Options | `EnableGrafana` true; no statistics, no alert, `KeepHistory` left to the server default |
| Description | `Top **10** CPU consumers by % of machine CPU` + a path line (below) |
| Value | % of the **whole host** (all cores = 100 %, like Total CPU), summed over every process of the name |
| Rule | every `periodMs` (1 min): names at or above `minPercent` (1 %), the busiest `count` (10), ties by name; the first period only takes the baseline |
| Name cap | at most `max(count × 8, 64)` distinct names ever get a sensor (the server has no sensor delete); then one WARN line, the tracked names keep reporting |

One registration field differs: Windows sends `DisplayUnit: null`, and an instant sensor created
through the C ABI always sends `0`. The server reads `DisplayUnit` only for Rate sensors.

**Source.** `/proc/stat` (the aggregate `cpu` line without `guest`/`guest_nice`, the collector's
Total CPU total) and, for every numeric entry of `/proc`, `/proc/<pid>/stat`: `utime + stime`
(the whole thread group) over the interval, divided by the host's total over the same interval.
Nothing outside `/proc` is read, and no root is needed. The stat line is split at the **last** `)`
(a process may name itself `a) b (c`). A process is `(pid, starttime)`: a reused pid is never
credited with its predecessor's time; a process that started or exited during the interval
contributes nothing; a `/proc/<pid>` that vanishes while being read is skipped silently. An
unreadable `/proc/stat` is logged once until it recovers and posts nothing.

**Names.** Field 2 of the stat line, which the kernel renders with the same function as
`/proc/<pid>/comm` (one read per process instead of two): `task->comm`, **at most 15 bytes** —
longer executable names arrive truncated (`systemd-journald` → `systemd-journal`). Normalized to
the characters the server's alert-template wildcard `*` matches (ASCII letters and digits, space,
`. _ # , % $ - &`), anything else → `_` (`/`, the path separator, included), then trimmed; an empty
result gets no sensor. **Kernel threads** (`PF_KTHREAD`) are named by the part before their first
`/`, so the per-CPU/per-device instances are one sensor, summed like several `chrome.exe`:
`kworker/3:1-events` → `kworker`, `ksoftirqd/0` → `ksoftirqd`, `irq/42-nvme0q1` → `irq`. Processes
with the same name are summed (Windows rule), also when two names normalize to the same one.

**Full names (#1573, probe 0.10.0).** Only a `comm` of **exactly 15 bytes** can have been cut, and
only such a one is looked at again: its full name is the first of these that **extends** it — the
candidate's basename is longer and starts with the 15 bytes (the kernel's `comm` is the first 15
bytes of the executed file's basename, so anything else names another file) — and is no
interpreter. The comparison is on bytes: a cut that splits a multibyte character reaches the probe
as U+FFFD (the stat line is decoded lossily), still matches the full name it was cut from, and is
never itself taken for an extended name; a candidate that is not valid UTF-8, or whose basename is
longer than `NAME_MAX` (255 bytes — no real file name is; an argv[0] can be anything a local user
makes up), is never used:

1. the name the top disk I/O helper wrote for the same `(pid, starttime)` (when `topDiskIo` is
   on; the helper reads the `exe` link), so both families name a process alike;
2. the `exe` link's basename (` (deleted)` dropped) — readable here only for the probe's own
   processes;
3. the basename of **argv[0]**, absolute **or relative** (`./valheim_server.x86_64` →
   `valheim_server.x86_64`), read under the same rule as the path line below: only argv[0], cut at
   the first NUL and whitespace, at most 4 KiB of `cmdline`; **the arguments are never read** —
   they can carry secrets.

An interpreter (`bash`, `sh`, `dash`, `python*`, `perl*`, `ruby*`, `php*`, `node`, `pwsh`, `java`,
… — `hsm_linux_probe_io::procstat::is_interpreter`) never names a process: a script it runs has its
own name in argv[1], which is never read. So a script whose name is longer than 15 bytes keeps its
cut `comm` (`valheim-world-backup` stays `valheim-world-b`: the kernel's `exe` and argv[0] are the
interpreter), and so does a process whose `comm` is not the start of its executable's or argv[0]'s
basename (one that named itself with `prctl(PR_SET_NAME)`, or a symlink with another name). A
process is resolved **once**, at its first busy sample, and keeps that name for its life: the
helper's snapshot appearing, changing or going later never renames it.

**A full name is a new sensor path:** after the upgrade to 0.10.0, `valheim_server.` reports as
`.computer/Top CPU processes/valheim_server.x86_64` (and `systemd-journal` as `systemd-journald`),
and the old sensor stops being posted (it turns to Timeout after 5 minutes; delete it on the server
if you no longer want it). The probe logs each such change **once per name and run** at INFO:
`process name 'valheim_server.' is now reported as 'valheim_server.x86_64' …`.

**Path line** of the description, set once when the name's sensor is created, for the name's
busiest process:

* its executable, `readlink /proc/<pid>/exe`;
* for another user's process — most of them: the unprivileged probe may not read that link — its
  **argv[0]** from the world-readable `/proc/<pid>/cmdline`, **only when it is an absolute path**
  (`/usr/local/bin/node`), so a 15-byte `node`/`java`/`python3` still says what it is. Only
  argv[0] is ever used, never the arguments (they can carry secrets): it is cut at the first NUL
  and at the first whitespace, since a process that rewrites its title may join its arguments
  with spaces (the cost: a path containing a space is shown up to it). At most 4 KiB of `cmdline`
  is read;
* `_(another user's process - path unavailable)_` when argv[0] is relative (`python3`), rewritten
  (`postgres: checkpointer`), empty (a zombie) or unreadable;
* `_(system process - path unavailable)_` for a kernel thread (the Windows wording);
* nothing when the process exited first.

Control characters and backticks are removed and a path is capped at 256 characters.

**Visibility — the drop-in.** The unit mounts `/proc` with `ProtectProc=invisible`, which hides
every process but the probe's own. With `topCpu` on, lift it for this unit only:

```ini
# /etc/systemd/system/hsm-linux-probe.service.d/top-cpu.conf
[Service]
ProtectProc=default
```

then `sudo systemctl daemon-reload && sudo systemctl restart hsm-linux-probe`. The server bundle's
`install.sh` writes exactly this file when the config it leaves on the host — its own, or an
existing one it kept — enables `topCpu`, and removes it when that config does not; a bundle with
the switch on over a kept config without the block writes nothing and prints a WARNING naming
`install.sh --force-config`. `uninstall.sh` and the package's `postrm` (remove/purge) delete it. Without it — or on any
host that mounts `/proc` with `hidepid` — the source still runs and says so in one INFO line at
start (`/proc is mounted with hidepid=invisible …`); the start log also states how many processes
the baseline saw.

**Cost:** one record per minute per posted name — ≈ 1 440 records/day for each process that stays
at or above 1 % of the host, nothing for the others; at most ≈ 14 400/day with `count` 10. A scan
is one read of `/proc/stat` plus one small read per process per minute.

### Network (#1711)

The Windows hosts' `.computer/Network/…` sensors on the same paths (the three TCP counters and the
per-interface speed bars), plus Linux-only link health and Wi-Fi signal (`probe_only/network/`).
**On unless `probe.network.enabled` is `false`.**

**Placement.** Probe-only acquisition, by the owner's rule for this epic (as for top CPU): the
collector reads these counters only on Windows (PDH, `GetIfTable2`) and the managed collector has
none on Unix. Root rule #10 binds one sensor path to one acquisition mechanism *per OS* (the two
collectors on the same OS); across OSes the meaning carries over: both sides read the RFC 1213
counters. Linux keeps one TCP MIB for IPv4 and IPv6 (`/proc/net/snmp6` has no TCP row), so
`/proc/net/snmp` already holds the sum Windows adds up from `\TCPv4` and `\TCPv6`. A managed Unix
implementation, if ever written, must read the same files.

**The TCP sensors are the collector's catalog rows**, the one exception to "never in the shared
catalog". The probe registers them through `hsm_collector_add_default_sensor`
(`Collector::network_counter_sensor`), so their registration is the Windows one byte for byte,
and it only posts the values. On Linux no metric source binds these rows, so nothing else feeds
them. That keeps [the one rule](#the-one-rule-that-shapes-everything-here): the collector has the
sensor but no Linux acquisition for it.

| Path (`.computer/Network/…`) | Type · unit | Period | TTL | Windows source | Linux source | Records/day |
|---|---|---|---|---|---|---|
| `Connections Established Count` | Int | every 60 s | 5 min | PDH `Connections Established` | `/proc/net/snmp` `Tcp: CurrEstab` | 1 440 |
| `Connection Failures Count` | Int | every 60 s, **only when non-zero** | never | PDH `Connection Failures`, delta | `Tcp: AttemptFails`, delta | ≤ 1 440 |
| `Connections Reset Count` | Int | every 60 s, **only when non-zero** | never | PDH `Connections Reset`, delta | `Tcp: EstabResets`, delta | ≤ 1 440 |
| `<iface>/Received MB,sec`, `<iface>/Sent MB,sec` | DoubleBar · `MBytes_sec` (1 MB = 1024² B), EMA | a sample every 10 s into a 1-min bar | 5 min | `GetIfTable2` octets | `/proc/net/dev` octets | 1 440 per busy direction |

All of them have KeepHistory 90 days and Grafana on, and none has an alert.

**Deltas** follow the managed `ConnectionsDifferenceSensor`:
- The first read is the baseline, and nothing is posted for a minute in which the counter did not move. That is why these two have TTL "never". `Connections Established Count` comes from the same file every minute, so it goes to Timeout when the source stops.
- A counter that went down becomes the new baseline.
- A failed read keeps the baseline, so the next good read posts what accumulated.

**Speed** follows `RunNetworkSpeedLoop`:
- A direction gets a sensor the first time it moves at least 0.005 MB/s (the smallest value that does not show as 0.00), and slower trickle is not posted.
- An interface seen for the first time, or one whose counter went down, gives no value for that interval.
- A failed read drops the baseline, so no spike is computed over the gap.
- Each sensor's description names its interface.

Two differences from Windows, both because a custom bar created through the C ABI cannot express them:
- The probe posts a bar when it closes; Windows also posts the open bar every 15 s. The stored minute is the same.
- The probe registers `Alerts: null`; Windows sends `[]`. Both mean no alert.

**Interfaces.** Windows reports every Up, non-loopback interface except NDIS filter modules. Here,
by default, only **physical** ones (those with `/sys/class/net/<if>/device`): `wlp3s0`, `enp2s0`, a
USB adapter. That leaves out loopback, `docker0`, `br-…`, `veth…`, tunnels and bonds. A Docker
host's `veth` pairs get a new name every time a container is recreated, and each name would leave a
sensor behind to time out. `probe.network.interfaces` (name patterns, `*` = any run of
characters) replaces that rule, for example `["wlp*", "br0"]`. Loopback is never reported. At most
32 interfaces get sensors; the next ones are logged once at WARN. Names are the kernel's
(`wlp3s0`), not the Windows aliases (`Wi-Fi`), so a template written for one interface name
matches with `*`.

**Link health and Wi-Fi signal (Linux only, no Windows counterpart).** Per reported interface
(the same interface rule and cap, counted per source), so the tree shows *when* the network
stalled and whether the radio was the cause:

| Path (`.computer/Network/<iface>/…`) | Type · unit | Posted | TTL | Source |
|---|---|---|---|---|
| `Link up` | Bool, AggregateData | checked every 10 s; posted on change and every 5 min | 15 min | `/sys/class/net/<if>/operstate` (`up`; `unknown` → `carrier`) |
| `Carrier changes` | Int · Count | per minute, **only when non-zero** | none | `/sys/class/net/<if>/carrier_changes`, delta |
| `Errors` | Int · Count | per minute, **only when non-zero** | none | `/proc/net/dev` rx + tx `errs`, delta |
| `Drops` | Int · Count | per minute, **only when non-zero** | none | `/proc/net/dev` rx + tx `drop`, delta |
| `Signal dBm` | DoubleBar | a sample every 10 s into a 1-min bar | none | `/proc/net/wireless` `level` (dBm only) |

All have KeepHistory 90 days and Grafana on, and none has an alert.

- `Link up` is created the first time the interface is seen up, so an Ethernet port that never
  had a cable gets no sensor that is false forever. For Wi-Fi, `dormant` (not associated) is down.
  An interface that leaves `/proc/net/dev` (a USB adapter unplugged) is posted as down once and
  then left to its TTL, so a deleted bridge or VPN device times out instead of staying "down".
  A drop shorter than 10 s is missed by `Link up` but counted by `Carrier changes` (a drop counts 2).
- The three counters follow the TCP delta rule above, with a 1-minute window: the window's whole
  movement is posted once, at its end. Their sensors are created on the first non-zero minute and
  have no TTL of their own, like the Docker `Restart count`.
- The Wi-Fi bar exists only for interfaces in `/proc/net/wireless`, which lists one only while it
  is associated: a disconnected minute has no value, and `Link up` says why (so it has no TTL). A
  value the driver did not mark updated (no `.` after it) is skipped, and so is a level that is
  not in dBm.
- **Not reported:** the `link` quality column (owner's decision, #1731). On cfg80211 drivers it is
  the signal plus 110, clamped to 0–70, so it would repeat `Signal dBm`. A `Link quality` sensor
  that an earlier 0.11.0 test build registered stays on the server with its last value; the probe
  cannot delete sensors, so delete it by hand.
- **Not reported:** the access point (BSSID), channel and channel width. Only nl80211 (generic
  netlink) has them, and by the owner's decision in #1711 the probe adds no netlink dependency.
  A kernel without `/proc/net/wireless` (cloud kernels) is fine on a host without Wi-Fi; with a
  reported Wi-Fi interface it is logged once.

**Reachability (opt-in: `probe.network.reachability.enabled`, off by default).** Every 5 s the
probe times a TCP connect (the standard library's `connect_timeout`, 1.5 s; both targets at once,
so a sample stays inside the probe's 2 s stop wait) to the default gateway on `gatewayPort`
(`53`) and to `internet` (`1.1.1.1:443`). No ICMP: a ping socket needs a capability the unit does
not have.

| Path (`.computer/Network/Reachability/<Gateway\|Internet>/…`) | Type · unit | Posted | TTL |
|---|---|---|---|
| `Connect time ms` | DoubleBar · `Milliseconds` | the successful connects, 1-min bar | none |
| `Connect failures` | Int · Count | every minute, 0 included (of about 12 attempts) | 5 min |

- For the **gateway** a refused connect is an answer (the router sent a reset), so it does not
  need to listen on the port; its round trip is in the bar. For the **internet** target a refusal
  is a failure: it is expected to listen, and a refusal there comes from a local firewall rule or a
  router on the way.
- A **failure** is a timeout or any other error (network unreachable), and for the gateway also
  "no default route". Each failure episode is logged once at WARN with its reason.
- The gateway is the lowest-metric IPv4 default route in `/proc/net/route`, read on every attempt,
  so a changed network is followed. A default route without a gateway (PPP, a VPN tunnel) and an
  unreadable route file skip the gateway attempt (logged once, not counted). IPv6-only hosts are
  not supported.
- The time bars have no TTL: while every attempt fails they get no value, and `Connect failures`
  shows it. A minute in which a target was not tried at all (the gateway behind a point-to-point
  route or an unreadable route file) posts no `Connect failures`, so its TTL shows the gap
  instead of a healthy 0. Registered before Start, so the set is pinned (`REACHABILITY_SET`).
- `internet` must be a remote `ip:port` (IPv6 as `[addr]:port`; not port 0, loopback or
  unspecified): a host name would time the resolver too. Checked only when reachability is on.


**Cost:** one read of `/proc/net/snmp` a minute; `/proc/net/dev` twice and `/proc/net/wireless`
once every 10 s, plus two small sysfs files per reported interface; with reachability on, two
TCP connects and one read of `/proc/net/route` every 5 s. All from the probe's own network
namespace (the unit has no `PrivateNetwork`, so it is the host's).

### Advanced, opt-in (not advertised)

The sensors below are **off by default**, need a **root helper** (`hsm-linux-probe-io`) next to the
probe, and are enabled **only by hand-editing `/etc/hsm-linux-probe/config.json`** — the shipped
skeleton, the server UI and the server bundle do not show them. This section is still their
canonical documentation.

#### Top disk I/O processes (#1547)

Which **process** writes and reads the disks the most — now, and over a day. The disk sensors
report a whole disk (`Average disk write speed on <name> disk`, `Written per day on <name> disk`)
and Docker reports per container; these four families report per process name. **Off unless the
top-level `topDiskIo` block enables it** (not under `probe`, like `topCpu`); the server has no
switch for it — enable it in the host's config (RUNBOOK "Advanced").

| Sensor | Type · unit | Posted |
|---|---|---|
| `.computer/Top disk writers/<name>` | Double · `MBytes_sec` (1 MB = 1024² bytes, as the disk speed sensors) | every `periodMs` (60 s): the names at or above `minBytesPerSec` (1 MiB/s), the fastest `count` (10), ties by name |
| `.computer/Top disk readers/<name>` | the same | the same snapshots, for the bytes read |
| `.computer/Written per day by process/<name>` | Double · GB (decimal, 10⁹ bytes, three decimals) | once a day, in its last 30 s: the top `count` names by the day's total |
| `.computer/Read per day by process/<name>` | the same | posted with it |

The speeds carry a 5-minute TTL (or three periods, when longer) and `EnableGrafana`, and a name
that drops out of the top is simply not posted (as top CPU: it turns to Timeout); the per-day
sensors carry 26 h, so a missing day shows. No alerts, no statistics. Every sensor registers at
runtime, when its name first makes a top; at most `max(count × 8, 64)` names per family ever get
one (then one WARN line; the tracked ones keep reporting). Probe-only: per-process I/O is not in
the shared default-sensor catalog, so there is no Windows counterpart, no wire contract to copy
and no conformance scenario (root `CLAUDE.md` rules #9/#10 concern shared sensors).

**Two processes — the probe stays unprivileged.** Another user's `/proc/<pid>/io` is a `0400` file
owned by that user, and the kernel also checks `ptrace_may_access(PTRACE_MODE_READ_FSCREDS)` before
answering: reading it needs `CAP_DAC_READ_SEARCH` **and** `CAP_SYS_PTRACE` — measured in a
systemd-booted `debian:13` container (2026-10-13): with either alone 10 of 11 processes read
`EACCES`, with both all 11. A process holding both can also read the **whole host filesystem and
every container's** through `/proc/<pid>/root` (PID 1's mount namespace has no `ProtectHome=` or
`PrivateTmp=`), other processes' `environ`, open files and memory — no unit setting contains that.
So the probe never holds them. A separate root-run helper does, and it is the **only privileged
piece**:

* **`hsm-linux-probe-io`** (crate `hsm-linux-probe-io`, unit `hsm-linux-probe-io.service`, shipped
  in the same `.deb`, **disabled**) reads `topDiskIo.enabled`/`periodMs` from
  `/etc/hsm-linux-probe/config.json` (it exits 0 when the block is off), and every `periodMs` —
  plus once in the day's last 30 seconds (a `final` scan) — reads `/proc/<pid>/stat` and
  `/proc/<pid>/io` of every process, the `/proc/<pid>/task/<tid>/io` of its threads (the reaped
  part, below) and, for a 15-byte `comm` only, the `/proc/<pid>/exe` link (its full name), and
  replaces **`/run/hsm-linux-probe-io/snapshot`** atomically
  (temp file + rename). Nothing else: no network (`PrivateNetwork=yes`,
  `RestrictAddressFamilies=none`), no other file, no other program. Its unit: `User=root`,
  `Group=hsm-probe`, `RuntimeDirectory=hsm-linux-probe-io` (0750) and `UMask=0027` — the snapshot is
  `0640 root:hsm-probe` —, `CapabilityBoundingSet=CAP_DAC_READ_SEARCH CAP_SYS_PTRACE` and nothing
  else, `NoNewPrivileges`, `ProtectSystem=strict`, `ProtectHome`, `PrivateTmp`, `PrivateDevices`,
  `ProtectProc=default` (it must see every pid), `MemoryDenyWriteExecute`, `SystemCallFilter=
  @system-service` minus `open_by_handle_at process_vm_readv process_vm_writev ptrace @privileged
  @resources`, `MemoryMax=16M`, `TasksMax=4`.
* **the probe** keeps `CapabilityBoundingSet=` empty and its `ProtectProc=invisible`, and reads the
  snapshot as a member of `hsm-probe`.

The snapshot format (**version 2**, helper 0.10.0): a header `hsm-linux-probe-io 2 seq=<n>
mono_ns=<CLOCK_MONOTONIC ns> wall_ms=<Unix ms> kind=regular|final`, then one line per process `pid
start_ticks ppid kernel_thread sigchld_ignored read_bytes write_bytes reaped_read reaped_write
cminflt name`:

* `read_bytes write_bytes` — `/proc/<pid>/io`; `-` when unreadable;
* `reaped_read reaped_write` — the part of them that **exited threads and reaped children** added
  (the kernel's `signal->ioac`): `io` minus the sum of the live threads' `task/<tid>/io` (a thread
  that exits between the listing and its read is skipped), never below 0; `-` when unknown (a
  kernel thread, a thread `io` refused);
* `cminflt` — stat field 11, the minor faults of the reaped children: it grows with every reap
  (the kernel adds a child's faults and counters in one step) and not when a thread exits. A
  process with a reaped part has its stat read **again after** its `io`, so the value is at least
  as new as the counters (gone by then, it counts as vanished, like one whose `io` is gone);
* `name` — `comm`, or for a 15-byte `comm` the `exe` link's basename when it extends it (the rule
  of [Top CPU's full names](#top-cpu-processes-1479)) — last and percent-escaped (bytes outside
  `!`..`~`, and `%`, as `%XX`), so a name holding spaces or newlines cannot break a line.

`kernel_thread` is `PF_KTHREAD`; `sigchld_ignored` is bit 16 of the stat line's ignored-signal mask
(field 33, `sigignore`; not field 34, `sigcatch`: a shell or a Go program catches `SIGCHLD`, which is no autoreap).
**Version 1** (helper 0.9.x: `pid start_ticks ppid kernel_thread sigchld_ignored read_bytes
write_bytes comm`) is still read — reaped part unknown, `cminflt` 0, the plain `comm` — so the probe
keeps working whatever order the two are restarted in (below). A 0.9.x probe rejects version 2.

**Upgrade to 0.10.0.** Both binaries come in the one package, and the package's `postinst`
restarts a running helper (`systemctl try-restart hsm-linux-probe-io`) as well as a probe its
`prerm` stopped, so after the upgrade both run 0.10.0 (re-running the bundle's `install.sh` with the
block on enables and restarts the helper as well). Until the helper's first new scan the probe
may read the old helper's last version-1 snapshot (accepted, no attribution split); the first
interval across the switch is not split either (both ends need a reaped part). A helper that is
enabled but **stopped** is not started by the upgrade, and its old snapshot stays until it ages out
(the usual outage WARN). A **rollback** to 0.9.x restarts the helper too, so the old probe gets a
version-1 snapshot again within one period. Expect new sensor names (full names, `children of …`)
and the old ones going to Timeout (README sections above and below).

**Enable / disable.** The server bundle's `install.sh` enables and (re)starts the helper when the
config it leaves on the host enables the **top-level** `topDiskIo` block (the same top-level-only
check as for `topCpu`; a block nested under `probe` is ignored by the probe, the helper and the
check alike), and stops and disables it otherwise; `uninstall.sh` and the package's `prerm`
(remove) disable it; an upgrade restarts a running one (`postinst`: `try-restart`). By hand:
`sudo systemctl enable --now hsm-linux-probe-io` / `sudo systemctl disable --now
hsm-linux-probe-io`. After changing `periodMs`, restart the helper and the probe.

**Source.** The process table as top CPU reads it (the helper uses the same stat parser and
`read_processes`, in ascending pid order; one `/proc/<pid>/stat` per process: name, parent, start
time, flags, ignored signals) and each process's `/proc/<pid>/io` — its **`write_bytes` /
`read_bytes`**, the bytes the process caused to be sent to or fetched from the block layer, not
`wchar`/`rchar` (every `write(2)`/`read(2)`, sockets and page-cache hits included). `write_bytes`
is charged when the process dirties a page, so data the kernel flushes later still counts for the
writer; `cancelled_write_bytes` (dirty pages truncated before reaching a disk — a temp file
deleted at once) is **not** subtracted, as `iotop` and `pidstat -d` do not either. Nothing outside
`/proc` is read: a sleeping disk is never asked.

**Names and deltas** are top CPU's: the same `comm`-based name rule (normalized to the
template-wildcard characters, kernel threads by kind: `kworker`, `jbd2`; a 15-byte `comm` extended
to the executable's full name — here by the helper, from the `exe` link, so `valheim_server.`
reports as `valheim_server.x86_64`; see top CPU's [full names](#top-cpu-processes-1479) for the
rule, the cases that keep the cut name and the one-time "renamed" log line), processes of one name
summed, a process is `(pid, starttime)` — a reused pid never inherits its predecessor's counters —
and the first snapshot after the probe's start only takes the baseline. One difference, so the
daily totals miss nothing: a process that **started since the previous snapshot** (younger than
every process it held) is credited with its whole counters (the kernel starts a new task's at 0),
where top CPU skips its first interval; one the previous snapshot merely missed gets a baseline. A
process whose counters are unknown in a snapshot keeps its previous ones. A counter going backwards
is skipped with a debug line. The description of a speed sensor names the busiest process's
executable with top CPU's path line, as far as the unprivileged probe can see the process (with its
`ProtectProc=invisible`, usually not: then there is no path line).

**Reaped children.** The kernel adds a reaped child's whole counters to its parent's
(`wait_task_zombie`), so when a measured process exits, its reaper's counter jumps by the child's
whole-life total — `tar` writing 100 GB for an hour would reappear as 100 GB under `bash`, `cron`,
`systemd` or `containerd-shim`. The probe therefore subtracts, from the reaper's delta, what the
previous snapshot had already credited to each vanished process. The reaper is the vanished
process's parent at the previous snapshot when that parent is still alive; when the parent vanished
too (a job tree `cron → sh → tar` exiting at once), the walk goes up the previous snapshot's parents
to the first one still alive (`hsm_linux_probe_io::scan::receiver`, shared by both). The helper makes
this race-free: the kernel adds the child's counters to the reaper **before** `release_task` removes
the pid from `/proc`, so a process missing from a scan is already in its reaper's counter; after
each scan the helper reads the `io` (with its reaped part and `cminflt`) of every receiver of a
vanished process **again**, whatever order the scan read them in (a parent with a higher pid than
its child after a pid wrap included); and a process whose `stat` was read but whose `io` is gone
when read, or that is gone when its stat is read again after its `io` (reaped in between), counts as
vanished in that scan. A correction that does not fit in the receiver's delta (never below 0) is
tried once more at the next snapshot, then dropped with a debug line.

**Whose name a reap's bytes get (#1572, probe 0.10.0).** What is left of the reaper's jump is still
the exited processes' I/O — the last partial interval of the ones a snapshot saw, and the whole life
of children too short-lived for any scan. Before 0.10.0 it was counted under the reaper, so a night
of backup jobs read as `Top disk writers/systemd` 8.8 MB/s and `Written per day by
process/systemd` 3.4 GB (`docker-init`, `containerd-shim`, `crond` likewise). Now each process's
delta is split, from the snapshot's reaped part and `cminflt`:

* **its children's**: how much its reaped part grew — counted as children's only over an interval
  in which its `cminflt` grew too (a reap happened), since the reaped part also grows when one of
  its own threads exits, and never more than its delta. The take-back above comes out of this part
  first. What is left is credited to the **names of the vanished processes it received** (every
  process a snapshot saw whose reaper walk ends at it — a whole `cron → sh → tar` tree included),
  shared in proportion to what each moved in its last measured interval, or, when none moved
  anything then (seen at one snapshot only), to what each had done itself over its life (its
  counters without its reaped part); when that is nothing too, none of them gets any (an idle
  `sleep` that exited inherits nothing). When it received **no** process a snapshot saw that
  moved anything — only children that lived less than one period — the bytes are credited to
  **`children of <reaper>`**: `children of systemd`, `children of crond`, `children of bash`.
  Never to the reaper's own name. (Parentheses, as in `systemd (children)`, are not among the
  characters the server's template wildcard matches, so the name says it in words.) Speed and
  per-day sensors use the same names;
* **its own**: the rest, under its own name as before.

The shares of vanished processes and the `children of …` names have no live process behind them,
so a speed sensor created for one has no path line. A version-1 snapshot (helper 0.9.x), a kernel
thread or a process whose threads could not be read has no reaped part: its whole delta is its own,
the rule before 0.10.0. The cost on the helper: one `task/<tid>/io` read per thread, a second stat
read for a process with a reaped part, and one `readlink` per 15-byte `comm`.

**Limits** (where a byte can still be counted twice, under-reported or under another name):

* the bytes of a child too short-lived to be scanned at all (a `gzip` run from `cron` within one
  minute) carry no name of their own — the kernel keeps none: they are `children of <reaper>`, or,
  when the same reaper also received a process a snapshot saw in that interval, part of that
  process's share;
* the split between several vanished processes of one reaper is by their last measured interval,
  an estimate: the kernel reports only their sum;
* an interval in which a process both reaped a child and lost a thread counts the thread's
  counters as children's; and a reap that lands while the helper is between the reaper's `io` read
  and its stat read again (a window as long as the walk over the reaper's `task/` threads) is in
  `cminflt` one interval **before** it is in the counters: in the next interval the counters jump
  but `cminflt` no longer grows (unless the reaper reaps again), so those bytes stay with the
  reaper's own name;
* an orphan whose parent died before it, both within one interval, is taken back from its
  grandparent although `init` or a subreaper reaped it: the grandparent is cut by too much (never
  below 0, the rest carried into one more snapshot) and the real reaper shows the orphan's
  whole-life total;
* a reaper that ignores `SIGCHLD` has its children reaped by the kernel without their counters
  (`autoreap`): the snapshot carries that flag and nothing is taken back from it — this also covers
  `kthreadd`, which ignores every signal, for kernel threads. A reaper that sets `SA_NOCLDWAIT`
  instead autoreaps too, but that flag is not visible in `/proc`: its own I/O is cut by its exited
  children's last-read counters.

**Schedule.** The helper owns the cadence; the probe ticks every 5 s and consumes each new snapshot
once. A `regular` snapshot posts the speeds over the interval since the previous regular one (the
helper's monotonic timestamps); a snapshot taken in the day's last 30 seconds (the helper's `final`
one, or a regular one that lands there) posts the day's totals — the window `Written per day on
<disk>` uses. A day post that failed entirely is tried again on the next ticks.

**The day** follows `Written per day on <disk>` (#1498/#1506), on the snapshots' wall times: every
snapshot adds each name's delta since the previous one to the current local day (the host's
timezone); after the day's post, what is moved before midnight counts towards the next day; the
first snapshot, a clock stepped backwards and a gap longer than three periods across midnight add
nothing; a day with no measured interval is not posted (never an invented 0), and a name whose
total rounds to 0.000 GB is left out; a day whose window was missed (a suspended host, a stopped
helper) is never posted late and is logged once at WARN. **Unlike the disk ledger, nothing is
persisted**: a probe restart starts the day afresh, and that day's values say `measured since
HH:MM local time (writes before that are not counted)`. A day keeps at most 4 096 names (one WARN
line per day past that).

**When it goes wrong.** An outage is judged by the age of the last good snapshot (before the first
one, of the probe: the helper gets three periods), not by the file being there at one tick — so a
helper restart is not an outage; the unit keeps its runtime directory across a stop or restart
(`RuntimeDirectoryPreserve=yes`), so the last snapshot stays and simply ages (it lists every process, so `install.sh` with the block off, `uninstall.sh` and the package's `postrm` delete the directory; a reboot does anyway). No fresh snapshot for
three periods — the helper is not enabled, stopped or crashed — is **one WARN line per outage**,
naming `hsm-linux-probe-io.service` and how `install.sh` enables it, with the reason (missing,
unreadable, `… is N s old`); nothing is posted meanwhile; the first fresh snapshot after it is one
INFO line, and the next outage warns again. The helper does not restart on a bad config or bad
arguments (exit 1 or 2, `RestartPreventExitStatus=1 2`); it restarts after anything else. Check `systemctl status hsm-linux-probe-io` and `journalctl -u
hsm-linux-probe-io`, and `ls -l /run/hsm-linux-probe-io/` (the snapshot's age: `head -1` shows its
`wall_ms`). A snapshot with no readable counters at all (a kernel without task I/O accounting, or a
helper stripped of its capabilities — it logs that itself once) is one ERROR until it recovers.

**Cost** (measured on demo-server, 2026-10-13): 203 processes; reading every `/proc/<pid>/io`
costs 2.9 ms of CPU and every `/proc/<pid>/stat` 3.5 ms (Python) — at the 60 s cadence ≈ 0.005 % of
one core, now spent in the helper; the snapshot is ~10 KB on tmpfs (version 2 adds three numbers per
line), read by the probe every 5 s. Since 0.10.0 the helper also reads every thread's
`task/<tid>/io` — one more small read per thread, still procfs only (not re-measured on demo).
The probe today uses 0.2 % CPU / 21 MB RSS. procfs only: no disk access. Records: one per minute
per name in a top — at most `2 × count` × 1 440 ≈ 28 800/day at the defaults, in practice only the
few processes above 1 MiB/s — plus at most `2 × count` per day.

## Product logs: the bundled Vector (#2040)

From 0.15.0 the package carries [Vector](https://vector.dev), which reads the host's log files,
journal and container output and sends them to the product's log store (epic #2034,
[ADR-0026](../../docs/decisions/0026-product-logs-vector-and-victorialogs-set-up-by-hsm.md)). From
0.16.0 the root helper `hsm-linux-probe-logs` configures, runs and watches it and deletes log
files by the delivery-bound retention (below). Nothing runs until an administrator turns product
logs on ([First setup](../../wiki-git/Product-Logs.md#first-setup)):

- **The pinned release, unmodified.** `src/vector/vector.pin` names the version and the SHA-256 of
  its archives; `packaging/fetch-vector.sh` downloads the static `x86_64-unknown-linux-musl` build
  from the Vector release, refuses an archive whose hash differs, and `build-deb.sh` packages its
  binary as `/usr/lib/hsm-linux-probe/vector/vector` (about 157 MB unpacked: it is not stripped)
  with its `LICENSE`, `NOTICE`, `LICENSE-3rdparty.csv` and `licenses/` in
  `/usr/share/doc/hsm-linux-probe/vector/` (MPL-2.0; the copyright file names the source). No new
  `Depends`.
- **Its own unit**, `hsm-vector.service`, installed **disabled** and inert until the probe has written
  `/var/lib/hsm-vector/config/00-base.json`: `vector --config-dir /var/lib/hsm-vector/config
  --config-dir /var/lib/hsm-vector/local --watch-config --threads 2` (`local`, from 0.18.8, is the
  host administrator's own Vector configuration: postinst creates it empty and sets the folder itself
  to root:hsm-vector 0750 on every configure, the probe never writes or deletes in it, refuses it while
  anyone but root could write it, validates it with its own files and reports it as the comment of
  the `Configuration` sensor; remove keeps it, purge deletes it), from 0.16.0 as its own system user `hsm-vector` (not root) with one
  ambient capability, `CAP_DAC_READ_SEARCH` (read every log file and the journal; nothing else in
  the bounding set), so a Vector made to misbehave cannot drive systemd over D-Bus or write outside
  `/var/lib/hsm-vector/data`. It has neither the Docker socket nor the docker group, which is
  root-equivalent (#2208): it reads container logs from Docker's files, and postinst removes on every
  configure the `hsm-vector.service.d/docker.conf` that earlier packages wrote. Because
  the capability reads any file it can reach, the unit starts from an empty read-only root (`TemporaryFileSystem=/:ro`) and binds in only programs, CA
  certificates, name resolution, its configuration and logins (`config/`, `local/` and `shared/` of
  `/var/lib/hsm-vector`, read-only; not the helper's `staging/`, `applied.json` or `deleting.json`),
  its `data/`, and — from the `hsm-vector.service.d/policy.conf` drop-in the policy makes — the
  policy's read folders, the journal (only when `journaldUnits` names a unit) and Docker's folder of
  containers, `/var/lib/docker/containers` (only when `containers` names a prefix). It has
  a PID namespace of its own (`PrivatePIDs=yes`), so no other process, not even one of its own user, is in its `/proc`. The read folders come from a
  view root prepares before each start (`hsm-vector-view.service`, `hsm-linux-probe-logs --prepare-view read`,
  under `/run/hsm-linux-probe-view`): only a folder no other user can replace (no link in its path,
  every folder above it root's and not writable by group or others, a sticky one aside), bound from
  the folder that was checked and mounted `nosymfollow`. **No link inside a log folder is followed**:
  not one a local user plants (to `/root/...`, `/etc/shadow`, `/proc/<pid>/root/...`, the raw
  journal or Vector's own logins), and not an application's own either — a log file that is a link
  is neither shipped nor deleted. A read folder that fails the check is left out and reported (the
  `Configuration` sensor and `--write-unit-drop-ins`). The containers folder comes from the same view,
  checked the same way, as an idmapped bind (Linux 5.14 on ext4 or xfs, 5.15 on btrfs): through it
  Vector can open a container's `*-json.log` files, but not its `config.v2.json` and
  `hostconfig.json`, which hold its environment, and can list no folder. On a kernel or file system
  that cannot do that the folder is bound like a read folder, so Vector could read those files too;
  `journalctl -u hsm-vector-view` says so and why. A folder that is not there when Vector starts
  (Docker installed later) is bound at Vector's next restart. Its state in
  `/var/lib/hsm-vector`. Its own name, binary and directories, so a Vector installed by other means
  keeps running beside it. Upgrade stops and restarts it like the probe (its read positions stay);
  remove deletes its configuration and the log store's login; purge deletes everything.
- **The agent depends on Vector internals** — the checkpoint file and the fingerprint it keys a log
  file by — to decide which files may be deleted. `hsm-linux-probe-logs` reproduces both, and its
  test `tests/bundled_vector.rs` runs the packaged binary over files that cover every fingerprint
  rule and compares. `build-deb.sh` runs it with the binary it is about to package, so a package
  whose Vector the agent does not understand is never built; changing the pin repeats it.

### The product logs helper (0.16.0)

`hsm-linux-probe-logs` (`hsm-linux-probe-logs.service`, root, installed **disabled**) does
everything that needs root, so the probe keeps none of it: the probe runs as `hsm-probe` with no
capability and `MemoryMax=64M`, while `vector validate` alone takes 100–230 MiB, `/var/lib/hsm-vector`
is root's, units are managed through systemd, and deletion reads other users' `/proc/<pid>/fd` and
deletes other users' files. The top disk I/O helper is a single-purpose reader with no network and
no child program, so it does not take this on. Capabilities: `CAP_DAC_READ_SEARCH`,
`CAP_DAC_OVERRIDE`, `CAP_FOWNER`, `CAP_SYS_PTRACE` (another user's `/proc/<pid>/fd` and `fdinfo`
need it; the `ptrace` and `process_vm_*` calls themselves are filtered out, though
`/proc/<pid>/mem` is not), `CAP_CHOWN`, `CAP_SETUID`, `CAP_SETGID`, `CAP_KILL`; unix sockets only, no
IP; `ProtectSystem=strict` with writes only to `/var/lib/hsm-vector`, its runtime folder and the
policy's deletion folders (bound from their own view, `--prepare-view delete`, checked like Vector's
read folders); `SystemCallFilter=@system-service`; `MemoryMax=512M`. These limit the
helper's own mistakes: as root it could still ask systemd over D-Bus for anything, so its real
defence is its input.

- **Policy**: `/etc/hsm-linux-probe/logs-policy.json` (root, 0644; seeded once by the package, the
  operator's afterwards) bounds what any configuration may do, and the server's configuration can
  only narrow it:

  ```json
  { "sinkHosts": [], "readRoots": ["/var/log/hsm"], "deletionRoots": ["/var/log/hsm"],
    "minRetentionSecs": 3600, "deleteUndelivered": true, "journaldUnits": [], "containers": [] }
  ```

  `sinkHosts` are the only hosts a sink may post to (none by default: nothing is shipped until the
  log store is named); `readRoots` the folders a `file` source may read under, and the only log
  folders Vector's unit sees (since 0.20.0 the agent's own log folder, `/var/log/hsm-linux-probe`, is
  one without being listed, for this agent's own product only); `deletionRoots` the folders log files may be deleted under
  (outside `/var/log/hsm` only when the source also says `deleteOutsideRoot`); `minRetentionSecs`
  the quiet period of the delivery-bound retention (below): how long a delivered file must stay
  unchanged before it goes, and the shortest retention of any source (a shorter one is raised to
  it; since 0.18.0, before which it meant only the latter and a policy seeded then says 86400);
  `deleteUndelivered` whether a file that was never delivered is deleted after its retention
  (default `true`; `false` keeps such files on this host for good); `journaldUnits` the journal units a `journald` source may
  read (glob patterns such as `app-*.service`; none by default); `containers` the container name
  prefixes a `docker_logs` source may read (none by default, so container logs are refused); with
  one, Vector's unit also sees Docker's folder of containers. A
  policy that is not a root-owned regular file writable by root only, or does not parse, stops the
  helper from applying or deleting anything. The policy becomes two drop-ins: the helper's unit may
  write only the deletion folders, Vector's unit sees only the read folders (and the journal and
  Docker's folder of containers where allowed). After editing it run `sudo hsm-linux-probe-logs --write-unit-drop-ins
  && sudo systemctl daemon-reload && sudo systemctl try-restart hsm-linux-probe-logs hsm-vector`;
  until then the helper reports the drop-ins, and a unit that started before they or the policy
  changed, as out of date.

- **Allowing the computer's own log** (#2034, 0.21.0): `sudo hsm-linux-probe-logs --allow-system-log`
  adds `*` to `journaldUnits`, keeps every other key, writes the drop-ins and restarts the logs helper and
  Vector, as `--allow-folder` does. Then the whole journal (every boot, kernel lines included, new lines from
  then on) is read into the product of this host's agent, when its template has a System log module. Until
  then the page shows "Not allowed on this computer" with this command, and everything else is read. It needs
  root and takes no other argument.

- **Allowing a folder** (#2118 part 7, 0.18.7): `sudo hsm-linux-probe-logs --allow-folder
  /srv/billing/logs` does all of the above for one folder in one action: it adds the folder to
  `readRoots` (unless a listed root already covers it: then it changes nothing; allowing a parent
  folder covers the modules that appear under it later), keeps every other key of the file and
  replaces it atomically (keeping the file's mode and owner), writes the drop-ins, and runs `systemctl daemon-reload` and
  `systemctl try-restart hsm-linux-probe-logs hsm-vector`. No file permission is changed: Vector
  reads through `CAP_DAC_READ_SEARCH`, and what it reads is cut down to the roots its unit binds. It
  refuses, changing nothing, a relative folder, one that does not exist, one another user could
  replace (the view would leave it out), one the policy cannot hold as a root (a space, `:`, ...)
  and the agent's own folders (`/etc/hsm-linux-probe`, `/var/lib/hsm-linux-probe`,
  `/var/lib/hsm-vector` and the folders above them). It needs root and says so without it. A product
  page's row "Not allowed on this host" names this command with the row's folder.

- **Keys of other products** (#2118 part 6a, 0.18.12): the host's administrator lists the access keys
  of other products this agent may serve (the server can never add one). `sudo hsm-linux-probe-logs
  --add-product-key` reads one key from stdin (without echo on a terminal; never from the command line,
  which every process sees and shells keep), adds it on a line of its own to
  `/etc/credstore/hsm-linux-probe.product-keys` (root, 0400, replaced through a temporary file;
  never written through a link; `/etc/credstore`, systemd's credential store, is made root's 0700
  when there is none; one that is there is used as it is only when it is a root-owned folder its
  group and others may not write, such as 0700 or 0750, and otherwise refused with nothing written),
  and runs `systemctl try-restart hsm-linux-probe`. Loading a credential by its store name needs
  systemd 251 or newer (every system the package installs on has it). The probe's unit hands the
  file to the unprivileged probe as the credential `product-keys`
  (`LoadCredential=product-keys:hsm-linux-probe.product-keys`, the access key's way), by its name in
  the store rather than by a path: a missing file is then not fatal, so a host without keys, or whose
  file was removed, starts the probe as before. systemd copies the file when the probe starts: **a
  change is seen after a restart of the probe**, which the command makes; after an edit by hand
  (removing a key: delete its line, as root), run `sudo systemctl restart hsm-linux-probe`.
  A key already there changes nothing; the probe's own key and anything that is not a key are
  refused. While product logs are on, the probe checks each key (`GET /api/agent/key` with that key)
  at start, hourly and 5 minutes after a check that got no answer, and posts `Product logs/Other
  products`: `serves also: A, B`, then each problem by line number. A copy of the file readable beyond
  its owner is refused. No key is logged, printed or posted.

- **Other products shipped** (#2118 part 6c, 0.18.13): for each key the check found with
  `canSendLogs` the probe fetches that product's configuration
  (`GET /api/agent/log-configuration?platform=linux&as=additional` with that key, never its own) right
  after each check and every 60 s plus up to 15 s of jitter, and writes them for the helper to
  `/var/lib/hsm-linux-probe/product-logs/additional-configurations.json` (0600, products' names and
  configurations, no key; rewritten only when a version changes). The helper applies them with its own
  configuration into the one Vector: every name carries the product's tag (part 6b, an entry that does
  not is refused alone), each product's logins go into the one secrets file under its tag, and a
  product Vector will not run with is left out and tried again later, never taking the own product
  down. A fetch without an answer keeps what is in effect; 404 empties the product (read positions
  kept); 401 or 403, or the key removed from the file (seen at the next check that answered for every
  key), removes the product, its logins and its read positions. `Product logs/Other products` then
  says `; <product>: applied <version>` or why not for each product. Since 0.18.14 (#2118 part 6c-2)
  the rounds are the shared crate's (`hsm_linux_probe_logs::shipper`), which the Windows agent runs
  too, and the helper tries the own files before any other product's: of two configurations that
  claim what Vector lets only one component have, the other product's is refused, never the own one.
- **One container, read once** (#2118, 0.18.18): of the `docker_logs` sources that name one
  container, one reads it and the others leave it out (`claims.rs`). Between products: the module
  source that listed it first, then any other source, the agent's own product's before the rest; a
  containers convention takes nothing, nor does a source narrowed by images, labels or excludes.
  Within a product: what the server's `leaveOut` gives to a module source. **Only products whose
  whole configuration will be in effect take part.** When a file of a product is refused, kept or
  cannot be removed, its sources read what they were sent to read and nobody leaves a container to
  them: read twice rather than by nobody. It is decided while the configuration is staged, before
  Vector gets anything. Sources that read one container both say `read twice`; a source that leaves
  one to another product turns `error` with `read by product <name>…`. A source is `ok` only when its
  file and its product's pipeline are in effect as sent and Vector runs. The probe posts the state of
  the other products' sources too (`Product logs/Sources/<tag>-src-*`), after the own product's; at
  most 100 sources have a sensor, and the ones left out are named in the probe's log and in the
  comment of `Product logs/Configuration`. Not covered: folders and journal units. Upgrade the server
  first, then the agent. The full rule is in
  [the feature doc](../../aicontext/features/integrations/linux-probe/feature.md).
- **Input**: `/var/lib/hsm-linux-probe/product-logs/host-configuration.json` — the version, files of
  a **structured** description of Vector's work (`{name, version, spec}`; the spec's schema is in
  [the feature doc](../../aicontext/features/integrations/linux-probe/feature.md)), and the log
  store's write logins. Never Vector configuration: the helper generates Vector's JSON itself from
  a fixed set of components (sources `file`, `journald`, `docker_logs`; transforms `remap`, `route`,
  `filter`; sinks `http` to an `https` host of the policy, logins only as `SECRET[store.<key>]`),
  refuses file patterns that could climb out of a read folder (`..`, or a part starting with `.`
  with a wildcard, which the glob matches against `..`), journal units and containers the policy
  does not name, VRL that calls a network, environment, secret or file function or writes to
  Vector's own log (`log`, `assert`, `assert_eq`), and refuses anything else
  before `vector validate` sees it. Read only when it is a regular file owned by root or `hsm-probe`
  with no group or other access (opened without following a link or blocking).
- **Every 30 s** it applies a changed configuration (ADR-0026 points 15–16): each file is generated,
  staged and checked with `vector validate --no-environment --resolve-secrets` on the base file plus
  the staging copy, with a cleared environment, as `hsm-vector-validate` (a user of its own in
  Vector's group, so the running Vector has no process of its uid to reach), killed after 60 s; a refused file
  keeps the last good one and is reported with its version and Vector's error lines only, with
  anything Vector quoted (VRL, file contents) cut out. All changes are tried at once first, and one by
  one only when that is refused. A file in effect that the policy no longer
  allows stops Vector and is removed, with the inputs that named it, and Vector starts again with the
  rest. One refused source does not stop the others: inputs that name
  nothing in effect are taken out of the shared pipeline (and a component left with no input with
  them) before validate, the rest is applied, and the problem sensor says what was taken out; a file
  left with nothing to run is refused and removed. The write logins go to `/var/lib/hsm-vector/shared/secrets.json`
  (`root:hsm-vector` 0640, temp file + rename + folder fsync) and are referenced as
  `SECRET[store.<key>]`; no message quotes a login.
  `00-base.json` holds the data directory, the `file` secret backend, Vector's API off and its
  internal metrics sent as JSON lines by a `socket` sink to the helper's unix socket
  `/var/lib/hsm-vector/shared/metrics.sock` (`root:hsm-vector` 0660; only connections from `hsm-vector`
  are read). No TCP port, so no local user can take it first. Then it starts Vector
  (first files), stops it (no files), or confirms the reload from `vector_reloaded_total` and the
  `config_load`/`reload` component errors; rotated logins alone are reloaded with SIGHUP. A reload
  not confirmed in 30 s (a sink in retry never finishes reloading, direct.md Q1) is followed by a
  restart (such a Vector does not act on SIGTERM either: systemd's SIGKILL after
  `TimeoutStopSec=75s` ends it); a Vector that does not come back puts the last good configuration back and restarts
  again. `applied.json` records the version and files in effect, with the spec of each. An incomplete apply is retried
  every 5 minutes.
- **Deletion** (every 5 minutes; ADR-0026 points 11–13) follows the **delivery-bound retention**
  (ADR-0026 point 12, amendment 2026-12-07; since 0.18.0): a file on the host exists only to be
  delivered. A delivered file is deleted once Vector's read position for its fingerprint exists in
  exactly one source and equals its size, no other file has that fingerprint, and it was last
  changed longer ago than the quiet period (`minRetentionSecs`). A file that is not delivered (the
  store has not acknowledged all of it, its fingerprint is shared or missing, it is gzip, or it holds
  a line Vector discards) is kept for its source's retention and then deleted too, unless the
  policy says `deleteUndelivered: false`; the helper writes the source, file, size, age, retention
  and why to its journal (`journalctl -u hsm-linux-probe-logs`), counts it in `…/Undelivered files
  deleted` and shows its source as `undelivered deleted`. Either way no process holds it
  open for writing (`/proc/*/fd` matched by device and inode, counted only when `fdinfo` shows
  `O_WRONLY`/`O_RDWR`), the source's sink is the acknowledged files sink (http, acknowledgements on,
  memory buffer that blocks, `retry_strategy: all`; the source reads from the beginning, keeps its
  checkpoints, no `remove_after_secs`, `\n` lines), and it is under a deletion folder of the policy. It opens the file's folder
  beneath that deletion folder with `openat2(RESOLVE_BENEATH|RESOLVE_NO_SYMLINKS)` and works on that
  folder descriptor only, so a folder swapped for a link meanwhile changes nothing. Where `openat2`
  is `ENOSYS` — always so in the helper's unit, as systemd's `RestrictSUIDSGID=yes` filter blocks
  every `openat2` — the same open is a walk of `openat(O_PATH|O_DIRECTORY|O_NOFOLLOW)`, one name at
  a time, `.` and `..` refused. Just before the
  rename it checks that device, inode, size, modification time and ctime are still those of the
  survey; it writes the hidden name to a journal (`/var/lib/hsm-vector/deleting.json`), then
  renames the file to a hidden name in the same folder, `.<name>.hsm-deleting`
  (`renameat2(RENAME_NOREPLACE)`; one no source pattern matches when there is a free one; a
  pattern whose last part is a bare `*`, such as `/var/log/hsm/*/*/*`, matches every name, and
  then the hidden name it matches is used all the same: Vector knows a file by its fingerprint,
  not its name, so it does not read the renamed file again — ADR-0026 point 12), reads the ctime the rename
  left, checks again for writers and that device, inode, size, modification time and that ctime
  are unchanged, and unlinks it or renames it back. ctime is what catches a rewrite in place to the
  same length with the modification time put back (`touch -d`); it is never used for the age. A
  change in the same tick of the kernel's timestamp clock as the rename cannot be seen by ctime
  (a few ms with coarse timestamps). A hidden file left by a stop or a crash, or one that could not
  be renamed back, is put back from the journal by the first pass with a good policy, before
  anything is deleted (only when its device and inode match). If a new file has taken its name
  meanwhile, it goes back as `<stem>.restored-<n><ext>` (or `<name>.restored-<n>`), a name its
  source reads, so Vector ships what it had not read; if the source reads no such name, it stays
  hidden, the source shows `error` and the status names the file, and every pass tries again. A
  journal that cannot be read stops deletion until it can be. Outside `/var/log/hsm` nothing is
  deleted unless the source says so and the policy allows the folder.
  A source whose settings the agent does not recognise counts none of its files as delivered (they
  go only after their retention). Symlinks, hard-linked files
  and any doubt in the survey (an unreadable folder, a `/proc` scan error, an unreadable checkpoint)
  keep every file concerned, delivered or not; a survey doubt also makes `…/Undelivered bytes` and
  `…/Oldest undelivered` Error (`survey incomplete`), as they count only what the survey saw. The survey follows no link, as Vector does not: it opens a matched
  name's folder beneath a read folder of the policy with `RESOLVE_NO_SYMLINKS`, takes the name only
  when it is a regular file there, opens it without following a link or blocking (a FIFO swapped in
  is never waited on), and reads only the regular file it looked at.
- **Where the input comes from**: the probe, while `productLogs.enabled` is set. It tells the
  server its version on every request (`X-Agent-Version`, which is what makes the server send it
  directives) and, when the server's `log-configuration:<version>` names a version it has not
  handed over, fetches `GET /api/agent/log-configuration` with its key, over the same address and
  TLS settings as its data, and replaces the file atomically (0600, its own user). `none` hands over
  an empty configuration, which stops Vector. A failed fetch (the server answered 503, no answer, a
  body over 4 MiB, the probe's memory budget, or not a configuration) keeps the file in effect, is retried after 30 s up to
  every 10 min, and shows in `…/Configuration`; so does a file the helper cannot read or refuses.
- **Status**: `/run/hsm-linux-probe-logs/status.json` (`root:hsm-probe` 0640), which the probe posts
  when `productLogs.enabled` is set in its config:

| Sensor | Type | Meaning |
|---|---|---|
| `<module>/Product logs/Vector running` | Bool, TTL 5 min | `hsm-vector.service` is active and its metrics answer |
| `…/Undelivered bytes` | Int, bytes | complete lines Vector has not had acknowledged (its read position moves on the store's 2xx only); saturates at 2 GiB; Error with `survey incomplete, counts only the files it could see: …` while the survey cannot see every file |
| `…/Oldest undelivered` | Int, seconds | how long the oldest of them has waited; alert above 3600 s, hourly; Error like `Undelivered bytes` |
| `…/Errors` | Int, per minute | component errors and failed or refused requests (each retry counts) |
| `…/Discarded events` | Int, per minute | events Vector discarded (a class route's unmatched lines included, and the lines of containers skipped on purpose because only the start of their name matches), except the internal metrics the base file's own filter `hsm_metric_series` drops |
| `…/Undelivered files deleted` | Int, per minute | files deleted without being delivered, after their retention (0.18.0); Error with the last file, its size, age and why in the comment when above 0; alert above 0, hourly |
| `…/Not read` | Int | sources and containers Vector does not read now (0.18.4, #2101): a source whose errors of one kind grew by 10 or more in one 30 s pass, or in two passes in a row (a single error, such as one on a log rotation, counts only in `Errors`), kept for 60 s so the probe sees it, and each container whose log cannot be read (0.19.0, #2208); status Ok, `<source>: <detail>; …` in the comment (20 at most); alert above 0, hourly, warning |
| `…/Configuration` | String | `<version> applied`, or Error with what was not applied: not fetched (and what is in effect), not taken by the helper, or refused in part |
| `…/Host` | String | this host's name, as its log lines carry it in `host` (0.18.16, #2118): the server shows it as the host that ships the product's logs, the probe having no computer name in its path by default; no value when the name is empty or cannot be read |
| `…/Sources/<source>` | String | `ok`, `repeated first line`, `deletion off`, `line too long`, `undelivered deleted` (until the next deletion pass), `read twice` (0.18.18: containers another source reads too), `not applied`, `error`; the file, container or reason in the comment; at most 100 sources, the own product's first |

A missing or stale status (older than 90 s) posts nothing but `Host`, so `Vector running` turns to Timeout.

**Container logs (#2208, 0.19.0).** The server names containers, never a path. The helper finds them
in `/var/lib/docker/containers` and has Vector read Docker's own json-file logs with its `file`
source, so a container's log has a read position like any file: what was written while Vector was
stopped, before a rotation, or by a container made again is read once. A compressed rotated log
(`compress=true`) that Vector still needs is unpacked into `/var/lib/hsm-vector/shared/unpacked`, at
most 1 GiB a file and 2 GiB in all with 1 GiB of the disk left free, and removed once read.
A container created and removed within about two seconds (four while another change is applied) can be missed; one that is restarted is not.

**Troubleshooting: a container that is not read.** `Product logs/Not read` counts it, and its comment
and `Sources/<source>` (`error`) name the container and the reason: another logging driver than
`json-file`, Docker's containers kept elsewhere than `/var/lib/docker` (`data-root`, `userns-remap`),
no such folder, or a compressed log that is too large, damaged or waits for room. What was skipped,
and how many bytes of it were not read, is in `journalctl -u hsm-linux-probe-logs`.

**Troubleshooting: why a file is not deleted.** Most reasons a pass keeps a file (changed within
the quiet period, no read position, read in more than one source, not read to its end, held for
writing…) reach neither the status nor the journal. `sudo hsm-linux-probe-logs --explain` (same
`--policy`, `--host-configuration`, `--state-dir` and `--vector` options and defaults as the
service) runs the deletion pass's own decisions — the rule, the long-line check, the writer scan,
the folder opened beneath its deletion root, the free hidden name — and stops where a pass would
write the journal and rename: it never renames, deletes, writes the journal or `status.json`, or
touches Vector or its units. It prints the policy values, the host configuration's version, each
file source with the server's retention and line limit and what keeps its files from counting as
delivered, the journal's entries and what the next pass would do with each (when it would put
any back, that pass deletes nothing: every file reads `KEEP in the next pass …; the pass after
it: …` and the summary counts 0 deleted), the survey's doubts and the sources whose checkpoints it read
(a stale source folder in `data/` makes a file "read in several sources"), then one line per
file: source, path, size, how long unchanged, fingerprint checksum and every read position, and
`DELETE` (delivered), `DELETE UNDELIVERED` (past its retention, with why) or `KEEP <reason>` with
the reason's details and when it would go; a file whose hidden name would match a pattern (no
free one avoids them all) says so after its verdict. It exits 0. It sees the host's own mount view; to see
the helper unit's (its deletion roots bound from `/run/hsm-linux-probe-view`), run it in the unit's
mount namespace: `sudo nsenter -t "$(systemctl show -p MainPID --value hsm-linux-probe-logs)" -m
hsm-linux-probe-logs --explain`. It does not know when the running helper's next pass is due (5
minutes after its last).

## Crate layout

```
src/probe-linux/
  hsm-collector-sys/   raw FFI declarations for the ABI subset the probe uses + the CMake build
  hsm-collector/       safe RAII wrapper: Collector, typed sensor handles, alerts, log sink, directives,
                       GETs on the server
  hsm-linux-probe/     the binary: config, logging, signals, lifecycle wiring, sensor registration
    src/probe_only/    probe-only sources (host.rs, disks/, docker/, top_cpu/, top_disk_io/, network/,
                       product_logs.rs, log_configuration.rs) and their threads
    fixtures/docker/   Engine API captures from demo-server
  hsm-linux-probe-io/  the root helper of top disk I/O (#1547): reads /proc/<pid>/{stat,io,task/*/io,exe}, writes
                       the snapshot; its library (stat parser, scan, reaper walk, snapshot format,
                       clocks) is shared with the probe
  hsm-linux-probe-logs/ product logs (#2040): Vector's file fingerprint and checkpoint reader, tested
                       against the bundled Vector on Linux and Windows (tests/bundled_vector.rs); the root helper
                       hsm-linux-probe-logs (configuration apply, deletion, status, --explain;
                       tests/apply.rs, tests/deletion.rs, tests/explain.rs, tests/vector_host.rs
                       against the real Vector); platform.rs
                       (Linux or Windows path rules, a runtime value), apply/ (the portable applier;
                       apply/unix.rs the Linux state folder and vector validate), sensors.rs (the
                       Product logs sensor table and readings the probe posts)
  packaging/           systemd units (probe, helpers, Vector), config skeleton, maintainer scripts, build-deb.sh,
                       smoke-deb.sh (install smoke), docker-access.sh (the probe's socket drop-in),
                       hsm-linux-probe.tmpfiles (log ageing)
  RUNBOOK.md           install / upgrade / rollback, retention, disk-standby acceptance, cost
```

**Alerts in the wrapper.** `Collector::alert(AlertKind)` returns an `AlertBuilder` (conditions,
notification / scheduled notification, icon, `sensor_error`, confirmation / inactivity period,
`disabled`, `build`); every sensor handle has `attach_alert(&Alert)`. An alert is part of the
sensor's registration. Before Start it rides the Start batch; while the collector runs (collector
0.9.1) attaching re-records the registration and the live transport re-posts it, which is how a
sensor created at runtime gets its alerts. Attaching is refused only while the collector stops. `instant_hourly_schedule_anchor()` reproduces the managed
`ThenSendInstantHourlyScheduledNotification`. `Collector::enum_sensor_with_options` registers an
enum sensor with both its options and `SensorOptions` (the `Service status` shape; collector 0.9.0).

`hsm-collector-sys/build.rs` configures and builds `src/native/collector` with CMake
(`HSM_COLLECTOR_HTTP=ON`, the same switch `src/agent` uses), links `hsm_collector_core` statically
and libcurl dynamically. `HSM_COLLECTOR_LIB_DIR` short-circuits the build and links a prebuilt
collector instead.

> **TODO(#1413):** once workstream 1 (#1414) ships a `collector-v*` release, the in-tree CMake build
> is replaced by the pinned version from the repo's vcpkg registry — the probe is intended to be the
> first real `x64-linux` consumer of that registry.

## FFI safety rules

The wrapper crate exists to make these mechanical rather than remembered:

* **Nothing unwinds into C.** Every `extern "C"` callback body is wrapped in `catch_unwind`; a
  panicking Rust log sink drops its message instead of crossing the boundary.
* **Handles cannot outlive their collector.** Sensor handles borrow the `Collector`, so the
  use-after-free the raw ABI permits is a compile error here.
* **`Send`/`Sync` follow `hsm_collector.h`, not convenience.** They are asserted only for entry
  points the header documents as callable from any thread; the calls it asks the caller to
  serialize (start/stop/dispose/registration) are serialized by a lock inside `Collector`.
* **Struct layouts are asserted against the real header, at build time.** `build.rs` compiles
  `static_assert`s over `hsm_collector.h` for the size, alignment and every field offset of each
  mirrored struct, and pins the header's version against the version the linked library reports.
  A Rust-only `size_of` test could not do this: it measures the Rust mirror against a constant in
  the same crate, so a field appended on the C side — a MINOR bump under the collector's own
  versioning policy — would change neither and would surface only at runtime, as C writing past the
  end of a Rust stack slot. Verified by deliberately drifting the header: an appended field and a
  reordered field both fail the build.
* **The access key is a `Secret`.** Redacted from `Debug`/`Display`, wiped on drop, never in argv,
  never in an error message, never in the config file. Every copy this code makes — the probe's
  `Secret`, the `CollectorOptions` string, and the `CString` the wrapper hands to the ABI — is
  wiped once the collector has taken it. The collector's own C++ copy is not ours to clear, which
  is why the guarantee is best-effort.

## The #1414 feature gate

`hsm_collector_install_linux_metric_sources` — the entry point that makes the collector's default
host catalog (Total CPU, Free RAM, free disk, process sensors) produce live values on Linux — is
added by workstream 1 (#1414) and **does not exist in master's collector**. So:

* the declaration lives behind the cargo feature `linux-default-sensors`, **off by default**;
* with the feature off the crate builds and runs against today's collector, and the probe logs a
  loud warning at startup naming what will not be reported;
* with the feature off the probe also **skips registering** everything the metric-source factory
  feeds — the `.computer` catalog *and* the three `.module/Process process/…` sensors — rather than
  showing the operator nodes whose values can never arrive. The collector-driven module sensors
  (`Service alive`, `Collector version`, `Collector errors`, the queue stats, `Version`) are
  unaffected and still register;
* with the feature on against an older collector, the link fails — deliberately, so the gap is
  never silent.

Enable it once #1414 is merged: `cargo build --features linux-default-sensors` (and eventually make
it the default here).

## Platform support

**Debian 13 (amd64) is the supported system.** Ubuntu is not, yet (#2194): on 22.04 the package does not
install (no `libcurl4t64`); on 24.04 it starts but delivers nothing over the default session transport (libcurl
8.5.0, 8.14.0 is needed), and `"transport": "http"` is untried there; on 26.04 it installs but was not run in full. With
`rsyslog`, as on an Ubuntu server, folders below `/var/log` are refused for product logs because the group `syslog` may
write there; others, such as `/srv/...`, are accepted.

Linux is the only target. OS-specific code is `cfg`-gated so the pure parts (config
parsing, log formatting, the key-permission logic) compile and test anywhere, but the probe is built, tested
and shipped for Linux only; the integration test is `#[cfg(target_os = "linux")]`.

## Building and testing

Requires a C++17 toolchain, CMake ≥ 3.21, libcurl development headers and the header-only
nlohmann/json (the collector reads the session frames with it):

```bash
sudo apt-get install -y build-essential cmake libcurl4-openssl-dev nlohmann-json3-dev pkg-config
cd src/probe-linux
cargo fmt --all --check
cargo clippy --all-targets -- -D warnings
cargo build
cargo test
```

The CI lane `.github/workflows/probe-linux.yml` runs exactly that on `ubuntu-latest`; its `deb` job
also builds the package and install-smokes it (below).

### Building the `.deb`

`packaging/build-deb.sh <version>` builds the package reproducibly inside a plain `debian:13`
container — it installs the build dependencies and rustup itself, builds the release binary with
`--locked --features linux-default-sensors`, checks that the binary loads no shared library outside
the fixed `Depends`, and writes `dist/hsm-linux-probe_<version>_amd64.deb`. From the repository
root on Windows (Git Bash; Docker Desktop):

```bash
MSYS_NO_PATHCONV=1 docker run --rm -v "$(pwd -W):/src" -w /src/src/probe-linux \
    -v hsm-probe-cargo:/root/.cargo debian:13 bash packaging/build-deb.sh 0.2.0~trial1
```

On Linux drop `MSYS_NO_PATHCONV=1` and use `$(pwd)`. The `hsm-probe-cargo` volume is optional; it
caches the toolchain and crates between runs. The version is a parameter: trials use `~trialN`,
which sorts **below** the plain release (`0.2.0~trial1 < 0.2.0`) and above every `0.1.0~…` —
check with `dpkg --compare-versions 0.2.0~trial1 gt 0.1.0~trial3`.

The package has the layout of the hand-built `0.1.0~trial*` packages: `/usr/bin/hsm-linux-probe`,
`/lib/systemd/system/hsm-linux-probe.service` (kept under `/lib`, where the trials put it — moving a
file between `/lib` and `/usr/lib` across versions is unsafe with dpkg on a merged `/usr`),
`/usr/share/hsm-linux-probe/config.example.json` (the skeleton), `/usr/lib/hsm-linux-probe/docker-access.sh`,
`/usr/lib/tmpfiles.d/hsm-linux-probe.conf` (deletes daily log files not written for 30 days — the
probe itself never deletes one), the copyright file, and since 0.9.0 the top disk I/O helper (advanced, opt-in)
`/usr/bin/hsm-linux-probe-io` with its unit `/lib/systemd/system/hsm-linux-probe-io.service`
(installed disabled; [Top disk I/O processes](#top-disk-io-processes-1547));
`Depends: libcurl4t64, ca-certificates, libc6, libstdc++6, libgcc-s1` — libcurl and, through it,
OpenSSL are the distribution's shared libraries, so their security fixes arrive with `apt upgrade`,
not with a probe rebuild. The maintainer scripts
are `packaging/deb/{postinst,prerm,postrm}`, reconstructed from the trial package: postinst creates
the `hsm-probe` system user/group and reloads systemd, and on a fresh install does not enable or
start the unit (`install.sh` does, once config and key are in place); prerm disables it on remove;
postrm purges `/var/lib` and `/var/log` state. On upgrade prerm stops the unit and, **from 0.2.0 on**,
leaves a marker in `/run` when it was running, so the new postinst starts it again — an upgrade
does not end monitoring. (Upgrading *from* a `0.1.0~trial*` package runs that package's old prerm,
which leaves no marker: start the unit by hand once.) The operator's config is **not** a conffile (from 0.3.1): postinst
seeds `/etc/hsm-linux-probe/config.json` from the skeleton only when it is absent, and no upgrade
touches it or stops at a prompt (a conffile-era file becomes an obsolete conffile: kept, never
prompted about; purge removes it). The upgrade command keeps `--force-confold` as belt and braces:
`sudo apt-get install -y -o Dpkg::Options::=--force-confold ./hsm-linux-probe_….deb`.

`packaging/smoke-deb.sh <deb> [<probe version>]` is the install smoke, run in a **clean**
`debian:13` container (nothing of the build environment in it):

```bash
MSYS_NO_PATHCONV=1 docker run --rm -v "$(pwd -W):/src" -w /src/src/probe-linux \
    debian:13 bash packaging/smoke-deb.sh dist/hsm-linux-probe_<version>~trial1_amd64.deb
```

It checks the control fields and the layout (no conffile), installs with `apt-get` so the `Depends`
resolve from the Debian archive, checks that `--version` reports the package version up to its
`~` suffix (or the version given as the second argument), checks the `hsm-probe` user and the seeded
config, runs the probe for 6 s against an unreachable server and stops it with SIGTERM (exit 0, a
log file, no key in the log), reinstalls over an edited config (unchanged, no `.dpkg-*` files) and
purges. What needs systemd as PID 1 — the unit's hardening, `LoadCredential=`, `StateDirectory=` —
is checked on a real host ([RUNBOOK](RUNBOOK.md)). The `deb` job of `probe-linux.yml` runs both
scripts on every probe PR with the version `<workspace version>~ci` and uploads the package as the
artifact `hsm-linux-probe-deb-ci` for hand trials.

### Release channel (`probe-v*`, #1418)

The probe ships as a GitHub Release, and servers reference it by version — the model of the HSM
Agent's `agent-v*` channel.

- **Version.** `[workspace.package] version` in `Cargo.toml` is the probe version: what `--version`
  prints, what `.probe/.module/Version` reports, and the package version. Released versions are
  plain `X.Y.Z`, each above every earlier release (dpkg order); trials use `~trialN` (local) or
  `~ci` (CI artifact), which sort below the release.
- **Publish:** after the version-bump PR is merged, push the tag `probe-v<version>`.
  `.github/workflows/probe-release.yml` fails unless the tag equals the workspace version, is a
  plain `X.Y.Z` and sorts above every released `probe-v*`; builds with `build-deb.sh` in `debian:13`;
  runs `smoke-deb.sh` in a clean `debian:13`; and publishes `hsm-linux-probe_<version>_amd64.deb` +
  `hsm-linux-probe_<version>_amd64.deb.sha256` (`sha256sum` format) with `--latest=false` — the
  repo's "Latest" badge belongs to the server releases, so the lane then re-asserts it on the newest
  `server-v*` release and watches it for ~30 s, re-asserting if GitHub moves it late (it did, a moment
  after the `probe-v0.8.1` publish; #1507). Only the publishing job holds `contents: write`.
- **Dry run:** *Actions → HSM Linux probe release → Run workflow* on a branch builds, smokes and
  uploads the two assets as an artifact without tagging or releasing (it warns when the version
  would not sort above the released ones).
- **Consume:** the server ships the release named in `src/server/HSMServer/probe-release.txt`; both
  `server-build.yml` legs (`scripts/stage-linux-probe.sh`) and `scripts/local-docker-build.ps1`
  download it, refuse an asset that is not that version or does not match its `.sha256`, and serve
  the `.deb` byte-identical in the per-product bundle. An empty pin ships no probe (the download
  answers 503). To ship a newer probe: tag, then bump the pin in a one-line PR.

## Configuration

`packaging/config.example.json` is the skeleton; it is parsed by a unit test, so it cannot rot.
Placeholders only — **no secrets**:

* `hsm.accessKeyFile` names the file holding the product access key (`CanSendSensorData` only, never
  a master key). A **relative** name (the skeleton's `"access-key"`) is a systemd credential and
  resolves against `$CREDENTIALS_DIRECTORY`, the directory `LoadCredential=` fills — so the config
  never hardcodes `/run/credentials/<unit>/`; without that variable a relative name is an error. An
  absolute path is used as is. The probe reads the key at startup and wipes every copy it
  makes once the collector has taken it (the collector's own C++ copy is not ours to clear).
* `hsm.computerName` (optional, empty by default) and `hsm.module` (optional, `.probe` by
  default): the product root holds `.computer/…` and `.probe/` (#1493, #1496). A `computerName`
  re-introduces a `<computer>/` node, another `module` renames `.probe` — accepted for
  compatibility, **not recommended**. The start log says where the tree sits (`sensors under
  '.probe/'`, with a note when the keys differ from the defaults). **Upgrade note (0.6.1):**
  `module` defaulted to `LinuxProbe` before 0.6.0 and to empty in 0.6.0. A config that leaves
  `module` out therefore moves on upgrade — from `<computer>/LinuxProbe/…` (≤ 0.5.x) or from the
  product root (0.6.0) — to `.probe/…` (the old nodes go stale; `.computer/…` does not move when
  `computerName` is unset). Configs from an older server bundle or the old skeleton set both keys
  explicitly and keep their layout until edited — or until the bundle is re-installed with
  `install.sh --force-config`, which writes the new config and so moves the tree to the default
  layout (the old nodes, their alerts and TTL state stay behind). The server bundle writes that
  layout explicitly (`"computerName": ""`, `"module": ".probe"`; #1495, alongside probe 0.7.0),
  so it does not depend on the defaults of the probe version the server ships.
  **One product per host:** with no host node, two hosts reporting into one product write into the
  same sensors — give every host its own product. For the default layout remove both keys; to keep
  an older one, set `"module"` (and `"computerName"`) explicitly.
* It warns if the key is readable beyond its owner. The check evaluates the POSIX ACL, not just the
  mode bits: systemd hands a credential to a non-root `User=` as a root-owned `0400` file plus a
  named-user ACL entry for the service, which makes `stat` report `0440` (the ACL mask shows in the
  group bits) although no group can read it. That case passes; a genuinely group- or
  world-readable key, or one readable by another named user or group, still warns.
* `hsm.transport` (optional, probe 0.12.0; `"session"` by default since 0.13.0, `"http"` before): `"session"` keeps one
  WebSocket (`wss://`, same host, port and certificate rules) to the server's collector session
  endpoint and sends nothing over the HTTP routes; `"http"` sends a request per batch, for a server
  before HSMServer 3.43.0 or a proxy that does not pass WebSockets. There is no fallback from one
  to the other: while no session is up, values wait in the collector's queue. Any other value is a
  config error. The session needs libcurl 8.14.0 or newer with WebSocket, which Debian 13 ships.
* `hsm.address` must be `https://<host>` (case-insensitive) or a bare host name, which the
  collector defaults to HTTPS. Validation is an allow-list, so `http://`, `ftp://`, `ws://` and a
  typo'd scheme are all rejected rather than passed through to libcurl; the wrapper
  deliberately does not expose the ABI's `allow_untrusted_server_certificate` flag — it disables
  both peer and hostname verification, which §4.1/§4.3 ban. Trust a private CA by installing it
  with `update-ca-certificates`; libcurl/OpenSSL picks up the system store with verification on.
* `probe.docker` (optional; every key has a default): `enabled` (`true`), `socket`
  (`/var/run/docker.sock`), `composeOnly` (`true`), `samplePeriodSec` (`60`, 1–300; the bars stay
  5 minutes whatever it is; the state poll runs on the tick nearest every 60 s), `oomLatchHours` (`24`) and `exclude` (`[]`: `project/service`
  patterns, `*` within a segment, e.g. `"panelhost/*"`, `"lumina-ci/janitor"`). A host without Docker needs no change: the
  source logs one info line and waits for the socket; `enabled: false` turns it off entirely.
  **Upgrade note (0.8.1):** the default `samplePeriodSec` went from 5 to 60 (owner decision
  2026-10-05), but configs seeded from the skeleton of an earlier `.deb` spell out
  `"samplePeriodSec": 5`, and an upgrade never edits the config (it is not a conffile), so such
  a host keeps sampling every 5 s. Remove `samplePeriodSec` from `probe.docker` (or set it to
  `60`) and restart the probe. Until then the start log says so in one INFO line
  (`probe.docker.samplePeriodSec is 5 s in the config, below the 60 s default …`), and the
  Docker `CPU`, `Memory used %` and `Disk written per hour` descriptions state the period the
  probe actually samples at.
* `probe.network` (optional): `enabled` (`true`) and `interfaces` (`[]`: interface-name patterns
  with `*`, e.g. `"wlp*"`; empty = the physical interfaces), and `reachability`: `enabled`
  (`false`), `internet` (`"1.1.1.1:443"`, an `ip:port`), `gatewayPort` (`53`). See
  [Network](#network-1711).
* `topCpu` (optional, **top level** like HsmAgent's, not under `probe`): `enabled` (`false`),
  `periodMs` (`60000`), `minPercent` (`1.0`), `count` (`10`) — the agent's keys, defaults and
  checks (validated only when enabled: `periodMs > 0`, `count > 0`, `minPercent >= 0`). See
  [Top CPU processes](#top-cpu-processes-1479); it also needs the `top-cpu.conf` drop-in.

**Advanced, opt-in (not advertised).** Absent from the shipped skeleton and never written by the
server bundle; added only by hand to `/etc/hsm-linux-probe/config.json`:

* `topDiskIo` (optional, **top level** like `topCpu`; one under `probe` is ignored): `enabled`
  (`false`), `periodMs` (`60000`), `minBytesPerSec` (`1048576` = 1 MiB/s, for the writers and the
  readers separately), `count` (`10`, for the speeds and the per-day totals alike) — validated only
  when enabled: `periodMs > 0`, `count > 0`, `minBytesPerSec` a number `>= 0` (`0` = every process
  that moved a byte). The root helper `hsm-linux-probe-io` reads `enabled` and `periodMs` from the
  same block (and nothing else of the file). See
  [Top disk I/O processes](#top-disk-io-processes-1547); it also needs `hsm-linux-probe-io.service`
  running, which the bundle's `install.sh` enables from this block. The server bundle never writes
  this block.
* `productLogs` (optional, **top level**; #2040): `enabled` (`false`). On, the probe posts the
  `Product logs/…` sensors from the logs helper's status (see
  [The product logs helper](#the-product-logs-helper-0160)); it needs
  `hsm-linux-probe-logs.service` running, which is enabled by hand until the server's part of
  #2040 does it.

## Running

```bash
hsm-linux-probe --config /etc/hsm-linux-probe/config.json
hsm-linux-probe --version    # probe version + the linked collector version
```

`SIGTERM` (systemd stop/restart) and `SIGINT` request a graceful stop: the main thread notices
within 200 ms and the collector drains with its own bounded stop, so a host restart is never held
up. An overrun of `shutdownTimeoutSec` is logged; `TimeoutStopSec` in the unit is the backstop.
Values the bounded drain discards are reported at `WARN` (the collector emits that line at
`debug`; the probe raises a non-zero count, since it is data loss — root rule #8).

Log levels are `debug`, `info`, `warn`, `error`. Timestamps and the daily file roll are UTC, like
the collector's own file logger, so the two line up; the journal adds local time on its own.

`packaging/hsm-linux-probe.service` carries the §4.3 hardening (`NoNewPrivileges`,
`ProtectSystem=strict`, `ProtectHome`, `PrivateTmp`, `StateDirectory`, empty capability bounding
set, `LoadCredential`) and the §5 budget (`MemoryMax=64M`, `CPUQuota=5%`). Docker socket access is
not in the unit but in a drop-in written only where a docker group exists — see
[Socket access](#docker-compose-services-1416). The probe holds no capability, also with top disk
I/O on: `packaging/hsm-linux-probe-io.service`, the root helper that reads `/proc/<pid>/io` for it,
holds the only two (`CAP_DAC_READ_SEARCH`, `CAP_SYS_PTRACE`) and runs only where the host config
enables `topDiskIo` — see [Top disk I/O processes](#top-disk-io-processes-1547).
