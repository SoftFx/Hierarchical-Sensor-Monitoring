"""Append numbered lines to a log file, as an application would, and to a ledger the checks compare with.

Usage: python write_lines.py <path> <count> [prefix]
The ledger (/stubdata/ledger/<path with / replaced by __>) survives deletion of the log file, so a
check can still tell which lines of a removed file never reached the stub.
"""
import os
import sys

path, count = sys.argv[1], int(sys.argv[2])
prefix = sys.argv[3] if len(sys.argv) > 3 else "x"
os.makedirs(os.path.dirname(path), exist_ok=True)
os.makedirs("/stubdata/ledger", exist_ok=True)
ledger = "/stubdata/ledger/" + path.strip("/").replace("/", "__")
with open(path, "a") as f, open(ledger, "a") as g:
    for i in range(count):
        line = f"{prefix} line {i}\n"
        f.write(line)
        g.write(line)
