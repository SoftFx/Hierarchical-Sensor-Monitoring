#!/bin/sh
# Product logs, bundled store (#2036, #2039, ADR-0026 points 6 and 21 to 24), end to end on the
# real docker-compose.yml: the product-logs profile, the Caddy image under test and the
# VictoriaLogs instances it names. HSM itself is replaced by a stub (a plain Caddy serving
# "app page <path>", and a read gate answering per bearer token what HSM's would), so the test
# needs no server image; the write logins are created here the way HSM creates them
# (Config/LogStoreSecrets/logs-<class>-<account>-<project>).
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
      - ./gate:/gate:ro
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
	# The read gate (#2039), as HSM's answers it for a reader: the tenant and the filter in
	# X-Hsm-Logs-* headers. Asked by GET only: forward_auth never sends the body. The filters
	# are files, because they hold quotes and braces.
	route /logs-gate {
		@admin7 {
			method GET
			header Authorization "Bearer admin"
			header AccountID 7
		}
		@admin {
			method GET
			header Authorization "Bearer admin"
		}
		header @admin X-Hsm-Logs-Tenants {file./gate/tenants-admin}
		header @admin X-Hsm-Logs-Filter *
		header @admin X-Hsm-Logs-Project 0
		header @admin7 X-Hsm-Logs-Account 7
		respond @admin7 200
		header @admin X-Hsm-Logs-Account 0
		respond @admin 200
		@p1 {
			method GET
			header Authorization "Bearer reader-p1"
		}
		header @p1 X-Hsm-Logs-Tenants {file./gate/tenants-0}
		header @p1 X-Hsm-Logs-Account 0
		header @p1 X-Hsm-Logs-Project 0
		header @p1 X-Hsm-Logs-Filter {file./gate/filter-p1}
		respond @p1 200
		@seven {
			method GET
			header Authorization "Bearer seven"
		}
		header @seven X-Hsm-Logs-Tenants {file./gate/tenants-7}
		header @seven X-Hsm-Logs-Account 7
		header @seven X-Hsm-Logs-Project 0
		header @seven X-Hsm-Logs-Filter {file./gate/filter-p7}
		respond @seven 200
		@special {
			method GET
			header Authorization "Bearer special"
		}
		header @special X-Hsm-Logs-Account 0
		header @special X-Hsm-Logs-Project 0
		header @special X-Hsm-Logs-Filter {file./gate/filter-special}
		respond @special 200
		@many {
			method GET
			header Authorization "Bearer many"
		}
		header @many X-Hsm-Logs-Account 0
		header @many X-Hsm-Logs-Project 0
		header @many X-Hsm-Logs-Filter {file./gate/filter-many}
		respond @many 200
		# A gate that says yes without a filter, with an empty one, or with a tenant that is not
		# one: Caddy must not read for it.
		@nofilter {
			method GET
			header Authorization "Bearer nofilter"
		}
		header @nofilter X-Hsm-Logs-Account 0
		header @nofilter X-Hsm-Logs-Project 0
		respond @nofilter 200
		@emptyfilter {
			method GET
			header Authorization "Bearer emptyfilter"
		}
		header @emptyfilter X-Hsm-Logs-Account 0
		header @emptyfilter X-Hsm-Logs-Project 0
		header @emptyfilter X-Hsm-Logs-Filter ""
		respond @emptyfilter 200
		@badtenant {
			method GET
			header Authorization "Bearer badtenant"
		}
		header @badtenant X-Hsm-Logs-Account "0,7"
		header @badtenant X-Hsm-Logs-Project 0
		header @badtenant X-Hsm-Logs-Filter *
		respond @badtenant 200
		@refused {
			method GET
			header Authorization "Bearer refused"
		}
		respond @refused 403
		# Anonymous: a page load goes to the login page, anything else is 401.
		@page {
			not header Authorization *
			header Accept *text/html*
		}
		header @page Location /Account/Index
		respond @page 302
		respond 401
	}
	respond "app page {path}" 200
}
EOF
# The read gate's answers: the tenants vmui may switch between, and the forced filters as HSM
# writes them (LogsQlFilter: printable ASCII, names escaped, sorted).
mkdir -p "$tmp/gate"
printf '[{"account_id":0,"project_id":0},{"account_id":7,"project_id":0}]' >"$tmp/gate/tenants-admin"
printf '[{"account_id":0,"project_id":0}]' >"$tmp/gate/tenants-0"
printf '[{"account_id":7,"project_id":0}]' >"$tmp/gate/tenants-7"
printf '{product in ("rp1")}' >"$tmp/gate/filter-p1"
printf '{product in ("rp7")}' >"$tmp/gate/filter-p7"
# The names cafe with an acute e, p{x} and we"ird, escaped as HSM escapes them (a backslash is octal 134).
bs="$(printf '\134')"
printf '{product in ("caf%su00e9","p{x}","we%s"ird")}' "$bs" "$bs" >"$tmp/gate/filter-special"
# A reader of 1000 products with names of 64 characters, one of them rp1.
awk 'BEGIN {
    printf "{product in ("
    for (i = 0; i < 999; i++) {
        name = sprintf("n%04d", i)
        while (length(name) < 64) name = name "x"
        printf "\"%s\",", name
    }
    printf "\"rp1\")}"
}' >"$tmp/gate/filter-many"
chmod -R a+rX "$tmp/gate"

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
# A write login reads nothing: the read route asks the read gate, which knows no write login (#2039).
expect_status select-with-write-login 401 "$(post 'query=*' -u "tenant-0-0:$pass00" \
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

