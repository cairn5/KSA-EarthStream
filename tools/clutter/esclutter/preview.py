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


# The mod's shipped Grass and Tree policies (EarthStreamConfig.DefaultClutterPolicies): lo, hi, cap.
GRASS = (0.15, 0.45, 1.0)
TREE = (0.55, 0.95, 0.30)


def keep_fraction(r: np.ndarray, g: np.ndarray, policy, strength: float = 1.0) -> np.ndarray:
    """What the mod keeps of the stock clutter (ClutterReplay.Keep for one region)."""
    lo, hi, cap = policy
    t = np.clip((r - lo) / (hi - lo), 0, 1)
    under = 1.0 - strength * (1.0 - cap * t * t * (3 - 2 * t))
    return g * under + (1 - g)


def render(mask: maskfile.Mask, pack_path: str, out_path: str, max_side: int = 1600,
           policies=(GRASS, TREE), strength: float = 1.0):
    """Four panels side by side: imagery, density overlay, and the mod's keep fraction for the Grass and Tree
    policies at the layer's strength (white = all stock clutter kept, black = none)."""
    img = imagery_for(mask, pack_path).astype(np.float32)
    r = mask.data[..., 0].astype(np.float32) / 255.0
    g = mask.data[..., 1].astype(np.float32) / 255.0
    over = img * (1 - 0.65 * r[..., None] * g[..., None]) + np.array([255, 30, 30], np.float32) * 0.65 * (r * g)[..., None]
    # coverage edge: darken where coverage is partial
    edge = (g > 0.02) & (g < 0.98)
    over[edge] = over[edge] * 0.5 + np.array([0, 160, 255]) * 0.5
    panels = [img, over]
    for policy in policies:
        keep = keep_fraction(r, g, policy, strength)
        panels.append(np.repeat((keep * 255)[..., None], 3, -1))
    sheet = np.concatenate([p.astype(np.uint8) for p in panels], axis=1)
    im = Image.fromarray(sheet)
    im.thumbnail((max_side * len(panels), max_side))
    os.makedirs(os.path.dirname(out_path), exist_ok=True)
    im.save(out_path, quality=88)
    return out_path
