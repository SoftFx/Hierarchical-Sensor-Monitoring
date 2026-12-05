#!/usr/bin/env bash
# Q3 follow-up: repeat part C of q3_silent_drops.sh and read Vector's own log and metrics for the
# 5 MB line directly (the part-C run showed neither).
. "$(dirname "$0")/lib.sh"
reset_all base/00-global.yaml q3/c/10-src-q3.yaml guard/80-guard.yaml sinks/90-sink-store.yaml
T python /work/tools/q3_lines.py write c
sleep 12
T python /work/tools/q3_lines.py check c
echo "-- Vector log lines about long lines (whole log)"
docker logs $P-vector-1 2>&1 | grep -iE 'exceed|discard' | cut -c1-220
echo "-- Vector source metrics: received / discarded / errors"
vem 'src_q3nlog' | grep -E 'component_received_events_total|discarded_events_total|component_errors_total' | cut -c1-220
