"""The nineteen plants: real sizes in metres, y up, standing at the origin. build(id, lod) gives the mesh of one level of
detail: 0 near, 1 middle, 2 far. The card pictures beyond that are made in cards.py from level 0."""
import math

import numpy as np

import leaves as L
from mesh import Mesh, blobs, core, frond, tube, unit

CARDS = (1.0, 0.5, 0.2)        # share of the leaf cards kept at each level
GROW = (1.0, 1.36, 2.0)        # and how much larger they get
SIDES = (7, 5, 3)
SINK = -0.25                   # trunks start a little under the ground, for slopes


class Build:
    def __init__(self, seed, lod):
        self.m, self.rng, self.lod = Mesh(), np.random.default_rng(seed), lod

    def n(self, cards):
        return max(3, int(round(cards * CARDS[self.lod])))

    def trunk(self, points, radii, bark, sides=None):
        points, radii = list(points), list(radii)
        if self.lod == 2 and len(points) > 2:
            points, radii = [points[0], points[-1]], [radii[0], radii[-1]]
        tube(self.m, points, radii, sides or SIDES[self.lod], bark)

    def crown(self, parts, cards, size, tile, dense=None, **kw):
        blobs(self.m, parts, self.n(cards), size * GROW[self.lod], tile, self.rng, dense, 1 if self.lod == 0 else 0, **kw)


def ring(n, radius, y, start=0.0, wobble=0.0, rng=None):
    out = []
    for i in range(n):
        a = start + 2 * math.pi * i / n + (rng.normal(0, wobble) if rng is not None else 0)
        out.append((radius * math.cos(a), y + (rng.normal(0, wobble) if rng is not None else 0), radius * math.sin(a)))
    return out


def broadleaf_tree(b):
    b.trunk([(0, SINK, 0), (0.1, 2.5, 0.05), (0.05, 6.5, -0.1)], [0.34, 0.25, 0.16], "grey")
    if b.lod < 2:
        for x, y, z in ring(4, 2.4, 6.4, 0.5):
            b.trunk([(0.1, 3.4, 0), (x, y, z)], [0.15, 0.06], "grey", 4 - b.lod)
    parts = [((0, 9.6, 0), (3.0, 3.2, 3.0))]
    parts += [((x, y, z), (2.5, 2.2, 2.5)) for x, y, z in ring(5, 2.7, 6.9, 0.5, 0.12, b.rng)]
    b.crown(parts, 330, 1.75, L.OAK, "green", middle=(0, 6.5, 0))


def broadleaf_shrub(b):
    parts = [((0, 1.05, 0), (0.95, 0.95, 0.95)), ((0.75, 0.75, 0.25), (0.75, 0.72, 0.75)), ((-0.6, 0.7, 0.5), (0.75, 0.68, 0.75)), ((-0.1, 0.65, -0.75), (0.75, 0.65, 0.7))]
    b.crown(parts, 100, 0.82, L.OAK, "green", middle=(0, 0.4, 0))


def conifer_tree(b):
    h = 15.0
    b.trunk([(0, SINK, 0), (0, h * 0.97, 0)], [0.26, 0.03], "red")
    layers, per = ((15, 9), (10, 7), (6, 5))[b.lod]
    # The dark inside: a narrow cone.
    u0, v0, u1, v1 = L.patch_uv("dense", L.DENSE["dark"])
    k = (8, 6, 5)[b.lod]
    pos = [(1.25 * math.cos(2 * math.pi * i / k), 2.0, 1.25 * math.sin(2 * math.pi * i / k)) for i in range(k + 1)] + [(0, 13.9, 0)]
    b.m.add(pos, [(p[0], 0.6, p[2]) for p in pos[:-1]] + [(0, 1, 0)], [(u0 + (u1 - u0) * abs(2 * i / k - 1), v1) for i in range(k + 1)] + [((u0 + u1) / 2, v0)],
            [(i, k + 1, i + 1) for i in range(k)])
    for i in range(layers):
        t = (i + 0.35) / layers
        y = 1.5 + (h - 2.0) * t ** 0.92
        reach = 3.0 * (1 - t) ** 0.85 + 0.45
        for j in range(per):
            a = 2 * math.pi * (j + 0.5 * (i % 2)) / per + b.rng.normal(0, 0.12)
            droop = -0.30 + 0.75 * t ** 1.5 + b.rng.normal(0, 0.07)
            r = reach * b.rng.uniform(0.86, 1.1)
            d = (math.cos(a) * math.cos(droop), math.sin(droop), math.sin(a) * math.cos(droop))
            frond(b.m, (0, y, 0), d, b.rng.normal(0, 0.45), r, r * (0.78, 1.0, 1.35)[b.lod], L.SPRUCE, (0, y - 1.5, 0), 0.35)
    for j in range((3, 2, 2)[b.lod]):
        a = math.pi * j / (3, 2, 2)[b.lod]
        frond(b.m, (0, h - 1.5, 0), (0.001, 1, 0), a, 1.6, 1.0, L.SPRUCE, (0, h - 4, 0), 0.5)


