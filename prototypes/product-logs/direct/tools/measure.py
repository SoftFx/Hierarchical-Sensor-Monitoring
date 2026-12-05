"""Run a command N times and report wall time, CPU (user+sys) and peak RSS of the child (getrusage).

Usage: python measure.py <runs> <command...>
"""
import resource
import subprocess
import sys
import time

runs = int(sys.argv[1])
cmd = sys.argv[2:]
res = []
for i in range(runs):
    t0 = time.monotonic()
    p = subprocess.run(cmd, capture_output=True, text=True)
    wall = time.monotonic() - t0
    # RUSAGE_CHILDREN accumulates; take this child's share from the delta, and its own peak RSS
    # via wait4 is not available after run(), so run each measurement in a fresh python process.
    res.append((wall, p.returncode, p.stdout, p.stderr))
ru = resource.getrusage(resource.RUSAGE_CHILDREN)
walls = sorted(r[0] for r in res)
print(f"runs {runs}  exit codes {sorted(set(r[1] for r in res))}  wall s: min {walls[0]:.3f} median {walls[len(walls) // 2]:.3f} max {walls[-1]:.3f}"
      f"  cpu s per run (user+sys) {(ru.ru_utime + ru.ru_stime) / runs:.3f}  peak RSS of the largest run {ru.ru_maxrss / 1024:.1f} MiB")
last = res[-1]
tail = (last[2] + last[3]).strip().splitlines()
print("  last output: " + " | ".join(l.strip() for l in tail[-6:])[:900])
