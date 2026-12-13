"""Colour matching between layers, at bake time (research 04 section 4).

All maths is in display-linear albedo, the space the game decodes the sRGB pool and Earth_Diffuse
into. For a layer X over a reference R (the composite beneath it):

    rgb_out(x) = (g * rgb(x) + o) * prod_k G_k(x)                         per channel
    G_k(x)     = 1 + (clamp(LP[R m] / LP[X m], 0.5, 2) * c(x) - c(x)) * w(x)    (c = local support)

`g, o` is a robust global fit (Huber-weighted least squares with changed-pixel rejection) of R on
X over co-located land texels; it replaces the old per-channel quantile LUT, which shifted hue
where the land-cover mix differed from the fitted area. Each G_k is a masked Gaussian low-pass
gain field (normalised convolution) towards one reference, at full strength near the edge where
X meets that reference (w = 1) and fading to 1 beyond the taper. So the edge matches locally and
the interior keeps the layer's own look.

Fit order (each reference already corrected when it is used):
  1. Landsat <- stock         sigma 25 km, taper 150 km from the Landsat footprint edge
  2. NAIP <- NOAA             global fit + sigma 60 m field, taper 300 m from NOAA's edge and cutouts
  3. aerials <- Landsat       sigma 400 m, taper 1.5 km from the aerial union's outer edge; NAIP also
                              follows Landsat fully more than 1.5 km outside NOAA
Every field is a function of ground position, so the correction is level- and gutter-consistent.
"""
from __future__ import annotations

import json
import math
import os

import numpy as np
from affine import Affine

from . import fields, resample
from .fields import GroundField, smoothstep
from .geom import M_PER_DEG_LAT
from .sources import footprint_m_per_px

UTM14 = "EPSG:32614"


def log(msg):
    from .engine import log as _log
    _log(msg)


# ---- sampling layers on arbitrary grids -------------------------------------------------

def sample_layer(layer, lat, lon, spacing_m: float, factors: bool = True, colour_fit: bool = True):
    """Display-linear colour (H, W, 3) and alpha (H, W) of a layer at lat/lon points.

    Each source is read from the mip whose pixels are just finer than `spacing_m` and sampled
    bilinearly (premultiplied, so coverage is filtered correctly); sources are summed like the
    page composite. With `factors` the layer's alpha factors apply (texel = spacing); with
    `colour_fit` its current fits do.
    """
    from .engine import mip_root
    lat = np.asarray(lat, np.float64)
    lon = np.asarray(lon, np.float64)
    acc = np.zeros(lat.shape + (4,), np.float32)
    for s in layer.sources:
        if not s._mips and s.mip_count() > 1:
            s.open_mips(mip_root(layer))
        col, row = s.lonlat_to_pixel(lon, lat)
        col = np.asarray(col, np.float64)
        row = np.asarray(row, np.float64)
        h0, w0 = s.mip_shape(0)
        inside = (col > -2) & (row > -2) & (col < w0 + 2) & (row < h0 + 2)
        if not inside.any():
            continue
        px = footprint_m_per_px(s)
        mip = int(np.clip(math.floor(math.log2(max(spacing_m / px, 1.0))), 0, s.mip_count() - 1))
        if mip > 0 and not s._mips:
            mip = 0
        sc = 1.0 / (1 << mip)
        c, r = col[inside] * sc, row[inside] * sc
        c0, c1 = int(math.floor(c.min())) - 2, int(math.ceil(c.max())) + 3
        r0, r1 = int(math.floor(r.min())) - 2, int(math.ceil(r.max())) + 3
        win = s.read(mip, r0, r1, c0, c1)
        vals = resample.sample(win, c - c0, r - r0, "linear")
        acc[inside] += vals
    a = acc[..., 3]
    rgb = acc[..., :3] / np.maximum(a, 1e-6)[..., None]
    alpha = np.minimum(a, 1.0)
    disp = layer.display_linear(rgb)
    if colour_fit:
        disp = layer.apply_colour(disp, lat, lon)
    if factors:
        alpha = alpha * layer.alpha_factor(lat, lon, spacing_m).astype(np.float32)
    return disp.astype(np.float32), alpha.astype(np.float32)


def utm_grid(x0, y0, x1, y1, cell):
    """Axis-aligned EPSG:32614 grid: (transform, lat, lon) of the cell centres."""
    from .datum import Georef
    w = int(math.ceil((x1 - x0) / cell))
    h = int(math.ceil((y1 - y0) / cell))
    t = Affine(cell, 0, x0, 0, -cell, y1)
    xs = x0 + (np.arange(w) + 0.5) * cell
    ys = y1 - (np.arange(h) + 0.5) * cell
    xx, yy = np.meshgrid(xs, ys)
    lon, lat = Georef(UTM14).inverse(xx, yy)
    return t, lat, lon


