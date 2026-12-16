"""General LoD2 roofs: planar segments -> footprint partition -> snapped ridges -> faces.

Design (own):
1. Segment the roof points into planes (segment.py: PCA normals + region growing + coplanar merge).
2. Label a raster over the footprint (plus a margin) with the plane of the nearest segmented point,
   fill gaps from the nearest labelled cell, smooth with a majority filter and dissolve components
   smaller than the minimum face area. This is the roof's planar partition in plan view.
3. Vectorise the partition (one polygon per component) and simplify it as a *coverage* (shared
   edges stay shared), so the faces tile the plane with no gaps or overlaps.
4. Neighbouring faces whose planes meet near their shared boundary are 'continuous' (ridges,
   hips, valleys). Every vertex shared by continuous faces is moved to where their planes meet:
   for two planes onto their intersection line, for three or more to their common point
   (least squares with a weak pull to the original position). Boundaries between faces that do
   not meet are steps and get vertical walls in the solid.
5. Faces are clipped to the exact OSM footprint (the partition extends past it, so the clip
   gives the mapped outline, not raster stairs).
"""

from __future__ import annotations

import math
from dataclasses import dataclass, field

import numpy as np
import shapely
from scipy import ndimage
from scipy.spatial import cKDTree
from shapely.geometry import Polygon, shape
from shapely.geometry.polygon import orient

from .segment import segment, voxel_downsample


@dataclass(frozen=True)
class RoofParams:
    angle_deg: float = 12.0        # region growing: normal deviation from the region plane
    dist_m: float = 0.15           # region growing: distance to the region plane
    min_area_m2: float = 2.5       # smallest roof face kept
    max_points: int = 40000        # downsample above this
    raster_cells: int = 500        # label raster: at most this many cells across
    min_res: float = 0.25
    margin_m: float = 2.0
    max_snap_m: float = 1.5
    flat_deg: float = 4.0          # planes flatter than this are made exactly horizontal
    simplify_res: float = 2.0      # partition simplification tolerance, in raster cells
    min_width_m: float = 0.8       # faces thinner than this are dissolved into their neighbours


HOUSE = RoofParams()
HANGAR = RoofParams(angle_deg=8.0, dist_m=0.25, min_area_m2=20.0, max_points=50000, raster_cells=600, min_res=0.5,
                    max_snap_m=3.0, flat_deg=3.0, min_width_m=3.0)


@dataclass
class RoofFit:
    faces: list                    # (Polygon local, (a, b, c), plane id)
    planes: list                   # dicts per plane
    origin: tuple
    res: float
    snapped: int = 0
    snap_reverted: bool = False
    continuous_pairs: list = field(default_factory=list)
    step_pairs: list = field(default_factory=list)
    n_points_used: int = 0
    labels: np.ndarray | None = None
    sanity_replaced: int = 0
    pair_stats: list = field(default_factory=list)
    coverage: dict = field(default_factory=dict)
    thin_merged: int = 0


class RoofFail(Exception):
    pass


def _plane_abc(n, d):
    return (-n[0] / n[2], -n[1] / n[2], -d / n[2])


def _majority(lab, nlab, iters=2, size=3):
    if nlab <= 1:
        return lab
    for _ in range(iters):
        best = np.full(lab.shape, -1.0, np.float32)
        out = lab.copy()
        for l in range(nlab):
            c = ndimage.uniform_filter((lab == l).astype(np.float32), size=size, mode="nearest")
            m = c > best
            best[m] = c[m]
            out[m] = l
        lab = out
    return lab


def _fill_nearest(lab):
    bad = lab < 0
    if not bad.any() or bad.all():
        return lab
    _, (ri, ci) = ndimage.distance_transform_edt(bad, return_indices=True)
    return lab[ri, ci]


