# HSM Agent — Codex Instructions

Directory-scoped rules for `src/agent/` (the native Windows HSM Agent). These supplement
the root [`CLAUDE.md`](../../CLAUDE.md); where a rule here refines the root, the more specific rule wins.

## Versioning — the agent version is what the update compares

The agent version is **not** just a release-time package number — it is the value `hsm-agent.exe
--update` compares to decide whether a deployed agent receives a new binary (#2026).

- **Location:** `project(HsmAgent VERSION x.y.z ...)` in [`CMakeLists.txt`](CMakeLists.txt), compiled in
  as `HSM_AGENT_VERSION`.
- **Rule:** whenever a change alters the *shipped agent binary's* observable behavior, **bump the patch
  version in the same PR.** This explicitly includes changes that originate in a dependency compiled
  into the agent — above all the native collector (`src/native/collector`): a collector-only change
  (new/changed log events, a sensor fix, a transport change) still produces a different agent binary
  and MUST bump `HsmAgent VERSION` to reach already-deployed agents. This overrides the root
  "Versioning" rule ("bump only when preparing a release") for this directory.
- **Why:** `--update` installs a binary only when the server-advertised version is **strictly greater**
  than the running one (or older with `--allow-downgrade`) — `src/version.cpp` compares semver
  major → minor → patch; the server advertises `GET /api/agent/version` from its staged
  `wwwroot/agent/`. A same-version rebuild, even with real behavior changes, is invisible: every
  deployed agent reports "already up to date" and never receives it. The agent does not update itself
  (#2026 removed the self-update of epic #1174): an administrator runs the command on each machine.
- **The floor (#2117):** nothing below `kOldestInstallableVersion` (`0.6.8`,
  `include/agent/version.hpp`) is installed, `--allow-downgrade` or not — an agent that old takes any
  binary its server serves. Lower it never: a version below it is gone back to with its install script.
- **Exception:** pure test-only, doc-only, or behavior-neutral refactors that leave the shipped
  binary's observable behavior identical do not need a bump.

**Precedent:** the #1221 collector logging events did not bump `HsmAgent VERSION` (stayed `0.5.24`),
so a rebuilt agent could only be delivered by a manual binary swap — the version check saw
`0.5.24 == 0.5.24` and declined (then through the agent's own self-update). Bumping to `0.5.25` in
that PR would have let the update deliver it.

## Release channel — how a built agent reaches servers (#1298)

The agent ships as a GitHub Release, and servers reference it by version; nothing outside `src/agent`
compiles this code.

- **Publish:** after the version-bump PR merges, push a tag `agent-v<version>` where `<version>`
  equals `project(HsmAgent VERSION …)`. `.github/workflows/agent-release.yml` verifies that equality
  (mismatch fails the lane), builds with WERROR, runs ctest + the SCM service smoke, and publishes the
  release with `hsm-agent.exe`, `hsm-agent.exe.sha256` and `hsm-agent.exe.sig`. Releases are created
  with `--latest=false` — the repo's "Latest" badge belongs to server releases.
- **Signed (#2117, ADR-0028):** the lane signs the exe with the release signing key
  (`keys/README.md`): the private half is the `HSM_RELEASE_SIGNING_KEY` secret of the
  `release-signing` environment — a tag push waits for that environment's approval — an empty key
  stops the lane (nothing is published unsigned), and `keys/sign-release.sh` makes and verifies
  the signature. The lane also refuses an agent whose `--version` does not report the fingerprint of
  `keys/hsm-release-1.pub.pem`: an agent built with another key must not leave as a release.
  This directory holds the other half. The agent trusts the key `HSM_AGENT_RELEASE_PUBLIC_KEY` names
  (CMake; the default is `keys/hsm-release-1.pub.pem`, so a configure that lacks the file stops),
  reports its fingerprint in `--version`, and `--update` installs nothing that is not signed with it
  (`include/agent/release_signature.hpp`, `update_checks.hpp`). The signature tests take their key
  from `keys/test/` whatever key the build was given, so they pass in a release lane too. A build
  that is not a release — `agent-windows-build.yml`, `scripts/local-docker-build.ps1 -IncludeAgent` —
  passes the test key `keys/test/hsm-release-test.pub.pem`: what it builds refuses every binary a
  release lane signs.
- **The install script checks it too:** `install-hsmagent-service.cmd` — the static copy in `packaging/`
  and the server-generated one, kept identical by a test — runs the exe for the first time only after
  `verify-release.ps1` said its signature is valid. CMake copies the verifier and the key the build was
  given into `packaging/` after every build; the signature of a from-source exe is made by hand with
  the test key (`keys/README.md`), or `HSM_AGENT_ALLOW_UNSIGNED=1` skips the check. A refusal must end
  in `exit /b 1` reached through a label: inside a parenthesized block with lines after it, `exit /b`
  does not hand its code to the caller.
- **Consume:** `server-build.yml` (both the Windows zip and the Docker image legs) and
  `scripts/local-docker-build.ps1` download the release pinned in
  `src/server/HSMServer/agent-release.txt`, verify its SHA-256 and its release signature with
  `keys/verify-release.*`, and stage the exe with its `.sig`. To ship a newer agent to servers,
  bump that pin in a one-line PR after the release exists.
- **Why a release, not an in-lane rebuild:** `--update` serves the exe **byte-identical**
  (`aicontext/features/server/agent-download/feature.md`); the signed binary can only be
  downloaded from a blessed release, never reproduced by recompiling. The version bump rule above
  feeds this channel — a bump without a tag ships nothing, a tag without a pin bump ships nothing.
