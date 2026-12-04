#!/usr/bin/env bash
# Q7: what lives in data_dir and what breaks when it is lost.
source "$(dirname "$0")/lib.sh"
LBL=(--label pl-host-linux.test=1)
count() { tools python /scripts/container_count.py "$@"; }

reset_all
put_conf sink_files_safe.yaml sink.yaml
put_conf file_root.yaml source_root.yaml
put_conf docker_all.yaml
start_vector
sleep 2

say "files: f1 20 lines delivered; then data_dir wiped while Vector is stopped; start again"
write_lines /var/log/hsm/app1/main/f1.log 20 d1
wait_recv 20 20
tools sh -c 'find /var/lib/vector -maxdepth 2 | sort'
dc stop vector >/dev/null 2>&1
tools sh -c 'rm -rf /var/lib/vector/*'
start_vector
sleep 8
check --period 5

say "containers: server down (500); a container prints 50 lines into the disk buffer; Vector restarts (data_dir kept)"
stub_reset; stub_mode 500 >/dev/null
docker run --rm --name plhl-dd-keep "${LBL[@]}" python:3-slim python -c "
for i in range(50): print('plhl-dd-keep line %d' % i)" >/dev/null
sleep 5
buffer_metrics | grep containers
dc restart vector >/dev/null 2>&1; sleep 5
buffer_metrics | grep containers
stub_mode ok >/dev/null; sleep 10
count plhl-dd

say "containers: server down; a container prints 50 lines; data_dir wiped while Vector is stopped"
stub_mode 500 >/dev/null
docker run --rm --name plhl-dd-wipe "${LBL[@]}" python:3-slim python -c "
for i in range(50): print('plhl-dd-wipe line %d' % i)" >/dev/null
sleep 5
buffer_metrics | grep containers
dc stop vector >/dev/null 2>&1
tools sh -c 'rm -rf /var/lib/vector/*'
start_vector
stub_mode ok >/dev/null; sleep 10
count plhl-dd
echo "(plhl-dd-wipe missing above = its 50 lines are lost)"