def conifer_shrub(b):
    parts = [((0, 0.28, 0), (0.75, 0.42, 0.7)), ((0.6, 0.22, 0.35), (0.6, 0.34, 0.55)), ((-0.6, 0.2, 0.15), (0.6, 0.32, 0.6)), ((0.1, 0.2, -0.65), (0.6, 0.32, 0.5))]
    b.crown(parts, 84, 0.58, L.HEATH, "dark", middle=(0, -0.2, 0), inner=0.6)


def evergreen_oak(b):
    b.trunk([(0, SINK, 0), (0.15, 1.2, 0), (0.2, 2.6, 0.1)], [0.42, 0.32, 0.26], "grey")
    if b.lod < 2:
        for x, y, z in ring(5, 3.2, 4.3, 0.2):
            b.trunk([(0.15, 1.7, 0), (x * 0.5, 3.2, z * 0.5), (x, y, z)], [0.2, 0.14, 0.06], "grey", 4 - b.lod)
    parts = [((0, 5.7, 0), (2.9, 1.9, 2.9))] + [((x, y, z), (2.3, 1.6, 2.3)) for x, y, z in ring(6, 3.3, 4.5, 0.2, 0.16, b.rng)]
    b.crown(parts, 330, 1.45, L.LIVEOAK, "dark", middle=(0, 2.5, 0))


def chaparral(b):
    parts = [((0, 0.6, 0), (0.75, 0.62, 0.75)), ((0.65, 0.45, -0.2), (0.6, 0.48, 0.6)), ((-0.5, 0.45, 0.5), (0.6, 0.46, 0.55)), ((-0.35, 0.4, -0.6), (0.55, 0.42, 0.55))]
    b.crown(parts, 90, 0.6, L.CHAPARRAL, "olive", middle=(0, 0.1, 0))


def rainforest_tree(b):
    b.trunk([(0, SINK, 0), (0, 1.8, 0), (0.2, 10, 0.1), (0.1, 18.5, 0)], [0.95, 0.5, 0.40, 0.28], "grey")
    if b.lod < 2:
        for x, y, z in ring(5, 4.2, 20.5, 0.9):
            b.trunk([(0.1, 16.5, 0), (x, y, z)], [0.24, 0.1], "grey", 4 - b.lod)
    parts = [((0, 22.8, 0), (4.6, 3.4, 4.6))] + [((x, y, z), (3.8, 3.0, 3.8)) for x, y, z in ring(5, 4.6, 19.6, 0.9, 0.3, b.rng)]
    parts += [((1.6, 15.8, -1.2), (2.6, 1.9, 2.6))]
    b.crown(parts, 350, 2.8, L.TROPIC, "green", middle=(0, 16, 0))


def rainforest_shrub(b):
    parts = [((0, 1.2, 0), (0.95, 0.9, 0.95)), ((0.7, 0.8, 0.35), (0.8, 0.7, 0.8)), ((-0.65, 0.8, 0.1), (0.8, 0.7, 0.8)), ((0.05, 0.7, -0.75), (0.8, 0.6, 0.7))]
    b.crown(parts, 80, 1.0, L.TROPIC, "green", middle=(0, 0.2, 0))


def acacia(b):
    b.trunk([(0, SINK, 0), (0.1, 1.4, 0), (0.05, 2.6, 0.1)], [0.26, 0.2, 0.17], "grey")
    tops = ring(6, 2.7, 6.1, 0.3, 0.1, b.rng)
    if b.lod < 2:
        for x, y, z in tops[::1 if b.lod == 0 else 2]:
            b.trunk([(0.05, 2.3, 0.1), (x * 0.5, 4.4, z * 0.5), (x, y, z)], [0.13, 0.09, 0.04], "grey", 4 - b.lod)
    parts = [((0, 6.6, 0), (2.2, 0.62, 2.2))] + [((x, y, z), (1.9, 0.52, 1.9)) for x, y, z in tops]
    b.crown(parts, 230, 1.35, L.ACACIA, "olive", middle=(0, 2.5, 0), flat=0.22, inner=0.62)


def thornbush(b):
    parts = [((0, 0.95, 0), (0.95, 0.65, 0.9)), ((0.75, 0.75, 0.3), (0.7, 0.5, 0.65)), ((-0.6, 0.7, 0.3), (0.7, 0.5, 0.7)), ((0.05, 0.72, -0.7), (0.7, 0.48, 0.6))]
    b.trunk([(0, SINK / 2, 0), (0.05, 0.8, 0)], [0.07, 0.05], "grey", 3)
    b.crown(parts, 96, 0.66, L.ACACIA, "olive", middle=(0, 0.2, 0))


