"""Water classification and carving for the height layer (design 09, sections 3.3-3.4).

Pure array functions (no I/O) so the tests can run them on synthetic fields. Heights are KSA metres
(NAVD88 + 0.02 m); the carve band is water <= WATER_MAX_M and land >= LAND_MIN_M.
"""
from __future__ import annotations

import numpy as np
from scipy import ndimage

WATER_MAX_M = -0.3
LAND_MIN_M = 0.15
DEPTH_FLOOR_M = -95.0          # Planet.frag paints terrain black below about -100 m
FLAT_MAX_M = 0.6               # exactly-flat regions below this are hydro-flattened water
NDWI_GROUND_MAX_M = 0.5        # NDWI water only counts on lidar ground below this
GROUND_WATER_BELOW_M = -0.15   # lidar returns this far below the geoid are water surface, not dry ground (the sea's edge strip)
BANK_RAMP_M = 3.0

# Synthetic depth per water kind: depth below the band edge is min(k * d, cap) metres at distance d from the bank.
KINDS = {"flat": (0.075, 1.0), "river": (0.10, 3.0), "gulf": (0.01, 15.0)}


def smoothstep(e0, e1, x):
    t = np.clip((np.asarray(x, np.float64) - e0) / (e1 - e0), 0.0, 1.0)
    return t * t * (3.0 - 2.0 * t)


def flat_water(h: np.ndarray, max_h: float = FLAT_MAX_M, min_core: int = 60) -> np.ndarray:
    """Hydro-flattened water in a lidar DEM (NaN = nodata): connected areas that are exactly flat over a 5 x 5
    window, below `max_h`, then grown back to the edge of the same constant so the lidar's own waterline is kept."""
    valid = np.isfinite(h)
    hf = np.where(valid, h, 0.0).astype(np.float32)
    whole = ndimage.minimum_filter(valid.astype(np.uint8), size=5) == 1
    core = whole & (ndimage.maximum_filter(hf, size=5) == ndimage.minimum_filter(hf, size=5)) & (hf < max_h)
    lab, n = ndimage.label(core)
    if n == 0:
        return np.zeros(h.shape, bool)
    sizes = np.bincount(lab.ravel(), minlength=n + 1)
    core &= (sizes >= min_core)[lab]
    # Constant of the nearest core cell, found by growing one cell at a time: a neighbour joins when it holds exactly it.
    water = core.copy()
    val = np.where(core, h, -np.inf).astype(np.float32)
    for _ in range(3):
        grown = ndimage.maximum_filter(val, size=3)
        join = valid & ~water & (h == grown)
        if not join.any():
            break
        water |= join
        val = np.where(water, h, -np.inf).astype(np.float32)
    return water


def ndwi_water(ndwi: np.ndarray, ground: np.ndarray, tau: float) -> np.ndarray:
    """NDWI water on lidar ground below +0.5 m (rejects shadows and dark roofs), without single-pixel specks."""
    w = (ndwi > tau) & np.isfinite(ground) & (ground < NDWI_GROUND_MAX_M)
    return ndimage.binary_opening(w, structure=np.ones((3, 3), bool))


def bank_distance(water: np.ndarray, cell_m: float = 1.0) -> np.ndarray:
    """Metres from each cell centre to the bank: to the nearest land for water cells, to the nearest water for
    land cells. The bank sits half a cell from the nearest centre of the other class (0.5 m at 1 m cells)."""
    far = np.float32(1e7)       # no bank in the array: distance unknown, larger than any window
    d_in = ndimage.distance_transform_edt(water, sampling=cell_m) if (water.any() and not water.all()) else \
        np.full(water.shape, 0.0 if not water.any() else far)
    d_out = ndimage.distance_transform_edt(~water, sampling=cell_m) if (water.any() and not water.all()) else \
        np.full(water.shape, 0.0 if water.any() else far)
    return np.where(water, d_in, d_out).astype(np.float32) - 0.5 * cell_m


