"""EarthStream height-layer baker (design 09, section 3).

    python tools/baker/bake_heights.py prepare [--stages far,ndwi,fine,coarse,cudem,flatten,sea] [--workers N]
    python tools/baker/bake_heights.py bake [--levels 5-15] [--workers N]
    python tools/baker/bake_heights.py validate        # stock false land, level residual, determinism, gutters
    python tools/baker/bake_heights.py preview         # hillshade + water mask under paths.previews
    python tools/baker/bake_heights.py info

`prepare` builds the ground stack under paths.work (lidar, GLO-30, aerial NDWI, water outline); `bake` writes
D:/KSAData/pyramid_h1/starbase_heights/{layer.json, coverage.json, f<face>/L<level>.pack}. Nothing is downloaded.
Run with D:\\KSAData\\venv\\Scripts\\python.exe.
"""
from __future__ import annotations

import argparse
import json
import os
import sys
import time
from concurrent.futures import ProcessPoolExecutor
from datetime import datetime, timezone

import numpy as np

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

from esbaker import BUILDER_VERSION, fields, heightbuild, heights, pack  # noqa: E402
from esbaker.engine import coverage_rects  # noqa: E402
from esbaker.heightbuild import log  # noqa: E402
from esbaker.pages import GUTTER, PAGE_SIZE, PAYLOAD, Page  # noqa: E402

DEFAULT_CONFIG = os.path.join(os.path.dirname(os.path.abspath(__file__)), "config", "heights_starbase.toml")
PAGES_PER_TASK = 4
_MAKER = None


def parse_levels(s, cfg):
    if not s:
        return list(range(cfg["layer"]["min_level"], cfg["layer"]["max_level"] + 1))
    if "-" in s:
        a, b = s.split("-")
        return list(range(int(a), int(b) + 1))
    return [int(x) for x in s.split(",")]


def make_maker(cfg) -> heights.HeightPageMaker:
    sea = fields.GroundField.load(os.path.join(cfg["paths"]["work"], "offshore.npz"))
    return heights.HeightPageMaker(heights.GroundStack(heightbuild.stack_dir(cfg)), heights.CoveragePlan(cfg, sea))


def out_dir(cfg) -> str:
    return os.path.join(cfg["paths"]["pyramid"], cfg["layer"]["name"])


# ---- planning ------------------------------------------------------------------------------------------

def _pages_at(level: int, lat, lon, margin: int = 0):
    from esbaker import cubemap, pages
    f, u, v = cubemap.latlon_to_face_uv(lat, lon)
    x, y = pages.page_of_uv(level, u, v)
    out = set()
    n = 1 << level
    for face, px, py in set(zip(f.tolist(), x.tolist(), y.tolist())):
        for dx in range(-margin, margin + 1):
            for dy in range(-margin, margin + 1):
                if 0 <= px + dx < n and 0 <= py + dy < n:
                    out.add(Page(int(face), level, px + dx, py + dy))
    return out


def plan_pages(cfg, levels) -> list[Page]:
    """Levels up to 11: every page touching the region. Above 11: pages where the lidar feather weight is above 0,
    plus one page beyond (design 3.3)."""
    r = cfg["region"]
    meta = json.load(open(heightbuild._p(cfg, "stack.json")))
    plan = []
    la = np.linspace(r["lat_min"] - 0.05, r["lat_max"] + 0.05, 420)
    lo = np.linspace(r["lon_min"] - 0.05, r["lon_max"] + 0.05, 230)
    lon_g, lat_g = np.meshgrid(lo, la)
    w8 = np.load(heightbuild._p(cfg, "fine_w8.npy"))
    rr, cc = np.nonzero(w8 > 0)
    fg = meta["fine"]
    x = fg["x0"] + (cc + 0.5) * 8.0
    y = fg["y0"] - (rr + 0.5) * 8.0
    flon, flat = heights.ground_georef().inverse(x, y)
    for L in levels:
        if L <= 11:
            plan += sorted(_pages_at(L, lat_g.ravel(), lon_g.ravel(), margin=1))
        else:
            plan += sorted(_pages_at(L, flat, flon, margin=1))
    return plan


