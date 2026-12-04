#!/usr/bin/env bash
# Q5: is a file that was not delivered ever removed / reported as delivered?
# Usage: q5_case.sh <sink sample> <source sample> <failure: 500|400|stop|hang>
#   sink sample:   sink_files_memory.yaml | sink_files_disk.yaml | sink_files_noack.yaml
#   source sample: file_root.yaml (no Vector removal) | file_root_remove.yaml (remove_after_secs: 5)
# Phases: healthy -> failure (longer than the 5 s period) -> Vector restart during failure -> recovery.
source "$(dirname "$0")/lib.sh"
SINK=$1; SRC=$2; FAIL=$3
PERIOD=5
fail_on()  { case $FAIL in stop) dc stop stub >/dev/null 2>&1 ;; *) stub_mode "$FAIL" >/dev/null ;; esac; }
fail_off() { case $FAIL in stop) dc start stub >/dev/null 2>&1; sleep 1 ;; *) stub_mode ok >/dev/null ;; esac; }

say "CASE sink=$SINK source=$SRC failure=$FAIL"
reset_all
put_conf "$SINK" sink.yaml
put_conf "$SRC" source_root.yaml
start_vector

say "phase 1: healthy; f1 gets 20 lines"
write_lines /var/log/hsm/app1/main/f1.log 20 p1
wait_recv 20 20
sleep 2
check --period $PERIOD

say "phase 2: failure '$FAIL' on; f1 +30 lines, new f2 25 lines; wait 15 s (3x the period)"
fail_on
write_lines /var/log/hsm/app1/main/f1.log 30 p2
write_lines /var/log/hsm/app1/main/f2.log 25 p2f2
sleep 15
buffer_metrics
check --period $PERIOD

say "phase 3: restart Vector while the failure lasts; wait 12 s"
T=$(ts)
dc restart vector >/dev/null 2>&1
sleep 12
vlog_since "$T" | grep -E 'Resuming|Found new file|remov|Remov|deleted|ERROR|WARN' | head -12
buffer_metrics
check --period $PERIOD

say "phase 4: failure off; wait for delivery"
fail_off
wait_recv 75 40
sleep 3
buffer_metrics
check --period $PERIOD

say "phase 5: healthy again; f1 and f2 get 5 more lines each (does the checkpoint jump over anything dropped?)"
write_lines /var/log/hsm/app1/main/f1.log 5 p5
write_lines /var/log/hsm/app1/main/f2.log 5 p5f2
sleep 12
buffer_metrics
check --period $PERIOD
