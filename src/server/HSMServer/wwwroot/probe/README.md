# Linux probe package drop-point

The per-product Linux probe download (`GET /api/agent/linux-installer?productId=…`, #1424) serves a
`.tar.gz` built around the **`hsm-linux-probe_<version>_<arch>.deb`** staged in this directory, plus a
generated `config.json`, the product key in `access-key`, the server's public leaf certificate
(`server-ca.pem`, only when this server terminates TLS itself with a configured certificate) and `install.sh`/`uninstall.sh`.

The `.deb` is served **byte-identical** to the `probe-v<version>` GitHub Release asset. Only the files
around it are generated per product.

## What is generated vs. checked in

The `.deb` is a **staged release artifact, not a source** and is gitignored, its release signature
`hsm-linux-probe_<version>_<arch>.deb.sig` (#2117) with it. Both `server-build.yml`
legs and `scripts/local-docker-build.ps1` read `src/server/HSMServer/probe-release.txt`:

- **Empty pin (e.g. after reverting the pin):** staging is skipped, the build
  does not fail, and the endpoint answers HTTP 503 with a clear message.
- **Pinned version:** `gh release download probe-v<pin>`, a check that the asset is
  `hsm-linux-probe_<pin>_<arch>.deb`, SHA-256 check against the release's `.deb.sha256`, the release
  signature checked with the repository's key (`keys/`, ADR-0028), then the `.deb` and its `.sig` are
  staged here. The release itself comes from `.github/workflows/probe-release.yml` (#1418). The publish output and the Docker image are then
  required to contain exactly one non-empty `hsm-linux-probe_*.deb`, with its `.sig`.

The `.sig` is the release's detached signature, made with a key this server does not hold. The server
hands it on and decides nothing: the bundle carries it with the release key, and the bundle's
`install.sh` changes nothing on the host before it checked it. Without it, `install.sh` installs
nothing from the bundle.

Exactly one package is expected here; staging clears older ones first. With none or several, the
endpoint answers 503.
