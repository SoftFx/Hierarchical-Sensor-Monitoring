#!/usr/bin/env bash
# Q2, the host side: what a 4xx does to the files pipeline with retry_strategy all.
. "$(dirname "$0")/lib.sh"
S="base/00-global.yaml sinks/90-sink-store.yaml"
reset_all $S sources/10-src-app.yaml q2/capture.yaml
docker exec -d $P-tools-1 python /work/tools/capture.py
sleep 1

say "2.0 what the sink sends (recorded by a stub)"
write /var/log/app/q2-capture/main/app.log 3 cap
sleep 4
T cat /ledger/capture.txt | head -20

say "2.1 one line with an unparseable time field, alone in its request, then good lines (no guard)"
T sh -c 'rm -f /etc/vector/conf.d/q2-capture.yaml /etc/vector/conf.d/capture.yaml'
put q2/badtime-noguard.yaml
sleep 3
F=/var/log/app/sep/q2-badtime/main/app.log
T0=$(now)
write $F 1 BADTIME
sleep 4
write $F 5 good
sleep 20
echo "-- 20 s later"; check 11 $F
vlog $T0 | grep -E ' (WARN|ERROR) ' | sed -E 's/^[^ ]+ +//; s/request_id=[0-9]+/request_id=N/; s/retry_attempt=[0-9]+/retry_attempt=N/' | sort | uniq -c | sort -rn | head -4
echo "-- other sources of the same sink are blocked too: 3 lines to another file"
write /var/log/app/q2-other/main/app.log 3 other
sleep 8
check 11 /var/log/app/q2-other/main/app.log
echo "-- fix the rule: guard added (config reload, no restart)"
T rm -f /etc/vector/conf.d/badtime-noguard.yaml
put q2/badtime-guard.yaml
put guard/80-guard.yaml
sleep 20
check 11 $F /var/log/app/q2-other/main/app.log
echo "-- Vector restarted"
docker restart -t 10 $P-vector-1 >/dev/null
sleep 15
check 11 $F /var/log/app/q2-other/main/app.log
vq 11 'BADTIME | fields _time, _msg, time_adjusted, original_time'

say "2.2 the unparseable time line inside a request with good lines (no guard)"
T rm -f /etc/vector/conf.d/badtime-guard.yaml /etc/vector/conf.d/80-guard.yaml
put q2/badtime-noguard.yaml
sleep 3
F2=/var/log/app/sep/q2-badtime/main/mixed.log
T sh -c "printf 'mixed good 0\nmixed BADTIME 1\nmixed good 2\n' >> $F2; printf 'mixed good 0\nmixed BADTIME 1\nmixed good 2\n' >> /ledger/var__log__app__sep__q2-badtime__main__mixed.log"
sleep 8
check 11 $F2
vlm 'vl_http_errors_total\{path="/insert/jsonline"'

say "2.3 proxy body limit 64 KB (413) with batch.max_bytes 1 MB"
docker exec $P-caddy-1 caddy reload --config /etc/caddy/Caddyfile.limit --adapter caddyfile 2>&1 | tail -1
F3=/var/log/app/q2-413/main/app.log
T0=$(now)
write $F3 300 big --pad 1000 --rand
sleep 15
echo "-- 15 s later"; check 11 $F3
echo "-- store log: requests cut by the proxy mid-body (lines before the cut were kept)"
docker logs --since $T0 $P-vl-1 2>&1 | grep -iE 'cannot read|unexpected EOF|cannot process' | cut -c1-220 | sort | uniq -c | head -4
echo "-- rows per line text (first 5 lines)"; vq 11 'file:="'$F3'" | stats by (_msg) count() n | sort by (_msg) | limit 5' | cut -c1-80
vlog $T0 | grep -E ' (WARN|ERROR) ' | sed -E 's/^[^ ]+ +//; s/request_id=[0-9]+/request_id=N/; s/retry_attempt=[0-9]+/retry_attempt=N/' | sort | uniq -c | sort -rn | head -3
echo "-- host fix: batch.max_bytes 60000 (config reload, no restart)"
T cp /work/vector/sinks/90-sink-store.small.yaml /etc/vector/conf.d/90-sink-store.yaml
sleep 20
check 11 $F3
echo "-- Vector restarted"
docker restart -t 10 $P-vector-1 >/dev/null
sleep 20
check 11 $F3

say "2.4 one event bigger than batch.max_bytes (60000): a 90 KB line"
F4=/var/log/app/q2-bigevent/main/app.log
T0=$(now)
write $F4 1 before
write $F4 1 huge --pad 90000
write $F4 1 after
sleep 10
check 11 $F4
vlog $T0 | grep -E ' (WARN|ERROR) ' | cut -c1-300 | head -4
vem 'store_files' | grep -iE 'discarded|error' | grep -v '^#' | head -6
docker exec $P-caddy-1 caddy reload --config /etc/caddy/Caddyfile --adapter caddyfile 2>&1 | tail -1
