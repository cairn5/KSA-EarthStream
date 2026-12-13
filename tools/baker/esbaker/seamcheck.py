"""Offline renders of the runtime composite, to judge blending without the game (research 04 9.1).

For each view (a lat/lon box and an output size) every pixel is drawn like the runtime does:
detail-class layers (NOAA over NAIP) at the finest page available up to the view's level, then the
base class (Landsat) under them at min(level, B), then the stock colour map under that, each
straight-alpha "over" in linear light. Old and new pyramids are drawn side by side. The stock biome
detail, lighting and atmosphere are not simulated, so this checks edges and colour, not the final look.

Also reports, per view, the largest step between neighbouring pixels of a 200 m (or view-scale)
low-pass of the composite, as a crude number for "a visible straight edge".
"""
from __future__ import annotations

import json
import math
import os

import numpy as np

from . import colour, cubemap, pack
from .pages import GUTTER, PAYLOAD, Page

OLM_A = (25.9967, -97.1544)
HOUSTON = (29.76, -95.37)


def views():
    """(name, centre lat, lon, view height km, aspect). Heights follow a 50 deg vertical FOV at the
    scenario altitudes (2 h tan 25 deg)."""
    k = 2 * math.tan(math.radians(25))
    return [
        ("400km-houston", *HOUSTON, 400 * k, 16 / 9),
        ("100km-starbase", *OLM_A, 100 * k, 16 / 9),
        ("20km-starbase", *OLM_A, 20 * k, 16 / 9),
        ("5km-starbase", *OLM_A, 5 * k, 16 / 9),
        ("1500m-starbase", *OLM_A, 1.5 * k, 16 / 9),
        ("3km-south-flats", 25.955, -97.165, 3 * k, 16 / 9),
        ("2km-noaa-north-edge", 26.0, -97.185, 2 * k, 16 / 9),
    ]


class Pyramid:
    def __init__(self, root: str):
        self.layers = []
        for name in sorted(os.listdir(root)) if os.path.isdir(root) else []:
            p = os.path.join(root, name, "layer.json")
            if not os.path.exists(p):
                continue
            with open(p) as f:
                info = json.load(f)
            if info["kind"] != "albedo":
                continue
            self.layers.append({"name": name, "dir": os.path.join(root, name), "info": info, "packs": {}, "cache": {}})
        self.layers.sort(key=lambda l: -l["info"]["priority"])
        mins = [l["info"]["minLevel"] for l in self.layers]
        base = [l for l in self.layers if l["info"]["minLevel"] == min(mins)] if mins else []
        self.base_max = max(l["info"]["maxLevel"] for l in base) if base else -1
        self.base = [l for l in base]
        self.detail = [l for l in self.layers if l not in base]

    def _pack(self, layer, face, level):
        k = (face, level)
        if k not in layer["packs"]:
            p = os.path.join(layer["dir"], f"f{face}", f"L{level}.pack")
            layer["packs"][k] = pack.PackReader(p) if os.path.exists(p) else None
        return layer["packs"][k]

    def _page(self, layer, key):
        c = layer["cache"]
        if key not in c:
            p = Page.from_key(key)
            r = self._pack(layer, p.face, p.level)
            c[key] = r.page(key) if (r is not None and key in r.by_key) else None
            if len(c) > 600:
                c.pop(next(iter(c)))
        return c[key]

    def sample_layer(self, layer, face, u, v, level):
        """Linear RGB and alpha of one layer: the finest page at or below `level` (like the residency)."""
        n = u.shape[0]
        rgb = np.zeros((n, 3), np.float32)
        a = np.zeros(n, np.float32)
        todo = np.ones(n, bool)
        lo, hi = layer["info"]["minLevel"], layer["info"]["maxLevel"]
        for L in range(min(level, hi), lo - 1, -1):
            if not todo.any():
                break
            N = 1 << L
            px = np.clip(np.floor(u * N), 0, N - 1).astype(np.uint64)
            py = np.clip(np.floor(v * N), 0, N - 1).astype(np.uint64)
            keys = np.uint64(face << 61) | np.uint64(L << 56) | (py << np.uint64(28)) | px
            for key in np.unique(keys[todo]):
                sel = todo & (keys == key)
                img = self._page(layer, int(key))
                if img is None:
                    continue
                p = Page.from_key(int(key))
                col = (u[sel] * N - p.x) * PAYLOAD + GUTTER - 0.5
                row = (v[sel] * N - p.y) * PAYLOAD + GUTTER - 0.5
                c, al = _bilinear_rgba(img, col, row)
                rgb[sel] = c
                a[sel] = al
                todo[sel] = False
        return rgb, a

    def composite(self, lat, lon, level, stock=None):
        f, u, v = cubemap.latlon_to_face_uv(lat.ravel(), lon.ravel())
        out_rgb = np.zeros((lat.size, 3), np.float32)
        out_a = np.zeros(lat.size, np.float32)
        for face in np.unique(f):
            m = f == face
            rgb = np.zeros((m.sum(), 3), np.float32)
            a = np.zeros(m.sum(), np.float32)
            stack = self.detail + self.base if level > self.base_max else self.base
            for layer in stack:
                L = level if layer not in self.base else min(level, self.base_max)
                c, al = self.sample_layer(layer, int(face), u[m], v[m], L)
                under = al * (1 - a)
                tot = a + under
                rgb = (rgb * a[:, None] + c * under[:, None]) / np.maximum(tot, 1e-6)[:, None]
                a = tot
            out_rgb[m] = rgb
            out_a[m] = a
        rgb = out_rgb.reshape(lat.shape + (3,))
        a = out_a.reshape(lat.shape)
        if stock is not None:
            s = stock.sample_linear(lat, lon)
            rgb = rgb * a[..., None] + s * (1 - a[..., None])
        else:
            rgb = rgb * a[..., None] + np.array([0.05, 0.05, 0.06]) * (1 - a[..., None])
        return rgb, a


