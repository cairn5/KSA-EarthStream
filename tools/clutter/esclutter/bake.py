"""Baking one layer's clutter mask, and its optional window masks.

1. Coverage G: the layer's own albedo alpha at the mask level, read from its pack, so the mask
   fades exactly where the photo fades (footprint feather, sea cut, cutouts all included).
2. The grid is cropped to where G > 0.
3. Density R: for every mask texel, sub x sub sample points are mapped to each source's pixel
   grid (exact at every 8th texel corner, bilinear between) and tapped bilinearly in that
   source's intermediate vegetation raster; sources are composited "over" in file order and
   the premultiplied sum is divided by the coverage.
4. With `green_cap` < 1 the density is two-tier (vegindex.two_tier): green ground tops out at the cap, so
   the Tree-like policies only see full density where the layer also shows tall vegetation.

A window (`[[layers.<name>.windows]]`) is a second, finer mask of the same layer over a lat/lon box, with
its own strength, index and cap, that the mod reads before the layer's main mask (finer level first):
 - its coverage G is not the albedo alpha but the box itself, feathered `feather_m` inside the box edge
   (times the layer's footprint feather): inside the box the ground is known, photo or not;
 - with water = "bare", source nodata (Landsat: water) counts as bare ground, so stock clutter is also
   cleared where the real world is sea, lagoon or tidal flat but KSA has land (datum A, the sea cut);
 - the "tall" tier comes from a second index (kind "woody") built from the same sources.
"""
from __future__ import annotations

import json
import os
import time
from dataclasses import dataclass

import numpy as np

from esbaker import layers as bl

from . import grid as mg
from . import maskfile, rasters, vegindex

ROW_BLOCK = 128  # mask rows per block (bounds memory to a few hundred MB)


@dataclass
class LayerSpec:
    name: str
    level: int
    sub: int
    params: rasters.IndexParams
    strength: float = 1.0  # 0..1, how far the mod thins under this layer (format.md §3b, clutter.json)
    green_cap: float = 1.0  # two-tier density cap (vegindex.two_tier); 1 = plain density
    windows: tuple = ()     # WindowSpec

    @staticmethod
    def from_cfg(name: str, cfg: dict, scale: float = 1.0) -> "LayerSpec":
        p = _index_params(name, cfg)
        strength = _unit(name, "strength", cfg.get("strength", 1.0))
        cap = _unit(name, "green_cap", cfg.get("green_cap", 1.0))
        windows = tuple(WindowSpec.from_cfg(name, w, cfg, scale) for w in cfg.get("windows", []))
        return LayerSpec(name, int(cfg["level"]), int(cfg.get("sub", 3)), p, strength, cap, windows)


@dataclass
class WindowSpec:
    name: str
    bbox: tuple             # lat_min, lat_max, lon_min, lon_max
    level: int
    sub: int
    feather_m: float
    strength: float
    green_cap: float
    green: rasters.IndexParams
    tall: rasters.IndexParams | None
    water_bare: bool

    @staticmethod
    def from_cfg(layer: str, w: dict, layer_cfg: dict, scale: float = 1.0) -> "WindowSpec":
        name = f"{layer}.windows.{w.get('name', '?')}"
        merged = dict(layer_cfg, **{k: v for k, v in w.items() if k in ("index", "lo", "hi", "gain", "offset", "k")})
        green = _index_params(name, merged)
        tall = None
        if "tall_lo" in w:
            tall = rasters.IndexParams(kind="woody", lo=float(w["tall_lo"]), hi=float(w["tall_hi"]),
                                       k=int(merged.get("k", 4)), red_band=green.red_band, green_band=green.green_band,
                                       dark_lo=float(w["dark_lo"]), dark_hi=float(w["dark_hi"]), scale=float(scale))
            if tall.hi <= tall.lo or tall.dark_hi <= tall.dark_lo:
                raise ValueError(f"{name}: tall_hi must be > tall_lo and dark_hi > dark_lo")
        bbox = tuple(float(x) for x in w["bbox"])
        if len(bbox) != 4 or bbox[1] <= bbox[0] or bbox[3] <= bbox[2]:
            raise ValueError(f"{name}: bbox must be [lat_min, lat_max, lon_min, lon_max]")
        water = w.get("water", "nodata")
        if water not in ("bare", "nodata"):
            raise ValueError(f"{name}: water must be \"bare\" or \"nodata\"")
        return WindowSpec(str(w["name"]), bbox, int(w["level"]), int(w.get("sub", 3)), float(w.get("feather_m", 0.0)),
                          _unit(name, "strength", w.get("strength", 1.0)), _unit(name, "green_cap", w.get("green_cap", 1.0)),
                          green, tall, water == "bare")

    @property
    def file_name(self) -> str:
        return f"clutter_{self.name}_L{self.level}.esmk"


