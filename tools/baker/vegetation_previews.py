"""Previews of the on-demand tree mask (ondemand_vegetation, L13) over imagery, for review.

    python -I tools/baker/vegetation_previews.py --veg-cache D:/KSAData/work/vegetation_cache --imagery-cache D:/KSAData/cache \
        --out D:/KSAData/previews/vegetation

Reads baked pages straight from page caches (read only; the game may hold the imagery cache's lock, which only guards
writers): the tree mask from --veg-cache (baked by `prefetch area --layers vegetation`), the imagery from
--imagery-cache (ondemand_aerial at L14 where cached, else ondemand_s2 L12 resampled). For each site writes
<site>.png: [imagery | imagery with the mask: green = stock trees kept (the shipped Tree policy under the canopy map,
cap 1, ramp smoothstep(0.15, 0.5, density)), red = removed, grey = no mask coverage (stock)], at L14 resolution
(~1.6 m a pixel), plus a cross at the pad.
"""
from __future__ import annotations

import argparse
import os
import sys
import zlib

import numpy as np

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from esbaker import cubemap  # noqa: E402

PAY, G = 240, 8
SITES = {
    "lc39a": (28.6083, -80.6041),
    "slc4e": (34.6321, -120.6106),
    "starbase": (25.9972, -97.1566),
}


def read_page(root: str, layer: str, face: int, level: int, x: int, y: int):
    path = os.path.join(root, "pages", layer, f"f{face}", f"L{level}", str(y), f"{x}.espg")
    if not os.path.exists(path):
        return None
    with open(path, "rb") as f:
        data = f.read()
    if data[:4] != b"ESPG":
        return None
    blob = data[28:]
    if len(blob) == 4:
        return np.broadcast_to(np.frombuffer(blob, np.uint8), (256, 256, 4)).copy()
    return np.frombuffer(zlib.decompress(blob), np.uint8).reshape(256, 256, 4)


def payload(p):
    return p[G:G + PAY, G:G + PAY]


def smoothstep(e0, e1, x):
    t = np.clip((x - e0) / (e1 - e0), 0, 1)
    return t * t * (3 - 2 * t)


def site_preview(name, lat, lon, veg_root, img_root, pages, out_dir):
    from PIL import Image, ImageDraw

    face, u, v = cubemap.latlon_to_face_uv(lat, lon)
    face = int(face)
    n13 = 1 << 13
    cx, cy = float(u) * n13, float(v) * n13
    x0, y0 = int(np.floor(cx - pages / 2 + 0.5)), int(np.floor(cy - pages / 2 + 0.5))
    W = pages * PAY * 2  # L14 resolution
    img = np.zeros((W, W, 3), np.float32)
    have_img = np.zeros((W, W), bool)
    dens = np.zeros((pages * PAY, pages * PAY), np.float32)
    cov = np.zeros_like(dens)
    sources = set()
    for j in range(pages):
        for i in range(pages):
            vp = read_page(veg_root, "ondemand_vegetation", face, 13, x0 + i, y0 + j)
            if vp is not None:
                pl = payload(vp)
                dens[j * PAY:(j + 1) * PAY, i * PAY:(i + 1) * PAY] = pl[..., 0] / 255.0
                cov[j * PAY:(j + 1) * PAY, i * PAY:(i + 1) * PAY] = pl[..., 1] / 255.0
            for cj in range(2):
                for ci in range(2):
                    X, Y = 2 * (x0 + i) + ci, 2 * (y0 + j) + cj
                    a = read_page(img_root, "ondemand_aerial", face, 14, X, Y)
                    sl = np.s_[(2 * j + cj) * PAY:(2 * j + cj + 1) * PAY, (2 * i + ci) * PAY:(2 * i + ci + 1) * PAY]
                    if a is not None:
                        pa = payload(a)
                        img[sl] = pa[..., :3] / 255.0
                        have_img[sl] = pa[..., 3] > 127
                        sources.add("aerial L14")
                        continue
                    s = read_page(img_root, "ondemand_s2", face, 12, X >> 2, Y >> 2)
                    if s is not None:
                        ps = payload(s)
                        qx, qy = (X & 3) * 60, (Y & 3) * 60
                        q = ps[qy:qy + 60, qx:qx + 60]
                        q = np.repeat(np.repeat(q, 4, axis=0), 4, axis=1)
                        img[sl] = q[..., :3] / 255.0
                        have_img[sl] = q[..., 3] > 127
                        sources.add("Sentinel-2 L12")
    img[~have_img] = 0.15
    d2 = np.repeat(np.repeat(dens, 2, axis=0), 2, axis=1)
    c2 = np.repeat(np.repeat(cov, 2, axis=0), 2, axis=1)
    keep = smoothstep(0.15, 0.5, d2)  # the Tree policy under the canopy map, cap 1, strength 1
    over = img.copy()
    tint = np.zeros_like(img)
    tint[..., 0] = 1 - keep
    tint[..., 1] = keep
    alpha = 0.45 * c2[..., None]
    over = over * (1 - alpha) + tint * alpha
    grey = c2 < 0.5
    over[grey] = over[grey] * 0.6 + 0.4 * 0.5
    both = np.concatenate([img, np.full((W, 8, 3), 1.0, np.float32), over], axis=1)
    im = Image.fromarray((np.clip(both, 0, 1) * 255).astype(np.uint8))
    dr = ImageDraw.Draw(im)
    px, py = (cx - x0) * PAY * 2, (cy - y0) * PAY * 2
    for off in (0, W + 8):
        dr.line([(off + px - 20, py), (off + px + 20, py)], fill=(255, 255, 0), width=2)
        dr.line([(off + px, py - 20), (off + px, py + 20)], fill=(255, 255, 0), width=2)
    km = pages * PAY * 2 * 6371000 * 2 / (PAY * (1 << 14)) / 1000
    dr.text((10, 10), f"{name}: {', '.join(sorted(sources)) or 'no imagery'} (~{km:.1f} km)", fill=(255, 255, 0))
    dr.text((W + 18, 10), "tree mask: green kept, red removed, grey stock", fill=(255, 255, 0))
    os.makedirs(out_dir, exist_ok=True)
    path = os.path.join(out_dir, f"{name}.png")
    im.save(path)
    covered = c2 > 0.99
    print(f"{name}: {path}; mask coverage {covered.mean() * 100:.0f} %, kept (Tree) {keep[covered].mean() * 100:.0f} % of covered ground")


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--veg-cache", required=True)
    ap.add_argument("--imagery-cache", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--pages", type=int, default=3)
    ap.add_argument("--only", nargs="*")
    args = ap.parse_args()
    for name, (lat, lon) in SITES.items():
        if args.only and name not in args.only:
            continue
        site_preview(name, lat, lon, args.veg_cache, args.imagery_cache, args.pages, args.out)


if __name__ == "__main__":
    main()
