#!/usr/bin/env bash
# Q3 follow-up: what the file source reports for a line over max_line_bytes, by size of the excess.
# Part C of q3_silent_drops.sh lost a 5 MB line (max_line_bytes 4 MiB) with no log line and no metric.
. "$(dirname "$0")/lib.sh"
one() { # one CONFIG LINE_BYTES [PRE_LINE_BYTES]   (PRE: a long line within the limit just before)
  reset_all base/00-global.yaml "$1" sinks/90-sink-store.yaml
  T0=$(now)
  T python -c "
import os, time
p='/var/log/app/q3a/main/app.log' if 'q3a' in '$1' else '/var/log/app/q3/nlog/app-x.log'
os.makedirs(os.path.dirname(p), exist_ok=True)
pre = ${3:-0}
for line in ['before ok'] + (['PRE ' + 'y'*(pre-5)] if pre else []) + ['LONG ' + 'z'*($2-6), 'after ok']:
    with open(p,'a') as f: f.write(line + '\n')
    time.sleep(0.2)
"
  sleep 8
  n=$(vq 11 '* | count() n' | grep -oE '[0-9]+')
  echo "config $1, long line $2 bytes, line before it ${3:-0} bytes: rows stored $n (of $([ -n "${3:-}" ] && echo 4 || echo 3) lines)"
  vlog $T0 | grep -iE 'exceed|discard|ERROR|WARN' | cut -c1-200 | head -3
  vem 'src_' | grep -E 'discarded_events_total|errors_total' | grep -v '^#' | cut -c1-220
}
one q3/a/10-src-q3a.yaml 150000      # max_line_bytes 102400 (default), 1.5x
one q3/a/10-src-q3a.yaml 300000      # default, 3x
one q3/a/10-src-q3a.yaml 5000000     # default, 49x
one q3/b/10-src-q3.yaml 5000000      # max_line_bytes 4 MiB, 1.2x
one q3/b/10-src-q3.yaml 9000000      # max_line_bytes 4 MiB, 2.1x
one q3/b/10-src-q3.yaml 5000000 1000000   # the part-C sequence: 1 MB line then 5 MB line
one q3/b/10-src-q3.yaml 5000000 300000
one q3/b/10-src-q3.yaml 9000000 1000000
