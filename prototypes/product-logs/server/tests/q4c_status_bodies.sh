#!/bin/sh
# Q4 continued: the intake's answer on a delivery failure vs on a malformed request, and the
# legacy-namespace header/body collision of the http_server source.
. "$(dirname "$0")/lib.sh"

say "1. fail-fast intake, store stopped: full answer"
sed -e 's/      timeout_secs: 20/      timeout_secs: 5\n      retry_attempts: 1/' "$HERE/intake/intake.yaml" > "$HERE/intake/gen-failfast.yaml"
INTAKE_CONFIG=gen-failfast.yaml dc up -d --force-recreate intake >/dev/null 2>&1
sleep 4
dc stop vl-short >/dev/null 2>&1
c -i -X POST "$GW/ingest/http" -H 'Authorization: Bearer key-alpha' --data-binary '{"_msg":"q4c delivery failure"}' | grep -vi '^date\|^alt-svc\|^via'
dc start vl-short >/dev/null 2>&1
say "2. malformed JSON (store up)"
sleep 3
c -i -X POST "$GW/ingest/http" -H 'Authorization: Bearer key-alpha' --data-binary '{"_msg": broken' | grep -vi '^date\|^alt-svc\|^via'
say "3. wrong Content-Encoding (claims zstd, plain body)"
c -i -X POST "$GW/ingest/http" -H 'Authorization: Bearer key-alpha' -H 'Content-Encoding: zstd' --data-binary '{"_msg":"x"}' | grep -vi '^date\|^alt-svc\|^via'
rm -f "$HERE/intake/gen-failfast.yaml"
dc up -d --force-recreate intake >/dev/null 2>&1

say "4. legacy namespace: body field named like a gate header vs the header"
cat > "$HERE/results/legacy.yaml" <<'EOF'
sources:
  in:
    type: http_server
    address: 0.0.0.0:8080
    decoding: { codec: json }
    framing: { method: newline_delimited }
    headers: [X-Hsm-Product]
sinks:
  out:
    type: console
    inputs: [in]
    encoding: { codec: json }
EOF
docker run -d --name pl-server-legacy --network pl-server_default -v "$(wp "$HERE/results"):/c:ro" timberio/vector:0.63.0-debian --config /c/legacy.yaml >/dev/null
sleep 4
docker run --rm --network pl-server_default python:3-slim python -c "
import urllib.request as u
r=u.Request('http://pl-server-legacy:8080/', data=b'{\"message\":\"m\",\"X-Hsm-Product\":\"from-body\"}', headers={'X-Hsm-Product':'from-gate'})
print('status', u.urlopen(r).status)"
sleep 2
docker logs pl-server-legacy 2>/dev/null | grep from-
docker rm -f pl-server-legacy >/dev/null
rm -f "$HERE/results/legacy.yaml"