def desert_tree(b):
    tops = [(1.6, 2.1, 0.5), (-1.3, 2.7, 0.9), (0.2, 2.3, -1.5)]
    for x, y, z in tops:
        b.trunk([(0, SINK, 0), (x * 0.35, 1.2, z * 0.35), (x, y, z)], [0.13, 0.09, 0.04], "grey", SIDES[b.lod] - 1 if b.lod < 2 else 3)
    parts = [((x, y + 0.1, z), (1.5, 1.0, 1.5)) for x, y, z in tops] + [((-0.2, 3.3, 0.1), (1.5, 0.95, 1.5))]
    b.crown(parts, 190, 1.05, L.MESQUITE, "olive", middle=(0, 1.8, 0), inner=0.55)


def desert_shrub(b):
    parts = [((0, 0.5, 0), (0.6, 0.45, 0.6)), ((0.5, 0.38, 0.2), (0.45, 0.36, 0.45)), ((-0.4, 0.38, 0.3), (0.45, 0.35, 0.45)), ((0, 0.35, -0.5), (0.45, 0.33, 0.42))]
    b.crown(parts, 76, 0.5, L.DESERT, "grey", middle=(0, 0, 0), inner=0.6)


def palm(b):
    b.trunk([(0, SINK, 0), (0.12, 2.5, 0), (0.1, 5.5, 0.1), (0, 8.2, 0.1)], [0.24, 0.19, 0.18, 0.17], "palm")
    top = np.array([0, 8.2, 0.1])
    n = (46, 28, 15)[b.lod]
    core(b.m, top + (0, 0.25, 0), (0.95, 0.95, 0.95), "green", 0, b.rng)
    for i in range(n):
        lift = 1.5 - 2.35 * ((i + 0.5) / n) ** 0.9                 # from nearly upright to hanging
        a = i * 2.399963 + b.rng.normal(0, 0.1)
        d = (math.cos(a) * math.cos(lift), math.sin(lift), math.sin(a) * math.cos(lift))
        s = 2.15 * b.rng.uniform(0.92, 1.08) * (1, 1.05, 1.15)[b.lod]
        frond(b.m, top, d, b.rng.normal(0, 0.5), s, s * (1.0, 1.12, 1.3)[b.lod], L.PALM, top - (0, 0.6, 0), 0.35)


def palmetto(b):
    n = (44, 24, 12)[b.lod]
    for i in range(n):
        a0, r0 = b.rng.uniform(0, 2 * math.pi), 0.75 * math.sqrt(b.rng.uniform(0, 1))
        foot = np.array([r0 * math.cos(a0), -0.05, r0 * math.sin(a0)])
        lift = b.rng.uniform(0.35, 1.25)
        a = i * 2.399963
        d = (math.cos(a) * math.cos(lift), math.sin(lift), math.sin(a) * math.cos(lift))
        s = 1.25 * b.rng.uniform(0.85, 1.1) * (1, 1.08, 1.2)[b.lod]
        frond(b.m, foot, d, b.rng.normal(0, 0.45), s, s * (0.95, 1.1, 1.35)[b.lod], L.PALMETTO, (0, -0.4, 0), 0.5)


def mangrove(b):
    for x, y, z in ring((7, 5, 3)[b.lod], 1.15, SINK, 0.2, 0.12, b.rng):
        b.trunk([(x, SINK, z), (x * 0.75, 0.7, z * 0.75), (x * 0.1, 1.35, z * 0.1)], [0.045, 0.05, 0.07], "grey", 3)
    b.trunk([(0, 1.2, 0), (0.1, 3.0, 0)], [0.14, 0.09], "grey", 4 if b.lod < 2 else 3)
    parts = [((0, 3.8, 0), (1.7, 1.2, 1.7))] + [((x, y, z), (1.45, 1.05, 1.45)) for x, y, z in ring(5, 1.6, 2.7, 0.2, 0.1, b.rng)]
    b.crown(parts, 210, 1.05, L.MANGROVE, "green", middle=(0, 1.2, 0))


def marsh_shrub(b):
    parts = [((0, 0.28, 0), (0.6, 0.32, 0.55)), ((0.5, 0.22, 0.25), (0.5, 0.27, 0.45)), ((-0.45, 0.22, 0.2), (0.45, 0.26, 0.5)), ((0, 0.2, -0.5), (0.5, 0.25, 0.4))]
    b.crown(parts, 66, 0.46, L.MARSH, "grey", middle=(0, -0.3, 0), inner=0.55)


