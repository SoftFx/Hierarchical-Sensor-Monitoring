#!/bin/sh
# Q1 (ingest gate) and Q3 (stamping): keys, credential forms, spoofed headers and fields, gate down.
. "$(dirname "$0")/lib.sh"
RUN="q1-$(date +%s)"
now() { date -u +%Y-%m-%dT%H:%M:%S.%3NZ; }

say "credential forms (expect 200 each)"
echo "bearer:  $(post key-alpha "{\"_msg\":\"$RUN bearer\",\"_time\":\"$(now)\"}")"
echo "basic:   $(c -o /dev/null -w '%{http_code}' -X POST "$GW/ingest/http" -u "x:key-alpha" --data-binary "{\"_msg\":\"$RUN basic\"}")"
echo "header:  $(c -o /dev/null -w '%{http_code}' -X POST "$GW/ingest/http" -H 'X-Hsm-Key: key-alpha' --data-binary "{\"_msg\":\"$RUN header\"}")"

say "refusals"
echo "no key:        $(c -o /dev/null -w '%{http_code}' -X POST "$GW/ingest/http" --data-binary "{\"_msg\":\"$RUN nokey\"}")"
echo "wrong key:     $(post key-wrong "{\"_msg\":\"$RUN wrong\"}")"
echo "key w/o logs:  $(post key-nologs "{\"_msg\":\"$RUN nologs\"}")"

say "spoofing: client sends the gate headers and its own product fields"
echo "spoof (key-beta, headers say alpha/tenant 7): $(post key-beta "{\"_msg\":\"$RUN spoof\",\"product\":\"alpha\",\"product_type\":\"evil\",\"X-Hsm-Product\":\"alpha\",\"hsm_account_id\":\"7\"}" \
  -H 'X-Hsm-Product: alpha' -H 'X-Hsm-Product-Type: evil' -H 'X-Hsm-Account-Id: 7' -H 'X-Hsm-Project-Id: 9')"
echo "spoof, header absent in auth answer (key-notype sends X-Hsm-Product-Type: evil): $(post key-notype "{\"_msg\":\"$RUN notype\"}" -H 'X-Hsm-Product-Type: evil')"
echo "lower-case spoof header (key-beta): $(post key-beta "{\"_msg\":\"$RUN lower\"}" -H 'x-hsm-product: alpha')"
echo "double header (key-beta, two X-Hsm-Product): $(post key-beta "{\"_msg\":\"$RUN double\"}" -H 'X-Hsm-Product: alpha' -H 'X-Hsm-Product: alpha2')"
echo "gamma key (tenant 7:0): $(post key-gamma "{\"_msg\":\"$RUN gamma\"}")"
echo "audit application -> long class: $(post key-alpha "{\"_msg\":\"$RUN audit\",\"application\":\"audit\",\"log\":\"main\"}")"

sleep 3
say "stored in vl-short tenant 0:0 (product, product_type, host, application, log)"
vq "$VLS" 0 "\"$RUN\" | fields _msg, product, product_type, host, application, log, X-Hsm-Product, hsm_account_id | sort by (_msg)"
say "stored in vl-short tenant 7:0"
vq "$VLS" 7 "\"$RUN\" | fields _msg, product, product_type"
say "stored in vl-long tenant 0:0"
vq "$VLL" 0 "\"$RUN\" | fields _msg, product, application, log"

say "gate log (credential form seen by the stub)"
dc logs --no-log-prefix --since 60s gate | grep '"event": "ingest"' | tail -12

say "gate down: everything refused"
dc stop gate >/dev/null 2>&1
echo "valid key, gate stopped: $(post key-alpha "{\"_msg\":\"$RUN gatedown\"}")"
dc start gate >/dev/null 2>&1
sleep 3
echo "valid key, gate back:    $(post key-alpha "{\"_msg\":\"$RUN gateback\"}")"
sleep 2
vq "$VLS" 0 "\"$RUN\" (gatedown OR gateback) | fields _msg"
