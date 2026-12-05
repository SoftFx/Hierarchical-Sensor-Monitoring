"""Q3: write labelled special lines, then report what the store kept for each label.

write <part> : append the part's lines to its files (labels L<part>-<n>-<kind>)
check <part> : per label: stored rows, stored message length, markers set by the guard, stored time
"""
import json
import os
import sys
import time
import urllib.parse
import urllib.request

VL = "http://vl:9428"


def nlog_time(delta_s=0):
    t = time.time() + delta_s
    return time.strftime("%Y-%m-%d %H:%M:%S", time.gmtime(t)) + f".{int((t % 1) * 10000):04d}"


def specs(part):
    if part == "a":
        return [("q3a", "small", lambda lab: f"{lab} ok"),
                ("q3a", "90k", lambda lab: f"{lab} " + "a" * 90_000),
                ("q3a", "150k", lambda lab: f"{lab} " + "b" * 150_000),
                ("q3a", "small2", lambda lab: f"{lab} ok after the long one")]
    n = lambda lab, body, d=0: f"{nlog_time(d)}|1|INFO|q3|{lab} {body}"
    out = [
        ("nlog", "small", lambda lab: n(lab, "ok")),
        ("nlog", "200k", lambda lab: n(lab, "c" * 200_000)),
        ("nlog", "300k", lambda lab: n(lab, "d" * 300_000)),
        ("nlog", "ctrl60k", lambda lab: n(lab, "\x01" * 60_000)),     # 60 KB raw, 360 KB once JSON-escaped
        ("nlog", "1M", lambda lab: n(lab, "e" * 1_000_000)),
        ("nlog", "5M", lambda lab: n(lab, "f" * 5_000_000)),          # over max_line_bytes (4 MiB)
        ("nlog", "old40d", lambda lab: n(lab, "forty days old", -40 * 86400)),
        ("nlog", "future3d", lambda lab: n(lab, "three days ahead", 3 * 86400)),
        ("nlog", "small2", lambda lab: n(lab, "ok at the end")),
        ("json", "small", lambda lab: json.dumps({"msg": f"{lab} ok", "k": 1})),
        ("json", "1100fields", lambda lab: json.dumps({"msg": f"{lab} many", "obj": {f"k{i}": i for i in range(1100)}})),
        ("json", "big300k", lambda lab: json.dumps({"msg": f"{lab} big", "a": "g" * 150_000, "b": "h" * 150_000})),
        ("json", "small2", lambda lab: json.dumps({"msg": f"{lab} ok at the end", "k": 2})),
    ]
    return out


def path(part, kind):
    return "/var/log/app/q3a/main/app.log" if part == "a" else f"/var/log/app/q3/{kind}/app-{part}.log"


def write(part):
    for i, (kind, name, make) in enumerate(specs(part)):
        lab = f"L{part}-{i:02d}-{name}"
        p = path(part, kind)
        os.makedirs(os.path.dirname(p), exist_ok=True)
        with open(p, "a") as f:
            f.write(make(lab) + "\n")
        time.sleep(0.2)


def q(account, query):
    data = urllib.parse.urlencode({"query": query, "start": "0", "end": "2100-01-01T00:00:00Z"}).encode()
    req = urllib.request.Request(VL + "/select/logsql/query", data=data, headers={"AccountID": account})
    with urllib.request.urlopen(req, timeout=60) as r:
        return [json.loads(l) for l in r.read().decode().splitlines() if l.strip()]


def check(part):
    print(f"{'label':22} {'line bytes':>10} {'rows':>4} {'msg len':>8}  markers / time")
    for i, (kind, name, make) in enumerate(specs(part)):
        lab = f"L{part}-{i:02d}-{name}"
        size = len(make(lab).encode()) + 1
        rows = q("11", f'"{lab}" | fields _time, _msg, truncated, original_bytes, time_adjusted, original_time, parse_skipped')
        if not rows:
            print(f"{lab:22} {size:10} {0:4}")
            continue
        r = rows[0]
        marks = {k: r[k] for k in ("truncated", "original_bytes", "time_adjusted", "original_time", "parse_skipped") if r.get(k)}
        print(f"{lab:22} {size:10} {len(rows):4} {len(r.get('_msg', '')):8}  {marks} _time={r.get('_time')}")


if __name__ == "__main__":
    {"write": write, "check": check}[sys.argv[1]](sys.argv[2])