def layer_utm_bounds(layer, margin=0.0):
    from .datum import Georef
    g = Georef(UTM14)
    xs, ys = [], []
    for s in layer.sources:
        lat, lon = s.footprint_points(9)
        x, y = g.forward(lon, lat)
        xs += [x.min(), x.max()]
        ys += [y.min(), y.max()]
    return min(xs) - margin, min(ys) - margin, max(xs) + margin, max(ys) + margin


# ---- robust global fit ------------------------------------------------------------------

def robust_linear_fit(x: np.ndarray, y: np.ndarray, iters: int = 8, huber_k: float = 1.345):
    """y ~ g x + o by iteratively reweighted least squares with Huber weights. -> (g, o)."""
    x = np.asarray(x, np.float64)
    y = np.asarray(y, np.float64)
    w = np.ones_like(x)
    g, o = 1.0, 0.0
    for _ in range(iters):
        sw = w.sum()
        mx, my = (w * x).sum() / sw, (w * y).sum() / sw
        vx = (w * (x - mx) ** 2).sum()
        g = (w * (x - mx) * (y - my)).sum() / max(vx, 1e-12)
        o = my - g * mx
        r = y - (g * x + o)
        scale = 1.4826 * np.median(np.abs(r - np.median(r))) + 1e-9
        u = np.abs(r) / (huber_k * scale)
        w = np.where(u <= 1, 1.0, 1.0 / np.maximum(u, 1e-12))
    return float(g), float(o)


def fit_global(x_rgb: np.ndarray, r_rgb: np.ndarray, reject_k: float = 3.0, min_bin: int = 200):
    """Per-channel gain of R on X (offset 0), balanced across brightness, with changed-pixel rejection.

    The design's gain + offset fit (research 04 4.1) was tried first: on the NAIP/NOAA overlap, which is
    mostly bright tidal flats, it came out at g = (0.89, 1.03, 0.83), o = (-0.043, -0.049, +0.073), which
    crushes dark NAIP vegetation to purple-blue (linear RGB 0.09 -> 0.03, 0.05, 0.14). A pure gain keeps
    each layer's own contrast and hue relations. The gain is the mean over log-luma bins of the median
    log ratio per bin, so the bright majority does not decide alone; pixels whose log-luma ratio is more
    than reject_k MADs from the median (changed between epochs) are dropped first.
    Returns ((3, 2) array of (gain, 0), kept fraction).
    """
    lum = np.array([0.2126, 0.7152, 0.0722])
    lx = np.log(np.maximum(x_rgb, 1e-4))
    lr = np.log(np.maximum(r_rgb, 1e-4))
    res = np.log(np.maximum(r_rgb @ lum, 1e-4)) - np.log(np.maximum(x_rgb @ lum, 1e-4))
    med = np.median(res)
    mad = 1.4826 * np.median(np.abs(res - med)) + 1e-9
    keep = np.abs(res - med) < reject_k * mad
    luma = np.log(np.maximum(x_rgb[keep] @ lum, 1e-4))
    d = (lr - lx)[keep]
    edges = np.quantile(luma, np.linspace(0, 1, 9))
    edges = np.unique(np.concatenate([edges, np.log([0.025, 0.05, 0.1, 0.2, 0.4])]))
    per_bin = []
    for lo, hi in zip(edges[:-1], edges[1:]):
        sel = (luma >= lo) & (luma < hi)
        if sel.sum() >= min_bin:
            per_bin.append(np.median(d[sel], axis=0))
    g = np.exp(np.mean(per_bin, axis=0)) if per_bin else np.exp(np.median(d, axis=0))
    fit = np.stack([g, np.zeros(3)], -1).astype(np.float32)
    return fit, float(keep.mean())


def gain_field(ref_rgb, x_rgb, mask, sigma_cells, weight, clamp=(0.5, 2.0)):
    """1 + (clamp(LP[R m] / LP[X m]) - 1) * support * weight, per channel."""
    ratio, conf = fields.masked_lowpass_ratio(ref_rgb, x_rgb, mask, sigma_cells)
    ratio = np.clip(ratio, *clamp)
    return (1.0 + (ratio - 1.0) * (conf * weight)[..., None]).astype(np.float32)


# ---- the three fits --------------------------------------------------------------------

