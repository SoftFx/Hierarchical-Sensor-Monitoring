#!/usr/bin/env bash
# Q5/Q6 follow-up: Vector's memory depends on the CPUs it sees (this Docker host has 24). Repeat the
# validate measurement with 2 CPUs visible, measure an idle running Vector with 24 and 2 CPUs,
# and rerun two load points (rules 5000/s and guard 20000/s) with the Vector container on 2 CPUs.
. "$(dirname "$0")/lib.sh"
V=${P}_tools-data
say "validate, 20 sources, container limited to 2 CPUs (cpuset 0-1), 10 runs"
docker run --rm --cpuset-cpus 0-1 -v $V:/ledger -v "$(cd "$HERE" && pwd -W 2>/dev/null || pwd):/work:ro" python:3-slim \
  python /work/tools/measure.py 10 /ledger/vector validate --no-environment --config-dir /ledger/q6/conf20
say "vector test, 20 sources, container limited to 2 CPUs, 5 runs"
docker run --rm --cpuset-cpus 0-1 -v $V:/ledger -v "$(cd "$HERE" && pwd -W 2>/dev/null || pwd):/work:ro" python:3-slim \
  python /work/tools/measure.py 5 sh -c "/ledger/vector test /ledger/q6/test20/*.yaml"

for cpus in all 0-1; do
  say "idle Vector with the 20-source config (no log lines), cpuset $cpus, RSS after 20 s"
  docker rm -f pl-direct-idle >/dev/null 2>&1
  extra=""; [ $cpus != all ] && extra="--cpuset-cpus $cpus"
  docker run -d --name pl-direct-idle $extra --network ${P}_default -v $V:/ledger:ro --tmpfs /var/lib/vector \
    timberio/vector:0.63.0-debian --config-dir /ledger/q6/conf20 >/dev/null
  sleep 20
  docker exec pl-direct-idle grep -E 'VmHWM|VmRSS|Threads' /proc/1/status | tr -s ' \t' ' ' | tr '\n' ' '; echo
  docker rm -f pl-direct-idle >/dev/null
done
