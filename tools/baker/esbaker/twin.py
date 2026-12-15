"""Python twin of the C# on-demand page bake (design 10 section 4, build section 10.4).

The C# baker (`src/EarthStream.Bake/Bake/`) reads cloud-optimised GeoTIFFs by their own overview
levels and bakes one page at a time. This module renders the same page key from the same files with
esbaker's own pieces, so the two can be compared texel by texel:

  - the page -> source mapping is `resample.PageMapping` (control grid every 4 texels);
  - the filter is `choose_filter_coarse` below and `resample.sample` (Catmull-Rom on mip 0, or S x S
    bilinear sub-samples on an overview), with the clamps of `resample.reproject`. Unlike the offline
    `resample.choose_filter`, it takes the coarsest overview whose pixel is at most the texel
    (mip = floor(log2 f), S = ceil(f / 2^mip), 1 or 2), because on demand every source byte is fetched;
  - the tone is `colour.reflectance_tone` per channel as `layers.Layer.display_linear` applies it,
    then `colour.linear_to_srgb`, `colour.quantise8` and `engine.fill_transparent` as `engine.render_page`.

What differs from `resample.reproject`, on purpose, because the on-demand bake has no mip chain of its
own: the levels are the file's own overviews (read with rasterio's `overview_level`), and the scale from
mip-0 pixels to a level's pixels is that level's size ratio per axis (GDAL's convention for overviews:
5021 px -> 2511 px is not exactly a half). `reproject_levels` below is `resample.reproject` with only
that changed. No colour fit, no feather, no water cut, no sea fill (section 10.4 does not have them).

Sources (design 10 section 1):
  - ESA WorldCover 2021 S2 RGBNIR: 1 x 1 degree tiles named by the SW corner, EPSG:4326, uint16
    B04, B03, B02, B08, nodata 0, reflectance x 10000 (the files' own band scale is 0.0001).
  - Sentinel-2 L2A 120 m mosaic: one file per UTM zone + MGRS latitude band + band, UTM on WGS84,
    uint16, nodata 0, reflectance x 10000. Northern bands from period 2020/7/12, southern 2020/1/11.
  - a generic single COG with an EPSG code and a datum shift (NOAA, NAIP later).
"""
from __future__ import annotations

import math
import os
from dataclasses import dataclass, field
from typing import Callable

import numpy as np
import rasterio
from rasterio.windows import Window

from . import colour, resample
from .datum import Georef
from .pages import PAGE_SIZE, Page, page_latlon_bounds

WORLDCOVER_URL = ("https://esa-worldcover-s2.s3.eu-central-1.amazonaws.com/rgbnir/2021/{ns}{alat:02d}/"
                  "ESA_WorldCover_10m_2021_v200_{ns}{alat:02d}{ew}{alon:03d}_S2RGBNIR.tif")
MOSAIC_BASE = "https://sentinel-s2-l2a-mosaic-120.s3.amazonaws.com"
MOSAIC_NORTH_PERIOD = "2020/7/12"
MOSAIC_SOUTH_PERIOD = "2020/1/11"
MGRS_BANDS = "CDEFGHJKLMNPQRSTUVWX"   # 8 degrees each from -80; X is 72..84
REFLECTANCE_SCALE = 1.0e-4             # both sources: DN / 10000

# gulf_landsat202507's tone in config/layers.toml, used as the starting point for Sentinel-2
# (fitting a proper Sentinel-2 tone is a later task).
DEFAULT_TONE = {"gain": 3.2, "black": (0.010, 0.012, 0.020), "exposure_gamma": 0.92, "knee": 0.80}

MARGIN = 3              # resample.reproject's kernel margin around the window
COLOUR_CEIL = 4.0       # resample._COLOUR_CEIL
ALPHA_EPS = 0.5 / 255.0  # engine.ALPHA_EPS
MAX_WINDOW_SIDE = 8192  # a window larger than this means a planning bug, not a page


# ---- rasters --------------------------------------------------------------------------------

