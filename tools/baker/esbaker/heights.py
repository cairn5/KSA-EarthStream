"""The height layer's ground stack, float32 resampling, coverage and page assembly (design 09, section 3).

A page texel's height is a pure function of its face-grid position and level: the ground stack holds the fused
land height `hl`, the water height `hw` (synthetic depths) and the water fraction `wf` on power-of-two cells
(1 m .. 1024 m, UTM 14N), each level the 2 x 2 area average of the one below (waterclass.downsample2). A texel
takes the cell size of its level, taps the three fields, and is re-carved (water < 0.5 land): so the shoreline
does not drift with level and nothing lands in the open band (-0.3, +0.15) m.
"""
from __future__ import annotations

import json
import os
import struct

import numpy as np

from . import cubemap, fields, heightcodec, pack, waterclass
from .datum import Georef
from .pages import GUTTER, PAGE_SIZE, PAYLOAD, Page, texel_size_at_centre_m

GROUND_CRS = "EPSG:26914"                  # NAD83 / UTM 14N, the lidar's own grid
GROUND_SHIFT = "itrf2014_to_nad83_2011"    # same shift as the aerials, so heights and photos line up
GROUND_EPOCH = 2023.0
LEVEL_CELL = {5: 1024, 6: 512, 7: 256, 8: 128, 9: 64, 10: 32, 11: 16, 12: 8, 13: 4, 14: 2, 15: 1}
FINE_CELLS = (1, 2, 4, 8)
COARSE_CELLS = (16, 32, 64, 128, 256, 512, 1024)
M_PER_DEG = 2.0 * np.pi * 6_371_000.0 / 360.0   # the game's sphere
STOCK_HEIGHT_PATH = os.path.join("Content", "Core", "Textures", "Earth_Height.ktx2")
STOCK_MIN_M, STOCK_MAX_M = -10930.0, 8631.0     # Astronomicals.xml Earth_Height Minimum / Maximum


def ground_georef() -> Georef:
    return Georef(GROUND_CRS, GROUND_SHIFT, GROUND_EPOCH)


def sub_for_level(level: int) -> int:
    return 1 if level >= 15 else 2


# ---- float32 resampling ------------------------------------------------------------------------

def _catmull_weights(t):
    t2, t3 = t * t, t * t * t
    return (-0.5 * t3 + t2 - 0.5 * t, 1.5 * t3 - 2.5 * t2 + 1.0, -1.5 * t3 + 2.0 * t2 + 0.5 * t, 0.5 * t3 - 0.5 * t2)


def resample_f32(arr, col, row, kernel: str = "catmull") -> np.ndarray:
    """Tap a 2-D float array at continuous pixel coordinates (centres at integers; indices clamp at the edges).

    Unlike the colour path (resample.reproject: float16 mips, output clipped to [0, 4 alpha]) this keeps float32
    and any sign. NaN cells are nodata: where every tap of the 4 x 4 cubic window is valid the result is the
    Catmull-Rom value, otherwise the bilinear mean of the valid central taps (positive weights only), so a cubic
    kernel never rings across a nodata edge. NaN where no central tap is valid.
    """
    col = np.asarray(col, np.float64)
    row = np.asarray(row, np.float64)
    shape = col.shape
    col, row = col.ravel(), row.ravel()
    H, W = arr.shape
    c0 = np.floor(col)
    r0 = np.floor(row)
    fx, fy = col - c0, row - r0
    c0 = c0.astype(np.int64)
    r0 = r0.astype(np.int64)
    if kernel == "bilinear":
        offs, wx, wy = (0, 1), (1.0 - fx, fx), (1.0 - fy, fy)
    elif kernel == "catmull":
        offs, wx, wy = (-1, 0, 1, 2), _catmull_weights(fx), _catmull_weights(fy)
    else:
        raise ValueError(kernel)
    num = np.zeros(col.shape, np.float64)
    all_ok = np.ones(col.shape, bool)
    bnum = np.zeros(col.shape, np.float64)
    bden = np.zeros(col.shape, np.float64)
    bl = ((1.0 - fx, fx), (1.0 - fy, fy))
    for j, oy in enumerate(offs):
        ri = np.clip(r0 + oy, 0, H - 1)
        for i, ox in enumerate(offs):
            ci = np.clip(c0 + ox, 0, W - 1)
            v = np.asarray(arr[ri, ci], np.float64)
            ok = np.isfinite(v)
            all_ok &= ok
            num += np.where(ok, wy[j] * wx[i] * v, 0.0)
            if 0 <= oy <= 1 and 0 <= ox <= 1:
                wb = bl[1][oy] * bl[0][ox]
                bnum += np.where(ok, wb * v, 0.0)
                bden += np.where(ok, wb, 0.0)
    with np.errstate(divide="ignore", invalid="ignore"):
        fallback = np.where(bden > 1e-9, bnum / bden, np.nan)
    return np.where(all_ok, num, fallback).astype(np.float32).reshape(shape)


