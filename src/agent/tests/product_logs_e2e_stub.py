"""The HSM server and log store stand-in of the product logs end-to-end smoke (#2040, part W2 step 7).

Run by src/agent/tests/product_logs_e2e_smoke.ps1, standard library only (Python 3.9+):

    python product_logs_e2e_stub.py --golden <host-configuration.windows.json>
        --system-log-golden <host-configuration.windows-system-log.json> --agent-port <n>
        --sink-port <n> --cert <pem> --key <pem> --access-key <key> --out <dir>

Two listeners:

* the agent's server, HTTPS on 127.0.0.1:<agent-port> (the agent always speaks TLS to its server,
  whatever scheme its config names), the routes the agent uses:
  - POST /api/sensors/... (the collector's values and commands over the HTTP transport): 200, every
    answer carries the directive `X-Hsm-Directive: log-configuration:<version>`; the `Product logs/`
    values are recorded to <out>/sensors.jsonl, the log folders a collector reports to
    <out>/folders.jsonl;
  - GET /api/agent/log-configuration?platform=windows with the access key in `Key` and
    `X-Agent-Platform: windows`: the host configuration of the current phase; each fetch is recorded
    to <out>/fetches.jsonl (refused ones too, with why);
  - POST /control/phase/<n>: switch to phase n (a new version), for the script;
* the log store, HTTPS on localhost:<sink-port> (IPv4 and IPv6), VictoriaLogs' JSON-lines insert
  path: basic auth must be one of the configuration's write logins, the body is decoded (gzip, or
  none) and every line is recorded to <out>/sink.jsonl with the tenant headers.

The host configuration is the server's own Windows golden (tests/contracts/product-logs/
host-configuration.windows.json, what the server composes for a Windows agent), changed only where a
real host needs it: the sinks post to this store (gzip: the standard library has no zstd), the folder
source outside the conventional root is dropped (no such folder here), the conventional root's
retention is one day (the policy's minimum) so a file dated back is deletable, and the Event Log
source is in phase 2 only. A source of the agent's own log is added (%ProgramData%\\HSM Agent\\logs,
module agent, kind log), shaped as the golden's folder source: the policy does not list that folder,
the agent allows it by itself. The computer's own log is in phase 1, the source file the server
composes for the agents' template (--system-log-golden, host-configuration.windows-system-log.json);
the golden's Event Log source takes its place in phase 2, because Vector reads a channel with one
source only (it refuses a second one of the same channels).
Everything else (masking, parsing, routing, guard, stamps) is the golden's.
"""

import argparse
import base64
import copy
import gzip
import json
import os
import socket
import ssl
import sys
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlsplit

VERSIONS = {1: "e2esmoke1", 2: "e2esmoke2"}


def agent_logs_source(folder_source):
    """The golden's folder source, read from the agent's own log folder as the module agent."""
    file = copy.deepcopy(folder_source)
    file["name"] = "source-agent-logs.json"
    source = file["spec"]["sources"].pop("src-win-folder")
    source["root"] = os.environ["ProgramData"] + "\\HSM Agent\\logs"
    source["include"] = ["*.log"]
    stamp = file["spec"]["transforms"].pop("stamp-win-folder")
    stamp["inputs"] = ["src-agent-logs"]
    stamp["source"] = stamp["source"].replace('.module = "api"', '.module = "agent"').replace('.kind = "win"', '.kind = "log"')
    file["spec"]["sources"]["src-agent-logs"] = source
    file["spec"]["transforms"]["stamp-agent-logs"] = stamp
    return file


def system_log_file(golden):
    """The source file of the computer's own log in the agents' template: the one Event Log source."""
    return next(file for file in golden["files"]
                if any(s["type"] == "windows_event_log" for s in file["spec"].get("sources", {}).values()))


