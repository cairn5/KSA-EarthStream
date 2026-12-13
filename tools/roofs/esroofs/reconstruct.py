"""The per-building interface: footprint + OSM id in, mesh parts + metadata out.

    ctx = Context.open()                                  # point cells, rasters, LoD1 heights
    res = reconstruct("way/984432804", polygon_6343, tags, ctx)
    res.parts      -> {"roof": Mesh, "walls": Mesh, "base": Mesh}   EPSG:6343 E, N + NAVD88 z, metres
    res.meta       -> dict (roof type, planes, heights, RMSE, point counts, fallback reason, ...)
    res.soup       -> the solid as a triangle soup (for re-emitting with other UV layouts)
    res.trim       -> what the tile emitter needs for the trim-band UVs

Decision order (task brief): lattice/steel structures get no LoD2 roof and are emitted as the
LoD1 prism at the mapped height (so a tile never loses Tower 2 or a crane); vertical and
horizontal cylinders are fitted next; everything else goes through the general planar roof
reconstruction (with coarser settings for hangars). When the lidar does not support a model the
building falls back to a flat roof at the 90th percentile of its roof points, or, when the lidar
shows no structure (built after early 2023, a canopy, vehicles or containers on the lot), to an
LoD1 prism; the reason is always recorded in meta["fallback"]. Roof faces lower than LOW_FACE_M
above ground are never emitted: a few are lifted (hybrid, meta["hybrid"]), many mean LoD1.

Optional context: ctx.neighbours (set by Context.set_neighbours) holds every footprint with its
height prior; lidar points well above a building's own prior next to a much taller neighbour are
that neighbour's (a Mega Bay's roof edge over the Raptor Nest) and are dropped.
"""

from __future__ import annotations

import csv
import math
from dataclasses import dataclass, field
from pathlib import Path

import numpy as np
import shapely
from shapely import affinity
from shapely.geometry import Polygon

from . import config
from .gather import gather
from .mesh import Soup, fix_winding, parts_meshes, storey_height, translate, watertight, soup_volume
from .osm import parse_metres
from .roofmodel import HANGAR, HOUSE, RoofFail, classify, fit_roof
from .shapes import (cap_z, circularity, horizontal_tank, lattice_score, lidar_circle, principal_rect, saddles,
                     top_profile, top_surface, vertical_cylinder, wall_circle)
from .solid import build_solid, clean_footprint, polygons_of

RESIDENTIAL = {"house", "residential", "apartments", "static_caravan", "detached", "terrace", "bungalow",
               "semidetached_house", "dormitory", "hotel", "cabin", "office"}
HANGAR_WORDS = ("mega bay", "megabay", "high bay", "gigabay", "starfactory", "hangar", "payload processing")
MIN_OCCUPANCY = 0.35
LATTICE_TAGS = {"tower", "mast", "crane", "communications_tower", "lattice"}
LOW_FACE_M = 2.0          # roof faces lower than this above ground are not roofs (vehicles, clutter, slabs)
MIN_RIDGE_M = 2.5         # a building whose lidar roof never reaches this is not standing in the 2023 lidar
LOW_SHARE_PRISM = 0.5     # more of the roof than this below LOW_FACE_M: LoD1 prism
LOW_SHARE_LOD1_FILL = 0.15  # low faces covering more than this (or occupancy < 0.8) are lifted to the LoD1 height
DENSE_HIGH_M2 = 400.0     # points above the mapped-height prior spread over this much area are a real roof part
NEIGHBOUR_GAP_M = 3.0     # neighbours closer than this can drop their roof edge into a footprint's buffer
NEIGHBOUR_REACH_M = 25.0  # ... and only points this close to the taller neighbour are reassigned


@dataclass
class Context:
    store: object
    rasters: object | None
    lod1: dict = field(default_factory=dict)
    neighbours: object | None = None     # (keys, polygons, priors, STRtree) or None

    def set_neighbours(self, footprints):
        """footprints: iterable of (osm key, Polygon EPSG:6343, tags). Every footprint of the site, the
        excluded ones included (their roofs spill into neighbours too)."""
        keys, polys, priors = [], [], []
        for k, poly, tags in footprints:
            keys.append(k)
            polys.append(poly)
            priors.append(height_prior(k, tags or {}, self))
        self.neighbours = (keys, polys, np.array([np.nan if p is None else p for p in priors], float),
                           shapely.STRtree(polys))

    @classmethod
    def open(cls, work: Path = config.WORK, dem_dir=config.DEM_DIR, msh_dir=None, ortho_dir=config.ORTHO_DIR,
             lod1_csv: Path = config.LOD1_CSV):
        from .points import CellStore
        from .rasters import Rasters
        lod1 = {}
        if lod1_csv and Path(lod1_csv).exists():
            with open(lod1_csv, newline="", encoding="utf-8") as fh:
                for row in csv.DictReader(fh):
                    lod1[row["osm"]] = row
        return cls(CellStore(work), Rasters(dem_dir, msh_dir, ortho_dir), lod1)


