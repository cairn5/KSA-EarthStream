"""EarthStream page baker CLI.

    python tools/baker/bake.py list
    python tools/baker/bake.py bake starbase_noaa2022 [--levels 11-18] [--workers 14] [--force] [--bbox lat0,lat1,lon0,lon1]
    python tools/baker/bake.py bake all
    python tools/baker/bake.py --config tools/baker/config/layers_h1.toml bake all --dry-run   # heights release: sea kept, into pyramid_h1
    python tools/baker/bake.py osm-polygons            # regenerate config/naip_override_polygons.json
    python tools/baker/bake.py sea-polygons            # regenerate config/sea_polygons.json from OSM coastline
    python tools/baker/bake.py stock                   # dump Earth_Diffuse mips via the game's Ktx.dll (read only)
    python tools/baker/bake.py fields <layer>|all      # footprint-edge and open-sea distance fields
    python tools/baker/bake.py fit                     # colour fits: Landsat<-stock, NAIP<-NOAA, Landsat<-aerials,
                                                       # then the open-sea fill colour field
    python tools/baker/bake.py seamcheck [--pyramid-old DIR]  # offline runtime composite renders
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
        if args.dry_run:
            reports.append(engine.dry_run_layer(layer, args.workers, parse_levels(args.levels), bbox))
            continue
        reports.append(engine.bake_layer(layer, args.workers, parse_levels(args.levels), args.force, bbox))
    print(json.dumps(reports, indent=1))


def cmd_sea_polygons(args, config):
    from esbaker import water
    print(f"wrote {water.write_sea_polygons(config['paths']['osm'])}")


def cmd_stock(args, config):
    from esbaker import stock
    for p in stock.dump(config["paths"]["work"]):
        print(f"wrote {p}")


def cmd_fields(args, config):
    import os
    from esbaker import coverage, water
    names = ["starbase_noaa2022", "starbase_naip2024", "gulf_landsat202507"] if args.layers == ["all"] else args.layers
    prev = os.path.join(config["paths"]["previews"], "..", "blend")
    for name in names:
        layer = layers.load_layer(name, config, with_fields=False)
        if float(layer.cfg.get("feather_m", 0)) > 0:
            f = coverage.build_edge_field(layer)
            f.save(os.path.join(layer.fields_dir, "edge.npz"))
            engine.log(f"{name}: edge field {f.shape} {f.meta}")
        if layer.cfg.get("water_cut", "none") != "none":
            f = water.build_shore_field(layer, preview_dir=os.path.normpath(prev))
            f.save(os.path.join(layer.fields_dir, "shore.npz"))
            engine.log(f"{name}: shore field {f.shape} {f.meta}")


def cmd_fit(args, config):
    import os
    from esbaker import colourfit
    prev = os.path.normpath(os.path.join(config["paths"]["previews"], "..", "blend"))
    print(json.dumps(colourfit.run_all(config, config["paths"]["work"], prev), indent=1, default=str))


def cmd_seamcheck(args, config):
    from esbaker import seamcheck
    for p in seamcheck.run(config, args.pyramid_old, args.out):
        print(f"wrote {p}")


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
    b.add_argument("--dry-run", action="store_true", help="plan only: pages, missing inputs, time and size estimate; writes nothing")
    sub.add_parser("osm-polygons")
    sub.add_parser("sea-polygons")
    sub.add_parser("stock")
    fl = sub.add_parser("fields")
    fl.add_argument("layers", nargs="+")
    sub.add_parser("fit")
    sc = sub.add_parser("seamcheck")
    sc.add_argument("--pyramid-old", default="D:/KSAData/pyramid", help="pyramid to compare against")
    sc.add_argument("--out", default="D:/KSAData/previews/blend")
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
     "preview": cmd_preview, "info": cmd_info, "sea-polygons": cmd_sea_polygons, "stock": cmd_stock,
     "fields": cmd_fields, "fit": cmd_fit, "seamcheck": cmd_seamcheck}[args.cmd](args, config)


if __name__ == "__main__":
    main()
