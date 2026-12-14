"""Fetch the whole-world base imagery: Sentinel-2 L2A 120 m Mosaic (AWS Registry of Open Data).

Source: s3://sentinel-s2-l2a-mosaic-120 (public, no sign-in), CC-BY 4.0, Sinergise / Sentinel Hub,
"contains modified Copernicus Sentinel data 2020". One COG per band per UTM grid-zone tile (6 x 8 deg),
uint16 reflectance x 10000, nodata 0, 120 m, with overviews.

Each tile's B04/B03/B02 are downloaded, checked against the listed size, merged into one 3-band uint16
GeoTIFF (zstd + predictor, lossless, no overviews: about 73% of the source) and the downloads deleted.
Northern tiles (latitude bands N-X) come from a July period, southern ones (C-M) from a January period,
so each hemisphere is in leaf.

One attempt per file: a failure is logged and the tile left for the next run (re-running resumes).
Stops on a run of failures, or when the drive's free space drops under the floor.

  D:\\KSAData\\venv\\Scripts\\python.exe -I tools\\data\\fetch_world_s2.py [--out DIR] [--workers 4] [--plan]
"""
from __future__ import annotations

import argparse
import concurrent.futures as cf
import json
import re
import shutil
import threading
import time
import urllib.parse
import urllib.request
from pathlib import Path

BUCKET = "https://sentinel-s2-l2a-mosaic-120.s3.amazonaws.com"
UA = {"User-Agent": "earthstream-fetch/0.1"}
NORTH_PERIOD = "2020/7/12"
SOUTH_PERIOD = "2020/1/11"
BANDS = ("B04", "B03", "B02")     # red, green, blue
SOUTH_BANDS = "CDEFGHJKLM"        # MGRS latitude bands south of the equator
FAIL_RUN_LIMIT = 12
FREE_FLOOR_GB = 25.0

_lock = threading.Lock()
_fail_run = 0
_stop = threading.Event()


def http(url: str, timeout: float = 180.0) -> bytes:
    return urllib.request.urlopen(urllib.request.Request(url, headers=UA), timeout=timeout).read()


def list_period(period: str) -> dict[str, dict[str, int]]:
    """{tile: {band: size}} for one 10-day period."""
    out: dict[str, dict[str, int]] = {}
    token = None
    while True:
        url = f"{BUCKET}/?list-type=2&prefix={period}/"
        if token:
            url += "&continuation-token=" + urllib.parse.quote(token, safe="")
        xml = http(url).decode("utf-8", "replace")
        for key, size in re.findall(r"<Key>([^<]+)</Key>.*?<Size>(\d+)</Size>", xml):
            parts = key.split("/")
            if len(parts) == 5 and parts[4].endswith(".tif"):
                out.setdefault(parts[3], {})[parts[4][:-4]] = int(size)
        m = re.search(r"<NextContinuationToken>([^<]+)<", xml)
        if not m:
            return out
        token = m.group(1)


def log(path: Path, msg: str) -> None:
    line = time.strftime("%H:%M:%S ") + msg
    with _lock:
        print(line, flush=True)
        with open(path, "a", encoding="utf-8") as f:
            f.write(line + "\n")


