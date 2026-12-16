# Storage and Retention

HSM keeps the history of each sensor for a period you choose, and deletes older values once an hour.
New products keep 3 months. This page shows how to change that, how to see what takes the space, and
how to get space back.

## Choose how long to keep history

Two settings, on every level of the tree:

| Setting | What it does | Values |
|---|---|---|
| **Keep sensor history** | Values older than this are deleted | 1 week to 5 years, **Forever**, **Custom** |
| **Remove sensor after inactivity** | A sensor without new values for this long is deleted with its whole history | **Never**, 1 week to 1 year, **Custom** |

A sensor takes the setting of its node (**From parent**), the node that of the product, and the
product that of its folder, until a level sets its own.

- **Sensor, node, product:** open it on **Home**, choose the pencil next to its name, section
  **Cleanup**.
- **Folder:** the folder's settings, tab **Settings**. It applies to every product in the folder that
  takes the value from its parent.

Shortening a period deletes history at the next cleanup, within the hour, and it cannot be undone.
Before you change a folder, look at the products in it.

## See what takes the space

| Question | Where to look |
|---|---|
| How large is everything? | **Configuration → Settings**, tab **Database** |
| How does it grow? | **HSM Server Monitoring**, node `Database`: `Total data size`, `History data size`, posted once a day |
| Which sensors are the largest? | The same node: `Top heaviest sensors` |
| How much does this sensor or product use? | Its page, pencil, **Database memory usage** → **Calculate** |
| Is the disk filling up? | **HSM Server Monitoring**, node `.computer/Disks monitoring`: free space, and a prediction of when it runs out |

## Get space back

1. **Shorten the period** of the largest sensors. A sensor that sends every second and is kept forever
   usually explains the growth.
2. **Send less.** A bar sensor stores one value per period instead of every reading, see
   [.NET Collector Sensors](DotNet-Collector-Sensors). **Aggregate values** on a sensor's page stores a
   run of equal values once.
3. **Compact the databases.** Deleted values free the space only when their database file is rewritten.
   **Compact** on the **Database** tab does it now. To let the server do it by itself at night, turn on
   `HistoryCompaction` in the [server settings](Reference-Server-Settings#historycompaction) and give it
   a time window. The first run on a large server can take hours.

## Sealed history

Sealing rewrites the weeks that are over into a compact form. Reading works as before: the web UI, the
APIs and the exports do not see a difference. It is off by default.

Turn it on with `HistorySealing.Enabled` in the [server settings](Reference-Server-Settings#historysealing).
By default a week is sealed 7 days after it ends, and its original rows are kept for 4 more weeks, so
the space is freed only after that. During those weeks the server needs room for both forms.

The sensors under `Database/Sealed history` in **HSM Server Monitoring** show what it does. Watch
`Weeks needing attention`: a value above 0 names the week and what to do. **Unseal** on the **Database**
tab turns a sealed week back.

## Where the data is

| Folder | Holds |
|---|---|
| `Databases/SensorValues…` | History, one database per week |
| `Databases/EnvironmentData` | Products, sensors, alerts, users, keys |
| `Databases/ServerLayout` | Dashboards |
| `Databases/Journals` | The journal |
| `LargeFiles` | Large files; they are deleted with the values they belong to |

Never change these folders while the server runs.

## See also

- [Backups and Restore](Backups-and-Restore)
- [Self-Monitoring](Self-Monitoring)