def fit_roof(poly_local: Polygon, xyz_local: np.ndarray, params: RoofParams, log_extra: dict | None = None) -> RoofFit:
    """poly_local / xyz_local are in a local frame (footprint centroid at 0,0)."""
    if len(xyz_local) < 15:
        raise RoofFail("fewer than 15 roof points")
    area = poly_local.area
    P = xyz_local
    spacing = math.sqrt(area / max(len(P), 1))
    if len(P) > params.max_points:
        v = math.sqrt(area / params.max_points)
        P = P[voxel_downsample(P, v)]
        spacing = max(spacing, math.sqrt(area / max(len(P), 1)))
    labels, planes = segment(P, spacing, params.angle_deg, max(params.dist_m, 0.1 * spacing), params.min_area_m2)
    if not planes:
        raise RoofFail("no planar roof segments")
    # small planes standing far above the main roof are clutter (crane booms, masts, lifted loads)
    dens = len(P) / max(area, 1.0)
    pa = np.array([len(pl.idx) / dens for pl in planes])
    pz = np.array([float(np.median(P[pl.idx, 2])) for pl in planes])
    order = np.argsort(pz)
    cw = np.cumsum(pa[order])
    ref = pz[order][np.searchsorted(cw, 0.5 * cw[-1])]
    drop = (pa < max(15.0, 0.03 * area)) & (pz > ref + 5.0)
    # planes mostly outside the footprint belong to a neighbour (its roof edge or facade in the buffer)
    inside = shapely.contains_xy(poly_local, P[:, 0], P[:, 1])
    fin = np.array([inside[pl.idx].mean() for pl in planes])
    drop |= fin < 0.5
    if drop.any():
        keep_ids = np.flatnonzero(~drop)
        remap = -np.ones(len(planes), int)
        remap[keep_ids] = np.arange(len(keep_ids))
        labels = np.where(labels >= 0, remap[np.maximum(labels, 0)], -1)
        planes = [planes[i] for i in keep_ids]
        if log_extra is not None:
            log_extra["clutter_planes_dropped"] = int(drop.sum())

    # plane coefficients; near-flat planes snapped to horizontal (keeps flat roofs exactly flat)
    abc = []
    pinfo = []
    for k, pl in enumerate(planes):
        pts = P[pl.idx]
        if pl.slope_deg < params.flat_deg:
            z = float(np.median(pts[:, 2]))
            a = b = 0.0
            c = z
        else:
            a, b, c = _plane_abc(pl.n, pl.d)
        abc.append((a, b, c))
        pinfo.append({"id": k, "points": int(len(pl.idx)), "slope_deg": round(pl.slope_deg, 2) if pl.slope_deg >= params.flat_deg else 0.0,
                      "aspect_deg": round(pl.aspect_deg, 1) if pl.slope_deg >= params.flat_deg else None,
                      "rmse_m": round(pl.rmse, 3), "abc": [float(a), float(b), float(c)]})

    # ---- label raster
    e0, n0, e1, n1 = poly_local.bounds
    M = max(params.margin_m, params.max_snap_m + 1.0)
    span = max(e1 - e0, n1 - n0) + 2 * M
    res = max(params.min_res, span / params.raster_cells, 0.6 * spacing)
    W = int(math.ceil((e1 - e0 + 2 * M) / res))
    H = int(math.ceil((n1 - n0 + 2 * M) / res))
    x0, y1 = e0 - M, n1 + M
    gx = x0 + (np.arange(W) + 0.5) * res
    gy = y1 - (np.arange(H) + 0.5) * res
    GX, GY = np.meshgrid(gx, gy)
    lp = labels >= 0
    tree = cKDTree(P[lp, :2])
    dist, idx = tree.query(np.c_[GX.ravel(), GY.ravel()], k=1, distance_upper_bound=max(1.5 * spacing, 1.5 * res, 0.75))
    lab = np.full(W * H, -1, np.int32)
    ok = np.isfinite(dist)
    lab[ok] = labels[lp][idx[ok]]
    lab = lab.reshape(H, W)
    lab = _fill_nearest(lab)
    nl = len(planes)
    lab = _majority(lab, nl, iters=2, size=3)
    # dissolve small components (inside the footprint area only matters, but do it everywhere)
    min_cells = max(4, int(params.min_area_m2 / (res * res)))
    for _ in range(3):
        changed = False
        for l in range(nl):
            comp, ncomp = ndimage.label(lab == l)
            if ncomp == 0:
                continue
            sizes = ndimage.sum_labels(np.ones_like(comp), comp, index=np.arange(1, ncomp + 1))
            small = list(np.flatnonzero(sizes < min_cells) + 1)
            # thin slivers (facade returns, parapets) vanish under an erosion of half the minimum width
            it_ = max(1, int(round(params.min_width_m / res / 2)))
            core = ndimage.binary_erosion(comp > 0, iterations=it_)
            alive = set(np.unique(comp[core]).tolist())
            small += [k for k in range(1, ncomp + 1) if k not in alive and k not in small]
            small = np.array(small, int)
            if len(small):
                lab[np.isin(comp, small)] = -1
                changed = True
        if not changed:
            break
        if (lab < 0).all():
            raise RoofFail("partition vanished")
        lab = _fill_nearest(lab)
    used = sorted(set(np.unique(lab).tolist()) - {-1})
    if not used:
        raise RoofFail("empty partition")

    # ---- vectorise + coverage simplify
    from rasterio.features import shapes
    from rasterio.transform import Affine
    tr = Affine(res, 0, x0, 0, -res, y1)
    geoms, vals = [], []
    for g, v in shapes(lab.astype(np.int32), transform=tr):
        if v < 0:
            continue
        geoms.append(shape(g))
        vals.append(int(v))
    simp = shapely.coverage_simplify(np.array(geoms, dtype=object), tolerance=params.simplify_res * res, simplify_boundary=False)
    faces0 = []
    for g, v in zip(simp, vals):
        for p in getattr(g, "geoms", [g]):
            if isinstance(p, Polygon) and p.area > 1e-6 and p.is_valid:
                faces0.append((orient(p, 1.0), v))
    if not faces0:
        raise RoofFail("vectorisation failed")

    fit = RoofFit([], pinfo, (0.0, 0.0), res, n_points_used=int(len(P)), labels=lab)
    faces0 = _sanity(faces0, abc, P, pinfo, fit, poly_local)
    faces = _snap(faces0, abc, params, res, fit)
    # ---- clip to the footprint
    out = []
    for poly, v in faces:
        c = poly.intersection(poly_local)
        for p in getattr(c, "geoms", [c]):
            if isinstance(p, Polygon) and p.area > 0.01:
                out.append((p, abc[v], v))
    if not out:
        raise RoofFail("no faces inside the footprint")
    out, fit.thin_merged = merge_thin_faces(out, params.min_width_m)
    fit.faces, fit.coverage = repair_coverage(out, poly_local)
    return fit


