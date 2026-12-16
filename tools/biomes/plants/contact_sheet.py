"""Draws docs/research/12-biome-plants-sheet.png (every plant, near model and far card, with scale bars) and
12-biome-plants-scenes.jpg (patches of ground planted by the biome table, seen from the air).

    python tools/biomes/plants/build_plants.py --preview DIR
    python tools/biomes/plants/contact_sheet.py DIR

Daylight shading by a plain renderer, not the game's: shapes and colours are right, shadows and haze are missing.
"""
import pickle
import sys
import tomllib
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFont
from scipy.ndimage import gaussian_filter

import render
from plants import PLANTS

ROOT = Path(__file__).resolve().parents[3]
OUT = ROOT / "docs" / "research"
SUN = (0.5, 0.75, 0.45)
BACK = (214, 218, 214)


def font(size, bold=False):
    for f in (("arialbd.ttf" if bold else "arial.ttf"), "DejaVuSans.ttf"):
        try:
            return ImageFont.truetype(f, size)
        except OSError:
            pass
    return ImageFont.load_default()


def sheet(table, rgb, alpha, crgb, calpha, objects):
    S, PAD, HEAD, FOOT = 196, 10, 34, 26
    views = [("side", 0, 4, 0), ("from above, 45°", 30, 45, 0), ("straight down", 0, 90, 0), ("far card, side", 0, 4, 3), ("far card, 45°", 30, 45, 3)]
    cw, ch = len(views) * S + 2 * PAD, HEAD + S + FOOT + PAD
    names = list(PLANTS)
    im = Image.new("RGB", (2 * cw + 3 * PAD, 74 + (len(names) + 1) // 2 * ch + PAD), (250, 250, 248))
    d = ImageDraw.Draw(im)
    d.text((PAD * 2, 12), "EarthStream biome plants: trees and shrubs by biome", font=font(26, True), fill=(30, 34, 30))
    d.text((PAD * 2, 46), "Near model (first three pictures) and the flat picture used beyond about 50 m (last two). The white bar is the length written beside it.", font=font(15), fill=(80, 84, 80))
    for i, name in enumerate(names):
        x0, y0 = PAD + (i % 2) * (cw + PAD), 74 + (i // 2) * ch
        lods = objects[name]
        pos = lods[0][0]
        top, reach = pos[:, 1].max(), np.abs(pos[:, [0, 2]]).max()
        r = max(reach * 1.12, top * 0.56)
        d.rectangle((x0, y0, x0 + cw - 1, y0 + ch - PAD), fill=BACK)
        d.text((x0 + PAD, y0 + 7), table["plants"][name], font=font(17, True), fill=(30, 34, 30))
        tris = " / ".join(str(len(m[3])) for m in lods)
        t = f"{top:.1f} m tall, {np.ptp(pos[:, 0]):.1f} m wide   triangles {tris}"
        d.text((x0 + cw - PAD - d.textlength(t, font=font(14)), y0 + 9), t, font=font(14), fill=(70, 74, 70))
        for k, (label, yaw, pitch, lod) in enumerate(views):
            tex = (rgb, alpha) if lod < 3 else (crgb, calpha)
            cy = top / 2 * np.cos(np.radians(pitch))
            c, a = render.render(*lods[lod], *tex, render.rotation(yaw, pitch), (-r, cy - r, r, cy + r), (S - 8, S - 8), 3, sun=SUN)
            a = a[..., None]
            px = c * a + np.array(BACK) * (1 - a)
            x = x0 + PAD + k * S
            im.paste(Image.fromarray(px.clip(0, 255).astype(np.uint8)), (x, y0 + HEAD))
            d.text((x + 4, y0 + HEAD + S - 2), label, font=font(13), fill=(90, 94, 90))
        bar = next(b for b in (10, 5, 2, 1, 0.5) if b < r * 0.9)
        n = bar / (2 * r) * (S - 8)
        bx, by = x0 + PAD + 4, y0 + HEAD + S - 10
        d.rectangle((bx - 1, by - 1, bx + n + 1, by + 4), fill=(60, 64, 60))
        d.rectangle((bx, by, bx + n, by + 3), fill=(255, 255, 255))
        d.text((bx + n + 6, by - 7), f"{bar:g} m", font=font(13), fill=(40, 44, 40))
    im.save(OUT / "12-biome-plants-sheet.png", optimize=True)


def scene(table, data, biome, low, small, tall, ground, size, seed):
    """A 150 x 100 m patch: places on the 4 m and 10 m grids taken with the given chances, plants by the table's shares."""
    rgb, alpha, crgb, calpha, objects = data
    rng = np.random.default_rng(seed)
    W, D = 150.0, 110.0
    near, far = [[], [], [], []], [[], [], [], []]

    def plant(shares, spot, scale):
        names = list(shares)
        p = np.array([shares[n] for n in names], float)
        name = names[rng.choice(len(names), p=p / p.sum())]
        use = far if spot[1] < -5 else near
        m = objects[name][3 if use is far else 1]
        a = rng.uniform(0, 2 * np.pi)
        R = np.array([[np.cos(a), 0, np.sin(a)], [0, 1, 0], [-np.sin(a), 0, np.cos(a)]])
        base = sum(len(q) for q in use[0])
        use[0].append(m[0] @ R.T * scale + (spot[0], 0, spot[1]))
        use[1].append(m[1] @ R.T)
        use[2].append(m[2])
        use[3].append(m[3] + base)
    b = table["biome"][biome]
    # Clumps: the canopy map has thickets and clearings, not an even scatter.
    blob = lambda x, z: 0.5 + 0.5 * np.sin(x * 0.07 + seed) * np.cos(z * 0.09 + 2 * seed) + 0.25 * np.sin(x * 0.19 - z * 0.15)
    for step, chance, kinds, lo, hi in ((4, low, (b["low"],), 0.6, 1.4), (10, small + tall, (b["small"], b["tall"]), 0.7, 1.3)):
        for x in np.arange(-W / 2, W / 2, step):
            for z in np.arange(-D / 2, D / 2, step):
                s = (x + rng.uniform(0, step), z + rng.uniform(0, step))
                if rng.uniform() < chance * 2 * np.clip(blob(*s), 0, 1):
                    kind = kinds[0] if len(kinds) == 1 else kinds[int(rng.uniform() * (small + tall) > small)]
                    plant(kind, s, rng.uniform(lo, hi))
    view = render.rotation(0, 38)
    w, h = size
    half = 62.0
    box = (-half, 3 - half * h / w, half, 3 + half * h / w)
    grain = gaussian_filter(rng.normal(0, 1, (h, w)), (6, 12)) * 60 + rng.normal(0, 2.5, (h, w))
    out = np.array(ground, float) + grain[..., None]
    for part, tex in ((far, (crgb, calpha)), (near, (rgb, alpha))):
        if part[0]:
            c, a = render.render(*(np.concatenate(q) for q in part), *tex, view, box, size, 2, sun=SUN)
            out = c * a[..., None] + out * (1 - a[..., None])
    return Image.fromarray(out.clip(0, 255).astype(np.uint8))


def scenes(table, data):
    # title, biome, share of the shrub grid, of the tree grid small and tall, ground colour
    list_ = [("Boca Chica", "11", 0.16, 0, 0, (176, 168, 140)), ("Cape Canaveral, by LC-39A", "8", 0.22, 0.05, 0.02, (164, 162, 122)),
             ("Merritt Island", "8", 0.20, 0.18, 0.16, (140, 146, 100)), ("Vandenberg", "4", 0.16, 0.02, 0.01, (174, 162, 118)),
             ("Houston", "13", 0.08, 0.12, 0.40, (128, 142, 92)), ("Piney Woods, east Texas", "12", 0.08, 0.10, 0.62, (134, 136, 92)), ("London", "1", 0.12, 0.08, 0.14, (120, 142, 84)), ("Finland", "2", 0.14, 0.18, 0.40, (120, 130, 92)),
             ("Amazon", "5", 0.02, 0.03, 0.9, (88, 100, 62)), ("Serengeti", "6", 0.06, 0.06, 0.01, (186, 172, 112))]
    w, h = 900, 470
    im = Image.new("RGB", (2 * w + 30, (len(list_) + 1) // 2 * (h + 36) + 50), (250, 250, 248))
    d = ImageDraw.Draw(im)
    d.text((14, 10), "Plants mixed by the biome table, about 125 m of ground from edge to edge, seen from the air (plain renderer, plain ground colour)", font=font(18, True), fill=(30, 34, 30))
    for i, (title, biome, low, small, tall, ground) in enumerate(list_):
        x, y = 10 + (i % 2) * (w + 10), 44 + (i // 2) * (h + 36)
        d.text((x + 4, y), f"{title}: {table['biome'][biome]['name']}", font=font(17, True), fill=(40, 44, 40))
        im.paste(scene(table, data, biome, low, small, tall, ground, (w, h), 3 + i), (x, y + 24))
        print(title, flush=True)
    im.save(OUT / "12-biome-plants-scenes.jpg", quality=88)


def main():
    table = tomllib.loads((ROOT / "tools" / "biomes" / "biomes.toml").read_text(encoding="utf-8"))
    data = pickle.loads((Path(sys.argv[1]) / "plants.pickle").read_bytes())
    sheet(table, *data)
    scenes(table, data)


main()