@dataclass
class CogRaster:
    """One raster grid read from one multi-band file or several single-band files.

    Channel c comes from `paths[c]` band `bands[c]` when there are several files, else from
    `paths[0]` band `bands[c]` (bands are 1-based, as rasterio counts them).
    encoding "reflectance": value * scale; "srgb8": 8-bit sRGB decoded to linear.
    A pixel is valid (alpha 1) when no channel equals nodata (no nodata: always valid).
    """

    name: str
    paths: list
    bands: tuple
    encoding: str = "reflectance"
    scale: float = REFLECTANCE_SCALE
    nodata: float | None = 0.0
    epsg: int | None = None
    datum_shift: str = "none"
    datum_epoch: float | None = None
    _georef: Georef | None = field(default=None, repr=False)

    def __post_init__(self):
        with rasterio.open(self.paths[0]) as ds:
            self.transform = ds.transform
            self.width, self.height = ds.width, ds.height
            ovr = ds.overviews(1)
            file_epsg = ds.crs.to_epsg() if ds.crs else None
        self.epsg = self.epsg or file_epsg
        if self.epsg is None:
            raise ValueError(f"{self.paths[0]}: no EPSG code")
        self.level_shapes = [(self.height, self.width)]
        for k in range(len(ovr)):
            with rasterio.open(self.paths[0], overview_level=k) as o:
                self.level_shapes.append((o.height, o.width))

    @property
    def georef(self) -> Georef:
        if self._georef is None:
            self._georef = Georef(f"EPSG:{self.epsg}", self.datum_shift, self.datum_epoch)
        return self._georef

    def lonlat_to_pixel(self, lon, lat):
        """WGS84 lon/lat -> continuous mip-0 (col, row), pixel centres at i + 0.5 (as sources.Source)."""
        x, y = self.georef.forward(lon, lat)
        inv = ~self.transform
        return inv.a * x + inv.b * y + inv.c, inv.d * x + inv.e * y + inv.f

    def level_scale(self, lvl: int) -> tuple[float, float]:
        """(x, y) factors from mip-0 pixel coordinates to level `lvl` pixel coordinates."""
        h, w = self.level_shapes[lvl]
        return w / self.width, h / self.height

    def level_for_mip(self, mip: int) -> int:
        """The coarsest file level whose nominal decimation round(log2(w0 / w)) is at most `mip`.

        Nominal, because overview sizes are rounded either way: GDAL makes 5021 -> 2511, the 120 m
        mosaic has 5021 -> 2510 (a factor of 2.0004, resampled by that ratio, checked on the live file).
        """
        best = 0
        for lvl, (h, w) in enumerate(self.level_shapes):
            if round(math.log2(self.width / w)) <= mip:
                best = lvl
        return best

    def read(self, lvl: int, r0: int, r1: int, c0: int, c1: int) -> np.ndarray:
        """Premultiplied linear RGBA float32 of level `lvl`, rows [r0, r1) x cols [c0, c1); zero outside."""
        h, w = self.level_shapes[lvl]
        out = np.zeros((r1 - r0, c1 - c0, 4), np.float32)
        rr0, rr1, cc0, cc1 = max(r0, 0), min(r1, h), max(c0, 0), min(c1, w)
        if rr0 >= rr1 or cc0 >= cc1:
            return out
        win = Window(cc0, rr0, cc1 - cc0, rr1 - rr0)
        kw = {} if lvl == 0 else {"overview_level": lvl - 1}
        chans = []
        if len(self.paths) == 1:
            with rasterio.open(self.paths[0], **kw) as ds:
                chans = list(ds.read(list(self.bands), window=win))
        else:
            for p, b in zip(self.paths, self.bands):
                with rasterio.open(p, **kw) as ds:
                    chans.append(ds.read(b, window=win))
        valid = np.ones(chans[0].shape, bool)
        if self.nodata is not None:
            for c in chans:
                valid &= c != self.nodata
        a = valid.astype(np.float32)
        block = np.empty(chans[0].shape + (4,), np.float32)
        for i, c in enumerate(chans):
            if self.encoding == "reflectance":
                block[..., i] = c.astype(np.float32) * self.scale * a
            elif self.encoding == "srgb8":
                block[..., i] = colour.SRGB8_TO_LINEAR[c] * a
            else:
                raise ValueError(f"unknown encoding {self.encoding!r}")
        block[..., 3] = a
        out[rr0 - r0:rr1 - r0, cc0 - c0:cc1 - c0] = block
        return out


# ---- which files a page needs ---------------------------------------------------------------

def page_bounds(page: Page):
    """(lat_min, lat_max, lon_min, lon_max) with the gutter; lon unwrapped round the page centre."""
    return page_latlon_bounds(page, gutter=True)


def worldcover_urls(page: Page) -> list[str]:
    lat0, lat1, lon0, lon1 = page_bounds(page)
    out = []
    for la in range(math.floor(lat0), math.floor(lat1) + 1):
        if la < -90 or la > 89:
            continue
        for lo in range(math.floor(lon0), math.floor(lon1) + 1):
            low = (lo + 180) % 360 - 180
            out.append(WORLDCOVER_URL.format(ns="N" if la >= 0 else "S", alat=abs(la),
                                             ew="E" if low >= 0 else "W", alon=abs(low)))
    return out