def _write_fit(layer, entry: dict):
    """Merges `entry` into the layer's colour_fit.json (gain_fields accumulate by name)."""
    os.makedirs(layer.fields_dir, exist_ok=True)
    p = os.path.join(layer.fields_dir, "colour_fit.json")
    doc = {"global": None, "gain_fields": [], "fits": {}}
    if os.path.exists(p):
        with open(p) as f:
            doc.update(json.load(f))
    for fn in entry.pop("gain_fields", []):
        if fn not in doc["gain_fields"]:
            doc["gain_fields"].append(fn)
    if "global" in entry:
        doc["global"] = entry.pop("global")
    doc["fits"][entry.pop("name")] = entry
    with open(p, "w") as f:
        json.dump(doc, f, indent=1)


def reset_fits(layer):
    p = os.path.join(layer.fields_dir, "colour_fit.json")
    if os.path.exists(p):
        os.remove(p)
    for fn in os.listdir(layer.fields_dir) if os.path.isdir(layer.fields_dir) else []:
        if fn.startswith("gain_"):
            os.remove(os.path.join(layer.fields_dir, fn))
    layer.load_fields()


def fit_landsat_to_stock(landsat, work_root: str, cell_deg: float = 0.05, preview_dir: str | None = None):
    """Gain field pulling Landsat to stock Earth_Diffuse near the Landsat footprint edge."""
    from .stock import StockMap, stock_land
    cf = landsat.cfg.get("colour_fit", {})
    sigma_m = float(cf.get("sigma_m", 25_000))
    taper_m = float(cf.get("taper_m", 150_000))
    e = landsat.edge
    if e is None:
        raise RuntimeError("Landsat edge field missing; run `bake.py fields gulf_landsat202507` first")
    # Grid: the edge field's extent (footprint plus a degree of margin).
    h0, w0 = e.shape
    lon0, lat1 = e.transform.c, e.transform.f
    lon1, lat0 = lon0 + w0 * e.transform.a, lat1 + h0 * e.transform.e
    w = int(round((lon1 - lon0) / cell_deg))
    h = int(round((lat1 - lat0) / cell_deg))
    t = Affine(cell_deg, 0, lon0, 0, -cell_deg, lat1)
    lon = lon0 + (np.arange(w) + 0.5) * cell_deg
    lat = lat1 - (np.arange(h) + 0.5) * cell_deg
    lon, lat = np.meshgrid(lon, lat)
    spacing = cell_deg * M_PER_DEG_LAT
    L, aL = sample_layer(landsat, lat, lon, spacing, factors=False, colour_fit=False)
    S = StockMap(work_root, 2).sample_linear(lat, lon)
    from scipy import ndimage
    valid = aL > 0.98
    valid = ndimage.binary_erosion(valid, iterations=1)       # ~5 km clear of Landsat water/nodata
    mask = valid & stock_land(S)
    d = e.sample(lat, lon)
    weight = np.where(d > 0, smoothstep(taper_m, 0.0, d), 1.0)
    sigma_cells = sigma_m / (cell_deg * M_PER_DEG_LAT)
    gain = gain_field(S, L, mask, sigma_cells, weight, clamp=tuple(cf.get("clamp", (0.5, 2.0))))
    gf = GroundField(f"{landsat.name}_gain_stock", gain, "EPSG:4326", t, outside=np.ones(3, np.float32),
                     meta={"reference": "stock Earth_Diffuse mip 2", "sigma_m": sigma_m, "taper_m": taper_m})
    gf.save(os.path.join(landsat.fields_dir, "gain_stock.npz"))
    ratio_edge = gain[(d > 0) & (d < 30_000) & mask]
    stats = {"name": "stock", "reference": "stock", "sigma_m": sigma_m, "taper_m": taper_m,
             "mask_cells": int(mask.sum()),
             "median_gain_near_edge": np.median(ratio_edge, axis=0).round(3).tolist() if len(ratio_edge) else None,
             "gain_fields": ["gain_stock.npz"]}
    _write_fit(landsat, stats)
    log(f"{landsat.name}: stock gain field {gain.shape[:2]}, near-edge median gain {stats['median_gain_near_edge']}")
    if preview_dir:
        _preview_rgb([S, L, L * gain], ["stock", "landsat", "landsat x gain"],
                     os.path.join(preview_dir, "fit_landsat_stock.jpg"))
    landsat.load_fields()
    return stats


