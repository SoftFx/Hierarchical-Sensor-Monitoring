# Shared helpers for the host-linux prototype scripts. Sourced by every test script.
set -u
export MSYS_NO_PATHCONV=1
PROTO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
command -v cygpath >/dev/null && PROTO_DIR="$(cygpath -m "$PROTO_DIR")"
dc() { docker compose -p pl-host-linux -f "$PROTO_DIR/compose.yaml" "$@"; }
tools() { dc exec -T tools "$@"; }
vsh() { dc exec -T vector bash -c "$1"; }
# put_conf <sample-name> [<target-name>]: the "agent" writes a config file into conf.d
put_conf() { tools cp "/samples/$1" "/etc/vector/conf.d/${2:-$1}"; }
rm_conf() { tools rm -f "/etc/vector/conf.d/$1"; }
clear_conf() { tools sh -c 'rm -rf /etc/vector/conf.d/*'; }
stub_mode() { curl -s "http://localhost:18180/_mode?m=$1"; echo; }
stub_stats() { curl -s http://localhost:18180/_stats; }
stub_reset() { curl -s http://localhost:18180/_reset >/dev/null; }
metric() { curl -s http://localhost:18198/metrics | grep -v '^#' | grep -E "$1"; }
vlog_since() { dc logs --no-log-prefix --since "$1" vector 2>&1; }
ts() { date -u +%Y-%m-%dT%H:%M:%SZ; }
say() { echo; echo "=== $(ts) $*"; }
# write_lines <path> <count> [prefix]: append numbered lines to a log file (as an application would)
write_lines() { tools python /scripts/write_lines.py "$@"; }
checkpoints() { tools sh -c 'for f in /var/lib/vector/*/checkpoints.json; do echo "$f"; cat "$f"; echo; done'; }
mark() { echo "file written at $(tools date -u +%T.%3N) (container clock)"; }

# reset_all: stop Vector, wipe its config dir, data dir, logs, the stub record and ledger.
reset_all() {
  dc start stub >/dev/null 2>&1
  dc stop vector >/dev/null 2>&1
  tools sh -c 'rm -rf /etc/vector/conf.d/* /var/lib/vector/* /var/log/hsm/* /srv/extlogs/* /stubdata/ledger'
  stub_reset; stub_mode ok >/dev/null
}
start_vector() {
  dc start vector >/dev/null 2>&1
  for i in $(seq 1 30); do curl -sf localhost:18186/health >/dev/null && return; sleep 1; done
  echo "vector did not become healthy"
}
check() { tools python /scripts/agent_check.py "$@" /var/log/hsm; }
stub_total() { stub_stats | python -c "import sys,json;print(sum(json.load(sys.stdin)['events'].values()))"; }
# wait_recv <count> [timeout]: wait until the stub recorded at least <count> events
wait_recv() {
  local n=0
  for i in $(seq 1 "${2:-30}"); do
    n=$(stub_total); [ "$n" -ge "$1" ] && { echo "stub has $n events (waited ~${i}s)"; return; }; sleep 1
  done
  echo "stub has only $n events after ${2:-30}s"
}
buffer_metrics() {
  metric 'vector_buffer_size_events\{.*component_id="hsm_[a-z]*"' | sed -E 's/\{.*component_id="([^"]*)".*\} / \1 /'
  metric 'vector_component_errors_total\{.*component_id="hsm_' | sed -E 's/ [0-9]{13}$//'
  metric 'vector_component_discarded_events_total' | sed -E 's/ [0-9]{13}$//'
}
