"""Reprojecting a source onto one page: texel grid -> source pixels -> filtered RGBA.

Filtering rule (per page, per source):
  f = size of one output texel measured in source mip-0 pixels (largest axis, from the
      Jacobian of the page -> source mapping).
  f <= 1   upsampling: one Catmull-Rom (or bilinear) tap per texel on mip 0.
  f  > 1   downsampling: S x S sub-samples per texel (S = min(ceil(f), max_sub)) with
           bilinear taps on the mip level m whose pixel spacing makes the sub-sample spacing
           <= 1 mip pixel, then the S x S results are averaged. That is a box over the texel
           footprint convolved with a 1-pixel tent at a resolution at most 2x coarser than
           needed: alias-free, and slightly soft rather than sharp-and-shimmering.
All arithmetic is on premultiplied linear RGBA, so coverage (alpha) is filtered correctly.
"""
from __future__ import annotations

import math

import numpy as np

from . import cubemap
from .pages import PAGE_SIZE, Page, texel_centre_uv

CONTROL_STRIDE = 4  # texels between exact control points of the page -> source mapping


def control_grid(page: Page):
    """Lat/lon at texel-grid positions -0.5, 3.5, ... 255.5 (texel corners, every 4th)."""
    n = PAGE_SIZE // CONTROL_STRIDE + 1
    k = np.arange(n) * CONTROL_STRIDE - 0.5  # continuous image coordinate, centres at integers
    return k, _image_coords_to_latlon(page, k)


def _image_coords_to_latlon(page: Page, k):
    from .pages import GUTTER, PAYLOAD
    scale = 1.0 / (PAYLOAD * (1 << page.level))
    t = page.x / (1 << page.level) + (k + 0.5 - GUTTER) * scale
    s = page.y / (1 << page.level) + (k + 0.5 - GUTTER) * scale
    uu, vv = np.meshgrid(t, s)
    return cubemap.face_uv_to_latlon(page.face, uu, vv)


class PageMapping:
    """Source mip-0 pixel coordinates over a page, from an exact control grid.

    Bilinear interpolation between control points every 4 texels; tests bound the error
    well below 1e-3 output texel at every level we bake.
    """

    def __init__(self, page: Page, src):
        self.page = page
        k, (lat, lon) = control_grid(page)
        self.k = k
        self.col, self.row = src.lonlat_to_pixel(lon, lat)
        self.col = np.asarray(self.col, np.float64).reshape(lat.shape)
        self.row = np.asarray(self.row, np.float64).reshape(lat.shape)

    def footprint(self) -> float:
        """Max source mip-0 pixels spanned by one output texel along either page axis."""
        dc_x = np.diff(self.col, axis=1) / CONTROL_STRIDE
        dr_x = np.diff(self.row, axis=1) / CONTROL_STRIDE
        dc_y = np.diff(self.col, axis=0) / CONTROL_STRIDE
        dr_y = np.diff(self.row, axis=0) / CONTROL_STRIDE
        return float(max(np.hypot(dc_x, dr_x).max(), np.hypot(dc_y, dr_y).max()))

    def sample_points(self, sub: int, rows: slice | None = None):
        """(col, row) source coordinates of sub x sub points per texel. Shape (H*sub, 256*sub)."""
        n = PAGE_SIZE * sub
        pos = (np.arange(n, dtype=np.float64) + 0.5) / sub - 0.5   # image coordinate of each point
        g = (pos - self.k[0]) / CONTROL_STRIDE                     # fractional control index
        i0 = np.clip(np.floor(g).astype(np.int64), 0, len(self.k) - 2)
        f = g - i0
        ry = slice(None) if rows is None else rows
        iy, fy = i0[ry], f[ry]
        ix, fx = i0, f

        def interp(a):
            a00 = a[iy][:, ix]
            a01 = a[iy][:, ix + 1]
            a10 = a[iy + 1][:, ix]
            a11 = a[iy + 1][:, ix + 1]
            fxx = fx[None, :]
            fyy = fy[:, None]
            return (a00 * (1 - fxx) + a01 * fxx) * (1 - fyy) + (a10 * (1 - fxx) + a11 * fxx) * fyy

        return interp(self.col), interp(self.row)


def choose_filter(footprint: float, max_sub: int):
    """-> (sub, mip, kernel). See the module docstring."""
    if footprint <= 1.0:
        return 1, 0, "cubic"
    sub = min(max_sub, int(math.ceil(footprint - 1e-9)))
    spacing = footprint / sub
    mip = max(0, int(math.ceil(math.log2(spacing) - 1e-9))) if spacing > 1.0 else 0
    return sub, mip, "linear"