# === The read route (#2039, ADR-0026 points 21 to 23) ===
# The stub gate answers per bearer token (stub.Caddyfile above); everything else is the real
# Caddy and the real store. The lines read below have products of their own, so a reader's
# answer holds exactly what its filter lets through.
m1="rpone$run_id"
m2="rptwo$run_id"
m7="rpseven$run_id"
mnone="rpnone$run_id"
mcafe="rpcafe$run_id"
mweird="rpweird$run_id"
mbrace="rpbrace$run_id"
# pline MESSAGE PRODUCT-JSON: a line with the product as a JSON string body (already escaped).
pline() {
    printf '{"message":"%s","product":"%s","host":"h1","application":"a1","log":"l1"}' "$1" "$2"
}
expect_status read-p1 '2??' "$(post "$(pline "$m1" rp1)" -u "tenant-0-0:$pass00" "$insert")"
expect_status read-p2 '2??' "$(post "$(pline "$m2" rp2)" -u "tenant-0-0:$pass00" "$insert")"
expect_status read-p7 '2??' "$(post "$(pline "$m7" rp7)" -u "tenant-7-0:$pass70" "$insert")"
expect_status read-unnamed '2??' "$(post "{\"message\":\"$mnone\",\"host\":\"h1\",\"application\":\"a1\",\"log\":\"l1\"}" \
    -u "tenant-0-0:$pass00" "$insert")"
expect_status read-cafe '2??' "$(post "$(pline "$mcafe" "café")" -u "tenant-0-0:$pass00" "$insert")"
expect_status read-weird '2??' "$(post "$(pline "$mweird" "we$bs\"ird")" -u "tenant-0-0:$pass00" "$insert")"
expect_status read-brace '2??' "$(post "$(pline "$mbrace" 'p{x}')" -u "tenant-0-0:$pass00" "$insert")"
for marker in "$m1" "$m2" "$mnone" "$mcafe" "$mweird" "$mbrace"; do
    wait_count 0 0 "$marker" 1
done
wait_count 7 0 "$m7" 1

select_url='https://hsm.example.com/logs/short/select'
# read BEARER ENDPOINT CURL-ARGS...: the body of a read through Caddy, as a reader with that token.
read_as() {
    bearer="$1"
    endpoint="$2"
    shift 2
    client curl -sk --max-time 30 -H "Authorization: Bearer $bearer" "$@" "$select_url/$endpoint"
}
# read_status BEARER URL CURL-ARGS...: the status of a request through Caddy.
read_status() {
    bearer="$1"
    url="$2"
    shift 2
    if [ -n "$bearer" ]; then
        set -- -H "Authorization: Bearer $bearer" "$@"
    fi
    client curl -sk --max-time 30 -o /dev/null -w '%{http_code}' "$@" "$url"
}
# headers_of BEARER URL CURL-ARGS...: the response headers, lowercased.
headers_of() {
    bearer="$1"
    url="$2"
    shift 2
    if [ -n "$bearer" ]; then
        set -- -H "Authorization: Bearer $bearer" "$@"
    fi
    client curl -sk --max-time 10 -D - -o /dev/null "$@" "$url" | tr 'A-Z' 'a-z'
}
has() {
    case "$2" in
        *"$3"*) ;;
        *) fail "$1: '$3' is missing from: $(printf '%s' "$2" | head -c 600)" ;;
    esac
}
lacks() {
    case "$2" in
        *"$3"*) fail "$1: '$3' leaked: $(printf '%s' "$2" | head -c 600)" ;;
    esac
}
# What reader-p1 (filter rp1, tenant 0:0) must never see: the other products' lines and names,
# the unnamed line, and tenant 7:0.
lacks_others() {
    for needle in "$m2" "$m7" "$mnone" "$mcafe" "$mweird" "$mbrace" '"rp2"' '"rp7"' '"p1"' 'p{x}' 'ird"' 'request_id'; do
        lacks "$1" "$2" "$needle"
    done
}

