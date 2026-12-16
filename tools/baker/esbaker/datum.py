"""WGS84 lat/lon <-> a source raster's CRS, with an explicit choice of datum shift.

Why this exists: the US aerial sources (NOAA NGS, NAIP) are georeferenced in NAD83(2011),
which is fixed to the North American plate, while page lat/lon are WGS84 (today's
realisation is aligned with ITRF2014 to a few cm). At Starbase the two differ by about
1.1 m (mostly east-west), i.e. about 3 texels at L17 and 5 at L18. PROJ's default
EPSG:4326 -> NAD83 operation is a ballpark null shift, which would leave that error in.

`itrf2014_to_nad83_2011` applies the published 14-parameter time-dependent Helmert
transformation (PROJ's "ITRF2014 to NAD83(2011) (1)") at the imagery epoch, then the source's
own map projection. Sources labelled plain NAD83 (EPSG:26914, NAIP) are in practice
NAD83(2011) coordinates, so the same shift is right for them; the projection step then
uses the source CRS's own geodetic datum as a pure conversion.
"""
from __future__ import annotations

import numpy as np
from pyproj import CRS, Transformer

SHIFTS = ("none", "itrf2014_to_nad83_2011")

_ITRF2014_GEOG2D = "EPSG:9000"
_NAD83_2011_GEOG2D = "EPSG:6318"


class Georef:
    """Vectorised forward (lon, lat -> x, y) and inverse mapping for one source CRS.

    Transformers are built lazily and dropped when pickled, so instances can be sent to
    worker processes cheaply.
    """

    def __init__(self, crs: str, shift: str = "none", epoch: float | None = None):
        if shift not in SHIFTS:
            raise ValueError(f"unknown datum shift {shift!r}; expected one of {SHIFTS}")
        if shift != "none" and epoch is None:
            raise ValueError("a time-dependent datum shift needs an epoch (decimal year)")
        self.crs = crs
        self.shift = shift
        self.epoch = epoch
        self._tf = None

    def __getstate__(self):
        st = self.__dict__.copy()
        st["_tf"] = None
        return st

    @property
    def is_identity(self) -> bool:
        return self.shift == "none" and CRS.from_user_input(self.crs).is_geographic

    def _transformers(self):
        if self._tf is None:
            target = CRS.from_user_input(self.crs)
            if self.shift == "none":
                fwd = Transformer.from_crs("EPSG:4326", target, always_xy=True)
                inv = Transformer.from_crs(target, "EPSG:4326", always_xy=True)
                self._tf = (fwd, None, inv, None)
            else:
                helmert_f = Transformer.from_crs(_ITRF2014_GEOG2D, _NAD83_2011_GEOG2D, always_xy=True)
                helmert_i = Transformer.from_crs(_NAD83_2011_GEOG2D, _ITRF2014_GEOG2D, always_xy=True)
                # The projection step alone: same datum on both sides, so a pure conversion.
                geod = target.geodetic_crs
                proj_f = Transformer.from_crs(geod, target, always_xy=True)
                proj_i = Transformer.from_crs(target, geod, always_xy=True)
                self._tf = (helmert_f, proj_f, proj_i, helmert_i)
        return self._tf

    def _helmert(self, tf, lon, lat):
        z = np.zeros_like(lon)
        t = np.full_like(lon, float(self.epoch))
        lo, la, _, _ = tf.transform(lon, lat, z, t)
        return np.asarray(lo, np.float64), np.asarray(la, np.float64)

    def forward(self, lon, lat):
        """WGS84 lon/lat (deg) -> source CRS x, y."""
        lon = np.asarray(lon, np.float64)
        lat = np.asarray(lat, np.float64)
        if self.is_identity:
            return lon, lat
        a, b, _, _ = self._transformers()
        if b is None:
            x, y = a.transform(lon, lat)
        else:
            x, y = b.transform(*self._helmert(a, lon, lat))
        return np.asarray(x, np.float64), np.asarray(y, np.float64)

    def inverse(self, x, y):
        """Source CRS x, y -> WGS84 lon/lat (deg)."""
        x = np.asarray(x, np.float64)
        y = np.asarray(y, np.float64)
        if self.is_identity:
            return x, y
        _, _, c, d = self._transformers()
        if d is None:
            lon, lat = c.transform(x, y)
            return np.asarray(lon, np.float64), np.asarray(lat, np.float64)
        lon, lat = c.transform(x, y)
        return self._helmert(d, np.asarray(lon, np.float64), np.asarray(lat, np.float64))