def depth_m(d, k, cap) -> np.ndarray:
    """Stored height of water at bank distance d: -(0.3 + min(k * d, cap)), never below -95 m."""
    return np.maximum(-(0.3 + np.minimum(np.asarray(k) * np.asarray(d, np.float64), cap)), DEPTH_FLOOR_M).astype(np.float32)


def merge_cudem(hw, water, cudem, weight, offset_m=0.02) -> np.ndarray:
    """Real bathymetry into the water height. `cudem` is NAVD88 metres (NaN = no data), `weight` in [0, 1] the feather
    towards it (0 at the edge of its coverage). Water cells with data take min(cudem + offset, -0.3 m) blended with the
    invented height by `weight`; classification wins, so a cell CUDEM puts above -0.3 m is clamped to -0.3 m.
    Land cells (and water cells without data) keep their value."""
    c = np.asarray(cudem, np.float64)
    target = np.clip(c + offset_m, DEPTH_FLOOR_M, WATER_MAX_M)
    w = np.where(np.isfinite(c), np.clip(weight, 0.0, 1.0), 0.0)
    return np.where(water & (w > 0.0), w * np.nan_to_num(target) + (1.0 - w) * hw, hw).astype(np.float32)


def carve_land(h, d_water) -> np.ndarray:
    """Land at least +0.15 m, lifted by 0.15 m at the bank and ramped back over 3 m."""
    lift = 0.15 * (1.0 - smoothstep(0.0, BANK_RAMP_M, d_water))
    return np.maximum(np.asarray(h, np.float64) + lift, LAND_MIN_M).astype(np.float32)


def recarve(hl, hw, wf) -> np.ndarray:
    """The stored height of a texel: water (fraction 0.5 or more) takes the water value, at most -0.3 m;
    land takes the land value, at least +0.15 m. Nothing lands in the open band."""
    return np.where(np.asarray(wf) >= 0.5, np.minimum(hw, WATER_MAX_M), np.maximum(hl, LAND_MIN_M)).astype(np.float32)


def extend(values: np.ndarray, known: np.ndarray, iters: int = 3, fill=None) -> np.ndarray:
    """Spread `values` from the `known` cells into the unknown ones by repeated masked 3 x 3 means, so that a
    bilinear or cubic tap next to the boundary never reads an undefined cell. Cells still unknown take `fill`."""
    v = np.where(known, values, 0.0).astype(np.float32)
    k = known.astype(np.float32)
    ok = known.copy()
    for _ in range(iters):
        if ok.all():
            break
        num = ndimage.uniform_filter(v * k, size=3, mode="nearest")
        den = ndimage.uniform_filter(k, size=3, mode="nearest")
        new = (den > 1e-6) & ~ok
        v = np.where(new, num / np.maximum(den, 1e-6), v)
        k = np.where(new, 1.0, k).astype(np.float32)
        ok |= new
    if fill is not None:
        v = np.where(ok, v, fill)
    return v.astype(np.float32)


def downsample2(hl, hw, wf):
    """2 x 2 area average of the three ground fields: premultiplied (height weighted by its class), then extended
    again by 3 cells so the next level can be tapped at its own boundary. wf in [0, 1]."""
    def s4(a):
        return a[0::2, 0::2] + a[1::2, 0::2] + a[0::2, 1::2] + a[1::2, 1::2]
    wl = 1.0 - wf
    a_l, a_w = s4(wl), s4(wf)
    with np.errstate(divide="ignore", invalid="ignore"):
        l2 = s4(hl * wl) / a_l
        w2 = s4(hw * wf) / a_w
    wf2 = (a_w / 4.0).astype(np.float32)
    l2 = extend(np.nan_to_num(l2), a_l > 1e-6, 3, fill=LAND_MIN_M)
    w2 = extend(np.nan_to_num(w2), a_w > 1e-6, 3, fill=WATER_MAX_M)
    return l2, w2, wf2
