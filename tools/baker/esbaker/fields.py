"""Ground fields: georeferenced rasters that blending factors are read from.

Every alpha factor and colour gain the baker applies is a function of ground position only
(docs/format.md section 3, research 04 section 2.1). It is evaluated per texel from the texel's
lat/lon, never from per-page image operations, so a point gets the same value at every level
and in every gutter. The fields here are computed once per layer from the whole source (distance
transforms, masks, low-pass gain maps) and stored under the layer's work directory.

A field is a 2-D (or 2-D x channels) float32 array on a regular grid in some CRS, plus how to
map WGS84 lat/lon into that CRS (a `datum.Georef`, so the aerial layers use exactly the same
datum path as their colour). Sampling is bilinear with edge clamping; outside the grid a field
returns its `outside` value.
"""
from __future__ import annotations

import hashlib
import json
import os

import numpy as np
from affine import Affine

from .datum import Georef


class GroundField:
    """A raster field. transform maps (col, row) corner coordinates to CRS x, y (rasterio style)."""

    def __init__(self, name: str, array: np.ndarray, crs: str, transform: Affine,
                 shift: str = "none", epoch: float | None = None, outside=0.0, meta: dict | None = None):
        self.name = name
        self.array = np.ascontiguousarray(array, dtype=np.float32)
        self.crs = crs
        self.transform = transform
        self.shift = shift
        self.epoch = epoch
        self.outside = outside
        self.meta = dict(meta or {})
        self._georef = None

    # ---- geometry ------------------------------------------------------------------
    @property
    def georef(self) -> Georef:
        if self._georef is None:
            self._georef = Georef(self.crs, self.shift, self.epoch)
        return self._georef

    @property
    def shape(self):
        return self.array.shape[:2]

    def __getstate__(self):
        st = self.__dict__.copy()
        st["_georef"] = None
        return st

    def grid_xy(self):
        """CRS x (cols) and y (rows) of the cell centres, 1-D each (the grid is axis-aligned)."""
        h, w = self.shape
        t = self.transform
        x = t.c + (np.arange(w) + 0.5) * t.a
        y = t.f + (np.arange(h) + 0.5) * t.e
        return x, y

    def grid_latlon(self):
        x, y = self.grid_xy()
        xx, yy = np.meshgrid(x, y)
        lon, lat = self.georef.inverse(xx, yy)
        return lat, lon

    # ---- sampling ------------------------------------------------------------------
    def sample_xy(self, x, y):
        inv = ~self.transform
        col = inv.a * x + inv.b * y + inv.c - 0.5
        row = inv.d * x + inv.e * y + inv.f - 0.5
        return bilinear(self.array, col, row, self.outside)

    def sample(self, lat, lon):
        x, y = self.georef.forward(lon, lat)
        return self.sample_xy(x, y)

    def inset_m(self, lat, lon):
        """Metres from each point to the nearest edge of the field's grid (negative outside it)."""
        x, y = self.georef.forward(lon, lat)
        inv = ~self.transform
        col = inv.a * x + inv.b * y + inv.c
        row = inv.d * x + inv.e * y + inv.f
        h, w = self.array.shape[:2]
        cells = np.minimum(np.minimum(col, w - col), np.minimum(row, h - row))
        return cells * abs(self.transform.a)

    # ---- persistence -----------------------------------------------------------------
    def save(self, path: str):
        os.makedirs(os.path.dirname(path), exist_ok=True)
        tmp = path + ".tmp.npz"
        np.savez_compressed(tmp, array=self.array,
                            header=np.frombuffer(json.dumps(self._header()).encode(), np.uint8))
        os.replace(tmp, path)

    def _header(self):
        o = self.outside
        return {"name": self.name, "crs": self.crs, "transform": list(self.transform)[:6],
                "shift": self.shift, "epoch": self.epoch,
                "outside": o.tolist() if isinstance(o, np.ndarray) else o, "meta": self.meta}

    @staticmethod
    def load(path: str) -> "GroundField":
        with np.load(path) as z:
            h = json.loads(bytes(z["header"]).decode())
            arr = z["array"]
        o = h["outside"]
        return GroundField(h["name"], arr, h["crs"], Affine(*h["transform"]), h["shift"], h["epoch"],
                           np.asarray(o, np.float32) if isinstance(o, list) else o, h.get("meta"))


def file_digest(path: str) -> str:
    """Content hash of a field file: goes into the page signature so a refit forces a rebake."""
    h = hashlib.sha1()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()[:16]


