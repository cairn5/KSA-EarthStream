"""Triangle soups for building parts, UV emitters and a minimal glb writer.

A building is kept as a *soup*: every triangle carries its own three positions and normals plus a
few per-triangle attributes. That makes the two UV schemes easy to apply to the same geometry:

* part UVs (per-building outputs): walls repeat once per ~3 m storey (u = metres along the wall
  / 3, v = metres above ground / storey height); roofs get planar UVs into the building's NOAA
  ortho window, so the real roof photo can be draped later.
* trim UVs (tile glbs): the band layout of tools/buildings (EarthStream_BuildingTrim_Material),
  which needs walls cut at storey lines and roofs cut into 8 m strips so no triangle leaves its band.
  Cutting is done generically by clipping triangles against slabs of a scalar that is linear on
  each triangle (height for walls, across-axis distance for roofs).
"""

from __future__ import annotations

import json
import math
import struct
from dataclasses import dataclass, field

import numpy as np

# part codes
ROOF, WALL, BASE = 0, 1, 2
PART_NAMES = {ROOF: "roof", WALL: "walls", BASE: "base"}

# trim bands (must match tools/buildings' manifest material.uvLayout)
BANDS = {"industrial_wall": (0.0, 0.125), "residential_wall": (0.125, 0.25), "tank_skin": (0.25, 0.375),
         "concrete": (0.375, 0.5), "roof": (0.5, 1.0)}
TRIM_WALL_U_M = 24.0
TRIM_ROOF_U_M = 16.0
TRIM_ROOF_STRIP_M = 8.0


@dataclass
class Soup:
    pos: list = field(default_factory=list)     # (3,3) arrays
    nrm: list = field(default_factory=list)     # (3,3)
    s: list = field(default_factory=list)       # (3,) wall u-parameter in metres (nan for roof/base)
    part: list = field(default_factory=list)    # ROOF/WALL/BASE
    face: list = field(default_factory=list)    # roof face id (or -1)

    def add(self, p, n, part, s=None, face=-1):
        p = np.asarray(p, float).reshape(3, 3)
        n = np.asarray(n, float)
        if n.shape == (3,):
            n = np.repeat(n[None], 3, axis=0)
        self.pos.append(p)
        self.nrm.append(n)
        self.s.append(np.full(3, np.nan) if s is None else np.asarray(s, float))
        self.part.append(part)
        self.face.append(face)

    def arrays(self):
        if not self.pos:
            z = np.zeros((0, 3, 3))
            return z, z.copy(), np.zeros((0, 3)), np.zeros(0, int), np.zeros(0, int)
        return (np.array(self.pos), np.array(self.nrm), np.array(self.s), np.array(self.part, int),
                np.array(self.face, int))

    def __len__(self):
        return len(self.pos)


def tri_normal(p):
    n = np.cross(p[1] - p[0], p[2] - p[0])
    L = np.linalg.norm(n)
    return n / L if L > 0 else n, 0.5 * L


def add_oriented(soup: Soup, p, want_dir, part, s=None, face=-1, normal=None, min_area=1e-6):
    """Add triangle p (3x3), flipping it so its geometric normal points along want_dir."""
    p = np.asarray(p, float)
    n, area = tri_normal(p)
    if area < min_area:
        return False
    if n @ np.asarray(want_dir, float) < 0:
        p = p[[0, 2, 1]]
        n = -n
        if s is not None:
            s = np.asarray(s)[[0, 2, 1]]
    soup.add(p, n if normal is None else normal, part, s, face)
    return True


