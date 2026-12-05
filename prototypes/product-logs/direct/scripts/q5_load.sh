#!/usr/bin/env bash
# Q5: host cost of the rules. Vector reads two files (NLog+FIX, JSON) of ~1 KB lines written at a
# fixed rate for 120 s and posts to the local store through the proxy.
# Variants: base (fields only), rules (mask + parse), guard (rules + the guard).
# Usage: q5_load.sh [secs] [variant:rate ...]
. "$(dirname "$0")/lib.sh"
SECS=${1:-120}; shift || true
RUNS="${*:-base:1000 rules:1000 guard:1000 base:5000 rules:5000 guard:5000 base:20000 rules:20000 guard:20000}"
OUT="$HERE/results"
SUM="$OUT/q5_summary${Q5_TAG:-}.txt"
# cpu_avg: exact (cgroup CPU time over the load window); cpu_p95/max, mem_*: docker stats samples;
# rss_peak: VmHWM of the Vector process; all CPU in % of one core.
[ -f "$SUM" ] || printf '%-6s %6s %9s %8s %8s %8s %9s %9s %8s %10s %10s %8s %s\n' variant rate written cpu_avg cpu_p95 cpu_max mem_avg mem_max rss_peak delivered lag_bytes vl_cpu masked_ok > "$SUM"

# Exact CPU time of the Vector container (cgroup v1 on this Docker host: cpuacct.usage, nanoseconds).
cg_cpu() { docker exec $P-vector-1 cat /sys/fs/cgroup/cpuacct/cpuacct.usage; }

for run in $RUNS; do
  v=${run%%:*}; rate=${run##*:}
  F="$OUT/q5_load_${v}_${rate}${Q5_TAG:-}.txt"
  say "variant $v rate $rate/s for ${SECS}s" | tee "$F"
  case $v in
    base) reset_all base/00-global.yaml sinks/90-sink-store.yaml load/base/20-src-fix.yaml load/base/21-src-json.yaml ;;
    rules) reset_all base/00-global.yaml sinks/90-sink-store.yaml load/rules/20-src-fix.yaml load/rules/21-src-json.yaml ;;
    guard) reset_all base/00-global.yaml sinks/90-sink-store.yaml guard/80-guard.yaml load/guard/20-src-fix.yaml load/guard/21-src-json.yaml ;;
  esac
  docker exec $P-vector-1 sh -c 'ls /etc/vector/conf.d' | tr '\n' ' ' >> "$F"; echo >> "$F"
  rm -f "$OUT/.stop"
  ( while [ ! -f "$OUT/.stop" ]; do
      docker stats --no-stream --format '{{.Name}} {{.CPUPerc}} {{.MemUsage}}' $P-vector-1 $P-vl-1 $P-tools-1 | sed "s/^/$(date +%s) /"
    done > "$OUT/.samples" ) &
  SP=$!
  c0=$(cg_cpu); t0=$(date +%s.%N)
  T python /work/tools/loadgen.py $rate $SECS /var/log/app/load | tee -a "$F"
  c1=$(cg_cpu); t1=$(date +%s.%N)
  hwm=$(docker exec $P-vector-1 grep -E 'VmHWM' /proc/1/status | awk '{printf "%.0f", $2/1024}')
  echo "-- Vector process: peak RSS (VmHWM) ${hwm} MiB; $(docker exec $P-vector-1 grep VmRSS /proc/1/status | tr -s ' \t' ' ')" >> "$F"
  touch "$OUT/.stop"; wait $SP
  sleep 10
  written=$(grep -oE 'wrote [0-9]+' "$F" | awk '{print $2}')
  echo "-- raw docker stats samples (epoch name cpu mem)" >> "$F"
  cat "$OUT/.samples" >> "$F"
  stats=$(grep -- "-vector-1" "$OUT/.samples" | awk '{c=$3; sub(/%/,"",c); m=$4; u=m; gsub(/[0-9.]/,"",u); gsub(/[A-Za-z]/,"",m); if(u=="GiB")m*=1024; if(u=="KiB")m/=1024; print c, m}' | sort -n | awk '{c[NR]=$1; s+=$1; ms+=$2; if($2>mx)mx=$2; if($1>cm)cm=$1} END {k=int(NR*0.95); if(k<1)k=1; printf "%.1f %.1f %.1f %.0f %.0f", s/NR, c[k], cm, ms/NR, mx}')
  set -- $stats
  cpu_cg=$(awk -v a=$c0 -v b=$c1 -v t0=$t0 -v t1=$t1 'BEGIN{printf "%.1f", (b-a)/1e9/(t1-t0)*100}')
  # The store image has no shell tools: its CPU is the mean of the docker stats samples.
  vl_cg=$(grep -- "-vl-1" "$OUT/.samples" | awk '{c=$3; sub(/%/,"",c); s+=c} END {printf "%.1f", s/NR}')
  echo "-- delivery after 10 s: checkpoint vs size" | tee -a "$F"
  T python - >> "$F" <<'PY'
import glob, json, os, sys
sys.path.insert(0, "/work/tools")
from fingerprint import crc64, first_lines
cps = {}
for p in glob.glob("/var/lib/vector/*/checkpoints.json"):
    for cp in json.load(open(p)).get("checkpoints", []):
        cps[cp["fingerprint"].get("first_lines_checksum")] = cp["position"]
for f in sorted(glob.glob("/var/log/app/load/*/*.log")):
    print(f, os.path.getsize(f), cps.get(crc64(first_lines(f))))
PY
  lag=$(tail -2 "$F" | awk '{l+=$2-$3} END {print l}')
  n=$(vq 11 '* | count() n' | grep -oE '"n":"[0-9]+"' | grep -oE '[0-9]+')
  leaks=$(vq 11 '_msg:~"test-pass-|test-newpass-|553=user|\\|1=ACC|test-key-|test-sig-|test-pw-|test-token-" OR request.apiKey:~"test" OR request.signature:~"test" OR request.body.password:~"test" OR response.token:~"test" | count() n' | grep -oE '"n":"[0-9]+"' | grep -oE '[0-9]+')
  [ $v = base ] && mk="n/a(leaks=$leaks)" || mk=$([ "${leaks:-1}" = 0 ] && echo yes || echo "NO($leaks)")
  echo "-- summary: docker stats cpu avg/p95/max $1/$2/$3 %, mem avg/max $4/$5 MiB; cgroup cpu avg $cpu_cg %; store cpu $vl_cg %; rows in store $n of $written; lag bytes $lag; unmasked rows $leaks" | tee -a "$F"
  echo "-- one stored row" >> "$F"; vq 11 '* | limit 2' >> "$F"
  printf '%-6s %6s %9s %8s %8s %8s %9s %9s %8s %10s %10s %8s %s\n' $v $rate $written "$cpu_cg" $2 $3 $4 $5 "$hwm" "$n" "$lag" "$vl_cg" "$mk" >> "$SUM"
done
rm -f "$OUT/.stop" "$OUT/.samples"
cat "$SUM"
