"""The Starbase site atlas: one material for every building (research 06 §5.3, M7b).

Layout of the diffuse (WIDTH x HEIGHT texels; V grows down the image, as glTF and the game's loader keep it):

    rows    0 ..  767   16 wall trims (trims.TRIMS), BAND_PX (48) rows each, full width; U repeats
    rows  768 ..  831   palette: CELL_PX x CELL_PX cells of one flat colour (roof colour of small or distant roofs)
    rows  832 .. 2047   roof crops from the orthophoto, packed in shelves, each with a GUTTER of its own edge colour

The normal map and the AoRoughMetal map share the layout at half resolution (they carry no photo detail). Every
region boundary sits on a multiple of 8 texels (trim bands on 16), so a plain 2x2 box mip chain keeps regions apart for the first 3
levels; beyond that the gutters take the blending.
"""

from __future__ import annotations

import math
from dataclasses import dataclass, field

import numpy as np

from . import trims as T

WIDTH = 4096
HEIGHT = 2048
AUX_DIVISOR = 2                       # normal and AoRoughMetal are WIDTH/2 x HEIGHT/2
TRIM_ROWS = T.BAND_PX * len(T.TRIMS)  # 768
PALETTE_ROW0 = TRIM_ROWS
CELL_PX = 8
PALETTE_ROWS = 64
ROOF_ROW0 = PALETTE_ROW0 + PALETTE_ROWS
GUTTER = 8
ALIGN = 8
WALL_METRES_PER_U = WIDTH * T.STOREY_M / T.BAND_PX     # 256 m of wall per U at 4096 px

# Source layout (tools/buildings uvlayout and tools/roofs trim_mesh): V bands and metres per U.
SRC_BANDS = {"industrial_wall": (0.0, 0.125), "residential_wall": (0.125, 0.25), "tank_skin": (0.25, 0.375),
             "concrete": (0.375, 0.5), "roof": (0.5, 1.0)}
SRC_WALL_U_M = 24.0
SRC_ROOF_U_M = 16.0


def src_band_of(v: np.ndarray) -> np.ndarray:
    """Index into SRC_BANDS order for source V values."""
    edges = np.array([0.125, 0.25, 0.375, 0.5])
    return np.searchsorted(edges, np.asarray(v), side="right")


SRC_BAND_NAMES = list(SRC_BANDS)


def trim_v(trim_index: int, t: np.ndarray) -> np.ndarray:
    """V in the atlas for trim `trim_index` at storey fraction t (0 = ceiling, 1 = floor), half a texel inside."""
    row0 = trim_index * T.BAND_PX
    return (row0 + 0.5 + np.clip(t, 0, 1) * (T.BAND_PX - 1)) / HEIGHT


def trim_mid_v(trim_index: int) -> float:
    return float(trim_v(trim_index, np.array(0.5)))


# ---------------------------------------------------------------- palette

