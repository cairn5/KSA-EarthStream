"""Closed LoD2 solids from planar roof faces.

Input: a planar partition of the footprint into roof faces, each a 2D polygon with a plane
z = a x + b y + c. Output: a triangle soup with
  * roof faces (earcut, z from each face's plane),
  * exterior walls: every partition edge used by one face drops to the foundation,
  * step walls: an edge shared by two faces whose heights differ gets a vertical wall facing
    the lower side (also absorbs any residual mismatch left after ridge snapping, so the solid
    stays closed whatever the snapping managed),
  * base: the same partition at foundation depth, facing down.

Because every edge is built from the same vertex pair on both sides (after T-junction repair and
welding), the result is edge-manifold: each edge has exactly two triangles.
"""

from __future__ import annotations

import numpy as np
from shapely.geometry import MultiPolygon, Polygon
from shapely.geometry.polygon import orient

from .mesh import BASE, ROOF, WALL, Soup, add_oriented, triangulate_polygon

KEY_DEC = 5          # 10 micrometre weld grid (coordinates are local, a few hundred metres)
WELD_M = 0.02        # 2D vertices closer than this are merged before building
ZMERGE = 0.01        # face heights at one vertex closer than this are merged
GRID_M = 0.002       # the partition is noded on this grid (2 mm: above the 1 mm watertight weld)


def _key(p):
    return (round(float(p[0]), KEY_DEC), round(float(p[1]), KEY_DEC))


def plane_z(pl, x, y):
    a, b, c = pl
    return a * np.asarray(x) + b * np.asarray(y) + c


def polygons_of(g):
    if g is None or g.is_empty:
        return []
    if isinstance(g, Polygon):
        return [g]
    if isinstance(g, MultiPolygon):
        return list(g.geoms)
    return [p for p in getattr(g, "geoms", []) if isinstance(p, Polygon)]


def _ring_list(poly):
    return [np.asarray(poly.exterior.coords)[:-1]] + [np.asarray(r.coords)[:-1] for r in poly.interiors]


def _vertex_pinches(g, tol):
    """Pairs of outline vertices closer than tol that are not neighbours on one ring: places where the
    outline touches itself, another ring (a hole) or another polygon. Welding would make them one
    vertex with four walls on it (a non-manifold edge)."""
    from scipy.spatial import cKDTree
    pts, ring_id, idx_in_ring, ring_len = [], [], [], []
    rid = 0
    for p in polygons_of(g):
        for r in _ring_list(p):
            pts.append(r)
            ring_id += [rid] * len(r)
            idx_in_ring += list(range(len(r)))
            ring_len += [len(r)] * len(r)
            rid += 1
    if not pts:
        return 0
    V = np.vstack(pts)
    ring_id, idx_in_ring, ring_len = map(np.asarray, (ring_id, idx_in_ring, ring_len))
    pairs = cKDTree(V).query_pairs(tol, output_type="ndarray")
    n = 0
    for a, b in pairs:
        if ring_id[a] == ring_id[b]:
            d = abs(int(idx_in_ring[a]) - int(idx_in_ring[b]))
            if d <= 1 or d == ring_len[a] - 1:
                continue
        n += 1
    return n