def _index_params(name: str, cfg: dict) -> rasters.IndexParams:
    p = rasters.IndexParams(
        kind=cfg["index"], lo=float(cfg["lo"]), hi=float(cfg["hi"]),
        gain=float(cfg.get("gain", 1.0)), offset=float(cfg.get("offset", 0.0)), k=int(cfg.get("k", 4)),
        red_band=int(cfg.get("red_band", 1)), green_band=int(cfg.get("green_band", 2)), nir_band=int(cfg.get("nir_band", 4)))
    if p.hi <= p.lo:
        raise ValueError(f"{name}: hi must be > lo")
    return p


def _unit(name: str, key: str, value) -> float:
    v = float(value)
    if not 0.0 <= v <= 1.0:
        raise ValueError(f"{name}: {key} must be 0..1")
    return v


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
        if spec.green_cap < 1.0:
            frac = vegindex.two_tier(frac, 0.0, spec.green_cap)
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

    for w in spec.windows:
        written.append(bake_window(spec, w, baker_config, srcs, layer_dir, work, log))

    summary = {
        "layer": spec.name, "strength": spec.strength, "greenCap": spec.green_cap, "masks": written,
        "index": spec.params.__dict__, "sub": spec.sub,
        "sources": [os.path.basename(p) for s in srcs for p in s.paths],
        "built": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()), "builderVersion": "0.1",
        "seconds": round(time.time() - t0, 1),
    }
    tmp = os.path.join(layer_dir, "clutter.json.tmp")
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(summary, f, indent=2)
    os.replace(tmp, os.path.join(layer_dir, "clutter.json"))
    return summary


def window_grid(bbox, level: int, samples: int = 64) -> mg.Grid:
    """The mask grid (texel-aligned, one face) enclosing a lat/lon box."""
    from esbaker import cubemap
    lat0, lat1, lon0, lon1 = bbox
    t = np.linspace(0.0, 1.0, samples)
    lat = np.concatenate([np.full_like(t, lat0), np.full_like(t, lat1), lat0 + (lat1 - lat0) * t, lat0 + (lat1 - lat0) * t])
    lon = np.concatenate([lon0 + (lon1 - lon0) * t, lon0 + (lon1 - lon0) * t, np.full_like(t, lon0), np.full_like(t, lon1)])
    f, u, v = cubemap.latlon_to_face_uv(lat, lon)
    if len(np.unique(f)) != 1:
        raise ValueError(f"window {bbox} spans more than one cube face")
    n = mg.PAYLOAD << level
    x0, x1 = int(np.floor(u.min() * n)), int(np.ceil(u.max() * n))
    y0, y1 = int(np.floor(v.min() * n)), int(np.ceil(v.max() * n))
    return mg.Grid(int(f[0]), level, x0, y0, x1 - x0, y1 - y0)


def window_coverage(grid: mg.Grid, bbox, feather_m: float) -> np.ndarray:
    """G of a window: 1 inside the box, ramping to 0 over `feather_m` towards its edge (smoothstep)."""
    lat0, lat1, lon0, lon1 = bbox
    i, j = np.meshgrid(np.arange(grid.width), np.arange(grid.height))
    lat, lon = grid.latlon(i, j)
    k = np.cos(np.radians(lat))
    d = np.minimum.reduce([(lat - lat0) * 111_320.0, (lat1 - lat) * 111_320.0,
                           (lon - lon0) * 111_320.0 * k, (lon1 - lon) * 111_320.0 * k])
    if feather_m <= 0:
        return (d > 0).astype(np.float32)
    return vegindex.smoothstep(0.0, feather_m, d).astype(np.float32)


