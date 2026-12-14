"""Phase-1 source data for KSA-EarthStream.

Fetches the Starbase imagery, elevation and surface-height rasters, the Gulf-region
Landsat test mosaic and the night-lights prototype tiles into D:\\KSAData\\raw.

Network etiquette (an earlier research run got this machine banned from overpass-api.de):
- one request at a time, no parallel connections;
- a 404 is final (ocean tiles simply do not exist);
- a 403 / 429 / 5xx stops the whole host, never a retry loop;
- interrupted downloads resume with an HTTP Range request.

Usage:  D:\\KSAData\\venv\\Scripts\\python.exe fetch_phase1.py [--root D:\\KSAData] [--plan] [--only GROUP]
"""
from __future__ import annotations

import argparse
import json
import math
import os
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import xml.etree.ElementTree as ET

UA = "KSA-EarthStream-data-fetch/0.1 (personal research; single connection)"

# Starbase areas (lon_min, lat_min, lon_max, lat_max), WGS84.
CORE_BBOX = (-97.200, 25.975, -97.145, 26.010)   # pads, build site, beach
WIDE_BBOX = (-97.230, 25.950, -97.130, 26.040)   # 7 x 9 km context box
GULF_BBOX = (-102.0, 21.0, -92.0, 31.0)          # 10 x 10 deg Landsat / night-lights test region

NOAA_BASE = "https://coastalimagery.blob.core.windows.net/digitalcoast/BrownsvilleTX_RGBN_2022_14632/"
NAIP_LIST = "https://naipeuwest.blob.core.windows.net/naip?restype=container&comp=list&prefix=v002/tx/2024/tx_060cm_2024/25097/m_2509707_"
NAIP_BASE = "https://naipeuwest.blob.core.windows.net/naip/"
DEM1M_BASE = "https://prd-tnm.s3.amazonaws.com/StagedProducts/Elevation/1m/Projects/TX_LowerRioGrande_D22/TIFF/"
MSH_PREFIX = "StagedProducts/Elevation/metadata/TX_LowerRioGrande_D22/TX_LowerRioGrande_2_D22/spatial_metadata/USGS/USGS_Maximum_Surface_Height_Raster/"
TNM_BUCKET = "https://prd-tnm.s3.amazonaws.com/"
COPDEM = "https://copernicus-dem-30m.s3.amazonaws.com/Copernicus_DSM_COG_10_{n}_00_{w}_00_DEM/Copernicus_DSM_COG_10_{n}_00_{w}_00_DEM.tif"
LANDSAT = "https://s3.opengeohub.org/prod-landsat-ard2-v2/{tile}/landsatv2_{band}_30m_sg_20250701_20250731_{tile}_epsg4326_v1.tif"
GIBS = "https://gibs.earthdata.nasa.gov/wmts/epsg4326/best/VIIRS_Night_Lights/default/2016-01-01/500m/7/{row}/{col}.png"


class HostStopped(Exception):
    pass


stopped_hosts: set[str] = set()


def host_of(url: str) -> str:
    return url.split("/")[2]


def request(url: str, method: str = "GET", headers: dict | None = None):
    host = host_of(url)
    if host in stopped_hosts:
        raise HostStopped(host)
    req = urllib.request.Request(url, method=method, headers={"User-Agent": UA, **(headers or {})})
    try:
        return urllib.request.urlopen(req, timeout=120)
    except urllib.error.HTTPError as e:
        if e.code == 404:
            raise
        if e.code in (403, 429) or e.code >= 500:
            stopped_hosts.add(host)
            print(f"  !! {host} answered {e.code}; no more requests to this host this run", flush=True)
            raise HostStopped(host) from e
        raise


def head_size(url: str) -> int | None:
    try:
        with request(url, "HEAD") as r:
            n = r.headers.get("Content-Length")
            return int(n) if n else -1
    except urllib.error.HTTPError as e:
        if e.code == 404:
            return None
        raise


