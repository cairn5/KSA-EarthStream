"""Python twin of the C# on-demand page bake (design 10 section 10.4): render one page, or compare two pages.

    python tools/baker/twin_page.py render worldcover f3/L12/1790_1041 --map tests/EarthStream.Bake.Tests/Fixtures/bake/bake_fixtures.json --out page.png
    python tools/baker/twin_page.py render s2mosaic f3/L8/111_65 --live --out page.npy
    python tools/baker/twin_page.py render cog f3/L16/28654_16662 --path D:/KSAData/raw/imagery/noaa_14632/2022_684000e_2877000n_orthomosaic.tif \\
        --epsg 6343 --shift itrf2014_to_nad83_2011 --epoch 2023 --encoding srgb8 --out noaa.espg
    python tools/baker/twin_page.py compare a.espg b.espg --png side_by_side.png

--map takes a URL -> file mapping (a JSON object, or the "files" of bake_fixtures.json, paths relative to it);
unmapped URLs count as missing (404). --live reads the real buckets through GDAL /vsicurl/.
Outputs by extension: .npy (uint8 256x256x4), .png (RGBA), .espg (rgba8-deflate blob, esbaker.pack.encode_page).
Run with D:\\KSAData\\venv\\Scripts\\python.exe -I.
"""
from __future__ import annotations

import argparse
import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import numpy as np  # noqa: E402

from esbaker import pack, twin  # noqa: E402


def load_page(path: str) -> np.ndarray:
    if path.endswith(".npy"):
        return np.load(path)
    if path.endswith(".png"):
        from PIL import Image
        return np.asarray(Image.open(path).convert("RGBA"))
    with open(path, "rb") as f:
        blob = f.read()
    return pack.decode_page(blob, pack.FLAG_CONSTANT if len(blob) == 4 else 0)


def save_page(path: str, rgba: np.ndarray):
    if path.endswith(".npy"):
        np.save(path, rgba)
    elif path.endswith(".png"):
        twin.save_png(path, rgba)
    else:
        blob, _ = pack.encode_page(rgba)
        with open(path, "wb") as f:
            f.write(blob)


def diff_stats(a: np.ndarray, b: np.ndarray) -> dict:
    d = np.abs(a.astype(np.int16) - b.astype(np.int16))
    return {"max": d.reshape(-1, 4).max(axis=0).tolist(), "mean": d.reshape(-1, 4).mean(axis=0).round(4).tolist(),
            "frac_over_2": float((d > 2).any(axis=-1).mean())}


def side_by_side(a: np.ndarray, b: np.ndarray, gain: int = 8) -> np.ndarray:
    """[a | b | |a - b| x gain] on a checkerboard (so alpha shows), 256 px each."""
    def over_checker(p):
        yy, xx = np.mgrid[0:p.shape[0], 0:p.shape[1]]
        bg = np.where(((yy // 16 + xx // 16) % 2)[..., None] == 0, 200, 150).astype(np.float32)
        al = p[..., 3:4].astype(np.float32) / 255.0
        return (p[..., :3] * al + bg * (1 - al)).astype(np.uint8)
    d = np.clip(np.abs(a.astype(np.int16) - b.astype(np.int16))[..., :3].max(axis=-1) * gain, 0, 255).astype(np.uint8)
    gap = np.full((a.shape[0], 4, 3), 255, np.uint8)
    out = np.concatenate([over_checker(a), gap, over_checker(b), gap, np.repeat(d[..., None], 3, axis=-1)], axis=1)
    return np.concatenate([out, np.full(out.shape[:2] + (1,), 255, np.uint8)], axis=-1)


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sp = ap.add_subparsers(dest="cmd", required=True)
    r = sp.add_parser("render")
    r.add_argument("source", choices=["worldcover", "s2mosaic", "cog"])
    r.add_argument("key", help="f3/L12/1790_1041, 3/12/1790/1041 or 3,12,1790,1041")
    r.add_argument("--map", help="JSON URL -> file mapping, or bake_fixtures.json")
    r.add_argument("--live", action="store_true", help="read the real buckets (network)")
    r.add_argument("--out", required=True)
    r.add_argument("--no-tone", action="store_true", help="reflectance sources: skip the tone (linear reflectance x 1)")
    r.add_argument("--path", help="cog: the file")
    r.add_argument("--epsg", type=int)
    r.add_argument("--shift", default="none")
    r.add_argument("--epoch", type=float)
    r.add_argument("--bands", default="1,2,3")
    r.add_argument("--encoding", default="srgb8", choices=["srgb8", "reflectance"])
    r.add_argument("--scale", type=float, default=twin.REFLECTANCE_SCALE)
    r.add_argument("--nodata", type=float)
    c = sp.add_parser("compare")
    c.add_argument("a")
    c.add_argument("b")
    c.add_argument("--png")
    args = ap.parse_args(argv)

    if args.cmd == "compare":
        a, b = load_page(args.a), load_page(args.b)
        print(json.dumps(diff_stats(a, b)))
        if args.png:
            twin.save_png(args.png, side_by_side(a, b))
        return 0

    page = twin.parse_key(args.key)
    tone = None if args.no_tone else twin.DEFAULT_TONE
    if args.source == "cog":
        if not args.path:
            ap.error("cog needs --path")
        rasters = [twin.CogRaster(args.path, [args.path], tuple(int(b) for b in args.bands.split(",")), args.encoding,
                                  args.scale, args.nodata, epsg=args.epsg, datum_shift=args.shift, datum_epoch=args.epoch)]
        if args.encoding == "srgb8":
            tone = None
    else:
        if args.live:
            import rasterio
            rasterio.Env(GDAL_DISABLE_READDIR_ON_OPEN="EMPTY_DIR", CPL_VSIL_CURL_ALLOWED_EXTENSIONS=".tif").__enter__()
            opener = twin.live_opener
        elif args.map:
            with open(args.map) as f:
                m = json.load(f)
            m = m.get("files", m)
            base = os.path.dirname(os.path.abspath(args.map))
            opener = twin.map_opener({u: os.path.join(base, p) for u, p in m.items()})
        else:
            ap.error("give --map or --live")
        rasters = (twin.worldcover_rasters if args.source == "worldcover" else twin.mosaic_rasters)(page, opener)
    rgba, plans = twin.render(page, rasters, tone)
    for name, pl in plans:
        print(f"{name}: {pl}")
    if rgba is None:
        print(f"{page}: no data")
        return 1
    save_page(args.out, rgba)
    print(f"{page}: wrote {args.out}, alpha > 0 on {np.mean(rgba[..., 3] > 0):.1%}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
