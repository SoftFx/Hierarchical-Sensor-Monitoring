#!/bin/sh
# Filter size: a reader who may see 5001 products; the gate answers with a ~120 KB filter header.
. "$(dirname "$0")/lib.sh"
say "reader-many (5001 names)"
c -w ' status=%{http_code} time=%{time_total}s\n' -H 'Authorization: Bearer reader-many' "$GW/logs/short/select/logsql/query" \
  --data-urlencode 'query=* | stats by (product) count()'
c -o /dev/null -w 'vmui page: status=%{http_code}\n' -H 'Authorization: Bearer reader-many' "$GW/logs/short/select/vmui/"
dc logs --no-log-prefix --since 20s caddy vl-short 2>&1 | grep -iE 'error|warn|too' | cut -c1-200 | head -3
