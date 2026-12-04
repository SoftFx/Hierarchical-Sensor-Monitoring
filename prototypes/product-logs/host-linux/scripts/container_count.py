"""Count container lines the stub received, per container name: total, distinct, duplicates, gaps.

Usage: python container_count.py <name prefix> [--sample]
Lines printed by the test containers look like "<name> line <i>".
"""
import collections
import json
import sys

prefix = sys.argv[1] if len(sys.argv) > 1 else ""
per = collections.defaultdict(list)
with open("/stubdata/received.ndjson", encoding="utf-8") as f:
    for line in f:
        ev = json.loads(line)
        if ev.get("_path") == "/containers" and ev.get("container_name", "").startswith(prefix):
            per[ev["container_name"]].append(ev)
for name in sorted(per):
    evs = per[name]
    counts = collections.Counter(e.get("message") for e in evs)
    nums = sorted(int(m.rsplit(" ", 1)[-1]) for m in counts if m and m.rsplit(" ", 1)[-1].isdigit())
    dups = [(m, k) for m, k in counts.items() if k > 1]
    gaps = [(a + 1, b - 1) for a, b in zip(nums, nums[1:]) if b != a + 1]
    print(f"{name:28} received {len(evs):7}  distinct {len(counts):7}  first {nums[0] if nums else '-'}"
          f"  last {nums[-1] if nums else '-'}  missing ranges {gaps[:5]}  duplicated {dups[:3]}")
    for m, _ in dups[:1]:
        for e in evs:
            if e.get("message") == m:
                print(f"{'':28}   dup copy: timestamp {e.get('timestamp')} stream {e.get('stream')}")
if "--sample" in sys.argv and per:
    print(json.dumps(next(iter(per.values()))[0], indent=1))
