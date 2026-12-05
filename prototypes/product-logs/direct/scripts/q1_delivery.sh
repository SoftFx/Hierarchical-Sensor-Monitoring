#!/usr/bin/env bash
# Q1: direct delivery semantics. Per case: 20 lines healthy; failure on; 30 lines; Vector restarted
# during the failure (unless "noreset"); 10 more lines; failure off; ledger vs store, checkpoint vs size.
# Usage: q1_delivery.sh [case...]   cases: vl_stop proxy_down pw_store pw_host pw_host_reload vl_hang
. "$(dirname "$0")/lib.sh"
CASES="${*:-vl_stop proxy_down pw_store pw_host pw_host_reload vl_hang}"
BASE="base/00-global.yaml sources/10-src-app.yaml sinks/90-sink-store.yaml"
# Each case starts from a fresh stack (RESET_EACH=1, default). The first run used one stack for all
# cases: results/q1_delivery_one_stack.txt shows how the pw_host case left later cases blocked.
[ "${RESET_EACH:-1}" = 1 ] || reset_all $BASE

fail_on() {
  case $1 in
    vl_stop) docker stop $P-vl-1 >/dev/null ;;                        # proxy answers 502
    proxy_down) docker stop $P-caddy-1 >/dev/null ;;                  # host cannot connect
    pw_store) docker exec $P-caddy-1 caddy reload --config /etc/caddy/Caddyfile.rotated --adapter caddyfile 2>&1 | tail -1 ;;
    pw_host|pw_host_reload) T cp /work/vector/sinks/90-sink-store.wrongpw.yaml /etc/vector/conf.d/90-sink-store.yaml ;;
    vl_hang) docker pause $P-vl-1 >/dev/null ;;                       # store accepts the connection, never answers
  esac
}
fail_off() {
  case $1 in
    vl_stop) docker start $P-vl-1 >/dev/null ;;
    proxy_down) docker start $P-caddy-1 >/dev/null ;;
    pw_store) docker exec $P-caddy-1 caddy reload --config /etc/caddy/Caddyfile --adapter caddyfile 2>&1 | tail -1 ;;
    pw_host|pw_host_reload) T cp /work/vector/sinks/90-sink-store.yaml /etc/vector/conf.d/90-sink-store.yaml ;;
    vl_hang) docker unpause $P-vl-1 >/dev/null ;;
  esac
}

for c in $CASES; do
  [ "${RESET_EACH:-1}" = 1 ] && reset_all $BASE
  F=/var/log/app/q1-$c/main/app.log
  T0=$(now)
  say "case $c ($T0)"
  write $F 20 "$c"
  sleep 6
  echo "-- healthy, 20 lines written"; check 11 $F
  fail_on $c
  sleep 2
  write $F 30 "$c"
  hold=15; [ $c = vl_hang ] && hold=45
  sleep $hold
  echo "-- failure for ${hold}s, 30 more lines written"; check 11 $F
  if [ $c != pw_host_reload ]; then
    docker restart -t 10 $P-vector-1 >/dev/null
    sleep 8
    echo "-- Vector restarted during the failure"; check 11 $F
  fi
  write $F 10 "$c"
  sleep 8
  echo "-- 10 more lines written during the failure"; check 11 $F
  fail_off $c
  sleep 25
  echo "-- failure off, 25 s later"; check 11 $F
  case $c in pw_host|pw_host_reload)
    echo "-- Vector's reload state (a changed sink waits for its retrying request)"
    vlog $T0 | grep -E 'Reloading|has reloaded|Configuration file changed|reload' | cut -c1-160
    docker restart -t 10 $P-vector-1 >/dev/null
    sleep 15
    echo "-- Vector restarted after the fix"; check 11 $F ;;
  esac
  echo "-- Vector log during the case: distinct warnings/errors (count, text without time/ids)"
  vlog $T0 | grep -E ' (WARN|ERROR) ' | sed -E 's/^[^ ]+ +//; s/request_id=[0-9]+/request_id=N/; s/retry_attempt=[0-9]+/retry_attempt=N/; s/internal_log_rate_limit=[a-z]+//' | sort | uniq -c | sort -rn | head -12
done
say "store metrics"
vlm 'vl_rows_ingested_total|vl_rows_dropped_total|vl_http_errors_total\{path="/insert/jsonline"|vl_too_long'