def window_density(grid: mg.Grid, green, tall, sub: int, cap: float, water_bare: bool, log=print):
    """(R, source coverage) of a window: two-tier density, nodata counted as bare ground if water_bare."""
    g, cov = density(grid, green, sub, log)
    t = density(grid, tall, sub, log)[0] if tall else np.zeros_like(g)
    if water_bare:
        # density() divides by the valid fraction; undo it so nodata (water) is ground with nothing on it.
        g, t = g * cov, t * cov
    return vegindex.two_tier(g, t, cap), cov


def bake_window(spec: LayerSpec, w: WindowSpec, baker_config: dict, srcs, layer_dir: str, work: str, log=print) -> dict:
    grid = window_grid(w.bbox, w.level)
    lat0, lat1, lon0, lon1 = w.bbox
    mine = [s for s in srcs if _overlaps(s.latlon_bounds(), w.bbox)]
    if not mine:
        raise FileNotFoundError(f"{spec.name}: no source touches window {w.name} {w.bbox}")
    log(f"  window {w.name}: {grid.width}x{grid.height} texels at L{w.level} on face {grid.face}, {len(mine)} source(s)")
    green = [rasters.build(s, w.green, os.path.join(work, spec.name), log) for s in mine]
    tall = [rasters.build(s, w.tall, os.path.join(work, spec.name), log) for s in mine] if w.tall else []
    R, cov = window_density(grid, green, tall, w.sub, w.green_cap, w.water_bare, log)
    G = window_coverage(grid, w.bbox, w.feather_m)
    if not w.water_bare:
        G = G * cov
    edge = _layer_edge_factor(spec.name, baker_config, grid)
    if edge is not None:
        G = G * edge
    data = np.empty((grid.height, grid.width, 2), np.uint8)
    data[..., 0] = np.round(np.where(G > 0, R, 0.0) * 255.0).astype(np.uint8)
    data[..., 1] = np.round(G * 255.0).astype(np.uint8)
    size = maskfile.write_mask(os.path.join(layer_dir, w.file_name),
                               maskfile.Mask(grid.face, grid.level, grid.x0, grid.y0, data))
    covered = G > 0.5
    entry = {
        "file": w.file_name, "face": grid.face, "level": grid.level, "x0": grid.x0, "y0": grid.y0,
        "width": grid.width, "height": grid.height, "bytes": size,
        "meanDensityCovered": float(R[covered].mean()) if covered.any() else 0.0,
        "coveredFraction": float(covered.mean()),
        "window": w.name, "bbox": list(w.bbox), "strength": w.strength, "greenCap": w.green_cap,
        "water": "bare" if w.water_bare else "nodata",
        "index": w.green.__dict__, "tallIndex": w.tall.__dict__ if w.tall else None,
    }
    log(f"  wrote {w.file_name}: {size / 1e6:.1f} MB, mean density under coverage {entry['meanDensityCovered']:.3f}")
    return entry


def _overlaps(a, b) -> bool:
    return a[0] <= b[1] and a[1] >= b[0] and a[2] <= b[3] and a[3] >= b[2]


def _layer_edge_factor(name: str, baker_config: dict, grid: mg.Grid):
    """The layer's footprint feather (baker edge field) on the grid, or None when it has none."""
    from esbaker.fields import smoothstep
    layer = bl.load_layer(name, baker_config)
    if layer.edge is None:
        return None
    i, j = np.meshgrid(np.arange(grid.width), np.arange(grid.height))
    lat, lon = grid.latlon(i, j)
    return smoothstep(0.0, float(layer.cfg["feather_m"]), layer.edge.sample(lat, lon)).astype(np.float32)