def merge_thin_faces(faces, min_width):
    """Faces that clipping to the outline left thinner than min_width (a neighbour's plane or a facade
    band reaching just inside the footprint: the strips along a Mega Bay's roof edge) take the plane of
    the face they share most boundary with."""
    thin = []
    for i, (p, _, _) in enumerate(faces):
        core = p.buffer(-0.5 * min_width, join_style="mitre")
        if core.is_empty or core.area < 0.05 * p.area:
            thin.append(i)
    if not thin or len(thin) == len(faces):
        return faces, 0
    out = list(faces)
    todo = set(thin)
    merged = 0
    while todo:          # a strip touching only other strips takes its plane once one of them is resolved
        done = []
        for i in sorted(todo):
            p = faces[i][0]
            best, bl = None, 0.0
            for j, (q, _, _) in enumerate(faces):
                if j in todo:
                    continue
                L = p.boundary.intersection(q.buffer(1e-6)).length
                if L > bl:
                    best, bl = j, L
            if best is not None and bl > 0:
                out[i] = (p, out[best][1], out[best][2])
                done.append(i)
        if not done:
            break
        todo -= set(done)
        merged += len(done)
    return out, merged


def repair_coverage(faces, footprint):
    """Make the faces tile the footprint exactly: overlaps go to the larger face, and every gap
    (snapping and the sanity pass can open small ones) joins the face it shares most boundary with.
    A gap left open would become walls inside the roof, or a pinch once vertices are welded."""
    from shapely.ops import unary_union
    order = sorted(range(len(faces)), key=lambda i: -faces[i][0].area)
    polys, held = {}, None
    over = 0.0
    for i in order:
        p = faces[i][0]
        if held is not None and p.intersects(held):
            q = p.difference(held)
            over += p.area - q.area
            p = q
        if p.is_empty:
            continue
        polys[i] = p
        held = p if held is None else held.union(p)
    gap_area, n_gaps = 0.0, 0
    gaps = footprint.difference(unary_union(list(polys.values()))) if polys else footprint
    # a gap can be a real hole joined to hair-thin slivers along the outline (clipping rounds each face's
    # cut slightly differently). Only the core of a gap is filled: slivers under 2 cm wide are left, the
    # solid builder's 2 cm vertex weld closes them, and merging one into a face would give it a spike.
    pieces = []
    for g in getattr(gaps, "geoms", [gaps]):
        if not isinstance(g, Polygon) or g.area <= 1e-9:
            continue
        core = g.buffer(-0.01, join_style="mitre").buffer(0.01, join_style="mitre").intersection(g)
        pieces += [q for q in getattr(core, "geoms", [core]) if isinstance(q, Polygon) and q.area > 1e-6]
    for g in pieces:
        gb = g.boundary
        best, blen = None, 0.0
        for i, p in polys.items():
            L = gb.intersection(p.buffer(1e-6)).length
            if L > blen:
                best, blen = i, L
        if best is None:
            continue
        polys[best] = polys[best].union(g)
        gap_area += g.area
        n_gaps += 1
    out = []
    for i in sorted(polys):
        for p in getattr(polys[i], "geoms", [polys[i]]):
            if isinstance(p, Polygon) and p.area > 1e-6:
                out.append((orient(p, 1.0), faces[i][1], faces[i][2]))
    return out, {"gaps_filled": n_gaps, "gap_area_m2": round(gap_area, 4), "overlap_removed_m2": round(over, 4)}


