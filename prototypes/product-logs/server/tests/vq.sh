#!/bin/sh
# Direct (admin) query of a store, for verification: vq.sh short|long ACCOUNT_ID 'LogsQL'
. "$(dirname "$0")/lib.sh"
case "$1" in short) B="$VLS" ;; long) B="$VLL" ;; esac
vq "$B" "$2" "$3"