def _catmull_rom(t):
    """Weights for taps at offsets -1, 0, 1, 2 given fractional position t in [0, 1)."""
    t2, t3 = t * t, t * t * t
    return (
        0.5 * (-t3 + 2 * t2 - t),
        0.5 * (3 * t3 - 5 * t2 + 2),
        0.5 * (-3 * t3 + 4 * t2 + t),
        0.5 * (t3 - t2),
    )


def sample(img: np.ndarray, col, row, kernel: str) -> np.ndarray:
    """Sample premultiplied RGBA `img` (h, w, 4) at continuous pixel coords (centres at i+0.5).

    Taps outside `img` are not expected: the caller reads a window with enough margin.
    """
    x = np.asarray(col, np.float64) - 0.5
    y = np.asarray(row, np.float64) - 0.5
    x0 = np.floor(x).astype(np.int64)
    y0 = np.floor(y).astype(np.int64)
    fx = (x - x0).astype(np.float32)[..., None]
    fy = (y - y0).astype(np.float32)[..., None]
    if kernel == "linear":
        a = img[y0, x0] * (1 - fx) + img[y0, x0 + 1] * fx
        b = img[y0 + 1, x0] * (1 - fx) + img[y0 + 1, x0 + 1] * fx
        return a * (1 - fy) + b * fy
    wx = _catmull_rom(fx)
    wy = _catmull_rom(fy)
    out = np.zeros(x.shape + (img.shape[2],), np.float32)
    for j in range(4):
        rowsum = np.zeros_like(out)
        for i in range(4):
            rowsum += img[y0 + j - 1, x0 + i - 1] * wx[i]
        out += rowsum * wy[j]
    return out


ROW_BLOCK = 64  # output texel rows processed at once, to bound worker memory


def reproject(page: Page, src, max_sub: int = 4, mapping: PageMapping | None = None):
    """Premultiplied linear RGBA float32 (256, 256, 4) of `src` on `page`, or None if empty."""
    mp = mapping or PageMapping(page, src)
    fp = mp.footprint()
    sub, mip, kernel = choose_filter(fp, max_sub)
    mip = min(mip, src.mip_count() - 1)  # a page far coarser than the whole source
    scale = 1.0 / (1 << mip)
    margin = 3

    # Window of the chosen mip touched by this page (plus kernel margin).
    c_lo = math.floor(mp.col.min() * scale) - margin
    c_hi = math.ceil(mp.col.max() * scale) + margin
    r_lo = math.floor(mp.row.min() * scale) - margin
    r_hi = math.ceil(mp.row.max() * scale) + margin
    h, w = src.mip_shape(mip)
    if c_hi < 0 or r_hi < 0 or c_lo > w or r_lo > h:
        return None, (sub, mip, kernel, fp)
    win = src.read(mip, r_lo, r_hi, c_lo, c_hi)
    if not np.any(win[..., 3]):
        return None, (sub, mip, kernel, fp)

    out = np.empty((PAGE_SIZE, PAGE_SIZE, 4), np.float32)
    for r0 in range(0, PAGE_SIZE, ROW_BLOCK):
        rows = slice(r0 * sub, (r0 + ROW_BLOCK) * sub)
        col, row = mp.sample_points(sub, rows)
        vals = sample(win, col * scale - c_lo, row * scale - r_lo, kernel)
        if sub > 1:
            hh = vals.shape[0] // sub
            vals = vals.reshape(hh, sub, PAGE_SIZE, sub, 4).mean(axis=(1, 3))
        out[r0:r0 + ROW_BLOCK] = vals
    # Cubic lobes can overshoot: keep premultiplied colour inside [0, alpha], alpha in [0, 1].
    np.clip(out[..., 3], 0.0, 1.0, out=out[..., 3])
    np.clip(out[..., :3], 0.0, None, out=out[..., :3])
    np.minimum(out[..., :3], out[..., 3:4] * _COLOUR_CEIL, out=out[..., :3])
    return out, (sub, mip, kernel, fp)


# Reflectance sources can legitimately exceed 1.0 (bright sand, specular), so the
# premultiplied clamp only stops colour going above alpha times this generous ceiling.
_COLOUR_CEIL = 4.0


def texel_latlon(page: Page):
    """Exact lat/lon of the 256 x 256 texel centres (for masks and checks)."""
    uu, vv = texel_centre_uv(page)
    return cubemap.face_uv_to_latlon(page.face, uu, vv)
