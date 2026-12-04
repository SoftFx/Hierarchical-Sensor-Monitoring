#!/bin/sh
# Q7 (store operations) on vl-short: retention change, snapshot backup + restore, restart time
# with data, delete by filter. Starts vl-short from an empty volume. Uses the verification port
# (never published in a deployment).
. "$(dirname "$0")/lib.sh"
V="http://127.0.0.1:18228/logs/short"
N="${ROWS:-1000000}"
# A helper container with the store's volume mounted (VictoriaLogs' image has no shell).
vol() { docker run --rm -v pl-server_vl-short:/vl -v pl-server_vl-restore:/restore python:3-slim sh -c "$1"; }
t0() { python -c 'import time;print(time.time())'; }
dt() { python -c "import time,sys;print(round(time.time()-float(sys.argv[1]),2))" "$1"; }
health_wait() { until [ "$(c -m 1 "$1/health" 2>/dev/null)" = OK ]; do sleep 0.05; done; }

say "fresh vl-short"
dc rm -sf vl-short >/dev/null 2>&1; docker volume rm pl-server_vl-short >/dev/null
dc up -d vl-short >/dev/null 2>&1; health_wait "$V"

say "load $N rows (spread over the last 3 days) directly into vl-short tenant 0:0, one request"
python - "$N" "$(wp "$HERE/results/load.ndjson")" <<'EOF'
import json, sys, time, random
n = int(sys.argv[1]); now = time.time()
prods = ["alpha", "beta", "zeta"]
with open(sys.argv[2], "w", newline="\n") as f:
    for i in range(n):
        t = now - random.random() * 3 * 86400
        p = prods[i % 3]
        f.write(json.dumps({"_time": time.strftime("%Y-%m-%dT%H:%M:%S", time.gmtime(t)) + ".%03dZ" % (i % 1000),
            "_msg": "load row %d of %s level=%s user=u%d" % (i, p, random.choice(["info", "warn", "error"]), i % 977),
            "product": p, "host": "h%d" % (i % 5), "application": "app%d" % (i % 4), "log": "main",
            "trace_id": "t%d" % (i % 10007)}) + "\n")
EOF
echo "$(wc -c < "$HERE/results/load.ndjson") bytes"
c -w 'insert status=%{http_code} time=%{time_total}s\n' -X POST -H 'Content-Type: application/stream+json' \
  "$V/insert/jsonline?_stream_fields=product,host,application,log" --data-binary @"$(wp "$HERE/results/load.ndjson")"
rm -f "$HERE/results/load.ndjson"
c -X POST "$V/internal/force_flush"
sleep 2
vq "$V" 0 '* | stats by (product) count() rows'
echo "partitions: $(c "$V/internal/partition/list")"
vol 'du -sh /vl; ls /vl/partitions'

say "a. retention: what the instance runs with; can it change without a restart?"
c "$V/flags" | grep -E 'retentionPeriod|maxDiskSpace|maxDiskUsagePercent'
echo "SIGHUP to VictoriaLogs:"; docker kill -s HUP pl-server-vl-short-1 >/dev/null; sleep 2
dc logs --no-log-prefix --since 5s vl-short 2>&1 | cut -c1-200 | tail -3
c "$V/flags" | grep -E 'retentionPeriod'
OLD=$(date -u -d '-2 days' +%Y%m%d)
echo "detach the partition $OLD (drops one day from queries without a restart):"
c -w ' status=%{http_code}\n' -X POST "$V/internal/partition/detach?name=$OLD"
vq "$V" 0 '* | stats count() rows'
vol "ls /vl/partitions"
echo "attach it back:"
c -w ' status=%{http_code}\n' -X POST "$V/internal/partition/attach?name=$OLD"
vq "$V" 0 '* | stats count() rows'

say "b. backup: snapshot of every partition, copy it out, restore into a fresh volume"
s=$(t0)
SNAP=$(c -X POST "$V/internal/partition/snapshot/create?partition_prefix=$(date -u +%Y)")
echo "snapshot/create ($(dt "$s") s) -> $SNAP"
echo "rows written after the snapshot (must not appear in the restore):"
c -o /dev/null -w '%{http_code}\n' -X POST -H 'Content-Type: application/stream+json' "$V/insert/jsonline?_stream_fields=product" \
  --data-binary '{"_msg":"after snapshot","product":"alpha"}'
docker volume create pl-server_vl-restore >/dev/null
# Lay each snapshot out as <restore>/partitions/<day>/ (the snapshot holds the partition's content).
vol 'set -e; mkdir -p /restore/partitions; for s in /vl/partitions/*/snapshots/*; do day=$(basename $(dirname $(dirname $s))); cp -a "$s" /restore/partitions/$day; done; ls /restore/partitions; du -sh /restore; ls /vl/partitions/$(ls /vl/partitions | head -1)/snapshots/*/'
docker run -d --name pl-server-vl-restore -p 127.0.0.1:18227:9428 \
  -v pl-server_vl-restore:/vl victoriametrics/victoria-logs:v1.55.0 -storageDataPath=/vl -retentionPeriod=60d >/dev/null
health_wait http://127.0.0.1:18227
echo "restored instance partitions: $(c http://127.0.0.1:18227/internal/partition/list)"
vq http://127.0.0.1:18227 0 '* | stats by (product) count() rows'
echo "'after snapshot' rows in restore: $(vq http://127.0.0.1:18227 0 '"after snapshot" | stats count() n')"
docker rm -f pl-server-vl-restore >/dev/null; docker volume rm pl-server_vl-restore >/dev/null
echo "snapshot cleanup:"
for p in $(echo "$SNAP" | tr -d '[]"' | tr ',' ' '); do c -X POST "$V/internal/partition/snapshot/delete" --data-urlencode "path=$p"; done; echo
echo "left: $(c "$V/internal/partition/snapshot/list")"

say "c. restart time with $N rows"
s=$(t0); dc stop vl-short >/dev/null 2>&1; echo "stop took $(dt "$s") s"
s=$(t0); dc start vl-short >/dev/null 2>&1; health_wait "$V"; echo "start to healthy: $(dt "$s") s"
s=$(t0); vq "$V" 0 '* | stats count() rows'; echo " first full count after start: $(dt "$s") s"
dc logs --no-log-prefix --since 20s vl-short 2>&1 | grep -E 'started VictoriaLogs|opened' | cut -c1-160 | head -3

say "d. delete by filter (-delete.enable): product:zeta"
vol 'du -s /vl'
s=$(t0)
TASK=$(c -X POST "$V/delete/run_task" --data-urlencode 'filter=product:zeta')
echo "run_task -> $TASK"
echo "query right after start of the task: $(vq "$V" 0 'product:zeta | stats count() rows')"
until [ "$(c "$V/delete/active_tasks")" = "[]" ]; do sleep 0.1; done
echo "task finished after $(dt "$s") s"
vq "$V" 0 '* | stats by (product) count() rows'
vol 'du -s /vl'
dc logs --no-log-prefix --since 60s vl-short 2>&1 | grep -iE 'delet' | cut -c1-200 | head -4
docker volume rm pl-server_vl-restore >/dev/null 2>&1 || true   # created by the vol() helper
