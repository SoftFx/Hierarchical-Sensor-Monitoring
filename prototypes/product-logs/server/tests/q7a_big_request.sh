#!/bin/sh
# Q7 side finding: one large jsonline request (1M rows, ~188 MB) lost rows while answering 200.
# Compare LF and CRLF line endings, each into its own tenant of vl-long (verification port).
. "$(dirname "$0")/lib.sh"
N="${ROWS:-1000000}"
for eol in lf crlf; do
  python - "$N" "$eol" "$(wp "$HERE/results/big-$eol.ndjson")" <<'EOF'
import json, sys
n, eol, path = int(sys.argv[1]), sys.argv[2], sys.argv[3]
nl = "\r\n" if eol == "crlf" else "\n"
with open(path, "w", newline="") as f:
    for i in range(n):
        f.write(json.dumps({"_msg": "big row %d level=info user=u%d" % (i, i % 977), "product": "p%d" % (i % 3),
                            "host": "h%d" % (i % 5), "trace_id": "t%d" % (i % 10007)}) + nl)
EOF
  T=$([ "$eol" = lf ] && echo 91 || echo 92)
  echo "$eol: $(wc -l < "$HERE/results/big-$eol.ndjson") lines, $(wc -c < "$HERE/results/big-$eol.ndjson") bytes, tenant $T"
  c -w "status=%{http_code} time=%{time_total}s\n" -X POST -H 'Content-Type: application/stream+json' -H "AccountID: $T" \
    "$VLL/insert/jsonline?_stream_fields=product,host" --data-binary @"$(wp "$HERE/results/big-$eol.ndjson")"
  rm -f "$HERE/results/big-$eol.ndjson"
  sleep 3
  echo "stored: $(vq "$VLL" "$T" '* | stats count() n')"
done
dc logs --no-log-prefix --since 60s vl-long 2>&1 | grep -E 'warn|error' | cut -c1-260 | head -4
