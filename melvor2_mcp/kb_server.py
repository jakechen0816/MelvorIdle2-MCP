"""Read-only public knowledge-base server (no game control, no bridge proxy).

Only serves the knowledge viewer and its data:
  /kb  /kb/list  /kb/doc  /kb/search  /kb/zh  /kb/iconmap  /kb/icons/<file>
Everything else answers 404 and all non-GET methods are refused, so it is safe to bind to a
public interface (unlike the scheduler dashboard on :17818, which can pause/cancel plans).

Run:  python -m melvor2_mcp.kb_server [--host 0.0.0.0] [--port 17819]
"""

from __future__ import annotations

import argparse
from http.server import ThreadingHTTPServer

from .dashboard import DashboardHandler


class KbHandler(DashboardHandler):
    server_version = "MelvorKB"

    def do_GET(self) -> None:
        path = self.path.split("?", 1)[0].rstrip("/") or "/"
        if path == "/":
            self.send_response(302)
            self.send_header("Location", "/kb")
            self.send_header("Content-Length", "0")
            self.end_headers()
            return
        if path == "/kb" or path.startswith("/kb/"):
            super().do_GET()
            return
        self._send_json({"error": "not found"}, code=404)

    def do_HEAD(self) -> None:
        self._send_json({"error": "method not allowed"}, code=405)

    def do_POST(self) -> None:
        self._send_json({"error": "read-only server"}, code=405)

    do_PUT = do_DELETE = do_PATCH = do_POST


def main() -> int:
    ap = argparse.ArgumentParser(description="Melvor Idle 2 read-only knowledge base web server")
    ap.add_argument("--host", default="0.0.0.0", help="bind address (default 0.0.0.0 = all interfaces)")
    ap.add_argument("--port", type=int, default=17819)
    args = ap.parse_args()
    srv = ThreadingHTTPServer((args.host, args.port), KbHandler)
    print(f"Melvor Idle 2 knowledge base: http://{args.host}:{args.port}/kb  (read-only, Ctrl+C to stop)")
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        pass
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
