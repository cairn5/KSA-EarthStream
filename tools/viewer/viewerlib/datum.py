"""Datum policy for raw sources, kept identical to the baker's.

NOAA, NAIP and the USGS lidar are georeferenced in NAD83(2011), which sits about 1.1 m from
the WGS84/ITRF2014 frame that pages, the game and OSM use. GDAL's default NAD83 -> WGS84
operation is a null shift, so a plain reproject would put raw data ~4 texels off the baked
pages at L18. The viewer therefore maps every output pixel through the baker's own
esbaker.datum.Georef (14-parameter time-dependent Helmert at the imagery epoch), with the
shift and epoch per source read from tools/baker/config/layers.toml, so a raw-vs-baked swipe
only shows real differences.
"""

import functools
import os
import sys
import threading
import tomllib

import numpy as np
from pyproj import CRS, Transformer

from .log import log

BAKER_DIR = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "baker"))
LAYERS_TOML = os.path.join(BAKER_DIR, "config", "layers.toml")

NONE = ("none", None)
HELMERT = "itrf2014_to_nad83_2011"

# Fallback policy per viewer glob (relative to the data root), used when layers.toml has no
# entry for a source. noaa/naip mirror layers.toml (a test checks they agree). The baker has
# no lidar layers yet; 3DEP lidar is NAD83(2011) too, so it gets the same shift. The epoch
# only moves the result by ~1.5 cm per year here, so the collection year is close enough.
DEFAULT_POLICY = {
    "raw/imagery/noaa_14632/*.tif": (HELMERT, 2023.0),
    "raw/imagery/naip_2024/*.tif": (HELMERT, 2024.8),
    "raw/elevation/usgs_1m/*.tif": (HELMERT, 2022.5),       # TX Lower Rio Grande D22
    "raw/elevation/usgs_opr*/*.tif": (HELMERT, 2022.5),
    "raw/elevation/usgs_msh/*.tif": (HELMERT, 2022.5),
}

try:
    if BAKER_DIR not in sys.path:
        sys.path.append(BAKER_DIR)
    from esbaker.datum import Georef as _BakerGeoref
except Exception as e:  # noqa: BLE001 - fail soft: viewer still runs, status says so
    _BakerGeoref = None
    log(f"esbaker.datum unavailable ({e}); raw NAD83 layers will use a null datum shift")


def baker_policy(toml_path=LAYERS_TOML):
    """{"raw/<glob>": (shift, epoch)} from the baker's layer config ({} if unreadable)."""
    try:
        with open(toml_path, "rb") as f:
            cfg = tomllib.load(f)
    except (OSError, tomllib.TOMLDecodeError) as e:
        log(f"cannot read {toml_path}: {e}")
        return {}
    out = {}
    for layer in cfg.get("layers", {}).values():
        if "glob" in layer:
            shift = layer.get("datum_shift", "none")
            out["raw/" + layer["glob"]] = (shift, layer.get("datum_epoch") if shift != "none" else None)
    return out


def policy_for(patterns, table):
    """(shift, epoch) for a viewer layer: the first of its globs with an entry wins."""
    for p in patterns:
        if p in table:
            return table[p]
    return NONE


def describe(policy):
    shift, epoch = policy
    return "no datum shift" if shift == "none" else f"ITRF2014->NAD83(2011) @{epoch:g}"


def tag(policy):
    """Short cache-key fragment, so changing the policy re-renders cached tiles."""
    shift, epoch = policy
    return "n" if shift == "none" else f"h{epoch:g}"


def horizontal_wkt(crs):
    """WKT of the horizontal part of a (possibly compound) rasterio/pyproj CRS.

    The USGS MSH tiles carry NAD83(2011) / UTM 14N + NAVD88; only the 2D part matters here.
    """
    return _horizontal(crs.to_wkt() if hasattr(crs, "to_wkt") else str(crs))


@functools.lru_cache(maxsize=64)
def _horizontal(wkt):
    c = CRS.from_user_input(wkt)
    if c.is_compound:
        c = c.sub_crs_list[0]
    return c.to_wkt()


class _NullGeoref:
    """WGS84 -> CRS with PROJ's default operation (only used if esbaker cannot be imported)."""

    def __init__(self, crs):
        self._tf = Transformer.from_crs("EPSG:4326", CRS.from_user_input(crs), always_xy=True)

    def forward(self, lon, lat):
        x, y = self._tf.transform(np.asarray(lon, np.float64), np.asarray(lat, np.float64))
        return np.asarray(x, np.float64), np.asarray(y, np.float64)


_local = threading.local()


def georef(crs_wkt, policy):
    """Cached per-thread forward mapper (lon/lat -> source x/y) for one CRS and policy.

    Per thread because PROJ transformers carry mutable context; building one costs ~10 ms.
    """
    cache = getattr(_local, "cache", None)
    if cache is None:
        cache = _local.cache = {}
    key = (crs_wkt, policy)
    g = cache.get(key)
    if g is None:
        shift, epoch = policy
        if _BakerGeoref is not None:
            g = _BakerGeoref(crs_wkt, shift, epoch)
        else:
            g = _NullGeoref(crs_wkt)
        cache[key] = g
    return g


def active(policy):
    """True when the policy actually shifts (i.e. the baker's Georef is in use)."""
    return policy[0] != "none" and _BakerGeoref is not None