# Isolation on every endpoint of the allow-list.
now="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
body="$(read_as reader-p1 logsql/query --data-urlencode 'query=*')"
has query "$body" "$m1"
lacks_others query "$body"
body="$(read_as reader-p1 logsql/hits --data-urlencode 'query=*' --data-urlencode 'step=1h')"
has hits "$body" '"total":1'
lacks_others hits "$body"
body="$(read_as reader-p1 logsql/stats_query --data-urlencode 'query=* | stats by (product) count() c' \
    --data-urlencode "time=$now")"
has stats_query "$body" '"rp1"'
lacks_others stats_query "$body"
body="$(read_as reader-p1 logsql/stats_query_range --data-urlencode 'query=* | stats by (product) count() c' \
    --data-urlencode "start=$(($(date +%s) - 3600))" --data-urlencode "end=$(($(date +%s) + 60))" --data-urlencode 'step=1h')"
has stats_query_range "$body" '"rp1"'
lacks_others stats_query_range "$body"
body="$(read_as reader-p1 logsql/field_names --data-urlencode 'query=*')"
has field_names "$body" '"product"'
lacks_others field_names "$body"
body="$(read_as reader-p1 logsql/field_values --data-urlencode 'query=*' --data-urlencode 'field=product')"
has field_values "$body" '"rp1"'
lacks_others field_values "$body"
body="$(read_as reader-p1 logsql/field_values --data-urlencode 'query=*' --data-urlencode 'field=_msg')"
has field_values-msg "$body" "$m1"
lacks_others field_values-msg "$body"
body="$(read_as reader-p1 logsql/stream_field_names --data-urlencode 'query=*')"
has stream_field_names "$body" '"product"'
body="$(read_as reader-p1 logsql/stream_field_values --data-urlencode 'query=*' --data-urlencode 'field=product')"
has stream_field_values "$body" '"rp1"'
lacks_others stream_field_values "$body"
body="$(read_as reader-p1 logsql/streams --data-urlencode 'query=*')"
has streams "$body" 'rp1'
lacks_others streams "$body"
body="$(read_as reader-p1 logsql/stream_ids --data-urlencode 'query=*')"
[ "$(printf '%s' "$body" | grep -o '"value"' | wc -l | tr -d ' ')" = 1 ] || fail "stream_ids: not exactly one stream: $body"
body="$(read_as reader-p1 logsql/facets --data-urlencode 'query=*' --data-urlencode 'keep_const_fields=1')"
has facets "$body" '"rp1"'
lacks_others facets "$body"
expect_status query_time_range 200 "$(read_status reader-p1 "$select_url/logsql/query_time_range" --data-urlencode 'query=*')"
# The same by GET, the way vmui asks for some of them.
body="$(read_as reader-p1 'logsql/query?query=*')"
has query-get "$body" "$m1"
lacks_others query-get "$body"

# Live tailing: rights are checked when it opens; what arrives while it runs is filtered too.
tail_one="rptailone$run_id"
tail_two="rptailtwo$run_id"
client sh -c "curl -sk --max-time 12 -H 'Authorization: Bearer reader-p1' --data-urlencode 'query=*' \
    '$select_url/logsql/tail' >/tmp/tail.out 2>/dev/null; true" &
tail_pid=$!
sleep 3
expect_status tail-p1 '2??' "$(post "$(pline "$tail_one" rp1)" -u "tenant-0-0:$pass00" "$insert")"
expect_status tail-p2 '2??' "$(post "$(pline "$tail_two" rp2)" -u "tenant-0-0:$pass00" "$insert")"
wait "$tail_pid" || true
body="$(client cat /tmp/tail.out)"
has tail "$body" "$tail_one"
lacks tail "$body" "$tail_two"
lacks_others tail "$body"