def fetch_tile(tile: str, period: str, sizes: dict[str, int], out: Path, logp: Path) -> str:
    global _fail_run
    import numpy as np
    import rasterio

    dst = out / f"{tile}.tif"
    if dst.exists():
        return "have"
    if _stop.is_set():
        return "skipped"
    if shutil.disk_usage(out).free / 1e9 < FREE_FLOOR_GB:
        _stop.set()
        log(logp, f"STOP free space under {FREE_FLOOR_GB} GB")
        return "skipped"
    tmp = out / "_tmp" / tile
    tmp.mkdir(parents=True, exist_ok=True)
    try:
        arrays = []
        profile = None
        for band in BANDS:
            data = http(f"{BUCKET}/{period}/{tile}/{band}.tif")
            if len(data) != sizes[band]:
                raise IOError(f"{band}: {len(data)} bytes, listed {sizes[band]}")
            p = tmp / f"{band}.tif"
            p.write_bytes(data)
            with rasterio.open(p) as src:
                arrays.append(src.read(1))
                profile = profile or src.profile
        a = np.stack(arrays)
        if not a.any():
            (out / f"{tile}.empty").write_text(period)
            status = "empty"
        else:
            profile.update(count=3, dtype="uint16", nodata=0, compress="zstd", zstd_level=15, predictor=2,
                           tiled=True, blockxsize=512, blockysize=512, interleave="pixel", driver="GTiff")
            part = out / f"{tile}.tif.part"
            with rasterio.open(part, "w", **profile) as o:
                o.write(a)
                o.update_tags(source=f"s3://sentinel-s2-l2a-mosaic-120/{period}/{tile}", bands="B04,B03,B02",
                              licence="CC-BY-4.0", scale="reflectance x 10000")
            part.replace(dst)
            status = f"ok {dst.stat().st_size / 1e6:.0f} MB"
        with _lock:
            _fail_run = 0
        return status
    except Exception as e:  # one attempt per file; the next run picks the tile up again
        with _lock:
            _fail_run += 1
            if _fail_run >= FAIL_RUN_LIMIT:
                _stop.set()
        return f"FAILED {type(e).__name__}: {str(e)[:120]}"
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", default="D:/KSAData/raw/global/s2_mosaic120_2020")
    ap.add_argument("--workers", type=int, default=4)
    ap.add_argument("--plan", action="store_true", help="list and size the job, download nothing")
    args = ap.parse_args()
    out = Path(args.out)
    out.mkdir(parents=True, exist_ok=True)
    logp = out / "fetch.log"

    north, south = list_period(NORTH_PERIOD), list_period(SOUTH_PERIOD)
    jobs = []
    for tile in sorted(set(north) | set(south)):
        is_south = tile[-1] in SOUTH_BANDS
        for period, listing in ((SOUTH_PERIOD, south), (NORTH_PERIOD, north)) if is_south else ((NORTH_PERIOD, north), (SOUTH_PERIOD, south)):
            if tile in listing and all(b in listing[tile] for b in BANDS):
                jobs.append((tile, period, listing[tile]))
                break
    todo = [j for j in jobs if not (out / f"{j[0]}.tif").exists() and not (out / f"{j[0]}.empty").exists()]
    total = sum(sum(j[2][b] for b in BANDS) for j in todo)
    log(logp, f"plan: {len(jobs)} tiles, {len(todo)} to fetch, {total / 1e9:.1f} GB to download, "
              f"{shutil.disk_usage(out).free / 1e9:.0f} GB free")
    (out / "SOURCE.json").write_text(json.dumps({
        "dataset": "Sentinel-2 L2A 120m Mosaic", "bucket": "s3://sentinel-s2-l2a-mosaic-120",
        "licence": "CC-BY-4.0", "attribution": "Sinergise / Sentinel Hub; contains modified Copernicus Sentinel data 2020",
        "north_period": NORTH_PERIOD, "south_period": SOUTH_PERIOD, "bands": list(BANDS),
        "stored_as": "3-band uint16 GeoTIFF (red, green, blue), reflectance x 10000, nodata 0, zstd lossless"}, indent=1))
    if args.plan:
        return 0

    done = 0
    t0 = time.time()
    got = 0
    with cf.ThreadPoolExecutor(args.workers) as pool:
        futs = {pool.submit(fetch_tile, t, p, s, out, logp): (t, s) for t, p, s in todo}
        for fut in cf.as_completed(futs):
            tile, sizes = futs[fut]
            status = fut.result()
            done += 1
            if status.startswith(("ok", "empty")):
                got += sum(sizes[b] for b in BANDS)
            if status != "skipped":
                rate = got / 1e6 / max(time.time() - t0, 1)
                log(logp, f"{done}/{len(todo)} {tile} {status} | {got / 1e9:.1f} of {total / 1e9:.1f} GB, {rate:.1f} MB/s")
    log(logp, "DONE" if not _stop.is_set() else "STOPPED early (see above); re-run to resume")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
