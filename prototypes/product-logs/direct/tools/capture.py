"""Answer 200 to every POST and record method, path, headers and body size to /ledger/capture.txt."""
from http.server import BaseHTTPRequestHandler, HTTPServer


class H(BaseHTTPRequestHandler):
    def do_POST(self):
        n = int(self.headers.get("Content-Length") or 0)
        body = self.rfile.read(n)
        with open("/ledger/capture.txt", "a") as f:
            f.write(f"{self.command} {self.path}\n")
            for k, v in self.headers.items():
                if k.lower() == "authorization":
                    v = v.split(" ")[0] + " <redacted>"
                f.write(f"  {k}: {v}\n")
            f.write(f"  body bytes: {len(body)}, first bytes: {body[:8]!r}\n")
        self.send_response(200)
        self.end_headers()

    def log_message(self, *a):
        pass


HTTPServer(("0.0.0.0", 8099), H).serve_forever()
