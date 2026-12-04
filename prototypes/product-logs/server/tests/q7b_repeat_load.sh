#!/bin/sh
# Q7 side finding, repeat: the exact generator of q7_store_ops.sh (print to a redirected stdout,
# random timestamps over 3 days), one request, into vl-long tenant 93. Also checks the file.
. "$(dirname "$0")/lib.sh"
N="${ROWS:-1000000}"
python - "$N" > "$HERE/results/load.ndjson" <<'EOF'
import json, sys, time, random
n = int(sys.argv[1]); now = time.time()
prods = ["alpha", "beta", "zeta"]
for i in range(n):
    t = now - random.random() * 3 * 86400
    p = prods[i % 3]
    print(json.dumps({"_time": time.strftime("%Y-%m-%dT%H:%M:%S", time.gmtime(t)) + ".%03dZ" % (i % 1000),
        "_msg": "load row %d of %s level=%s user=u%d" % (i, p, random.choice(["info","warn","error"]), i % 977),
        "product": p, "host": "h%d" % (i % 5), "application": "app%d" % (i % 4), "log": "main", "trace_id": "t%d" % (i % 10007)}))
EOF
echo "file: $(wc -l < "$HERE/results/load.ndjson") lines, $(wc -c < "$HERE/results/load.ndjson") bytes"
python -I -c "
import json,sys
bad=0
for i,l in enumerate(open(sys.argv[1],encoding='utf-8')):
    try: json.loads(l)
    except Exception as e:
        bad+=1
        if bad<3: print('bad line',i,repr(l[:80]))
print('unparsable lines:',bad)" "$(wp "$HERE/results/load.ndjson")"
c -w "status=%{http_code} time=%{time_total}s\n" -X POST -H 'Content-Type: application/stream+json' -H "AccountID: 93" \
  "$VLL/insert/jsonline?_stream_fields=product,host,application,log" --data-binary @"$(wp "$HERE/results/load.ndjson")"
rm -f "$HERE/results/load.ndjson"
sleep 3
echo "stored: $(vq "$VLL" 93 '* | stats count() n')"
c "$VLL/metrics" | grep -E '^vl_http_errors_total'
dc logs --no-log-prefix --since 60s vl-long 2>&1 | grep -E 'warn|error' | cut -c1-260 | head -4
