"""Q2: what the insert path answers, request by request, and how many rows it kept.

Each probe posts to /insert/jsonline (directly to the store, or through the proxy) with its own tenant
(AccountID = 1000 + probe number) so the rows it kept can be counted afterwards.
Usage: python probe_insert.py
"""
import gzip
import json
import time
import urllib.error
import urllib.parse
import urllib.request

VL = "http://vl:9428"
PROXY = "http://caddy"
AUTH_A = "Basic " + __import__("base64").b64encode(b"host-a:test-pw-host-a").decode()

from compression import zstd  # Python 3.14+ standard library


def now_iso(delta_s=0):
    return time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(time.time() + delta_s))


def line(i, **extra):
    d = {"timestamp": now_iso(), "message": f"probe line {i}", "product": "alpha", "application": "probe", "log": "main", "host": "h"}
    d.update(extra)
    return json.dumps(d)


QS = "_stream_fields=product,application,log,host&_msg_field=message&_time_field=timestamp"


def post(base, body, qs=QS, headers=None, method="POST", account=None):
    h = {"Content-Type": "application/x-ndjson"}
    if account is not None:
        h["AccountID"] = str(account)
    h.update(headers or {})
    h = {k: v for k, v in h.items() if v is not None}
    url = f"{base}/insert/jsonline" + (f"?{qs}" if qs else "")
    req = urllib.request.Request(url, data=body if method == "POST" else None, headers=h, method=method)
    try:
        with urllib.request.urlopen(req, timeout=30) as r:
            return r.status, r.read().decode(errors="replace")[:160]
    except urllib.error.HTTPError as e:
        return e.code, e.read().decode(errors="replace")[:160].replace("\n", " ")


def count(account):
    data = urllib.parse.urlencode({"query": "* | count() n", "start": "0", "end": "2100-01-01T00:00:00Z"}).encode()
    req = urllib.request.Request(VL + "/select/logsql/query", data=data, headers={"AccountID": str(account)})
    with urllib.request.urlopen(req, timeout=30) as r:
        out = r.read().decode().strip()
    return json.loads(out)["n"] if out else "0"


def metrics():
    txt = urllib.request.urlopen(VL + "/metrics").read().decode()
    keep = {}
    for l in txt.splitlines():
        if l.startswith(("vl_rows_dropped_total", "vl_too_long_lines_skipped_total", "vl_http_errors_total{path=\"/insert/jsonline\"}")):
            k, v = l.rsplit(" ", 1)
            keep[k] = float(v)
    return keep


def nd(*lines):
    return ("\n".join(lines) + "\n").encode()


big = "x" * (300 * 1024)
many_fields = {f"f{i}": "v" for i in range(1100)}
nested_many = {"obj": {f"k{i}": i for i in range(1100)}}
longname = {"n" * 200: "v"}

