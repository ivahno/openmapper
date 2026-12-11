#!/usr/bin/env python3
"""Serves grid.html and forwards /odata/* to the native OData sample, so a browser page can query it without CORS.

A demo of what a front end does with the sample: it builds OData URLs from the UI (filter, sort, expand, paging).
Usage: python3 -I eng/odata-evidence/serve.py [listen-port] [sample-url]   (defaults: 5299, http://127.0.0.1:5280)
"""
import http.server
import os
import sys
import urllib.error
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
PORT = int(sys.argv[1]) if len(sys.argv) > 1 else 5299
SAMPLE = sys.argv[2] if len(sys.argv) > 2 else "http://127.0.0.1:5280"


class Handler(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path.split("?", 1)[0] in ("/", "/index.html"):
            with open(os.path.join(HERE, "grid.html"), "rb") as f:
                return self._send(200, "text/html; charset=utf-8", f.read())
        if not self.path.startswith("/odata"):
            return self._send(404, "text/plain", b"not found")
        headers = {k: v for k, v in self.headers.items() if k.lower() in ("x-tenant", "authorization", "prefer", "accept")}
        try:
            # nosemgrep: dynamic-urllib-use-detected -- a local demo proxy: the host is the sample URL given on the command line, and only paths under /odata are forwarded
            with urllib.request.urlopen(urllib.request.Request(SAMPLE + self.path, headers=headers), timeout=30) as r:
                return self._send(r.status, r.headers.get("Content-Type", "application/json"), r.read())
        except urllib.error.HTTPError as e:
            return self._send(e.code, e.headers.get("Content-Type", "application/json"), e.read())

    def _send(self, status, content_type, body):
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *args):
        pass


if __name__ == "__main__":
    print(f"grid on http://127.0.0.1:{PORT}/ -> {SAMPLE}", flush=True)
    http.server.ThreadingHTTPServer(("127.0.0.1", PORT), Handler).serve_forever()