def _sanity(faces0, abc, P, pinfo, fit, footprint):
    """A face whose plane, extrapolated over the face, leaves the height range of the roof points (or
    does not describe the points inside it) gets a flat plane at the median height of its points."""
    zlo, zhi = float(np.percentile(P[:, 2], 1)) - 1.0, float(P[:, 2].max()) + 1.0
    out = []
    for poly, v in faces0:
        a, b, c = abc[v]
        clip = poly.intersection(footprint)
        if clip.is_empty:
            out.append((poly, v))
            continue
        xy = shapely.get_coordinates(clip)
        zv = a * xy[:, 0] + b * xy[:, 1] + c
        inside = shapely.contains_xy(poly, P[:, 0], P[:, 1])
        pin = P[inside]
        bad = zv.min() < zlo or zv.max() > zhi
        if not bad and len(pin) >= 10:
            r = pin[:, 2] - (a * pin[:, 0] + b * pin[:, 1] + c)
            bad = float(np.median(np.abs(r))) > 1.0
        if bad:
            z = float(np.median(pin[:, 2])) if len(pin) >= 5 else float(np.clip(np.median(zv), zlo, zhi))
            abc.append((0.0, 0.0, z))
            nid = len(abc) - 1
            pinfo.append({"id": nid, "points": int(len(pin)), "slope_deg": 0.0, "aspect_deg": None, "rmse_m": None,
                          "abc": [0.0, 0.0, z], "replaces": int(v), "why": "plane left the roof's height range over this face"})
            fit.sanity_replaced += 1
            out.append((poly, nid))
        else:
            out.append((poly, v))
    return out


