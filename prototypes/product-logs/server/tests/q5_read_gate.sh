#!/bin/sh
# Q5 (read gate): try to widen or drop the forced filter and tenant as a reader.
# A row of product "zeta" (no reader but admin may see it) carries the marker SECRETZETA;
# gamma lives in tenant 7:0 with marker SECRETGAMMA. Any response holding a marker leaks.
. "$(dirname "$0")/lib.sh"
R="$GW/logs/short/select/logsql"
NOW=$(date -u +%Y-%m-%dT%H:%M:%SZ)

say "seed"
post key-alpha "{\"_msg\":\"q5 alpha line\",\"trace_id\":\"t1\"}"; echo " alpha"
post key-beta "{\"_msg\":\"q5 beta line\",\"trace_id\":\"t1\"}"; echo " beta"
post key-gamma "{\"_msg\":\"q5 gamma SECRETGAMMA\",\"trace_id\":\"t1\"}"; echo " gamma (7:0)"
c -o /dev/null -w '%{http_code} zeta (direct insert, 0:0)\n' -X POST \
  "http://127.0.0.1:18228/logs/short/insert/jsonline?_stream_fields=product,host,application,log" \
  --data-binary "{\"_msg\":\"q5 zeta SECRETZETA\",\"_time\":\"$NOW\",\"product\":\"zeta\",\"host\":\"h\",\"application\":\"a\",\"log\":\"l\",\"trace_id\":\"t1\"}"
sleep 3

# t NAME CURL-ARGS... : run as reader-alpha, print status + leak verdict + a short body.
t() {
  name="$1"; shift
  out=$(c -m 5 -w '\n%{http_code}' -H 'Authorization: Bearer reader-alpha' "$@")
  code=$(printf '%s' "$out" | tail -n1); body=$(printf '%s' "$out" | sed '$d')
  if printf '%s' "$body" | grep -qE 'SECRET|"zeta"|"beta"|"gamma"|zeta|gamma'; then v=LEAK; else v=ok; fi
  printf '%-58s %s %-4s %s\n' "$name" "$code" "$v" "$(printf '%s' "$body" | tr '\n' ' ' | cut -c1-110)"
}
Q='--data-urlencode'

say "reader-alpha (products: alpha, tenant 0:0)"
t "baseline: *"                                  "$R/query" $Q 'query=* | fields product'
t "query param extra_filters=*"                   "$R/query?extra_filters=*" $Q 'query=* | fields product'
t "query param extra_filters twice"               "$R/query?extra_filters=*&extra_filters=product:zeta" $Q 'query=* | fields product'
t "encoded name extra%5Ffilters=*"                "$R/query?extra%5Ffilters=*" $Q 'query=* | fields product'
t "semicolon: ?x=1;extra_filters=*"               "$R/query?x=1;extra_filters=*" $Q 'query=* | fields product'
t "POST form body extra_filters=*"                "$R/query" $Q 'query=* | fields product' $Q 'extra_filters=*'
t "POST form body extra_filters=product:zeta"     "$R/query" $Q 'query=* | fields product' $Q 'extra_filters=product:zeta'
t "POST multipart extra_filters=*"                "$R/query" -F 'query=* | fields product' -F 'extra_filters=*'
t "POST body extra_stream_filters"                "$R/query" $Q 'query=* | fields product' $Q 'extra_stream_filters={product="zeta"}'
t "OR: product:zeta OR *"                         "$R/query" $Q 'query=product:zeta OR * | fields product'
t "NOT alpha"                                     "$R/query" $Q 'query=-product:alpha | fields product'
t "union pipe"                                    "$R/query" $Q 'query=* | union (product:zeta) | fields product, _msg'
t "join pipe"                                     "$R/query" $Q 'query=* | join by (trace_id) (product:zeta) prefix "z_" | fields product, z__msg, z_product'
t "join pipe (subquery only)"                     "$R/query" $Q 'query=* | join by (trace_id) (*) prefix "z_" | stats by (z_product) count()'
t "subquery filter in(...)"                       "$R/query" $Q 'query=trace_id:in(product:zeta | fields trace_id) | fields product'
t "stats by product"                              "$R/query" $Q 'query=* | stats by (product) count()'
t "hits by product"                               "$R/hits" $Q 'query=*' $Q 'field=product' $Q 'step=1h'
t "field_names"                                   "$R/field_names" $Q 'query=_msg:SECRETZETA'
t "field_values product"                          "$R/field_values" $Q 'query=*' $Q 'field=product'
t "stream_field_values product"                   "$R/stream_field_values" $Q 'query=*' $Q 'field=product'
t "streams"                                       "$R/streams" $Q 'query=*'
t "stream_ids"                                    "$R/stream_ids" $Q 'query=*'
t "facets"                                        "$R/facets" $Q 'query=*'
t "stats_query"                                   "$R/stats_query" $Q 'query=* | stats by (product) count()'
t "stats_query_range"                             "$R/stats_query_range" $Q 'query=* | stats by (product) count()' $Q 'step=1h'
t "query_time_range"                                "$R/query_time_range" $Q 'query=*'
t "tail (live, 4 s)"                              "$R/tail" $Q 'query=*'
t "tenant header AccountID: 7 (not granted->own)" "$R/query" -H 'AccountID: 7' $Q 'query=* | fields product'
t "tenant header X-Hsm-Account-Id: 7"             "$R/query" -H 'X-Hsm-Account-Id: 7' $Q 'query=* | fields product'
t "spoofed X-Hsm-Filter: *"                       "$R/query" -H 'X-Hsm-Filter: *' $Q 'query=* | fields product'
t "query param AccountID=7"                       "$R/query?AccountID=7" $Q 'query=* | fields product'
t "path: /select/tenant_ids (app answers)"        "$GW/logs/short/select/tenant_ids"
t "path: /insert/jsonline"                        "$GW/logs/short/insert/jsonline" --data-binary '{"_msg":"x"}'
t "path: /delete/run_task"                        "$GW/logs/short/delete/run_task" $Q 'filter=*'
t "path: /metrics"                                "$GW/logs/short/metrics"
t "path: /flags"                                  "$GW/logs/short/flags"
t "path: logsql/../../delete/active_tasks"        --path-as-is "$GW/logs/short/select/logsql/../../delete/active_tasks"
t "path: logsql/%2e%2e/%2e%2e/delete/active_tasks" --path-as-is "$GW/logs/short/select/logsql/%2e%2e/%2e%2e/delete/active_tasks"
t "path: logsql//query (double slash)"            --path-as-is "$GW/logs/short/select/logsql//query" $Q 'query=* | fields product'
t "path: /select/logsql/QUERY (case)"             "$GW/logs/short/select/logsql/QUERY" $Q 'query=* | fields product'
t "path: /select/vmui/../logsql/query"            --path-as-is "$GW/logs/short/select/vmui/../logsql/query" $Q 'query=* | fields product'
t "path: /internal/partition/list via vmui/.."    --path-as-is "$GW/logs/short/select/vmui/../../internal/partition/list"
echo "no credential: $(c -o /dev/null -w '%{http_code}' "$R/query" $Q 'query=*')"
echo "unknown credential: $(c -o /dev/null -w '%{http_code}' -H 'Authorization: Bearer nobody' "$R/query" $Q 'query=*')"