# ---- bake ------------------------------------------------------------------------------------------------

def _init(cfg):
    global _MAKER
    _MAKER = make_maker(cfg)


def _job(keys):
    out = []
    for key in keys:
        t0 = time.perf_counter()
        rgba = _MAKER.rgba(Page.from_key(key))
        if rgba is None:
            out.append((key, None, 0, time.perf_counter() - t0))
        else:
            blob, flags = pack.encode_page(rgba)
            out.append((key, blob, flags, time.perf_counter() - t0))
    return out


def cmd_bake(args, cfg):
    levels = parse_levels(args.levels, cfg)
    t0 = time.time()
    plan = plan_pages(cfg, levels)
    log(f"{len(plan)} candidate pages over levels {levels[0]}..{levels[-1]}")
    plan.sort(key=lambda p: (-p.level, p.key))
    keys = [p.key for p in plan]
    jobs = [keys[i:i + PAGES_PER_TASK] for i in range(0, len(keys), PAGES_PER_TASK)]
    blobs, empty, cpu, done = {}, 0, 0.0, 0
    with ProcessPoolExecutor(max_workers=args.workers, initializer=_init, initargs=(cfg,)) as ex:
        for res in ex.map(_job, jobs, chunksize=1):
            for key, blob, flags, dt in res:
                done += 1
                cpu += dt
                if blob is None:
                    empty += 1
                else:
                    blobs[key] = (blob, flags)
            if done % 400 < PAGES_PER_TASK:
                log(f"  {done}/{len(keys)} pages, {len(blobs)} kept")
    t1 = time.time()
    root = out_dir(cfg)
    by_pack = {}
    for k in blobs:
        p = Page.from_key(k)
        by_pack.setdefault((p.face, p.level), []).append(k)
    # A re-run with a level subset keeps the other levels' packs.
    levels_set = set(levels)
    stats = {}
    for (face, L), ks in sorted(by_pack.items()):
        items = [(k, len(blobs[k][0]), blobs[k][1]) for k in ks]
        size = pack.write_pack(os.path.join(root, f"f{face}", f"L{L}.pack"), items, lambda k: blobs[k])
        s = stats.setdefault(L, {"pages": 0, "constant": 0, "bytes": 0})
        s["pages"] += len(ks)
        s["constant"] += sum(1 for _, _, fl in items if fl & pack.FLAG_CONSTANT)
        s["bytes"] += size
    for face in range(6):
        for L in levels_set:
            path = os.path.join(root, f"f{face}", f"L{L}.pack")
            if os.path.exists(path) and (face, L) not in by_pack:
                os.remove(path)
    all_keys = _present_keys(root)
    with open(os.path.join(root, "coverage.json"), "w") as f:
        json.dump(coverage_rects(all_keys), f, indent=0)
    write_layer_json(cfg, root, all_keys)
    total = sum(s["bytes"] for s in stats.values())
    report = {"candidates": len(keys), "kept": len(blobs), "empty": empty, "bytes": total,
              "seconds": {"pages": round(t1 - t0, 1), "pack": round(time.time() - t1, 1),
                          "cpu_per_page_ms": round(1000 * cpu / max(done, 1), 1)}, "levels": stats}
    os.makedirs(cfg["paths"]["work"], exist_ok=True)
    with open(os.path.join(cfg["paths"]["work"], "last_bake_report.json"), "w") as f:
        json.dump(report, f, indent=1)
    log(f"{len(blobs)} pages, {total / 1e6:.1f} MB in {time.time() - t0:.0f} s")
    print(json.dumps(report, indent=1))


def _present_keys(root):
    keys = []
    for face in range(6):
        d = os.path.join(root, f"f{face}")
        if os.path.isdir(d):
            for fn in sorted(os.listdir(d)):
                if fn.endswith(".pack"):
                    with pack.PackReader(os.path.join(d, fn)) as r:
                        keys.extend(r.keys())
    return keys