def compose(golden, system_log, phase, sink_port):
    configuration = copy.deepcopy(golden)
    configuration["version"] = VERSIONS[phase]
    files = []
    for file in configuration["files"]:
        name = file["name"]
        spec = file["spec"]
        if name == "source-win-folder.json":
            files.append(agent_logs_source(file))
            continue
        if name == "source-events.json" and phase < 2:
            continue
        if name == "pipeline.json":
            stamps = ["stamp-root", "stamp-agent-logs", *(["stamp-events"] if phase >= 2 else system_log["spec"]["transforms"])]
            spec["transforms"]["logs_mask"]["inputs"] = stamps
            for sink in spec["sinks"].values():
                sink["uri"] = sink["uri"].replace("https://logs.example.com/", f"https://localhost:{sink_port}/", 1)
                sink["compression"] = "gzip"
        if name == "source-root.json":
            spec["sources"]["src-root"]["retentionSecs"] = 86400
        files.append(file)
    if phase < 2:
        files.append(copy.deepcopy(system_log))
    configuration["files"] = files
    return configuration


class Stub:
    def __init__(self, args):
        with open(args.golden, encoding="utf-8") as f:
            self.golden = json.load(f)
        with open(args.system_log_golden, encoding="utf-8") as f:
            self.system_log = system_log_file(json.load(f))
        self.args = args
        self.phase = 1
        self.lock = threading.Lock()
        secrets = self.golden["secrets"]
        self.logins = {
            (secrets["short_user"], secrets["short_password"]),
            (secrets["long_user"], secrets["long_password"]),
        }

    def version(self):
        with self.lock:
            return VERSIONS[self.phase]

    def configuration(self):
        with self.lock:
            phase = self.phase
        return compose(self.golden, self.system_log, phase, self.args.sink_port)

    def record(self, name, entry):
        line = json.dumps(entry, ensure_ascii=False)
        with self.lock:
            with open(f"{self.args.out}/{name}", "a", encoding="utf-8") as f:
                f.write(line + "\n")

    def log(self, text):
        self.record("requests.jsonl", {"request": text})


def read_body(handler):
    length = int(handler.headers.get("Content-Length") or 0)
    return handler.rfile.read(length) if length > 0 else b""


