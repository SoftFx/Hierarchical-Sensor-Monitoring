# Release signing

How an HSM agent and an HSM Linux probe release are signed, and how what came out of an HSM server is
checked against that signature (#2117, ADR-0028 `docs/decisions/0028-release-signature-the-server-cannot-forge.md`).

## Why

Whoever takes over an HSM server must not be able to run their own code on the machines that report to
it. The server hands out the agent (`hsm-agent.exe --update`, the Windows install bundle) and the Linux
probe (the `.deb` in its bundle), so it could hand out anything unless the machine can tell a release
from something else. It can: every release carries a signature made with a private key that is made
once, lives only in the `release-signing` GitHub environment, and is never on an HSM server. The
scripts here check a signature against the copy of the public key in this directory; where an agent or
a server built for release has that key, `keys/hsm-release-1.pub.pem` is the one place it comes from.

## Files

| File | What it is |
|---|---|
| `hsm-release-1.pub.pem` | The production release key, public half (RSA-3072, SubjectPublicKeyInfo PEM). It identifies a release. |
| `sign-release.sh` | Make an artifact's `.sig` and verify it before it is given out. The key comes on stdin (a release lane) or with `-k` (a build from source). |
| `verify-release.sh`, `verify-release.ps1` | Check one artifact's signature. Linux (openssl) and Windows (Windows PowerShell 5.1, nothing else needed). |
| `release-key-fingerprint.sh` | Print a key's fingerprint: the SHA-256 of its DER, lower-case hex. |
| `test/hsm-release-test.pem`, `test/hsm-release-test.pub.pem` | A test key, private half published. For CI lanes and builds made from source. It never signs a release. |

## The signature

Next to each released artifact there is a detached signature, `<artifact>.sig`:

- `hsm-agent.exe` + `hsm-agent.exe.sig` on an `agent-v*` release;
- `hsm-linux-probe_<version>_amd64.deb` + `hsm-linux-probe_<version>_amd64.deb.sig` on a `probe-v*` release.

It is RSA PKCS#1 v1.5 over SHA-256 of the artifact's own bytes, exactly what
`openssl dgst -sha256 -sign` produces. It is deterministic: signing the same artifact again gives the
same `.sig`, so a re-run of a release lane changes nothing. Three independent implementations verify
it without a line of our own cryptography: Windows CNG in the agent, .NET in the PowerShell script,
openssl everywhere else.

The same bytes are covered whether they travel as the whole artifact (`.deb`, with everything the
package installs) or as one file (`hsm-agent.exe`): a signature is over the file it is named after.

## Verify a download by hand

Do this **before** running an install script that came from an HSM server, with a copy of this
repository (or of these two files) that did not come from that server. The server generates the
install scripts it hands out, so a script from the server saying that a file is fine proves nothing.

Windows, in the extracted folder, from a copy of `verify-release.ps1` and `hsm-release-1.pub.pem`:

```powershell
.\verify-release.ps1 -File .\hsm-agent.exe -Signature .\hsm-agent.exe.sig
```

Linux, with the bundle's files and a copy of `verify-release.sh` and `hsm-release-1.pub.pem`:

```bash
./verify-release.sh ./hsm-linux-probe_0.13.1_amd64.deb ./hsm-linux-probe_0.13.1_amd64.deb.sig
```

Exit code 0: the artifact is a release. Exit code 1: it is not (or there is no `.sig`) and the message
says which; install nothing from that folder.

## What the HSM server does with it

The server **hands the signature on and decides nothing** (ADR-0028). It reads `wwwroot/agent/hsm-agent.exe.sig`
and the `.deb.sig` beside the staged package as they are: `GET /api/agent/version` names the agent's as
`signature` (or `null` when none is staged), and both bundles carry theirs together with
`hsm-release-1.pub.pem` — the Windows one with `verify-release.ps1` too. The key and the verifier are
embedded in the server from this directory (`HSMServer.csproj`), so there is no copy to keep in sync.
What checks the signature is the machine that would run the code: the agent in `--update`, the install
script of a bundle, the operator with the scripts here. The server verifies only to say what is
staged: `server-build.yml`, `scripts/stage-linux-probe.sh` and `scripts/local-docker-build.ps1` refuse
to stage a release without a valid signature, and the Downloads page shows **Release signature:
valid / none** for each.

The install scripts of the bundles come from the server like the rest, so they stand between a
replaced file and an untouched server; against a server that was taken over stands the check made with
the copies from this directory, as above. A bundle built by a server that stages no `.sig` carries
none, and its install script installs nothing from it. For an artifact built from source — which no
release lane signs — the install scripts take `HSM_AGENT_ALLOW_UNSIGNED=1` (Windows) and
`HSM_PROBE_ALLOW_UNSIGNED=1` (Linux), and say that they skipped the check.

Building the server needs `hsm-release-1.pub.pem` in the checkout. A branch that does not carry it yet
does not build; a local stand-in under that name — a copy of `test/hsm-release-test.pub.pem`, never
committed — is the way around it.

## Make the production key (once)

This needs **admin access to the repository** — its owner, or a collaborator with the Admin role. Write
access is not enough: it cannot create the environment or the secret. Whoever runs these commands is
the only one the private key passes through; it is never sent to anyone.

On a machine that is not an HSM server, with nothing of the private half printed or committed. It
needs only `openssl` and `gh`; nothing from this repository, so it can run before this directory is
on `master`.

```bash
cd Hierarchical-Sensor-Monitoring

# 1. The environment that holds the key, and waits for approval before a release is signed.
#    In the repository: Settings → Environments → New environment, name it release-signing, and add
#    under Required reviewers whoever must approve a release. Or, with the reviewers' GitHub ids:
gh api -X PUT repos/SoftFx/Hierarchical-Sensor-Monitoring/environments/release-signing \
  -F 'reviewers[][type]=User' -F 'reviewers[][id]=<user id>'

# 2. The key. The public half goes to the repository, the private half to the environment.
umask 077
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072 -out ../hsm-release-1.pem
openssl pkey -in ../hsm-release-1.pem -pubout -out keys/hsm-release-1.pub.pem
gh secret set HSM_RELEASE_SIGNING_KEY --env release-signing < ../hsm-release-1.pem
shred -u ../hsm-release-1.pem        # macOS, which has no shred: rm -P

# 3. Its fingerprint (the SHA-256 of its DER): note it, it identifies this key from now on.
openssl pkey -pubin -in keys/hsm-release-1.pub.pem -outform DER | openssl dgst -sha256
```

Commit `keys/hsm-release-1.pub.pem`. Both release lanes read it from there, and so does everything
else that is built for release; there is no second copy to keep in sync.

### The `release-signing` environment

Both release lanes declare `environment: release-signing`, so a tag push waits for the approval of
that environment's reviewers before there is a key to sign with. `gh secret set --env` would create
the environment by itself if it did not exist, without any protection, which is not what a signing
key should get: create it first, with its reviewers (step 1). The secret is the private key as PEM
text. A lane that finds it empty stops with an error and publishes nothing: a release is never
published unsigned.

## What a release lane does

1. Builds and tests the artifact as before.
2. The agent lane checks that the agent it built reports the fingerprint of
   `keys/hsm-release-1.pub.pem` in `--version`. An agent built with another key (the test key of a
   per-PR lane, for one) is not released: it would refuse every signed release.
3. `sign-release.sh` takes the private key on stdin — never an argument, which the process table
   would show, and never a file of the workspace — keeps it in a file for one `openssl` call,
   destroys that file at once (a cancelled job included), makes `<artifact>.sig`, and verifies it
   with `verify-release.sh` against the key in the repository before anything is published. A
   signing that fails leaves no `.sig` behind.
4. Publishes the artifact, its `.sha256` and its `.sig`.

## Replace the key

A key is replaced when it must be (it leaked, or it is old policy): never as routine, and not in one
step, because the agents in the field trust the key they were built with.

1. Make the new key (`hsm-release-2`) and add its public half next to this one.
2. Release an agent that trusts **both** keys, signed with the old one: the secret still holds the
   old key. That is the last release the old key has to make — it carries the new trust to every
   machine that updates to it.
3. Put the new key's private half in `HSM_RELEASE_SIGNING_KEY` in place of the old one. Every
   release after that is signed with the new key.
4. Once no agent that trusts only the old key is left, release an agent that trusts the new key
   alone and remove the old public half from this directory.

A leaked key that is still trusted by agents is the one case this does not cover: a release made
under it is accepted by every agent until those agents have moved to step 2. Nothing can revoke a key
an agent has built in; only a newer agent can.

## Builds made from source

A build that is not a release is built with the test key, and what it stages or installs is signed
with it by hand. The agent takes the key at configure time: `HSM_AGENT_RELEASE_PUBLIC_KEY` names the
public half's PEM, and without it the default is `keys/hsm-release-1.pub.pem`, which stops a
configure that finds no such file — only a release is built with it.

```bash
cmake -S src/agent -B build/agent -DHSM_AGENT_RELEASE_PUBLIC_KEY="$PWD/keys/test/hsm-release-test.pub.pem" ...
cmake --build build/agent
bash keys/sign-release.sh -k keys/test/hsm-release-test.pem build/agent/hsm-agent.exe keys/test/hsm-release-test.pub.pem
```

Such an agent reports the test key's fingerprint in `--version`, and installs through `--update`
only a binary signed with that key. A release is never signed with it, and nothing built for release
trusts it.

The build also copies the exe into `src/agent/packaging/`, with `verify-release.ps1` and the key it was
given beside it; sign that copy the same way to install it with the folder's
`install-hsmagent-service.cmd`, which installs nothing unsigned — or set `HSM_AGENT_ALLOW_UNSIGNED=1`
to skip the check. A server that stages a build from source serves it unsigned: its Windows bundle
takes the same variable, and its `install.sh` takes `HSM_PROBE_ALLOW_UNSIGNED=1`.
