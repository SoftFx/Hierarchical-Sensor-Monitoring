#!/bin/sh
# Product logs, bundled store (#2036, ADR-0026 points 6 and 24), end to end on the real
# docker-compose.yml: the product-logs profile, the Caddy image under test and the
# VictoriaLogs instances it names. HSM itself is replaced by a stub (a plain Caddy serving
# "app page <path>"), so the test needs no server image; the write logins are created here
# the way HSM creates them (Config/LogStoreSecrets/logs-<class>-<account>-<project>).
#
#   sh caddy/test-log-store.sh [caddy-image] [compose-project]
#
# Nothing is published on the host: every request comes from a curl container inside the
# compose network. Everything is removed at the end.
set -eu

image="${1:-hsm-caddy:test}"
project="${2:-hsm-log-store-test}"
repo="$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)"
tmp="$(mktemp -d)"
curl_image='curlimages/curl:8.23.0'
stub_image='caddy:2.11.4-alpine'

dc() {
    docker compose --project-name "$project" --project-directory "$tmp" \
        -f "$tmp/docker-compose.yml" -f "$tmp/docker-compose.override.yml" "$@"
}
cleanup() {
    status=$?
    dc down --volumes --remove-orphans >/dev/null 2>&1 || true
    # Docker creates the bind-mount sources and the containers write into them as root (LogStore/,
    # CaddyData/, LargeFiles/archives, Config/...), which a non-root runner cannot delete: hand the
    # whole tree back to this user from a container first.
    docker run --rm -v "$tmp:/t" --entrypoint chown "$stub_image" -R "$(id -u):$(id -g)" /t >/dev/null 2>&1 || true
    if ! rm -rf "$tmp"; then
        echo "log store compose test: could not remove $tmp" >&2
        [ "$status" -ne 0 ] || status=1
    fi
    exit "$status"
}
trap cleanup EXIT
fail() {
    echo "log store compose test: $*" >&2
    dc logs --no-color --tail 40 caddy logs-short >&2 || true
    exit 1
}

cp "$repo/docker-compose.yml" "$tmp/docker-compose.yml"
cat >"$tmp/.env" <<EOF
HSM_DOMAIN=hsm.example.com
HSM_CERTIFICATE=self-signed
COMPOSE_PROFILES=product-logs
HSM_LOGS_MODE=bundled
EOF
cat >"$tmp/docker-compose.override.yml" <<EOF
services:
  app:
    image: '$stub_image'
    container_name: '$project-app'
    command: ['caddy', 'run', '--config', '/etc/caddy/Caddyfile', '--adapter', 'caddyfile']
    healthcheck:
      test: ['CMD', 'true']
      interval: 1s
      timeout: 2s
      retries: 1
      start_period: 0s
    volumes: !override
      - ./stub.Caddyfile:/etc/caddy/Caddyfile:ro
  caddy:
    image: '$image'
    container_name: '$project-caddy'
    ports: !reset []
    networks:
      default:
        aliases: ['hsm.example.com']
  logs-short:
    container_name: '$project-logs-short'
  logs-long:
    container_name: '$project-logs-long'
  client:
    image: '$curl_image'
    container_name: '$project-client'
    entrypoint: ['sleep', '900']
    volumes:
      - ./run:/work:ro
EOF
cat >"$tmp/stub.Caddyfile" <<'EOF'
{
	persist_config off
	local_certs
	skip_install_trust
}
https://app:443, https://hsm.example.com:443 {
	tls internal
	respond "app page {path}" 200
}
EOF

# The write logins, as HSM creates them: 24 random bytes, base64url, one file per class and
# tenant. The long class gets none, so it must have no route.
secret() {
    head -c 24 /dev/urandom | base64 | tr '+/' '-_' | tr -d '=\n'
}
mkdir -p "$tmp/Config/LogStoreSecrets" "$tmp/run"
pass00="$(secret)"
pass70="$(secret)"
printf '%s' "$pass00" >"$tmp/Config/LogStoreSecrets/logs-short-0-0"
printf '%s\n' "$pass70" >"$tmp/Config/LogStoreSecrets/logs-short-7-0"
chmod 0600 "$tmp/Config/LogStoreSecrets/"*

# One batch above 1 MB: the route must not limit the body below that.
run_id="$(date +%s)$$"
pad="$(printf '%0480d' 0)"
awk -v m="mbig$run_id" -v pad="$pad" \
    'BEGIN { for (i = 0; i < 2500; i++) printf "{\"message\":\"%s n%d %s\",\"product\":\"p1\"}\n", m, i, pad }' \
    >"$tmp/run/big.jsonl"
big_size="$(wc -c <"$tmp/run/big.jsonl" | tr -d ' ')"
[ "$big_size" -gt 1048576 ] || fail "the big batch is only $big_size bytes"
chmod -R a+rX "$tmp/run"

services="$(dc config --services | sort | tr '\n' ' ')"
[ "$services" = 'app caddy client logs-long logs-short ' ] || fail "unexpected services: $services"
dc up -d --quiet-pull >/dev/null 2>&1 || { dc up -d; fail 'compose up failed'; }