def download(url: str, dest: str, expected: int | None) -> int:
    os.makedirs(os.path.dirname(dest), exist_ok=True)
    if os.path.exists(dest) and (expected is None or expected < 0 or os.path.getsize(dest) == expected):
        return os.path.getsize(dest)
    part = dest + ".part"
    have = os.path.getsize(part) if os.path.exists(part) else 0
    headers = {"Range": f"bytes={have}-"} if have else {}
    with request(url, headers=headers) as r:
        if have and r.status != 206:
            have = 0  # server ignored the range: start over
        mode = "ab" if have else "wb"
        with open(part, mode) as f:
            got = have
            t0, last = time.time(), 0.0
            while True:
                chunk = r.read(1 << 20)
                if not chunk:
                    break
                f.write(chunk)
                got += len(chunk)
                now = time.time()
                if now - last > 10:
                    rate = (got - have) / max(now - t0, 1e-3) / 1e6
                    print(f"    {got/1e6:8.1f} MB  {rate:5.1f} MB/s", flush=True)
                    last = now
    if expected and expected > 0 and got != expected:
        raise IOError(f"size mismatch for {url}: {got} != {expected}")
    os.replace(part, dest)
    return got


def s3_list(bucket_url: str, prefix: str) -> list[str]:
    keys, token = [], None
    ns = "{http://s3.amazonaws.com/doc/2006-03-01/}"
    while True:
        q = f"{bucket_url}?list-type=2&prefix={urllib.parse.quote(prefix)}"
        if token:
            q += f"&continuation-token={urllib.parse.quote(token)}"
        with request(q) as r:
            root = ET.fromstring(r.read())
        keys += [c.find(ns + "Key").text for c in root.findall(ns + "Contents")]
        if root.findtext(ns + "IsTruncated") == "true":
            token = root.findtext(ns + "NextContinuationToken")
        else:
            return keys


def azure_list(list_url: str) -> list[str]:
    with request(list_url) as r:
        root = ET.fromstring(r.read())
    return [b.findtext("Name") for b in root.iter("Blob")]


def utm14_box(bbox):
    from pyproj import Transformer
    t = Transformer.from_crs("EPSG:4326", "EPSG:32614", always_xy=True)
    xs, ys = [], []
    lon0, lat0, lon1, lat1 = bbox
    for lon in (lon0, lon1):
        for lat in (lat0, lat1):
            x, y = t.transform(lon, lat)
            xs.append(x)
            ys.append(y)
    return min(xs), min(ys), max(xs), max(ys)


