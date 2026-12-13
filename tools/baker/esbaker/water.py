"""Open-sea cut for the aerial layers (research 04 section 5).

Photographed open sea (water connected to the Gulf, seaward of the beach) must not be drawn on
KSA land: under datum A, KSA's coast at Starbase is 3-5 km east of the real one. So every albedo
layer gets alpha 0 over open sea, feathered across the waterline, and stock KSA ground shows
there (Landsat already does this: its nodata is all water).

Two inputs:
1. A sea *region*, checked in as config/sea_polygons.json so a bake never depends on OSM. It is
   the sea side of the OSM natural=coastline chain (land is on the left of a coastline way),
   closed far offshore. It says where sea may be, not where the waterline is, and it is grown
   landward by `landward_buffer_m` at use, because the beach moves between epochs.
2. The waterline of each layer's own epoch from its NIR band: NDWI = (G - NIR) / (G + NIR) is
   high over water. Inside the region: threshold (Otsu, clamped), close small gaps (foam and
   breakers are NIR-bright and fail NDWI), keep the water connected to the offshore edge, fill
   holes, and fill each row eastward from its first sea cell. The last step assumes a coast that
   runs roughly north-south with the sea to the east, which holds for the Starbase beach; it cuts
   the whole surf zone so no frozen surf is drawn on land.

The result is stored as a signed distance to the shoreline (metres, land positive) and the alpha
factor is a texel-filtered smoothstep of it (fields.filtered_smoothstep), so it is level- and
gutter-consistent.
"""
from __future__ import annotations

import json
import math
import os

import numpy as np
from affine import Affine

from . import fields
from .fields import GroundField

SEA_POLYGONS = "sea_polygons.json"


# ---- the sea region (generated once from OSM, checked in) ---------------------------------

def coastline_chains(osm_path: str):
    """The OSM natural=coastline ways joined end to end. Returns a list of [(lat, lon), ...] chains."""
    with open(osm_path, encoding="utf-8") as f:
        data = json.load(f)
    els = data["elements"]
    nodes = {e["id"]: (e["lat"], e["lon"]) for e in els if e["type"] == "node"}
    ways = [e["nodes"] for e in els if e["type"] == "way" and e.get("tags", {}).get("natural") == "coastline"]
    chains = [list(w) for w in ways]
    merged = True
    while merged and len(chains) > 1:
        merged = False
        for i in range(len(chains)):
            for j in range(len(chains)):
                if i != j and chains[i][-1] == chains[j][0]:
                    chains[i] = chains[i] + chains[j][1:]
                    del chains[j]
                    merged = True
                    break
            if merged:
                break
    return [[nodes[n] for n in c if n in nodes] for c in chains]


def sea_polygon_from_coastline(chain_latlon, offshore_deg: float = 0.06):
    """Ring (lon, lat) of the sea side of one coastline chain.

    Land is on the left of a coastline way; for a chain running south to north that puts the sea
    to the east. The ring follows the chain, then closes `offshore_deg` of longitude out to sea.
    Chains running the other way are closed to the west, which the check below refuses for now.
    """
    pts = np.asarray(chain_latlon, np.float64)
    if pts[-1, 0] < pts[0, 0]:
        raise ValueError("coastline chain runs north to south (sea to the west); not handled")
    east = pts[:, 1].max() + offshore_deg
    ring = [(lon, lat) for lat, lon in pts]
    ring += [(east, pts[-1, 0]), (east, pts[0, 0]), ring[0]]
    return ring


# Derived from OSM natural=coastline ways: share-alike, credit OpenStreetMap.
OSM_LICENCE = "ODbL 1.0, (c) OpenStreetMap contributors (https://www.openstreetmap.org/copyright)"


