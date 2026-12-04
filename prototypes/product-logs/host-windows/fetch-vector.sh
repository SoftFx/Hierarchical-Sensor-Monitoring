#!/usr/bin/env bash
# Downloads the official Vector Windows build (zip + MSI) and its SHA256SUMS from the
# vectordotdev GitHub release, verifies both, and unpacks the zip into work/vector.
# These are the commands that were run (one by one) for the findings.
set -euo pipefail
VERSION="${1:-0.63.0}"
HERE="$(cd "$(dirname "$0")" && pwd)"
DIST="$HERE/work/dist"
BASE="https://github.com/vectordotdev/vector/releases/download/v$VERSION"
mkdir -p "$DIST"
for f in "vector-$VERSION-SHA256SUMS" "vector-$VERSION-x86_64-pc-windows-msvc.zip" "vector-$VERSION-x64.msi"; do
  curl -sSL -o "$DIST/$f" "$BASE/$f"
done
cd "$DIST"
grep -E 'windows-msvc.zip$|x64.msi$' "vector-$VERSION-SHA256SUMS" | sha256sum -c -
mkdir -p "$HERE/work/vector"
unzip -q -o "vector-$VERSION-x86_64-pc-windows-msvc.zip" -d "$HERE/work/vector"
"$HERE/work/vector/bin/vector.exe" --version
