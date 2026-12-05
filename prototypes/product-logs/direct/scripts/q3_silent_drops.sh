#!/usr/bin/env bash
# Q3: what is lost without an error. A: Vector's file source with its default max_line_bytes.
# B: long lines let through, no guard: what the store drops with 200. C: the same lines with the guard.
. "$(dirname "$0")/lib.sh"
SINK=sinks/90-sink-store.yaml

say "A: file source, default max_line_bytes (102400), no guard"
reset_all base/00-global.yaml q3/a/10-src-q3a.yaml $SINK
T0=$(now)
T python /work/tools/q3_lines.py write a
sleep 8
T python /work/tools/q3_lines.py check a
echo "-- checkpoint vs size"; check 11 /var/log/app/q3a/main/app.log | cut -c1-62
echo "-- Vector log"; vlog $T0 | grep -iE 'line|discard|WARN|ERROR' | cut -c1-300 | head
echo "-- Vector metrics of the source"; vem 'src_q3a' | grep -iE 'discard|error|events_total|bytes' | grep -v '^#' | head -12

for part in b c; do
  if [ $part = b ]; then
    say "B: max_line_bytes 4 MiB, NO guard"
    reset_all base/00-global.yaml q3/b/10-src-q3.yaml $SINK
  else
    say "C: max_line_bytes 4 MiB, WITH guard"
    reset_all base/00-global.yaml q3/c/10-src-q3.yaml guard/80-guard.yaml $SINK
  fi
  T0=$(now)
  M0=$(vlm 'vl_rows_dropped_total|vl_too_long_lines_skipped_total' | tr '\n' ' ')
  T python /work/tools/q3_lines.py write $part
  sleep 12
  T python /work/tools/q3_lines.py check $part
  echo "-- checkpoint vs size (ckpt == size: Vector counts every line as delivered)"
  check 11 /var/log/app/q3/nlog/app-$part.log /var/log/app/q3/json/app-$part.log | cut -c1-62
  echo "-- store drop counters before: $M0"
  echo "-- store drop counters after:"; vlm 'vl_rows_dropped_total|vl_too_long_lines_skipped_total'
  echo "-- store log (warnings)"; docker logs --since $T0 $P-vl-1 2>&1 | grep -iE 'warn|skip|ignor|drop' | cut -c1-260 | head -8
  echo "-- Vector log"; vlog $T0 | grep -iE "discard|exceed|WARN|ERROR" | cut -c1-200 | head -6; echo "-- Vector source metrics"; vem "src_q3" | grep -E "discarded|errors_total" | grep -v "^#"
done
