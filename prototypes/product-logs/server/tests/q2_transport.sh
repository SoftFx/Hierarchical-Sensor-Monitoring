#!/bin/sh
# Q2 (transport host -> intake) with a real host Vector: http sink, NDJSON, zstd / gzip / none,
# through Caddy (HTTPS h2, forward_auth). The gRPC "vector" sink: sender-grpc*.yaml (FINDINGS).
. "$(dirname "$0")/lib.sh"

for comp in zstd gzip none; do
  RUN="q2-$comp-$(date +%s)"
  say "compression=$comp"
  sed "s/compression: zstd/compression: $comp/" "$HERE/sender/sender.yaml" > "$HERE/sender/gen-$comp.yaml"
  SENDER_CONFIG="gen-$comp.yaml" dc --profile sender up -d --force-recreate sender >/dev/null 2>&1
  sleep 3
  dc exec -T sender sh -c "mkdir -p /var/log/hsm/app1/main && for i in \$(seq 1 200); do echo \"$RUN line \$i\"; done >> /var/log/hsm/app1/main/app.log"
  sleep 6
  vq "$VLS" 0 "\"$RUN\" | stats by (product, product_type, host, application, log) count() lines"
  echo "sender errors: $(dc logs --no-log-prefix sender 2>&1 | grep -c ERROR)"
  dc stop sender >/dev/null 2>&1
  rm -f "$HERE/sender/gen-$comp.yaml"
done
say "Caddy access to the intake: protocol and encoding (h2 over TLS)"
dc logs --no-log-prefix --since 60s caddy 2>&1 | grep -o '"proto":"[^"]*"' | sort | uniq -c