@dataclass
class Palette:
    cells: list = field(default_factory=list)   # [(rgb sRGB 0..1, rough, metal)]

    @property
    def per_row(self) -> int:
        return WIDTH // CELL_PX

    @property
    def capacity(self) -> int:
        return self.per_row * (PALETTE_ROWS // CELL_PX)

    def add(self, rgb, rough: float, metal: float) -> int:
        if len(self.cells) >= self.capacity:
            raise ValueError("palette full")
        self.cells.append((tuple(float(c) for c in rgb), float(rough), float(metal)))
        return len(self.cells) - 1

    def cell_px(self, i: int) -> tuple[int, int]:
        """Top-left texel (x, y) of cell i."""
        return (i % self.per_row) * CELL_PX, PALETTE_ROW0 + (i // self.per_row) * CELL_PX

    def uv(self, i: int) -> tuple[float, float]:
        x, y = self.cell_px(i)
        return (x + CELL_PX / 2) / WIDTH, (y + CELL_PX / 2) / HEIGHT


# ---------------------------------------------------------------- roof region packing

@dataclass
class Slot:
    key: str
    w: int          # content texels
    h: int
    x: int = -1     # content top-left in the atlas (gutter outside)
    y: int = -1

    @property
    def outer(self) -> tuple[int, int]:
        return _align(self.w + 2 * GUTTER), _align(self.h + 2 * GUTTER)


def _align(n: int) -> int:
    return int(math.ceil(n / ALIGN)) * ALIGN


def pack_shelves(slots: list[Slot], width: int = WIDTH, row0: int = ROOF_ROW0, row1: int = HEIGHT) -> bool:
    """Place slots in shelves (tallest first). Returns False when they do not fit; positions are then partial."""
    order = sorted(slots, key=lambda s: (-s.outer[1], -s.outer[0], s.key))
    x, y, shelf_h = 0, row0, 0
    for s in order:
        ow, oh = s.outer
        if ow > width:
            return False
        if x + ow > width:
            y += shelf_h
            x, shelf_h = 0, 0
        if y + oh > row1:
            return False
        s.x, s.y = x + GUTTER, y + GUTTER
        x += ow
        shelf_h = max(shelf_h, oh)
    return True


def pack_skyline(slots: list[Slot], width: int = WIDTH, row0: int = ROOF_ROW0, row1: int = HEIGHT) -> bool:
    """Bottom-left skyline packing (tallest first): each slot goes where the skyline under it is lowest, then
    leftmost. All widths are multiples of ALIGN, so the skyline is kept per ALIGN-wide column."""
    cols = width // ALIGN
    sky = np.full(cols, row0, dtype=np.int64)
    order = sorted(slots, key=lambda s: (-s.outer[1], -s.outer[0], s.key))
    for s in order:
        ow, oh = s.outer
        n = ow // ALIGN
        if n > cols:
            return False
        # Max of the skyline over every window of n columns.
        windows = np.lib.stride_tricks.sliding_window_view(sky, n).max(axis=1)
        best = int(np.argmin(windows))          # lowest top, leftmost on ties
        top = int(windows[best])
        if top + oh > row1:
            return False
        s.x, s.y = best * ALIGN + GUTTER, top + GUTTER
        sky[best:best + n] = top + oh
    return True


# ---------------------------------------------------------------- image assembly

def srgb_to_linear(c: np.ndarray) -> np.ndarray:
    c = np.asarray(c, dtype=np.float32)
    return np.where(c <= 0.04045, c / 12.92, ((c + 0.055) / 1.055) ** 2.4)


def linear_to_srgb(c: np.ndarray) -> np.ndarray:
    c = np.clip(np.asarray(c, dtype=np.float32), 0, 1)
    return np.where(c <= 0.0031308, c * 12.92, 1.055 * np.power(c, 1 / 2.4) - 0.055)


@dataclass
class AtlasImages:
    diffuse: np.ndarray     # (HEIGHT, WIDTH, 3) sRGB 0..1 float32
    normal: np.ndarray      # (HEIGHT, WIDTH, 3) tangent-space -1..1 (full res; reduced when written)
    orm: np.ndarray         # (HEIGHT, WIDTH, 3) AO, roughness, metallic 0..1

    @classmethod
    def blank(cls) -> "AtlasImages":
        d = np.full((HEIGHT, WIDTH, 3), 0.5, np.float32)
        n = np.zeros((HEIGHT, WIDTH, 3), np.float32)
        n[..., 2] = 1
        o = np.zeros((HEIGHT, WIDTH, 3), np.float32)
        o[..., 0] = 1
        o[..., 1] = 0.8
        return cls(d, n, o)


def draw_trims(img: AtlasImages):
    mpp = T.STOREY_M / T.BAND_PX
    for k, t in enumerate(T.TRIMS):
        band = T.draw_band(t, WIDTH)
        rows = slice(k * T.BAND_PX, (k + 1) * T.BAND_PX)
        img.diffuse[rows] = band.colour
        img.normal[rows] = T.height_to_normal(band.height, mpp)
        img.orm[rows, :, 0] = band.ao
        img.orm[rows, :, 1] = band.rough
        img.orm[rows, :, 2] = band.metal


def draw_palette(img: AtlasImages, palette: Palette):
    for i, (rgb, rough, metal) in enumerate(palette.cells):
        x, y = palette.cell_px(i)
        img.diffuse[y:y + CELL_PX, x:x + CELL_PX] = rgb
        img.orm[y:y + CELL_PX, x:x + CELL_PX] = (1.0, rough, metal)


def place_crop(img: AtlasImages, slot: Slot, rgb: np.ndarray, valid: np.ndarray, fill_rgb, rough: float,
               metal: float):
    """Write a crop's pixels (rows x cols) at its slot, invalid pixels and the gutter from the nearest valid one."""
    h, w = rgb.shape[:2]
    if (w, h) != (slot.w, slot.h):
        raise ValueError(f"{slot.key}: crop is {w}x{h}, slot {slot.w}x{slot.h}")
    out = np.empty((h + 2 * GUTTER, w + 2 * GUTTER, 3), np.float32)
    ok = np.pad(valid, GUTTER, mode="constant", constant_values=False)
    out[GUTTER:GUTTER + h, GUTTER:GUTTER + w] = rgb
    out = _fill_from_nearest(out, ok, np.asarray(fill_rgb, np.float32))
    ow, oh = slot.outer
    x0, y0 = slot.x - GUTTER, slot.y - GUTTER
    # Outer box is aligned up; extend the last row/column into the alignment padding.
    full = np.empty((oh, ow, 3), np.float32)
    full[:out.shape[0], :out.shape[1]] = out
    full[out.shape[0]:, :out.shape[1]] = out[-1:]
    full[:, out.shape[1]:] = full[:, out.shape[1] - 1:out.shape[1]]
    img.diffuse[y0:y0 + oh, x0:x0 + ow] = full
    img.normal[y0:y0 + oh, x0:x0 + ow] = (0.0, 0.0, 1.0)
    img.orm[y0:y0 + oh, x0:x0 + ow] = (1.0, rough, metal)


def _fill_from_nearest(rgb: np.ndarray, ok: np.ndarray, fallback: np.ndarray) -> np.ndarray:
    """Every pixel where ok is False takes the colour of the nearest ok pixel (fallback if there is none)."""
    if ok.all():
        return rgb
    if not ok.any():
        rgb[:] = fallback
        return rgb
    from scipy.ndimage import distance_transform_edt
    _, (iy, ix) = distance_transform_edt(~ok, return_indices=True)
    return rgb[iy, ix]


# ---------------------------------------------------------------- mips and encoding

def box_down(a: np.ndarray) -> np.ndarray:
    h, w = a.shape[:2]
    if h == 1 and w == 1:
        return a
    h2, w2 = max(1, h // 2), max(1, w // 2)
    if h == 1:
        return 0.5 * (a[:, 0:2 * w2:2] + a[:, 1:2 * w2:2])
    if w == 1:
        return 0.5 * (a[0:2 * h2:2] + a[1:2 * h2:2])
    return 0.25 * (a[0:2 * h2:2, 0:2 * w2:2] + a[1:2 * h2:2, 0:2 * w2:2] + a[0:2 * h2:2, 1:2 * w2:2]
                   + a[1:2 * h2:2, 1:2 * w2:2])


def mip_chain(level0: np.ndarray, kind: str) -> list[np.ndarray]:
    """uint8 RGBA levels down to 1x1. kind: 'srgb' (averaged in linear light), 'normal' (renormalised), 'linear'."""
    levels = []
    if kind == "srgb":
        cur = srgb_to_linear(level0)
    else:
        cur = level0.astype(np.float32)
    while True:
        if kind == "srgb":
            enc = linear_to_srgb(cur)
        elif kind == "normal":
            n = cur / np.maximum(np.linalg.norm(cur, axis=-1, keepdims=True), 1e-6)
            enc = n * 0.5 + 0.5
        else:
            enc = cur
        rgba = np.empty(enc.shape[:2] + (4,), np.uint8)
        rgba[..., :3] = np.clip(np.round(enc * 255), 0, 255).astype(np.uint8)
        rgba[..., 3] = 255
        levels.append(rgba)
        if cur.shape[0] == 1 and cur.shape[1] == 1:
            break
        cur = box_down(cur)
    return levels


def reduce(a: np.ndarray, divisor: int) -> np.ndarray:
    out = a.astype(np.float32)
    while divisor > 1:
        out = box_down(out)
        divisor //= 2
    return out
