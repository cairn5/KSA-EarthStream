"""Footprint-edge distance fields (research 04 section 2).

A layer's footprint is the union of its sources' valid areas (for Landsat: of its 1-degree tile
cells, because its nodata is water, not the edge of the data). The field stores, per ground cell,
the distance in metres from the cell to the footprint edge measured inward (0 outside). The
alpha factor is then filtered_smoothstep(0, feather_m, d, texel): 0 at the data edge, 1 at
feather_m inside. Imagery is never extrapolated.
"""
from __future__ import annotations

import math

import numpy as np
from affine import Affine

from . import fields
from .fields import GroundField
from .geom import M_PER_DEG_LAT
from .water import _grid_for_sources


def aerial_edge_field(layer, cell_m: float = 2.0) -> GroundField:
    """Inward edge distance for projected aerial sources sharing one CRS."""
    import rasterio
    from rasterio.enums import Resampling
    srcs = layer.sources
    transform, w, h = _grid_for_sources(srcs, cell_m)
    foot = np.zeros((h, w), bool)
    for s in srcs:
        with rasterio.open(s.paths[0]) as ds:
            b = ds.bounds
            c0 = int(round((b.left - transform.c) / cell_m))
            r0 = int(round((transform.f - b.top) / cell_m))
            ww = int(round((b.right - b.left) / cell_m))
            hh = int(round((b.top - b.bottom) / cell_m))
            m = ds.dataset_mask(out_shape=(hh, ww), resampling=Resampling.nearest) > 0
        rr0, cc0 = max(r0, 0), max(c0, 0)
        rr1, cc1 = min(r0 + hh, h), min(c0 + ww, w)
        foot[rr0:rr1, cc0:cc1] |= m[rr0 - r0:rr1 - r0, cc0 - c0:cc1 - c0]
    d = _padded_inside_distance(foot, cell_m)
    g = srcs[0].georef
    return GroundField(f"{layer.name}_edge", d, srcs[0].crs, transform, g.shift, g.epoch, outside=0.0,
                       meta={"cell_m": cell_m, "kind": "inward edge distance (m)",
                             "footprint_fraction": float(foot.mean())})


def latlon_edge_field(layer, cell_deg: float = 0.01, margin_deg: float = 1.0, stock_root: str | None = None) -> GroundField:
    """Inward edge distance for a layer of whole-degree geographic tiles (Landsat).

    With the stock dump available (`bake.py stock`), only footprint edges that border stock *land*
    count: where the box edge runs through open sea the layer's own nodata (water) already shows
    stock there, so feathering it would only thin the imagery on the coast inside (Starbase is 15 km
    from such an edge at -97 deg).
    """
    bounds = [s.latlon_bounds() for s in layer.sources]
    lat0 = math.floor(min(b[0] for b in bounds) - margin_deg)
    lat1 = math.ceil(max(b[1] for b in bounds) + margin_deg)
    lon0 = math.floor(min(b[2] for b in bounds) - margin_deg)
    lon1 = math.ceil(max(b[3] for b in bounds) + margin_deg)
    w = int(round((lon1 - lon0) / cell_deg))
    h = int(round((lat1 - lat0) / cell_deg))
    transform = Affine(cell_deg, 0, lon0, 0, -cell_deg, lat1)
    foot = np.zeros((h, w), bool)
    for la0, la1, lo0, lo1 in bounds:
        # Snap to the tile's whole-degree cell (the sources are cropped to it).
        la0, la1 = round(la0), round(la1)
        lo0, lo1 = round(lo0), round(lo1)
        r0 = int(round((lat1 - la1) / cell_deg))
        r1 = int(round((lat1 - la0) / cell_deg))
        c0 = int(round((lo0 - lon0) / cell_deg))
        c1 = int(round((lo1 - lon0) / cell_deg))
        foot[r0:r1, c0:c1] = True
    mid_lat = 0.5 * (lat0 + lat1)
    dy = cell_deg * M_PER_DEG_LAT
    dx = cell_deg * M_PER_DEG_LAT * math.cos(math.radians(mid_lat))
    meta = {"cell_deg": cell_deg, "kind": "inward edge distance (m)", "footprint_fraction": float(foot.mean()),
            "note": "east-west distances use the cosine of the grid's middle latitude"}
    land = _stock_land_grid(stock_root, lat0, lat1, lon0, lon1, w, h) if stock_root else None
    if land is None:
        d = _padded_inside_distance(foot, (dy, dx))
    else:
        from scipy import ndimage
        edge = ~foot & ndimage.binary_dilation(land, iterations=2)
        d = ndimage.distance_transform_edt(~edge, sampling=(dy, dx)).astype(np.float32) if edge.any() \
            else np.full(foot.shape, np.float32(1e7))
        d[~foot] = 0.0
        meta["edges"] = "footprint edges bordering stock land only"
        meta["edge_cells"] = int(edge.sum())
    return GroundField(f"{layer.name}_edge", d, "EPSG:4326", transform, outside=0.0, meta=meta)


def _stock_land_grid(stock_root, lat0, lat1, lon0, lon1, w, h):
    from .stock import StockMap, stock_land
    try:
        sm = StockMap(stock_root, 2)
    except FileNotFoundError:
        return None
    cell_lon = (lon1 - lon0) / w
    cell_lat = (lat1 - lat0) / h
    lon = lon0 + (np.arange(w) + 0.5) * cell_lon
    lat = lat1 - (np.arange(h) + 0.5) * cell_lat
    lon, lat = np.meshgrid(lon, lat)
    return stock_land(sm.sample_linear(lat, lon))


def _padded_inside_distance(foot: np.ndarray, cell_m) -> np.ndarray:
    """Inward distance where the grid border also counts as outside the footprint."""
    p = np.pad(foot, 1, constant_values=False)
    return fields.inside_distance(p, cell_m)[1:-1, 1:-1]


def build_edge_field(layer) -> GroundField:
    if layer.cfg["source_type"] == "reflectance":
        return latlon_edge_field(layer, stock_root=layer.paths["work"])
    return aerial_edge_field(layer)
