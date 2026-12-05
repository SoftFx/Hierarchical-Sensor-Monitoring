"""Delivery check for the direct prototype: Vector's checkpoint vs file size, and ledger vs store.

Usage: python check.py <tenant account id> <file>...
Part 1 per file: size on disk, Vector's checkpoint position for the file's fingerprint (all sources).
Part 2 per file: lines written (ledger), rows in the store for that file, distinct, missing, duplicated.
The store is queried directly (administrator view, not through the proxy).
"""
import glob
import json
import os
import sys
import urllib.parse
import urllib.request

sys.path.insert(0, os.path.dirname(__file__))
from fingerprint import crc64, first_lines  # noqa: E402

VL = os.environ.get("VL", "http://vl:9428")


def checkpoints():
    cps = {}
    for path in glob.glob("/var/lib/vector/*/checkpoints.json"):
        try:
            doc = json.load(open(path))
        except (OSError, ValueError):
            continue
        for cp in doc.get("checkpoints", []):
            fp = cp.get("fingerprint", {}).get("first_lines_checksum")
            if fp is not None:
                cps.setdefault(fp, []).append(cp["position"])
    return cps


def store_rows(account, path):
    q = f'file:="{path}" | fields _msg'
    data = urllib.parse.urlencode({"query": q, "limit": "10000000"}).encode()
    req = urllib.request.Request(VL + "/select/logsql/query", data=data, headers={"AccountID": str(account)})
    out = []
    with urllib.request.urlopen(req, timeout=float(os.environ.get("CHECK_TIMEOUT", "5"))) as r:
        for line in r:
            line = line.strip()
            if line:
                out.append(json.loads(line).get("_msg"))
    return out


def main():
    account = sys.argv[1]
    files = sys.argv[2:]
    cps = checkpoints()
    print(f"{'file':44} {'size':>7} {'ckpt':>7} {'written':>7} {'stored':>6} {'uniq':>5} {'missing':>7} {'dups':>5}")
    for p in files:
        size = os.path.getsize(p) if os.path.exists(p) else None
        head = first_lines(p) if os.path.exists(p) else None
        pos = cps.get(crc64(head)) if head is not None else None
        ledger = "/ledger/" + p.strip("/").replace("/", "__")
        written = [l.rstrip("\n") for l in open(ledger)] if os.path.exists(ledger) else []
        try:
            got = store_rows(account, p)
        except OSError:
            print(f"{p:44} {str(size):>7} {str(pos):>7} {len(written):7}  (store not reachable for the check)")
            continue
        missing = len(set(written) - set(got))
        dups = len(got) - len(set(got))
        print(f"{p:44} {str(size):>7} {str(pos):>7} {len(written):7} {len(got):6} {len(set(got)):5} {missing:7} {dups:5}")


if __name__ == "__main__":
    main()
