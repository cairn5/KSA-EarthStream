"""Draws the one foliage texture all plants share: 4 x 4 tiles of 256 px, every pixel made here, nothing downloaded.

Tiles 0-14 are leaf clusters or fronds with a transparent surround; tile 14 is four quarters for the smallest plants, so that
the pine has one to itself. Tile 15 holds opaque patches: four strips of bark
over four patches of dense dark leaves (the inside of a crown, so that few cards look like many leaves).
"""
import math

import numpy as np
from PIL import Image, ImageDraw
from scipy.ndimage import distance_transform_edt, gaussian_filter

TILE, GRID, SS = 256, 4, 4
SIZE = TILE * GRID
OAK, SPRUCE, LIVEOAK, TROPIC, ACACIA, MESQUITE, PALM, PALMETTO, MANGROVE, BIRCH, DESERT, MARSH, CHAPARRAL, PINE, QUARTERS, SOLID = range(16)
HEATH, WILLOW = 16, 17               # quarters of tile 14
BARK = {"grey": 0, "red": 1, "pale": 2, "palm": 3}
DENSE = {"green": 0, "dark": 1, "olive": 2, "grey": 3}


def uv(tile, pad=0.012):
    """(u0, v0, u1, v1) of a tile, v down, a little inside its edge."""
    if tile > SOLID:
        x, y, k = QUARTERS % GRID + (tile - HEATH) * 0.5, QUARTERS // GRID, 2 * pad
        return ((x + k * 0.5) / GRID, (y + k * 0.5) / GRID, (x + 0.5 - k * 0.5) / GRID, (y + 0.5 - k * 0.5) / GRID)
    x, y = tile % GRID, tile // GRID
    return ((x + pad) / GRID, (y + pad) / GRID, (x + 1 - pad) / GRID, (y + 1 - pad) / GRID)


def patch_uv(kind, index):
    """Inside of an opaque patch of tile 15: bark strips in the top half, dense leaves in the bottom half."""
    u0, v0 = 3 / GRID, 3 / GRID
    w, h = 1 / GRID / 4, 1 / GRID / 2
    row = 0 if kind == "bark" else 1
    return (u0 + w * (index + 0.1), v0 + h * (row + 0.06), u0 + w * (index + 0.9), v0 + h * (row + 0.94))


