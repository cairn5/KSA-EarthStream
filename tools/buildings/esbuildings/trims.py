"""Procedural wall trims for the Starbase buildings (research 06 §5.3): one storey-tall band per surface.

Every band is drawn here by our own code from a few primitives (ribs, panel joints, boards, windows, noise). A band
is BAND_PX rows tall and the full atlas width; it tiles in U (the game's part-model sampler repeats) and holds one
storey with its floor on the bottom row, so each wall row of a mesh maps onto it exactly once.

Each band gives, per texel:
  colour  sRGB-encoded 0..1 (the game's mesh shader applies gammaToLinear to the diffuse),
  height  metres, relief used only to derive the normal map,
  ao, roughness, metallic  0..1 (the AoRoughMetal texture: R = AO, G = roughness, B = metallic).

Texels are square: a storey of STOREY_M metres is BAND_PX rows, so the U period of the band (the atlas width) is
width * STOREY_M / BAND_PX metres (256 m at 4096 px, 16 texels per metre).
"""

from __future__ import annotations

from dataclasses import dataclass, field

import numpy as np

BAND_PX = 48
STOREY_M = 3.0


@dataclass(frozen=True)
class Trim:
    key: str
    label: str
    base: tuple[float, float, float]       # sRGB 0..1
    rough: float
    metal: float
    kind: str                              # drawing recipe
    params: dict = field(default_factory=dict)


# The trim set, in atlas order (band k sits at rows k*BAND_PX .. (k+1)*BAND_PX). Colours are sRGB and chosen from
# the 2022 ortho and site photos in broad terms only: SpaceX white and grey cladding, dark village houses, stainless
# tanks, Airstream trailers.
TRIMS: tuple[Trim, ...] = (
    Trim("corr_white", "corrugated steel, white", (0.83, 0.84, 0.83), 0.50, 0.10, "corrugated"),
    Trim("corr_light", "corrugated steel, light grey", (0.69, 0.70, 0.70), 0.50, 0.15, "corrugated"),
    Trim("corr_dark", "corrugated steel, dark grey", (0.40, 0.41, 0.42), 0.50, 0.15, "corrugated"),
    Trim("corr_black", "corrugated steel, black", (0.16, 0.16, 0.17), 0.45, 0.10, "corrugated"),
    Trim("panel_white", "insulated panels, white", (0.85, 0.86, 0.86), 0.45, 0.05, "panel"),
    Trim("panel_grey", "insulated panels, grey", (0.62, 0.64, 0.65), 0.45, 0.05, "panel"),
    Trim("siding_black", "lap siding with windows, black", (0.14, 0.14, 0.15), 0.70, 0.0, "siding"),
    Trim("siding_white", "lap siding with windows, white", (0.86, 0.86, 0.84), 0.70, 0.0, "siding"),
    Trim("stucco_tan", "stucco with windows, tan", (0.78, 0.71, 0.60), 0.85, 0.0, "stucco"),
    Trim("stucco_grey", "stucco with windows, light grey", (0.72, 0.72, 0.70), 0.85, 0.0, "stucco"),
    Trim("airstream", "polished aluminium trailer", (0.80, 0.81, 0.82), 0.25, 1.0, "airstream"),
    Trim("container", "shipping containers", (0.55, 0.25, 0.18), 0.60, 0.20, "container"),
    Trim("concrete", "board-formed concrete", (0.63, 0.62, 0.59), 0.90, 0.0, "concrete"),
    Trim("tank_steel", "stainless steel tank", (0.70, 0.71, 0.72), 0.30, 1.0, "tank"),
    Trim("tank_white", "white painted tank", (0.86, 0.86, 0.85), 0.50, 0.0, "tank"),
    Trim("tent_white", "fabric tent", (0.89, 0.89, 0.87), 0.80, 0.0, "tent"),
)
TRIM_INDEX = {t.key: i for i, t in enumerate(TRIMS)}


@dataclass
class BandImage:
    colour: np.ndarray   # (BAND_PX, W, 3) sRGB 0..1
    height: np.ndarray   # (BAND_PX, W) metres
    ao: np.ndarray       # (BAND_PX, W)
    rough: np.ndarray    # (BAND_PX, W)
    metal: np.ndarray    # (BAND_PX, W)


# ---------------------------------------------------------------- primitives

def _rng(key: str) -> np.random.Generator:
    return np.random.default_rng(abs(hash_str(key)) % (2 ** 32))


