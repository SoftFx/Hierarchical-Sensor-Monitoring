# Shared helpers for the direct prototype scripts. Source from a script in scripts/.
set -u
HERE="$(cd "$(dirname "$0")/.." && pwd)"
export MSYS_NO_PATHCONV=1
P=pl-direct
dc() { (cd "$HERE" && docker compose -p $P "$@"); }
T() { docker exec -i $P-tools-1 "$@"; }
say() { printf '\n=== %s\n' "$*"; }
now() { date -u +%Y-%m-%dT%H:%M:%SZ; }
# cfg FILE... : replace the host's config dir with these files (paths under vector/); Vector reloads.
cfg() { T sh -c 'rm -f /etc/vector/conf.d/*'; for f in "$@"; do T cp "/work/vector/$f" /etc/vector/conf.d/; done; }
# put FILE : add or replace one file in the host's config dir (paths under vector/)
put() { T cp "/work/vector/$1" /etc/vector/conf.d/; }
check() { T python /work/tools/check.py "$@"; }
write() { T python /work/tools/write_lines.py "$@"; }
# Vector's own log lines since a time, without the noisy ones.
vlog() { docker logs --since "$1" $P-vector-1 2>&1 | grep -vE 'Found new file|Resuming to watch|Loaded checkpoint|Checkpointing|Stopped watching' | cut -c1-400; }
# Store metrics (direct, administrator view).
vlm() { T python -c "import urllib.request,sys;print(urllib.request.urlopen('http://vl:9428/metrics').read().decode())" | grep -E "$1"; }
# Vector metrics of the host.
vem() { T python -c "import urllib.request;print(urllib.request.urlopen('http://vector:9598/metrics').read().decode())" | grep -E "$1"; }
# LogsQL query, administrator view: vq ACCOUNT QUERY
vq() { T python /work/tools/vq.py "$@"; }
reset_all() {
  dc down -v --remove-orphans >/dev/null 2>&1
  dc up -d vl caddy tools >/dev/null 2>&1
  T sh -c 'rm -f /etc/vector/conf.d/*'
  for f in "$@"; do T cp "/work/vector/$f" /etc/vector/conf.d/; done
  dc up -d vector >/dev/null 2>&1
  sleep 3
}
