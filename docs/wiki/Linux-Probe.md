# Linux Probe

The HSM Linux probe is a systemd service that reports the Debian host it runs on: CPU, memory,
disks, network and its Docker containers. You download a ready bundle for a product from the web UI,
run one script as root, and the host appears in the product's tree. One product holds one host.

**Before you start:**

- a product for this host, and an administrator account on HSM to download the bundle;
- a Debian 13 (trixie) amd64 host with root access;
- the host can reach `https://<HSM_DOMAIN>` on port 443.

## Steps

1. **Check the address the bundle will use.** Open **Configuration → Settings**, tab **Agent**.
   **Agent connection URL** is the address written into the bundle; when it is empty, the address
   you opened the web UI by is used.
2. **Download the bundle.** Open **Configuration → Downloads**, choose the product and download the
   Linux probe: `hsm-linux-probe-<product>.tar.gz`. An AI agent can get a one-time link instead:
   `get_agent_installer` with `os` = `linux` over MCP, or
   `POST /api/v1/products/{id}/agent-installer/link?os=linux`.
3. **Copy it to the host and install:**

   ```bash
   tar xzf hsm-linux-probe-<product>.tar.gz && sudo ./hsm-linux-probe-<product>/install.sh
   ```

   The script installs the package, places the config in `/etc/hsm-linux-probe/` and the access key
   beside it, enables and starts the service, and prints its status. It needs `apt` access.
4. **Delete the archive.** It still holds the access key; the script already removed the key from
   the extracted folder. Keep the extracted folder: it has `uninstall.sh`.

## Check

```bash
systemctl is-active hsm-linux-probe
journalctl -u hsm-linux-probe -n 50 --no-pager
```

You should see: `active`, and a line `Registered <n> sensor(s)` without `ERROR` lines.
The host's sensors appear in the product: `.computer` for the host and `.probe` for the probe itself
and Docker.

## Certificates

The probe checks the server certificate against the host's trust store. With a trusted certificate
nothing is needed. With a self-signed one, install the CA on the host before the probe starts:

```bash
sudo cp root.crt /usr/local/share/ca-certificates/hsm-server.crt && sudo update-ca-certificates
```

On a server installed with Docker Compose in `self-signed` mode, the CA is
`CaddyData/caddy/pki/authorities/local/root.crt` next to `docker-compose.yml`.

## Configure

The settings are in `/etc/hsm-linux-probe/config.json`. After a change:
`sudo systemctl restart hsm-linux-probe`. Running `install.sh` of a new bundle keeps an existing
config; `install.sh --force-config` replaces it.

## Update

The probe does not update itself. Download a new bundle from the server and run its `install.sh`: it
keeps the config.

## Docker containers

The probe reports the state of the containers on the host. It also warns about containers whose log has no
size limit (`.probe/Docker/Containers without log size limit`), since such a log can fill the disk.

## Logs

- `journalctl -u hsm-linux-probe`
- `/var/log/hsm-linux-probe/hsm-linux-probe_<date>.log`, one file per UTC day; files not written for
  30 days are deleted.

## Remove

```bash
sudo ./hsm-linux-probe-<product>/uninstall.sh
```

It stops the service and removes the package, the config, the key and
`/usr/local/share/ca-certificates/hsm-server.crt`, also when you put that file there by hand. The
history on the server stays.

## See also

- [Choose a Source](Choose-a-Source)
- [Product Logs](Product-Logs): collect the log files of applications on the host (not released yet)
- [Troubleshooting](Troubleshooting)
