"""The wall and roof texture of the on-demand buildings (design 11 section 3): mod/Textures/city_diffuse.png, city_pbr.png,
city_night.png (what glows: RGB the colour of lit windows, pure blue = a red roof light, alpha = street light on the wall) and city_roof_pbr.png (occlusion, roughness, metal of every photo roof).

1024 x 2048. Bands 0-6, 256 rows each, are walls, eight storeys of 32 rows with the ground floor at the bottom; they
repeat sideways. Band 7 holds 32 plain roof colours, 8 x 4 cells. The order must match WallStyle and CityMesh.cs.
Drawn from scratch with a fixed seed: no photo, no licence.

    python tools/buildings/make_city_atlas.py
"""

from __future__ import annotations

from pathlib import Path

import numpy as np
from PIL import Image

W, H, BAND, STOREY = 1024, 2048, 256, 32
OUT = Path(__file__).resolve().parents[2] / "mod" / "Textures"

# sRGB 0..255; CityRuntime picks the nearest one to the photo under a building. Kept in step with RoofPalette in CityRuntime.cs.
ROOFS = [
    (58, 58, 60), (78, 78, 80), (98, 98, 99), (118, 117, 116), (138, 137, 135), (158, 156, 153), (180, 178, 174), (204, 203, 200),
    (112, 62, 48), (132, 74, 56), (150, 88, 66), (166, 104, 80), (182, 124, 98), (196, 146, 120), (124, 84, 70), (146, 108, 92),
    (78, 64, 52), (98, 82, 66), (118, 100, 82), (140, 122, 100), (162, 144, 120), (184, 168, 144), (204, 190, 166), (222, 212, 192),
    (62, 74, 88), (84, 98, 114), (112, 126, 140), (70, 86, 70), (96, 112, 94), (150, 60, 52), (228, 228, 226), (240, 240, 238),
]


def noise(rng, rows, cols, cell):
    """Smooth noise in -1..1 that wraps sideways."""
    gy, gx = rows // cell + 2, cols // cell
    g = rng.uniform(-1, 1, (gy, gx))
    y, x = np.arange(rows) / cell, np.arange(cols) / cell
    y0, x0 = y.astype(int), x.astype(int)
    fy, fx = (y - y0)[:, None], (x - x0)[None, :]
    a, b = g[y0][:, x0 % gx], g[y0][:, (x0 + 1) % gx]
    c, d = g[y0 + 1][:, x0 % gx], g[y0 + 1][:, (x0 + 1) % gx]
    return (a * (1 - fx) + b * fx) * (1 - fy) + (c * (1 - fx) + d * fx) * fy


