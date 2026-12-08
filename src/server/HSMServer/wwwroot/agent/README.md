# Agent binary drop-point

The per-product download endpoint (`GET /api/agent/installer?productId=…`, epic #1167 W6/W7) serves a
zip containing the prebuilt **`hsm-agent.exe`** from this directory, plus a generated `config.json` and
install scripts.

Publish the released `hsm-agent.exe` here as `wwwroot/agent/hsm-agent.exe`, with its release
signature `hsm-agent.exe.sig` beside it (#2117). Until the binary is
present the endpoint returns HTTP 503 with a clear message — the rest of the download flow (config +
scripts) is exercised by unit tests.

The exe is served **byte-identical** to the published, release-signed binary; only `config.json` is generated
per product (Authenticode invariant).

## What is generated vs. checked in

`hsm-agent.exe`, `hsm-agent.exe.sig` and `version.txt` are **staged release artifacts, not sources** — all are gitignored.
The agent ships as its own GitHub Release (`agent-v<version>` tag → `agent-release.yml`, #1298), and
both `server-build.yml` legs download the release named by `src/server/HSMServer/agent-release.txt`,
verify its SHA-256 and its release signature with the repository's key (`keys/`, ADR-0028), and stage
the three here before publish. Neither leg compiles the agent. Both fail
if the publish output or the image layer is missing any of the three (#1266, #2117).

`hsm-agent.exe.sig` is the release's detached signature, made with a key this server does not hold.
The server hands it on and decides nothing: `GET /api/agent/version` names it (`signature`) and the
bundle carries it with the verifier and the release key. What checks it is the machine that would
run the exe — the agent in `--update` (0.6.8 or later) and the bundle's install script. Without it,
the install script installs nothing from the bundle, and `--update` installs nothing from this server.

`version.txt` is derived from the pin. It must always describe the exe next to it: `GET
/api/agent/version` reads it, and `hsm-agent.exe --update` decides on that version (#2026), so a
stale value makes the agent install, or refuse to install, the wrong version. The release lane
guarantees tag == compiled-in `HSM_AGENT_VERSION`, so pin == exe version. When nothing is staged,
the manifest falls back to `0.0.0`.

To ship a newer agent: bump `project(HsmAgent VERSION …)`, merge, push the matching `agent-v*` tag,
then bump `agent-release.txt` in a one-line PR.
