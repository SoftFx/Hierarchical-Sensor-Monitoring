#!/bin/sh
# Q4 continued: intake sink with a disk buffer. Does the intake acknowledge once the lines are in
# its own disk buffer (before the store has them)? Store stopped 70 s, host Vector writes 100
# lines; then the intake is restarted while the store is still down: is anything lost?
. "$(dirname "$0")/lib.sh"
LOG=/var/log/hsm/app1/main/app.log
count() { vq "$VLS" 0 "\"$1\" | stats count() lines, count_uniq(_msg) uniq"; }
ts() { date -u +%H:%M:%S; }

python - "$(wp "$HERE/intake/intake.yaml")" "$(wp "$HERE/intake/gen-diskbuf.yaml")" <<'EOF'
import sys
s = open(sys.argv[1]).read()
s = s.replace("""    batch:
      max_events: 1000
      timeout_secs: 1
    # Vector 0.63""", """    batch:
      max_events: 1000
      timeout_secs: 1
    buffer:
      type: disk
      max_size: 268435488
      when_full: block
    # Vector 0.63""", 1)
open(sys.argv[2], "w").write(s)
EOF
grep -c 'type: disk' "$HERE/intake/gen-diskbuf.yaml"
INTAKE_CONFIG=gen-diskbuf.yaml dc up -d --force-recreate intake >/dev/null 2>&1
dc --profile sender up -d sender >/dev/null 2>&1
sleep 5

RUN="q4d-$(date +%s)"
dc stop vl-short >/dev/null 2>&1; echo "$(ts) vl-short stopped"
echo "plain client: $(c -o /dev/null -m 60 -w 'status=%{http_code} time=%{time_total}s' -X POST "$GW/ingest/http" -H 'Authorization: Bearer key-alpha' --data-binary "{\"_msg\":\"$RUN curl\"}")"
dc exec -T sender sh -c "for i in \$(seq 1 100); do echo \"$RUN line \$i\"; done >> $LOG"
sleep 20
echo "$(ts) restart the intake while the store is down (buffer must survive)"
INTAKE_CONFIG=gen-diskbuf.yaml dc restart intake >/dev/null 2>&1
sleep 40
dc start vl-short >/dev/null 2>&1; echo "$(ts) vl-short started"
sleep 30
count "$RUN"
echo "host Vector warnings/errors:"
dc logs --no-log-prefix --since 120s sender 2>&1 | grep -E 'WARN|ERROR' | grep -v verify_ | grep -c .
rm -f "$HERE/intake/gen-diskbuf.yaml"
dc up -d --force-recreate intake >/dev/null 2>&1
