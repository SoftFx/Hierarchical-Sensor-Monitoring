#!/usr/bin/env bash
# Smoke test: the chain delivers.
. "$(dirname "$0")/lib.sh"
reset_all base/00-global.yaml sources/10-src-app.yaml sinks/90-sink-store.yaml
dc ps --format '{{.Name}} {{.Status}}'
write /var/log/app/smoke/main/app.log 5 smoke
sleep 6
check 11 /var/log/app/smoke/main/app.log
vq 11 '* | limit 2'
docker logs $P-vector-1 2>&1 | tail -5