# ---- deterministic dither ----------------------------------------------------------------------

def hash01(face: int, level: int, gx, gy) -> np.ndarray:
    """A value in [0, 1) that is a pure function of (face, level, face-grid texel x, y)."""
    x = np.asarray(gx, np.int64).view(np.uint64)
    y = np.asarray(gy, np.int64).view(np.uint64)
    with np.errstate(over="ignore"):
        h = x * np.uint64(0x9E3779B97F4A7C15) ^ y * np.uint64(0xC2B2AE3D27D4EB4F) ^ np.uint64((face << 8) | level) * np.uint64(0x165667B19E3779F9)
        h ^= h >> np.uint64(33)
        h *= np.uint64(0xFF51AFD7ED558CCD)
        h ^= h >> np.uint64(33)
        h *= np.uint64(0xC4CEB9FE1A85EC53)
        h ^= h >> np.uint64(33)
    return (h >> np.uint64(11)).astype(np.float64) / float(1 << 53)


# ---- the ground stack ----------------------------------------------------------------------------

class GroundStack:
    """Memory-mapped ground pyramid under `root` (stack.json plus <grid>_c<cell>_<hl|hw|wf>.npy).

    grid "coarse": whole region, cells 16..1024 m; grid "fine": the lidar box, cells 1, 2, 4, 8 m. `wf` is uint8
    (0..255 = 0..1). Both grids are anchored on whole multiples of 1024 m (x0 left, y0 top, y decreasing).
    """

    def __init__(self, root: str):
        self.root = root
        with open(os.path.join(root, "stack.json"), encoding="utf-8") as f:
            self.meta = json.load(f)
        self._arrays = {}

    def array(self, grid: str, cell: int, name: str):
        k = (grid, cell, name)
        if k not in self._arrays:
            self._arrays[k] = np.load(os.path.join(self.root, f"{grid}_c{cell}_{name}.npy"), mmap_mode="r")
        return self._arrays[k]

    def _tap(self, grid: str, cell: int, x, y):
        g = self.meta[grid]
        col = (x - g["x0"]) / cell - 0.5
        row = (g["y0"] - y) / cell - 0.5
        wf = self.array(grid, cell, "wf")
        return (resample_f32(self.array(grid, cell, "hl"), col, row), resample_f32(self.array(grid, cell, "hw"), col, row),
                resample_f32(wf, col, row, "bilinear") / np.float32(255.0), col, row, wf.shape)

    def sample(self, cell: int, x, y):
        """(hl, hw, wf) at ground x, y (UTM 14N metres), 1-D arrays. Cells below 16 m use the fine grid where the
        point lies inside it (2 cells in from its edge), and the 16 m grid elsewhere."""
        x = np.asarray(x, np.float64)
        y = np.asarray(y, np.float64)
        if cell >= 16:
            return self._tap("coarse", cell, x, y)[:3]
        hl = np.empty(x.shape, np.float32)
        hw = np.empty(x.shape, np.float32)
        wf = np.empty(x.shape, np.float32)
        g = self.meta["fine"]
        col = (x - g["x0"]) / cell - 0.5
        row = (g["y0"] - y) / cell - 0.5
        h_, w_ = g["shape"][0] // cell, g["shape"][1] // cell
        inside = (col >= 2) & (col <= w_ - 3) & (row >= 2) & (row <= h_ - 3)
        for sel, grid, c in ((inside, "fine", cell), (~inside, "coarse", 16)):
            if sel.any():
                a, b, w = self._tap(grid, c, x[sel], y[sel])[:3]
                hl[sel], hw[sel], wf[sel] = a, b, w
        return hl, hw, wf


