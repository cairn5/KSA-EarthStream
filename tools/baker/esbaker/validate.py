"""Validation suite for the baker (`bake.py validate`).

1. format.md test vector and 10k direction round trip.
2. Orientation: bake a synthetic, asymmetric layer through the real engine (multiprocess,
   packs on disk), decode it and check that east and north point where the cube-face math
   says, and that a marker lands on the predicted texel.
3. Synthetic reprojection: write a real GeoTIFF in NAD83(2011) / UTM 14N with the OSM
   Tower 1 footprint burned in, bake it via the same RGB8 path as NOAA, and check that the
   footprint's centroid lands within 2 texels of where the page math puts it at L17.
4. Real imagery (when the packs exist): render a reference patch around an OSM feature by
   the most direct route possible (texel centre -> lat/lon -> UTM -> nearest source pixel,
   no mips, no control grid, no filters) and find the shift that best aligns the baked page
   with it. The shift must be within 2 texels.
5. Real imagery vs OSM (informational): overlay the Starbase village house outlines, placed
   by the page math, on the baked L17 imagery and report the edge-correlation peak.
Previews of every check go to the previews directory.
"""
from __future__ import annotations

import json
import os

import numpy as np
from affine import Affine
from PIL import Image, ImageDraw
from . import cubemap, engine, geom, preview
from .datum import Georef
from .layers import Layer, RGB8Source, load_layer
from .osm import OsmExtract
from .pages import PAGE_SIZE, Page, page_for_latlon, texel_index_of_uv
from .resample import texel_latlon
from .sources import ArraySource

OLM_A = (25.9967, -97.1544)


def _ok(name, passed, detail):
    passed = bool(passed)
    print(f"[{'PASS' if passed else 'FAIL'}] {name}: {detail}", flush=True)
    return passed


def _validation_paths(config):
    root = os.path.join(config["paths"]["work"], "_validation")
    return {"raw": root, "pyramid": os.path.join(root, "pyramid"), "work": os.path.join(root, "work"),
            "previews": config["paths"]["previews"], "osm": config["paths"]["osm"]}


def expected_texel(page: Page, lat, lon):
    """Forward page math: lat/lon -> face uv -> continuous image (col, row)."""
    f, u, v = cubemap.latlon_to_face_uv(lat, lon)
    assert np.all(np.asarray(f) == page.face)
    return texel_index_of_uv(page, u, v)


# ---- 1 ------------------------------------------------------------------------------------

def check_format_vector():
    f, u, v = cubemap.latlon_to_face_uv(*OLM_A)
    ok1 = _ok("test vector", int(f) == 3 and abs(u - 0.437) < 5e-4 and abs(v - 0.254) < 5e-4,
              f"OLM-A -> face {int(f)}, uv ({float(u):.5f}, {float(v):.5f}); expected face 3, (0.437, 0.254)")
    rng = np.random.default_rng(2026)
    d = rng.normal(size=(10_000, 3))
    d /= np.linalg.norm(d, axis=1, keepdims=True)
    back = cubemap.face_uv_to_dir(*cubemap.dir_to_face_uv(d))
    err = cubemap.angle_between(d, back).max()
    ok2 = _ok("round trip", err < 1e-12, f"max angle error over 10k random directions {err:.2e} rad")
    return ok1 and ok2


# ---- 2 ------------------------------------------------------------------------------------

def _synthetic_orientation_source():
    """1.1 m pixels over +-0.005 deg around OLM-A.

    R rises to the east, G rises to the north, and an 'F' glyph (stem pointing north, arms
    pointing east) sits on a white disc at OLM-A. Any mirror or rotation shows at a glance.
    """
    px = 1e-5
    half = 0.005
    lat0, lon0 = OLM_A
    n = int(round(2 * half / px))
    t = Affine(px, 0, lon0 - half, 0, -px, lat0 + half)
    cols, rows = np.meshgrid(np.arange(n) + 0.5, np.arange(n) + 0.5)
    lon, lat = t @ (cols, rows)
    k = np.cos(np.radians(lat0)) * 111_320.0
    x = (lon - lon0) * k          # metres east of OLM-A
    y = (lat - lat0) * 111_320.0  # metres north
    img = np.zeros((n, n, 4), np.float32)
    img[..., 0] = 0.1 + 0.6 * (lon - (lon0 - half)) / (2 * half)
    img[..., 1] = 0.1 + 0.6 * (lat - (lat0 - half)) / (2 * half)
    img[..., 2] = 0.15
    img[..., 3] = 1.0
    glyph = ((np.abs(x) < 6) & (y > 0) & (y < 120)) | \
            ((y > 108) & (y < 120) & (x > 0) & (x < 70)) | \
            ((y > 60) & (y < 72) & (x > 0) & (x < 45))
    disc = np.hypot(x, y) < 15
    img[glyph] = (0.05, 0.05, 1.0, 1.0)
    img[disc] = (1.0, 1.0, 1.0, 1.0)
    return ArraySource("synthetic_orientation", img, "EPSG:4326", t, fingerprint="v1")