def triangulate_polygon(poly):
    """Earcut a shapely Polygon. Returns (vertices Nx2, triangles Mx3), CCW in XY."""
    import mapbox_earcut as earcut
    from shapely.geometry.polygon import orient
    poly = orient(poly, 1.0)
    rings = [np.asarray(poly.exterior.coords)[:-1]] + [np.asarray(r.coords)[:-1] for r in poly.interiors]
    verts = np.vstack(rings)
    ends = np.cumsum([len(r) for r in rings]).astype(np.uint32)
    tri = np.asarray(earcut.triangulate_float64(verts, ends), np.int64).reshape(-1, 3)
    if len(tri):
        a = verts[tri[:, 1]] - verts[tri[:, 0]]
        b = verts[tri[:, 2]] - verts[tri[:, 0]]
        cr = a[:, 0] * b[:, 1] - a[:, 1] * b[:, 0]
        # earcut keeps one winding for all its triangles (zero-area ears included): flip them together
        if cr.sum() < 0:
            tri = tri[:, [0, 2, 1]]
            cr = -cr
        # zero-area ears (collinear ring vertices): orient them along the ring's own direction
        deg = np.flatnonzero(np.abs(cr) < 1e-4)
        if len(deg):
            ring_edges = set()
            start = 0
            for end in ends:
                for i in range(start, end):
                    ring_edges.add((i, start + (i - start + 1) % (end - start)))
                start = end
            for t in deg:
                a_, b_, c_ = tri[t]
                fwd = sum((e in ring_edges) for e in ((a_, b_), (b_, c_), (c_, a_)))
                bwd = sum((e in ring_edges) for e in ((b_, a_), (c_, b_), (a_, c_)))
                if bwd > fwd:
                    tri[t] = tri[t][[0, 2, 1]]
                elif fwd == bwd and cr[t] < 0:
                    tri[t] = tri[t][[0, 2, 1]]
        tri = _split_at_unused(verts, tri)
    return verts, tri


def _split_at_unused(verts, tri, tol=1e-7):
    """earcut drops ring vertices that are exactly collinear with their neighbours; the walls and the
    neighbouring face still split the edge there, so the roof must too. Each unused vertex lying on a
    triangle edge splits that triangle in two (same winding)."""
    used = np.zeros(len(verts), bool)
    used[tri.ravel()] = True
    todo = np.flatnonzero(~used)
    if len(todo) == 0:
        return tri
    tri = [list(t) for t in tri]
    for v in todo:
        p = verts[v]
        for ti, (a, b, c) in enumerate(tri):
            done = False
            for x, y, z in ((a, b, c), (b, c, a), (c, a, b)):
                d = verts[y] - verts[x]
                L2 = float(d @ d)
                if L2 < 1e-18:
                    continue
                t = float((p - verts[x]) @ d) / L2
                perp = abs((p[0] - verts[x][0]) * d[1] - (p[1] - verts[x][1]) * d[0]) / math.sqrt(L2)
                if 1e-9 < t < 1 - 1e-9 and perp < tol * max(1.0, math.sqrt(L2)):
                    tri[ti] = [x, v, z]
                    tri.append([v, y, z])
                    done = True
                    break
            if done:
                break
    return np.asarray(tri, np.int64).reshape(-1, 3)


# ---------------------------------------------------------------------------- slab clipping

def _clip_poly(P, f, lo, hi):
    """Clip a convex polygon (list of (pos, nrm, s, f)) to lo <= f <= hi (f linear)."""
    def clip(poly, keep_ge, lim):
        out = []
        m = len(poly)
        for i in range(m):
            a, b = poly[i], poly[(i + 1) % m]
            da = a[3] - lim if keep_ge else lim - a[3]
            db = b[3] - lim if keep_ge else lim - b[3]
            if da >= 0:
                out.append(a)
            if (da >= 0) != (db >= 0):
                t = da / (da - db)
                out.append(tuple(a[k] + t * (b[k] - a[k]) for k in range(3)) + (lim,))
        return out
    P = clip(P, True, lo)
    if len(P) >= 3:
        P = clip(P, False, hi)
    return P


