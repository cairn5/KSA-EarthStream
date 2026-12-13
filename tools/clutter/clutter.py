"""EarthStream clutter density masks: bake, calibrate, preview.

    python tools/clutter/clutter.py bake      [--layers a,b] [--pyramid DIR ...]
    python tools/clutter/clutter.py calibrate --layer starbase_naip2024 --reference starbase_noaa2022
    python tools/clutter/clutter.py preview   [--layers a,b] [--pyramid DIR]

All input is local (D:\\KSAData\\raw and the baked pyramid); nothing is fetched.
"""
from __future__ import annotations

import argparse
import os
import sys
import tomllib

import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)

import esclutter  # noqa: E402,F401  (puts tools/baker on sys.path)
from esbaker import layers as bl  # noqa: E402
from esclutter import bake, maskfile, preview, rasters, vegindex  # noqa: E402

CONFIG = os.path.join(HERE, "config", "clutter.toml")


def load_config(path: str = CONFIG) -> dict:
    with open(path, "rb") as f:
        return tomllib.load(f)


def cmd_bake(args, cfg, bcfg):
    names = args.layers.split(",") if args.layers else list(cfg["layers"])
    pyramids = args.pyramid or cfg["paths"]["pyramids"]
    for pyr in pyramids:
        if not os.path.isdir(pyr):
            print(f"skip {pyr}: not a folder")
            continue
        print(f"== {pyr}")
        for name in names:
            if not os.path.isdir(os.path.join(pyr, name)):
                print(f"skip {name}: not in {pyr}")
                continue
            spec = bake.LayerSpec.from_cfg(name, cfg["layers"][name], _scale(bcfg, name))
            bake.bake_layer(spec, bcfg, pyr, cfg["paths"]["work"])
    return 0


def _scale(bcfg, name: str) -> float:
    """Source DN -> reflectance of a layer (the baker's `scale`; 1 for 8-bit aerials)."""
    return float(bcfg["layers"].get(name, {}).get("scale", 1.0))


def _mask_strengths(layer_dir: str, default: float) -> dict:
    """file -> strength from clutter.json (a mask's own strength, e.g. a window's, else the layer's)."""
    import json
    p = os.path.join(layer_dir, "clutter.json")
    if not os.path.isfile(p):
        return {}
    with open(p, encoding="utf-8") as f:
        doc = json.load(f)
    layer = float(doc.get("strength", default))
    return {m["file"]: float(m.get("strength", layer)) for m in doc.get("masks", [])}


def _overview_samples(src, params, factor, lat, lon):
    idx, valid, t = rasters.read_index_overview(src, params, factor)
    col, row = src.lonlat_to_pixel(lon, lat)
    c = np.floor(np.asarray(col) / factor).astype(np.int64)
    r = np.floor(np.asarray(row) / factor).astype(np.int64)
    ok = (c >= 0) & (r >= 0) & (c < idx.shape[1]) & (r < idx.shape[0])
    out = np.full(lat.shape, np.nan, np.float32)
    out[ok] = np.where(valid[r[ok], c[ok]], idx[r[ok], c[ok]], np.nan)
    return out


def cmd_calibrate(args, cfg, bcfg):
    """Quantile-match one aerial's NDVI to a reference aerial's over their overlap (2 m samples)."""
    target = bake.LayerSpec.from_cfg(args.layer, cfg["layers"][args.layer])
    ref = bake.LayerSpec.from_cfg(args.reference, cfg["layers"][args.reference])
    ts = bake.sources_for(args.layer, bcfg)
    rs = bake.sources_for(args.reference, bcfg)
    lat0, lat1, lon0, lon1 = 90, -90, 180, -180
    for s in rs:
        a, b, c, d = s.latlon_bounds()
        lat0, lat1, lon0, lon1 = min(lat0, a), max(lat1, b), min(lon0, c), max(lon1, d)
    rng = np.random.default_rng(5)
    lat = rng.uniform(lat0, lat1, 400_000)
    lon = rng.uniform(lon0, lon1, 400_000)
    t_vals = np.full(lat.shape, np.nan, np.float32)
    r_vals = np.full(lat.shape, np.nan, np.float32)
    for s in ts:
        v = _overview_samples(s, target.params, args.factor_target, lat, lon)
        t_vals = np.where(np.isnan(t_vals), v, t_vals)
    for s in rs:
        v = _overview_samples(s, ref.params, args.factor_reference, lat, lon)
        r_vals = np.where(np.isnan(r_vals), v, r_vals)
    both = ~np.isnan(t_vals) & ~np.isnan(r_vals)
    print(f"{both.sum()} overlap samples")
    tv, rv = t_vals[both], r_vals[both]
    for q0 in (0.05, 0.3, 0.5):
        qs = np.linspace(q0, 0.98, 20)
        g, o = vegindex.quantile_fit(tv, rv, qs)
        print(f"quantiles {q0:.2f}..0.98: gain {g:.4f} offset {o:+.4f}")
    for name, v in ((args.layer, tv), (args.reference, rv)):
        print(name, "pct 5/25/50/75/90/95/99", np.round(np.percentile(v, [5, 25, 50, 75, 90, 95, 99]), 3))
    return 0


def cmd_preview(args, cfg, bcfg):
    names = args.layers.split(",") if args.layers else list(cfg["layers"])
    pyr = (args.pyramid or cfg["paths"]["pyramids"])[0]
    out_dir = cfg["paths"]["previews"]
    tag = os.path.basename(os.path.normpath(pyr))
    for name in names:
        layer_dir = os.path.join(pyr, name)
        for fn in sorted(os.listdir(layer_dir)):
            if not fn.endswith(".esmk"):
                continue
            m = maskfile.read_mask(os.path.join(layer_dir, fn))
            pack = os.path.join(layer_dir, f"f{m.face}", f"L{m.level}.pack")
            out = os.path.join(out_dir, f"{tag}_{name}_{os.path.splitext(fn)[0]}.jpg")
            strength = float(cfg["layers"].get(name, {}).get("strength", 1.0))
            strength = _mask_strengths(layer_dir, strength).get(fn, strength)
            preview.render(m, pack, out, max_side=args.max_side, strength=strength)
            print(out)
    return 0


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)
    b = sub.add_parser("bake")
    b.add_argument("--layers")
    b.add_argument("--pyramid", action="append")
    c = sub.add_parser("calibrate")
    c.add_argument("--layer", required=True)
    c.add_argument("--reference", required=True)
    c.add_argument("--factor-target", type=int, default=3)
    c.add_argument("--factor-reference", type=int, default=8)
    p = sub.add_parser("preview")
    p.add_argument("--layers")
    p.add_argument("--pyramid", action="append")
    p.add_argument("--max-side", type=int, default=1200)
    args = ap.parse_args(argv)
    cfg = load_config()
    bcfg = bl.load_config()
    return {"bake": cmd_bake, "calibrate": cmd_calibrate, "preview": cmd_preview}[args.cmd](args, cfg, bcfg)


if __name__ == "__main__":
    sys.exit(main())
