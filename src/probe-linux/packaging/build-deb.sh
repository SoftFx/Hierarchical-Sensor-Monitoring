#!/usr/bin/env bash
# Build the hsm-linux-probe .deb inside a plain debian:13 container: the same base image, the
# crates pinned by Cargo.lock (--locked). The Rust toolchain is the current stable (or whatever the
# cached volume holds), so two builds of one commit are equivalent but not byte-identical.
#
#   docker run --rm -v <repo>:/src -w /src/src/probe-linux \
#       -v hsm-probe-cargo:/root/.cargo debian:13 bash packaging/build-deb.sh 0.2.0~trial1
#
# (from Git Bash on Windows prefix it with MSYS_NO_PATHCONV=1 so /src is not rewritten). The
# optional named volume caches rustup, the toolchain and the crate registry between runs.
#
# Output: dist/hsm-linux-probe_<version>_<arch>.deb next to this directory's parent
# (src/probe-linux/dist/), with the layout, maintainer scripts and Depends of the hand-built
# 0.1.0~trial* packages:
#   /usr/bin/hsm-linux-probe
#   /usr/bin/hsm-linux-probe-io                     (the root helper of top disk I/O, #1547)
#   /lib/systemd/system/hsm-linux-probe-io.service  (installed disabled; install.sh enables it)
#   /usr/bin/hsm-linux-probe-logs                   (the root helper of product logs, #2040)
#   /lib/systemd/system/hsm-linux-probe-logs.service (installed disabled; enabled by hand until the
#                                                    server bundle does it)
#   /lib/systemd/system/hsm-linux-probe.service     (kept under /lib, where the trials put it:
#                                                    moving a file between /lib and /usr/lib across
#                                                    versions is unsafe with dpkg on a merged /usr)
#   /usr/share/hsm-linux-probe/config.example.json  (the skeleton; NOT a conffile - postinst seeds
#                                                    /etc/hsm-linux-probe/config.json from it only
#                                                    when that file is absent, so no upgrade ever
#                                                    stops at a conffile prompt or touches it)
#   /usr/share/hsm-linux-probe/logs-policy.example.json (product logs: postinst seeds
#                                                    /etc/hsm-linux-probe/logs-policy.json from it
#                                                    when absent; the operator's afterwards)
#   /usr/lib/hsm-linux-probe/docker-access.sh
#   /usr/lib/tmpfiles.d/hsm-linux-probe.conf       (ages daily log files out after 30 days)
#   /usr/share/doc/hsm-linux-probe/copyright
#   /usr/lib/hsm-linux-probe/vector/vector          (product logs, #2040: the Vector release pinned in
#                                                    src/vector/vector.pin, unmodified - fetched and
#                                                    checked by fetch-vector.sh)
#   /usr/share/doc/hsm-linux-probe/vector/          (its LICENSE, NOTICE, LICENSE-3rdparty.csv, licenses/)
#   /lib/systemd/system/hsm-vector.service          (installed disabled; the logs helper starts it)
#   /lib/systemd/system/hsm-vector-view.service, hsm-linux-probe-logs-view.service
#                                                    (static: the folders each unit binds its log
#                                                    roots from, made by root before it starts)
# postinst creates the hsm-probe, hsm-vector and hsm-vector-validate (group hsm-vector) system
# users/groups, /var/lib/hsm-vector (root:hsm-vector 0750), the logs policy and the policy.conf
# drop-ins of the logs helper and of Vector, and reloads systemd; a fresh install does NOT
# enable or start the unit, an upgrade restarts it if it was running (prerm leaves a /run marker);
# prerm disables it on remove; postrm purges state/logs.
#
# The binary is built with the collector's Linux metric sources (--features
# linux-default-sensors), i.e. the full managed-parity set plus the probe-only sensors.
#
# The agent reads Vector's checkpoint file and recomputes its file fingerprint (ADR-0026 point 13),
# so the package is built only after hsm-linux-probe-logs's test against the very Vector binary it
# ships has passed. VECTOR_WORK_DIR (default /tmp/hsm-vector) keeps the downloaded archive; a file
# already there with the pinned SHA-256 is not downloaded again.
set -euo pipefail

VERSION="${1:-}"
if [[ -z "$VERSION" ]]; then
    echo "usage: $0 <debian-version, e.g. 0.2.0~trial1>" >&2
    exit 2
fi
# Debian version syntax without an epoch: starts with a digit, then [A-Za-z0-9.+~-].
if [[ ! "$VERSION" =~ ^[0-9][A-Za-z0-9.+~-]*$ ]]; then
    echo "invalid Debian version '$VERSION'" >&2
    exit 2
fi