def slab_cut(pos, nrm, s, f, width, offset=0.0):
    """Split triangles so each lies inside one slab [offset + k*width, offset + (k+1)*width] of f.

    pos, nrm: (M,3,3); s, f: (M,3). Returns lists of (pos3, nrm3, s3, f3, slab k) triangles."""
    out = []
    for t in range(len(pos)):
        ft = f[t]
        k0 = int(math.floor((ft.min() - offset) / width + 1e-9))
        k1 = int(math.floor((ft.max() - offset) / width - 1e-9))
        verts = [(pos[t][i], nrm[t][i], s[t][i], ft[i]) for i in range(3)]
        if k1 <= k0:
            out.append((pos[t], nrm[t], s[t], ft, k0))
            continue
        for k in range(k0, k1 + 1):
            lo, hi = offset + k * width, offset + (k + 1) * width
            P = _clip_poly(verts, None, lo, hi)
            if len(P) < 3:
                continue
            for j in range(1, len(P) - 1):
                tri = [P[0], P[j], P[j + 1]]
                pp = np.array([v[0] for v in tri])
                if np.linalg.norm(np.cross(pp[1] - pp[0], pp[2] - pp[0])) < 1e-9:
                    continue
                out.append((pp, np.array([v[1] for v in tri]), np.array([v[2] for v in tri]),
                            np.array([v[3] for v in tri]), k))
    return out


# ---------------------------------------------------------------------------- emitters

@dataclass
class Mesh:
    positions: np.ndarray    # (N,3) float64
    normals: np.ndarray      # (N,3)
    uvs: np.ndarray          # (N,2)
    triangles: np.ndarray    # (M,3) int

    @staticmethod
    def empty():
        return Mesh(np.zeros((0, 3)), np.zeros((0, 3)), np.zeros((0, 2)), np.zeros((0, 3), np.int64))

    def extend(self, other: "Mesh"):
        off = len(self.positions)
        return Mesh(np.vstack([self.positions, other.positions]), np.vstack([self.normals, other.normals]),
                    np.vstack([self.uvs, other.uvs]), np.vstack([self.triangles, other.triangles + off]))


def index_soup(pos, nrm, uv) -> Mesh:
    """Share vertices whose position, normal and uv agree (to ~1e-6)."""
    if len(pos) == 0:
        return Mesh.empty()
    P = pos.reshape(-1, 3)
    N = nrm.reshape(-1, 3)
    U = uv.reshape(-1, 2)
    key = np.c_[np.round(P, 5), np.round(N, 4), np.round(U, 5)]
    _, first, inv = np.unique(key, axis=0, return_index=True, return_inverse=True)
    inv = inv.reshape(-1)
    return Mesh(P[first], N[first], U[first], inv.reshape(-1, 3))


def part_uvs(pos, s, part, ground_z, storey_m, ortho_window):
    """UVs for per-building parts. ortho_window = (e0, n0, e1, n1) in the working CRS."""
    uv = np.zeros(pos.shape[:2] + (2,))
    e0, n0, e1, n1 = ortho_window
    roofish = (part == ROOF) | (part == BASE)
    uv[roofish, :, 0] = (pos[roofish, :, 0] - e0) / (e1 - e0)
    uv[roofish, :, 1] = (n1 - pos[roofish, :, 1]) / (n1 - n0)
    w = part == WALL
    uv[w, :, 0] = s[w] / 3.0
    uv[w, :, 1] = -(pos[w, :, 2] - ground_z) / storey_m
    return uv


def parts_meshes(soup: Soup, ground_z, storey_m, ortho_window) -> dict:
    pos, nrm, s, part, _ = soup.arrays()
    uv = part_uvs(pos, s, part, ground_z, storey_m, ortho_window)
    out = {}
    for code, name in PART_NAMES.items():
        m = part == code
        out[name] = index_soup(pos[m], nrm[m], uv[m])
    return out


def storey_height(wall_h):
    if wall_h <= 0.5:
        return 3.0
    return wall_h / max(1, round(wall_h / 3.0))


