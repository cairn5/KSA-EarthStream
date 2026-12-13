"""Mask previews: the density (red) and coverage (outline) over the layer's own imagery.

The imagery is the layer's albedo pages at the mask level, so what is judged is exactly what the
game shows under the clutter.
"""
from __future__ import annotations

import os

import numpy as np
from PIL import Image

from esbaker.pack import PackReader
from esbaker.pages import GUTTER, PAYLOAD, page_key

from . import maskfile


def imagery_for(mask: maskfile.Mask, pack_path: str) -> np.ndarray:
    """RGB uint8 of the albedo pages under the mask rectangle (black where no page)."""
    out = np.zeros((mask.height, mask.width, 3), np.uint8)
    px0, px1 = mask.x0 // PAYLOAD, (mask.x0 + mask.width - 1) // PAYLOAD
    py0, py1 = mask.y0 // PAYLOAD, (mask.y0 + mask.height - 1) // PAYLOAD
    with PackReader(pack_path) as pr:
        for py in range(py0, py1 + 1):
            for px in range(px0, px1 + 1):
                key = page_key(mask.face, mask.level, px, py)
                if key not in pr.by_key:
                    continue
                page = pr.page(key)[GUTTER:GUTTER + PAYLOAD, GUTTER:GUTTER + PAYLOAD, :3]
                # page payload texel (a, b) is mask texel (px*240 + a - x0, py*240 + b - y0)
                c0, r0 = px * PAYLOAD - mask.x0, py * PAYLOAD - mask.y0
                cs, rs = max(c0, 0), max(r0, 0)
                ce, re = min(c0 + PAYLOAD, mask.width), min(r0 + PAYLOAD, mask.height)
                out[rs:re, cs:ce] = page[rs - r0:re - r0, cs - c0:ce - c0]
    return out


def render(mask: maskfile.Mask, pack_path: str, out_path: str, max_side: int = 1600,
           thresholds=((0.15, 0.45), (0.6, 0.9))):
    """Three panels side by side: imagery, density overlay, and the keep fraction of two policies."""
    img = imagery_for(mask, pack_path).astype(np.float32)
    r = mask.data[..., 0].astype(np.float32) / 255.0
    g = mask.data[..., 1].astype(np.float32) / 255.0
    over = img * (1 - 0.65 * r[..., None] * g[..., None]) + np.array([255, 30, 30], np.float32) * 0.65 * (r * g)[..., None]
    # coverage edge: darken where coverage is partial
    edge = (g > 0.02) & (g < 0.98)
    over[edge] = over[edge] * 0.5 + np.array([0, 160, 255]) * 0.5
    panels = [img, over]
    for lo, hi in thresholds:
        t = np.clip((r - lo) / (hi - lo), 0, 1)
        keep = g * t * t * (3 - 2 * t) + (1 - g)
        panels.append(np.repeat((keep * 255)[..., None], 3, -1))
    sheet = np.concatenate([p.astype(np.uint8) for p in panels], axis=1)
    im = Image.fromarray(sheet)
    im.thumbnail((max_side * len(panels), max_side))
    os.makedirs(os.path.dirname(out_path), exist_ok=True)
    im.save(out_path, quality=88)
    return out_path