def birch(b):
    for x, z, h in ((0.5, 0.1, 4.0), (-0.35, 0.35, 3.6), (-0.1, -0.45, 3.9))[:3 if b.lod < 2 else 2]:
        b.trunk([(x * 0.25, SINK, z * 0.25), (x * 0.8, h * 0.5, z * 0.8), (x * 1.3, h, z * 1.3)], [0.075, 0.055, 0.02], "pale", 4 if b.lod == 0 else 3)
    parts = [((0, 3.6, 0), (0.95, 1.1, 0.95)), ((0.7, 2.7, 0.2), (0.85, 0.95, 0.85)), ((-0.55, 2.6, 0.5), (0.85, 0.9, 0.85)), ((-0.2, 2.5, -0.7), (0.85, 0.9, 0.8))]
    b.crown(parts, 150, 0.85, L.BIRCH, "olive", middle=(0, 1.8, 0), inner=0.55)


def dwarf_willow(b):
    parts = [((0, 0.12, 0), (0.6, 0.2, 0.55)), ((0.5, 0.1, 0.3), (0.5, 0.17, 0.45)), ((-0.5, 0.1, 0.15), (0.5, 0.16, 0.5)), ((0.1, 0.09, -0.5), (0.5, 0.15, 0.45))]
    b.crown(parts, 72, 0.44, L.WILLOW, "grey", middle=(0, -0.5, 0), flat=0.25, inner=0.55)


def pine(b):
    """Slash or longleaf pine: a tall bare stem, then separate clumps of needles on rising limbs, open between them."""
    top = 18.5
    b.trunk([(0, SINK, 0), (0.12, 6, 0.05), (0.02, 12, -0.08), (0.2, 17.6, 0.05)], [0.27, 0.21, 0.15, 0.04], "red")
    # (height of the fork, way, reach, clump radius): nothing regular, and the lowest limbs are not the longest.
    limbs = [(9.6, 0.4, 2.5, 1.0), (10.6, 2.9, 3.2, 1.25), (11.5, 4.6, 2.7, 1.2), (12.3, 1.5, 3.4, 1.35), (13.3, 3.7, 2.8, 1.3),
             (13.9, 5.5, 3.0, 1.35), (14.8, 2.3, 2.4, 1.3), (15.4, 0.4, 2.0, 1.25), (16.0, 4.2, 1.6, 1.2)]
    if b.lod == 2:
        limbs = [limbs[i] for i in (1, 2, 3, 4, 5, 7)]
    parts = [((0.2, top - 1.1, 0.05), (1.35, 1.05, 1.35))]
    for y, a, reach, r in limbs:
        end = (reach * math.cos(a), y + 0.55 * reach ** 0.8, reach * math.sin(a))
        if b.lod < 2:
            b.trunk([(0.08, y, 0), end], [0.09, 0.04], "red", 3)
        k = r * (1, 1.04, 1.28)[b.lod]
        parts.append((end, (k, k * 0.62, k)))
    blobs(b.m, parts, b.n((370, 225, 285)[b.lod]), 1.5 * GROW[b.lod], L.PINE, b.rng, "dark", 0, middle=(0.1, 11.5, 0), flat=0.9, inner=0.42)


# id -> (builder, seed, tree?, trunk capsule (radius, height) or None, wood volume m3)
PLANTS = {
    "broadleaf_tree": (broadleaf_tree, 11, True, (0.28, 8.5), 1.6),
    "broadleaf_shrub": (broadleaf_shrub, 12, False, None, 0.02),
    "conifer_tree": (conifer_tree, 13, True, (0.20, 12.5), 1.1),
    "conifer_shrub": (conifer_shrub, 14, False, None, 0.01),
    "evergreen_oak": (evergreen_oak, 15, True, (0.36, 5.0), 1.5),
    "chaparral": (chaparral, 16, False, None, 0.02),
    "rainforest_tree": (rainforest_tree, 17, True, (0.45, 21.0), 7.0),
    "rainforest_shrub": (rainforest_shrub, 18, False, None, 0.02),
    "acacia": (acacia, 19, True, (0.21, 5.5), 0.55),
    "thornbush": (thornbush, 20, False, None, 0.02),
    "desert_tree": (desert_tree, 21, True, (0.18, 2.8), 0.2),
    "desert_shrub": (desert_shrub, 22, False, None, 0.01),
    "palm": (palm, 23, True, (0.19, 8.2), 0.9),
    "palmetto": (palmetto, 24, False, None, 0.01),
    "mangrove": (mangrove, 25, True, (0.30, 3.0), 0.3),
    "marsh_shrub": (marsh_shrub, 26, False, None, 0.005),
    "birch": (birch, 27, True, (0.12, 3.4), 0.05),
    "dwarf_willow": (dwarf_willow, 28, False, None, 0.002),
    "pine": (pine, 29, True, (0.22, 15.5), 1.2),         # last: the mod knows the plants by their place in this list
}


def build(plant, lod):
    b = Build(PLANTS[plant][1], lod)
    PLANTS[plant][0](b)
    return b.m.arrays()