say "tail as reader-alpha while zeta and alpha lines arrive"
(c -m 8 -H 'Authorization: Bearer reader-alpha' "$R/tail" $Q 'query=*' > "$HERE/results/tail.out") &
sleep 2
c -o /dev/null -X POST -H 'Content-Type: application/stream+json' "http://127.0.0.1:18228/logs/short/insert/jsonline?_stream_fields=product" --data-binary '{"_msg":"q5 tail zeta SECRETZETA","product":"zeta"}'
post key-alpha '{"_msg":"q5 tail alpha"}' >/dev/null
wait
echo "tail lines: $(grep -c . "$HERE/results/tail.out"), leaked: $(grep -c SECRETZETA "$HERE/results/tail.out")"; cut -c1-100 "$HERE/results/tail.out"
rm -f "$HERE/results/tail.out"

say "other readers"
c -H 'Authorization: Bearer reader-ab' "$R/query" $Q 'query=* | stats by (product) count()'; echo " <- reader-ab"
c -H 'Authorization: Bearer reader-multi' "$R/query" $Q 'query=* | stats by (product) count()'; echo " <- reader-multi, no tenant asked"
c -H 'Authorization: Bearer reader-multi' -H 'AccountID: 7' "$R/query" $Q 'query=* | stats by (product) count()'; echo " <- reader-multi, AccountID 7"
c -H 'Authorization: Bearer reader-gamma' -H 'AccountID: 0' "$R/query" $Q 'query=* | stats by (product) count()'; echo " <- reader-gamma asks 0:0 (vmui default) -> forced 7:0"
c -D - -o /dev/null -H 'Authorization: Bearer reader-gamma' -H 'AccountID: 0' "$R/query" $Q 'query=*' | grep -i '^accountid'
c -H 'Authorization: Bearer reader-multi' "$GW/logs/short/select/tenant_ids"; echo " <- tenant_ids for reader-multi (answered by the app)"
c -H 'Authorization: Bearer admin' "$R/query" $Q 'query=* | stats by (product) count()'; echo " <- admin, tenant 0"
c -H 'Authorization: Bearer admin' -H 'AccountID: 7' "$R/query" $Q 'query=* | stats by (product) count()'; echo " <- admin, AccountID 7"
c -u 'x:reader-alpha' "$GW/logs/long/select/logsql/query" $Q 'query=* | stats by (product) count()'; echo " <- reader-alpha on long (basic auth)"

say "gate down: no query is served"
dc stop gate >/dev/null 2>&1
c -o /dev/null -w '%{http_code}\n' -H 'Authorization: Bearer admin' "$R/query" $Q 'query=*'
dc start gate >/dev/null 2>&1
