# Shared helpers for the prototype tests. Source from a test script.
set -u
HERE="$(cd "$(dirname "$0")/.." && pwd)"
export MSYS_NO_PATHCONV=1
dc() { (cd "$HERE" && docker compose -p pl-server "$@"); }
GW="https://localhost:18243"
VLS="http://127.0.0.1:18228/logs/short"   # direct, verification only
VLL="http://127.0.0.1:18229"               # direct, verification only
c() { curl -sk "$@"; }
# Post one NDJSON line through the ingest gate: post KEY JSON [extra curl args]
post() { local key="$1" body="$2"; shift 2; c -o /dev/null -w '%{http_code}' -X POST "$GW/ingest/http" \
  -H "Authorization: Bearer $key" -H 'Content-Type: application/x-ndjson' --data-binary "$body" "$@"; }
# Query a VictoriaLogs instance directly (admin view). vq BASE TENANT_ACCOUNT QUERY
vq() { c "$1/select/logsql/query" -H "AccountID: $2" --data-urlencode "query=$3"; }
say() { printf '\n=== %s\n' "$*"; }
wp() { cygpath -m "$1" 2>/dev/null || echo "$1"; }   # path for native Windows curl