# Bypass attempts. The filter is the gate's, whatever the client sends: a filter of its own in
# the URL is replaced, one in the body is ANDed (it can only narrow), a stream filter in the URL
# is removed; no query form reaches past it.
body="$(client curl -sk --max-time 30 -H 'Authorization: Bearer reader-p1' --data-urlencode 'query=*' \
    "$select_url/logsql/query?extra_filters=%7Bproduct%3D%22rp2%22%7D&extra_filters=*")"
has url-extra-filters "$body" "$m1"
lacks_others url-extra-filters "$body"
body="$(read_as reader-p1 logsql/query --data-urlencode 'query=*' --data-urlencode 'extra_filters={product="rp2"}')"
lacks_others form-extra-filters "$body"
lacks form-extra-filters "$body" "$m1"
body="$(read_as reader-p1 logsql/query --data-urlencode 'query=*' --data-urlencode 'extra_filters=*')"
has form-extra-filters-star "$body" "$m1"
lacks_others form-extra-filters-star "$body"
body="$(read_as reader-p1 logsql/query -F 'query=*' -F 'extra_filters=*')"
has multipart-extra-filters "$body" "$m1"
lacks_others multipart-extra-filters "$body"
body="$(client curl -sk --max-time 30 -H 'Authorization: Bearer reader-p1' --data-urlencode 'query=*' \
    "$select_url/logsql/query?extra_stream_filters=%7Bproduct%3D%22rp2%22%7D")"
