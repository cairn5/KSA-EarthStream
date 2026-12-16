"""Viewer layers: discovery of raw/baked data, and rendering any mercator box to RGBA.

Every layer answers the same questions: is it available, where is it, what is its cache
signature, and what does a given EPSG:3857 box look like. Raw files are looked up through
a small on-disk index of their lon/lat bounds, re-scanned every few seconds so files that
finish downloading while the server runs appear without a restart.
"""

import glob
import hashlib
import json
import math
import os
import re
import threading
import time

os.environ.setdefault("GDAL_CACHEMAX", "512")
os.environ.setdefault("GDAL_DISABLE_READDIR_ON_OPEN", "EMPTY_DIR")

import numpy as np  # noqa: E402
import rasterio  # noqa: E402
from rasterio.enums import Resampling  # noqa: E402
from rasterio.transform import from_bounds as transform_from_bounds  # noqa: E402
from rasterio.transform import from_origin  # noqa: E402
from rasterio.warp import reproject, transform_bounds  # noqa: E402
from rasterio.windows import Window  # noqa: E402

from . import cube, datum, pyramid, style, webmerc  # noqa: E402
from .log import log  # noqa: E402,F401 - re-exported for serve.py / render_previews.py

MERC = "EPSG:3857"
WGS84 = "EPSG:4326"
STYLE_VERSION = "4"          # bump to invalidate every cached tile after a styling change
RESCAN_SECONDS = 15.0
PYRAMID_CHECK_SECONDS = 2.0  # pyramids are a handful of files; notice a rebake quickly
MAX_LEVEL = 27               # finest level the page-key layout can address


# --------------------------------------------------------------------------- raster reads

def warp_file(ds, indexes, bounds, width, height, policy=datum.NONE,
              resampling=Resampling.bilinear, dataset_mask=False):
    """Read `indexes` of an open dataset into a (n, height, width) float32 mercator grid.

    Each output pixel centre goes lon/lat -> source x/y through the datum policy (the same
    mapping the baker uses), then is sampled bilinearly. Only the source window under the
    box is read, at roughly 1.5x the output density, so GDAL picks a matching overview for
    zoomed-out tiles. Missing data is NaN. dataset_mask=True takes validity from the
    whole-dataset mask instead of per band, so a pixel that is legitimately 0 in one imagery
    band is not punched out.
    """
    lon, lat = webmerc.pixel_lonlat_grid(bounds, width, height)
    g = datum.georef(datum.horizontal_wkt(ds.crs), policy)
    with np.errstate(invalid="ignore"):
        x, y = g.forward(lon, lat)
        col, row = ~ds.transform * (x, y)          # fractional pixel-edge coordinates
    ok = np.isfinite(col) & np.isfinite(row)
    if not ok.any():
        return None
    cmin, cmax, rmin, rmax = col[ok].min(), col[ok].max(), row[ok].min(), row[ok].max()
    c0, r0 = max(0, int(math.floor(cmin)) - 2), max(0, int(math.floor(rmin)) - 2)
    c1, r1 = min(ds.width, int(math.ceil(cmax)) + 2), min(ds.height, int(math.ceil(rmax)) + 2)
    w, h = c1 - c0, r1 - r0
    if w <= 0 or h <= 0:
        return None
    src_per_dst = max(cmax - cmin, 1e-9) / width
    factor = max(1.0, src_per_dst / 1.5)
    ow, oh = max(2, math.ceil(w / factor)), max(2, math.ceil(h / factor))
    window = Window(c0, r0, w, h)
    shape = (len(indexes), oh, ow)
    if dataset_mask:
        data = ds.read(indexes, window=window, out_shape=shape, resampling=resampling).astype(np.float32)
        valid = ds.dataset_mask(window=window, out_shape=(oh, ow)) > 0
        data[:, ~valid] = np.nan
    else:
        arr = ds.read(indexes, window=window, out_shape=shape, masked=True, resampling=resampling)
        data = np.ma.filled(arr.astype(np.float32), np.nan)
    # Pixel-centre index into the (possibly decimated) window array.
    fc = (col - c0) * (ow / w) - 0.5
    fr = (row - r0) * (oh / h) - 0.5
    return sample_bilinear(data, fc, fr)


