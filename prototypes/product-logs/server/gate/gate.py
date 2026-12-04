"""Stub of the HSM app endpoints that Caddy asks (forward_auth) in the product-logs prototype.

/auth/ingest  - may this access key send logs? 200 + product name, product type, tenant; else 401/403.
/auth/read    - who reads? 200 + tenant + mandatory LogsQL filter; else 401/403.
/control/*    - test knobs (delay answers, show the last requests seen).

All keys and principals below are fixed test values of this prototype, not secrets.
"""
import base64
import json
import os
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import urlsplit, parse_qs

# Access keys: key -> product (first log name), product type, tenant, logs flag.
KEYS = {
    "key-alpha": {"product": "alpha", "type": "gateway", "tenant": (0, 0), "logs": True},
    "key-beta": {"product": "beta", "type": "backend", "tenant": (0, 0), "logs": True},
    "key-gamma": {"product": "gamma", "type": "backend", "tenant": (7, 0), "logs": True},
    "key-nologs": {"product": "delta", "type": "backend", "tenant": (0, 0), "logs": False},
    # Answers 200 without the product-type header: shows what Caddy does with a header
    # that the client sent and the auth answer does not carry.
    "key-notype": {"product": "epsilon", "type": None, "tenant": (0, 0), "logs": True},
}

# Readers: principal -> list of (tenant, [log names]); "*" = administrator (no product filter).
READERS = {
    "reader-alpha": [((0, 0), ["alpha"])],
    "reader-ab": [((0, 0), ["alpha", "beta"])],
    "reader-multi": [((0, 0), ["alpha"]), ((7, 0), ["gamma"])],
    "reader-gamma": [((7, 0), ["gamma"])],
    # Filter size: a reader who sees many products (alpha + 5000 made-up names).
    "reader-many": [((0, 0), ["alpha"] + ["product-name-%04d" % i for i in range(5000)])],
    "admin": "*",
}

STATE = {"delay": 0.0, "seen": []}
LOCK = threading.Lock()


def log(event, **kw):
    kw["event"] = event
    kw["ts"] = round(time.time(), 3)
    print(json.dumps(kw), flush=True)


def credential(headers):
    """Return (form, value) of the credential: bearer, basic (password part), x-hsm-key header, cookie."""
    auth = headers.get("Authorization", "")
    if auth.startswith("Bearer "):
        return "bearer", auth[7:].strip()
    if auth.startswith("Basic "):
        try:
            user, _, pwd = base64.b64decode(auth[6:]).decode().partition(":")
            return "basic", pwd or user
        except Exception:
            return "basic-bad", ""
    if headers.get("X-Hsm-Key"):
        return "x-hsm-key", headers["X-Hsm-Key"]
    for part in headers.get("Cookie", "").split(";"):
        name, _, value = part.strip().partition("=")
        if name == "hsm_session":
            return "cookie", value
    return None, None


def logsql_quote(s):
    return '"' + s.replace("\\", "\\\\").replace('"', '\\"') + '"'


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *args):
        pass

    def answer(self, code, headers=None, body=b""):
        self.send_response(code)
        for k, v in (headers or {}).items():
            self.send_header(k, v)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        url = urlsplit(self.path)
        with LOCK:
            STATE["seen"] = (STATE["seen"] + [{"path": self.path, "headers": dict(self.headers)}])[-50:]
        if url.path == "/control/delay":
            STATE["delay"] = float(parse_qs(url.query).get("seconds", ["0"])[0])
            return self.answer(200, body=b"ok\n")
        if url.path == "/control/seen":
            return self.answer(200, {"Content-Type": "application/json"}, json.dumps(STATE["seen"]).encode())
        if url.path == "/health":
            return self.answer(200, body=b"ok\n")
        if STATE["delay"]:
            time.sleep(STATE["delay"])
        if url.path == "/auth/ingest":
            return self.ingest()
        if url.path == "/auth/read":
            return self.read()
        if url.path == "/tenant_ids":
            return self.tenant_ids()
        return self.answer(404)

    do_POST = do_GET
    do_HEAD = do_GET

    def ingest(self):
        form, key = credential(self.headers)
        entry = KEYS.get(key or "")
        if entry is None:
            log("ingest", result=401, form=form, uri=self.headers.get("X-Forwarded-Uri"))
            return self.answer(401)
        if not entry["logs"]:
            log("ingest", result=403, form=form, product=entry["product"])
            return self.answer(403)
        headers = {
            "X-Hsm-Product": entry["product"],
            "X-Hsm-Account-Id": str(entry["tenant"][0]),
            "X-Hsm-Project-Id": str(entry["tenant"][1]),
        }
        if entry["type"]:
            headers["X-Hsm-Product-Type"] = entry["type"]
        log("ingest", result=200, form=form, product=entry["product"], method=self.headers.get("X-Forwarded-Method"))
        return self.answer(200, headers)

    def read(self):
        form, principal = credential(self.headers)
        grants = READERS.get(principal or "")
        uri = self.headers.get("X-Forwarded-Uri", "")
        if grants is None:
            log("read", result=401, form=form, uri=uri)
            # Basic challenge only so that a browser can log in to the prototype.
            return self.answer(401, {"WWW-Authenticate": 'Basic realm="hsm-logs-prototype"'})
        # The tenant the client asks for (vmui sends AccountID/ProjectID headers).
        asked = (self.headers.get("AccountID"), self.headers.get("ProjectID"))
        if grants == "*":
            tenant = (int(asked[0] or 0), int(asked[1] or 0))
            flt = "*"
        else:
            tenant, names = grants[0]
            if asked[0] is not None:
                # A tenant the reader may not read is replaced by the reader's first tenant
                # (vmui always sends one, "0:0" by default); VictoriaLogs echoes the tenant it
                # served in AccountID/ProjectID response headers and vmui switches to it.
                wanted = (int(asked[0]), int(asked[1] or 0))
                match = [g for g in grants if g[0] == wanted]
                if match:
                    tenant, names = match[0]
            flt = "product:in(" + ",".join(logsql_quote(n) for n in names) + ")"
        log("read", result=200, principal=principal, tenant=tenant, filter=flt, uri=uri)
        return self.answer(200, {
            "X-Hsm-Account-Id": str(tenant[0]),
            "X-Hsm-Project-Id": str(tenant[1]),
            "X-Hsm-Filter": flt,
        })

    def tenant_ids(self):
        """Stands in for VictoriaLogs' /select/tenant_ids: only the reader's own tenants."""
        form, principal = credential(self.headers)
        grants = READERS.get(principal or "")
        if grants is None:
            return self.answer(401, {"WWW-Authenticate": 'Basic realm="hsm-logs-prototype"'})
        tenants = [(0, 0), (7, 0)] if grants == "*" else [g[0] for g in grants]
        body = json.dumps([{"account_id": a, "project_id": p} for a, p in tenants]).encode()
        return self.answer(200, {"Content-Type": "application/json"}, body)


if __name__ == "__main__":
    port = int(os.environ.get("PORT", "8080"))
    log("start", port=port)
    ThreadingHTTPServer(("0.0.0.0", port), Handler).serve_forever()