def _bilinear_rgba(img8, col, row):
    lin = colour.SRGB8_TO_LINEAR
    c0 = np.clip(np.floor(col).astype(np.int64), 0, 254)
    r0 = np.clip(np.floor(row).astype(np.int64), 0, 254)
    fx = np.clip(col - c0, 0, 1)[:, None]
    fy = np.clip(row - r0, 0, 1)[:, None]

    def t(r, c):
        px = img8[r, c].astype(np.float32)
        a = px[:, 3:4] / 255.0
        return np.concatenate([lin[img8[r, c, :3]] * a, a], -1)   # premultiplied linear

    s = (t(r0, c0) * (1 - fx) + t(r0, c0 + 1) * fx) * (1 - fy) + (t(r0 + 1, c0) * (1 - fx) + t(r0 + 1, c0 + 1) * fx) * fy
    a = s[:, 3]
    return s[:, :3] / np.maximum(a, 1e-6)[:, None], a


def view_grid(lat0, lon0, height_km, aspect, px_h):
    px_w = int(round(px_h * aspect))
    dy = height_km * 1000 / px_h
    ys = (np.arange(px_h)[::-1] - px_h / 2 + 0.5) * dy
    xs = (np.arange(px_w) - px_w / 2 + 0.5) * dy
    xx, yy = np.meshgrid(xs, ys)
    lat = lat0 + yy / 111_320.0
    lon = lon0 + xx / (111_320.0 * math.cos(math.radians(lat0)))
    return lat, lon, dy


def level_for(pixel_m, lat0):
    """Finest level whose texels are not smaller than a pixel (texel ~ 2R/(240 2^L) x 0.84 here)."""
    t0 = 2 * 6_371_000 / 240 * 0.84
    return int(np.clip(math.floor(math.log2(t0 / pixel_m)), 5, 18))


def step_metric(rgb, pixel_m, scale_m):
    """Largest CIE-ish lightness step between neighbouring pixels of a low-pass at scale_m."""
    from scipy import ndimage
    L = 116 * np.cbrt(np.clip(rgb @ np.array([0.2126, 0.7152, 0.0722]), 1e-6, 1)) - 16
    sig = max(scale_m / pixel_m / 2, 0.5)
    lp = ndimage.gaussian_filter(L, sig)
    k = max(1, int(round(sig)))
    dx = np.abs(lp[:, k:] - lp[:, :-k])
    dy = np.abs(lp[k:, :] - lp[:-k, :])
    return float(max(dx.max(), dy.max()))


def run(config, old_root: str, out_dir: str, px_h: int = 540):
    from PIL import Image, ImageDraw
    from .stock import StockMap
    new_root = config["paths"]["pyramid"]
    try:
        stock = StockMap(config["paths"]["work"], 2)
    except FileNotFoundError:
        stock = None
    olds, news = Pyramid(old_root), Pyramid(new_root)
    os.makedirs(out_dir, exist_ok=True)
    written, report = [], {}
    tiles = []
    for name, lat0, lon0, hkm, aspect in views():
        lat, lon, pix = view_grid(lat0, lon0, hkm, aspect, px_h)
        L = level_for(pix, lat0)
        row = []
        for tag, pyr in (("old", olds), ("new", news)):
            rgb, a = pyr.composite(lat, lon, L, stock)
            img = (colour.linear_to_srgb(np.clip(rgb, 0, 1)) * 255).astype(np.uint8)
            p = os.path.join(out_dir, f"{name}_{tag}.png")
            Image.fromarray(img).save(p)
            written.append(p)
            report[f"{name}_{tag}"] = {"level": L, "pixel_m": round(pix, 2),
                                       "max_step_L": round(step_metric(rgb, pix, max(200.0, 8 * pix)), 2)}
            row.append(Image.fromarray(img))
        tiles.append((name, row))
    # Contact sheet: old | new per view, downscaled.
    tw = 640
    th = int(tw * 9 / 16)
    sheet = Image.new("RGB", (2 * tw + 8, len(tiles) * (th + 18)), (16, 16, 16))
    d = ImageDraw.Draw(sheet)
    for i, (name, row) in enumerate(tiles):
        y = i * (th + 18)
        for j, im in enumerate(row):
            sheet.paste(im.resize((tw, th)), (j * (tw + 8), y + 18))
        d.text((4, y + 3), f"{name}: old (left) / new (right)  {report[name + '_new']}", fill=(255, 255, 255))
    p = os.path.join(out_dir, "seamcheck_sheet.jpg")
    sheet.save(p, quality=88)
    written.append(p)
    with open(os.path.join(out_dir, "seamcheck.json"), "w") as f:
        json.dump(report, f, indent=1)
    return written
