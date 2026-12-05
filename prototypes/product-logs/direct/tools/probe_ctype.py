"""Q2 follow-up: probe 33 of probe_insert.py went out as application/x-www-form-urlencoded (urllib's
default when a body has no Content-Type). Send the same body with no Content-Type header at all."""
import http.client
import json
import time
import urllib.parse
import urllib.request


def send(acc, body, ctype):
    c = http.client.HTTPConnection("vl", 9428)
    c.putrequest("POST", "/insert/jsonline?_msg_field=message&_time_field=timestamp")
    c.putheader("AccountID", str(acc))
    if ctype:
        c.putheader("Content-Type", ctype)
    c.putheader("Content-Length", str(len(body)))
    c.endheaders(body)
    return c.getresponse().status


body = (json.dumps({"message": "noct 1"}) + "\n" + json.dumps({"message": "noct 2"}) + "\n").encode()
cases = [(2001, None), (2002, "application/x-ndjson"), (2003, "application/x-www-form-urlencoded")]
for acc, ct in cases:
    print(f"Content-Type {ct!s:36} status {send(acc, body, ct)}")
time.sleep(3)
for acc, ct in cases:
    d = urllib.parse.urlencode({"query": "* | count() n"}).encode()
    r = urllib.request.urlopen(urllib.request.Request("http://vl:9428/select/logsql/query", data=d, headers={"AccountID": str(acc)}))
    print(f"Content-Type {ct!s:36} kept {r.read().decode().strip() or '0'}")