@dataclass
class Result:
    key: str
    meta: dict
    soup: Soup | None
    parts: dict | None
    trim: dict | None
    faces: list | None = None          # [(Polygon abs, (a, b, c) abs)] for previews/validation
    points: np.ndarray | None = None   # roof points used (abs) for residual overlays
    residual: np.ndarray | None = None


# ------------------------------------------------------------------------------------------ helpers

def ortho_window(poly, pad=1.0, px=0.25):
    e0, n0, e1, n1 = poly.bounds
    f = lambda v: math.floor(v / px) * px
    c = lambda v: math.ceil(v / px) * px
    return (f(e0 - pad), f(n0 - pad), c(e1 + pad), c(n1 + pad))


def lod1_height(key, tags, ctx):
    h = parse_metres(tags.get("height"))
    if h:
        return h, "osm_height"
    lv = tags.get("building:levels")
    try:
        if lv:
            return float(lv) * 3.0 + (parse_metres(tags.get("roof:height")) or 0.0), "osm_levels"
    except ValueError:
        pass
    row = ctx.lod1.get(key)
    if row and row.get("height_m"):
        try:
            return float(row["height_m"]), f"lod1:{row.get('height_source', '')}"
        except ValueError:
            pass
    b = tags.get("building", "")
    if tags.get("man_made") == "storage_tank":
        return 6.0, "default_tank"
    return (8.0 if b in ("industrial", "warehouse", "hangar", "construction") else 5.0), "default"


def height_prior(key, tags, ctx):
    """The mapped height (OSM height / levels) or the LoD1 height of tools/buildings; None if neither."""
    h = parse_metres(tags.get("height"))
    if h:
        return h
    lv = tags.get("building:levels")
    try:
        if lv:
            return float(lv) * 3.0
    except ValueError:
        pass
    row = ctx.lod1.get(key) if ctx is not None else None
    if row and row.get("height_m") and row.get("height_source") not in ("default", None):
        try:
            return float(row["height_m"])
        except ValueError:
            return None
    return None


def drop_neighbour_points(key, poly, xyz, ground, prior, ctx):
    """Points well above this building's height prior that lie near a much taller adjacent footprint
    belong to that neighbour (its roof edge, eaves or facade reaching into this outline). Returns
    (mask of points to keep, info)."""
    keep = np.ones(len(xyz), bool)
    nb = getattr(ctx, "neighbours", None)
    if nb is None or prior is None or ground is None or len(xyz) == 0:
        return keep, None
    keys, polys, priors, tree = nb
    cut = ground + prior + max(4.0, 0.3 * prior)
    high = xyz[:, 2] > cut
    if not high.any():
        return keep, None
    taller = []
    for j in tree.query(poly.buffer(NEIGHBOUR_GAP_M), predicate="intersects"):
        if keys[j] == key or not np.isfinite(priors[j]):
            continue
        if priors[j] >= max(prior + 6.0, 1.5 * prior):
            taller.append(j)
    if not taller:
        return keep, None
    hi = np.flatnonzero(high)
    pts = shapely.points(xyz[hi, 0], xyz[hi, 1])
    hrel = xyz[hi, 2] - ground
    near = np.zeros(len(hi), bool)
    for j in taller:
        d = shapely.distance(polys[j], pts)
        # the neighbour's roof (at least 60 % of its prior) within reach, or its facade/eaves right at its outline;
        # a lower roof part further in is this building's own (the Starfactory's 46 m bay next to the later Gigabay)
        near |= ((d <= NEIGHBOUR_REACH_M) & (hrel >= 0.6 * priors[j])) | (d <= 1.0)
    keep[hi[near]] = False
    if keep.all():
        return keep, None
    return keep, {"dropped": int((~keep).sum()), "above_navd88_m": round(cut, 2),
                  "taller_neighbours": [keys[j] for j in taller]}


def dense_area(xyz, cell=1.0, min_pts=2):
    """Area (m2) of the 1 m cells holding at least min_pts of the points."""
    if len(xyz) == 0:
        return 0.0
    ij = np.floor(xyz[:, :2] / cell).astype(np.int64)
    _, cnt = np.unique(ij, axis=0, return_counts=True)
    return float((cnt >= min_pts).sum() * cell * cell)


