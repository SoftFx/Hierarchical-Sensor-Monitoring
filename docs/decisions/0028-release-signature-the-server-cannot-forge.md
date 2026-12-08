# ADR-0028: A release signature the HSM server cannot forge — agents and installers check it before they run what the server served

**Status:** Accepted
**Date:** 2026-12-08
**Supersedes:** —

---

## Context

Whoever takes over an HSM server must not be able to run their own code on the machines that report to it. The server
hands out code in three ways: `hsm-agent.exe --update` downloads `GET /api/agent/exe` and checks its SHA-256 against
`GET /api/agent/version`; the Windows install bundle carries the exe and an install script; the Linux probe bundle
carries the `.deb` and `install.sh`. Both answers of the update come from the same server over the same connection,
and the server generates the install scripts it hands out, so a server that serves replaced bytes serves a matching
hash and a matching script. The agent that results runs as SYSTEM, the probe as a system service with a root helper.

The automatic self-update was removed for this reason (#2033: the server serves a binary and nothing more). That closed
the road to a whole fleet; a manual `--update` on one machine still installs whatever the server serves. Nothing was
signed: the published `agent-v0.6.7` exe is `NotSigned`, and neither release lane has a signing step.

What the release channel already guarantees is the seam: an agent and a probe ship as GitHub Releases, the server
downloads the pinned release, checks its SHA-256 and serves the bytes untouched (`agent-download/feature.md`). A
signature made where the release is made travels with those bytes to every server, and a server cannot make one.

## Decision

1. **Every released artifact carries a detached signature, `<artifact>.sig`, made with a key the HSM server does not
   hold**: `hsm-agent.exe.sig` on an `agent-v*` release, `<deb>.sig` on a `probe-v*` release. It is RSA-3072, PKCS#1
   v1.5 over SHA-256 of the artifact's own bytes — what `openssl dgst -sha256 -sign` writes — and it is deterministic:
   a re-run of a release lane produces the same `.sig`. The signature covers the whole file, so a `.deb` covers
   everything the package installs.
2. **One key, in two halves.** The private half is made once and lives only in the `release-signing` GitHub environment
   (`HSM_RELEASE_SIGNING_KEY`), behind required reviewers; a release lane that finds it empty publishes nothing. The
   public half is `keys/hsm-release-1.pub.pem`, and every build for release reads it there: the agent's CMake, the
   server, the release lanes and the verification scripts. There is no second copy.
3. **The server hands the signature on and decides nothing.** It stages the `.sig` next to the artifact, carries it in
   the version manifest (`signature`) and in both bundles. A server that was taken over can serve any bytes and any
   signature; it cannot serve a signature that verifies. Every check is made by the machine that would run the code.
4. **The agent verifies before it installs.** `--update` checks the download's SHA-256 against the manifest as before,
   then its signature against the key built into the agent, and stages nothing that fails either: the staged file is
   removed, the service is not stopped, the message says why, and the running agent stays. A manifest without a
   signature is refused the same way.
5. **An agent with this check installs no version below it.** From 0.6.8, the first version that checks, `--update`
   refuses an offered version below 0.6.8 even with `--allow-downgrade`: an older agent takes any binary its server
   serves, so a downgrade followed by an update would be the road back in, for two commands per machine. Going back to
   a version below 0.6.8 is done by running that release's install script. The floor moves only with a decision like
   this one.
6. **The first install takes its trust from the repository, not from the server.** The install script of each bundle
   verifies the artifact's signature before anything of it runs, and refuses an unsigned or wrongly signed one. That
   copy of the check comes from the server, so it stands between a replaced file and a server whose code was not
   touched; against a server that was taken over it stands nothing, since that server writes the script. What stands
   there is the copy in the repository: `keys/verify-release.sh` and `keys/verify-release.ps1`, run on the extracted
   bundle before its install script, with the key from the same directory. The bundle's README and the installer link's
   description say so. A build from source is not signed by any lane; its install is let through by one variable,
   `HSM_AGENT_ALLOW_UNSIGNED=1` or `HSM_PROBE_ALLOW_UNSIGNED=1`, which the scripts honor loudly, for that case alone.
7. **A key is replaced in steps, never at once** (`keys/README.md`): an agent release that trusts both keys, signed
   with the old one, carries the new trust to the fleet; releases after it are signed with the new key; the old key
   leaves with a later agent. Nothing can revoke a key an agent has built in — only a newer agent can.
8. **An agent older than this check keeps its SHA-256 check.** An agent of 0.6.7 goes to 0.6.8 by its last self-update
   (its one trip over the old road), one of 0.6.6 or below by the install script of a bundle.

## Consequences

- A server that is taken over can no longer put code on a machine through `--update`: the agent refuses what is not
  signed, says so, and the agent that runs keeps running. Through the install bundles it can, unless the operator or
  the orchestrator verifies with the repository's script first; that step is documented and is the one thing the first
  install asks of a person.
- The signature is verified by three implementations written by others and none of our own: Windows CNG in the agent
  (the public key is imported with `CryptImportPublicKeyInfoEx2`, Windows Vista and later), the .NET Framework in the
  PowerShell script (which walks the SubjectPublicKeyInfo itself, since .NET Framework has no
  `RSA.ImportSubjectPublicKeyInfo`), and openssl everywhere else. The script runs on what a Windows installation has:
  Windows PowerShell 5.1.
- A build made from source cannot sign with the production key and must not trust the test one silently. Per-PR lanes
  and local builds build the agent with `keys/test` and sign by hand with the test key's private half; the release lane
  refuses an agent whose `--version` does not report the fingerprint of the production key.
- An agent of 0.6.8 or later cannot be updated from a server that stages no `.sig` (a server release from before this
  decision): `--update` refuses with a message that names it. The server release that stages the signature ships before
  the agent release that needs it.
- `--allow-downgrade` below 0.6.8 is gone. A bad release is still taken back, down to 0.6.8; further back needs the
  install script.
- The signing key is as safe as the GitHub environment is. A compromise of that environment is a compromise of the
  key, and of every agent until the fleet has moved to a release that trusts the next key (point 7).
- Authenticode is not part of this decision. If a code-signing certificate is obtained later, its check can be added
  next to this one; it does not replace it, since the Linux side and an isolated network have no use for it.
- Open, deliberately: a bundle's install scripts still come from the server, so a first install still asks the operator
  to verify first. An installer that lives in the repository and runs nothing but the signed exe would remove that step.
  A file the agents will one day fetch on its own (Vector, #2040) needs the same signature the moment it does.

## Alternatives Considered

- **Authenticode with a publisher check**: the check is built into Windows and visible in a file's properties, but it
  needs a certificate nobody has yet, it is renewed every few years while the agent's pinned publisher is compiled in,
  its chain and revocation checks want network access that an isolated network does not have, and the Linux package
  would need a second scheme regardless.
- **ECDSA or Ed25519 with a key of our own**: shorter signatures, but Ed25519 is not in CNG and would be our own
  implementation in the agent, ECDSA signatures differ from run to run (a re-run of a lane would publish other bytes),
  and neither can be read by .NET Framework without a parser. RSA PKCS#1 v1.5 over SHA-256 is verified by every
  platform involved with nothing written here.
- **Signing a manifest of files instead of each file**: covers more than one artifact with one signature, which nothing
  needs yet; it would add a format of our own on every machine. One signature per artifact is the smallest thing that
  closes the hole, and a manifest can come when a second artifact does.
- **The server refuses to serve an unsigned artifact (503)**: catches a replaced file on an honest server, but a server
  that was taken over removes the check with the file, and it breaks every build from source. The check on the machine
  is the one that holds; the server build verifies at staging time instead.
- **A signed apt repository for the probe**: the documented way for Debian, and rejected before as too much for one
  package (`linux-docker-probe.md`); the bundle with its signature gives the install the same answer.

## References

- Issue #2117; epic #1167; the manual update of #2033 (`aicontext/features/agent/feature.md` → Update)
- `keys/README.md` (the key, the scripts, replacing a key)
- `aicontext/features/server/agent-download/feature.md`, `aicontext/features/server/linux-probe-download/feature.md`
- `docs/adr/0001-provision-not-push.md` (the server provisions, it never installs)
