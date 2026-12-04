#!/usr/bin/env bash
# Q4: docker_logs source and short-lived containers.
source "$(dirname "$0")/lib.sh"
LBL=(--label pl-host-linux.test=1 --label com.docker.compose.project=demo-proj)
cleanup() { docker ps -aq --filter label=pl-host-linux.test=1 | xargs -r docker rm -f >/dev/null; }
# short <name> <lines> <rm|keep>: a container that prints <lines> lines and exits at once
short() {
  local rmflag=(); [ "$3" = rm ] && rmflag=(--rm)
  local t0=$(date +%s.%N)
  docker run "${rmflag[@]}" --name "$1" "${LBL[@]}" --label "com.docker.compose.service=$1" python:3-slim \
    python -c "import sys
w=sys.stdout.write
for i in range($2): w('$1 line %d\n' % i)" >/dev/null
  echo "$1: $2 lines, ${3}, container lived $(python -c "print(round($(date +%s.%N)-$t0,2))") s (incl. docker run overhead)"
}
count() { tools python /scripts/container_count.py "$@"; }

cleanup
reset_all
put_conf docker_all.yaml
start_vector
sleep 3

say "short-lived containers while Vector runs"
for n in 10 1000 100000; do
  short "plhl-n$n-rm" $n rm
  short "plhl-n$n-keep" $n keep
done
sleep 15
count plhl-n

say "containers that ran and exited while Vector was STOPPED"
dc stop vector >/dev/null 2>&1
short plhl-offline-rm 50 rm
short plhl-offline-keep 50 keep
start_vector
sleep 10
count plhl-offline

say "a long-running container while Vector restarts (1 line / 50 ms for 8 s)"
docker run -d --rm --name plhl-steady "${LBL[@]}" python:3-slim python -u -c "import time
for i in range(160):
    print('plhl-steady line %d' % i); time.sleep(0.05)" >/dev/null
sleep 3
T=$(ts)
dc restart vector >/dev/null 2>&1
sleep 10
count plhl-steady
vlog_since "$T" | grep -iE 'docker|container' | grep -v 'Retrying' | head -8

say "fields of one container event"
count plhl-n10-keep --sample
cleanup