def trim_mesh(soup: Soup, ground_z, eave_z, wall_band, roof_axis, roof_origin, include_base=False,
              tank=False, roof_as_wall=False) -> Mesh:
    """Tile-glb geometry with the trim-band UV layout (cuts walls at storeys, roofs into strips).
    roof_as_wall: the roof part is textured like the walls (a lying tank's upper shell: tank_skin)."""
    pos, nrm, s, part, _ = soup.arrays()
    P, N, UV = [], [], []
    # walls: below ground -> concrete (one row), above -> storey rows
    w = np.flatnonzero((part == WALL) | ((part == ROOF) if roof_as_wall else np.zeros_like(part, bool)))
    if len(w):
        st = storey_height(max(eave_z - ground_z, 0.5)) if not tank else 3.0
        band = "tank_skin" if tank else wall_band
        b0, b1 = BANDS[band]
        c0, c1 = BANDS["concrete"]
        f = pos[w, :, 2] - ground_z
        # slabs below ground (k < 0) are the foundation: concrete, one plain row
        pieces = slab_cut(pos[w], nrm[w], s[w], f, st, 0.0)
        for pp, nn, ss, ff, k in pieces:
            if k < 0:
                v = c0 + (c1 - c0) * 0.5 + 0 * ff
            else:
                v = b1 - (b1 - b0) * np.clip((ff - k * st) / st, 0, 1)
            u = ss / TRIM_WALL_U_M
            P.append(pp)
            N.append(nn)
            UV.append(np.c_[u, v])
    # roofs (and optionally base): strips across the long axis
    r = np.flatnonzero(((part == ROOF) & (not roof_as_wall)) | ((part == BASE) if include_base else np.zeros_like(part, bool)))
    if len(r):
        ax = np.asarray(roof_axis, float)
        ax = ax / np.linalg.norm(ax)
        cr = np.array([-ax[1], ax[0]])
        o = np.asarray(roof_origin, float)
        su = (pos[r, :, 0] - o[0]) * ax[0] + (pos[r, :, 1] - o[1]) * ax[1]
        tv = (pos[r, :, 0] - o[0]) * cr[0] + (pos[r, :, 1] - o[1]) * cr[1]
        r0, r1 = BANDS["roof"]
        if tank:
            for t in range(len(r)):
                P.append(pos[r[t]])
                N.append(nrm[r[t]])
                UV.append(np.c_[su[t] / TRIM_ROOF_U_M, np.full(3, 0.5 * (r0 + r1))])
        else:
            # carry su in the 's' slot so it is interpolated with the cut
            for pp, nn, ss, ff, k in slab_cut(pos[r], nrm[r], su, tv, TRIM_ROOF_STRIP_M, 0.0):
                v = r1 - (r1 - r0) * np.clip((ff - k * TRIM_ROOF_STRIP_M) / TRIM_ROOF_STRIP_M, 0, 1)
                P.append(pp)
                N.append(nn)
                UV.append(np.c_[ss / TRIM_ROOF_U_M, v])
    if not P:
        return Mesh.empty()
    return index_soup(np.array(P), np.array(N), np.array(UV))


# ---------------------------------------------------------------------------- checks

def watertight(soup: Soup, tol=1e-3) -> dict:
    """Edge-manifold check of the whole solid (roof + walls + base) after welding at `tol` (1 mm by
    default: coarser than any sliver the solid builder keeps, so near-coincident vertices cannot hide
    an open or doubled edge)."""
    pos, _, _, _, _ = soup.arrays()
    if len(pos) == 0:
        return {"watertight": False, "open_edges": 0, "triangles": 0}
    P = pos.reshape(-1, 3)
    inv = weld_ids(P, tol)
    T = inv.reshape(-1, 3)
    T = T[(T[:, 0] != T[:, 1]) & (T[:, 1] != T[:, 2]) & (T[:, 0] != T[:, 2])]
    e = np.vstack([T[:, [0, 1]], T[:, [1, 2]], T[:, [2, 0]]])
    und = np.sort(e, axis=1)
    _, cnt = np.unique(und, axis=0, return_counts=True)
    # directed duplicates mean inconsistent winding
    _, dcnt = np.unique(e, axis=0, return_counts=True)
    return {"watertight": bool((cnt == 2).all() and (dcnt == 1).all()), "open_edges": int((cnt == 1).sum()),
            "nonmanifold_edges": int((cnt > 2).sum()), "flipped_edges": int((dcnt > 1).sum()),
            "triangles": int(len(T))}