class StockHeights:
    """The game's Earth_Height.ktx2 (R16_UNORM, 4096 x 4096 x 6 faces, not supercompressed), level 0, read offline."""

    def __init__(self, game_dir: str = r"C:\Program Files\Ahwoo\Games\Kitten Space Agency"):
        path = os.path.join(game_dir, STOCK_HEIGHT_PATH)
        with open(path, "rb") as f:
            head = f.read(48)
            vk, _, w, h, _, _, faces, _, sc = struct.unpack("<9I", head[12:48])
            if vk != 70 or sc != 0 or faces != 6 or (w, h) != (4096, 4096):
                raise ValueError(f"{path}: not the expected R16_UNORM cube, got vk={vk} sc={sc} {w}x{h} faces={faces}")
            f.seek(80)                                  # level index entry 0: byteOffset of the 4096 x 4096 level
            offset = struct.unpack("<Q", f.read(8))[0]
        self.data = np.memmap(path, dtype="<u2", mode="r", offset=offset, shape=(6, 4096, 4096))

    def metres(self, lat, lon) -> np.ndarray:
        lat = np.asarray(lat, np.float64)
        face, u, v = cubemap.latlon_to_face_uv(lat, lon)
        out = np.empty(lat.shape, np.float64)
        for f in np.unique(face):
            m = face == f
            val = resample_f32(self.data[int(f)], u[m] * 4096.0 - 0.5, v[m] * 4096.0 - 0.5, "bilinear")
            out[m] = val.astype(np.float64)
        return STOCK_MIN_M + out / 65535.0 * (STOCK_MAX_M - STOCK_MIN_M)


# ---- coverage ---------------------------------------------------------------------------------------

class CoveragePlan:
    """Coverage as a pure function of ground position (design 3.3): 1 inside; over land it ramps to 0 across the
    outer `ramp_m` of the region's north, south and west sides (bent by ground noise); offshore it is 1 out to
    `sea_full_m` from the real coast and from stock false land, then ramps to 0 over `sea_ramp_m` (the sea field,
    built by heightbuild from the water class and the stock height map). The east side is open Gulf: a short taper."""

    def __init__(self, cfg: dict, sea_field: "fields.GroundField | None", georef: Georef | None = None):
        r = cfg["region"]
        self.lat0, self.lat1, self.lon0, self.lon1 = r["lat_min"], r["lat_max"], r["lon_min"], r["lon_max"]
        c = cfg["coverage"]
        self.ramp_m = float(c["land_ramp_m"])
        self.noise_m = float(c["edge_noise_m"])
        self.waves = list(c["noise_wavelengths_m"])
        self.east_m = float(c.get("east_taper_m", 3000.0))
        self.sea = sea_field

    def at(self, lat, lon, x, y, level: int) -> np.ndarray:
        lat = np.asarray(lat, np.float64)
        lon = np.asarray(lon, np.float64)
        cosl = np.cos(np.radians(lat))
        d = np.minimum(np.minimum((lat - self.lat0) * M_PER_DEG, (self.lat1 - lat) * M_PER_DEG),
                       (lon - self.lon0) * M_PER_DEG * cosl)
        texel = texel_size_at_centre_m(level)
        n = fields.ground_noise(x, y, self.waves, seed=7, gain=0.6, texel_m=texel)
        d_eff = d + self.noise_m * n * fields.smoothstep(0.0, self.noise_m, d)
        cov = fields.smoothstep(0.0, self.ramp_m, d_eff)
        cov *= fields.smoothstep(0.0, self.east_m, (self.lon1 - lon) * M_PER_DEG * cosl)
        if self.sea is not None:
            cov *= np.clip(self.sea.sample_xy(x, y)[..., 0], 0.0, 1.0)
        return cov


# ---- pages --------------------------------------------------------------------------------------------

def page_positions(page: Page, sub: int):
    """(lat, lon) of sub x sub sample points in every texel of a page, gutters included, shape (256 sub, 256 sub).

    The coordinates come from the face-grid texel index alone, so a gutter texel and the neighbouring page's payload
    texel at the same place get the very same float64 values.
    """
    n = PAGE_SIZE * sub
    k = (np.arange(n, dtype=np.float64) + 0.5) / sub
    scale = float(PAYLOAD * (1 << page.level))
    u = (page.x * PAYLOAD - GUTTER + k) / scale
    v = (page.y * PAYLOAD - GUTTER + k) / scale
    uu, vv = np.meshgrid(u, v)
    return cubemap.face_uv_to_latlon(page.face, uu, vv)


def _mean_sub(a: np.ndarray, sub: int) -> np.ndarray:
    if sub == 1:
        return a
    n = PAGE_SIZE
    return a.reshape(n, sub, n, sub).mean(axis=(1, 3))


