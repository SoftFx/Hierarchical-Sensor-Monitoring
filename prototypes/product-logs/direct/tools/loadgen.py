"""Write ~1 KB log lines at a fixed rate, half NLog-layout lines carrying FIX messages, half JSON lines.

Usage: python loadgen.py <lines per second> <seconds> <dir>
Writes <dir>/fix/app.log and <dir>/json/app.log in 10 ms slices. Every line carries fake credentials
(test values) that the masking rules must remove. Prints the lines actually written and the rate.
"""
import json
import os
import random
import sys
import time

rate, secs, root = int(sys.argv[1]), float(sys.argv[2]), sys.argv[3]
os.makedirs(f"{root}/fix", exist_ok=True)
os.makedirs(f"{root}/json", exist_ok=True)
rnd = random.Random(7)
words = ["order", "quote", "fill", "cancel", "replace", "session", "heartbeat", "logon", "reject", "market",
         "limit", "price", "volume", "account", "symbol", "EURUSD", "GBPUSD", "XAUUSD", "BTCUSD", "status"]
fillers = [" ".join(rnd.choice(words) for _ in range(120)) for _ in range(64)]


def fix_line(i, ts):
    body = (f"8=FIX.4.4|9=512|35=A|49=SENDER{i % 50}|56=TARGET|34={i}|52={ts.replace('-', '').replace(' ', '-')}"
            f"|98=0|108=30|553=user{i % 97}|554=test-pass-{i}|925=test-newpass-{i}|1=ACC{i % 1000}"
            f"|58={fillers[i % 64][:780]}|10={i % 256:03d}|")
    return f"{ts}|{i % 32}|INFO|Gateway.Session.Fix|OUT {body}"


def json_line(i, ts_iso):
    d = {"ts": ts_iso, "level": "Info", "logger": "Api.Requests", "msg": f"request {i} handled",
         "request": {"method": "POST", "path": f"/v1/orders/{i}", "apiKey": f"test-key-{i}", "signature": f"test-sig-{i:x}",
                     "body": {"symbol": "EURUSD", "volume": i % 100, "password": f"test-pw-{i}"}},
         "response": {"status": 200, "token": f"test-token-{i}"}, "elapsedMs": i % 500,
         "note": fillers[i % 64][:660]}
    return json.dumps(d, separators=(",", ":"))


def main():
    slice_s = 0.01
    per_slice = rate * slice_s
    t0 = time.monotonic()
    n = 0
    owed = 0.0
    with open(f"{root}/fix/app.log", "a", buffering=1 << 20) as ff, open(f"{root}/json/app.log", "a", buffering=1 << 20) as fj:
        while True:
            now = time.monotonic()
            if now - t0 >= secs:
                break
            owed = (now - t0) * rate - n
            k = int(owed)
            if k > 0:
                wall = time.time()
                ts = time.strftime("%Y-%m-%d %H:%M:%S", time.gmtime(wall)) + f".{int((wall % 1) * 10000):04d}"
                ts_iso = time.strftime("%Y-%m-%dT%H:%M:%S", time.gmtime(wall)) + f".{int((wall % 1) * 1000):03d}Z"
                fb, jb = [], []
                for j in range(k):
                    i = n + j
                    if i % 2 == 0:
                        fb.append(fix_line(i, ts))
                    else:
                        jb.append(json_line(i, ts_iso))
                if fb:
                    ff.write("\n".join(fb) + "\n")
                if jb:
                    fj.write("\n".join(jb) + "\n")
                ff.flush()
                fj.flush()
                n += k
            time.sleep(slice_s)
    el = time.monotonic() - t0
    print(f"loadgen: wrote {n} lines in {el:.1f}s = {n / el:.0f} lines/s, avg line "
          f"{(os.path.getsize(f'{root}/fix/app.log') + os.path.getsize(f'{root}/json/app.log')) / max(n, 1):.0f} bytes")


if __name__ == "__main__":
    main()
