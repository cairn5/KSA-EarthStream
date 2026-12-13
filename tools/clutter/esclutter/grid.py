"""The mask texel grid: format.md's face-uv payload grid at one level, without gutters.

Texel (i, j) of a mask with origin (x0, y0) on face f at level L is centred at

    u = (x0 + i + 0.5) / N,  v = (y0 + j + 0.5) / N,  N = 240 * 2^L,

which is exactly payload texel (x0 + i) mod 240 of page (x0 + i) // 240 (and likewise for v),
so a mask texel and the albedo page texel at the same level cover the same ground.
"""
from __future__ import annotations

import glob
import os
import re
from dataclasses import dataclass

import numpy as np

from esbaker import cubemap
from esbaker.pages import GUTTER, PAYLOAD, split_key
from esbaker.pack import PackReader

CONTROL_STRIDE = 8  # mask texels between exact control points of a texel -> source-pixel mapping


@dataclass(frozen=True)
class Grid:
    face: int
    level: int
    x0: int
    y0: int
    width: int
    height: int

    @property
    def n(self) -> int:
        """Texels along a whole face edge at this level."""
        return PAYLOAD << self.level

    def uv(self, i, j):
        """u, v of continuous texel coordinates (centres at integers)."""
        n = float(self.n)
        return (self.x0 + np.asarray(i, np.float64) + 0.5) / n, (self.y0 + np.asarray(j, np.float64) + 0.5) / n

    def latlon(self, i, j):
        u, v = self.uv(i, j)
        return cubemap.face_uv_to_latlon(self.face, u, v)

    def crop(self, i0: int, j0: int, i1: int, j1: int) -> "Grid":
        """Sub-grid of texels [i0, i1) x [j0, j1)."""
        return Grid(self.face, self.level, int(self.x0 + i0), int(self.y0 + j0), int(i1 - i0), int(j1 - j0))


def pack_paths(layer_dir: str, level: int) -> dict[int, str]:
    """face -> pack path for every f<face>/L<level>.pack present."""
    out = {}
    for p in glob.glob(os.path.join(layer_dir, "f*", f"L{level}.pack")):
        m = re.search(r"[\\/]f(\d)[\\/]", p)
        if m:
            out[int(m[1])] = p
    return out


def coverage_from_pack(pack_path: str, level: int, face: int):
    """Imagery coverage (albedo alpha, 0..1) on the payload grid of every page of one pack.

    Returns (Grid spanning the pages present, float32 alpha array (height, width)). Missing pages
    inside the span are 0.
    """
    with PackReader(pack_path) as pr:
        keys = [k for k in pr.keys() if split_key(k)[1] == level and split_key(k)[0] == face]
        if not keys:
            raise ValueError(f"{pack_path}: no pages at level {level} on face {face}")
        xs = [split_key(k)[3] for k in keys]
        ys = [split_key(k)[2] for k in keys]
        px0, px1, py0, py1 = min(xs), max(xs) + 1, min(ys), max(ys) + 1
        grid = Grid(face, level, px0 * PAYLOAD, py0 * PAYLOAD, (px1 - px0) * PAYLOAD, (py1 - py0) * PAYLOAD)
        alpha = np.zeros((grid.height, grid.width), np.float32)
        g = GUTTER
        for k in keys:
            _, _, y, x = split_key(k)
            page = pr.page(k)
            a = page[g:g + PAYLOAD, g:g + PAYLOAD, 3].astype(np.float32) / 255.0
            r0, c0 = (y - py0) * PAYLOAD, (x - px0) * PAYLOAD
            alpha[r0:r0 + PAYLOAD, c0:c0 + PAYLOAD] = a
    return grid, alpha


def crop_to_content(grid: Grid, arrays: list[np.ndarray], margin: int = 1):
    """Crop the grid (and same-shaped arrays) to the bounding box of arrays[0] > 0, plus a margin."""
    nz = arrays[0] > 0
    if not nz.any():
        raise ValueError("coverage is empty")
    rows = np.flatnonzero(nz.any(axis=1))
    cols = np.flatnonzero(nz.any(axis=0))
    j0, j1 = max(rows[0] - margin, 0), min(rows[-1] + 1 + margin, grid.height)
    i0, i1 = max(cols[0] - margin, 0), min(cols[-1] + 1 + margin, grid.width)
    return grid.crop(i0, j0, i1, j1), [a[j0:j1, i0:i1] for a in arrays]


def control_positions(count: int, start: float = 0.0, stride: int = CONTROL_STRIDE) -> np.ndarray:
    """Continuous texel positions -0.5 + start + stride*m covering [start - 0.5, start + count - 0.5]."""
    m = int(np.ceil(count / stride)) + 1
    return start - 0.5 + stride * np.arange(m, dtype=np.float64)


def interp_control(ctrl: np.ndarray, cy: np.ndarray, cx: np.ndarray, py: np.ndarray, px: np.ndarray) -> np.ndarray:
    """Bilinear interpolation of a control-grid field ctrl[cy, cx] at positions (py rows) x (px cols)."""
    gy = (py - cy[0]) / (cy[1] - cy[0])
    gx = (px - cx[0]) / (cx[1] - cx[0])
    iy = np.clip(np.floor(gy).astype(np.int64), 0, len(cy) - 2)
    ix = np.clip(np.floor(gx).astype(np.int64), 0, len(cx) - 2)
    fy = (gy - iy)[:, None]
    fx = (gx - ix)[None, :]
    a00 = ctrl[iy][:, ix]
    a01 = ctrl[iy][:, ix + 1]
    a10 = ctrl[iy + 1][:, ix]
    a11 = ctrl[iy + 1][:, ix + 1]
    return (a00 * (1 - fx) + a01 * fx) * (1 - fy) + (a10 * (1 - fx) + a11 * fx) * fy