def write_sea_polygons(osm_path: str, path: str | None = None, landward_buffer_m: float = 60.0) -> str:
    from .layers import CONFIG_DIR
    path = path or os.path.join(CONFIG_DIR, SEA_POLYGONS)
    chains = coastline_chains(osm_path)
    chains.sort(key=len, reverse=True)
    polys = []
    for i, c in enumerate(chains):
        if len(c) < 10:
            continue   # stray fragments (the extract clips the network)
        polys.append({"name": f"gulf_coast_{i}", "ring_lonlat": [[round(x, 7), round(y, 7)] for x, y in
                                                              sea_polygon_from_coastline(c)]})
    doc = {"description": "Open-sea region east of the Starbase beach: sea side of the OSM natural=coastline "
                          "chain, closed offshore. A region where sea may be, not the waterline; each aerial "
                          "layer finds its own waterline from NDWI inside it.",
           "source": os.path.basename(osm_path), "licence": OSM_LICENCE,
           "landward_buffer_m": landward_buffer_m, "polygons": polys}
    with open(path, "w", encoding="utf-8") as f:
        json.dump(doc, f, indent=1)
    return path


def load_sea_polygons(name: str = SEA_POLYGONS):
    from .layers import CONFIG_DIR
    with open(os.path.join(CONFIG_DIR, name), encoding="utf-8") as f:
        return json.load(f)


# ---- per-layer shoreline field ---------------------------------------------------------

def otsu_threshold(values: np.ndarray, lo: float = -1.0, hi: float = 1.0, bins: int = 256) -> float:
    hist, edges = np.histogram(values, bins=bins, range=(lo, hi))
    hist = hist.astype(np.float64)
    centres = 0.5 * (edges[:-1] + edges[1:])
    w0 = np.cumsum(hist)
    w1 = w0[-1] - w0
    m0 = np.cumsum(hist * centres)
    mt = m0[-1]
    with np.errstate(divide="ignore", invalid="ignore"):
        mu0 = m0 / w0
        mu1 = (mt - m0) / w1
        between = w0 * w1 * (mu0 - mu1) ** 2
    between[~np.isfinite(between)] = 0
    return float(centres[int(np.argmax(between))])


def _grid_for_sources(sources, cell_m: float):
    """Axis-aligned grid in the first source's CRS covering every source, origin on whole cells."""
    xs0, ys0, xs1, ys1 = [], [], [], []
    for s in sources:
        t = s.transform
        x0, y0 = t.c, t.f
        x1, y1 = t.c + t.a * s.width, t.f + t.e * s.height
        xs0.append(min(x0, x1)); xs1.append(max(x0, x1))
        ys0.append(min(y0, y1)); ys1.append(max(y0, y1))
    left = math.floor(min(xs0) / cell_m) * cell_m
    top = math.ceil(max(ys1) / cell_m) * cell_m
    w = int(math.ceil((max(xs1) - left) / cell_m))
    h = int(math.ceil((top - min(ys0)) / cell_m))
    return Affine(cell_m, 0, left, 0, -cell_m, top), w, h


def read_bands_on_grid(sources, bands, transform: Affine, w: int, h: int):
    """Average-resampled source bands and the valid mask on the grid (sources share one CRS)."""
    import rasterio
    from rasterio.enums import Resampling
    out = np.zeros((len(bands), h, w), np.float32)
    valid = np.zeros((h, w), bool)
    cell = transform.a
    for s in sources:
        with rasterio.open(s.paths[0]) as ds:
            b = ds.bounds
            c0 = int(round((b.left - transform.c) / cell))
            r0 = int(round((transform.f - b.top) / cell))
            ww = int(round((b.right - b.left) / cell))
            hh = int(round((b.top - b.bottom) / cell))
            data = ds.read(list(bands), out_shape=(len(bands), hh, ww), resampling=Resampling.average)
            m = ds.dataset_mask(out_shape=(hh, ww), resampling=Resampling.nearest) > 0
        rr0, cc0 = max(r0, 0), max(c0, 0)
        rr1, cc1 = min(r0 + hh, h), min(c0 + ww, w)
        sub = (slice(rr0 - r0, rr1 - r0), slice(cc0 - c0, cc1 - c0))
        tgt = (slice(rr0, rr1), slice(cc0, cc1))
        mm = m[sub]
        for i in range(len(bands)):
            o = out[i][tgt]
            o[mm] = data[i][sub][mm]
        valid[tgt] |= mm
    return out, valid