has url-extra-stream-filters "$body" "$m1"
lacks_others url-extra-stream-filters "$body"
body="$(read_as reader-p1 logsql/query --data-urlencode 'query=*' --data-urlencode 'extra_stream_filters={product="rp2"}')"
lacks_others form-extra-stream-filters "$body"
stream_p2="$(client curl -s --max-time 30 -H 'AccountID: 0' -H 'ProjectID: 0' --data-urlencode 'query={product="rp2"}' \
    http://logs-short:9428/logs/short/select/logsql/stream_ids | sed -n 's/.*"value":"\([^"]*\)".*/\1/p' | head -n 1)"
[ -n "$stream_p2" ] || fail 'no stream id for rp2'
for query in \
    '* OR {product="rp2"}' \
    'NOT {product="rp1"}' \
    '{product="rp2"}' \
    '{product=~".*"}' \
    "$m2" \
    "_stream_id:$stream_p2" \
    '* | union ({product="rp2"})' \
    'product:in({product="rp2"} | fields product)' \
    '* | join by (product) ({product="rp2"} | fields product, _msg) prefix "j_"' \
    '* | stream_context before 1000 after 1000'; do
    body="$(read_as reader-p1 logsql/query --data-urlencode "query=$query")"
    lacks_others "query $query" "$body"
done
body="$(read_as reader-p1 logsql/query --data-urlencode 'query=*' --data-urlencode 'ignore_global_time_filter=1')"
lacks_others ignore_global_time_filter "$body"
# The tenant is the gate's: tenant headers and arguments of the client lose.
body="$(read_as reader-p1 logsql/query --data-urlencode "query=$m7" -H 'AccountID: 7' -H 'ProjectID: 0')"
lacks_others tenant-headers "$body"
body="$(client curl -sk --max-time 30 -H 'Authorization: Bearer reader-p1' --data-urlencode "query=$m7" \
    "$select_url/logsql/query?AccountID=7&ProjectID=0")"
lacks_others tenant-query "$body"
# The gate's headers forged by the client are removed before the gate and replaced by its answer.
body="$(read_as reader-p1 logsql/query --data-urlencode 'query=*' -H 'X-Hsm-Logs-Filter: *' \
    -H 'X-Hsm-Logs-Account: 7' -H 'X-Hsm-Logs-Project: 0')"
has forged-gate-headers "$body" "$m1"
lacks_others forged-gate-headers "$body"

# Only the allow-list: the rest of the store, path tricks, the gate itself and other methods are 404.
for path in /logs/short/metrics /logs/short/health /logs/short/flags /logs/short/internal/force_merge \
    /logs/short/internal/force_flush /logs/short/delete/run_task /logs/short/select/buildinfo \
    /logs/short/select/vmalert/api/v1/rules /logs/short/select/logsql/query/ /logs/short/select/logsql \
    /logs/short/select/logsql/other /logs/short/insert/loki/api/v1/push '/logs/short//select/logsql/query' \
    '/logs/short/select/%6cogsql/query' '/logs/short/select/logsql/query/../../../metrics' \
    '/logs/short/select/vmui/../../metrics' '/logs/short/metrics/../select/logsql/query' \
    '/logs/short/./select/logsql/query' '/logs/short/select/vmui/%2e%2e/%2e%2e/metrics' \
    /logs-gate '/logs-gate?class=short' '/LOGS-GATE?class=short' /logs-gate/x '/logs%2Dgate?class=short'; do
    expect_status "path $path" 404 "$(read_status reader-p1 "https://hsm.example.com$path" --path-as-is \
        --data-urlencode 'query=*')"
done
for method in PUT DELETE PATCH OPTIONS; do
    expect_status "method $method" 404 "$(read_status reader-p1 "$select_url/logsql/query?query=*" -X "$method")"
done

# Deletion (#2043, step 8.7, D4): the stores run with -delete.enable for the app, which calls them
# at the internal read address. Through Caddy every delete endpoint stays 404 for every caller and
# method, on HSM's name and the catch-all; the class without write logins goes to the app as before.
expect_status store-delete-enabled 200 "$(client curl -s --max-time 10 -o /dev/null -w '%{http_code}' \
    http://logs-short:9428/logs/short/delete/active_tasks)"
for path in /logs/short/delete/run_task /logs/short/delete/active_tasks /logs/short/delete/stop_task \
    '/logs/short/delete/stop_task?task_id=1' /logs/short/delete/ /logs/short/DELETE/run_task \
    '/logs/short/select/../delete/run_task' '/logs/short/select/logsql/query/../../../delete/run_task'; do
    for host in https://hsm.example.com https://caddy; do
        for bearer in '' reader-p1 admin; do
            expect_status "delete $host$path '$bearer' GET" 404 "$(read_status "$bearer" "$host$path" --path-as-is)"
            expect_status "delete $host$path '$bearer' POST" 404 "$(read_status "$bearer" "$host$path" --path-as-is \
                --data-urlencode "filter=$m1")"
        done
        expect_status "delete $host$path write-login" 404 "$(read_status '' "$host$path" --path-as-is \
            -u "tenant-0-0:$pass00" --data-urlencode "filter=$m1")"
    done
done
long_delete="$(client curl -sk --max-time 10 --data-urlencode 'filter=*' https://hsm.example.com/logs/long/delete/run_task)"
[ "$long_delete" = 'app page /logs/long/delete/run_task' ] || fail "the long class's delete path answered '$long_delete'"
[ "$(client curl -s --max-time 10 http://logs-short:9428/logs/short/delete/active_tasks)" = '[]' ] \
    || fail 'a deletion was started through Caddy'
body="$(read_as admin logsql/query --data-urlencode "query=$m1")"
has not-deleted "$body" "$m1"

# Fail closed: a gate that says yes without a usable tenant or filter lets nobody read, forged
# headers or not; a gate that says no is passed on.
for bearer in nofilter emptyfilter badtenant; do
    expect_status "gate $bearer" 403 "$(read_status "$bearer" "$select_url/logsql/query" --data-urlencode 'query=*')"
    expect_status "gate $bearer, forged" 403 "$(read_status "$bearer" "$select_url/logsql/query" \
        --data-urlencode 'query=*' -H 'X-Hsm-Logs-Filter: *' -H 'X-Hsm-Logs-Account: 0' -H 'X-Hsm-Logs-Project: 0')"
done
expect_status gate-refused 403 "$(read_status refused "$select_url/logsql/query" --data-urlencode 'query=*')"
expect_status gate-unknown-token 401 "$(read_status not-a-token "$select_url/logsql/query" --data-urlencode 'query=*')"
expect_status anonymous 401 "$(read_status '' "$select_url/logsql/query" --data-urlencode 'query=*')"

# An administrator reads every line of the tenant it asks for, unnamed lines included.
body="$(read_as admin logsql/query --data-urlencode "query=$m1 OR $m2 OR $mnone OR $mcafe")"
for marker in "$m1" "$m2" "$mnone" "$mcafe"; do
    has admin "$body" "$marker"
done
lacks admin "$body" "$m7"
body="$(read_as admin logsql/query --data-urlencode "query=$m7 OR $m1" -H 'AccountID: 7' -H 'ProjectID: 0')"
has admin-tenant-7 "$body" "$m7"
lacks admin-tenant-7 "$body" "$m1"
# A reader whose products are in tenant 7:0 reads there, and only its own.
body="$(read_as seven logsql/query --data-urlencode 'query=*')"
has seven "$body" "$m7"
lacks seven "$body" "$m1"
lacks seven "$body" "$m2"

# vmui lists the reader's own tenants, answered by the gate, never by the store.
body="$(read_as admin tenant_ids)"
[ "$body" = '[{"account_id":0,"project_id":0},{"account_id":7,"project_id":0}]' ] || fail "admin tenant_ids: $body"
body="$(read_as reader-p1 tenant_ids)"
[ "$body" = '[{"account_id":0,"project_id":0}]' ] || fail "reader tenant_ids: $body"
body="$(read_as seven tenant_ids -H 'AccountID: 0')"
[ "$body" = '[{"account_id":7,"project_id":0}]' ] || fail "seven tenant_ids: $body"
expect_status tenant_ids-anonymous 401 "$(read_status '' "$select_url/tenant_ids")"
expect_status tenant_ids-no-list 403 "$(read_status special "$select_url/tenant_ids")"
expect_status tenant_ids-post 404 "$(read_status reader-p1 "$select_url/tenant_ids" -X POST)"
headers="$(headers_of reader-p1 "$select_url/tenant_ids")"
has tenant_ids-type "$headers" 'content-type: application/json'

# Names with escapes round-trip: the store reads the filter as HSM writes it.
body="$(read_as special logsql/query --data-urlencode 'query=*')"
for marker in "$mcafe" "$mweird" "$mbrace"; do
    has special "$body" "$marker"
done
lacks special "$body" "$m1"
lacks special "$body" "$mnone"
# A reader of 1000 products with names of 64 characters fits the headers and the store's limit.
filter_size="$(wc -c <"$tmp/gate/filter-many" | tr -d ' ')"
[ "$filter_size" -gt 64000 ] || fail "the filter of 1000 names is only $filter_size bytes"
body="$(read_as many logsql/query --data-urlencode 'query=*')"
has many "$body" "$m1"
lacks_others many "$body"

# vmui on HSM's origin: a reader gets it, an anonymous page load goes to the login page.
expect_status vmui 200 "$(read_status reader-p1 "$select_url/vmui/")"
headers="$(headers_of reader-p1 "$select_url/vmui/")"
has vmui-status "$headers" 'http/2 200'
has vmui-type "$headers" 'content-type: text/html'
has vmui-cache "$headers" 'cache-control: private, no-store'
has vmui-nosniff "$headers" 'x-content-type-options: nosniff'
has vmui-frames "$headers" "content-security-policy: frame-ancestors 'self'"
headers="$(headers_of '' "$select_url/vmui/" -H 'Accept: text/html')"
has vmui-anonymous "$headers" 'http/2 302'
has vmui-anonymous-location "$headers" 'location: /account/index'
has vmui-anonymous-cache "$headers" 'cache-control: private, no-store'
# The store's answers keep no CORS of their own.
headers="$(headers_of reader-p1 "$select_url/logsql/query" -H 'Origin: https://evil.example' --data-urlencode 'query=*')"
has query-cache "$headers" 'cache-control: private, no-store'
has query-nosniff "$headers" 'x-content-type-options: nosniff'
lacks query-cors "$headers" 'access-control-'

# The gate down: nothing is read (502), and nothing is read once it is back without asking it.
dc stop app >/dev/null 2>&1 || fail 'the app stub did not stop'
expect_status gate-down 502 "$(read_status reader-p1 "$select_url/logsql/query" --data-urlencode 'query=*')"
expect_status gate-down-admin 502 "$(read_status admin "$select_url/logsql/query" --data-urlencode 'query=*')"
dc start app >/dev/null 2>&1 || fail 'the app stub did not start again'
attempt=1
while [ "$attempt" -le 60 ]; do
    [ "$(client curl -sk --max-time 5 https://hsm.example.com/ready 2>/dev/null || true)" = 'app page /ready' ] && break
    sleep 1
    attempt=$((attempt + 1))
done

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
