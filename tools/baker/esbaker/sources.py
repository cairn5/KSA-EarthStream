"""Source rasters as linear-light, premultiplied RGBA mip chains.

Every source exposes the same thing to the resampler: `read(mip, r0, r1, c0, c1)` returning
float32 (h, w, 4) premultiplied linear RGBA, zero (transparent) outside the raster.

Mip 0 is decoded on the fly from the original file with windowed reads. Mips 1.. are
2x2 box filters in linear light, built once into .npy memmaps under the work directory
and keyed by the source signature, so reruns reuse them. Doing the box filter ourselves
(instead of trusting the files' own overviews) keeps every averaging step in linear light
and with coverage weighting.
"""
from __future__ import annotations

import hashlib
import json
import math
import os
import re
import warnings
from dataclasses import dataclass, field

import numpy as np
import rasterio
from affine import Affine
from rasterio.windows import Window

from . import colour
from .datum import Georef

MIP_DTYPE = np.float16
MIN_MIP_SIZE = 8   # stop the chain once either side drops below this
STRIP_ROWS = 512   # mip-0 rows decoded per strip while building mip 1


def file_signature(paths) -> str:
    """Cheap identity of a set of files: name, size and mtime. Changes force a rebake."""
    h = hashlib.sha1()
    for p in sorted(paths):
        st = os.stat(p)
        h.update(f"{os.path.basename(p)}|{st.st_size}|{int(st.st_mtime)}".encode())
    return h.hexdigest()[:16]


@dataclass
class Source:
    """Base class. Subclasses implement `_decode(r0, r1, c0, c1)` for an in-bounds mip-0 window."""

    name: str
    paths: list
    crs: str                 # anything pyproj understands
    transform: Affine        # mip-0 pixel (col, row) of the *cropped* raster -> CRS x, y (corner convention)
    width: int
    height: int
    kind: str = "generic"
    datum_shift: str = "none"         # see datum.SHIFTS
    datum_epoch: float | None = None  # decimal year of the imagery, for time-dependent shifts
    _mips: dict = field(default_factory=dict, repr=False)
    _georef: object = field(default=None, repr=False)

    # ---- identity -------------------------------------------------------------------
    @property
    def signature(self) -> str:
        return f"{self.name}:{file_signature(self.paths)}"

    def mip_dir(self, work_root: str) -> str:
        sig = file_signature(self.paths)
        safe = re.sub(r"[^A-Za-z0-9_.-]", "_", self.name)
        return os.path.join(work_root, f"{safe}-{sig}")

    # ---- geometry -------------------------------------------------------------------
    @property
    def georef(self) -> Georef:
        if self._georef is None:
            self._georef = Georef(self.crs, self.datum_shift, self.datum_epoch)
        return self._georef

    @property
    def is_geographic(self) -> bool:
        return self.georef.is_identity

    def lonlat_to_pixel(self, lon, lat):
        """WGS84 lon/lat (deg) -> continuous mip-0 (col, row); pixel centres sit at i + 0.5."""
        x, y = self.georef.forward(lon, lat)
        inv = ~self.transform
        col = inv.a * x + inv.b * y + inv.c
        row = inv.d * x + inv.e * y + inv.f
        return col, row

    def latlon_bounds(self, n: int = 33):
        """(lat_min, lat_max, lon_min, lon_max) from a densified outline and interior grid."""
        lat, lon = self.footprint_points(n)
        return float(lat.min()), float(lat.max()), float(lon.min()), float(lon.max())

    def footprint_points(self, n: int = 33):
        """Lat/lon of an n x n grid spanning the raster (outline included)."""
        cc, rr = np.meshgrid(np.linspace(0, self.width, n), np.linspace(0, self.height, n))
        x, y = self.transform @ (cc.ravel(), rr.ravel())
        lon, lat = self.georef.inverse(x, y)
        return np.asarray(lat), np.asarray(lon)

    def mip_shape(self, m: int) -> tuple[int, int]:
        h, w = self.height, self.width
        for _ in range(m):
            h, w = (h + 1) // 2, (w + 1) // 2
        return h, w

    def mip_count(self) -> int:
        m = 0
        while min(self.mip_shape(m + 1)) >= MIN_MIP_SIZE:
            m += 1
        return m + 1

    def __getstate__(self):
        """Pickle for worker processes without open files, memmaps or transformers;
        each process reopens them lazily (memmaps via open_mips)."""
        st = self.__dict__.copy()
        for k in ("_ds", "_img"):
            if k in st:
                st[k] = None
        st["_mips"] = {}
        return st

    def close(self):
        """Release open file handles (subclasses keep them lazily per process)."""
        ds = getattr(self, "_ds", None)
        for d in (ds if isinstance(ds, list) else [ds]):
            if d is not None:
                d.close()
        if ds is not None:
            self._ds = None
        self._mips = {}

    # ---- pixel access ---------------------------------------------------------------
    def _decode(self, r0, r1, c0, c1) -> np.ndarray:
        raise NotImplementedError

    def read(self, m: int, r0: int, r1: int, c0: int, c1: int) -> np.ndarray:
        """Premultiplied linear RGBA float32 for mip `m` rows [r0, r1) x cols [c0, c1)."""
        h, w = self.mip_shape(m)
        out = np.zeros((r1 - r0, c1 - c0, 4), np.float32)
        rr0, rr1, cc0, cc1 = max(r0, 0), min(r1, h), max(c0, 0), min(c1, w)
        if rr0 >= rr1 or cc0 >= cc1:
            return out
        if m == 0:
            block = self._decode(rr0, rr1, cc0, cc1)
        else:
            block = self._mips[m][rr0:rr1, cc0:cc1].astype(np.float32)
        out[rr0 - r0:rr1 - r0, cc0 - c0:cc1 - c0] = block
        return out

    def open_mips(self, work_root: str) -> bool:
        """Memory-map an already built chain. Returns False if it is missing or incomplete."""
        d = self.mip_dir(work_root)
        if not os.path.exists(os.path.join(d, "complete.json")):
            return False
        for m in range(1, self.mip_count()):
            self._mips[m] = np.load(os.path.join(d, f"mip{m}.npy"), mmap_mode="r")
        return True


