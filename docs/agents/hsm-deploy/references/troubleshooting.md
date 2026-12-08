# Troubleshooting the remote compose stack

Known failure modes of the HSM compose stack (source: `aicontext/architecture/docker.md`,
`wiki-git/Installation.md`). Read this before retrying anything — several wrong-looking
states are normal, and one common failure is made worse by restarting.

Shared by the `hsm-deploy-dev` and `hsm-deploy-live` skills.

**File set for every command below.** Any compose command that operates the stack
must carry the machine's full `-f` list: `docker-compose.yml`, plus
`docker-compose.override.yml` when present, plus `docker-compose.version.yml` when
a pin exists. A bare `docker compose up -d` skips the last two — on a machine with
an override it drops the custom mounts, and on a pinned machine it re-resolves
`app` to `latest` and **recreates `hsm-server`**, silently undoing the pin (and,
mid database migration, restarting it). Build the list once and reuse it:

```bash
cd <dir> && F="-f docker-compose.yml"; [ -f docker-compose.override.yml ] && F="$F -f docker-compose.override.yml"; [ -f docker-compose.version.yml ] && F="$F -f docker-compose.version.yml"; docker compose $F up -d
```

## `docker compose up` fails: "dependency failed to start: container hsm-server is unhealthy"

The app healthcheck gives the database load ~20 min (Docker 25+) / ~25 min (older
daemon) before declaring failure, and Caddy is created only after the app is healthy.
The most common real cause on a long-lived install: a **legacy `SensorValues_*`
database migration** running inside the container. It rewrites the whole history
before Kestrel starts listening, and it keeps running even after compose gave up.

Recovery: wait, do not restart.

```bash
ssh -p <port> <ssh> 'grep -h "Now listening" <dir>/Logs/HSM-all-log.txt | tail -1'
ssh -p <port> <ssh> 'docker inspect hsm-server --format "{{.State.Health.Status}}"'
```

`docker logs hsm-server` is not where to watch: HSM clears the console providers and
logs only to `Logs/` (nlog.config), so it stays empty in normal operation. `Now listening`
appears in the mounted `<dir>/Logs/HSM-all-log.txt` as soon as Kestrel listens; health
turns `healthy` on the next probe, which can be up to 5 min away. When the file shows
`Now listening` and health is `healthy`, run `up -d` again with the machine's full `-f`
file set (see the top of this file) — it then only creates Caddy.
**Restarting `hsm-server` during the migration starts the migration over.** Re-running
`up -d` while it is still migrating fails the same way; that is expected, not a new
error.

For a database that legitimately needs longer than the budget, raise `start_period`
in a full `healthcheck:` block in the machine's `docker-compose.override.yml` —
not in the base `docker-compose.yml`, which the update flow re-syncs from
`origin/master` and would silently revert the edit on the next update. Keep the
whole block (a trimmed override on an image without its own healthcheck leaves no
check at all, and `depends_on` then fails instantly) and apply it with the full
`-f` file set from the top of this file.

## `hsm-server` stays `starting` for many minutes

`starting` means the probe inside the start period has not passed yet: normal while
LevelDB loads (seconds for a current-format tree, longer for a big one; the probe
interval is 5 min, so a healthy container can sit in `starting` up to that long).
`unhealthy` past ~20–25 min is the signal to investigate logs.

## Web UI / API answers 502, collectors fail

Caddy is the only public entry (`app` publishes no ports). During an app restart
Caddy waits up to 30 s per request (`lb_try_duration`), so a brief 502 window right
after `up -d` can happen; persistent 502 means the app is down:

```bash
ssh -p <port> <ssh> 'docker ps --format "{{.Names}}\t{{.Status}}" | grep hsm-'
ssh -p <port> <ssh> 'docker logs hsm-caddy --tail 30'
ssh -p <port> <ssh> 'docker logs hsm-server --tail 30'
```

## curl from the Windows workstation fails on port 443

Git Bash's `curl.exe` (Windows build, schannel TLS) reports a plain connection refused
as `schannel: failed to receive handshake` with HTTP code `000` — observed on the dev
workstation where nothing listens on 443 at all (the local-dev compose override,
docker-compose.local.yml, publishes only loopback 443). So a workstation-side
`000` says little about the server: verify from the machine itself (the skills' verify
commands already run there over ssh) or from a browser before investigating the server.

## Certificate problems after switching modes

