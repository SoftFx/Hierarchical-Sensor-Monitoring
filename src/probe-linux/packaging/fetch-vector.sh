#!/usr/bin/env bash
# Fetch the Vector release pinned in src/vector/vector.pin (the Linux musl build), check it against
# the pinned SHA-256 and unpack it (product logs, #2040; ADR-0026 point 11).
#
#   bash packaging/fetch-vector.sh <work-dir>
#
# Downloads https://github.com/vectordotdev/vector/releases/download/v<version>/
# vector-<version>-x86_64-unknown-linux-musl.tar.gz into <work-dir> unless a file with the pinned
# SHA-256 is already there, then unpacks it into <work-dir>/vector-<version>/ and prints that
# directory on the last line of stdout. Exits non-zero when the hash does not match or the archive
# lacks the binary or its licence files. Needs curl, sha256sum and tar.
set -euo pipefail

WORK="${1:-}"
if [[ -z "$WORK" ]]; then
    echo "usage: $0 <work-dir>" >&2
    exit 2
fi

PROBE_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PIN="$PROBE_DIR/../vector/vector.pin"

pin_value() {
    local value
    value="$(grep -E "^$1=" "$PIN" | head -n1 | cut -d= -f2- | tr -d '\r')"
    if [[ -z "$value" ]]; then
        echo "no $1 in $PIN" >&2
        exit 1
    fi
    printf '%s' "$value"
}

VERSION="$(pin_value VECTOR_VERSION)"
SHA256="$(pin_value VECTOR_LINUX_X86_64_MUSL_TAR_GZ_SHA256)"
if [[ ! "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || [[ ! "$SHA256" =~ ^[0-9a-f]{64}$ ]]; then
    echo "malformed pin in $PIN: version '$VERSION', sha256 '$SHA256'" >&2
    exit 1
fi

ARCHIVE="vector-${VERSION}-x86_64-unknown-linux-musl.tar.gz"
URL="https://github.com/vectordotdev/vector/releases/download/v${VERSION}/${ARCHIVE}"
mkdir -p "$WORK"
WORK="$(cd "$WORK" && pwd)"

matches_pin() {
    [[ -f "$1" ]] && [[ "$(sha256sum "$1" | cut -d' ' -f1)" == "$SHA256" ]]
}

if matches_pin "$WORK/$ARCHIVE"; then
    echo "==> $ARCHIVE already here, SHA-256 matches the pin" >&2
else
    echo "==> downloading $URL" >&2
    rm -f "$WORK/$ARCHIVE.part"
    curl --proto '=https' --tlsv1.2 -fsSL --retry 3 --connect-timeout 30 --max-time 600 \
        -o "$WORK/$ARCHIVE.part" "$URL"
    if ! matches_pin "$WORK/$ARCHIVE.part"; then
        echo "SHA-256 of the downloaded $ARCHIVE is $(sha256sum "$WORK/$ARCHIVE.part" | cut -d' ' -f1)," \
            "the pin says $SHA256: refusing it" >&2
        rm -f "$WORK/$ARCHIVE.part"
        exit 1
    fi
    mv "$WORK/$ARCHIVE.part" "$WORK/$ARCHIVE"
fi

OUT="$WORK/vector-$VERSION"
rm -rf "$OUT"
mkdir -p "$OUT"
# The archive holds one top-level folder, ./vector-x86_64-unknown-linux-musl/ (with the leading
# "./"); its contents go straight into $OUT.
tar -xzf "$WORK/$ARCHIVE" -C "$OUT" --strip-components=2 --no-same-owner \
    ./vector-x86_64-unknown-linux-musl

for required in bin/vector LICENSE LICENSE-3rdparty.csv; do
    if [[ ! -e "$OUT/$required" ]]; then
        echo "the archive has no $required (contents: $(ls -A "$OUT"))" >&2
        exit 1
    fi
done
REPORTED="$("$OUT/bin/vector" --version)"
if [[ "$REPORTED" != "vector $VERSION "* ]]; then
    echo "the unpacked binary says '$REPORTED', the pin says $VERSION" >&2
    exit 1
fi
echo "==> $REPORTED" >&2
echo "$OUT"