def plan() -> list[dict]:
    items: list[dict] = []

    def add(group, url, rel, licence, note=""):
        items.append({"group": group, "url": url, "rel": rel, "licence": licence, "note": note})

    # NOAA NGS 2022-23 25 cm RGBN ortho: the pads tile and the build-site tile.
    for name in ("2022_684000e_2877000n_orthomosaic.tif", "2022_681000e_2877000n_orthomosaic.tif"):
        add("noaa", NOAA_BASE + name, f"raw/imagery/noaa_14632/{name}", "CC0 (NOAA NGS, InPort 80107)")

    # NAIP 2024 60 cm: the NE and NW quarter-quads of 2509707.
    for key in azure_list(NAIP_LIST):
        if key.endswith(".tif") and ("_ne_" in key or "_nw_" in key):
            add("naip", NAIP_BASE + key, "raw/imagery/naip_2024/" + key.rsplit("/", 1)[1], "Public domain (USDA NAIP)")

    # USGS 3DEP 1 m bare-earth DEM, 10 km tiles covering the wide box.
    x0, y0, x1, y1 = utm14_box(WIDE_BBOX)
    for xi in range(int(x0 // 10000), int(x1 // 10000) + 1):
        for yi in range(int(y0 // 10000), int(y1 // 10000) + 2):  # tile names use the upper edge
            name = f"USGS_1M_14_x{xi}y{yi}_TX_LowerRioGrande_D22.tif"
            add("dem1m", DEM1M_BASE + name, f"raw/elevation/usgs_1m/{name}", "Public domain (USGS 3DEP)", "probe")

    # USGS Maximum Surface Height Raster, 500 m tiles named 14rop<EEE><NNN>_b over the wide box.
    wanted = set()
    for x in range(int(x0 // 500) * 500 - 500, int(x1) + 1000, 500):
        for y in range(int(y0 // 500) * 500 - 500, int(y1) + 1000, 500):
            wanted.add(f"{(x % 100000) // 100:03d}{(y % 100000) // 100:03d}")
    for key in s3_list(TNM_BUCKET, MSH_PREFIX):
        base = key.rsplit("/", 1)[1].lower()
        if base.endswith(".tif") and base[5:11] in wanted:
            add("msh", TNM_BUCKET + key, "raw/elevation/usgs_msh/" + base, "Public domain (USGS 3DEP)")

    # Copernicus GLO-30 regional DEM.
    for n, w in (("N25", "W098"), ("N26", "W098")):
        url = COPDEM.format(n=n, w=w)
        add("copdem", url, "raw/elevation/copdem_glo30/" + url.rsplit("/", 1)[1],
            "Copernicus DEM licence (attribution: (c) DLR e.V. 2010-2014 and (c) Airbus Defence and Space GmbH 2014-2018 provided under COPERNICUS by the European Union and ESA)")

    # OpenGeoHub Landsat v2, July 2025, R/G/B, 1x1 deg tiles over the Gulf region. Ocean tiles do not exist (404).
    lon0, lat0, lon1, lat1 = GULF_BBOX
    for lon in range(int(lon0), int(lon1)):
        for lat in range(int(lat0), int(lat1)):
            tile = f"{abs(lon):03d}{'W' if lon < 0 else 'E'}_{abs(lat):02d}{'N' if lat >= 0 else 'S'}"
            for band in ("red", "green", "blue"):
                add("landsat", LANDSAT.format(tile=tile, band=band),
                    f"raw/global/olm_landsat_v2_202507/{tile}/{band}.tif", "CC-BY-4.0 (OpenGeoHub / OpenLandMap)", "probe")

    # NASA GIBS VIIRS night lights 2016, level 7 (2.25 deg tiles) over the Gulf region.
    for row in range(int((90 - lat1) // 2.25), int((90 - lat0) // 2.25) + 1):
        for col in range(int((lon0 + 180) // 2.25), int((lon1 + 180) // 2.25) + 1):
            add("gibs", GIBS.format(row=row, col=col), f"raw/night/gibs_viirs_2016_l7/{row}_{col}.png", "NASA open data (GIBS)")
    return items


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--root", default=r"D:\KSAData")
    ap.add_argument("--plan", action="store_true", help="resolve sizes only, download nothing")
    ap.add_argument("--only", default=None, help="comma-separated groups")
    a = ap.parse_args()
    groups = set(a.only.split(",")) if a.only else None

    items = [i for i in plan() if not groups or i["group"] in groups]
    manifest_path = os.path.join(a.root, "raw", "manifest_phase1.json")
    done = {}
    if os.path.exists(manifest_path):
        done = {d["url"]: d for d in json.load(open(manifest_path, encoding="utf-8"))}

    total = 0
    for it in items:
        try:
            size = head_size(it["url"])
        except HostStopped:
            it["status"] = "host-stopped"
            continue
        if size is None:
            it["status"] = "absent"
            continue
        it["size"] = size
        total += max(size, 0)
        if a.plan:
            it["status"] = "planned"
            continue
        dest = os.path.join(a.root, it["rel"])
        print(f"{it['group']:8s} {size/1e6:9.1f} MB  {it['rel']}", flush=True)
        try:
            download(it["url"], dest, size)
            it["status"] = "ok"
        except HostStopped:
            it["status"] = "host-stopped"
        except Exception as e:  # noqa: BLE001
            it["status"] = f"error: {e}"
            print(f"  !! {e}", flush=True)
        done[it["url"]] = it
        os.makedirs(os.path.dirname(manifest_path), exist_ok=True)
        json.dump(list(done.values()), open(manifest_path, "w", encoding="utf-8"), indent=1)

    by = {}
    for it in items:
        g = by.setdefault(it["group"], {"n": 0, "bytes": 0, "absent": 0, "stopped": 0})
        if it.get("status") == "absent":
            g["absent"] += 1
        elif it.get("status") == "host-stopped":
            g["stopped"] += 1
        else:
            g["n"] += 1
            g["bytes"] += max(it.get("size", 0), 0)
    for g, v in by.items():
        print(f"{g:8s} files={v['n']:4d}  {v['bytes']/1e9:7.2f} GB  absent={v['absent']}  host-stopped={v['stopped']}")
    print(f"TOTAL {total/1e9:.2f} GB  {'(plan only)' if a.plan else ''}")
    if a.plan:
        json.dump(items, open(os.path.join(a.root, "raw", "plan_phase1.json"), "w", encoding="utf-8"), indent=1)
    return 1 if stopped_hosts else 0


if __name__ == "__main__":
    sys.exit(main())