def hash_str(s: str) -> int:
    """A stable string hash (Python's hash() is salted per process)."""
    h = 2166136261
    for ch in s.encode("utf-8"):
        h = ((h ^ ch) * 16777619) & 0xFFFFFFFF
    return h


def periodic_noise(rows: int, cols: int, cells_x: int, cells_y: int, rng: np.random.Generator) -> np.ndarray:
    """Smooth value noise that tiles in x (cells_x lattice cells across) and spans rows with cells_y cells, -1..1."""
    lattice = rng.uniform(-1, 1, size=(cells_y + 1, cells_x))
    x = np.arange(cols) * cells_x / cols
    y = np.arange(rows) * cells_y / max(rows, 1)
    x0 = np.floor(x).astype(int)
    y0 = np.minimum(np.floor(y).astype(int), cells_y - 1) if cells_y > 0 else np.zeros(rows, int)
    fx = x - x0
    fy = y - y0
    sx = fx * fx * (3 - 2 * fx)
    sy = fy * fy * (3 - 2 * fy)
    a = lattice[y0][:, x0 % cells_x]
    b = lattice[y0][:, (x0 + 1) % cells_x]
    c = lattice[np.minimum(y0 + 1, cells_y)][:, x0 % cells_x]
    d = lattice[np.minimum(y0 + 1, cells_y)][:, (x0 + 1) % cells_x]
    top = a + (b - a) * sx[None, :]
    bot = c + (d - c) * sx[None, :]
    return top + (bot - top) * sy[:, None]


def fractal_noise(rows: int, cols: int, base_cells: int, octaves: int, rng: np.random.Generator) -> np.ndarray:
    out = np.zeros((rows, cols))
    amp, total = 1.0, 0.0
    cells = base_cells
    for _ in range(octaves):
        out += amp * periodic_noise(rows, cols, cells, max(1, round(cells * rows / cols)), rng)
        total += amp
        amp *= 0.5
        cells *= 2
    return out / total


def _blank(width: int, t: Trim) -> BandImage:
    rows = BAND_PX
    colour = np.empty((rows, width, 3))
    colour[:] = np.asarray(t.base)
    return BandImage(colour, np.zeros((rows, width)), np.ones((rows, width)), np.full((rows, width), t.rough),
                     np.full((rows, width), t.metal))


def _tint(img: BandImage, factor: np.ndarray):
    """Multiply the colour by a per-texel factor (rows x cols)."""
    img.colour *= factor[..., None]


def px(metres: float) -> int:
    """Metres on the wall to texels (BAND_PX texels per STOREY_M metres), at least 1."""
    return max(1, int(round(metres * BAND_PX / STOREY_M)))


def _windows(img: BandImage, width: int, rng: np.random.Generator, slot_px: int, win_m: tuple[float, float],
             sill_m: float, frame_rgb, glass_rgb, door_share: float = 0.1, fill_share: float = 0.75):
    """Punch windows (and some doors) into a band. Slots tile the width, so the band still wraps."""
    rows = BAND_PX
    slots = width // slot_px
    floor = rows - 1
    frame = 2
    for s in range(slots):
        r = rng.random()
        if r > fill_share:
            continue
        cx = s * slot_px + slot_px // 2 + int(rng.integers(-slot_px // 6, slot_px // 6 + 1))
        if r < door_share * fill_share:
            w, h, bottom = px(0.95), min(rows - px(0.6), px(2.1)), floor        # a door from the floor
        else:
            w, h, bottom = px(win_m[0]), px(win_m[1]), floor - px(sill_m)
        x0, x1 = cx - w // 2, cx + w // 2
        y0, y1 = max(0, bottom - h), bottom
        xs = np.arange(x0, x1) % width
        img.colour[y0:y1, xs] = np.asarray(frame_rgb)
        img.height[y0:y1, xs] = -0.03
        img.rough[y0:y1, xs] = 0.6
        img.metal[y0:y1, xs] = 0.0
        inner = np.arange(x0 + frame, x1 - frame) % width
        g = np.asarray(glass_rgb) * (0.85 + 0.3 * rng.random())
        img.colour[y0 + frame:y1 - frame, inner] = g
        img.height[y0 + frame:y1 - frame, inner] = -0.06
        img.rough[y0 + frame:y1 - frame, inner] = 0.08
        img.ao[y0 + frame:y1 - frame, inner] = 0.85
        img.ao[y1:min(rows, y1 + 2), xs] *= 0.8          # a sill shadow under each window


# ---------------------------------------------------------------- recipes

