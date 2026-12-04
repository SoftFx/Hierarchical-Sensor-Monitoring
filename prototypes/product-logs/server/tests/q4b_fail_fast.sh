#!/bin/sh
# Q4 continued: (1) a 300 KB line; (2) an intake that gives up quickly (retry_attempts 1,
# timeout 5 s) so the host gets an error before its own 30 s timeout: what status, does the
# host retry from its disk buffer, are there duplicates or losses?
. "$(dirname "$0")/lib.sh"
LOG=/var/log/hsm/app1/main/app.log
count() { vq "$VLS" 0 "\"$1\" | stats count() lines, count_uniq(_msg) uniq"; }
ts() { date -u +%H:%M:%S; }

say "1. a line of 300 KB (VictoriaLogs -insert.maxLineSizeBytes default 256 KB)"
RUN="q4b-big-$(date +%s)"
python -c "import json,sys;print(json.dumps({'_msg': sys.argv[1] + ' big ' + 'x'*300000}))" "$RUN" > "$HERE/results/big.json"
echo "status: $(c -o /dev/null -w '%{http_code}' -X POST "$GW/ingest/http" -H 'Authorization: Bearer key-alpha' --data-binary @"$(wp "$HERE/results/big.json")")"
rm -f "$HERE/results/big.json"
sleep 3
echo "stored rows: $(vq "$VLS" 0 "\"$RUN\" | stats count() n")"
dc logs --no-log-prefix --since 10s vl-short 2>&1 | grep -iE 'skip|too long|maxLineSize' | cut -c1-220 | head -2
c "http://127.0.0.1:18228/logs/short/metrics" | grep -E '^vl_(rows_dropped_total|too_long_lines_skipped_total)' | grep -v ' 0$'

say "2. fail-fast intake: retry_attempts 1, request timeout 5 s"
sed -e 's/      timeout_secs: 20/      timeout_secs: 5\n      retry_attempts: 1/' "$HERE/intake/intake.yaml" > "$HERE/intake/gen-failfast.yaml"
INTAKE_CONFIG=gen-failfast.yaml dc up -d --force-recreate intake >/dev/null 2>&1
dc --profile sender up -d sender >/dev/null 2>&1
sleep 5
RUN="q4b-ff-$(date +%s)"
dc stop vl-short >/dev/null 2>&1; echo "$(ts) vl-short stopped"
echo "plain client: $(c -o /dev/null -m 60 -w 'status=%{http_code} time=%{time_total}s' -X POST "$GW/ingest/http" -H 'Authorization: Bearer key-alpha' --data-binary "{\"_msg\":\"$RUN curl\"}")"
dc exec -T sender sh -c "for i in \$(seq 1 100); do echo \"$RUN line \$i\"; done >> $LOG"
sleep 60
dc start vl-short >/dev/null 2>&1; echo "$(ts) vl-short started"
sleep 40
count "$RUN"
echo "host Vector:"
dc logs --no-log-prefix --since 110s sender 2>&1 | grep -E 'WARN|ERROR' | grep -v verify_ | grep -v 'Internal log' | sed -E 's/.*(retries: |internal_events::http_client: )//' | cut -c1-160 | sort | uniq -c | head -6
rm -f "$HERE/intake/gen-failfast.yaml"
dc up -d --force-recreate intake >/dev/null 2>&1
