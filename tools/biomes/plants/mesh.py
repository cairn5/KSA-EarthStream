"""Small mesh builder: trunks, leaf cards and crowns, with the levels of detail made by using fewer, larger cards."""
import math

import numpy as np

import leaves


class Mesh:
    def __init__(self):
        self.pos, self.nrm, self.uv, self.tri = [], [], [], []

    def add(self, pos, nrm, uv, tri):
        base = len(self.pos)
        self.pos += [tuple(map(float, p)) for p in pos]
        self.nrm += [tuple(map(float, unit(n))) for n in nrm]
        self.uv += [tuple(map(float, t)) for t in uv]
        self.tri += [(a + base, b + base, c + base) for a, b, c in tri]

    def arrays(self):
        return (np.array(self.pos, np.float32), np.array(self.nrm, np.float32), np.array(self.uv, np.float32), np.array(self.tri, np.int64))


def unit(v):
    v = np.asarray(v, float)
    n = np.linalg.norm(v)
    return v / n if n > 1e-9 else np.array([0.0, 1.0, 0.0])


def frame(n):
    n = unit(n)
    a = unit(np.cross(n, (0, 1, 0) if abs(n[1]) < 0.95 else (1, 0, 0)))
    return a, np.cross(n, a), n


def tube(m, points, radii, sides, bark):
    """A trunk or branch through points; the bark strip is stretched once along it."""
    u0, v0, u1, v1 = leaves.patch_uv("bark", leaves.BARK[bark])
    pts = np.asarray(points, float)
    pos, nrm, uv, tri = [], [], [], []
    for i, p in enumerate(pts):
        d = pts[min(i + 1, len(pts) - 1)] - pts[max(i - 1, 0)]
        a, b, _ = frame(d)
        for s in range(sides + 1):
            t = 2 * math.pi * s / sides
            n = a * math.cos(t) + b * math.sin(t)
            pos.append(p + n * radii[i])
            nrm.append(n)
            uv.append((u0 + (u1 - u0) * (1 - abs(2 * s / sides - 1)), v1 + (v0 - v1) * i / (len(pts) - 1)))
    for i in range(len(pts) - 1):
        for s in range(sides):
            a = i * (sides + 1) + s
            tri += [(a, a + 1, a + sides + 1), (a + 1, a + sides + 2, a + sides + 1)]
    m.add(pos, nrm, uv, tri)


def card(m, centre, right, up, w, h, tile, normals):
    """A quad, its middle at centre; normals is one normal or four (bottom left, bottom right, top right, top left)."""
    u0, v0, u1, v1 = leaves.uv(tile)
    c, r, u = np.asarray(centre, float), unit(right) * w / 2, unit(up) * h / 2
    n = normals if len(np.shape(normals)) == 2 else [normals] * 4
    m.add([c - r - u, c + r - u, c + r + u, c - r + u], n, [(u0, v1), (u1, v1), (u1, v0), (u0, v0)], [(0, 1, 2), (0, 2, 3)])


def frond(m, base, direction, roll, length, width, tile, normal_from=None, up_bias=0.5):
    """A quad standing on its bottom middle at base, pointing along direction."""
    d = unit(direction)
    a, b, _ = frame(d)
    side = a * math.cos(roll) + b * math.sin(roll)
    c = np.asarray(base, float) + d * length / 2
    out = unit((c - np.asarray(normal_from, float)) if normal_from is not None else np.cross(side, d))
    card(m, c, side, d, width, length, tile, unit(out * (1 - up_bias) + np.array([0, up_bias, 0])))


ICO = None


def ico(level):
    """Unit icosphere (points, triangles): 20 or 80 triangles."""
    global ICO
    if ICO is None:
        g = (1 + 5 ** 0.5) / 2
        p = [unit(v) for v in [(-1, g, 0), (1, g, 0), (-1, -g, 0), (1, -g, 0), (0, -1, g), (0, 1, g), (0, -1, -g), (0, 1, -g), (g, 0, -1), (g, 0, 1), (-g, 0, -1), (-g, 0, 1)]]
        t = [(0, 11, 5), (0, 5, 1), (0, 1, 7), (0, 7, 10), (0, 10, 11), (1, 5, 9), (5, 11, 4), (11, 10, 2), (10, 7, 6), (7, 1, 8),
             (3, 9, 4), (3, 4, 2), (3, 2, 6), (3, 6, 8), (3, 8, 9), (4, 9, 5), (2, 4, 11), (6, 2, 10), (8, 6, 7), (9, 8, 1)]
        p1, t1, mid = list(p), [], {}

        def half(a, b):
            k = (min(a, b), max(a, b))
            if k not in mid:
                mid[k] = len(p1)
                p1.append(unit(np.asarray(p1[a]) + p1[b]))
            return mid[k]
        for a, b, c in t:
            ab, bc, ca = half(a, b), half(b, c), half(c, a)
            t1 += [(a, ab, ca), (b, bc, ab), (c, ca, bc), (ab, bc, ca)]
        ICO = [(np.array(p), t), (np.array(p1), t1)]
    return ICO[level]


def core(m, centre, radii, dense, level, rng):
    """The dark inside of a crown, so that gaps between cards show leaves and not sky."""
    p, t = ico(level)
    u0, v0, u1, v1 = leaves.patch_uv("dense", leaves.DENSE[dense])
    bump = 1 + rng.normal(0, 0.07, (len(p), 1))
    uv = [(u0 + (u1 - u0) * (0.5 + 0.5 * math.sin(3.1 * x + 1.7 * z)), v0 + (v1 - v0) * (0.5 + 0.5 * math.sin(2.9 * y - 2.1 * z + 1))) for x, y, z in p]
    m.add(np.asarray(centre) + p * bump * np.asarray(radii), p / np.asarray(radii), uv, t)


def blobs(m, parts, cards, size, tile, rng, dense=None, level=0, middle=None, flat=0.35, inner=0.72):
    """Leaf cards spread over the surface of several ellipsoids ((centre, radii) each), facing outwards."""
    parts = [(np.asarray(c, float), np.asarray(r, float)) for c, r in parts]
    if dense is not None:
        for c, r in parts:
            core(m, c, r * inner, dense, level, rng)
    weight = np.array([(r[0] * r[1] + r[1] * r[2] + r[0] * r[2]) for _, r in parts])
    counts = np.maximum(2, np.round(cards * weight / weight.sum()).astype(int))
    middle = np.mean([c for c, _ in parts], 0) if middle is None else np.asarray(middle, float)
    for (c, r), n in zip(parts, counts):
        turn = rng.uniform(0, 2 * math.pi)
        for i in range(n):
            y = 1 - 1.72 * (i + 0.5) / n                      # leaves the underside thinner
            q, a = math.sqrt(max(0, 1 - y * y)), turn + i * 2.399963
            d = np.array([q * math.cos(a), y, q * math.sin(a)])
            at = c + d * r * rng.uniform(0.78, 0.98)
            if any(o is not c and np.sum(((at - o) / s) ** 2) < 0.5 for o, s in parts):
                continue                                      # inside a neighbour: never seen
            facing = unit(unit(d / r) + rng.normal(0, flat, 3))
            x, up, _ = frame(facing)
            t = rng.uniform(0, 2 * math.pi)
            s = size * rng.uniform(0.82, 1.18)
            normal = unit(unit(d / r) * 0.6 + unit(at - middle) * 0.5 + np.array([0, 0.25, 0]))
            card(m, at, x * math.cos(t) + up * math.sin(t), up * math.cos(t) - x * math.sin(t), s, s, tile, normal)