def fit_naip_to_noaa(naip, noaa, cell_global=8.0, cell_local=4.0, preview_dir: str | None = None):
    cf = naip.cfg.get("colour_fit", {})
    sigma_m = float(cf.get("sigma_m", 60.0))
    taper_m = float(cf.get("taper_m", 300.0))
    # 1) Global fit over the overlap (NOAA's extent), land only, clear of the cutouts.
    bx = layer_utm_bounds(noaa)
    _, lat, lon = utm_grid(*bx, cell_global)
    X, aX = sample_layer(naip, lat, lon, cell_global, factors=False, colour_fit=False)
    R, aR = sample_layer(noaa, lat, lon, cell_global, factors=False, colour_fit=False)
    m = (aX > 0.99) & (aR > 0.99) & _land(naip, lat, lon, 20.0) & _land(noaa, lat, lon, 20.0)
    m &= _far_from_cutouts(noaa, lat, lon, 60.0)
    if m.sum() < 500:
        raise RuntimeError(f"NAIP/NOAA overlap has only {int(m.sum())} clean cells")
    fit, kept = fit_global(X[m], R[m])
    if not cf.get("global_match", True):
        fit = np.tile(np.array([1.0, 0.0], np.float32), (3, 1))
    _write_fit(naip, {"name": noaa.name, "global": fit.tolist(), "cells": int(m.sum()), "kept": kept,
                      "mean_x": X[m].mean(0).round(5).tolist(), "mean_ref": R[m].mean(0).round(5).tolist()})
    naip.load_fields()
    log(f"{naip.name}: global fit to {noaa.name} on {int(m.sum())} cells (kept {kept:.2f}): "
        f"g {fit[:, 0].round(3)}, o {fit[:, 1].round(4)}")

    # 2) Local field near NOAA's edge and cutouts.
    b = layer_utm_bounds(naip, margin=200.0)
    t, lat, lon = utm_grid(*b, cell_local)
    X, aX = sample_layer(naip, lat, lon, cell_local, factors=False, colour_fit=True)
    R, aR = sample_layer(noaa, lat, lon, cell_local, factors=False, colour_fit=False)
    m = (aX > 0.99) & (aR > 0.99) & _land(naip, lat, lon, 20.0) & _land(noaa, lat, lon, 20.0)
    m &= _far_from_cutouts(noaa, lat, lon, 30.0)
    d_noaa = fields.signed_distance(aR > 0.5, cell_local)
    w = smoothstep(taper_m, 0.0, np.abs(d_noaa))
    if noaa.cutouts:
        dc = np.min([c.signed_distance(lat, lon) for c in noaa.cutouts], axis=0)
        w = np.maximum(w, smoothstep(taper_m, 0.0, dc))
    gain = gain_field(R, X, m, sigma_m / cell_local, w)
    gf = GroundField(f"{naip.name}_gain_{noaa.name}", gain, UTM14, t, outside=np.ones(3, np.float32),
                     meta={"reference": noaa.name, "sigma_m": sigma_m, "taper_m": taper_m})
    fn = f"gain_{noaa.name}.npz"
    gf.save(os.path.join(naip.fields_dir, fn))
    _write_fit(naip, {"name": noaa.name + "_local", "sigma_m": sigma_m, "taper_m": taper_m, "gain_fields": [fn]})
    naip.load_fields()
    if preview_dir:
        _preview_rgb([R * (aR > 0.5)[..., None], X, X * gain], ["noaa", "naip global", "naip global x local"],
                     os.path.join(preview_dir, "fit_naip_noaa.jpg"))
    return fit