PROBE_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PACKAGING_DIR="$PROBE_DIR/packaging"
DIST_DIR="$PROBE_DIR/dist"
# The target dir lives outside the (possibly bind-mounted, slow) source tree.
export CARGO_TARGET_DIR="${CARGO_TARGET_DIR:-/tmp/hsm-linux-probe-target}"
export CARGO_HOME="${CARGO_HOME:-$HOME/.cargo}"
# rustup's home goes inside CARGO_HOME so one cached volume holds everything.
export RUSTUP_HOME="${RUSTUP_HOME:-$CARGO_HOME/rustup}"
export PATH="$CARGO_HOME/bin:$PATH"

echo "==> build dependencies"
export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
apt-get install -y -qq --no-install-recommends \
    build-essential cmake pkg-config libcurl4-openssl-dev nlohmann-json3-dev ca-certificates curl \
    dpkg-dev file >/dev/null

if ! command -v cargo >/dev/null 2>&1; then
    echo "==> rustup (stable, minimal profile)"
    curl --proto '=https' --tlsv1.2 -sSf https://sh.rustup.rs \
        | sh -s -- -y --no-modify-path --profile minimal --default-toolchain stable
fi
rustc --version
cargo --version

echo "==> cargo build (release, linux-default-sensors)"
cd "$PROBE_DIR"
cargo build --release --locked -p hsm-linux-probe --features linux-default-sensors
BINARY="$CARGO_TARGET_DIR/release/hsm-linux-probe"
"$BINARY" --version
# The top disk I/O helper (#1547): a second, dependency-light binary (libc only).
cargo build --release --locked -p hsm-linux-probe-io
HELPER="$CARGO_TARGET_DIR/release/hsm-linux-probe-io"
"$HELPER" --version
# The product logs helper (#2040): configures and runs Vector, deletes delivered files.
cargo build --release --locked -p hsm-linux-probe-logs
LOGS_HELPER="$CARGO_TARGET_DIR/release/hsm-linux-probe-logs"
"$LOGS_HELPER" --version

echo "==> Vector (src/vector/vector.pin)"
VECTOR_DIR="$(bash "$PACKAGING_DIR/fetch-vector.sh" "${VECTOR_WORK_DIR:-/tmp/hsm-vector}" | tail -n1)"
VECTOR="$VECTOR_DIR/bin/vector"

# ADR-0026 point 13: the agent's fingerprint and checkpoint reader against this very binary.
# insecure-test-sinks lets the tests' sinks post plain HTTP to their receiver on 127.0.0.1; only
# the test build has it (a helper built with it refuses to run), the packaged binary above does not.
echo "==> the agent against the bundled Vector (hsm-linux-probe-logs, --include-ignored)"
HSM_VECTOR_BIN="$VECTOR" cargo test --locked -p hsm-linux-probe-logs --features insecure-test-sinks -- --include-ignored

# The Depends line below is fixed, so prove the binary needs nothing outside it: every shared
# library it loads must come from libcurl4t64, libc6, libstdc++6 or libgcc-s1.
echo "==> shared-library closure"
NEEDED="$(objdump -p "$BINARY" "$HELPER" "$LOGS_HELPER" | awk '/NEEDED/ {print $2}' | sort -u)"
echo "$NEEDED"
while read -r lib; do
    case "$lib" in
        libcurl.so.4 | libstdc++.so.6 | libgcc_s.so.1 | libc.so.6 | libm.so.6 | \
            ld-linux-x86-64.so.2 | libdl.so.2 | libpthread.so.0 | librt.so.1) ;;
        *)
            echo "unexpected shared library dependency '$lib': update Depends in build-deb.sh" >&2
            exit 1
            ;;
    esac
done <<<"$NEEDED"
# Vector is the static musl build: it must load no shared library at all.
if objdump -p "$VECTOR" | grep -q NEEDED; then
    echo "the bundled Vector needs shared libraries: $(objdump -p "$VECTOR" | awk '/NEEDED/ {print $2}')" >&2
    exit 1
fi

ARCH="$(dpkg --print-architecture)"
PACKAGE="hsm-linux-probe_${VERSION}_${ARCH}"
STAGE="$(mktemp -d)"
trap 'rm -rf "$STAGE"' EXIT
ROOT="$STAGE/$PACKAGE"

echo "==> staging $PACKAGE"
# /etc/hsm-linux-probe is shipped as an (empty) directory: the package keeps owning it, so an
# upgrade from a conffile-era package does not try to delete it (dpkg warned "Directory not
# empty"), and purge removes it once empty. The config inside is postinst's, not dpkg's.
install -d -m 0755 "$ROOT/DEBIAN" "$ROOT/usr/bin" "$ROOT/lib/systemd/system" "$ROOT/etc/hsm-linux-probe" \
    "$ROOT/usr/share/hsm-linux-probe" "$ROOT/usr/share/doc/hsm-linux-probe" "$ROOT/usr/lib/hsm-linux-probe" \
    "$ROOT/usr/lib/tmpfiles.d" "$ROOT/usr/lib/hsm-linux-probe/vector" \
    "$ROOT/usr/share/doc/hsm-linux-probe/vector/licenses"