def sample_bilinear(data, fc, fr):
    """Sample (n, h, w) at fractional centre-based indices; NaN-aware.

    NaN neighbours are left out and the remaining weights renormalised, as long as they
    carry at least half the weight, so nodata edges neither erode nor bleed.
    Points outside the array (beyond half a pixel) are NaN.
    """
    n, h, w = data.shape
    inside = np.isfinite(fc) & np.isfinite(fr) & (fc >= -0.5) & (fc <= w - 0.5) & (fr >= -0.5) & (fr <= h - 0.5)
    c = np.clip(np.nan_to_num(fc), 0, w - 1)
    r = np.clip(np.nan_to_num(fr), 0, h - 1)
    ci = np.minimum(np.floor(c).astype(np.int64), w - 2)
    ri = np.minimum(np.floor(r).astype(np.int64), h - 2)
    tc, tr = (c - ci).astype(np.float32), (r - ri).astype(np.float32)
    acc = np.zeros((n,) + fc.shape, np.float32)
    wsum = np.zeros((n,) + fc.shape, np.float32)
    for dr, dc, wt in ((0, 0, (1 - tr) * (1 - tc)), (0, 1, (1 - tr) * tc),
                       (1, 0, tr * (1 - tc)), (1, 1, tr * tc)):
        v = data[:, ri + dr, ci + dc]
        good = ~np.isnan(v)
        acc += np.where(good, v, 0) * wt
        wsum += good * wt
    with np.errstate(invalid="ignore", divide="ignore"):
        out = np.where((wsum >= 0.5) & inside, acc / wsum, np.nan)
    return out.astype(np.float32)


def warp_array(data, src_transform, src_crs, bounds, width, height, resampling=Resampling.bilinear):
    """Reproject a (n, h, w) float32 NaN-nodata array into the mercator box."""
    dst = np.full((data.shape[0], height, width), np.nan, np.float32)
    reproject(data, dst, src_transform=src_transform, src_crs=src_crs,
              dst_transform=transform_from_bounds(*bounds, width, height), dst_crs=MERC,
              src_nodata=np.nan, dst_nodata=np.nan, resampling=resampling)
    return dst


def merge_into(acc, part):
    """Fill NaN cells of acc from part (first file wins where sources overlap)."""
    if part is None:
        return acc
    if acc is None:
        return part
    hole = np.isnan(acc) & ~np.isnan(part)
    acc[hole] = part[hole]
    return acc


def expand(bounds, width, height, px=1):
    """Grow a box by px pixels each side (hillshade needs neighbours outside the tile)."""
    dx = (bounds[2] - bounds[0]) / width * px
    dy = (bounds[3] - bounds[1]) / height * px
    return (bounds[0] - dx, bounds[1] - dy, bounds[2] + dx, bounds[3] + dy)


def box_ground_res(bounds, width):
    """Ground metres per pixel at the box centre (mercator scale divided out)."""
    _, lat = webmerc.merc_to_lonlat(0.0, (bounds[1] + bounds[3]) / 2)
    return (bounds[2] - bounds[0]) / width * math.cos(math.radians(float(lat)))


def intersects(a, b):
    return a[0] < b[2] and b[0] < a[2] and a[1] < b[3] and b[1] < a[3]


# --------------------------------------------------------------------------- file index

def files_digest(files, n=10):
    """Short hash of which files (and which versions of them) some rendering used."""
    h = hashlib.sha1()
    for f in files:
        h.update(f"{f['rel']}:{f['size']}:{f['mtime_ns']};".encode())
    return h.hexdigest()[:n]


class FileIndex:
    """Lon/lat bounds of the complete files matching some globs, cached between runs."""

    def __init__(self, data_root, patterns, cache_file, georef=None):
        self.data_root = data_root
        self.patterns = patterns
        self.cache_file = cache_file
        self.georef = georef or self._georef_raster
        self.files = []
        self.signature = ""
        self._scanned = 0.0
        self._lock = threading.Lock()
        self._known = self._load()

    def _load(self):
        try:
            with open(self.cache_file, encoding="utf-8") as f:
                return json.load(f)
        except (OSError, ValueError):
            return {}

    @staticmethod
    def _georef_raster(path):
        with rasterio.open(path) as ds:
            if ds.crs is None:
                raise ValueError("no CRS")
            b = transform_bounds(ds.crs, WGS84, *ds.bounds, densify_pts=21)
            return {"bounds": list(b), "dtype": ds.dtypes[0], "count": ds.count,
                    "res": abs(ds.transform.a)}

    def refresh(self, force=False):
        with self._lock:
            if not force and time.time() - self._scanned < RESCAN_SECONDS:
                return self.files
            paths = set()
            for pat in self.patterns:
                paths.update(p for p in glob.glob(os.path.join(self.data_root, pat))
                             if not p.endswith(".part"))
            files, changed = [], False
            for p in sorted(paths):
                try:
                    st = os.stat(p)
                except OSError:
                    continue
                rel = os.path.relpath(p, self.data_root).replace("\\", "/")
                rec = self._known.get(rel)
                if not rec or rec.get("size") != st.st_size or rec.get("mtime_ns") != st.st_mtime_ns:
                    try:
                        rec = dict(self.georef(p), size=st.st_size, mtime_ns=st.st_mtime_ns)
                    except Exception as e:  # noqa: BLE001 - a bad file is skipped, not fatal
                        log(f"cannot index {rel}: {e}")
                        continue
                    self._known[rel] = rec
                    changed = True
                files.append(dict(rec, path=p, rel=rel))
            if changed:
                os.makedirs(os.path.dirname(self.cache_file), exist_ok=True)
                with open(self.cache_file, "w", encoding="utf-8") as f:
                    json.dump(self._known, f)
            self.files, self.signature = files, files_digest(files, 12)
            self._scanned = time.time()
            return self.files

    def covering(self, bounds_ll):
        return [f for f in self.refresh() if intersects(f["bounds"], bounds_ll)]

    def union_bounds(self):
        fs = self.refresh()
        if not fs:
            return None
        b = np.array([f["bounds"] for f in fs])
        return [float(b[:, 0].min()), float(b[:, 1].min()), float(b[:, 2].max()), float(b[:, 3].max())]