def rasterize_rings(rings_xy, transform: Affine, w: int, h: int) -> np.ndarray:
    from rasterio import features
    shapes = [({"type": "Polygon", "coordinates": [list(map(tuple, r))]}, 1) for r in rings_xy]
    return features.rasterize(shapes, out_shape=(h, w), transform=transform, fill=0, dtype="uint8").astype(bool)


def sea_mask_from_ndwi(ndwi: np.ndarray, valid: np.ndarray, region: np.ndarray, cell_m: float,
                       tau: float | None = None, close_m: float = 3.0, offshore_edge: str = "east",
                       grow: np.ndarray | None = None, tau_low: float = 0.02):
    """Open-sea mask (True = sea) inside `region` from an NDWI grid. Returns (sea, tau).

    Two thresholds: clear water (NDWI > tau, Otsu inside the region) seeds the sea; it then grows
    through connected cells with NDWI > tau_low or in `grow` (white foam), which is how the surf zone
    joins it. Wet sand stays land: its NDWI sits just below 0.
    """
    from scipy import ndimage
    inside = region & valid
    if tau is None:
        tau = otsu_threshold(ndwi[inside]) if inside.sum() > 1000 else 0.05
        tau = float(np.clip(tau, -0.10, 0.50))
    water = (ndwi > tau) & inside
    water |= region & ~valid              # no data offshore of the coverage: treat as sea
    r = max(1.0, close_m / cell_m)
    water = _morph(ndimage.binary_closing, water, fields.disk(r)) & region
    lab, n = ndimage.label(water)
    if n == 0:
        return np.zeros_like(region), tau
    edge_cells = lab[:, -1] if offshore_edge == "east" else lab[:, 0]
    keep_ids = set(np.unique(edge_cells[edge_cells > 0]).tolist())
    keep_ids |= set(np.unique(lab[region & ~valid]).tolist()) - {0}
    if not keep_ids:
        return np.zeros_like(region), tau
    sea = np.isin(lab, list(keep_ids))
    cand = sea | ((ndwi > min(tau_low, tau)) & inside)
    if grow is not None:
        cand |= grow & inside
    sea = ndimage.binary_propagation(sea, structure=np.ones((3, 3), bool), mask=cand)
    sea = _morph(ndimage.binary_closing, sea, fields.disk(r)) & region
    sea = ndimage.binary_fill_holes(sea)
    # Each row: everything seaward of its first sea cell is sea (surf, foam, breakers).
    if offshore_edge == "east":
        has = sea.any(axis=1)
        first = np.argmax(sea, axis=1)
        cols = np.arange(sea.shape[1])[None, :]
        sea = (cols >= first[:, None]) & has[:, None]
    sea &= region
    # A little smoothing of the line: no single-cell notches.
    k = fields.disk(max(1.0, 2.0 / cell_m))
    sea = _morph(ndimage.binary_closing, _morph(ndimage.binary_opening, sea, k), k) & region
    return sea, tau


def foam_mask(r, g, b, ndwi) -> np.ndarray:
    """White water: very bright, neutral to bluish (sand is yellower: blue well below red)."""
    return (np.minimum(np.minimum(r, g), b) > 170) & (b >= 0.97 * r) & (ndwi > -0.05)


def _morph(op, mask: np.ndarray, structure: np.ndarray) -> np.ndarray:
    """A binary morphology op with the array edge-replicated, so the grid border is not an edge."""
    p = structure.shape[0] // 2 + 1
    padded = np.pad(mask, p, mode="edge")
    return op(padded, structure=structure)[p:-p, p:-p]