def occupancy(poly, xyz, cell=1.0):
    """Fraction of the footprint's 1 m cells (inside the 0.5 m-eroded outline) holding a roof point."""
    inner = poly.buffer(-0.5)
    if inner.is_empty:
        inner = poly
    e0, n0, e1, n1 = inner.bounds
    W, H = max(1, int(math.ceil((e1 - e0) / cell))), max(1, int(math.ceil((n1 - n0) / cell)))
    gx = e0 + (np.arange(W) + 0.5) * cell
    gy = n0 + (np.arange(H) + 0.5) * cell
    GX, GY = np.meshgrid(gx, gy)
    ins = shapely.contains_xy(inner, GX.ravel(), GY.ravel())
    if ins.sum() == 0:
        return 0.0
    if len(xyz) == 0:
        return 0.0
    ij = np.floor((xyz[:, :2] - [e0, n0]) / cell).astype(np.int64)
    ok = (ij[:, 0] >= 0) & (ij[:, 0] < W) & (ij[:, 1] >= 0) & (ij[:, 1] < H)
    occ = np.zeros(W * H, bool)
    occ[ij[ok, 1] * W + ij[ok, 0]] = True
    return float((occ & ins).sum() / ins.sum())


def eval_points(poly, xyz, cell=0.5, erode=0.5):
    """Roof-surface points for residuals: the highest point per 0.5 m cell inside the footprint eroded
    by 0.5 m (keeps facade returns and points under eaves out of the roof RMSE)."""
    inner = poly.buffer(-erode)
    if inner.is_empty or inner.area < 0.3 * poly.area:
        inner = poly
    ins = shapely.contains_xy(inner, xyz[:, 0], xyz[:, 1])
    return top_surface(xyz[ins], cell)


def planar_residuals(faces_local, pts_local, res=0.25):
    """Vertical residual (point z - model z) for points inside any face; NaN elsewhere."""
    out = np.full(len(pts_local), np.nan)
    if not faces_local or len(pts_local) == 0:
        return out
    polys = [p for p, _, _ in faces_local]
    tree = shapely.STRtree(polys)
    pts = shapely.points(pts_local[:, 0], pts_local[:, 1])
    pi, fi = tree.query(pts, predicate="intersects")
    seen = np.zeros(len(pts_local), bool)
    for i, f in zip(pi, fi):
        if seen[i]:
            continue
        seen[i] = True
        a, b, c = faces_local[f][1]
        out[i] = pts_local[i, 2] - (a * pts_local[i, 0] + b * pts_local[i, 1] + c)
    return out


def stats(res):
    r = res[~np.isnan(res)]
    if len(r) == 0:
        return {"n": 0}
    a = np.abs(r)
    inl = r[a < 2.0]
    return {"n": int(len(r)), "rmse_m": round(float(np.sqrt(np.mean(r * r))), 3),
            "rmse_inlier_m": round(float(np.sqrt(np.mean(inl * inl))), 3) if len(inl) else None,
            "mae_m": round(float(a.mean()), 3), "p90_abs_m": round(float(np.percentile(a, 90)), 3),
            "within_0_5m": round(float(np.mean(a < 0.5)), 3), "bias_m": round(float(np.median(r)), 3)}


FALLBACK_CODES = (("p90 is only", "low_roof_2023"), ("lidar roof tops out", "low_roof_2023"),
                  ("of the fitted roof is under", "low_roof_2023"), ("no ground height", "no_ground"),
                  ("lattice/steel", "lattice_prism"), ("taller neighbour", "no_lidar"),
                  ("no lidar", "no_lidar"), ("lidar covers only", "low_lidar_coverage"), ("lidar top", "under_construction_2023"),
                  ("lying tank", "tank_lidar_mismatch"), ("roof fit failed", "fit_failed"),
                  ("roof fit error", "fit_failed"), ("solid build error", "fit_failed"), ("poor planar fit", "poor_fit"),
                  ("too few roof points", "too_few_points"))


def fallback_code(reason):
    """Short code for a fallback reason (the first listed phrase found in it)."""
    if not reason:
        return None
    for phrase, code in FALLBACK_CODES:
        if phrase in reason:
            return code
    return "other"


def _abs_plane(pl, ox, oy):
    a, b, c = pl
    return (a, b, c - a * ox - b * oy)


def _flat_faces(poly_local, z):
    return [(p, (0.0, 0.0, float(z)), 0) for p in polygons_of(poly_local)]


# ------------------------------------------------------------------------------------------ main