# --------------------------------------------------------------------------- layers

class Layer:
    id = ""
    title = ""
    group = "raw"            # raw | baked | overlay
    attribution = ""
    max_zoom = 21
    min_zoom = 0
    overlay = False          # drawn with transparency over other layers by default
    stack = 10               # draw order in the page: coarse global data low, sharp data high
    legend = None            # {"ramp": name, "lo": .., "hi": .., "unit": ..} for ramps

    def available(self):
        return self.bounds() is not None

    def bounds(self):
        return None

    def signature(self):
        """Changes whenever anything this layer renders from changes (layer-wide)."""
        return ""

    def cache_key(self, bounds):
        """(folder, tile) cache signatures for one mercator box.

        The folder part covers layer-wide styling: when it changes, the whole cached layer
        is dropped. The tile part covers only the inputs under this box, so one more file
        finishing its download re-renders just the tiles it touches.
        """
        return self.signature(), ""

    def render(self, bounds, width, height, opts=None):
        raise NotImplementedError

    def describe(self):
        return {"id": self.id, "title": self.title, "group": self.group,
                "attribution": self.attribution, "available": self.available(),
                "bounds": self.bounds(), "minZoom": self.min_zoom, "maxZoom": self.max_zoom,
                "overlay": self.overlay, "stack": self.stack, "legend": self.legend_info(), "status": self.status(),
                "sig": self.signature()}

    def legend_info(self):
        return self.legend

    def status(self):
        return ""


class RasterLayer(Layer):
    """Layer backed by a FileIndex of georeferenced files."""

    def __init__(self, ctx, layer_id, title, patterns, attribution, georef=None):
        self.ctx, self.id, self.title, self.attribution = ctx, layer_id, title, attribution
        self.index = FileIndex(ctx.data_root, patterns,
                               os.path.join(ctx.cache_root, "index", f"{layer_id}.json"), georef)
        # Datum shift for this source, the same one the baker applies (see datum.py).
        self.policy = datum.policy_for(patterns, ctx.datum_policy)

    def bounds(self):
        return self.index.union_bounds()

    def style_key(self):
        """Everything layer-wide that shapes the pixels (not which files exist)."""
        return STYLE_VERSION + datum.tag(self.policy)

    def signature(self):
        self.index.refresh()
        return self.index.signature + self.style_key()

    def files_key(self, bounds):
        return files_digest(self.files_for(bounds))

    def cache_key(self, bounds):
        return self.style_key(), self.files_key(bounds)

    def status(self):
        n = f"{len(self.index.refresh())} files"
        if self.policy[0] == "none":
            return n
        if not datum.active(self.policy):
            return n + ", datum shift UNAVAILABLE (raw ~1 m off WGS84)"
        return n + ", " + datum.describe(self.policy)

    def files_for(self, bounds):
        return self.index.covering(webmerc.bounds_to_lonlat(bounds))


class RgbLayer(RasterLayer):
    """True-colour imagery (NOAA RGBN, NAIP RGBN): first three bands, 8-bit."""

    def render(self, bounds, width, height, opts=None):
        acc = None
        for f in self.files_for(bounds):
            with rasterio.open(f["path"]) as ds:
                acc = merge_into(acc, warp_file(ds, (1, 2, 3), bounds, width, height, self.policy,
                                                dataset_mask=True))
        if acc is None:
            return None
        valid = ~np.isnan(acc).any(axis=0)
        if not valid.any():
            return None
        return style.to_rgba(np.moveaxis(acc, 0, -1), valid)