client() {
    dc exec -T client "$@"
}
ready=false
attempt=1
while [ "$attempt" -le 60 ]; do
    app="$(client curl -sk --max-time 5 https://hsm.example.com/ready 2>/dev/null || true)"
    store="$(client curl -s --max-time 5 http://logs-short:9428/logs/short/health 2>/dev/null || true)"
    if [ "$app" = 'app page /ready' ] && [ "$store" = 'OK' ]; then
        ready=true
        break
    fi
    sleep 1
    attempt=$((attempt + 1))
done
[ "$ready" = true ] || fail "the stack did not start (app answered '$app', the store '$store')"

insert='https://hsm.example.com/logs/short/insert/jsonline'
# post NAME LINE CURL-ARGS...: prints the status code; the line is the request body.
post() {
    line="$1"
    shift
    client curl -sk --max-time 60 -o /dev/null -w '%{http_code}' \
        -H 'Content-Type: application/stream+json' --data-binary "$line" "$@"
}
expect_status() {
    name="$1"
    expected="$2"
    got="$3"
    case "$got" in
        $expected) ;;
        *) fail "$name: status $got, expected $expected" ;;
    esac
}
# A line as a host's Vector sends it: the text in message, the stamped fields beside it.
line() {
    printf '{"message":"%s","product":"p1","host":"h1","application":"a1","log":"l1"}' "$1"
}
# The same with a time of its own and a field of high cardinality: line MESSAGE PRODUCT.
sline() {
    printf '{"message":"%s","timestamp":"%s","product":"%s","host":"h1","application":"a1","log":"l1","request_id":"%s"}' \
        "$1" "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$2" "$1"
}
# The values of a field over the tenant's streams (what HSM's name listing reads).
stream_values() {
    client curl -s --max-time 30 -H "AccountID: $1" -H "ProjectID: $2" --data-urlencode 'query=*' \
        --data-urlencode "field=$3" http://logs-short:9428/logs/short/select/logsql/stream_field_values
}
# count ACCOUNT PROJECT QUERY: how many lines the store holds in that tenant.
count() {
    client curl -s --max-time 30 -H "AccountID: $1" -H "ProjectID: $2" \
        --data-urlencode "query=$3" http://logs-short:9428/logs/short/select/logsql/query \
        | grep -c . || true
}
wait_count() {
    want="$4"
    attempt=1
    while [ "$attempt" -le 20 ]; do
        got="$(count "$1" "$2" "$3")"
        [ "$got" = "$want" ] && return 0
        sleep 1
        attempt=$((attempt + 1))
    done
    fail "tenant $1:$2, query $3: $got lines, expected $want"
}
expect_none() {
    got="$(count "$1" "$2" "$3")"
    [ "$got" = 0 ] || fail "tenant $1:$2, query $3: $got lines, expected none"
}

# A line posted with the login of tenant 0:0 is found in that tenant.
expect_status with-login '2??' "$(post "$(line "mok$run_id")" -u "tenant-0-0:$pass00" "$insert")"
# Refused: no login, a wrong password, and the password of another tenant's login.
expect_status no-login 401 "$(post "$(line "mnologin$run_id")" "$insert")"
expect_status wrong-password 401 "$(post "$(line "mwrong$run_id")" -u "tenant-0-0:not-the-password" "$insert")"
expect_status other-tenant-password 401 "$(post "$(line "mswap$run_id")" -u "tenant-0-0:$pass70" "$insert")"
expect_status unknown-user 401 "$(post "$(line "munknown$run_id")" -u "tenant-9-9:$pass00" "$insert")"
# A forged tenant loses: the tenant is the login's, whatever the host sends.
expect_status forged-to-0 '2??' "$(post "$(line "ma7$run_id")" -u "tenant-7-0:$pass70" \
    -H 'AccountID: 0' -H 'ProjectID: 0' "$insert")"
expect_status forged-to-7 '2??' "$(post "$(line "ma0$run_id")" -u "tenant-0-0:$pass00" \
    -H 'AccountID: 7' -H 'ProjectID: 0' "$insert")"
expect_status forged-query '2??' "$(post "$(line "maq$run_id")" -u "tenant-0-0:$pass00" \
    "$insert?AccountID=7&ProjectID=0")"
# Fields beyond the host's own line are not taken.
expect_status extra-fields '2??' "$(post "$(line "mextra$run_id")" -u "tenant-0-0:$pass00" \
    -H 'VL-Extra-Fields: injected2=yes' "$insert?extra_fields=injected=yes")"
# The stream, message and time fields are the bundled store's own (ADR-0026 point 2): a host that
# names none gets them, and what a host names (query arguments or headers) is replaced.
expect_status no-stream-fields '2??' "$(post "$(sline "msfnone$run_id" "psfnone$run_id")" -u "tenant-0-0:$pass00" "$insert")"
expect_status other-stream-fields '2??' "$(post "$(sline "msfother$run_id" "psfother$run_id")" -u "tenant-0-0:$pass00" \
    -H 'VL-Stream-Fields: request_id' -H 'VL-Msg-Field: host' -H 'VL-Time-Field: log' \
    "$insert?_stream_fields=request_id&_msg_field=product&_time_field=application")"