def agent_handler(stub):
    class Handler(BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def log_message(self, format, *args):
            stub.log("agent " + (format % args))

        def answer(self, status, body=b"", content_type="application/json", directive=False):
            self.send_response(status)
            if directive:
                self.send_header("X-Hsm-Directive", f"log-configuration:{stub.version()}")
            self.send_header("Content-Type", content_type)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            if body:
                self.wfile.write(body)

        def do_POST(self):
            body = read_body(self)
            path = urlsplit(self.path).path
            if path.startswith("/control/phase/"):
                with stub.lock:
                    stub.phase = int(path.rsplit("/", 1)[1])
                self.answer(200, json.dumps({"version": stub.version()}).encode())
                return
            if not path.startswith("/api/sensors"):
                self.answer(404)
                return
            try:
                items = json.loads(body.decode("utf-8")) if body else []
            except ValueError:
                items = []
            for item in items if isinstance(items, list) else [items]:
                if isinstance(item, dict) and "Product logs/" in str(item.get("Path", "")):
                    stub.record("sensors.jsonl", {"route": path, **item})
                if isinstance(item, dict) and "Folder" in item:
                    stub.record("folders.jsonl", item)
            self.answer(200, directive=True)

        def do_GET(self):
            url = urlsplit(self.path)
            if url.path != "/api/agent/log-configuration":
                self.answer(404)
                return
            platform = parse_qs(url.query).get("platform", [""])[0]
            problems = []
            if platform != "windows":
                problems.append(f"platform={platform!r}")
            if self.headers.get("Key") != stub.args.access_key:
                problems.append("wrong or missing Key")
            if self.headers.get("X-Agent-Platform") != "windows":
                problems.append(f"X-Agent-Platform={self.headers.get('X-Agent-Platform')!r}")
            entry = {
                "query": url.query,
                "agentVersion": self.headers.get("X-Agent-Version"),
                "platformHeader": self.headers.get("X-Agent-Platform"),
            }
            if problems:
                stub.record("fetches.jsonl", {**entry, "refused": problems})
                self.answer(401 if "wrong or missing Key" in problems else 400)
                return
            configuration = stub.configuration()
            stub.record("fetches.jsonl", {**entry, "version": configuration["version"]})
            self.answer(200, json.dumps(configuration).encode("utf-8"))

    return Handler


def sink_handler(stub):
    class Handler(BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def log_message(self, format, *args):
            stub.log("sink " + (format % args))

        def answer(self, status):
            self.send_response(status)
            self.send_header("Content-Length", "0")
            self.end_headers()

        def do_POST(self):
            body = read_body(self)
            url = urlsplit(self.path)
            if url.path != "/insert/jsonline":
                stub.record("sink-refused.jsonl", {"path": url.path, "why": "not /insert/jsonline"})
                self.answer(404)
                return
            login = None
            auth = self.headers.get("Authorization", "")
            if auth.startswith("Basic "):
                user, _, password = base64.b64decode(auth[6:]).decode("utf-8").partition(":")
                login = (user, password)
            if login not in stub.logins:
                stub.record("sink-refused.jsonl", {"path": url.path, "why": "no write login"})
                self.answer(401)
                return
            encoding = (self.headers.get("Content-Encoding") or "").lower()
            if encoding == "gzip":
                body = gzip.decompress(body)
            elif encoding not in ("", "identity"):
                stub.record("sink-refused.jsonl", {"path": url.path, "why": f"Content-Encoding {encoding}"})
                self.answer(415)
                return
            tenant = f"{self.headers.get('AccountID')}:{self.headers.get('ProjectID')}"
            for text in body.decode("utf-8").splitlines():
                if not text.strip():
                    continue
                try:
                    line = json.loads(text)
                except ValueError:
                    line = {"unparsed": text}
                stub.record("sink.jsonl", {"tenant": tenant, "user": login[0], "query": url.query, "line": line})
            self.answer(200)

    return Handler


class TlsServer(ThreadingHTTPServer):
    """HTTPS; the TLS handshake runs in the connection's thread, and a failed one is recorded to
    `refused` (a client refusing the certificate shows there)."""

    daemon_threads = True

    def __init__(self, address, handler, stub, context, refused):
        self.stub = stub
        self.context = context
        self.refused = refused
        super().__init__(address, handler)

    def finish_request(self, request, client_address):
        try:
            request = self.context.wrap_socket(request, server_side=True)
        except (ssl.SSLError, OSError) as error:
            self.stub.record(self.refused, {"why": f"TLS handshake failed: {error}"})
            return
        super().finish_request(request, client_address)


class StoreServer(TlsServer):
    """The store, on IPv4 and IPv6 (localhost may resolve to either)."""

    address_family = socket.AF_INET6

    def server_bind(self):
        self.socket.setsockopt(socket.IPPROTO_IPV6, socket.IPV6_V6ONLY, 0)
        super().server_bind()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--golden", required=True)
    parser.add_argument("--system-log-golden", required=True)
    parser.add_argument("--agent-port", type=int, required=True)
    parser.add_argument("--sink-port", type=int, required=True)
    parser.add_argument("--cert", required=True)
    parser.add_argument("--key", required=True)
    parser.add_argument("--access-key", required=True)
    parser.add_argument("--out", required=True)
    parser.add_argument("--print-configuration", type=int, default=0,
                        help="print the host configuration of this phase and exit")
    args = parser.parse_args()
    stub = Stub(args)
    if args.print_configuration:
        json.dump(compose(stub.golden, stub.system_log, args.print_configuration, args.sink_port), sys.stdout, indent=2)
        return

    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(args.cert, args.key)
    agent = TlsServer(("127.0.0.1", args.agent_port), agent_handler(stub), stub, context, "agent-refused.jsonl")
    sink = StoreServer(("::", args.sink_port), sink_handler(stub), stub, context, "sink-refused.jsonl")
    threading.Thread(target=sink.serve_forever, daemon=True).start()
    print(f"stub ready: agent https://127.0.0.1:{args.agent_port}, store https://localhost:{args.sink_port}", flush=True)
    agent.serve_forever()


if __name__ == "__main__":
    main()