There is no automatic fallback between certificate modes — a failed Let's Encrypt
issuance leaves HTTPS without a certificate rather than silently downgrading. Check
`docker logs hsm-caddy`; fix DNS/reachability (HTTP-01) or the provider token (DNS-01),
then `up -d` with the machine's full `-f` file set to recreate Caddy. Mode is
switched by editing `.env` (user's file — never edit it yourself) followed by the
same `up -d`.

## Old `.env` after a compose file upgrade

New compose features default off when `.env` predates them — an upgrade then silently
runs without them. Compare **key names only** (never values — `.env` holds tokens;
extract the names, never `cat` the file into the chat):

```bash
ssh -p <port> <ssh> "sed -n 's/^\([A-Za-z_][A-Za-z0-9_]*\)=.*/\1/p' <dir>/.env | sort"
git show origin/master:.env.example | sed -n 's/^\([A-Za-z_][A-Za-z0-9_]*\)=.*/\1/p' | sort
```

- Removed log-storage keys (`COMPOSE_PROFILES`, `VL_RETENTION_*`, `HSM_STRUCTURED_LOGS`)
  in an old `.env` are inert since #1594 — the stack no longer exists; the keys can be
  dropped, and `hsm-victorialogs`/`hsm-vlagent` containers from before the upgrade can
  be removed (`docker rm -f hsm-victorialogs hsm-vlagent`) together with their named
  volumes. The orphaned structured-log JSON files under `Logs/` need the same one-time
  cleanup — see "Disk pressure".

Ask the user to add the missing keys themselves; `up -d` with the machine's full
`-f` file set applies.

## Caddy image never updates

`hsmonitoring/hsm-caddy` is version-pinned **in the
compose file itself**; `docker compose pull` alone never moves it. Updating the
remote `docker-compose.yml` from `origin/master` (the compose-file sync step of the
update flow) is how the pinned version advances. Versioned tags are immutable — if the
pulled caddy tag does not exist yet, the master CI workflow that publishes it has not
finished; wait for it.

## Rollback to the previous app version

The previous image stays on the host until pruned. The reliable handle on it is the
image ID the update flow's step 1 recorded before the deploy ("Record the image ID
for the before/after check"). A `docker images | grep hierarchical_sensor_monitoring`
lookup misses it in the common `latest` case — once `docker compose pull` moved the
tag, the old image dangles as `<none>:<none>`; when the step-1 ID is unavailable,
list candidates without the repository filter:

```bash
ssh -p <port> <ssh> 'docker images -a --format "{{.ID}}\t{{.Repository}}:{{.Tag}}\t{{.CreatedSince}}" | head -20'
```

Then on the remote, create (or edit) `docker-compose.version.yml` with
`services: { app: { image: 'hsmonitoring/hierarchical_sensor_monitoring:<older-tag>' } }`
(or pin by digest — `…hierarchical_sensor_monitoring@sha256:…`, the separator is
`@`, not `:`) and run `up -d` with the full `-f` list — base,
`docker-compose.override.yml` when present, then the pin:
```bash
ssh -p <port> <ssh> 'cd <dir> && F="-f docker-compose.yml"; [ -f docker-compose.override.yml ] && F="$F -f docker-compose.override.yml"; F="$F -f docker-compose.version.yml"; docker compose $F up -d app'
```
(If the old version only survives as an image ID, `docker tag <id> hsmonitoring/rollback:<date>`
first and pin that.) Rollback is a decision for the user — offer it, do not decide it.

## Disk pressure

Images share the host filesystem with the bind-mounted data directories. Check with
`df -h <dir>`. The app's text log archives under `Logs/Archives/` are self-capped at
60 files per target (ADR-0011). Two #1594 leftovers are NOT covered by that cap and
need one-time manual removal: the structured-log JSON files (`Logs/HSM-structured-log-current.json`
and `Logs/Archives/HSM-structured-log-*.json`, up to ~6 GiB — their NLog target was
deleted, so nothing ever rotates them; `rm -f` them once), and the two removed
log-store containers with their named volumes — see the note under
"Old `.env` after a compose file upgrade".

Docker's own log of container output (`docker logs`, under `/var/lib/docker/containers/`)
is capped by the `logging` block of both compose files: 50 MB x 3 files per container.
A container created before that block has no cap until it is recreated — `up -d` recreates
a service whose definition changed, which here means both: `hsm-server` restarts with its
normal startup and database load (the health budget of the first section above), and
`hsm-caddy` reloads. Pick the moment like for any server restart: the Sensor API and the
Web UI are unavailable while the database loads, and collectors queue or retry.

## `docker compose pull` fails (rate limit / network)

Docker Hub anonymous pull limits or a flaky link — retry later or have the user
`docker login` on the remote. Never "fix" this by switching image sources.