def weld_ids(P, tol):
    """Vertex ids after merging points closer than tol (distance clusters, not a rounding grid, so two
    copies of one vertex never land in different cells)."""
    from scipy.spatial import cKDTree
    _, first, inv = np.unique(P, axis=0, return_index=True, return_inverse=True)
    inv = inv.reshape(-1)
    U = P[first]
    pairs = cKDTree(U).query_pairs(tol, output_type="ndarray")
    par = np.arange(len(U))

    def find(x):
        while par[x] != x:
            par[x] = par[par[x]]
            x = par[x]
        return x
    for a, b in pairs:
        ra, rb = find(a), find(b)
        if ra != rb:
            par[max(ra, rb)] = min(ra, rb)
    rep = np.array([find(i) for i in range(len(U))])
    return rep[inv]


def soup_volume(soup: Soup) -> float:
    pos, _, _, _, _ = soup.arrays()
    if len(pos) == 0:
        return 0.0
    c = pos.reshape(-1, 3).mean(axis=0)
    p = pos - c
    return float(np.einsum("ij,ij->i", p[:, 0], np.cross(p[:, 1], p[:, 2])).sum() / 6.0)


# ---------------------------------------------------------------------------- glb

def write_glb(path, mesh: Mesh, mesh_name: str, material_name: str, extras: dict | None = None,
              meshes: list | None = None):
    """One node, one mesh, one primitive, one material per mesh; POSITION+NORMAL+TEXCOORD_0 interleaved
    (32-byte stride), uint16/uint32 indices. `meshes` (list of (Mesh, name, material)) writes several
    meshes (used for per-building part files); default is the single `mesh`."""
    items = meshes if meshes is not None else [(mesh, mesh_name, material_name)]
    bin_parts = []
    buffer_views, accessors, gl_meshes, nodes, materials = [], [], [], [], []
    mat_index = {}
    off = 0

    def pad(b, fill=b"\x00"):
        return b + fill * ((4 - len(b) % 4) % 4)

    for m, name, mat in items:
        if len(m.triangles) == 0:
            continue
        v = np.hstack([m.positions.astype(np.float32), m.normals.astype(np.float32), m.uvs.astype(np.float32)])
        vb = pad(v.astype("<f4").tobytes())
        nv = len(m.positions)
        if nv < 65536:
            ib = pad(m.triangles.astype("<u2").tobytes())
            ctype = 5123
        else:
            ib = pad(m.triangles.astype("<u4").tobytes())
            ctype = 5125
        bv_v = len(buffer_views)
        buffer_views.append({"buffer": 0, "byteOffset": off, "byteLength": nv * 32, "byteStride": 32, "target": 34962})
        off += len(vb)
        bv_i = len(buffer_views)
        buffer_views.append({"buffer": 0, "byteOffset": off, "byteLength": int(m.triangles.size) * (2 if ctype == 5123 else 4),
                             "target": 34963})
        off += len(ib)
        bin_parts += [vb, ib]
        pmin = m.positions.min(axis=0).astype(np.float32).tolist()
        pmax = m.positions.max(axis=0).astype(np.float32).tolist()
        a0 = len(accessors)
        accessors += [
            {"bufferView": bv_v, "byteOffset": 0, "componentType": 5126, "count": nv, "type": "VEC3", "min": pmin, "max": pmax},
            {"bufferView": bv_v, "byteOffset": 12, "componentType": 5126, "count": nv, "type": "VEC3"},
            {"bufferView": bv_v, "byteOffset": 24, "componentType": 5126, "count": nv, "type": "VEC2"},
            {"bufferView": bv_i, "byteOffset": 0, "componentType": ctype, "count": int(m.triangles.size), "type": "SCALAR"},
        ]
        if mat not in mat_index:
            mat_index[mat] = len(materials)
            materials.append({"name": mat, "pbrMetallicRoughness": {"baseColorFactor": [0.8, 0.8, 0.8, 1.0],
                                                                    "metallicFactor": 0.0, "roughnessFactor": 0.9}})
        gl_meshes.append({"name": name, "primitives": [{"attributes": {"POSITION": a0, "NORMAL": a0 + 1, "TEXCOORD_0": a0 + 2},
                                                        "indices": a0 + 3, "material": mat_index[mat], "mode": 4}]})
        nodes.append({"name": name, "mesh": len(gl_meshes) - 1})
    binary = b"".join(bin_parts)
    gltf = {"asset": {"version": "2.0", "generator": "KSA-EarthStream tools/roofs"},
            "scene": 0, "scenes": [{"nodes": list(range(len(nodes)))}], "nodes": nodes, "meshes": gl_meshes,
            "materials": materials, "accessors": accessors, "bufferViews": buffer_views,
            "buffers": [{"byteLength": len(binary)}]}
    if extras:
        gltf["asset"]["extras"] = extras
    js = pad(json.dumps(gltf, separators=(",", ":")).encode("utf-8"), b" ")
    total = 12 + 8 + len(js) + 8 + len(binary)
    with open(path, "wb") as fh:
        fh.write(struct.pack("<III", 0x46546C67, 2, total))
        fh.write(struct.pack("<II", len(js), 0x4E4F534A))
        fh.write(js)
        fh.write(struct.pack("<II", len(binary), 0x004E4942))
        fh.write(binary)
    return total


