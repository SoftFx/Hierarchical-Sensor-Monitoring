#!/usr/bin/env bash
# Verify an HSM release signature (#2117, ADR-0028).
#
# An agent-v* or probe-v* release publishes its artifact with a detached signature next to it,
# <artifact>.sig: RSA PKCS#1 v1.5 over SHA-256 of the artifact's bytes, made by the release lane
# with a private key that lives only in the release-signing environment. This script checks that
# signature against the public key in this directory. An HSM server never holds the private key,
# so a server that was taken over cannot make anything this script accepts.
#
# Usage:
#   verify-release.sh <artifact> <artifact.sig> [<public key>]
# The public key defaults to hsm-release-1.pub.pem next to this script.
#
# Exit 0: the signature is the release key's, over exactly these bytes.
# Exit 1: anything else — no signature file, another key, other bytes, a malformed file — said on stderr.
# Exit 2: misuse.
#
# On a bundle downloaded from an HSM server, run this BEFORE its install script, from a copy of
# this repository rather than from the server: the server generates the install scripts it hands
# out, so what a script from the server says about itself proves nothing (keys/README.md).
set -euo pipefail

if [ "$#" -lt 2 ] || [ "$#" -gt 3 ]; then
  echo "usage: $0 <artifact> <artifact.sig> [<public key>]" >&2
  exit 2
fi

artifact="$1"
signature="$2"
key="${3:-$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)/hsm-release-1.pub.pem}"

fail() {
  echo "FAIL: $*" >&2
  exit 1
}

[ -f "$key" ] || fail "the release key $key is not a file"
[ -f "$artifact" ] || fail "$artifact is not a file"
[ -f "$signature" ] || fail "$signature is not a file: $(basename -- "$artifact") is unsigned"

# An RSA-4096 signature is 512 bytes. A file beyond this bound is not a signature.
size="$(wc -c < "$signature")"
if [ "$size" -eq 0 ] || [ "$size" -gt 1024 ]; then
  fail "$signature is $size bytes, which is not a signature (1 to 1024)"
fi

if openssl dgst -sha256 -verify "$key" -signature "$signature" "$artifact" >/dev/null 2>&1; then
  echo "OK: the release signature of $(basename -- "$artifact") is valid (key $(basename -- "$key"))"
  exit 0
fi

fail "the release signature of $(basename -- "$artifact") is not valid for the key $(basename -- "$key"): it is not what the release lane published, or it was changed since. Install nothing from this folder"
