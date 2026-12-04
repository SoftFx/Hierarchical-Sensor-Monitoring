#!/bin/sh
# Q4/Q7: is a line VictoriaLogs answered 200 for durable? Insert, wait, SIGKILL the store
# (unclean stop: OOM, crash), restart, count.
#   default: vl-short of the compose project (default -inmemoryDataFlushInterval=5s)
#   FLUSH=1s: a separate throw-away instance started with -inmemoryDataFlushInterval=1s
. "$(dirname "$0")/lib.sh"
if [ -n "${FLUSH:-}" ]; then
  V="http://127.0.0.1:18227"; CONT=pl-server-vl-flush
  docker rm -f $CONT >/dev/null 2>&1
  docker run -d --name $CONT -p 127.0.0.1:18227:9428 -v pl-server_vl-flush:/vl victoriametrics/victoria-logs:v1.55.0 \
    -storageDataPath=/vl -inmemoryDataFlushInterval="$FLUSH" >/dev/null
  start() { docker start $CONT >/dev/null; }
else
  V="http://127.0.0.1:18228/logs/short"; CONT=pl-server-vl-short-1
  start() { dc start vl-short >/dev/null 2>&1; }
fi
health_wait() { until [ "$(c -m 1 "$1/health" 2>/dev/null)" = OK ]; do sleep 0.05; done; }
health_wait "$V"
echo "instance: $CONT, flush interval: ${FLUSH:-5s (default)}"
for delay in ${DELAYS:-0 5 10 15 20 30}; do
  RUN="q7c-$delay-$(date +%s)"
  python -c "
import json,sys
for i in range(10000): print(json.dumps({'_msg': '%s row %d' % (sys.argv[1], i), 'product': 'alpha'}))" "$RUN" > "$HERE/results/k.ndjson"
  code=$(c -o /dev/null -w '%{http_code}' -X POST -H 'Content-Type: application/stream+json' "$V/insert/jsonline?_stream_fields=product" --data-binary @"$(wp "$HERE/results/k.ndjson")")
  sleep "$delay"; before=$(vq "$V" 0 "\"$RUN\" | stats count() n")
  docker kill -s KILL $CONT >/dev/null
  start; health_wait "$V"
  echo "insert 10000 rows -> $code, SIGKILL after ${delay}s, visible before kill: $before, after restart: $(vq "$V" 0 "\"$RUN\" | stats count() n")"
done
rm -f "$HERE/results/k.ndjson"
if [ -n "${FLUSH:-}" ]; then docker rm -f $CONT >/dev/null; docker volume rm pl-server_vl-flush >/dev/null; fi