def fit_aerials_to_landsat(noaa, naip, landsat, cell=25.0, preview_dir: str | None = None):
    """Low-frequency pull of both aerials to Landsat near the aerial union's outer edge."""
    cf = naip.cfg.get("edge_pull", {})
    sigma_m = float(cf.get("sigma_m", 400.0))
    taper_m = float(cf.get("taper_m", 1500.0))
    beyond_m = float(cf.get("beyond_m", 1500.0))
    bn = layer_utm_bounds(noaa)
    bp = layer_utm_bounds(naip)
    b = (min(bn[0], bp[0]) - 3000, min(bn[1], bp[1]) - 3000, max(bn[2], bp[2]) + 3000, max(bn[3], bp[3]) + 3000)
    t, lat, lon = utm_grid(*b, cell)
    cN, aN = sample_layer(noaa, lat, lon, cell, factors=True, colour_fit=True)
    cP, aP = sample_layer(naip, lat, lon, cell, factors=True, colour_fit=True)
    # Detail-class composite, straight alpha "over" in linear light (NOAA on top).
    a = aN + aP * (1 - aN)
    A = (cN * aN[..., None] + cP * (aP * (1 - aN))[..., None]) / np.maximum(a, 1e-6)[..., None]
    Lc, aL = sample_layer(landsat, lat, lon, cell, factors=True, colour_fit=True)
    m = (a > 0.9) & (aL > 0.9)
    _, rawN = sample_layer(noaa, lat, lon, cell, factors=False, colour_fit=False)
    _, rawP = sample_layer(naip, lat, lon, cell, factors=False, colour_fit=False)
    d_union = fields.signed_distance((rawN > 0.5) | (rawP > 0.5), cell)
    d_noaa = fields.signed_distance(rawN > 0.5, cell)
    w_edge = smoothstep(taper_m, 0.0, d_union)
    out = {}
    for layer, w in ((noaa, w_edge),
                     (naip, np.maximum(w_edge, smoothstep(-300.0, -beyond_m, d_noaa)))):
        gain = gain_field(Lc, A, m, sigma_m / cell, w)
        gf = GroundField(f"{layer.name}_gain_{landsat.name}", gain, UTM14, t, outside=np.ones(3, np.float32),
                         meta={"reference": landsat.name, "sigma_m": sigma_m, "taper_m": taper_m})
        fn = f"gain_{landsat.name}.npz"
        gf.save(os.path.join(layer.fields_dir, fn))
        _write_fit(layer, {"name": landsat.name, "sigma_m": sigma_m, "taper_m": taper_m, "gain_fields": [fn]})
        layer.load_fields()
        out[layer.name] = gain
    log(f"aerials: Landsat pull fields {A.shape[:2]} at {cell} m, {int(m.sum())} support cells")
    if preview_dir:
        cN, aN = sample_layer(noaa, lat, lon, cell, factors=True, colour_fit=True)
        cP, aP = sample_layer(naip, lat, lon, cell, factors=True, colour_fit=True)
        a2 = aN + aP * (1 - aN)
        A2 = (cN * aN[..., None] + cP * (aP * (1 - aN))[..., None]) / np.maximum(a2, 1e-6)[..., None]
        before = A * a[..., None] + Lc * (aL * (1 - a))[..., None]
        after = A2 * a2[..., None] + Lc * (aL * (1 - a2))[..., None]
        _preview_rgb([Lc * aL[..., None], before, after], ["landsat", "aerials over landsat (before pull)", "after pull"],
                     os.path.join(preview_dir, "fit_aerials_landsat.jpg"))
    return out


def _land(layer, lat, lon, margin_m):
    if layer.shore is None:
        return np.ones(np.shape(lat), bool)
    return layer.shore.sample(lat, lon) > margin_m


def _far_from_cutouts(layer, lat, lon, margin_m):
    if not layer.cutouts:
        return np.ones(np.shape(lat), bool)
    return np.min([c.signed_distance(lat, lon) for c in layer.cutouts], axis=0) > margin_m


def _preview_rgb(images, labels, path):
    from PIL import Image, ImageDraw
    from .colour import linear_to_srgb
    tiles = []
    for im in images:
        a = (linear_to_srgb(np.clip(im, 0, 1)) * 255).astype(np.uint8)
        pim = Image.fromarray(a)
        s = 640 / max(pim.size)
        tiles.append(pim.resize((max(1, int(pim.width * s)), max(1, int(pim.height * s)))))
    W = sum(t.width for t in tiles) + 8 * (len(tiles) - 1)
    H = max(t.height for t in tiles) + 20
    sheet = Image.new("RGB", (W, H), (20, 20, 20))
    x = 0
    d = ImageDraw.Draw(sheet)
    for t, lab in zip(tiles, labels):
        sheet.paste(t, (x, 20))
        d.text((x + 4, 4), lab, fill=(255, 255, 255))
        x += t.width + 8
    os.makedirs(os.path.dirname(path), exist_ok=True)
    sheet.save(path, quality=88)


def run_all(config, work_root: str, preview_dir: str | None = None):
    """Fits in dependency order (module docstring). Field files must exist (`bake.py fields`)."""
    from .layers import load_layer
    landsat = load_layer("gulf_landsat202507", config)
    noaa = load_layer("starbase_noaa2022", config)
    naip = load_layer("starbase_naip2024", config)
    for l in (landsat, noaa, naip):
        reset_fits(l)
    for l in (landsat, noaa, naip):
        l.load_fields(require=True)
    res = {"stock": fit_landsat_to_stock(landsat, work_root, preview_dir=preview_dir)}
    res["naip_noaa"] = fit_naip_to_noaa(naip, noaa, preview_dir=preview_dir).tolist()
    fit_aerials_to_landsat(noaa, naip, landsat, preview_dir=preview_dir)
    return res