def build_shore_field(layer, cell_m: float = 1.0, polygons: dict | None = None, preview_dir: str | None = None):
    """Signed distance to the open-sea shoreline (m, land positive) for an aerial layer."""
    from scipy import ndimage
    cfg = layer.cfg
    mode = cfg.get("water_cut", "sea")
    polygons = polygons or load_sea_polygons(cfg.get("sea_polygons", SEA_POLYGONS))
    srcs = layer.sources
    transform, w, h = _grid_for_sources(srcs, cell_m)
    georef = srcs[0].georef
    rings = []
    for p in polygons["polygons"]:
        ring = np.asarray(p["ring_lonlat"], np.float64)
        x, y = georef.forward(ring[:, 0], ring[:, 1])
        rings.append(np.stack([x, y], -1))
    region = rasterize_rings(rings, transform, w, h)
    buf = float(polygons.get("landward_buffer_m", 60.0))
    if buf > 0:
        region = ndimage.binary_dilation(region, structure=fields.disk(buf / cell_m))

    nir = cfg.get("nir_band")
    green = int(cfg.get("bands", [1, 2, 3])[1])
    meta = {"mode": mode, "cell_m": cell_m, "nir_band": nir}
    if nir:
        bands = [int(x) for x in cfg.get("bands", [1, 2, 3])]
        (r, g, b, n), valid = read_bands_on_grid(srcs, (bands[0], green, bands[2], int(nir)), transform, w, h)
        with np.errstate(divide="ignore", invalid="ignore"):
            ndwi = np.where(valid, (g - n) / np.maximum(g + n, 1.0), -1.0).astype(np.float32)
        foam = foam_mask(r, g, b, ndwi)
        del r, b
        sea, tau = sea_mask_from_ndwi(ndwi, valid, region, cell_m, cfg.get("ndwi_tau"), grow=foam,
                                      tau_low=float(cfg.get("ndwi_tau_low", 0.02)))
        meta["ndwi_tau"] = tau
        if mode == "all":
            water = _morph(ndimage.binary_closing, (ndwi > tau) & valid, fields.disk(max(1.0, 3.0 / cell_m)))
            sea = sea | water
    else:
        valid = None
        sea = region.copy()
        meta["fallback"] = "sea polygon only (no NIR band)"
    meta["sea_fraction"] = float(sea.mean())
    sdist = fields.signed_distance(~sea, cell_m)
    np.clip(sdist, -500.0, 500.0, out=sdist)
    if preview_dir:
        _preview(layer, srcs, transform, w, h, sea, region, preview_dir)
    # Keep only the part that is not "far inland" (+500 is also the outside value): smaller fields
    # are cheaper to ship to every bake worker.
    near = sdist < 499.0
    if near.any():
        rows = np.nonzero(near.any(axis=1))[0]
        cols = np.nonzero(near.any(axis=0))[0]
        r0, r1 = max(rows[0] - 2, 0), min(rows[-1] + 3, h)
        c0, c1 = max(cols[0] - 2, 0), min(cols[-1] + 3, w)
        sdist = sdist[r0:r1, c0:c1]
        transform = transform * Affine.translation(c0, r0)
        meta["crop"] = [int(r0), int(r1), int(c0), int(c1)]
    field = GroundField(f"{layer.name}_shore", sdist, srcs[0].crs, transform, georef.shift, georef.epoch,
                        outside=500.0, meta=meta)
    return field


