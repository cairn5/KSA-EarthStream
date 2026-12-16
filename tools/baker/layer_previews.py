"""Stitch the on-demand layer previews (section 10.7b) written by the C# opt-in test LayerLiveTests.LayerPreviews.

    python tools/baker/layer_previews.py [D:/KSAData/previews/bake10_7b/raw] [--only NAME]

Each area folder holds top_<x>_<y>.rgba (the layer's page), under_<x>_<y>.rgba (Sentinel-2 under it: the same page for
the Sentinel-2 areas, the L12 ancestor resampled for the aerial ones) and manifest.json. Output, one PNG per area in the
parent folder: [composite over the stock colour map | the layer's alpha], where the composite is
top over under over stock Earth_Diffuse (mip 0, ~2.4 km), in linear light, as the game would layer them (without
lighting, the ocean sphere or stock detail).
"""
from __future__ import annotations

import argparse
import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import numpy as np  # noqa: E402

from esbaker import colour, cubemap  # noqa: E402
from esbaker.stock import StockMap  # noqa: E402

PAY = 240
G = 8


def load(path):
    a = np.fromfile(path, np.uint8)
    return a.reshape(256, 256, 4)


def stitch(area_dir: str, stock: StockMap):
    with open(os.path.join(area_dir, "manifest.json")) as f:
        m = json.load(f)
    pages = m["pages"]
    xs = sorted({p["x"] for p in pages})
    ys = sorted({p["y"] for p in pages})
    W, H = len(xs) * PAY, len(ys) * PAY
    top = np.zeros((H, W, 4), np.uint8)
    under = np.zeros((H, W, 4), np.uint8)
    for p in pages:
        ox, oy = (p["x"] - xs[0]) * PAY, (p["y"] - ys[0]) * PAY
        for name, arr in (("top", top), ("under", under)):
            fp = os.path.join(area_dir, f"{name}_{p['x']}_{p['y']}.rgba")
            if os.path.exists(fp):
                arr[oy:oy + PAY, ox:ox + PAY] = load(fp)[G:G + PAY, G:G + PAY]
    face, level = pages[0]["face"], pages[0]["level"]
    n = 1 << level
    u = (xs[0] + (np.arange(W) + 0.5) / PAY) / n
    v = (ys[0] + (np.arange(H) + 0.5) / PAY) / n
    uu, vv = np.meshgrid(u, v)
    lat, lon = cubemap.face_uv_to_latlon(face, uu.ravel(), vv.ravel())
    st = stock.sample_linear(lat, lon).reshape(H, W, 3)
    lin = colour.SRGB8_TO_LINEAR
    ct, at = lin[top[..., :3]], top[..., 3:4] / 255.0
    cu, au = lin[under[..., :3]], under[..., 3:4] / 255.0
    comp = st * (1 - au) + cu * au
    comp = comp * (1 - at) + ct * at
    out = (colour.linear_to_srgb(comp) * 255 + 0.5).astype(np.uint8)
    alpha = np.repeat(top[..., 3:4], 3, axis=2)
    sheet = np.concatenate([out, np.zeros((H, 8, 3), np.uint8), alpha], axis=1)
    from PIL import Image
    path = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(area_dir))), f"{m['Name']}.png")
    Image.fromarray(sheet).save(path)
    print(f"{path}: {W}x{H}, top alpha>0 {np.mean(top[..., 3] > 0):.2f}, {m.get('gain', '')}")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("root", nargs="?", default="D:/KSAData/previews/bake10_7b/raw")
    ap.add_argument("--only", default="")
    args = ap.parse_args()
    stock = StockMap("D:/KSAData/work/baker", 0)
    for d in sorted(os.listdir(args.root)):
        p = os.path.join(args.root, d)
        if os.path.isdir(p) and args.only in d and os.path.exists(os.path.join(p, "manifest.json")):
            stitch(p, stock)


if __name__ == "__main__":
    main()