# A batch above 1 MB passes whole.
expect_status big-batch '2??' "$(client curl -sk --max-time 60 -o /dev/null -w '%{http_code}' \
    -u "tenant-0-0:$pass00" -H 'Content-Type: application/stream+json' \
    --data-binary @/work/big.jsonl "$insert")"

# Only POST to the JSON-lines insert endpoint: everything else of the store is unreachable.
expect_status get-insert 404 "$(client curl -sk --max-time 10 -o /dev/null -w '%{http_code}' \
    -u "tenant-0-0:$pass00" "$insert")"
expect_status select 404 "$(post 'query=*' -u "tenant-0-0:$pass00" \
    https://hsm.example.com/logs/short/select/logsql/query)"
expect_status metrics 404 "$(client curl -sk --max-time 10 -o /dev/null -w '%{http_code}' \
    https://hsm.example.com/logs/short/metrics)"
expect_status other-insert 404 "$(post "$(line "mbulk$run_id")" -u "tenant-0-0:$pass00" \
    https://hsm.example.com/logs/short/insert/elasticsearch/_bulk)"
expect_status health 404 "$(client curl -sk --max-time 10 -o /dev/null -w '%{http_code}' \
    https://hsm.example.com/logs/short/health)"

# The long class has no logins, so no route: its path goes to the app like any other.
long_body="$(client curl -sk --max-time 10 -u "tenant-0-0:$pass00" -H 'Content-Type: application/stream+json' \
    --data-binary "$(line "mlong$run_id")" https://hsm.example.com/logs/long/insert/jsonline)"
[ "$long_body" = 'app page /logs/long/insert/jsonline' ] || fail "the long class answered '$long_body'"

wait_count 0 0 "mok$run_id" 1
wait_count 7 0 "ma7$run_id" 1
wait_count 0 0 "ma0$run_id" 1
wait_count 0 0 "maq$run_id" 1
wait_count 0 0 "mextra$run_id" 1
wait_count 0 0 "mbig$run_id" 2500
# The message field is message whatever the host asked for, and both products are stream values;
# the host's own choice (request_id) is not a stream field.
wait_count 0 0 "msfnone$run_id" 1
wait_count 0 0 "msfother$run_id" 1
products="$(stream_values 0 0 product)"
for product in "psfnone$run_id" "psfother$run_id"; do
    printf '%s' "$products" | grep -F "\"$product\"" >/dev/null \
        || fail "$product is not a stream value of product: $products"
done
for field in host application log; do
    stream_values 0 0 "$field" | grep -F '"value"' >/dev/null || fail "$field is not a stream field"
done
if stream_values 0 0 request_id | grep -F "msfother$run_id" >/dev/null; then
    fail 'the stream fields a host asked for were taken'
fi
expect_none 0 0 "ma7$run_id"
expect_none 7 0 "ma0$run_id"
expect_none 7 0 "maq$run_id"
expect_none 7 0 "mok$run_id"
expect_none 0 0 'injected:yes'
expect_none 0 0 'injected2:yes'
for refused in mnologin mwrong mswap munknown mbulk; do
    expect_none 0 0 "$refused$run_id"
    expect_none 7 0 "$refused$run_id"
done

# The drop counters HSM reads (ILogStoreClient.GetDropCountersAsync) are on /metrics under the
# class prefix inside the network.
metrics="$(client curl -s --max-time 10 http://logs-short:9428/logs/short/metrics)"
printf '%s\n' "$metrics" | grep -F 'vl_rows_dropped_total{' >/dev/null || fail 'no vl_rows_dropped_total on /metrics'
printf '%s\n' "$metrics" | grep -F 'vl_too_long_lines_skipped_total' >/dev/null \
    || fail 'no vl_too_long_lines_skipped_total on /metrics'

# Turned off: HSM_LOGS_MODE removed from .env, the store still running and the login files still
# there. The recreated Caddy has no write route: the path goes to the app, nothing reaches the store.
grep -v '^HSM_LOGS_MODE=' "$tmp/.env" >"$tmp/.env.off"
mv "$tmp/.env.off" "$tmp/.env"
dc up -d caddy >/dev/null 2>&1 || fail 'caddy was not recreated without HSM_LOGS_MODE'
off_body=''
attempt=1
while [ "$attempt" -le 60 ]; do
    off_body="$(client curl -sk --max-time 5 -u "tenant-0-0:$pass00" -H 'Content-Type: application/stream+json' \
        --data-binary "$(line "moff$run_id")" "$insert" 2>/dev/null || true)"
    [ "$off_body" = 'app page /logs/short/insert/jsonline' ] && break
    sleep 1
    attempt=$((attempt + 1))
done
[ "$off_body" = 'app page /logs/short/insert/jsonline' ] || fail "with the mode off the write route answered '$off_body'"
sleep 2
expect_none 0 0 "moff$run_id"

echo 'hsm-caddy log store compose tests passed'