def mgrs_band_index(lat: float) -> int:
    return min(max(int(math.floor((lat + 80.0) / 8.0)), 0), len(MGRS_BANDS) - 1)


def mosaic_cells(page: Page) -> list[tuple[str, str]]:
    """(period, '<zone:02><band>') grid cells under the page, with the Norway/Svalbard exceptions."""
    lat0, lat1, lon0, lon1 = page_bounds(page)
    cells = []
    for bi in range(mgrs_band_index(max(lat0, -80.0)), mgrs_band_index(min(lat1, 84.0)) + 1):
        band = MGRS_BANDS[bi]
        zones = set()
        for k in range(int(math.floor((lon0 + 180.0) / 6.0)), int(math.floor((lon1 + 180.0) / 6.0)) + 1):
            zones.add(k % 60 + 1)
        if band == "V" and lon1 >= 0.0 and lon0 < 12.0:
            zones |= {31, 32}
        if band == "X" and lon1 >= 0.0 and lon0 < 42.0:
            zones |= {31, 33, 35, 37}
        period = MOSAIC_NORTH_PERIOD if band >= "N" else MOSAIC_SOUTH_PERIOD
        for z in sorted(zones):
            cells.append((period, f"{z:02d}{band}"))
    return cells


def mosaic_urls(period: str, cell: str) -> list[str]:
    return [f"{MOSAIC_BASE}/{period}/{cell}/{b}.tif" for b in ("B04", "B03", "B02")]


Opener = Callable[[str], "str | None"]


def map_opener(mapping: dict[str, str]) -> Opener:
    """URL -> local path from a mapping; unmapped URLs are missing (as a 404)."""
    return lambda url: mapping.get(url)


def live_opener(url: str) -> str | None:
    """URL -> GDAL /vsicurl/ path, or None when the file does not exist."""
    import urllib.error
    import urllib.request
    try:
        req = urllib.request.Request(url, method="HEAD", headers={"User-Agent": "earthstream-twin/0.1"})
        urllib.request.urlopen(req, timeout=30).close()
    except urllib.error.HTTPError as e:
        if e.code in (403, 404, 410):
            return None
        raise
    return "/vsicurl/" + url


def worldcover_rasters(page: Page, opener: Opener) -> list[CogRaster]:
    out = []
    for url in worldcover_urls(page):
        p = opener(url)
        if p is not None:
            out.append(CogRaster(url, [p], (1, 2, 3), "reflectance", REFLECTANCE_SCALE, 0.0, epsg=4326))
    return out


def mosaic_rasters(page: Page, opener: Opener) -> list[CogRaster]:
    out = []
    for period, cell in mosaic_cells(page):
        urls = mosaic_urls(period, cell)
        paths = [opener(u) for u in urls]
        if any(p is None for p in paths):
            continue
        out.append(CogRaster(f"{MOSAIC_BASE}/{period}/{cell}", paths, (1, 1, 1), "reflectance",
                             REFLECTANCE_SCALE, 0.0))
    return out


# ---- the bake -------------------------------------------------------------------------------

@dataclass
class Plan:
    """How one raster is sampled for one page (C# BakePlan's twin)."""
    sub: int
    mip: int
    kernel: str
    footprint: float
    level: int
    r_lo: int
    r_hi: int
    c_lo: int
    c_hi: int


def choose_filter_coarse(footprint: float, max_sub: int):
    """The on-demand filter (C# Resampler.ChooseFilterCoarse). -> (sub, mip, kernel)."""
    if footprint <= 1.0:
        return 1, 0, "cubic"
    mip = max(0, int(math.floor(math.log2(footprint) + 1e-9)))
    sub = min(max_sub, max(1, int(math.ceil(footprint / 2.0 ** mip - 1e-9))))
    return sub, mip, "linear"


def plan_raster(page: Page, raster: CogRaster, max_sub: int = 4, mapping=None):
    """-> (mapping, Plan or None when the page misses the raster)."""
    mp = mapping or resample.PageMapping(page, raster)
    fp = mp.footprint()
    sub, mip, kernel = choose_filter_coarse(fp, max_sub)
    lvl = raster.level_for_mip(mip)
    sx, sy = raster.level_scale(lvl)
    c_lo = math.floor(mp.col.min() * sx) - MARGIN
    c_hi = math.ceil(mp.col.max() * sx) + MARGIN
    r_lo = math.floor(mp.row.min() * sy) - MARGIN
    r_hi = math.ceil(mp.row.max() * sy) + MARGIN
    h, w = raster.level_shapes[lvl]
    if c_hi < 0 or r_hi < 0 or c_lo > w or r_lo > h:
        return mp, None
    if c_hi - c_lo > MAX_WINDOW_SIDE or r_hi - r_lo > MAX_WINDOW_SIDE:
        raise ValueError(f"{raster.name}: window {c_hi - c_lo} x {r_hi - r_lo} for {page}")
    return mp, Plan(sub, mip, kernel, fp, lvl, r_lo, r_hi, c_lo, c_hi)


