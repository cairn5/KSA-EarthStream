"""EarthStream page baker CLI.

    python tools/baker/bake.py list
    python tools/baker/bake.py bake starbase_noaa2022 [--levels 11-18] [--workers 14] [--force] [--bbox lat0,lat1,lon0,lon1]
    python tools/baker/bake.py bake all
    python tools/baker/bake.py osm-polygons            # regenerate config/naip_override_polygons.json
    python tools/baker/bake.py validate [--workers N]  # orientation + reprojection checks, writes previews
    python tools/baker/bake.py preview <layer>         # contact sheet + level mosaics
    python tools/baker/bake.py info <layer>

Run with D:\\KSAData\\venv\\Scripts\\python.exe.
"""
from __future__ import annotations

import argparse
import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

from esbaker import engine, layers  # noqa: E402

LAYER_ORDER = ["starbase_noaa2022", "starbase_naip2024", "gulf_landsat202507", "night_gibs2016"]


def parse_levels(s: str | None):
    if not s:
        return None
    if "-" in s:
        a, b = s.split("-")
        return list(range(int(a), int(b) + 1))
    return [int(x) for x in s.split(",")]


def cmd_list(args, config):
    for name in config["layers"]:
        layer = layers.load_layer(name, config)
        print(f"{name}: L{layer.min_level}..L{layer.max_level}, {len(layer.sources)} complete source(s)")
        for s in layer.sources[:8]:
            print(f"    {s.name}  {s.width}x{s.height}")
        if len(layer.sources) > 8:
            print(f"    ... {len(layer.sources) - 8} more")


def cmd_bake(args, config):
    names = LAYER_ORDER if args.layers == ["all"] else args.layers
    bbox = tuple(float(v) for v in args.bbox.split(",")) if args.bbox else None
    reports = []
    for name in names:
        layer = layers.load_layer(name, config)
        extra = []
        ref = layer.cfg.get("colour_match_to")
        if ref:
            extra.append(layers.load_layer(ref, config))
        reports.append(engine.bake_layer(layer, args.workers, parse_levels(args.levels), args.force, bbox, extra))
    print(json.dumps(reports, indent=1))


def cmd_osm_polygons(args, config):
    from esbaker import overrides
    path = overrides.write_override_polygons(config["paths"]["osm"])
    print(f"wrote {path}")


def cmd_validate(args, config):
    from esbaker import validate
    ok = validate.run_all(config, args.workers)
    sys.exit(0 if ok else 1)


def cmd_preview(args, config):
    from esbaker import preview
    for name in args.layers:
        for p in preview.layer_previews(layers.load_layer(name, config)):
            print(f"wrote {p}")


def cmd_info(args, config):
    from esbaker import preview
    for name in args.layers:
        print(json.dumps(preview.layer_info(layers.load_layer(name, config)), indent=1))


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--config", default=layers.DEFAULT_CONFIG)
    for k in ("raw", "pyramid", "work", "previews"):
        ap.add_argument(f"--{k}", help=f"override paths.{k} from the config")
    sub = ap.add_subparsers(dest="cmd", required=True)
    sub.add_parser("list")
    b = sub.add_parser("bake")
    b.add_argument("layers", nargs="+")
    b.add_argument("--levels", help="e.g. 11-14 or 12,15")
    b.add_argument("--workers", type=int, default=max(1, (os.cpu_count() or 2) - 2))
    b.add_argument("--force", action="store_true", help="ignore the incremental state and rebake every page")
    b.add_argument("--bbox", help="lat_min,lat_max,lon_min,lon_max: only pages touching this box")
    sub.add_parser("osm-polygons")
    v = sub.add_parser("validate")
    v.add_argument("--workers", type=int, default=max(1, (os.cpu_count() or 2) - 2))
    p = sub.add_parser("preview")
    p.add_argument("layers", nargs="+")
    i = sub.add_parser("info")
    i.add_argument("layers", nargs="+")
    args = ap.parse_args()
    config = layers.load_config(args.config)
    for k in ("raw", "pyramid", "work", "previews"):
        if getattr(args, k):
            config["paths"][k] = getattr(args, k)
    {"list": cmd_list, "bake": cmd_bake, "osm-polygons": cmd_osm_polygons, "validate": cmd_validate,
     "preview": cmd_preview, "info": cmd_info}[args.cmd](args, config)


if __name__ == "__main__":
    main()
