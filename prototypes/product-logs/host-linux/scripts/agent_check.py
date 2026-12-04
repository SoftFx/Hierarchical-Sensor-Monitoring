"""What the agent would check before deleting a log file (mechanism b), plus delivery facts for the test.

Part 1, per file on disk under the given roots: size, Vector's checkpoint position for the file's
fingerprint, age of the last write, and the decision "DELETE" / "keep (reason)".
Part 2, per file ever written by write_lines.py (the ledger): does it still exist, lines written,
lines received by the stub, distinct lines received, lines never received.

Usage: python agent_check.py [--period <seconds>] [--delete] [--open-check] <root>...
--open-check keeps files some process holds open (scan of /proc/*/fd).
--delete actually removes the files the rule allows (this is the agent's action).
"""
import glob
import json
import os
import sys
import time

sys.path.insert(0, os.path.dirname(__file__))
from fingerprint import crc64, first_lines  # noqa: E402

DATA_DIR = "/var/lib/vector"
RECORD = "/stubdata/received.ndjson"
LEDGER = "/stubdata/ledger"


def load_checkpoints():
    cps = {}
    for path in glob.glob(os.path.join(DATA_DIR, "*", "checkpoints.json")):
        source = os.path.basename(os.path.dirname(path))
        try:
            with open(path) as f:
                doc = json.load(f)
        except (OSError, ValueError) as e:
            print(f"  ! cannot read {path}: {e}")
            continue
        for cp in doc.get("checkpoints", []):
            fp = cp.get("fingerprint", {}).get("first_lines_checksum")
            if fp is not None:
                cps.setdefault(fp, []).append((source, cp["position"]))
    return cps


def load_record():
    got = {}
    if os.path.exists(RECORD):
        with open(RECORD, encoding="utf-8") as f:
            for line in f:
                ev = json.loads(line)
                got.setdefault(ev.get("file"), []).append(ev.get("message"))
    return got


def open_files():
    """Paths some process holds open (needs the agent to see the writers' /proc, i.e. root on the host)."""
    found = set()
    for fd_dir in glob.glob("/proc/[0-9]*/fd"):
        try:
            for fd in os.listdir(fd_dir):
                try:
                    found.add(os.readlink(os.path.join(fd_dir, fd)))
                except OSError:
                    pass
        except OSError:
            pass
    return found


def decide(path, cps, period, now, opened=frozenset(), shared=frozenset()):
    size = os.path.getsize(path)
    age = now - os.path.getmtime(path)
    head = first_lines(path)
    fp = crc64(head) if head is not None else None
    positions = cps.get(fp, [])
    pos = max((p for _, p in positions), default=None)
    if pos is None:
        return size, None, age, "keep (no checkpoint)"
    if len(positions) > 1:
        return size, pos, age, f"keep (fingerprint in several sources {positions})"
    if pos < size:
        return size, pos, age, f"keep (checkpoint {pos} < size {size})"
    if pos > size:
        return size, pos, age, f"keep (checkpoint {pos} > size {size}: another file has this fingerprint)"
    if fp in shared:
        return size, pos, age, "keep (another file on disk has the same fingerprint)"
    if age < period:
        return size, pos, age, "keep (younger than period)"
    if path in opened:
        return size, pos, age, "keep (open by a process)"
    return size, pos, age, "DELETE"


def main():
    args = sys.argv[1:]
    period = float(args[args.index("--period") + 1]) if "--period" in args else 0
    do_delete = "--delete" in args
    opened = open_files() if "--open-check" in args else frozenset()
    roots = [a for i, a in enumerate(args) if not a.startswith("--") and (i == 0 or args[i - 1] != "--period")]
    cps = load_checkpoints()
    now = time.time()
    print(f"-- agent rule (period {period:.0f}s){' [deleting]' if do_delete else ''}")
    print(f"{'file':42} {'size':>7} {'ckpt':>7} {'age_s':>6}  decision")
    files = [p for r in roots for p in sorted(glob.glob(os.path.join(r, "**", "*"), recursive=True)) if os.path.isfile(p)]
    seen, shared = set(), set()
    for p in files:
        head = first_lines(p)
        fp = crc64(head) if head is not None else None
        (shared if fp in seen else seen).add(fp)
    for path in files:
        size, pos, age, decision = decide(path, cps, period, now, opened, shared)
        print(f"{path:42} {size:7} {str(pos):>7} {age:6.0f}  {decision}")
        if do_delete and decision == "DELETE":
            os.remove(path)
            print(f"{'':42} deleted")
    got = load_record()
    print("-- delivery (ledger vs stub record)")
    print(f"{'file':42} {'exists':>6} {'written':>7} {'recv':>5} {'uniq':>5} {'missing':>7}")
    for led in sorted(glob.glob(os.path.join(LEDGER, "*"))):
        path = "/" + os.path.basename(led).replace("__", "/")
        with open(led, encoding="utf-8") as f:
            written = [l.rstrip("\n") for l in f]
        recv = got.get(path, [])
        missing = len(set(written) - set(recv))
        print(f"{path:42} {str(os.path.exists(path)):>6} {len(written):7} {len(recv):5} {len(set(recv)):5} {missing:7}")


if __name__ == "__main__":
    main()
