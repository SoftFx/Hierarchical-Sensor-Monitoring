#!/usr/bin/env bash
# Q5, the edge cases: rotation (rename + new file), a new file with the same first line,
# and a writer that holds its file open and is quiet for longer than the period.
# Usage: q5_rotation.sh <sink sample> <source sample>
source "$(dirname "$0")/lib.sh"
SINK=${1:-sink_files_safe.yaml}; SRC=${2:-file_root.yaml}
PERIOD=5
D=/var/log/hsm/app1/main

reset_all
put_conf "$SINK" sink.yaml
put_conf "$SRC" source_root.yaml
start_vector
say "CASE rotation sink=$SINK source=$SRC (period $PERIOD s)"

say "R1: server down (500); f.log gets 10 lines; rotated (renamed f.log -> f.log.1, not matching *.log); new f.log 10 lines"
stub_mode 500 >/dev/null
write_lines $D/f.log 10 r1-old
sleep 4
tools mv $D/f.log $D/f.log.1
write_lines $D/f.log 10 r1-new
sleep 8
check --period $PERIOD
stub_mode ok >/dev/null
wait_recv 20 40
sleep 3
check --period $PERIOD

say "R2: a NEW file whose first line equals the first line of an already-read file (r1-new line 0)"
tools mv $D/f.log $D/f.log.2
write_lines $D/f.log 1 r1-new
write_lines $D/f.log 4 r2-more
sleep 8
check --period $PERIOD
tools sh -c "head -c 300 $D/f.log; echo; ls -la $D"

say "W: a writer holds w.log open: 3 lines, quiet 12 s (more than the period), 3 more lines"
T=$(ts)
dc exec -T -d tools python /scripts/slow_writer.py $D/w.log 3 12 2 w
sleep 9
echo "-- during the quiet time (file open by the writer):"
tools python /scripts/agent_check.py --period $PERIOD --open-check $D 2>&1 | grep -E 'w.log|decision'
tools python /scripts/agent_check.py --period $PERIOD $D 2>&1 | grep -E 'w.log' | sed 's/^/   without --open-check: /'
sleep 10
vlog_since "$T" | grep -iE 'remov|delet' | head -5
check --period $PERIOD