def check_orientation(config, workers):
    vp = _validation_paths(config)
    cfg = {"kind": "albedo", "encoding": "srgb", "min_level": 12, "max_level": 16, "priority": 1,
           "attribution": "synthetic", "licence": "n/a", "max_sub": 4}
    layer = Layer(name="test_orientation", cfg=cfg, paths=vp, sources=[_synthetic_orientation_source()])
    engine.bake_layer(layer, workers, force=True)
    readers = preview.open_packs(layer.out_dir)
    ok = True
    tiles = []
    try:
        for L in (13, 14, 16):
            page = page_for_latlon(L, *OLM_A)
            rgba = readers[(page.face, L)].page(page.key).astype(np.float32)
            lat, lon = texel_latlon(page)
            # Expected image-space direction of east and north from the cube-face math alone.
            east = np.array([np.diff(lon, axis=1).mean(), np.diff(lon, axis=0).mean()])   # dlon per (col, row)
            north = np.array([np.diff(lat, axis=1).mean(), np.diff(lat, axis=0).mean()])
            # Measured from the decoded pixels: least-squares plane through R and G over fully
            # covered texels, away from the glyph (blue) and the marker (white).
            yy, xx = np.mgrid[0:PAGE_SIZE, 0:PAGE_SIZE]
            use = (rgba[..., 3] == 255) & (rgba[..., 2] < 120)
            A = np.stack([xx[use], yy[use], np.ones(use.sum())], -1)
            r_g = np.linalg.lstsq(A, rgba[..., 0][use], rcond=None)[0][:2]
            g_g = np.linalg.lstsq(A, rgba[..., 1][use], rcond=None)[0][:2]

            def ang(a, b):
                return np.degrees(np.arccos(np.clip(a @ b / np.linalg.norm(a) / np.linalg.norm(b), -1, 1)))
            a_e, a_n = ang(east, r_g), ang(north, g_g)
            # Marker: centroid of near-white texels vs forward math for OLM-A.
            white = (rgba[..., 0] > 240) & (rgba[..., 1] > 240) & (rgba[..., 2] > 240)
            rr, cc = np.nonzero(white)
            ec, er = expected_texel(page, *OLM_A)
            dc, dr = cc.mean() - ec, rr.mean() - er
            ok &= _ok(f"orientation L{L} {page}",
                      a_e < 3 and a_n < 3 and np.hypot(dc, dr) < 0.25 and east[0] > 0 and north[1] < 0,
                      f"east is +col ({east[0] > 0}), north is -row ({north[1] < 0}); measured gradients "
                      f"within {a_e:.2f} and {a_n:.2f} deg of the math; marker off by ({dc:+.3f}, {dr:+.3f}) texels")
            tiles.append(preview.page_tile(rgba.astype(np.uint8), f"{page} N up, E right"))
    finally:
        for r in readers.values():
            r.close()
    sheet = Image.new("RGB", (len(tiles) * 262 + 6, 262 + 20), (30, 30, 30))
    ImageDraw.Draw(sheet).text((6, 3), "orientation check: F must read normally (stem north, arms east)", fill=(255, 255, 255))
    for i, t in enumerate(tiles):
        sheet.paste(t, (6 + i * 262, 20))
    path = os.path.join(vp["previews"], "validation_orientation.png")
    os.makedirs(vp["previews"], exist_ok=True)
    sheet.save(path)
    print(f"       preview: {path}")
    return ok


# ---- 3 ------------------------------------------------------------------------------------

