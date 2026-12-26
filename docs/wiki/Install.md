# Install

HSM runs with Docker Compose: the HSM server and a Caddy proxy that handles HTTPS and the certificate.
You download two files, set the host name and the certificate mode, and start the stack.

**Before you start:**

- a Linux or Windows host with Docker and Docker Compose 2.23.1 or newer: `docker compose version`
  shows the version, and `docker ps` answers without an error. If Docker is missing, install it
  following the [Docker documentation](https://docs.docker.com/engine/install/);
- ports 80 and 443 free on the host;
- a host name (`<HSM_DOMAIN>`) that resolves to the host, or an IP address.

## Steps

1. **Make a directory and download the files.** HSM keeps its data in folders next to the compose
   file, so use a directory of its own.

   ```bash
   mkdir hsm && cd hsm
   curl -O https://raw.githubusercontent.com/SoftFx/Hierarchical-Sensor-Monitoring/master/docker-compose.yml
   curl -o .env https://raw.githubusercontent.com/SoftFx/Hierarchical-Sensor-Monitoring/master/.env.example
   ```

2. **Choose the certificate mode** and set it in `.env` together with the host name. `HSM_DOMAIN` is
   the bare name or IP address: no `https://`, no port.

   | Your situation | Set in `.env` |
   |---|---|
   | A public host name, and ports 80 and 443 are reachable from the internet | `HSM_CERTIFICATE=letsencrypt-http` |
   | The host is not reachable from the internet, and the name's DNS is at Cloudflare or dynv6 | `HSM_CERTIFICATE=letsencrypt-dns`, `HSM_DNS_PROVIDER=cloudflare` or `dynv6`, and its token: `CF_API_TOKEN` or `DYNV6_API_TOKEN` |
   | A test, or a network where you will trust a private certificate | `HSM_CERTIFICATE=self-signed` |
   | You have a certificate | `HSM_CERTIFICATE=custom`; put the full chain into `CaddyCertificates/cert.pem` and the key into `CaddyCertificates/key.pem` |

   The template selects `letsencrypt-dns`, which does not start without a DNS token. A Cloudflare
   token needs Zone:DNS:Edit and Zone:Zone:Read on the zone.

   Example for a public host:

   ```ini
   HSM_DOMAIN=hsm.example.com
   HSM_CERTIFICATE=letsencrypt-http
   ```

   Keep `.env` private: on Linux, run `chmod 600 .env`. To check the files, run
   `docker compose config --quiet`: it prints nothing when they are valid. An error message can
   quote a value of `.env`, so do not share it. Without `--quiet` the command prints all the values,
   tokens included.

3. **Start the stack.**

   ```bash
   docker compose up -d
   ```

   You should see: two containers, `hsm-server` and `hsm-caddy`. Caddy starts after the server
   reports healthy; `docker ps` shows `hsm-server` as `healthy`.

4. **Secure the server at once.** A new server has the administrator `default` with the password
   `default`, and anyone who can reach it can sign in. Follow the first step of the
   [Security Checklist](Security-Checklist) now.

## Check

From a machine your sources will send from (add `-k` for a self-signed certificate):

```bash
curl -s -o /dev/null -w "%{http_code}\n" https://<HSM_DOMAIN>/api/sensors/testConnection
```

You should see: `200`. The web UI opens at `https://<HSM_DOMAIN>`.

To see which certificate clients get:

```bash
openssl s_client -connect <HSM_DOMAIN>:443 -servername <HSM_DOMAIN> </dev/null 2>/dev/null | openssl x509 -noout -issuer -enddate
```

## What is where

| Folder next to `docker-compose.yml` | Holds |
|---|---|
| `Databases` | Sensor history and all settings stored by the server |
| `DatabasesBackups` | Backups the server makes |
| `Config` | `appsettings.json` and the keys that keep web sessions alive across updates |
| `Logs` | Server logs |
| `LargeFiles` | Large file values such as crash dumps (`HSM_LARGE_FILES` moves it) |
| `CaddyData` | Certificates and Caddy's own data, including its private CA in `self-signed` mode |
| `CaddyCertificates` | Your certificate in `custom` mode |

Stop the stack with `docker compose down`; the data stays in these folders.

## If it fails

| Symptom | What to do |
|---|---|
| `docker compose up` says `Set HSM_DOMAIN` or `Set HSM_CERTIFICATE` | Set both in `.env` next to `docker-compose.yml`. |
| `hsm-caddy` is not created, "dependency failed to start" | The server did not become healthy. Read `Logs/HSM-all-log.txt`; an old database may still be converting: wait until `docker ps` shows `healthy`, then run `docker compose up -d` again. |
| `testConnection` fails, the browser shows no certificate | Run `docker logs hsm-caddy`. For `letsencrypt-http`, DNS must point at the host and ports 80 and 443 must be reachable from the internet. There is no automatic fallback to another mode. |
| Clients refuse the certificate | In `self-signed` mode clients must trust Caddy's CA (`CaddyData/caddy/pki/authorities/local/root.crt`) or allow untrusted certificates. |

More in [Troubleshooting](Troubleshooting).

## See also

- [Upgrade and Roll Back](Upgrade-and-Roll-Back)
- [Backups and Restore](Backups-and-Restore)
- [Security Checklist](Security-Checklist)
- [Choose a Source](Choose-a-Source)
- [Tutorial: Getting Started](Tutorial-Getting-Started)