def box2(block: np.ndarray) -> np.ndarray:
    """2x2 box filter of premultiplied RGBA; odd edges are padded with transparent."""
    h, w = block.shape[:2]
    if h % 2 or w % 2:
        padded = np.zeros((h + h % 2, w + w % 2, block.shape[2]), np.float32)
        padded[:h, :w] = block
        block = padded
    b = block.astype(np.float32)
    return 0.25 * (b[0::2, 0::2] + b[1::2, 0::2] + b[0::2, 1::2] + b[1::2, 1::2])


# ---- mip-chain building (called from worker processes) ----------------------------------

def mip1_strip_tasks(src: Source):
    """Row ranges of mip 1 that can be built independently."""
    h1, _ = src.mip_shape(1)
    step = STRIP_ROWS // 2
    return [(r, min(r + step, h1)) for r in range(0, h1, step)]


def create_mip_files(src: Source, work_root: str):
    d = src.mip_dir(work_root)
    os.makedirs(d, exist_ok=True)
    for m in range(1, src.mip_count()):
        h, w = src.mip_shape(m)
        np.lib.format.open_memmap(os.path.join(d, f"mip{m}.npy"), mode="w+", dtype=MIP_DTYPE, shape=(h, w, 4)).flush()


def build_mip1_strip(src: Source, work_root: str, r_lo: int, r_hi: int):
    """Fill mip-1 rows [r_lo, r_hi) from mip 0."""
    d = src.mip_dir(work_root)
    mm = np.load(os.path.join(d, "mip1.npy"), mmap_mode="r+")
    w0 = src.width
    block = src.read(0, 2 * r_lo, 2 * r_hi, 0, w0 + (w0 % 2))
    mm[r_lo:r_hi] = box2(block).astype(MIP_DTYPE)
    mm.flush()