def wall(rng, base, slot, win, sill, frame, share, mottled=0.04, floor_line=0.9, lines=None, glass_at=None):
    """A band: base colour, then a grid of windows `win` (w, h) px in slots, `sill` px over each floor."""
    col = np.ones((BAND, W, 3)) * np.array(base, float)
    rough = np.full((BAND, W), 0.85)
    col *= (1 + mottled * noise(rng, BAND, W, 64) + 0.5 * mottled * noise(rng, BAND, W, 8))[..., None]
    if lines is not None:
        lines(col)
    for s in range(BAND // STOREY):
        bottom = BAND - s * STOREY           # first row below this storey
        col[bottom - 1] *= floor_line
        for k in range(W // slot):
            if rng.random() > share:
                continue
            cx = k * slot + slot // 2
            x0, x1, y1 = cx - win[0] // 2, cx + (win[0] + 1) // 2, bottom - sill
            y0 = y1 - win[1]
            if s == 0 and rng.random() < 0.15:
                y1 = bottom - 1              # a door
            col[y0:y1, x0:x1] = frame
            glass = np.array([46, 54, 62]) * rng.uniform(0.7, 1.35)
            if rng.random() < 0.18:
                glass = np.array([150, 146, 138]) * rng.uniform(0.8, 1.1)   # blinds
            col[y0 + 1:y1 - 1, x0 + 1:x1 - 1] = glass
            rough[y0 + 1:y1 - 1, x0 + 1:x1 - 1] = 0.25
            if glass_at is not None:
                glass_at.append((s, k, y0 + 1, y1 - 1, x0 + 1, x1 - 1))
    return col, rough


def lit(rng, windows, office):
    """A band's glow: homes light single windows, offices runs of them on a floor."""
    glow = np.zeros((BAND, W))
    run = {}
    for s, k, y0, y1, x0, x1 in windows:
        on = run.setdefault((s, k // 6), rng.random() < 0.45) and rng.random() < 0.85 if office else rng.random() < 0.38
        if on:
            glow[y0:y1, x0:x1] = rng.uniform(0.5, 0.62) if office else rng.uniform(0.35, 0.65)
    return glow


def street(rng):
    """Street light on the lowest two storeys of a band: pools under lamps some 25 m apart, gone above them."""
    up = (np.arange(BAND)[::-1] + 0.5) / 10                      # metres over the ground; 10 px a metre
    fall = np.exp(-(up / 3.2) ** 1.4) * np.clip((2 * STOREY - 1 - up * 10) / 16, 0, 1)
    x, pools = np.arange(W), np.full(W, 0.3)
    for k in range(4):
        d = np.abs(x - (k + 0.5 + rng.uniform(-0.25, 0.25)) * W / 4)
        d = np.minimum(d, W - d) / 10                            # it repeats sideways
        pools += rng.uniform(0.45, 0.7) * np.exp(-0.5 * (d / rng.uniform(4.5, 7)) ** 2)
    return np.clip(fall[:, None] * pools[None, :], 0, 1)


def main():
    rng = np.random.default_rng(11)
    glass_at = [[] for _ in range(7)]

    def bricks(c):
        c[::3] *= 0.9
        c *= (1 + 0.06 * rng.uniform(-1, 1, (BAND, W // 4)).repeat(4, axis=1))[..., None]

    def panels(c):
        c[:, ::64] *= 0.82
        c[::STOREY] *= 0.82

    bands = [
        wall(rng, (206, 202, 192), 32, (11, 18), 8, (230, 228, 222), 0.94, glass_at=glass_at[0]),
        wall(rng, (196, 176, 146), 32, (11, 18), 8, (222, 214, 200), 0.92, glass_at=glass_at[1]),
        wall(rng, (138, 88, 70), 32, (12, 16), 9, (214, 208, 198), 0.9, lines=bricks, glass_at=glass_at[2]),
        wall(rng, (166, 164, 158), 32, (20, 14), 10, (120, 122, 124), 0.97, lines=panels, glass_at=glass_at[3]),
    ]
    glass, rough = wall(rng, (84, 98, 110), 16, (14, 26), 3, (120, 130, 138), 1.0, glass_at=glass_at[4])
    bands.append((glass, rough * 0.7))
    ribs = 1 + 0.07 * np.where(np.arange(W) % 8 < 4, 1, -1)
    sheets = 1 + 0.04 * rng.uniform(-1, 1, W // 32).repeat(32)
    metal = np.ones((BAND, W, 3)) * np.array((172, 175, 176.0)) * (ribs * sheets)[None, :, None] * (1 + 0.04 * noise(rng, BAND, W, 64))[..., None]
    bands.append((metal, np.full((BAND, W), 0.55)))
    bands.append(wall(rng, (212, 205, 190), 64, (14, 14), 10, (238, 236, 230), 0.72, glass_at=glass_at[6]))

    cells = np.zeros((BAND, W, 3))
    ch, cw = BAND // 4, W // 8
    for i, c in enumerate(ROOFS):
        cells[i // 8 * ch:(i // 8 + 1) * ch, i % 8 * cw:(i % 8 + 1) * cw] = c
    cells *= (1 + 0.05 * noise(rng, BAND, W, 8) + 0.03 * rng.uniform(-1, 1, (BAND, W)))[..., None]
    bands.append((cells, np.full((BAND, W), 0.9)))

    diffuse = np.clip(np.concatenate([b[0] for b in bands]), 0, 255).astype(np.uint8)
    # The roof lights' patch, where four roof cells meet (CityMesh.BeaconX, BeaconY): no roof reaches it.
    beacon = (slice(H - BAND + ch - 10, H - BAND + ch + 10), slice(cw - 18, cw + 18))
    diffuse[beacon] = (96, 18, 14)
    rough = np.concatenate([b[1] for b in bands])
    pbr = np.stack([np.full((H, W), 255), np.clip(rough * 255, 0, 255), np.zeros((H, W))], -1).astype(np.uint8)
    night = np.random.default_rng(12) # its own, so that the walls stay as they are
    glow = np.concatenate([lit(night, w, office=i in (3, 4)) for i, w in enumerate(glass_at)] + [np.zeros((BAND, W))])
    OUT.mkdir(parents=True, exist_ok=True)
    Image.fromarray(diffuse).save(OUT / "city_diffuse.png", optimize=True)
    Image.fromarray(pbr).save(OUT / "city_pbr.png", optimize=True)
    Image.new("RGB", (4, 4), (255, 230, 0)).save(OUT / "city_roof_pbr.png")
    # Homes warm, offices cooler, and no two windows quite alike.
    tint = np.ones((H, W, 3))
    for i, windows in enumerate(glass_at):
        for _, _, y0, y1, x0, x1 in windows:
            t = night.uniform(0, 1)
            low, high = ((1, 0.86, 0.70), (0.97, 0.97, 0.95)) if i in (3, 4) else ((1, 0.70, 0.42), (1, 0.88, 0.70))
            tint[i * BAND + y0:i * BAND + y1, x0:x1] = np.array(low) * (1 - t) + np.array(high) * t
    out = np.zeros((H, W, 4))
    out[..., :3] = glow[..., None] * tint
    out[beacon] = (0, 0, 1, 0)                                   # blue, so that the game's own shader, which reads red, leaves it dark
    out[:BAND * 7, :, 3] = np.concatenate([street(night) for _ in range(7)])
    Image.fromarray((out * 255).round().astype(np.uint8), "RGBA").save(OUT / "city_night.png", optimize=True)


if __name__ == "__main__":
    main()
