"""Baking one layer's clutter mask.

1. Coverage G: the layer's own albedo alpha at the mask level, read from its pack, so the mask
   fades exactly where the photo fades (footprint feather, sea cut, cutouts all included).
2. The grid is cropped to where G > 0.
3. Density R: for every mask texel, sub x sub sample points are mapped to each source's pixel
   grid (exact at every 8th texel corner, bilinear between) and tapped bilinearly in that
   source's intermediate vegetation raster; sources are composited "over" in file order and
   the premultiplied sum is divided by the coverage.
"""
from __future__ import annotations

import json
import os
import time
from dataclasses import dataclass

import numpy as np

from esbaker import layers as bl

from . import grid as mg
from . import maskfile, rasters

ROW_BLOCK = 128  # mask rows per block (bounds memory to a few hundred MB)


@dataclass
class LayerSpec:
    name: str
    level: int
    sub: int
    params: rasters.IndexParams
    strength: float = 1.0  # 0..1, how far the mod thins under this layer (format.md §3b, clutter.json)

    @staticmethod
    def from_cfg(name: str, cfg: dict) -> "LayerSpec":
        p = rasters.IndexParams(
            kind=cfg["index"], lo=float(cfg["lo"]), hi=float(cfg["hi"]),
            gain=float(cfg.get("gain", 1.0)), offset=float(cfg.get("offset", 0.0)), k=int(cfg.get("k", 4)),
            red_band=int(cfg.get("red_band", 1)), green_band=int(cfg.get("green_band", 2)), nir_band=int(cfg.get("nir_band", 4)))
        if p.hi <= p.lo:
            raise ValueError(f"{name}: hi must be > lo")
        strength = float(cfg.get("strength", 1.0))
        if not 0.0 <= strength <= 1.0:
            raise ValueError(f"{name}: strength must be 0..1")
        return LayerSpec(name, int(cfg["level"]), int(cfg.get("sub", 3)), p, strength)


def sources_for(name: str, baker_config: dict):
    """The layer's complete source files (.part files skipped by the baker's discovery)."""
    return bl.discover_sources(name, baker_config["layers"][name], baker_config["paths"])


def density(grid: mg.Grid, vegs: list[rasters.VegRaster], sub: int, log=print):
    """(veg fraction, source coverage) float32 arrays of the grid's shape."""
    R = np.zeros((grid.height, grid.width), np.float32)
    C = np.zeros((grid.height, grid.width), np.float32)
    cx = mg.control_positions(grid.width)
    for j0 in range(0, grid.height, ROW_BLOCK):
        j1 = min(j0 + ROW_BLOCK, grid.height)
        cy = mg.control_positions(j1 - j0, start=j0)
        lat, lon = grid.latlon(*np.meshgrid(cx, cy))
        # sample positions in texel-centre coordinates
        px = (np.arange(grid.width * sub, dtype=np.float64) + 0.5) / sub - 0.5
        py = j0 + (np.arange((j1 - j0) * sub, dtype=np.float64) + 0.5) / sub - 0.5
        v_acc = np.zeros((len(py), len(px)), np.float32)
        c_acc = np.zeros_like(v_acc)
        for vr in vegs:
            col_c, row_c = vr.src.lonlat_to_pixel(lon, lat)
            col_c = np.asarray(col_c, np.float64).reshape(lat.shape)
            row_c = np.asarray(row_c, np.float64).reshape(lat.shape)
            if (col_c.max() < 0 or row_c.max() < 0 or col_c.min() > vr.src.width or row_c.min() > vr.src.height):
                continue
            col = mg.interp_control(col_c, cy, cx, py, px)
            row = mg.interp_control(row_c, cy, cx, py, px)
            v, c = vr.sample(col, row)
            v_acc += (1.0 - c_acc) * v
            c_acc += (1.0 - c_acc) * c
        hh = j1 - j0
        R[j0:j1] = v_acc.reshape(hh, sub, grid.width, sub).mean(axis=(1, 3))
        C[j0:j1] = c_acc.reshape(hh, sub, grid.width, sub).mean(axis=(1, 3))
    with np.errstate(invalid="ignore", divide="ignore"):
        frac = np.where(C > 1e-4, R / np.maximum(C, 1e-4), 0.0).astype(np.float32)
    return np.clip(frac, 0.0, 1.0), np.clip(C, 0.0, 1.0)


def bake_layer(spec: LayerSpec, baker_config: dict, pyramid: str, work: str, log=print) -> dict:
    """Bake and write <pyramid>/<layer>/clutter_L<level>.esmk (+ clutter.json). Returns the summary."""
    t0 = time.time()
    layer_dir = os.path.join(pyramid, spec.name)
    packs = mg.pack_paths(layer_dir, spec.level)
    if not packs:
        raise FileNotFoundError(f"{layer_dir}: no L{spec.level} pack")
    srcs = sources_for(spec.name, baker_config)
    if not srcs:
        raise FileNotFoundError(f"{spec.name}: no complete source files")
    log(f"{spec.name}: {len(srcs)} source(s), level {spec.level}, index {spec.params.kind} "
        f"[{spec.params.lo}, {spec.params.hi}] gain {spec.params.gain} offset {spec.params.offset}")
    vegs = [rasters.build(s, spec.params, os.path.join(work, spec.name), log) for s in srcs]

    written = []
    for face, pack in sorted(packs.items()):
        g_full, alpha = mg.coverage_from_pack(pack, spec.level, face)
        g, (alpha,) = mg.crop_to_content(g_full, [alpha])
        log(f"  face {face}: {g.width}x{g.height} texels at x0={g.x0} y0={g.y0}")
        frac, cov = density(g, vegs, spec.sub, log)
        G = alpha * cov
        data = np.empty((g.height, g.width, 2), np.uint8)
        data[..., 0] = np.round(np.where(G > 0, frac, 0.0) * 255.0).astype(np.uint8)
        data[..., 1] = np.round(G * 255.0).astype(np.uint8)
        name = maskfile.mask_name(spec.level) if len(packs) == 1 else f"clutter_f{face}_L{spec.level}.esmk"
        size = maskfile.write_mask(os.path.join(layer_dir, name),
                                   maskfile.Mask(face, spec.level, g.x0, g.y0, data))
        covered = G > 0.5
        written.append({
            "file": name, "face": face, "level": spec.level, "x0": g.x0, "y0": g.y0,
            "width": g.width, "height": g.height, "bytes": size,
            "meanDensityCovered": float(frac[covered].mean()) if covered.any() else 0.0,
            "coveredFraction": float(covered.mean()),
        })
        log(f"  wrote {name}: {size / 1e6:.1f} MB, mean density under coverage {written[-1]['meanDensityCovered']:.3f}")

    summary = {
        "layer": spec.name, "strength": spec.strength, "masks": written, "index": spec.params.__dict__, "sub": spec.sub,
        "sources": [os.path.basename(p) for s in srcs for p in s.paths],
        "built": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()), "builderVersion": "0.1",
        "seconds": round(time.time() - t0, 1),
    }
    tmp = os.path.join(layer_dir, "clutter.json.tmp")
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(summary, f, indent=2)
    os.replace(tmp, os.path.join(layer_dir, "clutter.json"))
    return summary
