#!/usr/bin/env bash
# Q6: fields of a file event; application/log from the path; the host name inside a container.
source "$(dirname "$0")/lib.sh"
show_last() { tools python -c "import json;l=open('/stubdata/received.ndjson').read().splitlines();print(json.dumps(json.loads(l[-1]),indent=1))"; }

reset_all
dc up -d --force-recreate vector >/dev/null 2>&1; start_vector
put_conf sink_files_memory.yaml sink.yaml
put_conf file_root.yaml source_root.yaml
sleep 3
say "a line under /var/log/hsm/billing/audit/ (container hostname: compose 'hostname:' = vector-in-container)"
write_lines /var/log/hsm/billing/audit/2026-12-04.log 1 fields
wait_recv 1 15
show_last

say "a path that does not follow the convention (/var/log/hsm/loose.log, /var/log/hsm/a/b/c/deep.log)"
tools sh -c 'mkdir -p /var/log/hsm/a/b/c && echo "loose line" > /var/log/hsm/loose.log && echo "deep line" > /var/log/hsm/a/b/c/deep.log'
sleep 5
stub_stats | python -c "import sys,json;[print(' ',k,v) for k,v in json.load(sys.stdin)['by_source'].items()]"

say "host name: Vector in a container with no 'hostname:' (Docker default = container id)"
reset_all
VECTOR_CONTAINER_HOSTNAME= dc up -d --force-recreate vector >/dev/null 2>&1; start_vector
put_conf sink_files_memory.yaml sink.yaml; put_conf file_root.yaml source_root.yaml; sleep 3
write_lines /var/log/hsm/billing/audit/x.log 1 host1; wait_recv 1 15
show_last | grep '"host"'

say "host name: VECTOR_HOSTNAME env set (real host name passed by the agent)"
reset_all
dc run -d --name pl-host-linux-vector-hn -e VECTOR_HOSTNAME=real-host-01 --no-deps vector >/dev/null 2>&1 || true
put_conf sink_files_memory.yaml sink.yaml; put_conf file_root.yaml source_root.yaml; sleep 4
write_lines /var/log/hsm/billing/audit/y.log 1 host2; wait_recv 1 15
show_last | grep '"host"'
docker rm -f pl-host-linux-vector-hn >/dev/null 2>&1

say "host name: uts: host (container shares the host's UTS namespace; here the host is the Docker Desktop VM)"
reset_all
docker run -d --name pl-host-linux-vector-uts --uts host --network pl-host-linux_default \
  -v pl-host-linux_conf:/etc/vector/conf.d -v pl-host-linux_hsmlogs:/var/log/hsm -v pl-host-linux_vdata:/var/lib/vector \
  -v "$PROTO_DIR/vector/base:/etc/vector/base:ro" timberio/vector:0.63.0-debian \
  --config-dir /etc/vector/base --config-dir /etc/vector/conf.d --watch-config >/dev/null
put_conf sink_files_memory.yaml sink.yaml; put_conf file_root.yaml source_root.yaml; sleep 4
write_lines /var/log/hsm/billing/audit/z.log 1 host3; wait_recv 1 15
show_last | grep '"host"'
docker exec pl-host-linux-vector-uts cat /proc/sys/kernel/hostname
docker rm -f pl-host-linux-vector-uts >/dev/null 2>&1
dc up -d --force-recreate vector >/dev/null 2>&1; start_vector