def finish_mips(src: Source, work_root: str):
    """Mips 2.. from mip 1 (small, so done in one go), then mark the chain complete."""
    d = src.mip_dir(work_root)
    os.makedirs(d, exist_ok=True)
    prev = np.load(os.path.join(d, "mip1.npy"), mmap_mode="r") if src.mip_count() > 1 else None
    for m in range(2, src.mip_count()):
        cur = box2(np.asarray(prev, dtype=np.float32))
        mm = np.load(os.path.join(d, f"mip{m}.npy"), mmap_mode="r+")
        mm[:] = cur.astype(MIP_DTYPE)
        mm.flush()
        prev = mm
    with open(os.path.join(d, "complete.json"), "w") as f:
        json.dump({"source": src.name, "mips": src.mip_count(), "shape0": [src.height, src.width]}, f)


# ---- concrete source kinds --------------------------------------------------------------

class RGB8Source(Source):
    """8-bit sRGB-ish aerial orthoimagery (NOAA, NAIP): bands 1-3, GDAL mask for coverage."""

    def __init__(self, name, path, bands=(1, 2, 3), datum_shift="none", datum_epoch=None):
        with rasterio.open(path) as ds:
            super().__init__(name=name, paths=[path], crs=ds.crs.to_wkt(), transform=ds.transform,
                             width=ds.width, height=ds.height, kind="rgb8",
                             datum_shift=datum_shift, datum_epoch=datum_epoch)
        self.bands = tuple(bands)
        self._ds = None

    def _decode(self, r0, r1, c0, c1):
        if self._ds is None:
            self._ds = rasterio.open(self.paths[0])
        win = Window(c0, r0, c1 - c0, r1 - r0)
        rgb = self._ds.read(self.bands, window=win)              # (3, h, w) uint8
        mask = self._ds.dataset_mask(window=win)                 # 0 only where every band is nodata
        a = (mask > 0).astype(np.float32)
        lin = colour.SRGB8_TO_LINEAR[rgb]                        # (3, h, w)
        out = np.empty((r1 - r0, c1 - c0, 4), np.float32)
        out[..., :3] = np.moveaxis(lin, 0, -1) * a[..., None]
        out[..., 3] = a
        return out


class ReflectanceSource(Source):
    """Three single-band uint16 reflectance files (OpenLandMap Landsat ARD v2 tiles).

    Values are kept as reflectance (linear light); the true-colour tone curve is applied
    per output texel after filtering. Pixels equal to nodata are transparent (water).
    The 2-px tile overlap is cropped by snapping to the 1-degree cell that the tile covers.
    """

    def __init__(self, name, paths_rgb, scale: float):
        with rasterio.open(paths_rgb[0]) as ds:
            t, w, h, crs, nodata = ds.transform, ds.width, ds.height, ds.crs, ds.nodata
        col0, row0, col1, row1 = _snap_to_degree_cell(t, w, h)
        crop_t = t @ Affine.translation(col0, row0)
        super().__init__(name=name, paths=list(paths_rgb), crs=crs.to_wkt(), transform=crop_t,
                         width=col1 - col0, height=row1 - row0, kind="reflectance")
        self.offset = (row0, col0)
        self.nodata = nodata
        self.scale = scale
        self._ds = None


    def _decode(self, r0, r1, c0, c1):
        if self._ds is None:
            self._ds = [rasterio.open(p) for p in self.paths]
        ro, co = self.offset
        win = Window(c0 + co, r0 + ro, c1 - c0, r1 - r0)
        bands = [ds.read(1, window=win) for ds in self._ds]
        valid = np.ones(bands[0].shape, bool)
        for ds, b in zip(self._ds, bands):
            if ds.nodata is not None:
                valid &= b != ds.nodata
        a = valid.astype(np.float32)
        out = np.empty((r1 - r0, c1 - c0, 4), np.float32)
        for i, b in enumerate(bands):
            out[..., i] = b.astype(np.float32) * self.scale * a
        out[..., 3] = a
        return out