def draw_band(t: Trim, width: int) -> BandImage:
    """One trim band, width texels wide (a multiple of 256), BAND_PX tall; it wraps in U."""
    rng = _rng(t.key)
    img = _blank(width, t)
    rows = BAND_PX
    x = np.arange(width)
    y = np.arange(rows)
    from_floor = rows - 1 - y                                  # texels above the floor
    if t.kind == "corrugated":
        period = 8                                             # ribs, ~0.5 m
        phase = (x % period) / period
        prof = np.clip(np.abs(phase - 0.5) * 4 - 0.6, 0, 1)    # trapezoidal crown
        img.height += 0.02 * prof[None, :]
        img.ao *= (0.88 + 0.12 * prof)[None, :]
        panel = periodic_noise(1, width, width // 32, 1, rng)[0]
        sheet = np.repeat(rng.uniform(-1, 1, width // 32), 32)          # 32-texel sheets, a slight tint each
        _tint(img, np.ones((rows, width)) * (1 + 0.025 * sheet + 0.01 * panel)[None, :])
        _tint(img, 1 + 0.03 * fractal_noise(rows, width, 64, 3, rng))
        img.colour[0] *= 0.93                                  # girt lap at the top of each storey
        img.height[0] -= 0.01
        grime = np.clip((px(0.4) - from_floor) / px(0.4), 0, 1)
        _tint(img, (1 - 0.06 * grime)[:, None] * np.ones((1, width)))
    elif t.kind == "panel":
        joint_rows = [0, rows // 3, (2 * rows) // 3]            # ~1 m insulated panels
        joints = np.zeros(rows)
        joints[joint_rows] = 1
        vert = (x % 256 == 0).astype(float)
        img.height -= 0.008 * joints[:, None] + 0.008 * vert[None, :]
        img.ao *= 1 - 0.25 * np.maximum(joints[:, None], vert[None, :])
        rowtile = np.repeat(rng.uniform(-1, 1, (3, width // 256)), 256, axis=1)
        band_of_row = np.minimum(np.searchsorted(joint_rows[1:], y, side="right"), 2)
        _tint(img, 1 + 0.02 * rowtile[band_of_row])
        _tint(img, 1 + 0.02 * fractal_noise(rows, width, 32, 3, rng))
    elif t.kind == "siding":
        boards = (y % 3 == 0).astype(float)                    # ~0.19 m lap boards
        img.height -= 0.004 * boards[:, None]
        img.ao *= (1 - 0.18 * boards)[:, None]
        _tint(img, 1 + 0.04 * fractal_noise(rows, width, 128, 3, rng))
        light = np.mean(t.base) > 0.5
        frame = (0.92, 0.92, 0.9) if not light else (0.25, 0.25, 0.26)
        _windows(img, width, rng, slot_px=96, win_m=(1.2, 1.4), sill_m=0.9, frame_rgb=frame,
                 glass_rgb=(0.10, 0.12, 0.14))
        img.colour[from_floor < px(0.2)] = np.asarray(t.base) * 0.75     # skirting board
    elif t.kind == "stucco":
        _tint(img, 1 + 0.05 * fractal_noise(rows, width, 256, 4, rng))
        _tint(img, 1 + 0.03 * rng.uniform(-1, 1, (rows, width)))
        img.height += 0.002 * rng.uniform(-1, 1, (rows, width))
        _windows(img, width, rng, slot_px=128, win_m=(1.3, 1.4), sill_m=0.9, frame_rgb=(0.9, 0.9, 0.88),
                 glass_rgb=(0.09, 0.11, 0.13), door_share=0.12, fill_share=0.7)
    elif t.kind == "airstream":
        rivets = ((x % 16 == 0)[None, :] & (y % 5 == 2)[:, None]).astype(float)
        img.height += 0.002 * rivets
        seams = (x % 64 == 0).astype(float)
        img.ao *= (1 - 0.2 * seams)[None, :]
        _tint(img, 1 + 0.04 * fractal_noise(rows, width, 64, 3, rng))
        belt = (from_floor >= px(1.0)) & (from_floor < px(1.0) + 2)
        img.colour[belt] *= 0.8
        _windows(img, width, rng, slot_px=64, win_m=(1.0, 0.6), sill_m=1.1, frame_rgb=(0.55, 0.56, 0.57),
                 glass_rgb=(0.06, 0.07, 0.08), door_share=0.15, fill_share=0.6)
        img.metal[:] = np.where(img.rough < 0.2, 0.0, 1.0)
    elif t.kind == "container":
        palette = np.array([(0.55, 0.25, 0.18), (0.18, 0.33, 0.52), (0.62, 0.60, 0.56), (0.24, 0.40, 0.30),
                            (0.80, 0.78, 0.74), (0.62, 0.42, 0.20)])
        unit = 96                                               # ~6 m per container
        seg = x // unit
        pick = rng.integers(0, len(palette), seg.max() + 1)
        img.colour = np.broadcast_to(palette[pick[seg]][None, :, :], (rows, width, 3)).copy()
        rib = ((x % 12) < 6).astype(float)
        img.height += 0.025 * rib[None, :]
        img.ao *= (0.86 + 0.14 * rib)[None, :]
        img.colour[:, x % unit < 2] *= 0.5
        img.ao[:, x % unit < 2] *= 0.5
        rust = np.clip(fractal_noise(rows, width, 128, 4, rng) * 2 - 0.6, 0, 1)
        img.colour = img.colour * (1 - 0.4 * rust[..., None]) + np.array([0.42, 0.22, 0.12]) * 0.4 * rust[..., None]
    elif t.kind == "concrete":
        _tint(img, 1 + 0.06 * fractal_noise(rows, width, 256, 5, rng))
        _tint(img, 1 + 0.03 * rng.uniform(-1, 1, (rows, width)))
        lift = rows // 2                                        # two form lifts per storey
        form_h = (y % lift == lift - 1).astype(float)
        form_v = (x % 32 == 0).astype(float)
        joint = np.maximum(form_h[:, None], form_v[None, :])
        img.height -= 0.004 * joint
        img.ao *= 1 - 0.2 * joint
        ties = ((x % 32 == 16)[None, :] & ((y % lift == lift // 4) | (y % lift == (3 * lift) // 4))[:, None])
        img.colour[ties] *= 0.7
    elif t.kind == "tank":
        brushed = fractal_noise(rows, width, 2048, 1, rng) * 0.5 + rng.uniform(-1, 1, (rows, 1)) * 0.5
        steel = t.metal > 0.5
        _tint(img, 1 + (0.05 if steel else 0.015) * brushed)
        img.rough += (0.06 if steel else 0.03) * fractal_noise(rows, width, 128, 3, rng)
        weld = np.zeros(rows)
        weld[[0, rows // 2]] = 1                               # ring seams every 1.5 m
        img.height += 0.003 * weld[:, None]
        img.colour[weld > 0] *= 0.9
        vweld = (x % 256 == 0).astype(float)                   # vertical seams
        img.colour[:, vweld > 0] *= 0.92
        if not steel:
            streak = np.clip(fractal_noise(rows, width, 512, 2, rng), 0, 1) * np.linspace(0.2, 1, rows)[:, None]
            _tint(img, 1 - 0.05 * streak)
    elif t.kind == "tent":
        ribs = (x % 128 < 3).astype(float)                      # arch frames
        seams = (x % 32 == 0).astype(float)
        img.height += 0.02 * ribs[None, :] - 0.003 * seams[None, :]
        img.ao *= (1 - 0.15 * ribs - 0.08 * seams)[None, :]
        sag = 0.5 - 0.5 * np.cos(2 * np.pi * (x % 128) / 128)
        _tint(img, np.ones((rows, 1)) * (1 - 0.04 * sag)[None, :])
        _tint(img, 1 + 0.02 * fractal_noise(rows, width, 64, 3, rng))
    else:
        raise ValueError(f"unknown trim kind {t.kind}")
    img.colour = np.clip(img.colour, 0, 1)
    img.ao = np.clip(img.ao, 0, 1)
    img.rough = np.clip(img.rough, 0.02, 1)
    img.metal = np.clip(img.metal, 0, 1)
    return img


def height_to_normal(height: np.ndarray, metres_per_px: float, strength: float = 1.0) -> np.ndarray:
    """Tangent-space normal (x along +u, y along +v) from a height map that wraps in x; (rows, cols, 3) -1..1."""
    hx = (np.roll(height, -1, axis=1) - np.roll(height, 1, axis=1)) / (2 * metres_per_px)
    hy = np.zeros_like(height)
    hy[1:-1] = (height[2:] - height[:-2]) / (2 * metres_per_px)
    n = np.stack([-hx * strength, -hy * strength, np.ones_like(height)], axis=-1)
    return n / np.linalg.norm(n, axis=-1, keepdims=True)


def mean_colour(t: Trim, width: int = 1024) -> np.ndarray:
    """The band's average sRGB colour (what it reads as from a distance)."""
    return draw_band(t, width).colour.reshape(-1, 3).mean(axis=0)
