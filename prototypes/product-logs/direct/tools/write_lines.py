"""Append numbered lines to a log file, as an application would, and the same lines to a ledger.

Usage: python write_lines.py <path> <count> [prefix] [--start N] [--pad BYTES] [--rand]
The ledger (/ledger/<path with / replaced by __>) is what check.py compares the store with.
--pad makes every line at least BYTES long (filler after the sequence number).
"""
import os
import sys

args = sys.argv[1:]
start = int(args[args.index("--start") + 1]) if "--start" in args else None
pad = int(args[args.index("--pad") + 1]) if "--pad" in args else 0
rand = "--rand" in args  # random hex filler (does not compress)
pos = [a for i, a in enumerate(args) if not a.startswith("--") and (i == 0 or args[i - 1] not in ("--start", "--pad"))]
path, count = pos[0], int(pos[1])
prefix = pos[2] if len(pos) > 2 else "x"
os.makedirs(os.path.dirname(path), exist_ok=True)
os.makedirs("/ledger", exist_ok=True)
ledger = "/ledger/" + path.strip("/").replace("/", "__")
if start is None:
    start = sum(1 for _ in open(ledger)) if os.path.exists(ledger) else 0
with open(path, "a") as f, open(ledger, "a") as g:
    for i in range(start, start + count):
        line = f"{prefix} line {i}"
        if pad and len(line) < pad:
            filler = os.urandom(pad).hex()[: pad - len(line) - 1] if rand else "p" * (pad - len(line) - 1)
            line += " " + filler
        f.write(line + "\n")
        g.write(line + "\n")
