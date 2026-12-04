"""Stub HTTP sink standing in for the HSM log intake.

POST <any path>    : body is newline-delimited JSON (one event per line).
                     Answer depends on the current mode:
                       ok    -> 200, events recorded
                       500   -> 500, nothing recorded (retriable for Vector)
                       400   -> 400, nothing recorded (not retriable for Vector)
                       hang  -> never answers until the mode changes (timeout path)
GET  /_mode?m=<m>  : set the mode
GET  /_stats       : JSON with counters per path and per (application, log, file)
GET  /_reset       : clear counters and the record file

Every accepted event is appended to /data/received.ndjson together with the
request path, so a test can check exactly which lines arrived.
"""
import json
import os
import threading
import time
from collections import Counter
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlparse

RECORD = os.environ.get("STUB_RECORD", "/data/received.ndjson")
state = {"mode": os.environ.get("STUB_MODE", "ok")}
lock = threading.Lock()
counters = {"requests": Counter(), "events": Counter(), "by_source": Counter(), "headers": {}}


def _key(ev):
    return "|".join(str(ev.get(k, "")) for k in ("application", "log", "file", "container_name"))


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt, *args):  # keep stdout quiet
        pass

    def _send(self, code, body=b"", ctype="application/json"):
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        u = urlparse(self.path)
        if u.path == "/_mode":
            state["mode"] = parse_qs(u.query).get("m", ["ok"])[0]
            return self._send(200, json.dumps({"mode": state["mode"]}).encode())
        if u.path == "/_stats":
            with lock:
                out = {
                    "mode": state["mode"],
                    "requests": dict(counters["requests"]),
                    "events": dict(counters["events"]),
                    "by_source": dict(counters["by_source"]),
                    "headers": counters["headers"],
                }
            return self._send(200, json.dumps(out, indent=1).encode())
        if u.path == "/_reset":
            with lock:
                for c in ("requests", "events", "by_source"):
                    counters[c].clear()
                open(RECORD, "w").close()
            return self._send(200, b"{}")
        return self._send(404)

    def do_POST(self):
        length = int(self.headers.get("Content-Length", "0"))
        body = self.rfile.read(length)
        path = urlparse(self.path).path
        mode = state["mode"]
        with lock:
            counters["requests"][f"{path} {mode}"] += 1
            counters["headers"][path] = {k: v for k, v in self.headers.items() if k.lower().startswith("x-")}
        if mode == "hang":
            while state["mode"] == "hang":
                time.sleep(0.2)
            mode = state["mode"]
        if mode == "500":
            return self._send(500, b'{"error":"stub 500"}')
        if mode == "400":
            return self._send(400, b'{"error":"stub 400"}')
        events = [json.loads(line) for line in body.splitlines() if line.strip()]
        with lock:
            with open(RECORD, "a", encoding="utf-8") as f:
                for ev in events:
                    counters["events"][path] += 1
                    counters["by_source"][_key(ev)] += 1
                    f.write(json.dumps({"_path": path, **ev}) + "\n")
        return self._send(200, b"{}")


if __name__ == "__main__":
    os.makedirs(os.path.dirname(RECORD), exist_ok=True)
    open(RECORD, "a").close()
    ThreadingHTTPServer(("0.0.0.0", 8080), Handler).serve_forever()
