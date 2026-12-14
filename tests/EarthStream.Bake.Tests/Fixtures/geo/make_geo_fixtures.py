"""Reference points for the C# projections and datum shift (src/EarthStream.Bake/Geo), from pyproj and from the
Python baker's own esbaker.datum.Georef, so the C# must match the Python baker exactly.

Run from anywhere with the baker venv (offline, no network):
    D:\\KSAData\\venv\\Scripts\\python.exe -I tests/EarthStream.Bake.Tests/Fixtures/geo/make_geo_fixtures.py
Writes geo_fixtures.json next to this script.
"""
from __future__ import annotations

import json
import sys
from pathlib import Path

import numpy as np
import pyproj
from pyproj import Transformer

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[3]
sys.path.insert(0, str(REPO / "tools" / "baker"))
from esbaker.datum import Georef  # noqa: E402


def utm_cases():
    out = []
    offsets = [-3.5, -3.0, -2.999, -1.5, -0.25, 0.0, 0.7, 2.0, 2.999, 3.0, 3.5]
    north_lats = [0.0, 0.5, 10.0, 25.99, 45.0, 60.0, 72.0, 84.0]
    south_lats = [-0.5, -10.0, -33.9, -55.0, -80.0]
    sets = []
    for z in (1, 14, 31, 33, 60):
        sets.append((32600 + z, z, north_lats, "EPSG:4326"))
    for z in (1, 19, 33, 56, 60):
        sets.append((32700 + z, z, south_lats + [0.0], "EPSG:4326"))
    for code, z in ((26914, 14), (26910, 10), (6343, 14), (6339, 10), (6335, 5), (6348, 19), (6328, 59), (6329, 60)):
        sets.append((code, z, [15.0, 25.99, 40.0, 55.0, 70.0], None))
    for code, zone, lats, src in sets:
        crs = pyproj.CRS.from_epsg(code)
        geod = src or crs.geodetic_crs
        fwd = Transformer.from_crs(geod, crs, always_xy=True)
        inv = Transformer.from_crs(crs, geod, always_xy=True)
        cm = -183.0 + 6.0 * zone
        for lat in lats:
            for off in offsets:
                lon = cm + off
                lon = ((lon + 180.0) % 360.0) - 180.0
                x, y = fwd.transform(lon, lat)
                lo2, la2 = inv.transform(x, y)
                out.append({"epsg": code, "lat": lat, "lon": lon, "off": off, "x": x, "y": y,
                            "inv_lat": la2, "inv_lon": lo2})
    return out


def georef_cases():
    sites = []
    # A grid around Starbase in NAD83(2011) / UTM 14N, as the NOAA aerials use.
    for lat in np.arange(25.90, 26.1001, 0.05):
        for lon in np.arange(-97.30, -97.0499, 0.05):
            sites.append((6343, round(float(lat), 4), round(float(lon), 4)))
    sites += [(26914, 25.99, -97.15), (26914, 30.27, -97.74),      # Austin, plain-NAD83 label (NAIP)
              (6339, 47.61, -122.33), (6339, 34.63, -120.61),      # Seattle, Vandenberg
              (6346, 28.57, -80.65), (6344, 29.76, -95.37),        # Cape Canaveral, Houston
              (6335, 61.22, -149.90), (6348, 44.80, -68.78),       # Anchorage, Bangor
              (6342, 32.99, -106.97)]                              # Spaceport America
    out = []
    for epoch in (2023.0, 2024.8):
        helm = Transformer.from_crs("EPSG:9000", "EPSG:6318", always_xy=True)
        helm_i = Transformer.from_crs("EPSG:6318", "EPSG:9000", always_xy=True)
        for code, lat, lon in sites:
            g = Georef(f"EPSG:{code}", "itrf2014_to_nad83_2011", epoch)
            x, y = g.forward(np.array([lon]), np.array([lat]))
            x, y = float(x[0]), float(y[0])
            # Inverse of a fixed grid point near (x, y): round to the metre so it is not just the forward's output.
            xr, yr = round(x), round(y)
            ilon, ilat = g.inverse(np.array([xr]), np.array([yr]))
            # The shift alone (lat/lon in, lat/lon out), both directions.
            slon, slat, _, _ = helm.transform(lon, lat, 0.0, epoch)
            rlon, rlat, _, _ = helm_i.transform(lon, lat, 0.0, epoch)
            out.append({"epsg": code, "epoch": epoch, "lat": lat, "lon": lon, "x": x, "y": y,
                        "inv_x": xr, "inv_y": yr, "inv_lat": float(ilat[0]), "inv_lon": float(ilon[0]),
                        "shift_lat": slat, "shift_lon": slon, "rshift_lat": rlat, "rshift_lon": rlon})
    # No shift: plain projection of WGS84 lat/lon (PROJ's null shift to NAD83), and the 4326 identity.
    for code, lat, lon in [(6343, 25.99, -97.15), (26914, 25.99, -97.15), (32614, 25.99, -97.15), (4326, 25.99, -97.15)]:
        g = Georef(f"EPSG:{code}")
        x, y = g.forward(np.array([lon]), np.array([lat]))
        ilon, ilat = g.inverse(x, y)
        out.append({"epsg": code, "epoch": None, "lat": lat, "lon": lon, "x": float(x[0]), "y": float(y[0]),
                    "inv_x": float(x[0]), "inv_y": float(y[0]), "inv_lat": float(ilat[0]), "inv_lon": float(ilon[0]),
                    "shift_lat": lat, "shift_lon": lon, "rshift_lat": lat, "rshift_lon": lon})
    return out


def main():
    doc = {
        "generator": "make_geo_fixtures.py",
        "pyproj": pyproj.__version__,
        "proj": pyproj.proj_version_str,
        "note": "x = easting or lon, y = northing or lat (always_xy). Georef cases use esbaker.datum.Georef.",
        "utm": utm_cases(),
        "georef": georef_cases(),
    }
    path = HERE / "geo_fixtures.json"
    path.write_text(json.dumps(doc, separators=(",", ":")), encoding="utf-8")
    print(f"wrote {path} ({len(doc['utm'])} utm, {len(doc['georef'])} georef)")


if __name__ == "__main__":
    main()
