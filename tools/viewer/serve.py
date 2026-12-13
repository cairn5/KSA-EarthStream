"""EarthStream data viewer: a local web map of raw downloads and baked pyramids.

Run with the data venv:
    D:\\KSAData\\venv\\Scripts\\python.exe tools\\viewer\\serve.py
then open http://127.0.0.1:8765/

Endpoints:
    /                              single-page Leaflet app (static/index.html)
    /api/layers                    layer list with availability, bounds and legends
    /api/probe?lat=..&lon=..       heights under a point plus its cube-face page address
    /tiles/<layer>/<z>/<x>/<y>.png XYZ web-mercator tiles rendered on the fly (cached on disk;
                                   optional ?level=N for baked/pages layers)
    /osm.geojson                   OSM footprints from the saved Starbase extract
"""

import argparse
import json
import math
import os
import re
import sys
import threading
import traceback
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlparse

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

from viewerlib import osm  # noqa: E402
from viewerlib.sources import MAX_LEVEL, Catalogue, log  # noqa: E402
from viewerlib.tiles import EMPTY_PNG, TileService  # noqa: E402

STATIC = os.path.join(os.path.dirname(os.path.abspath(__file__)), "static")
TILE_RE = re.compile(r"^/tiles/([A-Za-z0-9_]+)/(\d+)/(\d+)/(\d+)\.png$")
MAX_ZOOM = 30


def parse_level(q):
    """?level=N as an int clamped to the addressable page levels, or None (automatic)."""
    v = q.get("level", "")
    return max(0, min(MAX_LEVEL, int(v))) if v.isdigit() else None


def parse_lonlat(q):
    """(lon, lat) from the query, or None if missing, not a number or off the globe."""
    try:
        lon, lat = float(q["lon"]), float(q["lat"])
    except (KeyError, ValueError):
        return None
    if not (math.isfinite(lon) and math.isfinite(lat) and -180 <= lon <= 180 and -90 <= lat <= 90):
        return None
    return lon, lat


class OsmCache:
    """GeoJSON of the OSM extract, rebuilt only when the file changes."""

    def __init__(self, path):
        self.path, self._mtime, self._data = path, None, None
        self._lock = threading.Lock()

    def get(self):
        with self._lock:
            try:
                m = os.path.getmtime(self.path)
            except OSError:
                return None
            if m != self._mtime:
                self._data = json.dumps(osm.load(self.path)).encode()
                self._mtime = m
            return self._data


class App:
    def __init__(self, data_root, workers, pyramid_roots=None):
        self.cat = Catalogue(data_root, pyramid_roots)
        self.tiles = TileService(self.cat, workers)
        self.osm = OsmCache(self.cat.ctx.osm_path)

    def warm(self):
        """Index every layer up front so the first map view does not stall."""
        for layer in self.cat.layers():
            try:
                layer.describe()
            except Exception as e:  # noqa: BLE001
                log(f"warm-up {layer.id}: {e}")
        log("layer index ready")


def make_handler(app):
    class Handler(BaseHTTPRequestHandler):
        server_version = "EarthStreamViewer/0.1"

        def log_message(self, fmt, *args):
            pass   # tiles are noisy; errors are logged explicitly

        def send(self, code, body, ctype, cache=False):
            self.send_response(code)
            self.send_header("Content-Type", ctype)
            self.send_header("Content-Length", str(len(body)))
            self.send_header("Cache-Control", "max-age=60" if cache else "no-store")
            self.end_headers()
            self.wfile.write(body)

        def send_json(self, obj):
            self.send(200, json.dumps(obj).encode(), "application/json")

        def do_GET(self):  # noqa: N802 - http.server naming
            url = urlparse(self.path)
            q = {k: v[-1] for k, v in parse_qs(url.query).items()}
            try:
                m = TILE_RE.match(url.path)
                if m:
                    return self.tile(m, q)
                if url.path in ("/", "/index.html"):
                    return self.static("index.html")
                if url.path == "/api/layers":
                    return self.send_json([layer.describe() for layer in app.cat.layers()])
                if url.path == "/api/probe":
                    ll = parse_lonlat(q)
                    if ll is None:
                        return self.send(400, b"need numeric lat= and lon=", "text/plain")
                    return self.send_json(app.cat.probe(*ll))
                if url.path == "/osm.geojson":
                    data = app.osm.get()
                    if data is None:
                        return self.send(404, b"OSM extract not found", "text/plain")
                    return self.send(200, data, "application/geo+json")
                return self.send(404, b"not found", "text/plain")
            except (BrokenPipeError, ConnectionResetError):
                pass
            except Exception:  # noqa: BLE001 - keep serving after any single failure
                log(f"error on {self.path}:\n{traceback.format_exc()}")
                try:
                    self.send(500, b"render error, see server log", "text/plain")
                except OSError:
                    pass

        def tile(self, m, q):
            layer_id, z, x, y = m.group(1), int(m.group(2)), int(m.group(3)), int(m.group(4))
            if z > MAX_ZOOM:
                return self.send(400, b"zoom out of range", "text/plain")
            level = parse_level(q)
            opts = {} if level is None else {"level": level}
            try:
                data = app.tiles.tile_png(layer_id, z, x, y, opts)
            except KeyError:
                return self.send(404, b"unknown layer", "text/plain")
            self.send(200, data or EMPTY_PNG, "image/png", cache=True)

        def static(self, name):
            with open(os.path.join(STATIC, name), "rb") as f:
                self.send(200, f.read(), "text/html; charset=utf-8")

    return Handler


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("--host", default="127.0.0.1")
    ap.add_argument("--port", type=int, default=8765)
    ap.add_argument("--data", default=os.environ.get("EARTHSTREAM_DATA", r"D:\KSAData"),
                    help="data root holding raw\\, pyramid\\ and work\\ (default D:\\KSAData)")
    ap.add_argument("--workers", type=int, default=4, help="parallel tile renders")
    ap.add_argument("--pyramids", action="append", default=[], metavar="DIR",
                    help="extra folder of baked layers besides <data>\\pyramid (repeatable), e.g. "
                         "D:\\KSAData\\work\\baker\\_validation\\pyramid")
    a = ap.parse_args()

    app = App(a.data, a.workers, a.pyramids)
    threading.Thread(target=app.warm, daemon=True).start()
    srv = ThreadingHTTPServer((a.host, a.port), make_handler(app))
    srv.daemon_threads = True
    log(f"serving {a.data} on http://{a.host}:{a.port}/  (Ctrl+C to stop)")
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        srv.server_close()


if __name__ == "__main__":
    main()
