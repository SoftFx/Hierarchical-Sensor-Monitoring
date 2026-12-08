#!/usr/bin/env bash
# Stage the Linux probe .deb pinned in src/server/HSMServer/probe-release.txt into
# src/server/HSMServer/wwwroot/probe/ (#1424). Used by both server-build.yml legs.
#
# Empty or missing pin = no probe release yet: skip, do not fail the build. The download endpoint then
# answers 503. With a pin: download probe-v<pin> from GitHub Releases, verify the SHA-256 published
# next to the .deb, then its release signature with the repository's key (#2117), and stage exactly
# one hsm-linux-probe_*.deb with its .sig.
#
# Needs: gh (authenticated via GH_TOKEN), sha256sum, openssl. Repository: $GITHUB_REPOSITORY or upstream.
set -euo pipefail

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
pin_file="$root/src/server/HSMServer/probe-release.txt"
dir="$root/src/server/HSMServer/wwwroot/probe"
repo="${GITHUB_REPOSITORY:-SoftFx/Hierarchical-Sensor-Monitoring}"

pin=""
if [ -f "$pin_file" ]; then
  pin="$(tr -d ' \r\n\t' < "$pin_file")"
fi

if [ -z "$pin" ]; then
  echo "probe-release.txt is empty: no Linux probe release pinned, skipping staging (the download endpoint will answer 503)."
  exit 0
fi

echo "pinned Linux probe release: probe-v$pin"
mkdir -p "$dir"
rm -f "$dir"/hsm-linux-probe_*.deb "$dir"/hsm-linux-probe_*.deb.sha256 "$dir"/hsm-linux-probe_*.deb.sig

gh release download "probe-v$pin" --repo "$repo" \
  -p 'hsm-linux-probe_*.deb' -p 'hsm-linux-probe_*.deb.sha256' -p 'hsm-linux-probe_*.deb.sig' -D "$dir" --clobber

shopt -s nullglob
debs=("$dir"/hsm-linux-probe_*.deb)
shopt -u nullglob
if [ "${#debs[@]}" -ne 1 ]; then
  echo "::error::probe-v$pin must carry exactly one hsm-linux-probe_*.deb, found ${#debs[@]}"
  exit 1
fi

deb="${debs[0]}"
# The release lane names the asset after the tag (probe-release.yml: tag == workspace version ==
# package version), so a mismatch means a hand-made or mislabelled release: the server would serve
# a package other than the one the pin names.
case "$(basename "$deb")" in
  "hsm-linux-probe_${pin}_"*.deb) ;;
  *)
    echo "::error::probe-v$pin carries $(basename "$deb"), expected hsm-linux-probe_${pin}_<arch>.deb"
    exit 1
    ;;
esac
sha_file="$deb.sha256"
if [ ! -f "$sha_file" ]; then
  echo "::error::probe-v$pin has no $(basename "$sha_file") next to $(basename "$deb")"
  exit 1
fi

# Tolerate CRLF and upper-case hex in the published checksum file (same as local-docker-build.ps1).
expected="$(tr -d '\r' < "$sha_file" | head -n 1 | awk '{print tolower($1)}')"
actual="$(sha256sum "$deb" | cut -d' ' -f1)"
if [ "$expected" != "$actual" ]; then
  echo "::error::sha256 mismatch for probe-v$pin: release says $expected, downloaded file is $actual"
  exit 1
fi

rm "$sha_file"

# The release signature (#2117), checked with the repository's key before anything serves it: a
# release without a valid one stages nothing. The .sig stays staged — the bundle carries it, and its
# install.sh installs nothing without it.
sig_file="$deb.sig"
if [ ! -f "$sig_file" ]; then
  echo "::error::probe-v$pin has no $(basename "$sig_file") next to $(basename "$deb")"
  exit 1
fi
bash "$root/keys/verify-release.sh" "$deb" "$sig_file"

echo "staged Linux probe $pin: $(basename "$deb") (sha256 $actual)"
ls -l "$dir"