def _snap_to_degree_cell(t: Affine, w: int, h: int):
    """Pixel window (col0, row0, col1, row1) of the whole-degree cell a tile was cut for."""
    lon0, lat0 = t @ (0, 0)
    lon1, lat1 = t @ (w, h)
    cell_lon = round((lon0 + lon1) / 2 - 0.5)
    cell_lat = round((min(lat0, lat1) + max(lat0, lat1)) / 2 - 0.5)
    inv = ~t
    c0, r0 = inv @ (cell_lon, cell_lat + 1)
    c1, r1 = inv @ (cell_lon + 1, cell_lat)
    col0, col1 = sorted((int(round(c0)), int(round(c1))))
    row0, row1 = sorted((int(round(r0)), int(round(r1))))
    return max(col0, 0), max(row0, 0), min(col1, w), min(row1, h)


class GibsTileSource(Source):
    """One 512 px EPSG:4326 PNG tile of the GIBS 500m TileMatrixSet at level 7.

    Tile (row, col) spans lon -180 + col*2.25 .. +2.25 and lat 90 - row*2.25 .. -2.25.

    GIBS styles VIIRS_Night_Lights as an overlay: grey R=G=B plus an alpha, both rising with
    radiance (empirically R ~ 255 (A/255)^1.8), and alpha 0 where it is dark. So alpha is
    brightness, not coverage. We take the tile composited over black, R*A/255^2, as the
    display value, decode it as sRGB to get a linear-light brightness to filter in, and
    give every texel full coverage: a dark texel is data (no lights), not a hole.
    """

    TILE_DEG = 2.25
    TILE_PX = 512

    def __init__(self, name, path, row: int, col: int):
        px = self.TILE_DEG / self.TILE_PX
        t = Affine(px, 0, -180.0 + col * self.TILE_DEG, 0, -px, 90.0 - row * self.TILE_DEG)
        super().__init__(name=name, paths=[path], crs="EPSG:4326", transform=t,
                         width=self.TILE_PX, height=self.TILE_PX, kind="gibs")
        self._img = None

    def _load(self):
        from PIL import Image
        with Image.open(self.paths[0]) as im:
            arr = np.asarray(im.convert("RGBA"))
        if arr.shape[:2] != (self.TILE_PX, self.TILE_PX):
            raise ValueError(f"{self.paths[0]}: expected {self.TILE_PX}px tile, got {arr.shape[:2]}")
        self._img = gibs_overlay_to_linear(arr)

    def _decode(self, r0, r1, c0, c1):
        if self._img is None:
            self._load()
        return self._img[r0:r1, c0:c1]


def gibs_overlay_to_linear(rgba8: np.ndarray) -> np.ndarray:
    """GIBS night overlay RGBA8 (h, w, 4) -> premultiplied linear RGBA float32, alpha 1."""
    over_black = rgba8[..., 0].astype(np.float32) * rgba8[..., 3].astype(np.float32) / (255.0 * 255.0)
    lin = colour.srgb_to_linear(over_black)
    img = np.empty(rgba8.shape[:2] + (4,), np.float32)
    img[..., :3] = lin[..., None]
    img[..., 3] = 1.0
    return img


class ArraySource(Source):
    """In-memory premultiplied linear RGBA raster; used for synthetic test layers."""

    def __init__(self, name, array: np.ndarray, crs: str, transform: Affine, fingerprint: str):
        super().__init__(name=name, paths=[], crs=crs, transform=transform,
                         width=array.shape[1], height=array.shape[0], kind="array")
        self.array = array.astype(np.float32)
        self.fingerprint = fingerprint

    @property
    def signature(self) -> str:
        return f"{self.name}:{self.fingerprint}"

    def mip_dir(self, work_root: str) -> str:
        return os.path.join(work_root, f"{self.name}-{self.fingerprint}")

    def _decode(self, r0, r1, c0, c1):
        return self.array[r0:r1, c0:c1]


def footprint_m_per_px(src: Source) -> float:
    """Approximate ground size of a mip-0 pixel, for logging only."""
    if src.is_geographic:
        lat = np.radians(np.mean(src.latlon_bounds()[:2]))
        return abs(src.transform.a) * 111_320.0 * math.sqrt(math.cos(lat))
    return math.sqrt(abs(src.transform.a * src.transform.e))


warnings.filterwarnings("ignore", category=rasterio.errors.NotGeoreferencedWarning)
