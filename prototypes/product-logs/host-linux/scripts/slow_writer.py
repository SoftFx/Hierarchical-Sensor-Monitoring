"""A writer that keeps its log file open and is quiet for a long time between bursts.

Usage: python slow_writer.py <path> <burst lines> <quiet seconds> <bursts> <prefix>
Every line also goes to the ledger, like write_lines.py.
"""
import os
import sys
import time

path, burst, quiet, bursts, prefix = sys.argv[1], int(sys.argv[2]), float(sys.argv[3]), int(sys.argv[4]), sys.argv[5]
os.makedirs(os.path.dirname(path), exist_ok=True)
os.makedirs("/stubdata/ledger", exist_ok=True)
ledger = "/stubdata/ledger/" + path.strip("/").replace("/", "__")
with open(path, "a", buffering=1) as f, open(ledger, "a", buffering=1) as g:
    for b in range(bursts):
        for i in range(burst):
            line = f"{prefix} burst {b} line {i}\n"
            f.write(line)
            g.write(line)
        if b < bursts - 1:
            time.sleep(quiet)
print("writer done; file exists:", os.path.exists(path))
