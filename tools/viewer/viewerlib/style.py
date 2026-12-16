"""Colour ramps, hillshading and alpha compositing on numpy arrays."""

import numpy as np

# Ramps are (position 0..1, (r, g, b)) stops, linearly interpolated.
RAMPS = {
    # Low coastal terrain: water-blue below the low end, sand, green, brown, white.
    "terrain": [(0.0, (40, 90, 160)), (0.12, (210, 200, 150)), (0.35, (120, 170, 90)),
                (0.65, (150, 120, 70)), (0.85, (200, 180, 160)), (1.0, (255, 255, 255))],
    # Heights above ground: dark violet through orange to yellow-white for the towers.
    "heat": [(0.0, (60, 20, 110)), (0.25, (170, 40, 120)), (0.5, (235, 100, 50)),
             (0.75, (250, 190, 50)), (1.0, (255, 255, 210))],
    "gray": [(0.0, (0, 0, 0)), (1.0, (255, 255, 255))],
}


def ramp(values, lo, hi, name="terrain"):
    """Map values to (H, W, 3) float RGB 0..255 over [lo, hi]; NaN stays NaN."""
    stops = RAMPS[name]
    t = (np.asarray(values, np.float32) - lo) / max(hi - lo, 1e-6)
    t = np.clip(t, 0, 1)
    pos = np.array([s[0] for s in stops], np.float32)
    out = np.empty(t.shape + (3,), np.float32)
    for c in range(3):
        out[..., c] = np.interp(t, pos, np.array([s[1][c] for s in stops], np.float32))
    out[np.isnan(values)] = np.nan
    return out


def hillshade(elev, dx, dy, azimuth=315.0, altitude=45.0, zfactor=1.0):
    """Horn-method hillshade of a (H+2, W+2) elevation grid; returns (H, W) in 0..1.

    dx, dy are the ground size of one pixel in metres. NaN cells take their neighbours'
    values first so coastlines do not get a dark rim.
    """
    e = _fill_nan(np.asarray(elev, np.float32)) * zfactor
    p = lambda r, c: e[1 + r:e.shape[0] - 1 + r, 1 + c:e.shape[1] - 1 + c]  # noqa: E731
    dzdx = ((p(-1, 1) + 2 * p(0, 1) + p(1, 1)) - (p(-1, -1) + 2 * p(0, -1) + p(1, -1))) / (8 * dx)
    # Rows grow southwards; the standard formulation takes south row minus north row here.
    dzdy = ((p(1, -1) + 2 * p(1, 0) + p(1, 1)) - (p(-1, -1) + 2 * p(-1, 0) + p(-1, 1))) / (8 * dy)
    slope = np.arctan(np.hypot(dzdx, dzdy))
    aspect = np.arctan2(dzdy, -dzdx)
    zen = np.radians(90 - altitude)
    az = np.radians(360 - azimuth + 90)
    shade = np.cos(zen) * np.cos(slope) + np.sin(zen) * np.sin(slope) * np.cos(az - aspect)
    return np.clip(shade, 0, 1)


def _fill_nan(a):
    """Replace NaNs with the mean of the valid values (good enough for shading edges)."""
    bad = np.isnan(a)
    if bad.any():
        a = a.copy()
        a[bad] = np.nanmean(a) if (~bad).any() else 0.0
    return a


def shaded_relief(elev_margin, dx, dy, lo, hi, zfactor, ramp_name="terrain", tint=1.0):
    """RGBA uint8 from elevation with a 1-pixel margin: colour ramp multiplied by shade.

    tint=0 gives pure grey hillshade, 1 the full ramp colour.
    """
    core = elev_margin[1:-1, 1:-1]
    shade = hillshade(elev_margin, dx, dy, zfactor=zfactor)
    col = ramp(core, lo, hi, ramp_name)
    col = tint * col + (1 - tint) * 200.0
    rgb = col * (0.25 + 0.75 * shade[..., None])
    return to_rgba(rgb, ~np.isnan(core))


def to_rgba(rgb, valid, alpha=None):
    """(H, W, 3) float RGB + valid mask (+ optional 0..1 alpha) -> (H, W, 4) uint8."""
    out = np.zeros(rgb.shape[:2] + (4,), np.uint8)
    out[..., :3] = np.clip(np.nan_to_num(rgb), 0, 255).astype(np.uint8)
    a = valid.astype(np.float32) if alpha is None else np.where(valid, alpha, 0)
    out[..., 3] = np.clip(a * 255 + 0.5, 0, 255).astype(np.uint8)
    return out


def over(dst, src):
    """Alpha-composite RGBA uint8 src over dst (both (H, W, 4)); returns a new array."""
    sa = src[..., 3:4].astype(np.float32) / 255
    da = dst[..., 3:4].astype(np.float32) / 255
    oa = sa + da * (1 - sa)
    rgb = src[..., :3] * sa + dst[..., :3] * da * (1 - sa)
    rgb = np.where(oa > 0, rgb / np.maximum(oa, 1e-6), 0)
    out = np.empty_like(dst)
    out[..., :3] = np.clip(rgb + 0.5, 0, 255).astype(np.uint8)
    out[..., 3:4] = np.clip(oa * 255 + 0.5, 0, 255).astype(np.uint8)
    return out