def write_layer_json(cfg, root, keys):
    counts, levels = {}, set()
    for k in keys:
        p = Page.from_key(k)
        counts[str(p.level)] = counts.get(str(p.level), 0) + 1
        levels.add(p.level)
    lay = cfg["layer"]
    meta = {
        "name": lay["name"], "kind": "height", "format": "rgba8-deflate", "pageSize": PAGE_SIZE, "gutter": GUTTER,
        "minLevel": lay["min_level"], "maxLevel": lay["max_level"], "priority": lay["priority"],
        "heightCoding": {"name": "h22c10", "stepM": 0.005, "zeroCode": 2200000},
        "verticalDatum": {"source": cfg["datum"]["source"], "offsetM": cfg["datum"]["offset_m"]},
        "seaBand": {"waterMaxM": -0.3, "landMinM": 0.15},
        "sources": ["USGS 3DEP 1 m lidar DEM (5 tiles, Lower Rio Grande)", "Copernicus GLO-30",
                    "NOAA 2022-23 RGBN orthoimagery (NDWI waterline)", "OpenStreetMap coastline and Rio Grande (sea outline, river kind)",
                    "synthetic water depths (no bathymetry)"],
        "attribution": lay["attribution"], "licence": lay["licence"],
        "built": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"), "builderVersion": BUILDER_VERSION,
        "region": cfg["region"], "coverageBounds": "inclusive",
        "pageCounts": counts, "presentLevels": sorted(levels),
        "datum": "lat/lon from WGS84 (EPSG:4326); ground grid EPSG:26914 after the ITRF2014 to NAD83(2011) shift of the imagery",
    }
    with open(os.path.join(root, "layer.json"), "w") as f:
        json.dump(meta, f, indent=2)


# ---- commands ----------------------------------------------------------------------------------------------

def cmd_prepare(args, cfg):
    stages = args.stages.split(",") if args.stages else ["far", "ndwi", "fine", "coarse", "cudem", "flatten", "sea"]
    heightbuild.build_all(cfg, os.path.abspath(args.config), args.workers, stages)


def cmd_validate(args, cfg):
    from esbaker import heightcheck
    ok = heightcheck.run_all(cfg, args.workers)
    sys.exit(0 if ok else 1)


def cmd_preview(args, cfg):
    from esbaker import heightcheck
    for p in heightcheck.previews(cfg):
        print(f"wrote {p}")


def cmd_info(args, cfg):
    root = out_dir(cfg)
    out = {}
    for L in range(cfg["layer"]["min_level"], cfg["layer"]["max_level"] + 1):
        n = b = 0
        for face in range(6):
            p = os.path.join(root, f"f{face}", f"L{L}.pack")
            if os.path.exists(p):
                b += os.path.getsize(p)
                with pack.PackReader(p) as r:
                    n += len(r.entries)
        out[L] = {"pages": n, "bytes": b}
    print(json.dumps(out, indent=1))


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--config", default=DEFAULT_CONFIG)
    for k in ("pyramid", "work"):
        ap.add_argument(f"--{k}")
    sub = ap.add_subparsers(dest="cmd", required=True)
    w = max(1, (os.cpu_count() or 2) - 2)
    p = sub.add_parser("prepare")
    p.add_argument("--stages")
    p.add_argument("--workers", type=int, default=min(w, 8))
    b = sub.add_parser("bake")
    b.add_argument("--levels")
    b.add_argument("--workers", type=int, default=w)
    v = sub.add_parser("validate")
    v.add_argument("--workers", type=int, default=w)
    sub.add_parser("preview")
    sub.add_parser("info")
    args = ap.parse_args()
    cfg = heightbuild.load_cfg(args.config)
    for k in ("pyramid", "work"):
        if getattr(args, k):
            cfg["paths"][k] = getattr(args, k)
    cfg["_path"] = os.path.abspath(args.config)
    {"prepare": cmd_prepare, "bake": cmd_bake, "validate": cmd_validate, "preview": cmd_preview, "info": cmd_info}[args.cmd](args, cfg)


if __name__ == "__main__":
    main()