PROBES = [
    # (name, kwargs for post, expected-rows hint)
    ("valid, 3 lines", dict(body=nd(line(1), line(2), line(3))), 3),
    ("1 invalid JSON line among 2 valid", dict(body=nd(line(1), "{not json", line(3))), 2),
    ("only line is invalid JSON", dict(body=nd("{not json")), 0),
    ("all 3 lines invalid JSON", dict(body=nd("{bad", "{bad", "{bad")), 0),
    ("top-level array line alone", dict(body=nd("[1,2,3]")), 0),
    ("top-level string line alone", dict(body=nd('"just a string"')), 0),
    ("empty body", dict(body=b""), 0),
    ("body of newlines only", dict(body=b"\n\n\n"), 0),
    ("line over 256 KiB alone", dict(body=nd(line(1, message=big))), 0),
    ("line over 256 KiB among 2 valid", dict(body=nd(line(1), line(2, message=big), line(3))), 2),
    ("unparseable time field, line alone", dict(body=nd(line(1, timestamp="yesterday"))), 0),
    ("unparseable time field among 2 valid", dict(body=nd(line(1), line(2, timestamp="yesterday"), line(3))), 2),
    ("time 'YYYY-MM-DD HH:MM:SS.ffff' (space, no zone)", dict(body=nd(line(1, timestamp=time.strftime("%Y-%m-%d %H:%M:%S.1234", time.gmtime())))), 1),
    ("time 'YYYY-MM-DDTHH:MM:SS' (no zone)", dict(body=nd(line(1, timestamp=time.strftime("%Y-%m-%dT%H:%M:%S", time.gmtime())))), 1),
    ("time RFC3339 with +03:00 offset", dict(body=nd(line(1, timestamp=time.strftime("%Y-%m-%dT%H:%M:%S+03:00", time.gmtime(time.time() + 3 * 3600))))), 1),
    ("time unix seconds (number)", dict(body=nd(line(1, timestamp=int(time.time())))), 1),
    ("time unix milliseconds (string)", dict(body=nd(line(1, timestamp=str(int(time.time() * 1000))))), 1),
    ("time 40 days old (retention 30d)", dict(body=nd(line(1, timestamp=now_iso(-40 * 86400)))), 0),
    ("time 3 days ahead (futureRetention 2d)", dict(body=nd(line(1, timestamp=now_iso(3 * 86400)))), 0),
    ("1100 top-level fields", dict(body=nd(line(1, **many_fields))), 0),
    ("1100 fields in a nested object", dict(body=nd(line(1, **nested_many))), 0),
    ("field name of 200 bytes", dict(body=nd(line(1, **longname))), 0),
    ("value with invalid UTF-8 bytes", dict(body=b'{"message":"bad \xff\xfe bytes","timestamp":"' + now_iso().encode() + b'"}\n'), 1),
    ("_stream_fields with '=' in a name", dict(body=nd(line(1)), qs="_stream_fields=a=b&_msg_field=message&_time_field=timestamp"), 0),
    ("_stream_fields naming a missing field", dict(body=nd(line(1)), qs="_stream_fields=nosuchfield&_msg_field=message&_time_field=timestamp"), 1),
    ("_msg_field missing from the line", dict(body=nd(json.dumps({"timestamp": now_iso(), "other": "x"}))), 1),
    ("extra_fields without '='", dict(body=nd(line(1)), qs=QS + "&extra_fields=oops"), 0),
    ("debug=1", dict(body=nd(line(1)), qs=QS + "&debug=1"), 0),
    ("debug=maybe", dict(body=nd(line(1)), qs=QS + "&debug=maybe"), 0),
    ("Content-Type application/x-www-form-urlencoded", dict(body=nd(line(1), line(2)), headers={"Content-Type": "application/x-www-form-urlencoded"}), 0),
    ("Content-Type multipart/form-data (no boundary)", dict(body=nd(line(1), line(2)), headers={"Content-Type": "multipart/form-data"}), 0),
    ("Content-Type text/plain", dict(body=nd(line(1), line(2)), headers={"Content-Type": "text/plain"}), 2),
    ("Content-Type application/json", dict(body=nd(line(1), line(2)), headers={"Content-Type": "application/json"}), 2),
    ("no Content-Type", dict(body=nd(line(1), line(2)), headers={"Content-Type": None}), 2),
    ("Content-Encoding gzip, valid", dict(body=gzip.compress(nd(line(1), line(2))), headers={"Content-Encoding": "gzip"}), 2),
    ("Content-Encoding gzip, body not gzip", dict(body=nd(line(1), line(2)), headers={"Content-Encoding": "gzip"}), 0),
    ("Content-Encoding gzip, cut after 2 of 3 lines", dict(body=gzip.compress(nd(line(1), line(2), line(3) + " " * 5000))[:-2000], headers={"Content-Encoding": "gzip"}), 2),
    ("Content-Encoding br (unsupported)", dict(body=nd(line(1)), headers={"Content-Encoding": "br"}), 0),
    ("AccountID 'abc'", dict(body=nd(line(1)), headers={"AccountID": "abc"}), 0),
    ("AccountID 4294967296 (over uint32)", dict(body=nd(line(1)), headers={"AccountID": "4294967296"}), 0),
    ("GET instead of POST", dict(body=b"", method="GET"), 0),
    ("64 MiB request of valid 1 KB lines", dict(body=nd(*[line(i, pad="p" * 900) for i in range(62000)])), 62000),
]
PROBES += [
    ("Content-Encoding zstd, valid", dict(body=zstd.compress(nd(line(1), line(2))), headers={"Content-Encoding": "zstd"}), 2),
    ("Content-Encoding zstd, body not zstd", dict(body=nd(line(1), line(2)), headers={"Content-Encoding": "zstd"}), 0),
]


def main():
    m0 = metrics()
    print(f"{'#':>3} {'probe':52} {'status':>6}  answer")
    for i, (name, kw, _hint) in enumerate(PROBES):
        acc = 1000 + i
        headers = dict(kw.get("headers") or {})
        if "AccountID" not in headers:
            headers["AccountID"] = str(acc)
        kw = dict(kw, headers=headers)
        status, body = post(VL, **kw)
        time.sleep(0.05)
        print(f"{i:3} {name:52} {status:6}  {body.strip()[:110]}", flush=True)
    time.sleep(3)
    print("\n-- rows kept per probe (tenant 1000+#)")
    for i, (name, _kw, hint) in enumerate(PROBES):
        print(f"{i:3} {name:52} sent-valid {hint:6} kept {count(1000 + i)}")
    m1 = metrics()
    print("\n-- store drop counters, delta over the probes")
    for k in sorted(m1):
        print(f"   {k} +{m1[k] - m0.get(k, 0):.0f}")

    print("\n-- through the proxy")
    for name, base, kw in [
        ("no credentials", PROXY, dict(body=nd(line(1)))),
        ("wrong password", PROXY, dict(body=nd(line(1)), headers={"Authorization": "Basic " + __import__("base64").b64encode(b"host-a:nope").decode()})),
        ("good login, path /insert/elasticsearch/_bulk", None, None),
        ("good login, 3 lines", PROXY, dict(body=nd(line(1), line(2), line(3)), headers={"Authorization": AUTH_A})),
    ]:
        if base is None:
            req = urllib.request.Request(PROXY + "/insert/elasticsearch/_bulk", data=b"{}\n", headers={"Authorization": AUTH_A}, method="POST")
            try:
                with urllib.request.urlopen(req, timeout=10) as r:
                    st = r.status
            except urllib.error.HTTPError as e:
                st = e.code
            print(f"    {name:52} {st}")
            continue
        st, b = post(base, **kw)
        print(f"    {name:52} {st}  {b.strip()[:80]}")


if __name__ == "__main__":
    main()