def reconstruct(key: str, poly, tags: dict, ctx: Context, name: str = "", force_kind: str | None = None) -> Result:
    tags = tags or {}
    name = name or tags.get("name", "")
    poly, clean_notes = clean_footprint(poly)
    meta = {"osm": key, "name": name, "building": tags.get("building"), "man_made": tags.get("man_made"),
            "area_m2": round(poly.area, 1), "perimeter_m": round(poly.length, 1),
            "circularity": round(circularity(poly), 3), "fallback": None,
            "notes": [f"footprint: {n}" for n in clean_notes],
            # every polygon of the (cleaned) footprint, each as [exterior, hole, hole, ...] rings
            "footprint_6343": [[np.round(np.asarray(r.coords), 3).tolist() for r in [q.exterior, *q.interiors]]
                               for q in polygons_of(poly)]}
    g = gather(ctx.store, poly, ctx.rasters, config.FOOTPRINT_BUFFER_M, config.GROUND_RING_M)
    meta["points"] = {"raw": g.n_raw, "used": int(len(g.xyz)), "class6": g.n_class6, "class1": g.n_class1,
                      "removed": g.removed, "density_per_m2": round(g.density, 2), "ground_points": int(len(g.ground_xyz))}
    if g.ground is None:
        # outside the lidar and the DEM: no height reference at all (tools/buildings leaves these out too)
        meta.update({"kind": "skipped", "roof_type": "skipped", "fallback_code": "no_ground",
                     "fallback": "no ground height: outside the USGS lidar and DEM coverage (not built)"})
        return Result(key, meta, None, None, None)
    ground = g.ground
    ground_min = g.ground_min if g.ground_min is not None else ground
    z_found = min(ground_min, ground) - config.FOUNDATION_DEPTH_M
    meta["ground"] = {"navd88_m": round(ground, 3), "min_navd88_m": round(ground_min, 3), "source": g.ground_src,
                      "dem_navd88_m": None if g.ground_dem is None else round(g.ground_dem, 3),
                      "foundation_navd88_m": round(z_found, 3)}
    band = "residential_wall" if (tags.get("building") in RESIDENTIAL) else "industrial_wall"
    c = poly.centroid
    ox, oy = float(c.x), float(c.y)
    win = ortho_window(poly)
    meta["ortho_window_6343"] = list(win)
    ctr, axis, L, W = principal_rect(poly)
    trim = {"ground": ground, "band": band, "axis": axis.tolist(), "origin": [ox, oy], "tank": False}
    xyz = g.xyz
    lname = name.lower()

    mm = tags.get("man_made", "")
    tank_tag = mm in ("storage_tank", "silo") or "tank" in lname or tags.get("building") in ("storage_tank", "silo")
    circ = circularity(poly)
    aspect = L / max(W, 1e-6)

    # ---------------- lattice
    is_lat, lst = lattice_score(xyz, g.ground, poly)
    tag_h = parse_metres(tags.get("height")) or 0.0
    tag_lat = mm in LATTICE_TAGS and (lst.get("height", 0) > 20 or tag_h > 20)
    lattice = force_kind is None and (is_lat or tag_lat)
    if lattice:
        lst["tagged"] = bool(tag_lat)
        meta["lattice"] = lst

    occ = occupancy(poly, xyz)
    meta["points"]["occupancy"] = round(occ, 3)

    def finish(kind, roof_type, soup, faces_abs=None, resid=None, pts=None, extra=None):
        fix = soup
        wt = watertight(fix)
        meta.update({"kind": kind, "roof_type": roof_type, "fallback_code": fallback_code(meta.get("fallback"))})
        meta["solid"] = {**wt, "volume_m3": round(soup_volume(fix), 1)}
        if extra:
            meta.update(extra)
        if resid is not None:
            meta["fit"] = stats(resid)
        pos = np.array(fix.pos).reshape(-1, 3) if len(fix) else np.zeros((0, 3))
        roofz = np.array([p[:, 2] for p, part in zip(fix.pos, fix.part) if part == 0]).ravel() if len(fix) else np.zeros(0)
        if len(roofz):
            meta["heights"] = {"ridge_navd88_m": round(float(roofz.max()), 3),
                               "ridge_above_ground_m": round(float(roofz.max() - ground), 3),
                               "roof_min_above_ground_m": round(float(roofz.min() - ground), 3)}
            eave = meta.get("eave_navd88_m")
            if eave is None:
                eave = float(roofz.min())
            meta["heights"]["eave_navd88_m"] = round(eave, 3)
            meta["heights"]["eave_above_ground_m"] = round(eave - ground, 3)
            trim["eave"] = eave
        else:
            trim["eave"] = ground + 3
        st = storey_height(max(trim["eave"] - ground, 0.5))
        meta["storey_m"] = round(st, 3)
        parts = parts_meshes(fix, ground, st, win)
        return Result(key, meta, fix, parts, trim, faces_abs, pts, resid)

    def lod1_prism(reason, kind="prism", roof_type="fallback"):
        h, src = lod1_height(key, tags, ctx)
        poly_l = affinity.translate(poly, -ox, -oy)
        soup, info = build_solid(_flat_faces(poly_l, ground + h), z_found, (ox, oy))
        meta["fallback"] = reason
        meta["height_source"] = src
        fa = [(p, (0.0, 0.0, ground + h)) for p in polygons_of(poly)]
        return finish(kind, roof_type, soup, fa, extra={"lod1_height_m": round(h, 2)})

    def htank_soup(R, z_axis):
        segs = int(np.clip(math.ceil(2 * math.pi * R / 0.6), 12, 32))
        soup = fix_winding(horizontal_tank(ctr, axis, L, R, z_axis, segs))
        sd = saddles(ctr, axis, L, R, z_axis, z_found)
        for k in range(len(sd)):
            soup.add(sd.pos[k], sd.nrm[k], sd.part[k], sd.s[k], sd.face[k])
        trim["tank"] = True
        trim["htank"] = True
        meta["eave_navd88_m"] = z_axis
        return soup

    def footprint_tank(reason):
        """Tank shape from the footprint and the OSM/LoD1 height (no usable lidar)."""
        h, src = lod1_height(key, tags, ctx)
        meta["fallback"] = reason + ": tank from footprint"
        meta["height_source"] = src
        trim["tank"] = True
        if aspect >= 1.8 and tank_tag:
            R = max(0.3, min(W / 2, h / 2))
            z_axis = ground + h - R
            soup = htank_soup(R, z_axis)
            return finish("htank", "fallback", soup, extra={"lod1_height_m": round(h, 2)})
        if circ > 0.85:
            R, cx, cy = math.sqrt(poly.area / math.pi), ox, oy
        else:
            R, cx, cy = W / 2, float(ctr[0]), float(ctr[1])
        rise = min(0.25 * R, 0.3 * h) if tank_tag else 0.0
        segs = int(np.clip(math.ceil(2 * math.pi * R / 1.0), 16, 64))
        soup = fix_winding(vertical_cylinder(cx, cy, R, z_found, ground + h - rise, "dome" if rise > 0 else "flat", rise, segs))
        meta["eave_navd88_m"] = ground + h - rise
        return finish("cylinder", "fallback", soup, extra={"lod1_height_m": round(h, 2),
                                                           "cylinder": {"centre_6343": [cx, cy], "radius_m": round(R, 3), "circle_source": "footprint",
                                                                        "cap": "dome" if rise > 0 else "flat", "cap_rise_m": round(rise, 3)}})

    def flat_fallback(reason, kind="building"):
        z = float(np.percentile(xyz[:, 2], 90))
        if z - ground < MIN_RIDGE_M:
            return lod1_prism(f"{reason.split(':')[0]}; the lidar p90 is only {z - ground:.1f} m above ground "
                              f"(vehicles or containers on the lot in early 2023, built later): LoD1 prism")
        poly_l = affinity.translate(poly, -ox, -oy)
        soup, info = build_solid(_flat_faces(poly_l, z), z_found, (ox, oy))
        meta["fallback"] = reason
        ev = eval_points(poly, xyz)
        fa = [(p, (0.0, 0.0, z)) for p in polygons_of(poly)]
        return finish(kind, "fallback", soup, fa, ev[:, 2] - z, ev, extra={"flat_height_navd88_m": round(z, 3)})

    prior = height_prior(key, tags, ctx)
    if len(xyz) and not lattice:
        keep, nbinfo = drop_neighbour_points(key, poly, xyz, g.ground, prior, ctx)
        if nbinfo:
            meta["points"]["removed"]["taller_neighbour"] = nbinfo["dropped"]
            meta["neighbour_points"] = nbinfo
            meta["notes"].append(f"{nbinfo['dropped']} points above {nbinfo['above_navd88_m']} m NAVD88 next to "
                                 f"{', '.join(nbinfo['taller_neighbours'])} left to that taller neighbour")
            xyz = xyz[keep]
            occ = occupancy(poly, xyz)
            meta["points"]["occupancy"] = round(occ, 3)
    H95 = float(np.percentile(xyz[:, 2], 95)) - ground if len(xyz) else 0.0
    h_osm = parse_metres(tags.get("height"))
    if h_osm is None and tags.get("building:levels"):
        try:
            h_osm = 3.0 * float(tags["building:levels"])
        except ValueError:
            h_osm = None
    why = None
    if len(xyz) < 15:
        why = "no lidar points on the footprint"
    elif occ < MIN_OCCUPANCY:
        why = f"lidar covers only {occ:.0%} of the footprint"
    elif h_osm and h_osm > 8 and H95 < 0.5 * h_osm:
        why = f"lidar top {H95:.1f} m is under half the mapped height {h_osm:.1f} m (under construction in early 2023)"
    meta["points"]["height_p95_above_ground_m"] = round(H95, 2)
    if h_osm and len(xyz) and not why and not lattice:
        # mapped height as a prior: drop points far above it (cranes and booms over the building), unless
        # they cover a real area (a taller roof part the mapped height misses)
        cut = ground + max(1.5 * h_osm, h_osm + 6.0)
        hi = xyz[:, 2] > cut
        if hi.any():
            da = dense_area(xyz[hi])
            if da >= DENSE_HIGH_M2:
                meta["notes"].append(f"{int(hi.sum())} points above the mapped-height prior kept: they cover "
                                     f"{da:.0f} m2 (a roof part taller than the mapped {h_osm:.1f} m)")
            elif hi.mean() < 0.3:
                meta["points"]["removed"]["above_mapped_height"] = int(hi.sum())
                xyz = xyz[~hi]
    if lattice:
        return lod1_prism("lattice/steel structure (tower, crane): no LoD2 roof is fitted; the LoD1 prism at the "
                          "mapped height stands in so the tile keeps it (Tower 1 is excluded via exclusions.json; "
                          "Tower 2 is not modelled by KSAStarship)", kind="lattice", roof_type="lattice_prism")
    if why:
        why += " (built or changed after Jan-Feb 2023, demolished, or open structure)"
        if tank_tag or circ > 0.85:
            return footprint_tank(why)
        return lod1_prism(why + ": LoD1 prism")

    # ---------------- horizontal tank
    if force_kind in (None, "htank") and tank_tag and aspect >= 1.8:
        R = max(0.3, W / 2)
        tp = top_surface(xyz, 0.5)
        across = np.array([-axis[1], axis[0]])
        t = (tp[:, :2] - ctr) @ across
        crest = tp[np.abs(t) < 0.5 * R, 2]
        if len(crest) >= 5:
            z_axis = float(np.median(crest)) - R
            zz = z_axis + np.sqrt(np.clip(R * R - t * t, 0, None))
            resid = np.where(np.abs(t) < R, tp[:, 2] - zz, np.nan)
            ok = np.abs(resid[~np.isnan(resid)])
            if len(ok) >= 5 and np.mean(ok < 0.5) >= 0.4 and z_axis - R > ground - 0.5:
                soup = htank_soup(R, z_axis)
                return finish("htank", "cylinder", soup, None, resid, tp,
                              {"cylinder": {"axis_e": float(axis[0]), "axis_n": float(axis[1]), "length_m": round(float(L), 2),
                                            "radius_m": round(float(R), 2), "axis_navd88_m": round(z_axis, 2)}})
        return footprint_tank("lying tank: lidar crest does not fit a cylinder of the mapped width")

    # ---------------- vertical cylinder
    if force_kind in (None, "cylinder") and (tank_tag or circ > 0.85 or force_kind == "cylinder"):
        if circ > 0.85:
            R_fp = math.sqrt(poly.area / math.pi)
            cfp = np.array([ox, oy])
        else:
            R_fp = W / 2
            cfp = ctr
        lc = lidar_circle(xyz, cfp)
        src = "footprint"
        cx, cy, R = float(cfp[0]), float(cfp[1]), R_fp
        if lc and lc["rms"] < max(0.25, 0.06 * lc["R"]) and abs(lc["R"] - R_fp) < 0.3 * R_fp + 0.5 \
                and math.hypot(lc["cx"] - cfp[0], lc["cy"] - cfp[1]) < 0.3 * R_fp + 0.5:
            cx, cy, R, src = lc["cx"], lc["cy"], lc["R"], "lidar"
        wc = None
        if src == "footprint" and g.ground is not None and H95 > 4.0 * R_fp:
            # tall and slender (a ship or booster on display): take the axis from the side returns
            wc = wall_circle(xyz, g.ground, cfp, R_fp)
            if wc:
                cx, cy, R, src = wc["cx"], wc["cy"], wc["R"], "lidar_walls"
        inside = np.hypot(xyz[:, 0] - cx, xyz[:, 1] - cy) < 0.97 * R
        prof = top_profile(xyz[inside], cx, cy, R, g.ground) if inside.sum() >= 8 else None
        if prof is not None and prof["z_eave"] - ground > 1.0 and (circ > 0.85 or src != "footprint"):
            segs = int(np.clip(math.ceil(2 * math.pi * R / 1.0), 16, 64))
            soup = fix_winding(vertical_cylinder(cx, cy, R, z_found, prof["z_eave"], prof["cap"], prof["rise"], segs))
            tp = prof["points"]
            r = np.hypot(tp[:, 0] - cx, tp[:, 1] - cy)
            zz = cap_z(prof["cap"], r, R, prof["z_eave"], prof["rise"])
            resid = tp[:, 2] - zz
            trim["tank"] = True
            meta["eave_navd88_m"] = prof["z_eave"]
            cyl = {"centre_6343": [round(cx, 3), round(cy, 3)], "radius_m": round(R, 3), "circle_source": src,
                   "rim_rms_m": None if not lc else round(lc["rms"], 3), "footprint_radius_m": round(R_fp, 3),
                   "wall_fit": wc, "offset_from_footprint_m": round(math.hypot(cx - cfp[0], cy - cfp[1]), 2),
                   "cap": prof["cap"], "cap_rise_m": round(prof["rise"], 3), "cap_window_m": prof["window_m"],
                   "eave_above_ground_m": round(prof["z_eave"] - ground, 3), "profile_rmse_m": round(prof["rmse_m"], 3)}
            return finish("cylinder", "cylinder", soup, None, resid, tp, {"cylinder": cyl})
        meta["notes"].append("cylinder rejected: " + ("no usable top profile" if prof is None else
                                                      ("too low" if prof["z_eave"] - ground <= 1.0 else "lidar circle disagrees with a non-round footprint")))

    # ---------------- general roof (hangars with coarser settings)
    hangar = any(w in lname for w in HANGAR_WORDS) or (poly.area >= 1500 and H95 >= 12)
    params = HANGAR if (hangar or poly.area > 6000) else HOUSE
    kind = "hangar" if hangar else "building"
    poly_l = affinity.translate(poly, -ox, -oy)
    pts_l = xyz - [ox, oy, 0]
    try:
        dropped = {}
        fit = fit_roof(poly_l, pts_l, params, dropped)
        if dropped:
            meta["notes"].append(f"{dropped['clutter_planes_dropped']} small plane(s) far above the roof dropped as clutter")
    except RoofFail as e:
        return flat_fallback(f"roof fit failed ({e}): flat roof at p90", kind)
    except Exception as e:      # geometry trouble: never lose the building
        return flat_fallback(f"roof fit error ({type(e).__name__}: {e}): flat roof at p90", kind)
    # ---------------- no roof faces near the ground: vehicles, containers or slabs on a lot built after 2023,
    # or the unfinished part of a building. A few low faces are lifted (hybrid), many mean the LoD1 prism.
    fa = np.array([p.area for p, _, _ in fit.faces])
    fz = np.array([pl[0] * p.representative_point().x + pl[1] * p.representative_point().y + pl[2] - ground
                   for p, pl, _ in fit.faces])
    vz = [pl[0] * np.asarray(p.exterior.coords)[:, 0] + pl[1] * np.asarray(p.exterior.coords)[:, 1] + pl[2] - ground
          for p, pl, _ in fit.faces]
    ridge_rel = float(max(v.max() for v in vz))
    low = (fz < LOW_FACE_M) | (np.array([v.min() for v in vz]) < 0.75 * LOW_FACE_M)
    low_share = float(fa[low].sum() / max(fa.sum(), 1e-9))
    meta["low_faces"] = {"share": round(low_share, 3), "ridge_above_ground_m": round(ridge_rel, 2)}
    if ridge_rel < MIN_RIDGE_M:
        return lod1_prism(f"lidar roof tops out {ridge_rel:.1f} m above ground (vehicles or containers on the lot in "
                          f"early 2023, built later): LoD1 prism")
    if low_share > LOW_SHARE_PRISM:
        return lod1_prism(f"{low_share:.0%} of the fitted roof is under {LOW_FACE_M:.0f} m above ground (not standing, "
                          f"or vehicles/containers, in early 2023): LoD1 prism")
    fit_faces = fit.faces
    if low.any():
        if low_share >= LOW_SHARE_LOD1_FILL or occ < 0.8:
            h_fill, src_fill = lod1_height(key, tags, ctx)
            h_fill = max(h_fill, MIN_RIDGE_M + 0.5)
            src_fill = f"LoD1 height ({src_fill})"
        else:
            hv = np.concatenate([v for v, lo in zip(vz, low) if not lo])
            h_fill = max(float(np.percentile(hv, 10)), MIN_RIDGE_M)
            src_fill = "eave level of the other faces (p10)"
        pid_fill = max(pl["id"] for pl in fit.planes) + 1
        fit.planes.append({"id": pid_fill, "points": 0, "slope_deg": 0.0, "aspect_deg": None, "rmse_m": None,
                           "abc": [0.0, 0.0, ground + h_fill], "source": "fill: " + src_fill})
        fit_faces = [f for f, lo in zip(fit.faces, low) if not lo]
        fit.faces = [((p, (0.0, 0.0, ground + h_fill), pid_fill) if lo else (p, pl, pid)) for (p, pl, pid), lo in zip(fit.faces, low)]
        meta["hybrid"] = {"low_faces": int(low.sum()), "area_m2": round(float(fa[low].sum()), 1), "share": round(low_share, 3),
                          "fill_height_above_ground_m": round(h_fill, 2), "fill_source": src_fill, "occupancy": round(occ, 3),
                          "note": f"faces under {LOW_FACE_M:.0f} m above ground replaced; their points are left out of the fit statistics"}
        meta["notes"].append(f"hybrid: {int(low.sum())} roof face(s) ({low_share:.0%} of the roof) under {LOW_FACE_M:.0f} m "
                             f"lifted to {h_fill:.1f} m ({src_fill})")
    ev = eval_points(poly, xyz)
    ev_l = ev - [ox, oy, 0]
    resid = planar_residuals(fit_faces, ev_l)
    st = stats(resid)
    # compare with the flat fallback on the same points
    zf = float(np.percentile(xyz[:, 2], 90))
    flat_within = float(np.mean(np.abs(ev[:, 2] - zf) < 0.5)) if len(ev) else 0.0
    if st.get("n", 0) < 10:
        return flat_fallback("too few roof points inside the footprint after fitting: flat roof at p90", kind)
    if st["within_0_5m"] < 0.5 and st["within_0_5m"] < flat_within + 0.1:
        return flat_fallback(f"poor planar fit ({st['within_0_5m']:.0%} of points within 0.5 m, flat "
                             f"{flat_within:.0%}): flat roof at p90", kind)
    try:
        soup, info = build_solid(fit.faces, z_found - 0.0, (0.0, 0.0))
    except Exception as e:
        return flat_fallback(f"solid build error ({type(e).__name__}: {e}): flat roof at p90", kind)
    translate(soup, (ox, oy, 0.0))
    areas = {}
    for p, pl, pid in fit.faces:
        areas[pid] = areas.get(pid, 0.0) + p.area
    rtype, rinfo = classify(fit, areas, params.min_area_m2)
    planes_out = []
    for pinf in fit.planes:
        if pinf["id"] not in areas:
            continue
        a, b, cc = _abs_plane(pinf["abc"], ox, oy)
        planes_out.append({**pinf, "abc": [a, b, cc], "area_m2": round(areas[pinf["id"]], 2),
                           "plane_eq": "z = a*E + b*N + c (EPSG:6343, NAVD88)"})
    faces_abs = [(affinity.translate(p, ox, oy), _abs_plane(pl, ox, oy)) for p, pl, _ in fit.faces]
    # eave: lowest roof height along the outline
    ext = shapely.get_coordinates(poly.boundary)
    zs = []
    for fp, pl in faces_abs:
        on = shapely.dwithin(fp.boundary, shapely.points(ext[:, 0], ext[:, 1]), 0.05)
        if on.any():
            zs.append(pl[0] * ext[on, 0] + pl[1] * ext[on, 1] + pl[2])
    eave = float(np.median(np.concatenate(zs))) if zs else None
    if rtype in ("gable", "hip", "shed", "complex") and zs:
        eave = float(np.percentile(np.concatenate(zs), 10))
    meta["eave_navd88_m"] = eave
    extra = {"planes": planes_out, "roof_info": rinfo, "params": "hangar" if params is HANGAR else "house",
             "partition": {"faces": info["faces"], "step_edges": info["step_edges"], "raster_res_m": round(fit.res, 3),
                           "snapped_vertices": fit.snapped, "snap_reverted": fit.snap_reverted,
                           "faces_made_flat_by_sanity_check": fit.sanity_replaced,
                           "continuous_pairs": len(fit.continuous_pairs), "step_pairs": len(fit.step_pairs),
                           "coverage_repair": fit.coverage, "thin_faces_merged": fit.thin_merged},
             "flat_alternative_within_0_5m": round(flat_within, 3)}
    return finish(kind, rtype, soup, faces_abs, resid, ev, extra)
