"""Per-pixel vegetation indices and the area averaging that turns them into a density.

A layer's vegetation density at a texel is the *fraction of its source pixels that are
vegetated*, where each pixel's vegetated-ness is smoothstep(lo, hi, index) of a per-layer
spectral index:

- aerials with a near-infrared band (NOAA 2022, NAIP 2024): NDVI = (NIR - R) / (NIR + R),
  optionally remapped by a per-layer linear calibration (gain, offset) so that two aerials
  flown in different seasons with different sensors use the same thresholds;
- Landsat with only R, G, B on disk: the green-red normalised difference
  GRNDI = (G - R) / (G + R) on surface reflectance;
- "woody" on Landsat: GRNDI vegetated-ness times darkness, 1 - smoothstep(dark_lo, dark_hi, (R + G) / 2
  reflectance). Closed tree canopy is both green and dark; grass, crops and open brush are as green but
  brighter. Only a hint at 30 m, used as the "tall" tier of a two-tier density (two_tier below).

Water, bare sand, roofs, roads and pads all sit well below the thresholds, so they come out 0.
"""
from __future__ import annotations

import numpy as np


def smoothstep(e0: float, e1: float, x):
    """GLSL smoothstep, vectorised; e1 must be > e0."""
    t = np.clip((np.asarray(x, np.float32) - np.float32(e0)) / np.float32(e1 - e0), 0.0, 1.0)
    return t * t * (3.0 - 2.0 * t)


def ndvi(red, nir):
    r = np.asarray(red, np.float32)
    n = np.asarray(nir, np.float32)
    return (n - r) / np.maximum(n + r, np.float32(1e-6))


def grndi(red, green):
    r = np.asarray(red, np.float32)
    g = np.asarray(green, np.float32)
    return (g - r) / np.maximum(g + r, np.float32(1e-6))


def block_mean(a: np.ndarray, k: int) -> np.ndarray:
    """Mean over k x k blocks; trailing rows/cols that do not fill a block are averaged over what exists."""
    if k == 1:
        return a.astype(np.float32, copy=False)
    h, w = a.shape
    hb, wb = -(-h // k), -(-w // k)
    pad = np.zeros((hb * k, wb * k), np.float32)
    cnt = np.zeros((hb * k, wb * k), np.float32)
    pad[:h, :w] = a
    cnt[:h, :w] = 1.0
    s = pad.reshape(hb, k, wb, k).sum(axis=(1, 3))
    c = cnt.reshape(hb, k, wb, k).sum(axis=(1, 3))
    return s / np.maximum(c, 1.0)


def quantile_fit(x, y, qs=None) -> tuple[float, float]:
    """Linear (gain, offset) mapping the distribution of x onto that of y by matching quantiles.

    Used to calibrate one aerial's NDVI against another's over their overlap: the two are not
    co-registered pixel for pixel (different years), so matching distributions is more robust
    than a per-pixel regression.
    """
    qs = np.linspace(0.05, 0.95, 19) if qs is None else qs
    qx = np.quantile(np.asarray(x, np.float64), qs)
    qy = np.quantile(np.asarray(y, np.float64), qs)
    a = np.vstack([qx, np.ones_like(qx)]).T
    gain, offset = np.linalg.lstsq(a, qy, rcond=None)[0]
    return float(gain), float(offset)


def woody(red_refl, green_refl, lo: float, hi: float, dark_lo: float, dark_hi: float):
    """Per-pixel tall-vegetation proxy 0..1 from surface reflectance (see the module docstring)."""
    r = np.asarray(red_refl, np.float32)
    g = np.asarray(green_refl, np.float32)
    green = smoothstep(lo, hi, grndi(r, g))
    return green * (1.0 - smoothstep(dark_lo, dark_hi, 0.5 * (r + g)))


def two_tier(green_frac, tall_frac, green_cap: float):
    """Density R = min(green, cap) + (1 - cap) * tall, clipped to 0..1.

    The mod's ecotype policies are smoothsteps of R (Grass 0.15-0.45, Shrub 0.2-0.6, SmallTree 0.45-0.9,
    Tree 0.55-0.95). With cap = 0.6, green ground without tall vegetation tops out at R = 0.6: grass and
    shrubs stay in full, small trees at most 13 %, big trees about 1 %; only ground that is also "tall"
    reaches R = 1, where the policies' own caps apply. cap = 1 (and tall = 0) is the plain density.
    """
    g = np.minimum(np.asarray(green_frac, np.float32), np.float32(green_cap))
    return np.clip(g + np.float32(1.0 - green_cap) * np.asarray(tall_frac, np.float32), 0.0, 1.0)