class Tile:
    def __init__(self, seed):
        self.rng = np.random.default_rng(seed)
        self.n = TILE * SS
        self.im = Image.new("RGBA", (self.n, self.n), (0, 0, 0, 0))
        self.d = ImageDraw.Draw(self.im)

    def p(self, x, y):
        return (x * self.n, y * self.n)

    def colour(self, base, light, spread=0.07):
        v = light * (1 + self.rng.normal(0, spread))
        tint = self.rng.normal(0, spread * 0.5)
        r, g, b = base
        return tuple(int(np.clip(c, 0, 255)) for c in (r * v * (1 + tint), g * v, b * v * (1 - tint))) + (255,)

    def leaf(self, x, y, a, length, width, col, rib=True):
        """A pointed oval leaf from (x, y) in direction a (radians, up is -y)."""
        dx, dy = math.sin(a), -math.cos(a)
        side = []
        for t in np.linspace(0, 1, 9):
            w = width * 0.5 * math.sin(math.pi * t ** 0.8)
            side.append((x + dx * length * t, y + dy * length * t, w))
        left = [self.p(px - dy * w, py + dx * w) for px, py, w in side]
        right = [self.p(px + dy * w, py - dx * w) for px, py, w in side]
        self.d.polygon(left + right[::-1], fill=col)
        if rib:
            dark = tuple(int(c * 0.82) for c in col[:3]) + (255,)
            self.d.line([self.p(x, y), self.p(x + dx * length * 0.9, y + dy * length * 0.9)], fill=dark, width=max(1, int(width * self.n * 0.07)))

    def twig(self, x0, y0, x1, y1, w, col=(92, 76, 58, 255)):
        self.d.line([self.p(x0, y0), self.p(x1, y1)], fill=col, width=max(1, int(w * self.n)))

    def cluster(self, base, n, length, width, radius=0.40, layers=4, rib=True, fill=1.0):
        """A round tuft: leaves pointing outwards, the ones behind darker."""
        for _ in range(7):
            a = self.rng.uniform(0, 2 * math.pi)
            self.twig(0.5, 0.5, 0.5 + math.sin(a) * radius * 0.9, 0.5 - math.cos(a) * radius * 0.9, 0.008)
        for k in range(layers):
            light = 0.66 + 0.44 * k / max(1, layers - 1)
            for _ in range(n // layers):
                a, r = self.rng.uniform(0, 2 * math.pi), radius * math.sqrt(self.rng.uniform(0, 1)) * fill
                # A lumpy edge, not a disc.
                r *= 0.86 + 0.14 * math.sin(a * 5 + 1.3) + 0.06 * math.sin(a * 11)
                s = self.rng.uniform(0.75, 1.2)
                self.leaf(0.5 + math.sin(a) * r, 0.5 - math.cos(a) * r, a + self.rng.normal(0, 0.9), length * s, width * s, self.colour(base, light), rib)

    def spray(self, base, pairs, length, needle, width, spread=1.0, bark=(96, 74, 52, 255)):
        """A flat branch, base at the bottom middle and tip at the top, with side twigs and needles or small leaflets."""
        twigs = [(0.5, 0.985, 0.0, 0.95)]
        for i in range(pairs):
            t = 0.08 + 0.84 * i / pairs
            reach = length * (1 - t) ** 0.75 * (0.65 + 0.35 * min(1, t / 0.12))
            for s in (-1, 1):
                twigs.append((0.5, 0.985 - 0.95 * t, s * spread * self.rng.uniform(0.85, 1.1), reach * self.rng.uniform(0.85, 1.1)))
        for light in (0.72, 1.0):
            for x, y, a, reach in twigs:
                for t in np.arange(0.03, 1.0, 0.014 / max(reach, 0.05)):
                    px, py = x + math.sin(a) * reach * t, y - math.cos(a) * reach * t
                    for s in (-1, 1):
                        self.leaf(px, py, a + s * self.rng.uniform(0.5, 1.1), needle * self.rng.uniform(0.7, 1.15), width, self.colour(base, light * (0.9 + 0.2 * t)), False)
        for x, y, a, reach in twigs:
            self.twig(x, y, x + math.sin(a) * reach * 0.9, y - math.cos(a) * reach * 0.9, 0.007, bark)

    def tufts(self, base, spots, needles, length, width):
        """Pine: twigs from the middle, each ending in a burst of long needles; gaps between the bursts."""
        for k, (x, y, size) in enumerate(spots):
            self.twig(0.5, 0.5, x, y, 0.013, (104, 78, 56, 255))
        for light in (0.62, 0.86, 1.1):
            for x, y, size in spots:
                out = math.atan2(x - 0.5, 0.5 - y) if (x, y) != (0.5, 0.5) else 0
                for _ in range(needles // 3):
                    # Along the last part of the twig, not all from one point, and most of them forwards: a brush, not a fan.
                    a, back = out + self.rng.normal(0, 1.05), self.rng.uniform(0, 0.11) * size
                    self.leaf(x - math.sin(out) * back, y + math.cos(out) * back, a, length * size * self.rng.uniform(0.7, 1.1), width, self.colour(base, light), False)

    def fan(self, base, blades, reach, width, stalk, spread, droop=0.0):
        """A fan-shaped palm leaf: a stalk from the bottom middle, then blades all round from its end."""
        hx, hy = 0.5, 0.985 - stalk
        self.twig(0.5, 0.985, hx, hy, 0.016, (126, 132, 78, 255))
        for light in (0.72, 1.0):
            for i in range(blades):
                a = spread * (2 * (i + self.rng.uniform(-0.2, 0.2)) / (blades - 1) - 1)
                r = reach * (1 - 0.22 * abs(a) / spread) * self.rng.uniform(0.9, 1.04)
                self.leaf(hx, hy, a, r, width, self.colour(base, light * (0.92 + 0.12 * (i % 2)), 0.05), False)

    def done(self):
        a = np.asarray(self.im).astype(np.float32).reshape(TILE, SS, TILE, SS, 4)
        alpha = a[..., 3].mean((1, 3)) / 255
        rgb = (a[..., :3] * (a[..., 3:] / 255)).mean((1, 3)) / np.maximum(alpha, 1e-3)[..., None]
        return rgb, alpha


def noise(rng, h, w, sy, sx):
    n = gaussian_filter(rng.normal(size=(h, w)), (sy, sx), mode="wrap")
    return n / n.std()


def solid(rng):
    out = np.zeros((TILE, TILE, 3), np.float32)
    w, h = TILE // 4, TILE // 2
    for i, c in enumerate([(112, 102, 88), (128, 90, 66), (186, 180, 168), (128, 118, 100)]):
        # Furrows along the trunk; rings across it for birch and palm.
        n = noise(rng, h, w, 9, 1.3) * 0.16 + noise(rng, h, w, 2, 1) * 0.05 if i < 2 else noise(rng, h, w, 1.2, 9) * 0.13
        if i == 1:                                                # plates: flat faces with dark cracks between
            cell = noise(rng, h, w, 4, 3)
            n = n * 0.5 + 0.10 * np.tanh(3 * cell) - 0.34 * np.exp(-(cell / 0.22) ** 2)
        out[:h, i * w:(i + 1) * w] = np.array(c) * (1 + n)[..., None]
    for i, c in enumerate([(84, 100, 54), (66, 82, 52), (92, 98, 62), (100, 104, 74)]):
        t = Tile(200 + i)
        t.d.rectangle((0, 0, t.n, t.n), fill=tuple(int(v * 0.6) for v in c) + (255,))
        for light in (0.72, 0.9, 1.05):
            for _ in range(330):
                t.leaf(t.rng.uniform(-0.05, 0.55), t.rng.uniform(-0.05, 1.05), t.rng.uniform(0, 6.3), 0.10, 0.045, t.colour(c, light), False)
        out[h:, i * w:(i + 1) * w] = t.done()[0][::2, :][:h, :w * 2].reshape(h, w, 2, 3).mean(2)
    return np.clip(out, 0, 255)


BRIGHTER = 1.4


def draw():
    """(1024 x 1024 x 3 colour 0..255, opacity 0..1). Colour runs on under the transparent parts, so mips do not darken."""
    tiles = {}

    def add(k, f):
        t = Tile(100 + k)
        f(t)
        tiles[k] = t.done()

    add(OAK, lambda t: t.cluster((102, 118, 62), 210, 0.15, 0.085))
    add(SPRUCE, lambda t: t.spray((74, 94, 64), 15, 0.50, 0.055, 0.011, 0.95))
    add(LIVEOAK, lambda t: t.cluster((92, 108, 60), 420, 0.085, 0.042))
    add(TROPIC, lambda t: t.cluster((86, 108, 58), 105, 0.25, 0.11, 0.36))
    add(ACACIA, lambda t: t.cluster((122, 134, 72), 900, 0.046, 0.017, 0.43, rib=False))
    add(MESQUITE, lambda t: t.cluster((128, 138, 84), 620, 0.07, 0.013, 0.42, rib=False))
    add(PALM, lambda t: t.fan((112, 132, 74), 30, 0.60, 0.040, 0.36, 1.75))
    add(PALMETTO, lambda t: t.fan((112, 130, 80), 22, 0.56, 0.052, 0.40, 1.45))
    add(MANGROVE, lambda t: t.cluster((92, 112, 60), 230, 0.13, 0.068))
    add(BIRCH, lambda t: t.cluster((114, 126, 68), 420, 0.072, 0.05, 0.42, rib=False))
    add(DESERT, lambda t: t.cluster((132, 132, 92), 520, 0.06, 0.02, 0.41, rib=False))
    add(MARSH, lambda t: t.cluster((122, 130, 84), 330, 0.11, 0.024, 0.39, rib=False))
    add(CHAPARRAL, lambda t: t.cluster((106, 112, 70), 480, 0.075, 0.028, 0.41, rib=False))
    add(PINE, lambda t: t.tufts((82, 104, 60), [(0.5, 0.5, 0.9)] + [(0.5 + 0.27 * math.sin(a), 0.5 - 0.27 * math.cos(a), s) for a, s in
                                                                    ((0.3, 1.0), (1.45, 0.85), (2.6, 1.05), (3.75, 0.9), (5.1, 1.0))], 330, 0.225, 0.0055))
    # The two lowest plants: half the pixels do for cards of half a metre.
    small = []
    for k, f in ((113, lambda t: t.cluster((88, 104, 66), 560, 0.075, 0.016, 0.42, rib=False)), (114, lambda t: t.cluster((120, 132, 84), 380, 0.08, 0.034, 0.42, rib=False))):
        t = Tile(k)
        f(t)
        c, a = t.done()
        a[[0, 1, 2, 3, -1, -2, -3, -4]] = 0
        a[:, [0, 1, 2, 3, -1, -2, -3, -4]] = 0
        half = lambda q: q.reshape(TILE // 2, 2, TILE // 2, 2, -1).mean((1, 3))
        ha = half(a)
        small.append((half(c * a[..., None]) / np.maximum(ha, 1e-3), ha[..., 0]))
    (c0, a0), (c1, a1) = small
    tiles[QUARTERS] = (np.vstack([np.hstack([c0, c1])] * 2), np.vstack([np.hstack([a0, a1])] * 2))

    rgb, alpha = np.zeros((SIZE, SIZE, 3), np.float32), np.zeros((SIZE, SIZE), np.float32)
    for k in range(16):
        y, x = (k // GRID) * TILE, (k % GRID) * TILE
        if k == SOLID:
            c, a = solid(np.random.default_rng(7)), np.ones((TILE, TILE), np.float32)
        else:
            c, a = tiles[k]
            a = a.copy()
            a[[0, 1, -1, -2]] = 0
            a[:, [0, 1, -1, -2]] = 0
            _, (i, j) = distance_transform_edt(a < 0.5, return_indices=True)
            near, mean = c[i, j], c[a > 0.5].mean(0)
            far = np.clip(distance_transform_edt(a < 0.5) / 24, 0, 1)[..., None]
            c = near * (1 - far) + mean * far
        # As seen in the game (16 Dec 2026) the painted colours came out much darker than the woods in the photos beside them.
        if k == SOLID:
            c[TILE // 2:] *= BRIGHTER                             # the lower half: solid masses of leaves; the upper is bark
        else:
            c = c * BRIGHTER
        rgb[y:y + TILE, x:x + TILE], alpha[y:y + TILE, x:x + TILE] = np.clip(c, 0, 255), a
    return rgb, alpha