def _write_synthetic_utm_tif(path, osm: OsmExtract, tower_way: int, georef: Georef):
    """Burn OSM footprints into a GeoTIFF in NOAA's CRS, placed with the same datum shift
    the NOAA layer uses, so the check isolates the page math and the resampler."""
    import rasterio
    from rasterio.features import rasterize
    crs = georef.crs
    clat, clon = osm.way_centroid(tower_way)
    cx, cy = georef.forward(clon, clat)
    px, half = 0.25, 200.0
    n = int(2 * half / px)
    t = Affine(px, 0, round(cx - half), 0, -px, round(cy + half))
    rng = np.random.default_rng(5)
    base = (60 + 25 * rng.random((n, n))).astype(np.uint8)   # texture, so nothing is flat
    shapes = []
    for wid, w in osm.ways.items():
        if "building" not in w.get("tags", {}) or wid == tower_way:
            continue
        pts = osm.way_latlon(wid)
        if len(pts) < 4:
            continue
        x, y = georef.forward(pts[:, 1], pts[:, 0])
        shapes.append(({"type": "Polygon", "coordinates": [list(zip(x, y))]}, 140))
    pts = osm.way_latlon(tower_way)
    x, y = georef.forward(pts[:, 1], pts[:, 0])
    shapes.append(({"type": "Polygon", "coordinates": [list(zip(x, y))]}, 255))
    burn = rasterize(shapes, out_shape=(n, n), transform=t, fill=0, dtype="uint8")
    band = np.where(burn > 0, burn, base)
    data = np.stack([band, band, np.where(burn == 255, 255, band // 2)])
    data[:, :, :40] = 0   # a nodata strip on the west edge exercises the mask path
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with rasterio.open(path, "w", driver="GTiff", width=n, height=n, count=3, dtype="uint8", crs=crs,
                       transform=t, nodata=0, tiled=True, blockxsize=256, blockysize=256) as ds:
        ds.write(data)
    return clat, clon


def check_synthetic_reprojection(config, workers):
    vp = _validation_paths(config)
    osm = OsmExtract(config["paths"]["osm"])
    tower = [i for k, i in osm.find_by_name("Starbase Integration Tower 1") if k == "way"][0]
    noaa = config["layers"]["starbase_noaa2022"]
    shift, epoch = noaa.get("datum_shift", "none"), noaa.get("datum_epoch")
    tif = os.path.join(vp["raw"], "synthetic_utm", "synthetic_tower1_utm14n.tif")
    clat, clon = _write_synthetic_utm_tif(tif, osm, tower, Georef("EPSG:6343", shift, epoch))
    cfg = {"kind": "albedo", "encoding": "srgb", "min_level": 15, "max_level": 18, "priority": 1,
           "attribution": "synthetic", "licence": "n/a", "max_sub": 4, "datum_shift": shift}
    layer = Layer(name="test_reprojection", cfg=cfg, paths=vp,
                  sources=[RGB8Source("synthetic_tower1", tif, datum_shift=shift, datum_epoch=epoch)])
    engine.bake_layer(layer, workers, force=True)
    readers = preview.open_packs(layer.out_dir)
    ok = True
    try:
        for L in (15, 17, 18):
            page = page_for_latlon(L, clat, clon)
            rgba = readers[(page.face, L)].page(page.key).astype(np.float32)
            # Expected: the footprint polygon mapped into texel space by the page math, clipped
            # to the page exactly as the baked image is, and its centroid taken the same way.
            pts = osm.way_latlon(tower)
            pc, pr = expected_texel(page, pts[:, 0], pts[:, 1])
            ss = 4
            g = (np.arange(PAGE_SIZE * ss) + 0.5) / ss - 0.5
            gx, gy = np.meshgrid(g, g)
            inside = geom.point_in_polygon(gx, gy, np.stack([pc, pr], -1))
            ec, er = gx[inside].mean(), gy[inside].mean()
            # Measured: tower pixels are bright with B as bright as R (other buildings: B = R/2).
            w = np.clip((rgba[..., 2] - 150) / 105, 0, 1) * (rgba[..., 3] / 255)
            yy, xx = np.mgrid[0:PAGE_SIZE, 0:PAGE_SIZE]
            mc, mr = (w * xx).sum() / w.sum(), (w * yy).sum() / w.sum()
            d = np.hypot(mc - ec, mr - er)
            ok &= _ok(f"synthetic reprojection L{L} {page}", d < 2.0,
                      f"Tower 1 footprint centroid at ({mc:.2f}, {mr:.2f}), page math says ({float(ec):.2f}, {float(er):.2f}): "
                      f"{d:.3f} texels apart")
    finally:
        for r in readers.values():
            r.close()
    return ok


# ---- 4 ------------------------------------------------------------------------------------

def reference_patch(sources, page: Page, c0, c1, r0, r1):
    """Direct nearest-neighbour rendering of texels [r0, r1) x [c0, c1) from the source files:
    exact per-texel lat/lon -> source pixel (no control grid, mips or filters)."""
    import rasterio
    lat, lon = texel_latlon(page)
    lat, lon = lat[r0:r1, c0:c1], lon[r0:r1, c0:c1]
    out = np.zeros(lat.shape + (3,), np.float32)
    have = np.zeros(lat.shape, bool)
    for s in sources:
        with rasterio.open(s.paths[0]) as ds:
            fc, fr = s.lonlat_to_pixel(lon, lat)
            col = np.floor(fc).astype(int)
            row = np.floor(fr).astype(int)
            m = (col >= 0) & (col < ds.width) & (row >= 0) & (row < ds.height) & ~have
            if not m.any():
                continue
            ca, cb, ra, rb = col[m].min(), col[m].max() + 1, row[m].min(), row[m].max() + 1
            win = ds.read((1, 2, 3), window=rasterio.windows.Window(ca, ra, cb - ca, rb - ra))
            out[m] = np.moveaxis(win, 0, -1)[row[m] - ra, col[m] - ca]
            have |= m
    return out, have


def ncc_shift(a: np.ndarray, b: np.ndarray, max_shift: int):
    """Shift (dx, dy) such that a[y + dy, x + dx] best matches b[y, x], with sub-texel peak."""
    m = max_shift
    core = b[m:-m, m:-m]
    core = (core - core.mean()) / (core.std() + 1e-9)
    scores = np.full((2 * m + 1, 2 * m + 1), -np.inf)
    for dy in range(-m, m + 1):
        for dx in range(-m, m + 1):
            w = a[m + dy: a.shape[0] - m + dy, m + dx: a.shape[1] - m + dx]
            w = (w - w.mean()) / (w.std() + 1e-9)
            scores[dy + m, dx + m] = (w * core).mean()
    iy, ix = np.unravel_index(np.argmax(scores), scores.shape)

    def refine(sm, s0, sp):
        den = sm - 2 * s0 + sp
        return 0.0 if den >= 0 else 0.5 * (sm - sp) / den
    fx = refine(scores[iy, ix - 1], scores[iy, ix], scores[iy, ix + 1]) if 0 < ix < 2 * m else 0.0
    fy = refine(scores[iy - 1, ix], scores[iy, ix], scores[iy + 1, ix]) if 0 < iy < 2 * m else 0.0
    return ix - m + fx, iy - m + fy, float(scores[iy, ix])


def check_real_alignment(config, layer_name: str, feature: str, level: int):
    layer = load_layer(layer_name, config)
    readers = preview.open_packs(layer.out_dir)
    try:
        if not readers or not layer.sources:
            print(f"[SKIP] {layer_name} alignment: no baked packs or sources yet")
            return True
        osm = OsmExtract(config["paths"]["osm"])
        way = [i for k, i in osm.find_by_name(feature) if k == "way"][0]
        lat, lon = osm.way_centroid(way)
        page = page_for_latlon(level, lat, lon)
        r = readers.get((page.face, level))
        if r is None or page.key not in r.by_key:
            print(f"[SKIP] {layer_name} alignment: page {page} not baked")
            return True
        rgba = r.page(page.key).astype(np.float32)
        ec, er = expected_texel(page, lat, lon)
        half, m = 56, 8
        c0 = int(np.clip(round(float(ec)) - half, 0, PAGE_SIZE - 2 * half))
        r0 = int(np.clip(round(float(er)) - half, 0, PAGE_SIZE - 2 * half))
        ref, have = reference_patch(layer.sources, page, c0, c0 + 2 * half, r0, r0 + 2 * half)
        baked = rgba[r0:r0 + 2 * half, c0:c0 + 2 * half]
        if not have[m:-m, m:-m].all() or (baked[..., 3] < 255).mean() > 0.2:
            print(f"[SKIP] {layer_name} alignment: patch around {feature} not fully covered")
            return True
        luma = lambda im: im[..., 0] * 0.3 + im[..., 1] * 0.59 + im[..., 2] * 0.11
        dx, dy, score = ncc_shift(luma(baked), luma(ref), m)
        ok = _ok(f"{layer_name} alignment L{level} {page}", np.hypot(dx, dy) <= 2.0 and score > 0.5,
                 f"around OSM '{feature}' at texel ({float(ec):.1f}, {float(er):.1f}); baked vs direct "
                 f"reprojection best shift ({dx:+.2f}, {dy:+.2f}) texels, NCC {score:.3f}")
        # Side-by-side preview: baked | reference, with the OSM centroid marked.
        pair = np.concatenate([baked[..., :3], np.zeros((2 * half, 4, 3)), ref], axis=1).clip(0, 255).astype(np.uint8)
        img = Image.fromarray(pair).resize((pair.shape[1] * 3, pair.shape[0] * 3), Image.NEAREST)
        d = ImageDraw.Draw(img)
        for off in (0, 2 * half + 4):
            x, y = (float(ec) - c0 + off + 0.5) * 3, (float(er) - r0 + 0.5) * 3
            d.ellipse([x - 5, y - 5, x + 5, y + 5], outline=(255, 0, 0), width=2)
        d.text((4, 4), f"{layer_name} {page}: baked (left) vs direct nearest (right); red = OSM {feature}", fill=(255, 255, 0))
        path = os.path.join(config["paths"]["previews"], f"validation_alignment_{layer_name}.png")
        img.save(path)
        print(f"       preview: {path}")
        return ok
    finally:
        for r in readers.values():
            r.close()


# ---- 5 ------------------------------------------------------------------------------------

def _stitch_block(reader, centre: Page, span: int):
    """Payloads of a span x span block of pages around `centre`, as one RGBA image.

    Returns (image, x0, y0); image column c maps to face u = (x0 + (c + 0.5)/240) / 2^L.
    Missing pages stay transparent.
    """
    from .pages import GUTTER, PAYLOAD
    h = span // 2
    x0, y0 = centre.x - h, centre.y - h
    img = np.zeros((span * PAYLOAD, span * PAYLOAD, 4), np.uint8)
    for j in range(span):
        for i in range(span):
            key = Page(centre.face, centre.level, x0 + i, y0 + j).key
            if key in reader.by_key:
                img[j * PAYLOAD:(j + 1) * PAYLOAD, i * PAYLOAD:(i + 1) * PAYLOAD] = \
                    reader.page(key)[GUTTER:GUTTER + PAYLOAD, GUTTER:GUTTER + PAYLOAD]
    return img, x0, y0


# Small, long-standing buildings: their roofs barely lean in an orthophoto and they have not
# changed between the 2023 imagery and today's OSM, unlike the fast-changing launch site.
STABLE_BUILDINGS = ("house", "static_caravan", "detached", "residential", "garage", "shed")


def osm_outlines(osm: OsmExtract, face: int, level: int, x0: int, y0: int, shape, max_height_m: float = 15.0):
    """Outlines of small, stable OSM buildings as (col, row) arrays in the stitched block's
    texel frame (the page math only: lat/lon -> face uv -> texel)."""
    from .pages import PAYLOAD
    out = []
    n = 1 << level
    for wid, w in osm.ways.items():
        tags = w.get("tags", {})
        if tags.get("building") not in STABLE_BUILDINGS or w["nodes"][0] != w["nodes"][-1]:
            continue
        try:
            if float(str(tags.get("height", "0")).split()[0]) > max_height_m:
                continue
        except ValueError:
            pass
        pts = osm.way_latlon(wid)
        f, u, v = cubemap.latlon_to_face_uv(pts[:, 0], pts[:, 1])
        if np.any(f != face):
            continue
        col = (u * n - x0) * PAYLOAD - 0.5
        row = (v * n - y0) * PAYLOAD - 0.5
        if col.min() >= 0 and row.min() >= 0 and col.max() < shape[1] - 1 and row.max() < shape[0] - 1:
            out.append((col, row))
    return out


def rasterise_outline(col, row, shape) -> np.ndarray:
    """1-texel-wide polyline mask of a closed outline."""
    edges = np.zeros(shape, np.float32)
    for ca, ra, cb, rb in zip(col[:-1], row[:-1], col[1:], row[1:]):
        t = np.linspace(0, 1, max(2, int(np.hypot(cb - ca, rb - ra) * 4)))
        cc = np.rint(ca + (cb - ca) * t).astype(int)
        rr = np.rint(ra + (rb - ra) * t).astype(int)
        ok = (cc >= 0) & (cc < shape[1]) & (rr >= 0) & (rr < shape[0])
        edges[rr[ok], cc[ok]] = 1.0
    return edges


def check_osm_registration(config, layer_name: str, level: int = 17, span: int = 5, max_shift: int = 12):
    """Real-world registration, informational: OSM house outlines vs the baked imagery.

    In Starbase village (~125 houses and caravans in OSM), the outlines placed by the page
    math (lat/lon -> face uv -> texel) are rasterised and correlated with the gradient
    magnitude of a baked L17 block. The peak says roughly how far the imagery sits from where
    the page math puts OSM. It is reported, not gated: the peak is weak and is pulled by
    things the baker does not control (OSM tracing error ~1 m, roof eaves vs walls, shadows
    to the NW, houses built after the imagery). The preview is the useful output: the
    outlines should hug the roofs. The gated alignment checks are 3 and 4.
    """
    from scipy import ndimage

    from .pages import texel_size_at_centre_m
    layer = load_layer(layer_name, config)
    readers = preview.open_packs(layer.out_dir)
    try:
        osm = OsmExtract(config["paths"]["osm"])
        houses = np.array([osm.way_centroid(i) for i, w in osm.ways.items()
                           if w.get("tags", {}).get("building") in STABLE_BUILDINGS])
        site = (float(np.median(houses[:, 0])), float(np.median(houses[:, 1])))
        centre = page_for_latlon(level, *site)
        r = readers.get((centre.face, level))
        if r is None:
            print(f"[SKIP] {layer_name} OSM registration: L{level} not baked")
            return True
        img, x0, y0 = _stitch_block(r, centre, span)
        rgb = img[..., :3].astype(np.float32)
        luma = ndimage.gaussian_filter(rgb[..., 0] * 0.3 + rgb[..., 1] * 0.59 + rgb[..., 2] * 0.11, 1.0)
        solid = ndimage.binary_erosion(img[..., 3] == 255, iterations=3)
        grad = np.hypot(ndimage.sobel(luma, 1), ndimage.sobel(luma, 0)) * solid
        outlines = osm_outlines(osm, centre.face, level, x0, y0, luma.shape)
        edges = np.zeros(luma.shape, np.float32)
        for col, row in outlines:
            edges = np.maximum(edges, rasterise_outline(col, row, luma.shape))
        if len(outlines) < 5:
            print(f"[SKIP] {layer_name} OSM registration: only {len(outlines)} OSM buildings in the block")
            return True
        dx, dy, score = ncc_shift(grad, ndimage.gaussian_filter(edges, 1.0) * solid, max_shift)
        # Ground size of a texel here: the face-centre size shrunk by the gnomonic stretch.
        f, u, v = cubemap.latlon_to_face_uv(*site)
        s, t = 2 * u - 1, 2 * v - 1
        texel_m = texel_size_at_centre_m(level) / (1 + s * s + t * t) ** 0.75
        d = float(np.hypot(dx, dy))
        print(f"[INFO] {layer_name} OSM registration L{level} {span}x{span} pages around {centre}: "
              f"{len(outlines)} OSM house outlines; correlation peak puts the imagery ({dx:+.2f}, {dy:+.2f}) "
              f"texels (+col east, +row south) = {d * texel_m:.2f} m from OSM (texel {texel_m:.3f} m), "
              f"NCC {score:.3f}", flush=True)
        over = img[..., :3].copy()
        over[edges > 0] = (255, 0, 255)
        path = os.path.join(config["paths"]["previews"], f"validation_osm_{layer_name}_L{level}.png")
        im = Image.fromarray(over)
        ImageDraw.Draw(im).text((4, 4), f"{layer_name} L{level}: magenta = OSM house outlines placed by the page math",
                                fill=(255, 255, 0))
        im.save(path)
        print(f"       preview: {path}")
        return True
    finally:
        for rd in readers.values():
            rd.close()


def run_all(config, workers: int) -> bool:
    results = [
        check_format_vector(),
        check_orientation(config, workers),
        check_synthetic_reprojection(config, workers),
        check_real_alignment(config, "starbase_noaa2022", "Starbase Integration Tower 1", 17),
        check_real_alignment(config, "starbase_noaa2022", "Starbase Integration Tower 1", 18),
        check_real_alignment(config, "starbase_naip2024", "Starbase Integration Tower 2", 17),
        check_osm_registration(config, "starbase_noaa2022", 17),
        check_osm_registration(config, "starbase_naip2024", 17),
    ]
    ok = all(results)
    print(json.dumps({"validation": "PASS" if ok else "FAIL", "checks": len(results), "passed": sum(results)}))
    return ok