def clean_footprint(g, spike_m=0.03, simplify_m=0.01):
    """Outline ready for the solid builder (all changes are centimetre-scale):
    1. opening by spike_m (mitre joins keep corners square): removes spikes and slivers thinner than
       2 * spike_m, which would collapse into pinches when vertices are welded;
    2. simplify by simplify_m: drops near-duplicate and collinear vertices (sub-mm edges);
    3. pinches (the outline touching itself, a hole touching the outline, two polygons touching):
       shrink by WELD_M so the touching parts stand 2 * WELD_M apart and stay separate solids.
    Returns (geometry, notes)."""
    from shapely.validation import make_valid
    notes = []
    if not g.is_valid:
        g = make_valid(g)
        notes.append("made valid")
    a0 = g.area
    o = g.buffer(-spike_m, join_style="mitre", mitre_limit=10.0).buffer(spike_m, join_style="mitre", mitre_limit=10.0)
    o = MultiPolygon(polygons_of(o)) if len(polygons_of(o)) > 1 else (polygons_of(o)[0] if polygons_of(o) else o)
    if not o.is_empty and o.is_valid and abs(o.area - a0) < 0.02 * a0:
        if o.symmetric_difference(g).area > 1e-4:
            notes.append(f"spikes/slivers under {2 * spike_m * 100:.0f} cm removed ({abs(o.area - a0):.3f} m2)")
        g = o
    g = g.simplify(simplify_m, preserve_topology=True)
    for _ in range(2):
        n = _vertex_pinches(g, 1.5 * WELD_M)
        if not n:
            break
        g2 = g.buffer(-1.5 * WELD_M, join_style="mitre", mitre_limit=10.0)
        if g2.is_empty or g2.area < 0.9 * g.area:
            break
        g = g2
        notes.append(f"{n} pinch point(s) separated by a {1.5 * WELD_M * 100:.0f} cm inset")
    ps = polygons_of(g)
    g = ps[0] if len(ps) == 1 else MultiPolygon(ps)
    return g, notes


def weld_vertices(polys, planes, fids, tol=WELD_M):
    """Merge 2D vertices closer than tol (clipping leaves near-duplicates next to partition vertices)."""
    from scipy.spatial import cKDTree
    rings = [_ring_list(p) for p in polys]
    allv = np.vstack([np.vstack(r) for r in rings])
    tree = cKDTree(allv)
    pairs = tree.query_pairs(tol, output_type="ndarray")
    if len(pairs) == 0:
        return polys, planes, fids
    par = np.arange(len(allv))

    def find(x):
        while par[x] != x:
            par[x] = par[par[x]]
            x = par[x]
        return x
    for a, b in pairs:
        ra, rb = find(a), find(b)
        if ra != rb:
            par[max(ra, rb)] = min(ra, rb)
    rep = np.array([find(i) for i in range(len(allv))])
    out_p, out_pl, out_f = [], [], []
    k = 0
    for p, rr, pl, f in zip(polys, rings, planes, fids):
        new = []
        for r in rr:
            idx = rep[k:k + len(r)]
            k += len(r)
            q = allv[idx]
            keep = np.ones(len(q), bool)
            keep[1:] = idx[1:] != idx[:-1]
            if len(q) > 1 and idx[0] == idx[-1]:
                keep[-1] = False
            new.append(q[keep])
        if len(new[0]) < 3:
            continue
        poly = Polygon(new[0], [r for r in new[1:] if len(r) >= 3])
        if poly.area < 1e-4:
            continue
        out_p.append(poly)
        out_pl.append(pl)
        out_f.append(f)
    return out_p, out_pl, out_f