def _preview(layer, srcs, transform, w, h, sea, region, preview_dir):
    from PIL import Image
    step = max(1, int(round(max(w, h) / 1600)))
    t2 = Affine(transform.a * step, 0, transform.c, 0, transform.e * step, transform.f)
    (r, g, b), valid = read_bands_on_grid(srcs, (1, 2, 3), t2, (w + step - 1) // step, (h + step - 1) // step)
    rgb = np.stack([r, g, b], -1)
    s = sea[::step, ::step][:rgb.shape[0], :rgb.shape[1]]
    reg = region[::step, ::step][:rgb.shape[0], :rgb.shape[1]]
    out = rgb.copy()
    out[s] = out[s] * 0.35 + np.array([255, 0, 160], np.float32) * 0.65
    edge = reg ^ np.roll(reg, 1, axis=1)
    out[edge] = [255, 255, 0]
    os.makedirs(preview_dir, exist_ok=True)
    Image.fromarray(np.clip(out, 0, 255).astype(np.uint8)).save(os.path.join(preview_dir, f"{layer.name}_seacut.jpg"), quality=88)



def beach_colour_field(layers_by_priority, band_m=(5.0, 40.0), cell_m: float = 10.0, sigma_m: float = 150.0):
    """Colour of the sea fill: the photographed beach just landward of the waterline, carried out to sea.

    For each aerial (highest priority first) the texels `band_m` landward of its own open-sea waterline are
    averaged with a Gaussian of `sigma_m` (normalised convolution), which also extends the mean seaward:
    every point gets the colour of the nearest stretch of beach, so the fill starts at the waterline in the
    photo's own (wet) sand colour and there is no bright or dark stripe where the photo ends. The higher
    priority layer wins where it has beach nearby (its weight ramps up with its support), like the page
    composite. Display-linear RGB with the layers' colour fits, on an EPSG:32614 grid over all shore fields.
    Returns a fields.GroundField (outside = the median beach colour).
    """
    from scipy import ndimage
    from .colourfit import UTM14, layer_utm_bounds, sample_layer, utm_grid
    shored = [l for l in layers_by_priority if l.shore is not None]
    if not shored:
        raise RuntimeError("no layer with a shore field; run `bake.py fields` first")
    bounds = [layer_utm_bounds(l, margin=600.0) for l in shored]
    b = (min(x[0] for x in bounds), min(x[1] for x in bounds), max(x[2] for x in bounds), max(x[3] for x in bounds))
    t, lat, lon = utm_grid(*b, cell_m)
    sig = sigma_m / cell_m
    out = None
    taken = np.zeros(lat.shape, np.float32)
    medians = []
    for layer in shored:
        rgb, a = sample_layer(layer, lat, lon, cell_m, factors=False, colour_fit=True)
        d = layer.shore.sample(lat, lon)
        m = ((d >= band_m[0]) & (d <= band_m[1]) & (a > 0.99)).astype(np.float32)
        if m.sum() < 10:
            continue
        medians.append(np.median(rgb[m > 0], axis=0))
        lm = ndimage.gaussian_filter(m, sig, mode="nearest")
        mean = np.stack([ndimage.gaussian_filter(rgb[..., c] * m, sig, mode="nearest") for c in range(3)], -1)
        mean = mean / np.maximum(lm, 1e-9)[..., None]
        # Support: 1 wherever the Gaussian still carries 1 % of its peak (about 500 m from a 35 m band at
        # sigma 150 m, beyond the fill's 400 m), fading to 0 a few hundred metres further on.
        conf = np.clip(lm / max(float(lm.max()) * 0.01, 1e-9), 0.0, 1.0)
        w = conf * (1.0 - taken)
        out = mean * w[..., None] if out is None else out + mean * w[..., None]
        taken = taken + w
    if out is None:
        raise RuntimeError("no beach texels found next to any waterline")
    fallback = np.median(np.stack(medians), axis=0).astype(np.float32)
    out = out + fallback[None, None, :] * (1.0 - taken)[..., None]
    return GroundField("sea_fill_colour", out.astype(np.float32), UTM14, t, outside=fallback,
                       meta={"band_m": list(band_m), "cell_m": cell_m, "sigma_m": sigma_m,
                             "layers": [l.name for l in shored], "median": fallback.round(4).tolist()})
