"""Static server for the point-cloud viewer.

  /            -> viewer/index.html
  /js/...      -> viewer/js/...
  /data/...    -> D:\\KSAData\\work\\pointcloud\\...   (datasets written by prepare.py)

Binds to 127.0.0.1:8766 only.  Usage:  python serve.py [--port 8766] [--data DIR]
"""

from __future__ import annotations

import argparse
import os
import posixpath
import sys
import urllib.parse
from functools import partial
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer

HERE = os.path.dirname(os.path.abspath(__file__))
VIEWER_DIR = os.path.join(HERE, "viewer")
DEFAULT_DATA = r"D:\KSAData\work\pointcloud"

MIME = {
    ".html": "text/html; charset=utf-8",
    ".js": "text/javascript; charset=utf-8",
    ".mjs": "text/javascript; charset=utf-8",
    ".css": "text/css; charset=utf-8",
    ".json": "application/json",
    ".bin": "application/octet-stream",
    ".png": "image/png",
    ".jpg": "image/jpeg",
    ".svg": "image/svg+xml",
    ".ico": "image/x-icon",
    ".txt": "text/plain; charset=utf-8",
    "": "application/octet-stream",
}


class Handler(SimpleHTTPRequestHandler):
    protocol_version = "HTTP/1.1"          # keep-alive: many small node requests
    extensions_map = MIME                  # do not trust the Windows registry for .js

    def __init__(self, *a, data_dir: str, **kw):
        self.data_dir = data_dir
        super().__init__(*a, directory=VIEWER_DIR, **kw)

    def translate_path(self, path):
        path = urllib.parse.unquote(path.split("?", 1)[0].split("#", 1)[0])
        path = posixpath.normpath(path)
        parts = [p for p in path.split("/") if p and p not in (".", "..")]
        if parts and parts[0] == "data":
            root, parts = self.data_dir, parts[1:]
        else:
            root = VIEWER_DIR
        full = os.path.join(root, *parts)
        # stay inside the chosen root
        try:
            inside = os.path.commonpath([os.path.abspath(full), os.path.abspath(root)]) == os.path.abspath(root)
        except ValueError:          # different drive (e.g. /data/C:/...)
            inside = False
        if not inside:
            return os.path.join(VIEWER_DIR, "__nope__")
        return full

    def end_headers(self):
        p = self.path.split("?", 1)[0]
        if p.endswith(".bin") and "?v=" in self.path:
            self.send_header("Cache-Control", "public, max-age=86400")   # URLs carry the build id
        else:
            self.send_header("Cache-Control", "no-cache")
        super().end_headers()

    def list_directory(self, path):
        self.send_error(404, "No directory listings")
        return None

    def log_message(self, fmt, *args):
        if self.quiet and args and str(args[1]).startswith(("2", "3")):
            return
        super().log_message(fmt, *args)

    quiet = True


def main():
    ap = argparse.ArgumentParser(description="Serve the point-cloud viewer on localhost")
    ap.add_argument("--port", type=int, default=8766)
    ap.add_argument("--data", default=DEFAULT_DATA, help="folder holding dataset folders (default %(default)s)")
    ap.add_argument("--verbose", action="store_true", help="log every request")
    args = ap.parse_args()
    Handler.quiet = not args.verbose
    handler = partial(Handler, data_dir=os.path.abspath(args.data))
    httpd = ThreadingHTTPServer(("127.0.0.1", args.port), handler)
    httpd.daemon_threads = True
    print(f"Serving viewer on http://127.0.0.1:{args.port}/  (data: {args.data})  Ctrl+C to stop", flush=True)
    try:
        httpd.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        httpd.server_close()
    return 0


if __name__ == "__main__":
    sys.exit(main())