def node_partition(polys, planes, fids, grid=GRID_M):
    """Rebuild the roof partition as a noded arrangement, so neighbouring faces share every vertex.

    All face boundaries are snapped to a GRID_M grid, noded together and polygonised. Each region
    takes the plane of the face that covers most of it. Regions no face covers are either slivers
    left between clipped faces (thinner than 2 cm: they join the neighbour they share most boundary
    with) or real holes (kept open). Because the regions come from one noded linework, shared edges
    match vertex for vertex: no T-junctions, no near-duplicate vertices, no sub-grid edges.
    Returns (polys, planes, fids, info)."""
    import shapely
    if not polys:
        return polys, planes, fids, {}
    lines = [shapely.set_precision(p.boundary, grid) for p in polys]
    noded = shapely.union_all([g for g in lines if not g.is_empty])
    regions = [r for r in polygons_of(shapely.polygonize(list(getattr(noded, "geoms", [noded]))))
               if r.area > 0.25 * grid * grid]
    if not regions:
        return polys, planes, fids, {"regions": 0}
    tree = shapely.STRtree(polys)
    label = np.full(len(regions), -1)
    for i, r in enumerate(regions):
        best, ba = -1, 0.0
        for j in tree.query(r, predicate="intersects"):
            a = r.intersection(polys[j]).area
            if a > ba:
                best, ba = j, a
        if best >= 0 and ba >= 0.5 * r.area:
            label[i] = best
    # uncovered regions: slivers join a neighbour, holes stay open
    holes = 0
    thin = []
    for i in np.flatnonzero(label < 0):
        core = regions[i].buffer(-0.01, join_style="mitre")
        if core.is_empty:
            thin.append(i)
        else:
            holes += 1
    rtree = shapely.STRtree(regions)
    for _ in range(4):
        left = []
        for i in thin:
            gb = regions[i].boundary
            best, bl = -1, 0.0
            for j in rtree.query(regions[i], predicate="intersects"):
                if j == i or label[j] < 0:
                    continue
                L = gb.intersection(regions[j].boundary).length
                if L > bl:
                    best, bl = j, L
            if best >= 0:
                label[i] = label[best]
            else:
                left.append(i)
        thin = left
        if not thin:
            break
    out_p, out_pl, out_f = [], [], []
    for i, r in enumerate(regions):
        if label[i] < 0:
            continue
        out_p.append(r)
        out_pl.append(planes[label[i]])
        out_f.append(fids[label[i]])
    return out_p, out_pl, out_f, {"regions": len(out_p), "slivers_joined": int(sum(1 for i in range(len(regions)) if label[i] >= 0) - len(set(range(len(regions))) - set(np.flatnonzero(label < 0)))),
                                  "holes": holes, "unassigned": len(thin)}


def repair_tjunctions(polys, tol=5e-3):
    """Insert into every ring edge the vertices of other rings lying on it; weld vertices to a grid.
    Returns new polygons (same order) whose shared edges match vertex for vertex."""
    allv = np.unique(np.round(np.vstack([np.vstack(_ring_list(p)) for p in polys]), KEY_DEC), axis=0)
    out = []
    for p in polys:
        rings = []
        for r in _ring_list(p):
            r = np.round(r, KEY_DEC)
            new = []
            m = len(r)
            for i in range(m):
                a, b = r[i], r[(i + 1) % m]
                new.append(a)
                d = b - a
                L2 = float(d @ d)
                if L2 < 1e-12:
                    continue
                lo = np.minimum(a, b) - tol
                hi = np.maximum(a, b) + tol
                cand = allv[(allv[:, 0] >= lo[0]) & (allv[:, 0] <= hi[0]) & (allv[:, 1] >= lo[1]) & (allv[:, 1] <= hi[1])]
                if len(cand) == 0:
                    continue
                t = ((cand - a) @ d) / L2
                perp = np.abs((cand[:, 0] - a[0]) * d[1] - (cand[:, 1] - a[1]) * d[0]) / np.sqrt(L2)
                sel = (t > 1e-6) & (t < 1 - 1e-6) & (perp < tol)
                if sel.any():
                    for k in np.argsort(t[sel]):
                        new.append(cand[sel][k])
            new = np.array(new)
            # drop consecutive duplicates
            keep = np.ones(len(new), bool)
            keep[1:] = np.any(np.abs(np.diff(new, axis=0)) > 0, axis=1)
            if len(new) > 1 and np.all(new[0] == new[-1]):
                keep[-1] = False
            new = new[keep]
            rings.append(new)
        if len(rings[0]) < 3:
            continue
        q = Polygon(rings[0], [r for r in rings[1:] if len(r) >= 3])
        out.append(q)
    return out


