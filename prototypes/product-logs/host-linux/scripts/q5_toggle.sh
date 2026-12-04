#!/usr/bin/env bash
# Q5, mechanism (a) as the agent would run it: removal on while healthy, switched off by a config
# reload as soon as delivery fails, switched on again after recovery.
source "$(dirname "$0")/lib.sh"
D=/var/log/hsm/app1/main
reset_all
put_conf sink_files_safe.yaml sink.yaml
put_conf file_root_remove.yaml source_root.yaml
start_vector

say "1. healthy, removal on (5 s): f1 10 lines"
write_lines $D/f1.log 10 t1
wait_recv 10 20
sleep 8
check --period 5

say "2. server fails (500); f2 20 lines; the agent switches removal off 1 s later (config reload)"
stub_mode 500 >/dev/null
write_lines $D/f2.log 20 t2
sleep 1
T=$(ts)
put_conf file_root.yaml source_root.yaml
sleep 15
vlog_since "$T" | grep -E 'reloaded|Starting file server|Resuming|Found new' | head -5
check --period 5

say "3. server back; delivery of f2 (duplicates caused by the reload?)"
stub_mode ok >/dev/null
wait_recv 30 40
sleep 3
check --period 5

say "4. agent switches removal on again; f2 should go 5 s later"
put_conf file_root_remove.yaml source_root.yaml
sleep 12
check --period 5

say "5. the race: removal on, server fails; the agent has not reacted yet (no reload); f3 10 lines"
stub_mode 500 >/dev/null
write_lines $D/f3.log 10 t3
sleep 10
check --period 5
dc restart vector >/dev/null 2>&1; sleep 5
stub_mode ok >/dev/null; sleep 15
check --period 5
