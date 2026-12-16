# Backups and Restore

HSM backs up its settings every hour: folders, products, sensors, alerts, users, keys and
dashboards. **Sensor history is not in these backups.** To protect the history, copy the `Databases`
folder yourself.

## What is backed up, and what is not

| Data | In HSM's own backups |
|---|---|
| Folders, products, the list of sensors and their settings, alerts, templates, schedules, chats, users, roles, access keys, API tokens | yes, `EnvironmentData_<time>.zip` |
| Dashboards | yes, `ServerLayout_<time>.zip` |
| Sensor history, the journal, table sensors, large files | **no** |
| `Config/appsettings.json`, `.env`, certificates | **no** |

The files go to `DatabasesBackups` next to `docker-compose.yml`. They contain access keys and the
settings of all chats: protect them like the server itself.

## Set up the backups

**Configuration → Settings**, tab **Backup** (administrator):

| Setting | Default |
|---|---|
| **Enable backup** | on |
| **Periodicity** | every hour; a change takes effect after a restart of the server |
| **Storage time** | 10 days |
| **Enable sftp** | off. When on, the folder is also copied to an SFTP server: host, port, user, password or private key, and the root path. **Check Connection** tests it. |

**Backup** on the same tab makes a backup now. Do it before a large change of settings.

A disk failure takes the backups with it as long as they are on the same disk: turn on SFTP, or copy
the folder elsewhere.

## Know that the backups work

The server reports each run in the product **HSM Server Monitoring**, node `Backup`:

| Sensor | Tells |
|---|---|
| `Backup result` | `true` when both files were written; `Error` with the reason when not; silent when a run is missing |
| `Local backup size`, `Remote backup size` | The size of all kept backups; `Remote backup size` turns to `Error` when the SFTP copy fails |
| `Backup duration` | How long the last run took, in seconds |

Put an alert on `Backup result`: a value rule on its status and a silence rule, see
[Alert Cookbook](Alert-Cookbook).

## Back up the history

The history is in `Databases`. Copy the folder with the server stopped, or take a snapshot of the
disk:

```bash
docker compose stop
cp -a Databases Config .env docker-compose.yml /path/to/hsm-backup/
docker compose start
```

Sources keep their values in their queues while the server is down, up to a limit, and send them
afterwards.

## Restore alert templates

When templates were deleted or changed by mistake, take them back from a backup without stopping the
server: **Configuration → Settings**, tab **Backup**, **Restore**. Choose a backup, tick the
templates, and say for each whether it replaces the current one or is added as a copy.

For a single wrong change of an alert, [Journal and Rollback](Journal-and-Rollback) is quicker.

## Restore all settings

This puts folders, products, sensors, alerts, users and keys back to the moment of the backup. Changes
made after it are lost; the history stays.

1. `docker compose stop`
2. Keep the current data, and unpack the backup in its place:

   ```bash
   mv Databases/EnvironmentData ../EnvironmentData.before
   mkdir Databases/EnvironmentData
   unzip DatabasesBackups/EnvironmentData_<time>.zip -d Databases/EnvironmentData
   ```

   For dashboards do the same with `ServerLayout`.
3. `docker compose start`

Check: the products and alerts are as they were, and the sensors show their history. A product
created after the backup is gone.

## Move to another host

Stop the server, copy the whole directory with `docker-compose.yml` to the new host, point the host
name to it, and start it there. Nothing in the data depends on the old host.

## See also

- [Self-Monitoring](Self-Monitoring)
- [Upgrade and Roll Back](Upgrade-and-Roll-Back)