install -m 0755 "$BINARY" "$ROOT/usr/bin/hsm-linux-probe"
strip --strip-unneeded "$ROOT/usr/bin/hsm-linux-probe"
install -m 0755 "$HELPER" "$ROOT/usr/bin/hsm-linux-probe-io"
strip --strip-unneeded "$ROOT/usr/bin/hsm-linux-probe-io"
install -m 0755 "$LOGS_HELPER" "$ROOT/usr/bin/hsm-linux-probe-logs"
strip --strip-unneeded "$ROOT/usr/bin/hsm-linux-probe-logs"
install -m 0644 "$PACKAGING_DIR/hsm-linux-probe.service" "$PACKAGING_DIR/hsm-linux-probe-io.service" \
    "$PACKAGING_DIR/hsm-linux-probe-logs.service" "$PACKAGING_DIR/hsm-vector.service"     "$PACKAGING_DIR/hsm-linux-probe-logs-view.service" "$PACKAGING_DIR/hsm-vector-view.service"     "$ROOT/lib/systemd/system/"
# Vector as released (not stripped: the MPL-2.0 obligations are simplest for the unmodified
# executable), with every licence and notice file of its archive.
install -m 0755 "$VECTOR" "$ROOT/usr/lib/hsm-linux-probe/vector/vector"
install -m 0644 "$VECTOR_DIR/LICENSE" "$VECTOR_DIR/NOTICE" "$VECTOR_DIR/LICENSE-3rdparty.csv" \
    "$ROOT/usr/share/doc/hsm-linux-probe/vector/"
install -m 0644 "$VECTOR_DIR"/licenses/* "$ROOT/usr/share/doc/hsm-linux-probe/vector/licenses/"
install -m 0644 "$PACKAGING_DIR/config.example.json" "$ROOT/usr/share/hsm-linux-probe/config.example.json"
install -m 0644 "$PACKAGING_DIR/logs-policy.example.json" "$ROOT/usr/share/hsm-linux-probe/logs-policy.example.json"
install -m 0644 "$PACKAGING_DIR/deb/copyright" "$ROOT/usr/share/doc/hsm-linux-probe/copyright"
install -m 0755 "$PACKAGING_DIR/docker-access.sh" "$ROOT/usr/lib/hsm-linux-probe/docker-access.sh"
install -m 0644 "$PACKAGING_DIR/hsm-linux-probe.tmpfiles" "$ROOT/usr/lib/tmpfiles.d/hsm-linux-probe.conf"
for script in postinst prerm postrm; do
    install -m 0755 "$PACKAGING_DIR/deb/$script" "$ROOT/DEBIAN/$script"
done
# No DEBIAN/conffiles: the operator's /etc/hsm-linux-probe/config.json belongs to the operator
# (seeded once by postinst). Packages before 0.3.1 shipped it as a conffile; dpkg keeps such a file
# as an "obsolete" conffile on upgrade - never deleted, never prompted about - and purge removes it.

INSTALLED_SIZE="$(du -sk --exclude=DEBIAN "$ROOT" | cut -f1)"
cat >"$ROOT/DEBIAN/control" <<EOF
Package: hsm-linux-probe
Version: $VERSION
Section: admin
Priority: optional
Architecture: $ARCH
Installed-Size: $INSTALLED_SIZE
Depends: libcurl4t64, ca-certificates, libc6, libstdc++6, libgcc-s1
Maintainer: HSM team <hsm@soft-fx.invalid>
Homepage: https://github.com/SoftFx/Hierarchical-Sensor-Monitoring
Description: HSM Linux host probe
 Systemd-hosted probe that reports Linux host metrics into an HSM server
 through the shared native collector: the managed-collector parity set plus
 the probe-only host, disk and Docker Compose sensors. Ships the pinned
 Vector release (MPL-2.0) the probe runs to send the product's logs.
 Built by src/probe-linux/packaging/build-deb.sh.
EOF

# Reproducible timestamps: every file gets the time of the newest source commit when known.
if [[ -n "${SOURCE_DATE_EPOCH:-}" ]]; then
    find "$ROOT" -exec touch -h -d "@$SOURCE_DATE_EPOCH" {} +
fi

mkdir -p "$DIST_DIR"
dpkg-deb --root-owner-group -Zxz --build "$ROOT" "$DIST_DIR/$PACKAGE.deb" >/dev/null

echo "==> $DIST_DIR/$PACKAGE.deb"
dpkg-deb --info "$DIST_DIR/$PACKAGE.deb"
dpkg-deb --contents "$DIST_DIR/$PACKAGE.deb"
sha256sum "$DIST_DIR/$PACKAGE.deb"