def split_crossings(polys, planes):
    """Where two faces share an edge and their planes cross along it, insert the crossing point into
    both rings, so the step wall can change side there without leaving a T-junction."""
    edges = {}
    for fi, p in enumerate(polys):
        for r in _ring_list(p):
            for i in range(len(r)):
                a, b = r[i], r[(i + 1) % len(r)]
                edges.setdefault(tuple(sorted((_key(a), _key(b)))), []).append((fi, a, b))
    ins = {}
    for k, inc in edges.items():
        if len(inc) != 2:
            continue
        (fa, a, b), (fb, _, _) = inc
        da = plane_z(planes[fa], a[0], a[1]) - plane_z(planes[fb], a[0], a[1])
        db = plane_z(planes[fa], b[0], b[1]) - plane_z(planes[fb], b[0], b[1])
        if da * db < 0 and abs(da) > ZMERGE and abs(db) > ZMERGE:
            t = da / (da - db)
            L = float(np.hypot(*(b - a)))
            if min(t, 1 - t) * L < 2 * GRID_M:
                continue          # crossing at an end vertex: build_solid levels the two faces there instead
            x = np.round(a + t * (b - a), KEY_DEC)
            ins[k] = x
    if not ins:
        return polys
    out = []
    for p in polys:
        rings = []
        for r in _ring_list(p):
            new = []
            for i in range(len(r)):
                a, b = r[i], r[(i + 1) % len(r)]
                new.append(a)
                x = ins.get(tuple(sorted((_key(a), _key(b)))))
                if x is not None:
                    new.append(x)
            rings.append(np.array(new))
        out.append(orient(Polygon(rings[0], rings[1:]), 1.0))
    return out