def read_glb(path):
    """Read back the first primitive of each mesh (for validation)."""
    with open(path, "rb") as fh:
        data = fh.read()
    magic, ver, total = struct.unpack_from("<III", data, 0)
    jl, _ = struct.unpack_from("<II", data, 12)
    js = json.loads(data[20:20 + jl])
    bl, _ = struct.unpack_from("<II", data, 20 + jl)
    binary = data[28 + jl:28 + jl + bl]
    out = []
    for m in js["meshes"]:
        pr = m["primitives"][0]
        acc = js["accessors"]

        def get(i, ncomp):
            a = acc[i]
            bv = js["bufferViews"][a["bufferView"]]
            stride = bv.get("byteStride", 0)
            dt = {5126: "<f4", 5123: "<u2", 5125: "<u4"}[a["componentType"]]
            base = bv["byteOffset"] + a.get("byteOffset", 0)
            if stride:
                raw = np.frombuffer(binary, np.uint8, count=a["count"] * stride, offset=bv["byteOffset"]).reshape(-1, stride)
                o = a.get("byteOffset", 0)
                return raw[:, o:o + 4 * ncomp].copy().view(dt).reshape(-1, ncomp)
            return np.frombuffer(binary, dt, count=a["count"] * ncomp, offset=base).reshape(-1, ncomp)
        out.append({"name": m["name"], "pos": get(pr["attributes"]["POSITION"], 3), "nrm": get(pr["attributes"]["NORMAL"], 3),
                    "uv": get(pr["attributes"]["TEXCOORD_0"], 2), "idx": get(pr["indices"], 1).reshape(-1, 3).astype(np.int64)})
    return js, out


def fix_winding(soup: Soup):
    """Flip triangles whose geometric normal disagrees with their vertex normals (smooth shapes)."""
    for i, (p, n) in enumerate(zip(soup.pos, soup.nrm)):
        g = np.cross(p[1] - p[0], p[2] - p[0])
        if g @ n.sum(axis=0) < 0:
            soup.pos[i] = p[[0, 2, 1]]
            soup.nrm[i] = n[[0, 2, 1]]
            soup.s[i] = soup.s[i][[0, 2, 1]]
    return soup


def translate(soup: Soup, d):
    d = np.asarray(d, float)
    soup.pos = [p + d for p in soup.pos]
    return soup