def _snap(faces0, abc, params, res, fit):
    """Move vertices shared by 'continuous' faces onto the planes' intersection."""
    def key(p):
        return (round(float(p[0]), 6), round(float(p[1]), 6))

    vinc = {}       # vertex key -> set(face idx)
    edges = {}      # undirected edge -> list of face idx
    rings = []
    for fi, (p, v) in enumerate(faces0):
        rr = [np.asarray(p.exterior.coords)[:-1]] + [np.asarray(r.coords)[:-1] for r in p.interiors]
        rings.append(rr)
        for r in rr:
            for i in range(len(r)):
                a, b = key(r[i]), key(r[(i + 1) % len(r)])
                vinc.setdefault(a, set()).add(fi)
                edges.setdefault(tuple(sorted((a, b))), []).append(fi)

    def zf(fi, x, y):
        a, b, c = abc[faces0[fi][1]]
        return a * x + b * y + c

    # pairwise continuity from the shared boundary
    shared = {}
    for (a, b), fl in edges.items():
        if len(fl) == 2 and faces0[fl[0]][1] != faces0[fl[1]][1]:
            pr = tuple(sorted(fl))
            shared.setdefault(pr, set()).update([a, b])
    cont = set()
    for (fa, fb), verts in shared.items():
        A, B = abc[faces0[fa][1]], abc[faces0[fb][1]]
        g = math.hypot(A[0] - B[0], A[1] - B[1])
        V = np.array(list(verts))
        dz = np.abs(zf(fa, V[:, 0], V[:, 1]) - zf(fb, V[:, 0], V[:, 1]))
        med = float(np.median(dz))
        fit.pair_stats.append({"planes": [int(faces0[fa][1]), int(faces0[fb][1])], "dz_median_m": round(med, 3),
                               "grad_diff": round(g, 3), "dist_to_intersection_m": round(float(np.median(dz / max(g, 1e-6))), 2)})
        if g < 0.05:        # parallel-ish planes: same height -> treat as one surface, else a step
            if med < 0.08:
                cont.add((fa, fb))
                fit.continuous_pairs.append((int(faces0[fa][1]), int(faces0[fb][1])))
            else:
                fit.step_pairs.append((int(faces0[fa][1]), int(faces0[fb][1])))
            continue
        # distance of the shared boundary from the planes' intersection line
        dl = float(np.median(dz / g))
        if (med < 0.35 and dl <= 2.0 * params.max_snap_m) or (dl <= max(params.max_snap_m * 0.6, 2.5 * res) and med < max(0.6, 2.5 * res * g)):
            cont.add((fa, fb))
            fit.continuous_pairs.append((int(faces0[fa][1]), int(faces0[fb][1])))
        else:
            fit.step_pairs.append((int(faces0[fa][1]), int(faces0[fb][1])))

    moved = {}
    lam = 0.05
    for vk, fs in vinc.items():
        if len(fs) < 2:
            continue
        fl = sorted(fs)
        # continuous component among incident faces (union-find)
        par = {f: f for f in fl}

        def find(x):
            while par[x] != x:
                par[x] = par[par[x]]
                x = par[x]
            return x
        for i in range(len(fl)):
            for j in range(i + 1, len(fl)):
                if (fl[i], fl[j]) in cont:
                    par[find(fl[i])] = find(fl[j])
        groups = {}
        for f in fl:
            groups.setdefault(find(f), []).append(f)
        grp = max(groups.values(), key=len)
        pids = sorted({faces0[f][1] for f in grp})
        if len(pids) < 2:
            continue
        rows, rhs = [], []
        for pid in pids:
            a, b, c = abc[pid]
            rows.append([a, b, -1.0])
            rhs.append(-c)
        rows += [[lam, 0, 0], [0, lam, 0]]
        rhs += [lam * vk[0], lam * vk[1]]
        sol, *_ = np.linalg.lstsq(np.array(rows), np.array(rhs), rcond=None)
        d = math.hypot(sol[0] - vk[0], sol[1] - vk[1])
        if d <= max(params.max_snap_m, 2.5 * res):
            moved[vk] = (float(sol[0]), float(sol[1]))
    if not moved:
        return faces0

    def remap(r, moved):
        return [moved.get(key(p), (float(p[0]), float(p[1]))) for p in r]

    # apply the moves; where a face turns invalid, take back the moves of its vertices and retry
    for attempt in range(4):
        new, bad = [], []
        for fi, (p, v) in enumerate(faces0):
            rr = rings[fi]
            q = Polygon(remap(rr[0], moved), [remap(r, moved) for r in rr[1:]])
            if not q.is_valid or q.area <= 1e-6:
                bad.append(fi)
            new.append((orient(q, 1.0) if q.is_valid else q, v))
        if not bad:
            tot0 = sum(p.area for p, _ in faces0)
            tot1 = shapely.union_all([p for p, _ in new]).area
            if abs(sum(p.area for p, _ in new) - tot1) <= 0.002 * tot0 + 0.05:
                fit.snapped = len(moved)
                return new
            # overlaps: give up on the largest moves
            worst = sorted(moved, key=lambda k: -math.hypot(moved[k][0] - k[0], moved[k][1] - k[1]))[:max(1, len(moved) // 4)]
            for k in worst:
                moved.pop(k, None)
            continue
        for fi in bad:
            for r in rings[fi]:
                for p in r:
                    moved.pop(key(p), None)
        if not moved:
            break
    fit.snap_reverted = True
    return faces0


def classify(fit: RoofFit, faces_area: dict, min_area: float):
    """Roof type from the significant planes: flat, shed, gable, hip or complex."""
    tot = sum(faces_area.values())
    sig = [p for p in fit.planes if faces_area.get(p["id"], 0) >= max(min(0.04 * tot, 200.0), min_area)]
    sloped = [p for p in sig if p["slope_deg"] > 0]
    flat_area = sum(faces_area.get(p["id"], 0) for p in sig if p["slope_deg"] == 0)
    sloped_area = sum(faces_area.get(p["id"], 0) for p in sloped)
    levels = len({round(p["abc"][2], 1) for p in sig if p["slope_deg"] == 0})
    if not sloped or sloped_area < 0.15 * tot:
        return "flat", {"levels": levels}
    cont = {tuple(sorted(c)) for c in fit.continuous_pairs}
    ids = [p["id"] for p in sloped]
    if len(sloped) == 1 and flat_area < 0.25 * tot:
        return "shed", {}
    asp = np.array([p["aspect_deg"] for p in sloped], float)
    if len(sloped) == 2 and flat_area < 0.25 * tot:
        d = abs((asp[0] - asp[1] + 180) % 360 - 180)
        if d > 150 and tuple(sorted(ids)) in cont:
            return "gable", {"aspect_diff": round(d, 1)}
    if 3 <= len(sloped) <= 8 and flat_area < 0.25 * tot:
        # distinct downslope directions, clustered to 30 deg
        dirs = []
        for a in sorted(asp):
            if not any(abs((a - b + 180) % 360 - 180) < 30 for b in dirs):
                dirs.append(a)
        steps = [s for s in fit.step_pairs if s[0] in ids and s[1] in ids]
        if len(dirs) >= 3 and not steps:
            return "hip", {"directions": len(dirs)}
    return "complex", {"sloped_planes": len(sloped), "flat_fraction": round(flat_area / max(tot, 1e-9), 2)}