def build_solid(faces, z_found, origin=(0.0, 0.0), ring_offsets=True) -> tuple[Soup, dict]:
    """faces: list of (Polygon (local coords), plane (a, b, c), face_id). Returns (soup in absolute
    coords, info)."""
    polys, planes, fids = [], [], []
    for poly, pl, fid in faces:
        for p in polygons_of(poly):
            if p.area < 1e-3:
                continue
            polys.append(orient(p, 1.0))
            planes.append(pl)
            fids.append(fid)
    polys, planes, fids = weld_vertices(polys, planes, fids)
    polys, planes, fids, ninfo = node_partition(polys, planes, fids)
    polys = [orient(p, 1.0) for p in polys]
    polys = split_crossings(polys, planes)
    # heights per (vertex, face); values at a vertex closer than ZMERGE are merged to their mean so that
    # faces meeting with a millimetre mismatch share the vertex instead of growing a sliver wall
    zraw = {}
    for fi, p in enumerate(polys):
        for r in _ring_list(p):
            zz = plane_z(planes[fi], r[:, 0], r[:, 1])
            for v, z in zip(r, zz):
                zraw.setdefault(_key(v), {})[fi] = float(z)
    zmap = {}
    for k, d in zraw.items():
        items = sorted(d.items(), key=lambda kv: kv[1])
        grp = [items[0]]
        for it in items[1:] + [None]:
            if it is not None and it[1] - grp[-1][1] <= ZMERGE:
                grp.append(it)
                continue
            m = float(np.mean([g[1] for g in grp]))
            for f, _ in grp:
                zmap[(k, f)] = m
            if it is not None:
                grp = [it]

    def zv(fi, p):
        return zmap.get((_key(p), fi), float(plane_z(planes[fi], p[0], p[1])))

    # two faces whose planes cross within 2 grid cells of a shared edge's end: give both the same height at
    # that end (they differ by millimetres there), so the step wall starts at zero height on a real vertex
    # instead of at a crossing point that no roof triangle has
    shared = {}
    for fi, p_ in enumerate(polys):
        for r in _ring_list(p_):
            for i in range(len(r)):
                a, b = r[i], r[(i + 1) % len(r)]
                shared.setdefault(tuple(sorted((_key(a), _key(b)))), []).append((fi, a, b))
    levelled = 0
    for k, inc in shared.items():
        if len(inc) != 2:
            continue
        (fa, a, b), (fb, _, _) = inc
        da = zv(fa, a) - zv(fb, a)
        db = zv(fa, b) - zv(fb, b)
        if da * db >= 0 or abs(da) < 1e-9 or abs(db) < 1e-9:
            continue
        t = da / (da - db)
        L = float(np.hypot(*(b - a)))
        if min(t, 1 - t) * L >= 2 * GRID_M:
            continue
        v = a if t < 0.5 else b
        m = 0.5 * (zv(fa, v) + zv(fb, v))
        zmap[(_key(v), fa)] = m
        zmap[(_key(v), fb)] = m
        levelled += 1

    # checkerboard vertices: faces alternating high/low around one vertex put more than two walls on the
    # same vertical segment there (two solids touching along an edge). Level all faces at such a vertex.
    by_v = {}
    for k, inc in shared.items():
        if len(inc) == 1:
            fi, a, b = inc[0]
            for v in (a, b):
                by_v.setdefault(_key(v), []).append(("ext", fi, None, v))
        elif len(inc) == 2:
            (fa, a, b), (fb, _, _) = inc
            for v in (a, b):
                by_v.setdefault(_key(v), []).append(("step", fa, fb, v))
    checker = 0
    for kv, lst in by_v.items():
        iv = []
        for kind, fa, fb, v in lst:
            if kind == "ext":
                iv.append((z_found, zv(fa, v)))
            else:
                z1, z2 = zv(fa, v), zv(fb, v)
                if abs(z1 - z2) > 1e-9:
                    iv.append((min(z1, z2), max(z1, z2)))
        if len(iv) < 3:
            continue
        cuts = sorted({z for pair in iv for z in pair})
        over = False
        for lo, hi in zip(cuts[:-1], cuts[1:]):
            mid = 0.5 * (lo + hi)
            if sum(1 for a_, b_ in iv if a_ < mid < b_) > 2:
                over = True
                break
        if over:
            faces_here = {fa for _, fa, _, _ in lst} | {fb for _, _, fb, _ in lst if fb is not None}
            v = lst[0][3]
            m = float(np.mean([zv(f, v) for f in faces_here]))
            for f in faces_here:
                zmap[(kv, f)] = m
            checker += 1
    soup = Soup()
    ox, oy = origin
    off = np.array([ox, oy, 0.0])

    # edge table: key -> list of (face idx, p, q) in that face's traversal direction
    edges = {}
    for fi, p in enumerate(polys):
        for r in _ring_list(p):
            m = len(r)
            for i in range(m):
                a, b = r[i], r[(i + 1) % m]
                k = tuple(sorted((_key(a), _key(b))))
                edges.setdefault(k, []).append((fi, a, b))

    # roof + base
    for fi, p in enumerate(polys):
        pl = planes[fi]
        v2, tri = triangulate_polygon(p)
        if len(tri) == 0:
            continue
        z = np.array([zv(fi, v) for v in v2])
        v3 = np.c_[v2, z] + off
        a, b, _ = pl
        n = np.array([-a, -b, 1.0])
        n /= np.linalg.norm(n)
        vb = np.c_[v2, np.full(len(v2), z_found)] + off
        # zero-area ears (earcut on collinear T-junction vertices) are kept on purpose: dropping them
        # would leave the long edge unmatched against the neighbour's split edge
        # triangles are CCW in plan (triangulate_polygon), so they face up; the base is the reverse
        down = np.array([0, 0, -1.0])
        for t in tri:
            soup.add(v3[t], n, ROOF, face=fids[fi])
            soup.add(vb[t[[0, 2, 1]]], down, BASE)

    # walls
    n_ext = n_step = 0
    perim_s = {}
    for fi, p in enumerate(polys):
        # cumulative distance along each ring for wall u
        for r in _ring_list(p):
            m = len(r)
            acc = 0.0
            for i in range(m):
                a, b = r[i], r[(i + 1) % m]
                perim_s[(fi, _key(a), _key(b))] = acc
                acc += float(np.hypot(*(b - a)))
    # every height present at each 2D vertex: vertical wall sides are split at all of them so walls
    # meeting at a vertex share their vertical edges exactly (no T-junctions up the corners)
    # (the exact values are kept: a rounded copy would sit up to 50 um off the roof vertex it splits at
    # and open a crack that a 1 mm weld exposes)
    heights = {}
    for fi, p in enumerate(polys):
        for r in _ring_list(p):
            zz = [zv(fi, v) for v in r]
            for v, z in zip(r, zz):
                heights.setdefault(_key(v), set()).add(float(z))
    for k in heights:
        heights[k].add(float(z_found))

    def side(v, z0, z1):
        lo, hi = min(z0, z1), max(z0, z1)
        mid = sorted(z for z in heights.get(_key(v), ()) if lo + 1e-4 < z < hi - 1e-4)
        return [lo] + mid + ([hi] if hi - lo > 1e-6 else [])

    def wall(a, b, za, zb, facing, s0, L):
        """Vertical wall between 2D points a and b spanning z-intervals za=(lo,hi), zb=(lo,hi)."""
        Ls, Rs = side(a, *za), side(b, *zb)
        PL = [np.array([a[0], a[1], z]) + off for z in Ls]
        PR = [np.array([b[0], b[1], z]) + off for z in Rs]
        i = j = 0
        while i < len(PL) - 1 or j < len(PR) - 1:
            adv_left = j >= len(PR) - 1 or (i < len(PL) - 1 and Ls[i + 1] <= Rs[j + 1])
            if adv_left:
                add_oriented(soup, [PL[i], PR[j], PL[i + 1]], facing, WALL, s=[s0, s0 + L, s0], normal=facing, min_area=1e-10)
                i += 1
            else:
                add_oriented(soup, [PL[i], PR[j], PR[j + 1]], facing, WALL, s=[s0, s0 + L, s0 + L], normal=facing, min_area=1e-10)
                j += 1

    nonmanifold = 0
    for k, inc in edges.items():
        if len(inc) == 1:
            fi, a, b = inc[0]
            pl = planes[fi]
            za, zb = zv(fi, a), zv(fi, b)
            d = b - a
            L = float(np.hypot(*d))
            if L < 1e-9:
                continue
            outward = np.array([d[1], -d[0], 0.0]) / L
            s0 = perim_s.get((fi, _key(a), _key(b)), 0.0)
            wall(a, b, (z_found, za), (z_found, zb), outward, s0, L)
            n_ext += 1
        elif len(inc) == 2:
            (fa, a, b), (fb, _, _) = inc
            pa, pb = planes[fa], planes[fb]
            zaA, zbA = zv(fa, a), zv(fa, b)
            zaB, zbB = zv(fb, a), zv(fb, b)
            da, db = zaA - zaB, zbA - zbB
            if abs(da) < 1e-9 and abs(db) < 1e-9:
                continue
            d = b - a
            L = float(np.hypot(*d))
            if L < 1e-9:
                continue
            right = np.array([d[1], -d[0], 0.0]) / L       # face B's side (A traverses a->b, interior left)
            if da * db >= 0:
                facing = right if (da + db) > 0 else -right
                wall(a, b, (zaB, zaA), (zbB, zbA), facing, 0.0, L)
            else:
                t = da / (da - db)
                x = a + t * (b - a)
                zx = zaA + t * (zbA - zaA)
                f1 = right if da > 0 else -right
                wall(a, x, (zaB, zaA), (zx, zx), f1, 0.0, t * L)
                wall(x, b, (zx, zx), (zbB, zbA), -f1, t * L, (1 - t) * L)
            n_step += 1
        else:
            nonmanifold += 1
    info = {"faces": len(polys), "exterior_edges": n_ext, "step_edges": n_step, "nonmanifold_edges_2d": nonmanifold,
            "noding": ninfo, "levelled_crossings": levelled, "levelled_checkerboard_vertices": checker,
            "polys": polys, "planes": planes, "fids": fids}
    return soup, info