def bilinear(a: np.ndarray, col, row, outside):
    """Bilinear read of a (H, W[, C]) array at continuous cell-centre coordinates (centres at integers).

    Inside the grid the read is clamped to the edge cells; points more than half a cell outside get
    `outside`.
    """
    col = np.asarray(col, np.float64)
    row = np.asarray(row, np.float64)
    h, w = a.shape[:2]
    inside = (col >= -0.5) & (col <= w - 0.5) & (row >= -0.5) & (row <= h - 0.5)
    c = np.clip(col, 0.0, w - 1.0)
    r = np.clip(row, 0.0, h - 1.0)
    c0 = np.minimum(np.floor(c).astype(np.int64), max(w - 2, 0))
    r0 = np.minimum(np.floor(r).astype(np.int64), max(h - 2, 0))
    c1 = np.minimum(c0 + 1, w - 1)
    r1 = np.minimum(r0 + 1, h - 1)
    fx = (c - c0).astype(np.float32)
    fy = (r - r0).astype(np.float32)
    if a.ndim == 3:
        fx = fx[..., None]
        fy = fy[..., None]
    top = a[r0, c0] * (1 - fx) + a[r0, c1] * fx
    bot = a[r1, c0] * (1 - fx) + a[r1, c1] * fx
    out = top * (1 - fy) + bot * fy
    m = inside[..., None] if a.ndim == 3 else inside
    return np.where(m, out, np.asarray(outside, np.float32)).astype(np.float32)


# ---- ramps ---------------------------------------------------------------------------

def smoothstep(e0, e1, x):
    t = np.clip((np.asarray(x, np.float64) - e0) / (e1 - e0), 0.0, 1.0)
    return t * t * (3.0 - 2.0 * t)


def _smoothstep_integral(t):
    """Integral of smoothstep(0, 1, s) ds from -inf to t (0 below, t - 1/2 above 1)."""
    t = np.asarray(t, np.float64)
    c = np.clip(t, 0.0, 1.0)
    inner = c ** 3 - 0.5 * c ** 4
    return np.where(t > 1.0, inner + (t - 1.0), inner)


def filtered_smoothstep(e0: float, e1: float, x, texel):
    """smoothstep(e0, e1, x) box-filtered over a texel `texel` wide (same units as x).

    A ramp narrower than a texel therefore integrates to the texel's true coverage instead of
    aliasing (research 04 section 2.1: the ramp is never sharper than one texel). Exact for a
    1-D box: the mean of the ramp over [x - texel/2, x + texel/2] from its antiderivative.
    """
    x = np.asarray(x, np.float64)
    w = float(e1 - e0)
    texel = np.maximum(np.asarray(texel, np.float64), 1e-9)
    if w <= 0:
        # A step: coverage of the box on the high side.
        return np.clip((x - e0) / texel + 0.5, 0.0, 1.0)
    a = (x - 0.5 * texel - e0) / w
    b = (x + 0.5 * texel - e0) / w
    return np.clip((_smoothstep_integral(b) - _smoothstep_integral(a)) * w / texel, 0.0, 1.0)


# ---- ground noise --------------------------------------------------------------------

def _lattice_hash(ix, iy, seed: int) -> np.ndarray:
    """A value in [-1, 1] per integer lattice point (integer mixing hash; deterministic everywhere)."""
    h = (ix.astype(np.int64) * 0x27D4EB2D + iy.astype(np.int64) * 0x165667B1 + seed * 0x3C6EF372) & 0xFFFFFFFF
    h = ((h ^ (h >> 15)) * 0x2C1B3C6D) & 0xFFFFFFFF
    h = ((h ^ (h >> 12)) * 0x297A2D39) & 0xFFFFFFFF
    h ^= h >> 15
    return (h & 0xFFFFFF).astype(np.float64) / float(0x7FFFFF) - 1.0


def value_noise(x, y, seed: int = 0) -> np.ndarray:
    """Smooth value noise on a unit lattice (quintic interpolation, C2), about [-1, 1]."""
    x = np.asarray(x, np.float64)
    y = np.asarray(y, np.float64)
    ix, iy = np.floor(x), np.floor(y)
    fx, fy = x - ix, y - iy
    ux = fx * fx * fx * (fx * (fx * 6.0 - 15.0) + 10.0)
    uy = fy * fy * fy * (fy * (fy * 6.0 - 15.0) + 10.0)
    a = _lattice_hash(ix, iy, seed)
    b = _lattice_hash(ix + 1, iy, seed)
    c = _lattice_hash(ix, iy + 1, seed)
    d = _lattice_hash(ix + 1, iy + 1, seed)
    return (a * (1 - ux) + b * ux) * (1 - uy) + (c * (1 - ux) + d * ux) * uy


