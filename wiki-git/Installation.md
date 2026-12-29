# Installation

HSM Server is distributed as a Docker image. This page covers all deployment methods.

---

## Prerequisites

- Docker with Docker Compose v2.23.1 or newer
- Ports 80 and 443 available on the host (443 serves everything: web UI and sensor data ingestion, #1590). The 44330/44333 ports of older versions are no longer used or published (#1696). DNS-01, self-signed, and custom certificate modes do not need port 80 for certificate issuance.

---

## Method 1 — Docker Compose (recommended)

The supported compose file runs HSM behind the ready-made hsmonitoring/hsm-caddy:2.11.4-12 image. You do not build Caddy or its DNS modules locally. Caddy terminates TLS and forwards requests to HSM, which remains reachable only inside the compose network.

Pull requests build and test without publishing. The trusted-master CI workflow publishes only after its checks pass. Versioned image tags are immutable: a Caddy source, configuration, or module update requires a new workflow version and matching compose image tag. The workflow refuses to overwrite an existing version; latest moves only when a new version publishes. After merge, wait for the successful master workflow before deploying a newly introduced tag.

Repository maintainers can use scripts/local-docker-build.ps1 to build the Caddy image locally as hsm-caddy:local for development; its generated Compose override selects that image. Normal installations use the published versioned image and do not build Caddy.

Choose one certificate mode in .env. There is no automatic fallback:

| Mode | Required settings | Behavior |
|---|---|---|
| letsencrypt-http | HSM_DOMAIN | Let's Encrypt HTTP-01/TLS-ALPN; public DNS must point to this host and ports 80/443 must be reachable. |
| letsencrypt | HSM_DOMAIN | Backward-compatible alias for letsencrypt-http. |
| letsencrypt-dns | HSM_DOMAIN, HSM_DNS_PROVIDER, matching provider token | Let's Encrypt DNS-01; inbound port 80 is not required. |
| self-signed | HSM_DOMAIN | Caddy's internal certificate; clients must trust its CA or allow untrusted TLS. |
| custom | HSM_DOMAIN, PEM files | Uses the provided certificate chain and private key from read-only mounted files. |
| Without Caddy | docker-compose.direct.yml | HSM serves its existing PFX certificate directly. |

**1. Download the reference compose file** (the supported file is reproduced in [Reference docker-compose.yml](#reference-docker-composeyml)):

~~~bash
curl -O https://raw.githubusercontent.com/SoftFx/Hierarchical-Sensor-Monitoring/master/docker-compose.yml
~~~

**2. Create the settings file.** Download the commented template next to docker-compose.yml and save it as .env:

~~~bash
curl -o .env https://raw.githubusercontent.com/SoftFx/Hierarchical-Sensor-Monitoring/master/.env.example
~~~

Before the first docker compose up, edit .env: set HSM_DOMAIN to your real host name and, because the template defaults to Cloudflare DNS-01, provide CF_API_TOKEN. The copied template cannot start with its blank token. If inbound HTTP/TLS validation is available and you prefer it, change HSM_CERTIFICATE to letsencrypt-http instead.

For Cloudflare DNS validation (the documented DNS-01 example), use a scoped API token with Zone:DNS:Edit and Zone:Zone:Read for the selected zone:

~~~dotenv
HSM_DOMAIN=hsm.example.com
HSM_CERTIFICATE=letsencrypt-dns
HSM_DNS_PROVIDER=cloudflare
CF_API_TOKEN=your-token
~~~

For dynv6, set HSM_DNS_PROVIDER=dynv6 and provide DYNV6_API_TOKEN. Only the selected provider token is used. Keep .env private: docker compose config expands and prints its values, so do not share that output.

**Stub-zone DNS tokens (optional).** When your Cloudflare token cannot be scoped to the zone of HSM_DOMAIN itself, SoftFx admins issue tokens for a stub zone (`soft-fx.dev`, hosted on Cloudflare) and delegate each challenge name there with a CNAME. Each domain/machine gets its own alias — ask the admins for yours:

| HSM_DOMAIN | Challenge TXT written at |
|---|---|
| `hsm.dev.soft-fx.eu` (dev) | `_acme-challenge.hsm.dev.soft-fx.dev` |
| `hsm.soft-fx.eu` (live) | `_acme-challenge.hsm.soft-fx.dev` |

The admins' table also reserves aliases for the `logs.hsm.*` names, but those sites use the internal CA today; the override applies to the single HSM_DOMAIN certificate only (no per-site mapping). Set it in .env:

~~~dotenv
HSM_DNS_PROVIDER=cloudflare
CF_API_TOKEN=token-scoped-to-the-stub-zone
HSM_DNS_CHALLENGE_OVERRIDE_DOMAIN=_acme-challenge.hsm.dev.soft-fx.dev
~~~

Caddy then writes the DNS-01 TXT record at that alias (a name inside the stub zone) instead of `_acme-challenge.<HSM_DOMAIN>`, and Let's Encrypt follows the CNAME. The token needs Zone:DNS:Edit and Zone:Zone:Read on the stub zone only. Leave the setting empty for the regular scheme, where the TXT record is written at the real `_acme-challenge.<HSM_DOMAIN>` name. The override covers the HSM_DOMAIN certificate only; it does not exist per-site.

If inbound ports are reachable and you do not need DNS-01, use HTTP validation:

~~~dotenv
HSM_DOMAIN=hsm.example.com
HSM_CERTIFICATE=letsencrypt-http
~~~

| Setting | Value |
|---|---|
| HSM_DOMAIN | Bare host name or IP clients use. No https://, port, or path. |
| HSM_CERTIFICATE | letsencrypt-http (or legacy letsencrypt), letsencrypt-dns, self-signed, or custom. |
| HSM_DNS_PROVIDER | cloudflare or dynv6; required only for letsencrypt-dns. |
| HSM_DNS_CHALLENGE_OVERRIDE_DOMAIN | Optional; only for letsencrypt-dns. Full delegated alias (e.g. `_acme-challenge.hsm.dev.soft-fx.dev`) at which the DNS-01 TXT record is written, for tokens scoped to a stub zone. Empty = write the TXT record at `_acme-challenge.<HSM_DOMAIN>`. |
| CF_API_TOKEN | Cloudflare token with DNS edit and zone read access; required only for Cloudflare. |
| DYNV6_API_TOKEN | dynv6 token; required only for dynv6. |

Keep HSM_DOMAIN and HSM_CERTIFICATE in .env for Compose commands. DNS tokens are needed only for DNS-01.

For custom certificates, put the full chain in CaddyCertificates/cert.pem and the matching key in CaddyCertificates/key.pem. Compose mounts this directory read-only at /certs. Renew the files externally, then run docker compose restart caddy; Caddy does not renew custom certificates.

For custom mode, also set HSM_CERTIFICATE=custom in .env:

~~~dotenv
HSM_CERTIFICATE=custom
~~~

**3. Start the server:**

~~~bash
docker compose up -d
~~~

**4. Open the web UI:** https://<HSM_DOMAIN> (port 443).

Default credentials: login default, password default. **Change the password immediately.**

Collectors and agents connect to https://<HSM_DOMAIN> (port 443, the only one).

**5. Check the certificate.** Run on any machine:

~~~bash
openssl s_client -connect hsm.example.com:443 -servername hsm.example.com </dev/null 2>/dev/null | openssl x509 -noout -issuer -enddate
~~~

The issuer identifies the certificate authority; notAfter shows expiry. If there is no output, inspect docker logs hsm-caddy.

### How the certificate is obtained and renewed

**letsencrypt-http (or letsencrypt alias):** Caddy uses HTTP-01 and/or TLS-ALPN validation. Public DNS must resolve to this host, and the relevant public ports must reach Caddy. Certificates and ACME state are kept in CaddyData. Caddy renews automatically and continues serving a still-valid certificate while retrying a failed renewal. If initial issuance fails, HTTPS has no certificate; inspect docker logs hsm-caddy. There is no automatic mode change.

**letsencrypt-dns:** Caddy creates the required DNS TXT challenge using the selected provider token. Incoming HTTP challenge traffic is not required, so a trusted certificate can be issued when the server is behind CGNAT. DNS-01 proves control of the name for issuance only; it does not make HSM reachable from the internet. A/AAAA records, LAN routing, firewall rules, and the external access path remain separate network configuration. When HSM_DNS_CHALLENGE_OVERRIDE_DOMAIN is set, the TXT record is written at that delegated alias (stub-zone scheme) instead of `_acme-challenge.<HSM_DOMAIN>`.

**self-signed:** Caddy issues and renews its internal certificate. Browsers warn unless the Caddy local CA is installed; collectors and agents need their untrusted-certificate option if the CA is not trusted. The CA certificate is stored beside the compose file at CaddyData/caddy/pki/authorities/local/root.crt.

**custom:** Caddy serves the supplied PEM full chain and key. Renew externally and restart Caddy after replacing the files.

### Switching the certificate mode

Edit HSM_CERTIFICATE and any mode-specific settings in .env, then run:

~~~bash
docker compose up -d
~~~

Caddy is recreated and HSM data is untouched. There is no automatic fallback if issuance fails. Fix DNS or inbound reachability for HTTP-01, choose DNS-01 with a provider token, or deliberately select another mode. For custom certificates, install renewed files and restart Caddy. After trusted Let's Encrypt service, browsers may pin HSM_DOMAIN and its subdomains with HSTS for up to 30 days. If you switch to self-signed during that period, those browsers may refuse the web UI without a bypass; use a dedicated HSM hostname and plan certificate-mode changes accordingly.

### Advanced Caddyfile customization

The image includes the supported Caddyfile. The old inline Caddyfile from earlier compose setups is no longer part of the compose file, so copy any settings you still need into your own mounted Caddyfile. To restore customizations such as an ACME contact email, download the bundled file and edit your copy. Keep the global options and HSM routes, including the entrypoint-selected HSM_TLS_SNIPPET import. When a newer image changes the bundled Caddyfile (this release removed the log-store routes, #1594), re-download it and re-apply your edits to the fresh copy: a Caddyfile copied from an older release keeps starting, but a copy still carrying the removed log-store routes keeps refusing them until it is refreshed — its auth gate calls an endpoint the app no longer serves, so clients see the app's 404/redirect (502 only while the app is down). To set the ACME account contact email, add this directive inside the leading global options block:

~~~bash
curl -o Caddyfile https://raw.githubusercontent.com/SoftFx/Hierarchical-Sensor-Monitoring/master/caddy/Caddyfile
~~~

~~~caddyfile
email admin@example.com
~~~

Then create docker-compose.override.yml beside docker-compose.yml:

~~~yaml
services:
  caddy:
    volumes:
      - ./Caddyfile:/etc/caddy/Caddyfile:ro
~~~

Compose automatically combines this override with the reference file. After changing the Caddyfile, the safest option is docker compose restart caddy. To reload without restarting, run the entrypoint wrapper so it selects and exports the configured TLS snippet:

~~~bash
docker exec hsm-caddy hsm-caddy-entrypoint caddy reload --config /etc/caddy/Caddyfile --adapter caddyfile
~~~

A direct docker exec hsm-caddy caddy reload skips the entrypoint; HSM_TLS_SNIPPET is then unset and the Caddyfile cannot select the configured TLS mode. Keep the override file and mount in place for future Compose operations.

### Without Caddy

HSM serves HTTPS itself with its own certificate, exactly as before Caddy was added. Use this if you do not want Caddy, or while Caddy cannot start. Download the second compose file next to the first one. Both use the same data folders, so you can switch in both directions without losing anything:

```bash
curl -O https://raw.githubusercontent.com/SoftFx/Hierarchical-Sensor-Monitoring/master/docker-compose.direct.yml

docker compose down                                 # stop the Caddy stack
docker compose -f docker-compose.direct.yml up -d   # start HSM alone
```

and back:

```bash
docker compose -f docker-compose.direct.yml down
docker compose up -d
```

Collectors and agents use `https://<host>` (the container's single port 443 is published to host 443), with "allow untrusted certificate" unless you installed your own `.pfx` (see [Server Configuration](Server-Configuration)).

### Reference docker-compose.yml

This is the supported setup, the same file as [`docker-compose.yml`](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/blob/master/docker-compose.yml) in the repository:

```yaml
# HSM Server behind Caddy. Everyone runs the same stack with `docker compose up -d`.
#
# Caddy terminates TLS for clients and obtains/renews the certificate by itself. HSM keeps
# serving HTTPS with its own (self-signed by default) certificate, reachable only inside the
# compose network; Caddy connects to it without verifying that certificate.
# SETTINGS: choose a certificate mode in `.env`; compose refuses to start without HSM_DOMAIN
# and HSM_CERTIFICATE. Start from the template: `cp .env.example .env`, then edit it.
#
#   HSM_DOMAIN       the address clients use: a bare DNS name or IP address
#                    (no https://, no port). Examples: hsm.example.com, 10.0.0.5
#
#   PORTS            80/443 are the stack's only client-facing ports. 443 serves EVERYTHING
#                    (Web UI + Sensor API) through the app's single listener (#1590).
#                    The 44330/44333 ports of the old two-port scheme are no longer
#                    published: point every client still using them at 443.
#
#   HSM_CERTIFICATE  which certificate clients get:
#     letsencrypt    backward-compatible alias for letsencrypt-http
#     letsencrypt-http trusted certificate from Let's Encrypt using HTTP-01/TLS-ALPN. Needs a
#                    public DNS name and ports 80/443 open. There is no automatic fallback.
#     letsencrypt-dns trusted Let's Encrypt certificate using a DNS challenge. Also set
#                    HSM_DNS_PROVIDER=cloudflare and CF_API_TOKEN, or
#                    HSM_DNS_PROVIDER=dynv6 and DYNV6_API_TOKEN. Port 80 is not required.
#                    Optional: HSM_DNS_CHALLENGE_OVERRIDE_DOMAIN delegates the challenge
#                    TXT to a stub-zone alias (see .env.example); leave empty for none.
#     self-signed    Caddy's own certificate. Browsers warn; collectors/agents need
#                    "allow untrusted certificate".
#     custom         your PEM certificate and key at CaddyCertificates/cert.pem and key.pem.
#                    Renewal and `docker compose restart caddy` are your responsibility.
#
# SWITCHING: edit .env and run `docker compose up -d` (Caddy is recreated; HSM data is untouched).
# WITHOUT CADDY (HSM's own PFX certificate, as before): use docker-compose.direct.yml instead.
# Collectors and agents connect to https://<HSM_DOMAIN> (port 443, the only one).
#
# The app listens on Kestrel.Port (default 443, Config/appsettings.json) INSIDE the
# compose network; pre-#1590 SensorPort/SitePort keys there are ignored with a startup
# warning and dropped on the first resave.
#
# The image is published by CI (server-build.yml). To run a build from local sources instead,
# publish it to this exact tag first:
#   dotnet publish src/server/HSMServer/HSMServer.csproj -c Release --os linux --arch x64 \
#     -p:PublishProfile=DefaultContainer -p:ContainerImageName=hsmonitoring/hierarchical_sensor_monitoring
# That publish cannot carry the image's HEALTHCHECK (the .NET SDK has no property for it), so add
# it the way CI does, or use scripts/local-docker-build.ps1, which does both steps:
#   docker build --build-arg BASE_IMAGE=hsmonitoring/hierarchical_sensor_monitoring:latest \
#     -t hsmonitoring/hierarchical_sensor_monitoring:latest \
#     -f docker_scripts/HSMserver/Dockerfile.healthcheck docker_scripts/HSMserver
#
# PRODUCT LOGS (optional, ADR-0026): the bundled log store runs only with the product-logs
# profile; without it this file starts exactly app and caddy. See .env.example.

# Every container's own output (docker logs): Docker's json-file driver keeps it unbounded by default; these
# limits keep at most 3 files of 50 MB per container. HSM's own logs are files under ./Logs; this output repeats the general one.
x-hsm-logging: &hsm-logging
  driver: json-file
  options:
    max-size: '50m'
    max-file: '3'

# The bundled log store's instances (below) differ only in their class, retention and disk cap.
x-hsm-log-store: &hsm-log-store
  image: 'victoriametrics/victoria-logs:v1.55.0'
  restart: unless-stopped
  profiles: ['product-logs']
  # The image has no shell, so there is no healthcheck; HSM reads /health of each class.
  mem_limit: '${HSM_LOGS_MEMORY_LIMIT:-2g}'
  logging: *hsm-logging

services:
  app:
    image: 'hsmonitoring/hierarchical_sensor_monitoring:latest'
    container_name: hsm-server
    restart: unless-stopped
    user: '0'
    logging: *hsm-logging
    # No ports: HSM is reachable only through caddy.
    healthcheck:
      # Byte-identical to the one the image itself now carries (#1465, see
      # docker_scripts/HSMserver/Dockerfile.healthcheck); scripts/check-healthcheck-sync.py fails
      # the build if the two ever differ. It is repeated here only so this file also works with an
      # image published before #1465: `depends_on: service_healthy` below refuses to start caddy
      # ("container hsm-server has no healthcheck configured") when neither the image nor this
      # file defines one. Verified against the published 3.41.5, which has wget but no healthcheck.
      # (An image older than ~3.41 has no wget either; with one of those, pin an older compose file.)
      # Kestrel opens its ports only after the database has loaded, so a 200 means loaded AND
      # serving; a listening but wedged server fails this probe, while the TCP connect used here
      # before reported it healthy.
      test: ['CMD-SHELL', 'wget --quiet --tries=1 --timeout=4 --no-check-certificate --output-document=/dev/null https://127.0.0.1:443/api/sensors/testConnection || exit 1']
      interval: 5m
      timeout: 5s
      # Budget before caddy is skipped for good (see depends_on below): ~20 min on Docker
      # Engine 25+ (start_period + (retries - 1) x interval = 10 min + 2 x 5 min, because it
      # probes every start-interval while starting), up to 25 min (10 min + 3 x 5 min) on an
      # older daemon. A
      # database that needs longer: change start_period in this block. The block sets every field,
      # so it works with any image. A trimmed override that sets start_period alone works only
      # with an image that carries the healthcheck - not with 3.41.5, where it would leave the
      # container with no check at all. (Moving the repo default means both copies, or the sync
      # check fails.)
      # One known case: an install with legacy SensorValues_* folders rewrites all of them before
      # HSM listens. That migration continues in the container even after the budget runs out —
      # wait for it to finish (`docker ps` shows healthy again), then `docker compose up -d` again.
      retries: 3
      start_period: 10m
    environment:
      # Trust X-Forwarded-For only from the compose network, whose only other member is caddy.
      Kestrel__TrustedProxies__0: 'attached-networks'
      # SSO client secret (#1782), read from the environment only; empty = unused. SSO itself is
      # switched on in the Oidc section of Config/appsettings.json.
      Oidc__ClientSecret: '${HSM_OIDC_CLIENT_SECRET:-}'
      # The address of the web UI in alert messages: $link of a File sensor (#1886) is https://<HSM_DOMAIN>/Home/<id>.
      HSM_DOMAIN: '${HSM_DOMAIN:-}'
      # HSM's general log in this container's output too, one JSON object a line. Product logs read it from there:
      # the built-in "HSM Server template" names the container hsm-server.
      Logs__Console: 'true'
      # Product logs, bundled store (#2036): the switch (LogStore.Mode = Bundled in Config/appsettings.json takes
      # effect only with HSM_LOGS_MODE=bundled), and the retention and disk cap of each class, the same values its
      # store runs with. HSM tells agents to keep an uploaded log file at least that long; the disk cap is only shown
      # (the admin page, #2043).
      HSM_LOGS_MODE: '${HSM_LOGS_MODE:-}'
      HSM_LOGS_SHORT_RETENTION: '${HSM_LOGS_SHORT_RETENTION:-60d}'
      HSM_LOGS_LONG_RETENTION: '${HSM_LOGS_LONG_RETENTION:-365d}'
      HSM_LOGS_SHORT_MAX_DISK: '${HSM_LOGS_SHORT_MAX_DISK:-50GiB}'
      HSM_LOGS_LONG_MAX_DISK: '${HSM_LOGS_LONG_MAX_DISK:-50GiB}'
    volumes:
      - ./Logs:/app/Logs
      - ./Config:/app/Config
      - ./Databases:/app/Databases
      - ./DatabasesBackups:/app/DatabasesBackups
      # Large file values (#1882): HSM keeps uploads and finished archives here. Caddy reads
      # its archives/ subtree (below); both mounts come from HSM_LARGE_FILES, so they cannot
      # point at different folders.
      - '${HSM_LARGE_FILES:-./LargeFiles}:/app/LargeFiles'

  caddy:
    image: 'hsmonitoring/hsm-caddy:2.11.4-12'
    container_name: hsm-caddy
    restart: unless-stopped
    logging: *hsm-logging
    depends_on:
      app:
        condition: service_healthy
    environment:
      # Tokens are passed through the environment, not written into the Caddyfile, and Caddy config
      # persistence is disabled. Keep .env private and do not share docker compose config output.
      HSM_DOMAIN: '${HSM_DOMAIN:?Set HSM_DOMAIN in .env next to docker-compose.yml}'
      HSM_CERTIFICATE: '${HSM_CERTIFICATE:?Set HSM_CERTIFICATE in .env - see its comments}'
      HSM_DNS_PROVIDER: '${HSM_DNS_PROVIDER:-}'
      CF_API_TOKEN: '${CF_API_TOKEN:-}'
      DYNV6_API_TOKEN: '${DYNV6_API_TOKEN:-}'
      # Optional (#1585): stub-zone alias for the DNS-01 TXT record; empty = write it at
      # _acme-challenge.<HSM_DOMAIN> as before.
      HSM_DNS_CHALLENGE_OVERRIDE_DOMAIN: '${HSM_DNS_CHALLENGE_OVERRIDE_DOMAIN:-}'
      # Product logs (#2036): the write routes of the bundled store open only with bundled; the
      # logins in Config/LogStoreSecrets alone open nothing.
      HSM_LOGS_MODE: '${HSM_LOGS_MODE:-}'
    ports:
      - '80:80'
      - '443:443'
    volumes:
      - ./CaddyData:/data
      - ./CaddyCertificates:/certs:ro
      # Finished large file archives, read-only: Caddy serves one only when HSM answers a
      # checked download with an instruction naming it (#1885).
      - '${HSM_LARGE_FILES:-./LargeFiles}/archives:/srv/hsm-archives:ro'
      # Product logs, bundled store (#2036): the write logins HSM keeps, read-only. Caddy opens the
      # write route of a class only with HSM_LOGS_MODE=bundled and logins for it in this folder.
      - ./Config/LogStoreSecrets:/run/hsm-log-secrets:ro

  # Product logs, bundled store (ADR-0026, #2036): one VictoriaLogs per storage class, started only
  # with COMPOSE_PROFILES=product-logs in .env; HSM_LOGS_MODE=bundled in .env and LogStore.Mode =
  # Bundled in Config/appsettings.json switch HSM and Caddy to it.
  # Not published: hosts write through Caddy (/logs/<class>/insert/jsonline, a write login per
  # class and tenant), HSM reads inside this network.
  # Retention and disk cap are read at start:
  # change them in .env and run `docker compose up -d`, which recreates the instance.
  logs-short:
    <<: *hsm-log-store
    container_name: hsm-logs-short
    command:
      - '-storageDataPath=/vl'
      - '-http.pathPrefix=/logs/short'
      - '-retentionPeriod=${HSM_LOGS_SHORT_RETENTION:-60d}'
      - '-retention.maxDiskSpaceUsageBytes=${HSM_LOGS_SHORT_MAX_DISK:-50GiB}'
      - '-inmemoryDataFlushInterval=1s'
      - '-search.maxQueryLen=${HSM_LOGS_MAX_QUERY_LEN:-256KiB}'
      - '-search.maxQueryDuration=${HSM_LOGS_MAX_QUERY_DURATION:-30s}'
      - '-search.maxConcurrentRequests=${HSM_LOGS_MAX_CONCURRENT_QUERIES:-4}'
      - '-search.maxQueueDuration=10s'
    volumes:
      - '${HSM_LOGS_DATA:-./LogStore}/short:/vl'

  logs-long:
    <<: *hsm-log-store
    container_name: hsm-logs-long
    command:
      - '-storageDataPath=/vl'
      - '-http.pathPrefix=/logs/long'
      - '-retentionPeriod=${HSM_LOGS_LONG_RETENTION:-365d}'
      - '-retention.maxDiskSpaceUsageBytes=${HSM_LOGS_LONG_MAX_DISK:-50GiB}'
      - '-inmemoryDataFlushInterval=1s'
      - '-search.maxQueryLen=${HSM_LOGS_MAX_QUERY_LEN:-256KiB}'
      - '-search.maxQueryDuration=${HSM_LOGS_MAX_QUERY_DURATION:-30s}'
      - '-search.maxConcurrentRequests=${HSM_LOGS_MAX_CONCURRENT_QUERIES:-4}'
      - '-search.maxQueueDuration=10s'
    volumes:
      - '${HSM_LOGS_DATA:-./LogStore}/long:/vl'
```

What must stay as it is, if you ever adapt it:

| Part | Why |
|---|---|
| No ports on app | HSM is reachable only through Caddy in this compose setup. |
| `healthcheck` on `app` + `condition: service_healthy` | Caddy starts only when HSM is serving. The check is an HTTPS request to the Sensor API every 5 min: `docker ps` shows `starting`, then `healthy`, and `unhealthy` if the server stops answering. From this version on the HSM image carries the same check itself, so any deployment — including `docker-compose.direct.yml` and a plain `docker run` — shows HSM's health; the copy here is kept identical so this file also works with an older image. HSM gets 10 minutes to load its database, plus 3 failed probes; past that `app` is `unhealthy`, `docker compose up` reports "dependency failed to start" and Caddy is not created. A database that needs longer: raise `start_period`. A very old installation converts its history on the first start of a new version, which can take longer than that. The conversion keeps running inside the container: wait until `docker ps` shows `hsm-server` healthy again (`Now listening` shows up in `Logs/HSM-all-log.txt` and in `docker logs hsm-server`), then run `docker compose up -d` again — repeating it earlier gives the same error, and restarting the container only starts the conversion over. |
| `logging` on `app` and `caddy` | Caps what Docker keeps of each container's output (`docker logs`): at most 3 files of 50 MB per container. Without it that file grows for as long as the container lives. HSM's own logs under `Logs/` are separate. The cap is fixed when a container is created, so it applies to containers created after this block was added; `docker compose up -d` recreates both services when their definition changes — that recreate restarts `hsm-server` (normal startup and database load, the healthcheck budget above applies) and reloads `hsm-caddy`, so pick the moment like for any server restart. |
| Every site proxies to the single upstream app:443 | The web UI and the Sensor API share one listener (#1590), so 443 serves both. There are no sites for the old 44330/44333 ports any more (#1696): a client still pointed at one gets a refused connection. |
| tls_insecure_skip_verify on the upstream | HSM serves its own HTTPS certificate inside the compose network. |
| HSM_DOMAIN and HSM_CERTIFICATE in Caddy's environment | The entrypoint validates the mode and selects exactly one TLS source. No automatic fallback is used. |
| Provider tokens passed as container environment | The Caddyfile reads secrets from the process environment; they are not written into its configuration or persisted Caddy state. Compose-rendered config can reveal values, so do not share it. |
| persist_config off and no Caddy access log | Expanded configuration is not persisted, and request headers that may contain HSM access keys are not recorded. |
| ./CaddyData:/data | Keeps ACME accounts and certificates across restarts and updates. |
| ./CaddyCertificates:/certs:ro | Supplies custom PEM files without allowing the container to modify them. |
| Pinned hsmonitoring/hsm-caddy:2.11.4-12 | Provides Caddy 2.11.4 with Cloudflare v0.2.4 and dynv6 DNS modules; forwards every site to the app's single 443 listener (#1590); passes the client Host header to HSM so login redirects stay client-reachable; supports the stub-zone DNS-01 override (#1585); serves large file archives on HSM's answer from a read-only view of the archives folder (#1885); opens the product-logs write route of a storage class only when HSM has created write logins for it (#2036), and beside it the read route and vmui for the readers HSM's read gate lets in (#2039); users do not build locally. |
| ./Config/LogStoreSecrets:/run/hsm-log-secrets:ro | Product logs, bundled store only: the write logins HSM generates, one per storage class and tenant. Caddy opens a write route only with `HSM_LOGS_MODE=bundled` in `.env`; files left there after the store is turned off open nothing. |
| logs-short, logs-long (profile product-logs) | Optional bundled log store (#2036): one VictoriaLogs per storage class, started only with `COMPOSE_PROFILES=product-logs` in `.env`, and used with `HSM_LOGS_MODE=bundled` there plus `LogStore.Mode = Bundled` in `Config/appsettings.json`. Not published: hosts write through Caddy at `/logs/<class>/insert/jsonline` with a write login; HSM reads inside the compose network. Retention, disk cap and query limits come from `.env` (see `.env.example`). |
| Published ports 80, 443 | 443 is the one address for everything (web UI, ingestion, downloads); 80 serves the ACME HTTP-01 challenge and the redirect to HTTPS. Downloaded agent bundles point at 443. |

### Internal DNS name

A publicly trusted Let's Encrypt certificate needs a publicly registered DNS name. DNS-01 can validate it using a TXT record even when the HSM host is behind CGNAT or has no inbound port 80. This validates the name for issuance only: external clients still need a working route, public address, firewall/NAT path, and matching A/AAAA records to reach the service. For a private-only name that Let's Encrypt cannot validate, use self-signed or a suitable custom certificate. When clients need to trust Caddy's internal CA, install CaddyData/caddy/pki/authorities/local/root.crt on those clients.

### Moving an existing installation to Caddy

Nothing changes on the HSM side: it keeps its data, settings and own certificate.

**Before you stop the old stack**, check ports `80` and `443`:

- **They must be free on the host.** If they are taken, Caddy cannot start after the old stack is already down. In that case, run [without Caddy](#without-caddy) until the ports are free.
- **They become open to the network.** Docker publishes ports past host firewalls such as `ufw`. If the server must not be reachable on these ports, use `self-signed` and remove the `80:80` and `443:443` lines from the `caddy` service.

Then replace your `docker-compose.yml` with the reference one, create the `.env` file (step 2 above), and restart:

```bash
docker compose down
docker compose up -d
```

Check the certificate (step 5 above). What happens to existing clients:

- **Clients that use `HSM_DOMAIN`** (`https://hsm.example.com`) get the new certificate. With `letsencrypt` it is trusted, so for them you can switch off "Allow untrusted server certificate".
- **Clients that use any other address**, such as the server's IP or a short internal name, keep working, including already distributed agent bundles. They receive the `HSM_DOMAIN` certificate, which does not match their address, so they must keep "allow untrusted certificate" on. To give them the trusted certificate, switch them to the `HSM_DOMAIN` address. For agents, set **Agent connection URL** (Configuration → Agent) to `https://<HSM_DOMAIN>` and redistribute the bundles.

---

## Method 2 — docker run (manual)

**1. Pull the image:**

```bash
docker pull hsmonitoring/hierarchical_sensor_monitoring:latest
```

**2. Run the container.** Without Caddy in front, HSM serves HTTPS itself with a built-in self-signed certificate (or your own, see [Server Configuration](Server-Configuration)).

```bash
docker run -u 0 -d \
  --restart unless-stopped \
  -v /host/path/Logs:/app/Logs \
  -v /host/path/Config:/app/Config \
  -v /host/path/Databases:/app/Databases \
  -v /host/path/DatabasesBackups:/app/DatabasesBackups \
  -v /host/path/LargeFiles:/app/LargeFiles \
  -p 443:443 \
  hsmonitoring/hierarchical_sensor_monitoring:latest
```

Replace `/host/path/` with an actual directory on your machine.

**Windows example:**

```bash
docker run -u 0 -d ^
  --restart unless-stopped ^
  -v C:\HSM\Logs:/app/Logs ^
  -v C:\HSM\Config:/app/Config ^
  -v C:\HSM\Databases:/app/Databases ^
  -v C:\HSM\DatabasesBackups:/app/DatabasesBackups ^
  -v C:\HSM\LargeFiles:/app/LargeFiles ^
  -p 443:443 ^
  hsmonitoring/hierarchical_sensor_monitoring:latest
```

---

## Method 3 — Script

Ready-made scripts are available in the repository:

**PowerShell (Windows):**

Download and run [`docker_scripts/HSMserver/server_load.ps1`](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/blob/master/docker_scripts/HSMserver/server_load.ps1)

```powershell
.\server_load.ps1
```

**Bash (Linux/macOS):**

Download and run [`docker_scripts/HSMserver/load.sh`](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring/blob/master/docker_scripts/HSMserver/load.sh)

```bash
chmod +x load.sh && ./load.sh
```

The scripts pull the latest image and start the container with the correct volume and port mappings.

---

## Volume Mounts — Important

Always mount these directories. Without them, **all data is lost** when the container is stopped or updated:

| Host path | Container path | Contents |
|---|---|---|
| `./Logs` | `/app/Logs` | Application logs |
| `./Config` | `/app/Config` | `appsettings.json`, TLS certificates, Data Protection keys (`DataProtection-Keys/`, keep login sessions valid across updates) |
| `./CaddyData` | `/data` (caddy) | Caddy's certificates and Let's Encrypt account (compose only) |
| `./Databases` | `/app/Databases` | All sensor data (LevelDB) |
| `./DatabasesBackups` | `/app/DatabasesBackups` | Automatic database backups |
| `./LargeFiles` | `/app/LargeFiles` | Large files of File sensors (dumps): not a database and not in the backups |

> The `Databases` volume is the most critical — it contains all sensor history and configuration. Never remove it without a backup.

---

## Ports

| Port | Protocol | Purpose |
|---|---|---|
| `443` | HTTPS | Everything — web UI, sensor data ingestion (DataCollector, REST API), management API, downloads (#1590) |
| `80` | HTTP | Let's Encrypt domain check and redirect to HTTPS (compose only; can be removed for IP-address setups) |

With Docker Compose, HSM is reachable only through Caddy, and Caddy publishes these ports. 443 is the primary address; downloaded agent bundles point at it. If you must use another host port, change the left side of the mapping in the `caddy` service and set **Agent connection URL** (Configuration → Agent) to the new address, e.g. `https://hsm.example.com:44331`.

For `docker run`, change the mapping and `Config/appsettings.json`:

```yaml
ports:
  - '44331:443'   # host port : container port
```

```json
"Kestrel": {
  "Port": 443
}
```

Note: the `Kestrel` config defines the single port the server listens on inside the container (the pre-#1590 `SensorPort`/`SitePort` keys are ignored with a startup warning and dropped). The left side of the Docker port mapping is what you expose on the host.

---

## Updating

To update to the latest version:

```bash
# Replace the compose file first (mandatory since #1590 — see the note below)
curl -O https://raw.githubusercontent.com/SoftFx/Hierarchical-Sensor-Monitoring/master/docker-compose.yml

# Pull the new images (HSM and Caddy)
docker compose pull

# Restart with Docker Compose (data is preserved in volumes)
docker compose down
docker compose up -d
```

Without Caddy, add `-f docker-compose.direct.yml` to each `docker compose` command and re-download that file the same way. With `docker run`, stop and remove the old container, then run the `docker run` command again. Volumes are not affected.

Coming from a version older than #1590 (two ports), replace the compose files and the image together. The old compose healthcheck probes `https://127.0.0.1:44330` and the old Caddy image dials `app:44330`/`app:44333`, ports the new app image no longer listens on, so old files plus the new image leave the stack unhealthy (502s, ingestion included). In the other direction, the new compose files probe and dial `app:443`, so they need the new image — deploy the files and the image together.

Firewall note (#1590): the old split — 44330 (ingestion) exposed, 44333 (web UI) kept internal — no longer exists. One port, 443, serves the login page, the management API, MCP and ingestion alike; restrict it at the firewall if you relied on the split.

**Breaking change (#1696): ports 44330 and 44333 are gone.** The compose files no longer publish them and hsm-caddy 2.11.4-8 has no sites for them, so once you replace the compose files only 443 answers. A client still pointed at an old port gets a refused connection, and the server cannot see or log it. What to do:

- **Before replacing the compose files, point every client at 443**: collectors (`Port = 443`, or the port-less `https://<HSM_DOMAIN>`), HSM Agents and Linux probes (`"port": 443` in their config, or reinstall from a freshly downloaded bundle), Grafana datasources, scripts and bookmarks.
- **HSM Agent 0.5.50 and later moves by itself**: when its configured 44330/44333 stops answering and the server answers on 443, the service rewrites its `config.json` to port 443, logs the move and restarts. Older agents only log `Could not connect to server`. To let them update themselves first, pull a server image that bundles agent 0.5.50 or later while the old ports still answer (keep your current compose file for that step), wait until the agents report the new version, and replace the compose file afterwards.
- **If some clients cannot be repointed in time**, keep an old port open yourself: in a `docker-compose.override.yml` next to the compose file, add `- '44330:443'` (and/or `- '44333:443'`) to the `ports` of the `caddy` service. The connection then lands on Caddy's 443 listener. This is your own temporary mapping, not an address HSM supports or tests; remove it when the last client has moved.
- A server that runs without the compose stack and is deliberately pinned to an old port (`Kestrel.Port`) is not affected.

Update note (#1594): the VictoriaLogs log-storage stack is removed — the `logs` compose profile (victorialogs + vlagent), the `HSM_STRUCTURED_LOGS` structured JSON log, and the `/logs/` read routes no longer exist, and nothing replaces them. After replacing docker-compose.yml, stop and remove the two containers (`docker rm -f hsm-victorialogs hsm-vlagent`); both named volumes may be deleted to reclaim disk — data in `victorialogs-data` is lost by design, while the text logs under `Logs/` (and `Logs/Archives/`) stay on disk untouched. Also delete the structured-log JSON files the old pipeline wrote — nothing rotates them anymore, so they would sit in `Logs/` forever (up to ~6 GiB): `rm -f Logs/HSM-structured-log-current.json Logs/Archives/HSM-structured-log-*.json`. Leftover `.env` keys (`COMPOSE_PROFILES`, `VL_RETENTION_*`, `HSM_STRUCTURED_LOGS`) are inert and can be dropped.

Update note (#1633): login sessions and forms opened before an update are preserved from this version on — the server keeps its cookie-encryption keys (Data Protection) on the mounted `Config` volume in `Config/DataProtection-Keys/` instead of inside the container, where a recreate threw them away (before, every update forced everyone to re-login and invalidated open forms; `Logs/HSM-error-log.txt` showed `The key {...} was not found in the key ring`). The update **to** this version still logs everyone out one last time: the first key in the new location is generated on first start. Do not delete the `DataProtection-Keys` folder afterwards — later updates keep sessions alive precisely because of it. No compose change is needed: `Config` is already mounted.

---

## First Login

After starting the server, open `https://<HSM_DOMAIN>` (compose) or `https://localhost` (`docker run`).

- Username: `default`
- Password: `default`

Go to **Account → Settings** and change the password before doing anything else.

---

## Next Steps

- [Server Configuration](Server-Configuration) — ports, TLS, backups, Telegram bot
- [Getting Started](Getting-Started) — create a product and send your first sensor value