class HeightPageMaker:
    def __init__(self, stack: GroundStack, plan: CoveragePlan, georef: Georef | None = None):
        self.stack = stack
        self.plan = plan
        self.georef = georef or ground_georef()

    def fields(self, page: Page):
        """(height m float32 (256, 256), coverage float64 (256, 256)) of a page, or None when coverage is 0 throughout."""
        sub = sub_for_level(page.level)
        lat, lon = page_positions(page, sub)
        lon_f, lat_f = lon.ravel(), lat.ravel()
        x, y = self.georef.forward(lon_f, lat_f)
        cov = _mean_sub(self.plan.at(lat_f, lon_f, x, y, page.level).reshape(lat.shape), sub)
        if not (cov > 0).any():
            return None
        hl, hw, wf = self.stack.sample(LEVEL_CELL[page.level], x, y)
        n = PAGE_SIZE * sub
        hl, hw, wf = (_mean_sub(a.reshape(n, n), sub) for a in (hl, hw, wf))
        return waterclass.recarve(hl, hw, wf), cov

    def rgba(self, page: Page):
        res = self.fields(page)
        if res is None:
            return None
        h, cov = res
        idx = np.arange(PAGE_SIZE, dtype=np.int64)
        gx = page.x * PAYLOAD - GUTTER + idx[None, :]
        gy = page.y * PAYLOAD - GUTTER + idx[:, None]
        u = hash01(page.face, page.level, np.broadcast_to(gx, h.shape), np.broadcast_to(gy, h.shape))
        out = heightcodec.encode(h, cov, u)
        if not (heightcodec.words(out) >> np.uint32(22)).any():
            return None
        return out


# ---- reading baked pages ---------------------------------------------------------------------------------

class PyramidReader:
    """Random access to a baked height layer: `root/f<face>/L<level>.pack`."""

    def __init__(self, root: str):
        self.root = root
        self._packs, self._cache = {}, {}

    def _pack(self, face, level):
        k = (face, level)
        if k not in self._packs:
            p = os.path.join(self.root, f"f{face}", f"L{level}.pack")
            self._packs[k] = pack.PackReader(p) if os.path.exists(p) else None
        return self._packs[k]

    def has(self, face, level, x, y) -> bool:
        pr = self._pack(face, level)
        return pr is not None and Page(face, level, x, y).key in pr.by_key

    def page(self, face, level, x, y):
        k = (face, level, x, y)
        if k not in self._cache:
            pr = self._pack(face, level)
            key = Page(face, level, x, y).key
            if len(self._cache) > 4000:
                self._cache.clear()
            self._cache[k] = pr.page(key) if pr is not None and key in pr.by_key else None
        return self._cache[k]

    def keys(self, level):
        out = []
        for face in range(6):
            pr = self._pack(face, level)
            if pr is not None:
                out.extend(Page.from_key(e.key) for e in pr.entries)
        return out

    def close(self):
        for p in self._packs.values():
            if p is not None:
                p.close()

    def sample(self, face: int, level: int, gx, gy):
        """Coverage-premultiplied bilinear tap at face-grid texel coordinates (texel i spans [i, i+1)). Returns
        (height m, coverage 0..1), NaN height where the pages are absent or coverage is 0."""
        gx = np.asarray(gx, np.float64)
        gy = np.asarray(gy, np.float64)
        h_out = np.full(gx.shape, np.nan)
        c_out = np.zeros(gx.shape)
        px = np.floor(gx / PAYLOAD).astype(np.int64)
        py = np.floor(gy / PAYLOAD).astype(np.int64)
        for ux, uy in {(int(a), int(b)) for a, b in zip(px.ravel(), py.ravel())}:
            m = (px == ux) & (py == uy)
            page = self.page(face, level, ux, uy)
            if page is None:
                continue
            h, cov = heightcodec.decode(page)
            cov = cov / float(heightcodec.COV_MAX)
            col = gx[m] - ux * PAYLOAD - 0.5 + GUTTER
            row = gy[m] - uy * PAYLOAD - 0.5 + GUTTER
            c0, r0 = np.floor(col).astype(int), np.floor(row).astype(int)
            fx, fy = col - c0, row - r0
            num = den = 0.0
            for dy in (0, 1):
                for dx in (0, 1):
                    w = (fx if dx else 1 - fx) * (fy if dy else 1 - fy)
                    cc = np.clip(cov[r0 + dy, c0 + dx], 0, None)
                    num = num + w * cc * h[r0 + dy, c0 + dx]
                    den = den + w * cc
            with np.errstate(divide="ignore", invalid="ignore"):
                h_out[m] = np.where(den > 0, num / den, np.nan)
            c_out[m] = den
        return h_out, c_out

    def height_at_latlon(self, level: int, lat, lon):
        face, u, v = cubemap.latlon_to_face_uv(lat, lon)
        n = float(PAYLOAD * (1 << level))
        out_h = np.full(np.shape(lat), np.nan)
        out_c = np.zeros(np.shape(lat))
        for f in np.unique(face):
            m = face == f
            h, c = self.sample(int(f), level, u[m] * n, v[m] * n)
            out_h[m], out_c[m] = h, c
        return out_h, out_c