def reproject_levels(page: Page, raster: CogRaster, max_sub: int = 4):
    """`resample.reproject` on the file's own levels. -> (premultiplied RGBA (256, 256, 4) or None, Plan or None)."""
    mp, pl = plan_raster(page, raster, max_sub)
    if pl is None:
        return None, None
    win = raster.read(pl.level, pl.r_lo, pl.r_hi, pl.c_lo, pl.c_hi)
    if not np.any(win[..., 3]):
        return None, pl
    sx, sy = raster.level_scale(pl.level)
    sub = pl.sub
    out = np.empty((PAGE_SIZE, PAGE_SIZE, 4), np.float32)
    for r0 in range(0, PAGE_SIZE, resample.ROW_BLOCK):
        rows = slice(r0 * sub, (r0 + resample.ROW_BLOCK) * sub)
        col, row = mp.sample_points(sub, rows)
        vals = resample.sample(win, col * sx - pl.c_lo, row * sy - pl.r_lo, pl.kernel)
        if sub > 1:
            hh = vals.shape[0] // sub
            vals = vals.reshape(hh, sub, PAGE_SIZE, sub, 4).mean(axis=(1, 3))
        out[r0:r0 + resample.ROW_BLOCK] = vals
    np.clip(out[..., 3], 0.0, 1.0, out=out[..., 3])
    np.clip(out[..., :3], 0.0, None, out=out[..., :3])
    np.minimum(out[..., :3], out[..., 3:4] * COLOUR_CEIL, out=out[..., :3])
    return out, pl


def display_linear(rgb: np.ndarray, tone: dict | None) -> np.ndarray:
    """Layer.display_linear for encoding "reflectance" (tone given) or "srgb" (tone None)."""
    if tone is None:
        return rgb
    black = np.asarray(tone.get("black", (0, 0, 0)), np.float32)
    out = np.empty_like(rgb)
    for ch in range(3):
        out[..., ch] = colour.reflectance_tone(rgb[..., ch], tone["gain"], float(black[ch]),
                                               tone.get("knee", 0.8), tone.get("exposure_gamma", 1.0))
    return out


def render(page: Page, rasters: list[CogRaster], tone: dict | None, max_sub: int = 4):
    """RGBA8 (256, 256, 4) or None, and the per-raster plans. engine.composite + engine.render_page
    without colour fits, alpha factors or sea fill."""
    from .engine import fill_transparent
    acc = np.zeros((PAGE_SIZE, PAGE_SIZE, 4), np.float32)
    plans = []
    any_data = False
    for r in rasters:
        img, pl = reproject_levels(page, r, max_sub)
        plans.append((r.name, pl))
        if img is not None:
            acc += img
            any_data = True
    if not any_data:
        return None, plans
    a = acc[..., 3]
    rgb = acc[..., :3] / np.maximum(a, 1e-6)[..., None]
    alpha = np.minimum(a, 1.0)
    if alpha.max() < ALPHA_EPS:
        return None, plans
    enc = colour.linear_to_srgb(display_linear(rgb, tone))
    a8 = colour.quantise8(alpha)
    if not a8.any():
        return None, plans
    enc = fill_transparent(enc, a8 > 0)
    out = np.empty((PAGE_SIZE, PAGE_SIZE, 4), np.uint8)
    out[..., :3] = colour.quantise8(enc)
    out[..., 3] = a8
    return out, plans


def parse_key(text: str) -> Page:
    """'f3/L12/971_1803' (Page's own str) or 'f3/L12/971/1803' or '3,12,971,1803'."""
    t = text.replace("f", "").replace("L", "").replace("_", "/").replace(",", "/")
    f, lvl, x, y = (int(s) for s in t.split("/"))
    return Page(f, lvl, x, y)


def save_png(path: str, rgba: np.ndarray):
    from PIL import Image
    os.makedirs(os.path.dirname(os.path.abspath(path)), exist_ok=True)
    Image.fromarray(rgba, "RGBA").save(path)
