#!/bin/sh
# Q4 (end-to-end acknowledgement): host Vector (http sink, disk buffer, request timeout 30 s)
# -> Caddy -> intake (http_server, acks on) -> VictoriaLogs stopped / slow.
. "$(dirname "$0")/lib.sh"
LOG=/var/log/hsm/app1/main/app.log
write_lines() { dc exec -T sender sh -c "for i in \$(seq 1 $2); do echo \"$1 line \$i\"; done >> $LOG"; }
count() { vq "$VLS" 0 "\"$1\" | stats count() lines, count_uniq(_msg) uniq"; }
ts() { date -u +%H:%M:%S; }

dc --profile sender up -d --force-recreate sender >/dev/null 2>&1
sleep 4

say "A. plain client, intake acks only after the store: time of one POST with the store up"
c -o /dev/null -w 'status=%{http_code} time=%{time_total}s\n' -X POST "$GW/ingest/http" -H 'Authorization: Bearer key-alpha' --data-binary '{"_msg":"q4 timing"}'

say "B. store stopped for 70 s, host Vector writes 100 lines"
RUN="q4-stop-$(date +%s)"
dc stop vl-short >/dev/null 2>&1; echo "$(ts) vl-short stopped"
write_lines "$RUN" 100
echo "$(ts) plain client meanwhile (curl -m 40):"
c -o /dev/null -m 40 -w 'status=%{http_code} time=%{time_total}s\n' -X POST "$GW/ingest/http" -H 'Authorization: Bearer key-alpha' --data-binary "{\"_msg\":\"$RUN curl\"}"
sleep 30
dc start vl-short >/dev/null 2>&1; echo "$(ts) vl-short started"
sleep 45
count "$RUN"
echo "host Vector log during the outage:"
dc logs --no-log-prefix --since 150s sender 2>&1 | grep -E 'WARN|ERROR' | grep -v verify_ | sed -E 's/^([^ ]+) +([A-Z]+) .*(error=[^,]{0,140}).*/\1 \2 \3/' | head -8
echo "intake log during the outage:"
dc logs --no-log-prefix --since 150s intake 2>&1 | grep -E 'WARN|ERROR' | grep -v SECURITY | sed -E 's/^([^ ]+) +([A-Z]+) .*(error=[^,]{0,140}).*/\1 \2 \3/' | head -5

for pause in 15 45; do
  say "C. store hung (docker pause) for $pause s, host timeout 30 s"
  RUN="q4-pause$pause-$(date +%s)"
  dc pause vl-short >/dev/null 2>&1; echo "$(ts) paused"
  write_lines "$RUN" 100
  sleep "$pause"
  dc unpause vl-short >/dev/null 2>&1; echo "$(ts) unpaused"
  sleep 40
  count "$RUN"
done

say "D. lines the store skips but still answers 2xx (false acknowledgement?)"
RUN="q4-skip-$(date +%s)"
echo "old timestamp (2020, outside retention): $(post key-alpha "{\"_msg\":\"$RUN old\",\"_time\":\"2020-01-01T00:00:00Z\"}")"
echo "future timestamp (+30 days): $(post key-alpha "{\"_msg\":\"$RUN future\",\"_time\":\"$(date -u -d '+30 days' +%Y-%m-%dT%H:%M:%SZ)\"}")"
BIG=$(head -c 300000 /dev/zero | tr '\0' 'x')
echo "{\"_msg\":\"$RUN big $BIG\"}" > "$HERE/results/big.json"
echo "line of 300 KB: $(c -o /dev/null -w '%{http_code}' -X POST "$GW/ingest/http" -H 'Authorization: Bearer key-alpha' --data-binary @"$(wp "$HERE/results/big.json")")"
rm -f "$HERE/results/big.json"
sleep 3
echo "stored:"; vq "$VLS" 0 "\"$RUN\" | fields _time, _msg | format '<_time> <_msg>' as x | fields x" | cut -c1-120
c "http://127.0.0.1:18228/logs/short/metrics" | grep -E '^vl_rows_dropped_total'
dc logs --no-log-prefix --since 20s vl-short 2>&1 | grep -iE 'skip|ignor|warn|too' | cut -c1-260 | head -5