class HeightLayer(RasterLayer):
    """Single-band elevation rendered as colour ramp x hillshade, ramp range from data."""

    def __init__(self, ctx, layer_id, title, patterns, attribution, zfactor, tint=1.0,
                 pct=(1.0, 99.5)):
        super().__init__(ctx, layer_id, title, patterns, attribution)
        self.zfactor, self.tint, self.pct = zfactor, tint, pct
        self._stats = (None, None)

    def elevation(self, bounds, width, height):
        acc = None
        for f in self.files_for(bounds):
            with rasterio.open(f["path"]) as ds:
                part = warp_file(ds, (1,), bounds, width, height, self.policy)
            acc = merge_into(acc, None if part is None else part[0])
        return acc

    def value_at(self, lon, lat):
        for f in self.index.covering((lon, lat, lon, lat)):
            with rasterio.open(f["path"]) as ds:
                xs, ys = datum.georef(datum.horizontal_wkt(ds.crs), self.policy).forward([lon], [lat])
                r, c = ds.index(float(xs[0]), float(ys[0]))
                if 0 <= r < ds.height and 0 <= c < ds.width:
                    v = ds.read(1, window=Window(c, r, 1, 1), masked=True)
                    if not np.ma.is_masked(v[0, 0]):
                        return float(v[0, 0])
        return None

    def style_key(self):
        lo, hi = self.range()
        return super().style_key() + f"r{lo:g}:{hi:g}"

    def range(self):
        """(lo, hi) for the ramp: percentiles of a decimated sample of up to 24 files,
        rounded out to whole metres so a few more files landing rarely changes it (and with
        it the whole cached layer)."""
        self.index.refresh()
        sig = self.index.signature
        if self._stats[0] == sig:
            return self._stats[1]
        files = self.index.refresh()
        pick = files[:: max(1, len(files) // 24)][:24]
        vals = []
        for f in pick:
            try:
                with rasterio.open(f["path"]) as ds:
                    k = max(1, max(ds.width, ds.height) // 128)
                    a = ds.read(1, out_shape=(max(1, ds.height // k), max(1, ds.width // k)),
                                masked=True)
                    vals.append(a.compressed())
            except Exception as e:  # noqa: BLE001
                log(f"{self.id}: stats skipped {f['rel']}: {e}")
        v = np.concatenate(vals) if vals else np.array([])
        v = v[np.isfinite(v)] if v.size else v
        rng = (float(np.percentile(v, self.pct[0])), float(np.percentile(v, self.pct[1]))) \
            if v.size else (0.0, 50.0)
        rng = (float(math.floor(rng[0])), float(math.ceil(rng[1])))
        if rng[1] - rng[0] < 1:
            rng = (rng[0], rng[0] + 1)
        self._stats = (sig, rng)
        return rng

    def legend_info(self):
        if not self.available():
            return None
        lo, hi = self.range()
        return {"ramp": "terrain" if self.tint > 0 else "gray", "lo": round(lo, 1),
                "hi": round(hi, 1), "unit": "m"}

    def render(self, bounds, width, height, opts=None):
        big = expand(bounds, width, height)
        elev = self.elevation(big, width + 2, height + 2)
        if elev is None or np.isnan(elev[1:-1, 1:-1]).all():
            return None
        res = box_ground_res(bounds, width)
        lo, hi = self.range()
        return style.shaded_relief(elev, res, res, lo, hi, self.zfactor, tint=self.tint)


class NdsmLayer(Layer):
    """Max surface height minus bare-earth DEM: building and tree heights."""

    LO, HI, MIN_H = 0.0, 60.0, 1.0

    def __init__(self, msh, dem):
        self.msh, self.dem = msh, dem
        self.id, self.title, self.group, self.overlay = "ndsm", "nDSM: MSH minus DEM", "raw", True
        self.attribution = "USGS 3DEP (derived)"
        self.legend = {"ramp": "heat", "lo": self.LO, "hi": self.HI, "unit": "m above ground"}

    def bounds(self):
        a, b = self.msh.bounds(), self.dem.bounds()
        if a is None or b is None or not intersects(a, b):
            return None
        return [max(a[0], b[0]), max(a[1], b[1]), min(a[2], b[2]), min(a[3], b[3])]

    def signature(self):
        return self.msh.signature() + self.dem.signature()

    def cache_key(self, bounds):
        # Fixed ramp, so only the datum policies are layer-wide; inputs are per tile.
        style_key = STYLE_VERSION + datum.tag(self.msh.policy) + datum.tag(self.dem.policy)
        return style_key, self.msh.files_key(bounds) + self.dem.files_key(bounds)

    def status(self):
        return f"msh {self.msh.status()}, dem {self.dem.status()}"

    def heights(self, bounds, width, height):
        top = self.msh.elevation(bounds, width, height)
        if top is None:
            return None
        ground = self.dem.elevation(bounds, width, height)
        if ground is None:
            return None
        return top - ground

    def value_at(self, lon, lat):
        a, b = self.msh.value_at(lon, lat), self.dem.value_at(lon, lat)
        return None if a is None or b is None else a - b

    def render(self, bounds, width, height, opts=None):
        h = self.heights(bounds, width, height)
        if h is None or np.isnan(h).all():
            return None
        valid = ~np.isnan(h)
        # Ground-level cells fade out so the overlay shows only things that stand up.
        alpha = np.clip((np.nan_to_num(h) - self.MIN_H) / 1.5, 0, 1) * 0.95
        rgb = style.ramp(np.sqrt(np.clip(h, 0, None)), math.sqrt(self.LO), math.sqrt(self.HI), "heat")
        return style.to_rgba(rgb, valid, alpha)


class LandsatLayer(RasterLayer):
    """OpenGeoHub Landsat v2 tiles: separate red/green/blue files per 1x1 degree folder."""

    BANDS = ("red", "green", "blue")

    def __init__(self, ctx, layer_id, title, pattern, attribution):
        super().__init__(ctx, layer_id, title, [pattern], attribution)
        self.max_zoom = 15
        self._stats = (None, None)
        self._band_sig, self._band_sig_time = "", 0.0

    def _complete(self, files):
        out = []
        for f in files:
            d = os.path.dirname(f["path"])
            if all(os.path.exists(os.path.join(d, b + ".tif")) for b in self.BANDS):
                out.append(f)
        return out

    @staticmethod
    def _bands_digest(files, bands):
        """The index only tracks red.tif, so cache keys must also cover green and blue.

        Otherwise a folder rendered while its other bands were still downloading would stay
        cached as empty after they arrived.
        """
        h = hashlib.sha1()
        for f in files:
            d = os.path.dirname(f["path"])
            for b in bands:
                try:
                    st = os.stat(os.path.join(d, b + ".tif"))
                    h.update(f"{f['rel']}:{b}:{st.st_size}:{st.st_mtime_ns};".encode())
                except OSError:
                    h.update(f"{f['rel']}:{b}:missing;".encode())
        return h.hexdigest()[:8]

    def _band_state(self):
        """Layer-wide band digest, re-statted at most every RESCAN_SECONDS (72 folders)."""
        self.index.refresh()
        if time.time() - self._band_sig_time > RESCAN_SECONDS:
            self._band_sig = self._bands_digest(self.index.files, self.BANDS[1:])
            self._band_sig_time = time.time()
        return self._band_sig

    def signature(self):
        return super().signature() + self._band_state()

    def style_key(self):
        return super().style_key() + "s" + ",".join(f"{lo:g}:{hi:g}" for lo, hi in self.stretch())

    def files_key(self, bounds):
        files = self.files_for(bounds)
        return files_digest(files) + self._bands_digest(files, self.BANDS[1:])

    def stretch(self):
        """Per-band (lo, hi) shared by all tiles so the mosaic has no seams (whole DN, so
        the layer-wide cache key only moves when the stretch really changes)."""
        sig = self.index.signature + self._band_state()
        if self._stats[0] == sig:
            return self._stats[1]
        files = self._complete(self.index.refresh())
        pick = files[:: max(1, len(files) // 12)][:12]
        per_band = []
        for b in self.BANDS:
            vals = []
            for f in pick:
                p = os.path.join(os.path.dirname(f["path"]), b + ".tif")
                with rasterio.open(p) as ds:
                    k = max(1, max(ds.width, ds.height) // 256)
                    vals.append(ds.read(1, out_shape=(ds.height // k, ds.width // k), masked=True)
                                .compressed())
            v = np.concatenate(vals).astype(np.float64) if vals else np.array([])
            v = v[v > 0] if v.size else v
            per_band.append((float(round(np.percentile(v, 1))), float(round(np.percentile(v, 99))))
                            if v.size else (0.0, 255.0))
        self._stats = (sig, per_band)
        return per_band

    def render(self, bounds, width, height, opts=None):
        files = self._complete(self.files_for(bounds))
        if not files:
            return None
        acc = None
        for f in files:
            d = os.path.dirname(f["path"])
            bands = []
            for b in self.BANDS:
                with rasterio.open(os.path.join(d, b + ".tif")) as ds:
                    part = warp_file(ds, (1,), bounds, width, height, self.policy)
                bands.append(np.full((height, width), np.nan, np.float32) if part is None else part[0])
            acc = merge_into(acc, np.stack(bands))
        valid = ~np.isnan(acc).any(axis=0) & (np.nan_to_num(acc).max(axis=0) > 0)
        if not valid.any():
            return None
        rgb = np.empty((height, width, 3), np.float32)
        for i, (lo, hi) in enumerate(self.stretch()):
            t = np.clip((acc[i] - lo) / max(hi - lo, 1e-6), 0, 1)
            rgb[..., i] = 255 * t ** 0.85
        return style.to_rgba(rgb, valid)


GIBS_NAME = re.compile(r"(\d+)_(\d+)\.png$")
GIBS_TILE_DEG = 2.25      # EPSG:4326 level-7 tile span used by tools/data/fetch_phase1.py


def gibs_georef(path):
    """GIBS WMTS PNGs carry no georeference: derive it from the row_col filename."""
    from PIL import Image
    m = GIBS_NAME.search(os.path.basename(path))
    if not m:
        raise ValueError("not a row_col.png GIBS tile")
    row, col = int(m.group(1)), int(m.group(2))
    with Image.open(path) as im:
        w, h = im.size
    west, north = -180 + col * GIBS_TILE_DEG, 90 - row * GIBS_TILE_DEG
    return {"bounds": [west, north - GIBS_TILE_DEG, west + GIBS_TILE_DEG, north],
            "width": w, "height": h}


class NightLayer(RasterLayer):
    """NASA GIBS VIIRS 2016 city lights; brightness doubles as alpha so it overlays."""

    def __init__(self, ctx):
        super().__init__(ctx, "night", "Night lights (GIBS VIIRS 2016)",
                         ["raw/night/gibs_viirs_2016_l7/*.png"], "NASA GIBS / VIIRS", gibs_georef)
        self.overlay, self.max_zoom = True, 12

    def render(self, bounds, width, height, opts=None):
        from PIL import Image
        acc = None
        for f in self.files_for(bounds):
            with Image.open(f["path"]) as im:
                rgb = np.asarray(im.convert("RGB"), np.float32)
            west, south, east, north = f["bounds"]
            t = from_origin(west, north, (east - west) / rgb.shape[1], (north - south) / rgb.shape[0])
            acc = merge_into(acc, warp_array(np.moveaxis(rgb, -1, 0).copy(), t, WGS84,
                                             bounds, width, height))
        if acc is None:
            return None
        valid = ~np.isnan(acc).any(axis=0)
        if not valid.any():
            return None
        lum = np.nan_to_num(acc).max(axis=0) / 255
        return style.to_rgba(np.moveaxis(acc, 0, -1), valid, np.clip(lum * 2.5, 0, 1))


def pinned_level(opts):
    """The ?level=N the caller pinned (0 included), or None for automatic."""
    lv = (opts or {}).get("level")
    return None if lv is None else max(0, min(MAX_LEVEL, int(lv)))


class PyramidLayer(Layer):
    """A baked EarthStream layer, sampled through the cube-face page maths.

    Holds one Pyramid snapshot at a time. Every few seconds (or at once when a read notices
    the files moved) the folder is re-statted; any change swaps in a fresh Pyramid, which
    drops the old pack indexes, decoded pages, layer.json and coverage bounds together.
    signature() and render() both go through current(), so tiles are cached under the
    signature of the very snapshot they were rendered from.
    """

    def __init__(self, pyr):
        self.root = pyr.root
        self.id = "baked_" + re.sub(r"[^A-Za-z0-9_]", "_", os.path.basename(pyr.root))
        self.group = "baked"
        self.stack = 20
        self._lock = threading.Lock()
        self._pyr = pyr
        self._checked = time.time()
        self._bounds = (None, None)          # (pyramid it was computed for, bounds)

    def current(self):
        with self._lock:
            pyr = self._pyr
            if pyr.stale or time.time() - self._checked > PYRAMID_CHECK_SECONDS:
                self._checked = time.time()
                if pyramid.dir_signature(self.root) != pyr.load_signature:
                    try:
                        self._pyr = pyr = pyramid.Pyramid(self.root)
                        log(f"{self.id}: rebake detected, reloaded")
                    except (OSError, ValueError) as e:
                        # layer.json mid-write: keep the old snapshot and retry next check.
                        log(f"{self.id}: reload failed for now: {e}")
            return pyr

    @property
    def title(self):
        p = self.current()
        return f"Baked: {p.name} (L{p.min_level}-{p.max_level})"

    @property
    def attribution(self):
        return self.current().meta.get("attribution", "")

    @property
    def overlay(self):
        return self.current().meta.get("kind") == "night"

    def bounds(self):
        pyr = self.current()
        if self._bounds[0] is not pyr:
            self._bounds = (pyr, _coverage_bounds(pyr.root))
        return self._bounds[1]

    def signature(self):
        sig = self.current().load_signature
        return hashlib.sha1(sig.encode()).hexdigest()[:12] + STYLE_VERSION

    def status(self):
        meta = self.current().meta
        return f"{meta.get('kind', '?')}, {meta.get('format', '?')}"

    def render(self, bounds, width, height, opts=None):
        pyr = self.current()
        level = pinned_level(opts)
        if level is None:
            level = cube.level_for_resolution(box_ground_res(bounds, width), pyr.min_level, pyr.max_level)
        lon, lat = webmerc.pixel_lonlat_grid(bounds, width, height)
        rgba = pyr.sample(lon, lat, int(level))
        if not (rgba[..., 3] > 0).any():
            return None
        return np.clip(rgba + 0.5, 0, 255).astype(np.uint8)


def _coverage_bounds(root):
    """Lon/lat box of coverage.json rectangles (or the whole world if absent)."""
    path = os.path.join(root, "coverage.json")
    try:
        with open(path, encoding="utf-8") as f:
            rects = json.load(f)
    except (OSError, ValueError):
        return [-180.0, -85.0, 180.0, 85.0]
    lons, lats = [], []
    t = np.linspace(0.0, 1.0, 9)
    for r in rects:
        # Inclusive page ranges (layer.json "coverageBounds": "inclusive").
        n = float(1 << int(r["level"]))
        u0, u1 = r["x0"] / n, (r["x1"] + 1) / n
        v0, v1 = r["y0"] / n, (r["y1"] + 1) / n
        # Page edges are straight in u/v but bow in lat/lon, so walk each edge.
        us = np.concatenate([u0 + (u1 - u0) * t, np.full(9, u1), u1 - (u1 - u0) * t, np.full(9, u0)])
        vs = np.concatenate([np.full(9, v0), v0 + (v1 - v0) * t, np.full(9, v1), v1 - (v1 - v0) * t])
        lon, lat = cube.dir_to_lonlat(*cube.face_uv_to_dir(np.full(us.shape, r["face"]), us, vs))
        lons.extend(lon.tolist())
        lats.extend(lat.tolist())
    if not lons:
        return None
    return [min(lons), min(lats), max(lons), max(lats)]


FACE_COLOURS = [(255, 80, 80), (80, 220, 80), (90, 140, 255), (255, 220, 60), (230, 90, 230), (60, 220, 220)]


class PageGridLayer(Layer):
    """Outlines of EarthStream cube-face pages at the level matching the zoom."""

    def __init__(self):
        self.id, self.title, self.group, self.overlay = "pages", "Cube-face page grid", "overlay", True
        self.attribution = "EarthStream format.md"

    def bounds(self):
        return [-180.0, -85.0, 180.0, 85.0]

    def signature(self):
        return STYLE_VERSION

    def render(self, bounds, width, height, opts=None):
        level = pinned_level(opts)
        if level is None:
            level = cube.level_for_resolution(box_ground_res(bounds, width), 0, MAX_LEVEL)
        big = expand(bounds, width, height)
        lon, lat = webmerc.pixel_lonlat_grid(big, width + 2, height + 2)
        face, u, v = cube.dir_to_face_uv(*cube.lonlat_to_dir(lon, lat))
        px, py, _, _ = cube.page_coords(u, v, level)
        ident = (face.astype(np.int64) * (1 << 28) + py) * (1 << 28) + px   # < 2**59: no overflow
        c = ident[1:-1, 1:-1]
        page_edge = (c != ident[1:-1, 2:]) | (c != ident[2:, 1:-1])
        f = face[1:-1, 1:-1]
        face_edge = (f != face[1:-1, 2:]) | (f != face[2:, 1:-1]) | (f != face[1:-1, :-2]) | (f != face[:-2, 1:-1])
        rgb = np.array(FACE_COLOURS, np.float32)[f]
        alpha = np.where(face_edge, 1.0, np.where(page_edge, 0.75, 0.0))
        return style.to_rgba(rgb, alpha > 0, alpha)


# --------------------------------------------------------------------------- catalogue

class Context:
    def __init__(self, data_root, pyramid_roots=None):
        self.data_root = data_root
        self.cache_root = os.path.join(data_root, "work", "viewer_cache")
        # Baked layers live in <data>\pyramid; extra roots (e.g. the baker's validation
        # output) can be listed too, so test bakes are viewable before a real bake exists.
        self.pyramid_roots = [os.path.join(data_root, "pyramid")] + list(pyramid_roots or [])
        self.osm_path = os.path.join(data_root, "raw", "osm", "starbase_osm_map_20261212.json")
        # Per-source datum shifts: the baker's layers.toml wins, the viewer table fills gaps.
        self.datum_policy = dict(datum.DEFAULT_POLICY, **datum.baker_policy())


class Catalogue:
    """All layers, in display order. Baked pyramids are re-discovered on refresh()."""

    def __init__(self, data_root, pyramid_roots=None):
        self.ctx = Context(data_root, pyramid_roots)
        c = self.ctx
        self.noaa = RgbLayer(c, "noaa", "NOAA NGS 2022 25 cm (RGBN)", ["raw/imagery/noaa_14632/*.tif"],
                             "NOAA NGS, CC0")
        self.naip = RgbLayer(c, "naip", "NAIP 2024 60 cm", ["raw/imagery/naip_2024/*.tif"],
                             "USDA NAIP, public domain")
        self.naip.max_zoom = 20
        self.dem = HeightLayer(c, "dem", "USGS 3DEP lidar DEM (bare earth)",
                               ["raw/elevation/usgs_1m/*.tif", "raw/elevation/usgs_opr*/*.tif"],
                               "USGS 3DEP, public domain", zfactor=4.0)
        self.msh = HeightLayer(c, "msh", "USGS max surface height", ["raw/elevation/usgs_msh/*.tif"],
                               "USGS 3DEP, public domain", zfactor=2.0)
        self.ndsm = NdsmLayer(self.msh, self.dem)
        # The lidar products come as hundreds of small tiles without overviews; below z11 one
        # map tile would open most of them, so the page does not ask for those zooms.
        for layer in (self.dem, self.msh, self.ndsm):
            layer.min_zoom = 11
        self.copdem = HeightLayer(c, "copdem", "Copernicus GLO-30 DSM (hillshade)",
                                  ["raw/elevation/copdem_glo30/*.tif"],
                                  "Copernicus DEM (c) DLR e.V. 2010-2014, Airbus 2014-2018, ESA/EU",
                                  zfactor=3.0, tint=0.35)
        self.copdem.max_zoom = 16
        self.landsat = LandsatLayer(c, "landsat", "Landsat v2 July 2025 (OpenGeoHub)",
                                    "raw/global/olm_landsat_v2_202507/*/red.tif",
                                    "OpenGeoHub / OpenLandMap, CC-BY-4.0")
        self.night = NightLayer(c)
        self.pages = PageGridLayer()
        stacking = {self.landsat: 1, self.copdem: 2, self.dem: 5, self.msh: 6, self.naip: 11,
                    self.noaa: 12, self.ndsm: 30, self.night: 31, self.pages: 40}
        for layer, z in stacking.items():
            layer.stack = z
        self.fixed = [self.noaa, self.naip, self.dem, self.msh, self.ndsm, self.copdem,
                      self.landsat, self.night, self.pages]
        self.baked = []
        self._baked_time = 0.0
        self._lock = threading.Lock()

    def layers(self):
        with self._lock:
            if time.time() - self._baked_time > RESCAN_SECONDS:
                known = {b.root: b for b in self.baked}
                found = [p for root in self.ctx.pyramid_roots for p in pyramid.discover(root)]
                self.baked = [known.get(p.root) or PyramidLayer(p) for p in found]
                # Two roots may hold layers with the same folder name: keep ids unique.
                seen = set()
                for b in self.baked:
                    while b.id in seen:
                        b.id += "_"
                    seen.add(b.id)
                self._baked_time = time.time()
        return self.fixed + self.baked

    def get(self, layer_id):
        for layer in self.layers():
            if layer.id == layer_id:
                return layer
        return None

    def probe(self, lon, lat):
        """Values under a point for the click readout, plus its cube-face address."""
        face, u, v = cube.dir_to_face_uv(*cube.lonlat_to_dir(lon, lat))
        face, u, v = int(face), float(u), float(v)
        pages = {}
        for level in (5, 10, 11, 14, 17, 18):
            px, py, col, row = cube.page_coords(u, v, level)
            pages[level] = {"x": int(px), "y": int(py), "col": round(float(col), 1),
                            "row": round(float(row), 1),
                            "key": hex(int(cube.page_key(face, level, int(py), int(px))))}
        values = {}
        for layer in (self.dem, self.msh, self.ndsm, self.copdem):
            try:
                val = layer.value_at(lon, lat)
            except Exception as e:  # noqa: BLE001 - a probe must never fail the request
                log(f"probe {layer.id}: {e}")
                val = None
            values[layer.id] = None if val is None else round(val, 2)
        return {"lon": lon, "lat": lat, "face": face, "u": round(u, 7), "v": round(v, 7),
                "pages": pages, "values": values}
