#!/usr/bin/env bash
# Print the fingerprint of an HSM release public key (#2117, ADR-0028): the SHA-256 of its DER
# SubjectPublicKeyInfo, as lower-case hex.
#
# Usage: release-key-fingerprint.sh <public key>
#
# It is what `hsm-agent.exe --version` reports as its release key and what keys/README.md lists, so
# a release lane can tell that the agent it built trusts the key that signs it, and an operator can
# tell the key a machine's agent trusts from the one in this repository.
set -euo pipefail

if [ "$#" -ne 1 ]; then
  echo "usage: $0 <public key>" >&2
  exit 2
fi

[ -f "$1" ] || {
  echo "the release key $1 is not a file" >&2
  exit 1
}

openssl pkey -pubin -in "$1" -outform DER | openssl dgst -sha256 | awk '{print $NF}'
