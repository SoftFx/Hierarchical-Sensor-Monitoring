#!/usr/bin/env bash
# Make the detached release signature of an HSM artifact (#2117, ADR-0028): <artifact>.sig, RSA
# PKCS#1 v1.5 over SHA-256 of the artifact's own bytes — what `openssl dgst -sha256 -sign` writes,
# what an agent and keys/verify-release.sh check.
#
# Usage:
#   sign-release.sh -k <private key> <artifact> [<public key>]
#   <private key on stdin> | sign-release.sh <artifact> [<public key>]
# The public key defaults to hsm-release-1.pub.pem next to this script.
#
# A release lane hands the private key over on stdin (it is an environment secret: never an
# argument, which the process table would show, and never a file of the workspace). A build made
# from source passes the test key with -k (keys/README.md).
#
# Exit 0: the signature is made, and verified with the public key before it is given out.
# Exit 1: anything else, said on stderr. Exit 2: misuse.
set -euo pipefail

fail() {
  echo "FAIL: $*" >&2
  exit 1
}

if [ "$#" -lt 1 ] || [ "$#" -gt 4 ]; then
  echo "usage: $0 [-k <private key>] <artifact> [<public key>]   (the key on stdin when -k is not given)" >&2
  exit 2
fi

given_key=""
while [ "$#" -gt 0 ]; do
  case "$1" in
    -k | --key)
      [ "$#" -ge 2 ] && [ -z "$given_key" ] || {
        echo "usage: $0 [-k <private key>] <artifact> [<public key>]" >&2
        exit 2
      }
      given_key="$2"
      shift 2
      ;;
    -*)
      echo "usage: $0 [-k <private key>] <artifact> [<public key>]" >&2
      exit 2
      ;;
    *)
      if [ -z "${artifact:-}" ]; then artifact="$1"
      elif [ -z "${public:-}" ]; then public="$1"
      else
        echo "usage: $0 [-k <private key>] <artifact> [<public key>]" >&2
        exit 2
      fi
      shift
      ;;
  esac
done
[ -n "${artifact:-}" ] || {
  echo "usage: $0 [-k <private key>] <artifact> [<public key>]" >&2
  exit 2
}
public="${public:-$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)/hsm-release-1.pub.pem}"

[ -f "$artifact" ] || fail "$artifact is not a file"
[ -f "$public" ] || fail "the release key $public is not a file: a signature is not given out before it is checked"
[ -s "$artifact" ] || fail "$artifact is empty"

# The private key is on the disk for one openssl call and no longer. Its file is destroyed on every
# way out of this script, a cancelled job included (INT and TERM are made to exit, so that EXIT runs).
# CRLF is dropped should the PEM have been pasted from a Windows file: openssl wants none.
key="$(mktemp)"
trap 'shred -u "$key" 2>/dev/null || rm -f "$key"' EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
if [ -n "$given_key" ]; then
  [ -f "$given_key" ] || fail "the private key $given_key is not a file"
  tr -d '\r' <"$given_key" >"$key"
else
  tr -d '\r' >"$key"
fi
[ -s "$key" ] || fail "no private key was given: nothing is signed"
# Made beside the artifact and put in its place only whole: a failed call leaves no .sig at all,
# not an empty one next to a release.
signature="$artifact.sig"
if ! openssl dgst -sha256 -sign "$key" -out "$signature.making" "$artifact" 2>/dev/null; then
  rm -f "$signature.making"
  fail "the private key could not be read: it is not a key openssl signs with"
fi
mv -f "$signature.making" "$signature"
shred -u "$key" 2>/dev/null || rm -f "$key"

"$(dirname -- "${BASH_SOURCE[0]}")/verify-release.sh" "$artifact" "$signature" "$public"
echo "signed: $signature (RSA by the key $(basename -- "$public"), checked with keys/verify-release.sh)"
