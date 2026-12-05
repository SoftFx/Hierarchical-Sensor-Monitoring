"""Q4: tenant and forced fields through the proxy. Each probe posts one line with a unique text and
reports where (tenant, host field, stream) the store put it.

Usage: python probe_tenant.py <label prefix>
"""
import base64
import json
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

PROXY = "http://caddy/insert/jsonline"
QS = "_stream_fields=product,application,log,host&_msg_field=message&_time_field=timestamp"
prefix = sys.argv[1]


def auth(user, pw):
    return "Basic " + base64.b64encode(f"{user}:{pw}".encode()).decode()


def send(label, headers, extra_qs="", host_field="host-a"):
    body = json.dumps({"message": f"{prefix}-{label}", "product": "alpha", "application": "q4t", "log": "main",
                       "host": host_field}).encode() + b"\n"
    # Content-Type must be set: urllib's default (form) makes the store read the body as a form and keep nothing.
    req = urllib.request.Request(PROXY + "?" + QS + extra_qs, data=body, method="POST",
                                 headers={"Content-Type": "application/x-ndjson"})
    for k, v in headers:
        req.add_header(k, v)
    # urllib keeps one value per header name; a repeated header goes through http.client below.
    try:
        with urllib.request.urlopen(req, timeout=10) as r:
            return r.status
    except urllib.error.HTTPError as e:
        return e.code


def send_dup_headers(label):
    import http.client
    c = http.client.HTTPConnection("caddy", 80, timeout=10)
    body = json.dumps({"message": f"{prefix}-{label}", "product": "alpha", "application": "q4t", "log": "main", "host": "host-a"}).encode() + b"\n"
    c.putrequest("POST", "/insert/jsonline?" + QS)
    c.putheader("Authorization", auth("host-a", "test-pw-host-a"))
    c.putheader("AccountID", "99")
    c.putheader("AccountID", "98")
    c.putheader("ProjectID", "7")
    c.putheader("Content-Length", str(len(body)))
    c.endheaders(body)
    return c.getresponse().status


def where(label):
    out = []
    for acc in ("0", "11", "12", "98", "99"):
        for proj in ("0", "7"):
            data = urllib.parse.urlencode({"query": f'"{prefix}-{label}" | fields host, _stream', "start": "0", "end": "2100-01-01T00:00:00Z"}).encode()
            req = urllib.request.Request("http://vl:9428/select/logsql/query", data=data, headers={"AccountID": acc, "ProjectID": proj})
            with urllib.request.urlopen(req, timeout=10) as r:
                for l in r.read().decode().splitlines():
                    if l.strip():
                        d = json.loads(l)
                        out.append(f"{acc}:{proj} host={d.get('host')} {d.get('_stream')}")
    return out


A = auth("host-a", "test-pw-host-a")
B = auth("host-b", "test-pw-host-b")
probes = [
    ("a-plain", lambda: send("a-plain", [("Authorization", A)])),
    ("a-tenant-headers-99-7", lambda: send("a-tenant-headers-99-7", [("Authorization", A), ("AccountID", "99"), ("ProjectID", "7")])),
    ("a-tenant-query-args", lambda: send("a-tenant-query-args", [("Authorization", A)], "&AccountID=99&ProjectID=7")),
    ("a-tenant-header-twice", lambda: send_dup_headers("a-tenant-header-twice")),
    ("b-plain", lambda: send("b-plain", [("Authorization", B)], host_field="host-b")),
    ("a-claims-host-b", lambda: send("a-claims-host-b", [("Authorization", A)], host_field="host-b")),
    ("a-extra-fields-query-host-b", lambda: send("a-extra-fields-query-host-b", [("Authorization", A)], "&extra_fields=host=host-b")),
    ("a-extra-fields-header-host-b", lambda: send("a-extra-fields-header-host-b", [("Authorization", A), ("VL-Extra-Fields", "host=host-b")])),
]
for label, fn in probes:
    st = fn()
    print(f"{label:32} status {st}")
time.sleep(3)
print("-- where each line was stored (tenant, host field, stream)")
for label, _ in probes:
    print(f"{label:32} {where(label)}")
