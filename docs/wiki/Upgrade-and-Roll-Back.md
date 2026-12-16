# Upgrade and Roll Back

Upgrading HSM means pulling the new image and recreating the containers; the data stays in the
folders next to `docker-compose.yml`. Going back to an older version is safe only with a copy of the
data taken before the upgrade, so make that copy first.

**Before you start:** shell access to the host, the directory with `docker-compose.yml`, and free disk
space for a copy of the data.

## Upgrade

1. **Read the release notes** of every version between yours and the new one, on the
   [releases page](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/releases). Your version is
   in the footer of the web UI. The section "Read before upgrading" lists what you must do.

2. **Stop the server and copy the data.**

   ```bash
   docker compose stop
   cp -a Databases Config .env docker-compose.yml /path/to/hsm-backup/
   ```

   Copy `LargeFiles` too if you keep crash dumps or other large files. The server's own backups are
   not enough here: they do not contain sensor history, see [Backups and Restore](Backups-and-Restore).

3. **Take the new `docker-compose.yml`** when the release notes say so. Keep your `.env`, and compare
   it with the new `.env.example` for settings that were added.

   ```bash
   curl -O https://raw.githubusercontent.com/SoftFx/Hierarchical-Sensor-Monitoring/master/docker-compose.yml
   ```

4. **Pull and start.**

   ```bash
   docker compose pull
   docker compose up -d
   ```

## Check

```bash
docker ps
curl -s -o /dev/null -w "%{http_code}\n" https://<HSM_DOMAIN>/api/sensors/testConnection
```

You should see: `hsm-server` as `healthy`, `200`, and the new version in the footer of the web UI. A
large database can take minutes to load. To watch, read `Logs/HSM-all-log.txt`: `Now listening on`
means the server is up.

Then open the product **HSM Server Monitoring** and check that it receives values, and
`Logs/HSM-error-log.txt` for new errors.

## Stay on one version

`docker-compose.yml` uses the tag `latest`. To decide yourself when to upgrade, put the version into
the `image` line of the `app` service:

```yaml
image: 'hsmonitoring/hierarchical_sensor_monitoring:3.46.0'
```

The tags are listed on
[Docker Hub](https://hub.docker.com/r/hsmonitoring/hierarchical_sensor_monitoring/tags).

## Roll back

A newer version may write data that an older one cannot read, and the older server may then fail to
start. Always go back together with the copy of the data:

1. `docker compose stop`
2. Move the current `Databases` and `Config` aside, and put the copies back.
3. Put the old version into the `image` line, or restore the old `docker-compose.yml`.
4. `docker compose up -d`, and check as above.

Values received between the upgrade and the rollback are lost, except for those that sources still
hold in their queues.

## Agents and collectors

Upgrade the server first, then the clients: new clients can need a newer server, see
[Version Compatibility](Reference-Version-Compatibility). Agents do not update themselves; how to
update one is in [Windows Agent](Windows-Agent) and [Linux Probe](Linux-Probe).

## If it fails

| Symptom | What to do |
|---|---|
| `hsm-server` is `unhealthy`, Caddy does not start | The database is still loading or converting. Watch `Logs/HSM-all-log.txt`; when the server listens, run `docker compose up -d` again. |
| The container restarts again and again | Read the end of `Logs/HSM-error-log.txt`. A wrong value in `Config/appsettings.json` is named there. |
| Agents stopped sending | Check the release notes for changes of ports or transport, and [Troubleshooting](Troubleshooting). |

## See also

- [Install](Install)
- [Backups and Restore](Backups-and-Restore)