def ground_noise(x_m, y_m, wavelengths_m, seed: int = 0, gain: float = 0.6, texel_m: float = 0.0) -> np.ndarray:
    """Band-limited fractal noise of ground position (metres in some projected CRS), roughly in [-1, 1].

    A sum of value-noise octaves at `wavelengths_m` with amplitudes 1, gain, gain^2 ... Each octave fades out
    as its wavelength drops from 4 to 2 texels (texel_m > 0), so a coarse level gets the same noise without the
    detail it cannot hold instead of an aliased version of it: the value at a point is level-consistent down
    to what each level can represent. Normalised so that about 95 % of values fall in [-1, 1].
    """
    x_m = np.asarray(x_m, np.float64)
    y_m = np.asarray(y_m, np.float64)
    out = np.zeros(np.broadcast(x_m, y_m).shape, np.float64)
    amp, norm = 1.0, 0.0
    for i, lam in enumerate(wavelengths_m):
        lam = float(lam)
        w = amp * (smoothstep(2.0, 4.0, lam / texel_m) if texel_m > 0 else 1.0)
        if np.any(w > 0):
            # Each octave gets its own offset and seed, so lattice points of different octaves never line up.
            out += w * value_noise(x_m / lam + 0.371 * (i + 1), y_m / lam - 0.613 * (i + 1), seed + 101 * i)
        norm += amp
        amp *= gain
    # One octave of value noise has a standard deviation of about 0.29; a sum of n octaves a bit less than that
    # times sqrt(sum amp^2). 0.55 * sum(amp) puts the 2-sigma band near +-1 for the usual 4-6 octaves.
    return out / (0.55 * norm) if norm > 0 else out


# ---- distance transforms -------------------------------------------------------------

def inside_distance(mask: np.ndarray, cell_m) -> np.ndarray:
    """Distance (m) from each True cell to the nearest False cell (0 on False cells).

    cell_m is the cell size, a scalar or (dy, dx). Cells on the array border count as having
    outside beyond them only if the caller pads; here the border is NOT an edge.
    """
    from scipy import ndimage
    if not mask.any():
        return np.zeros(mask.shape, np.float32)
    if mask.all():
        return np.full(mask.shape, np.float32(1e9))
    sampling = cell_m if np.ndim(cell_m) else (cell_m, cell_m)
    return ndimage.distance_transform_edt(mask, sampling=sampling).astype(np.float32)


def signed_distance(mask_positive: np.ndarray, cell_m) -> np.ndarray:
    """Signed distance to the mask boundary: positive inside `mask_positive`, negative outside.

    The boundary sits halfway between cell centres, so each side's EDT is shifted by half a cell.
    """
    pos = inside_distance(mask_positive, cell_m)
    neg = inside_distance(~mask_positive, cell_m)
    half = 0.5 * (float(np.mean(cell_m)))
    return np.where(mask_positive, pos - half, -(neg - half)).astype(np.float32)


def disk(radius_cells: float) -> np.ndarray:
    r = int(np.ceil(radius_cells))
    y, x = np.mgrid[-r:r + 1, -r:r + 1]
    return (x * x + y * y) <= radius_cells * radius_cells + 1e-9


def masked_lowpass_ratio(num: np.ndarray, den: np.ndarray, mask: np.ndarray, sigma_cells: float,
                         min_support: float = 0.3):
    """Per-channel LP[num·m] / LP[den·m] with a Gaussian low-pass (normalised convolution).

    Returns (ratio (H, W, C), confidence (H, W)) where confidence = clamp(LP[m] / min_support, 0, 1):
    the ratio is only trusted where enough masked samples sit within about sigma.
    """
    from scipy import ndimage
    m = mask.astype(np.float32)
    lm = ndimage.gaussian_filter(m, sigma_cells, mode="nearest")
    out = np.ones(num.shape, np.float32)
    for c in range(num.shape[-1]):
        a = ndimage.gaussian_filter(num[..., c] * m, sigma_cells, mode="nearest")
        b = ndimage.gaussian_filter(den[..., c] * m, sigma_cells, mode="nearest")
        with np.errstate(divide="ignore", invalid="ignore"):
            r = np.where(b > 1e-6, a / np.maximum(b, 1e-6), 1.0)
        out[..., c] = r
    conf = np.clip(lm / min_support, 0.0, 1.0).astype(np.float32)
    return out, conf
