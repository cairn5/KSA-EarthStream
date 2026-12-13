"""Building materials (M7b): KTX2 writer, trims, atlas packing, UV remap, material choice, relief displacement.

Run: D:\\KSAData\\venv\\Scripts\\python.exe -m pytest tools/buildings/tests
"""

from __future__ import annotations

import struct
import sys
from pathlib import Path

import numpy as np
import pytest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from esbuildings import atlas as A  # noqa: E402
from esbuildings import materials as MT  # noqa: E402
from esbuildings import trims as T  # noqa: E402
from esbuildings.geo import TangentFrame  # noqa: E402
from esbuildings.ktx2 import read_ktx2_rgba8, write_ktx2_rgba8  # noqa: E402
from esbuildings.roofortho import (LeanField, LeanSample, RoofCrop, estimate_lean, looks_like_no_roof,  # noqa: E402
                                   oriented_rect)


# ---------------------------------------------------------------- KTX2

def test_ktx2_round_trip_and_header(tmp_path):
    rng = np.random.default_rng(1)
    level0 = rng.integers(0, 256, (16, 32, 3)).astype(np.float32) / 255.0
    levels8 = A.mip_chain(level0, "linear")
    assert all(l.dtype == np.uint8 and l.shape[2] == 4 for l in levels8)
    path = tmp_path / "t.ktx2"
    write_ktx2_rgba8(path, levels8)
    raw = path.read_bytes()
    assert raw[:12] == bytes([0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A])
    vk_format, type_size, w, h, depth, layers, faces, nlevels, scheme = struct.unpack_from("<9I", raw, 12)
    assert (vk_format, type_size, w, h, depth, layers, faces, scheme) == (37, 1, 32, 16, 0, 0, 1, 0)
    assert nlevels == len(levels8) == 6                       # 32x16 .. 1x1
    back = read_ktx2_rgba8(path)
    assert len(back) == len(levels8)
    for a, b in zip(levels8, back):
        assert a.shape == b.shape and np.array_equal(a, b)
    # Level data is 4-byte aligned and inside the file.
    for i in range(nlevels):
        off, length, _ = struct.unpack_from("<3Q", raw, 80 + 24 * i)
        assert off % 4 == 0 and off + length <= len(raw)


def test_mip_chain_sizes_and_normals():
    n = np.zeros((8, 16, 3), np.float32)
    n[..., 0] = np.where(np.arange(16) % 2 == 0, 0.3, -0.3)      # alternating tilt averages out
    n[..., 2] = 1.0
    chain = A.mip_chain(n, "normal")
    assert [c.shape[:2] for c in chain] == [(8, 16), (4, 8), (2, 4), (1, 2), (1, 1)]
    assert np.abs(chain[-1][0, 0, :3].astype(int) - [128, 128, 255]).max() <= 1      # renormalised, flat


# ---------------------------------------------------------------- trims

@pytest.mark.parametrize("trim", T.TRIMS, ids=lambda t: t.key)
def test_trim_band_tiles_and_ranges(trim):
    band = T.draw_band(trim, 512)
    assert band.colour.shape == (T.BAND_PX, 512, 3)
    for a in (band.colour, band.ao, band.rough, band.metal):
        assert np.isfinite(a).all() and a.min() >= 0.0 and a.max() <= 1.0
    # Tanks are metal, walls of houses are not.
    if trim.key.startswith("tank_steel") or trim.key == "airstream":
        assert band.metal.mean() > 0.8
    if trim.key.startswith(("siding", "stucco", "concrete")):
        assert band.metal.mean() < 0.1


def test_trim_band_wraps_in_u():
    """The band repeats in U: the first and last columns must be neighbours, not a seam."""
    band = T.draw_band(T.TRIMS[T.TRIM_INDEX["corr_white"]], 4096)
    step_seam = np.abs(band.colour[:, 0] - band.colour[:, -1]).mean()
    steps = np.abs(np.diff(band.colour, axis=1)).mean(axis=(0, 2))       # per column pair (ribs are real steps)
    assert step_seam <= steps.max() + 1e-6


# ---------------------------------------------------------------- packing

def _slots(seed=3, n=60):
    rng = np.random.default_rng(seed)
    return [A.Slot(f"s{i}", int(rng.integers(8, 300)), int(rng.integers(8, 200))) for i in range(n)] + \
        [A.Slot("big", 1600, 900)]


@pytest.mark.parametrize("packer", [A.pack_shelves, A.pack_skyline])
def test_packers_place_without_overlap(packer):
    slots = _slots()
    assert packer(slots)
    occ = np.zeros((A.HEIGHT, A.WIDTH), np.int32)
    for s in slots:
        ow, oh = s.outer
        x0, y0 = s.x - A.GUTTER, s.y - A.GUTTER
        assert x0 >= 0 and y0 >= A.ROOF_ROW0 and x0 + ow <= A.WIDTH and y0 + oh <= A.HEIGHT
        assert x0 % A.ALIGN == 0 and y0 % A.ALIGN == 0
        occ[y0:y0 + oh, x0:x0 + ow] += 1
    assert occ.max() == 1


def test_skyline_packs_tighter_than_shelves():
    def used_height(packer):
        slots = _slots(seed=7, n=300)
        assert packer(slots, row1=10**6)
        return max(s.y - A.GUTTER + s.outer[1] for s in slots)
    assert used_height(A.pack_skyline) <= used_height(A.pack_shelves)


def test_packer_reports_overflow():
    assert not A.pack_skyline([A.Slot("huge", 4000, A.HEIGHT)])


# ---------------------------------------------------------------- UV remap

def _box(width=20.0, depth=10.0, height=6.0):
    """A box in KSA axes (x up, y east, z north) with source-layout UVs: walls in the industrial band, roof band."""
    pos, uv, tris = [], [], []
    corners = [(0, 0), (width, 0), (width, depth), (0, depth)]
    u0 = 0.0
    for i in range(4):
        (e0, n0), (e1, n1) = corners[i], corners[(i + 1) % 4]
        length = float(np.hypot(e1 - e0, n1 - n0))
        base = len(pos)
        for e, n, h, u, v in ((e0, n0, 0, u0, 0.125), (e1, n1, 0, u0 + length / 24, 0.125),
                              (e1, n1, height, u0 + length / 24, 0.0), (e0, n0, height, u0, 0.0)):
            pos.append((h, e, n))
            uv.append((u, v))
        tris += [(base, base + 1, base + 2), (base, base + 2, base + 3)]
        u0 += length / 24
    base = len(pos)
    for e, n in corners:
        pos.append((height, e, n))
        uv.append((e / 16, 0.5 + 0.5 * (n / 8 % 1.0) * 0.99))
    tris += [(base, base + 1, base + 2), (base, base + 2, base + 3)]
    pos = np.asarray(pos, float)
    pos[:, 1] -= width / 2
    pos[:, 2] -= depth / 2
    return pos, np.tile([1.0, 0, 0], (len(pos), 1)), np.asarray(uv, float), np.asarray(tris)


def _uv_frame_ok(uv, tris):
    """No triangle has a degenerate UV frame (the game's cotangent frame divides by the UV derivatives)."""
    t = uv[tris]
    area = (t[:, 1, 0] - t[:, 0, 0]) * (t[:, 2, 1] - t[:, 0, 1]) - (t[:, 2, 0] - t[:, 0, 0]) * (t[:, 1, 1] - t[:, 0, 1])
    return np.abs(area) > 1e-12


def test_remap_palette_roof_stays_in_cell_and_never_constant():
    pos, nrm, uv, tris = _box()
    pal = A.Palette()
    cell = pal.add((0.5, 0.5, 0.5), 0.7, 0.0)
    choice = MT.Choice("corr_white", "tank_steel", "metal", "industrial")
    roof = MT.RoofMapping("palette", palette_uv=pal.uv(cell), extent_m=10.0)
    p2, n2, uv2, t2, counts = MT.remap(pos, nrm, uv, tris, choice, roof)
    assert counts == {"wall": 8, "roof": 2}
    assert MT.uv_region_problems(uv2, t2) == []
    assert _uv_frame_ok(uv2, t2).all()
    # Walls: in the chosen trim band, U scaled to the atlas period.
    wall = MT.triangle_classes(uv, tris)[1] == MT.CLS_WALL
    v = uv2[t2[wall]][..., 1] * A.HEIGHT
    i = T.TRIM_INDEX["corr_white"]
    assert v.min() >= i * T.BAND_PX and v.max() <= (i + 1) * T.BAND_PX
    assert np.isclose(uv2[:, 0].max() * A.WALL_METRES_PER_U, 60.0, atol=1e-6)    # perimeter 60 m


def test_remap_crop_roof_lands_in_its_slot_with_lean():
    pos, nrm, uv, tris = _box()
    k = (0.1, -0.2)
    roof_pts = MT.roof_points(pos, uv, tris)
    origin, ax, size = oriented_rect(MT.displaced_en(roof_pts, k), 1.0)
    crop = RoofCrop(origin, ax, size, mpp=0.25)
    slot = A.Slot("b", *crop.px)
    assert A.pack_skyline([slot])
    choice = MT.Choice("siding_black", "tank_steel", "shingle", "residential")
    p2, n2, uv2, t2, _ = MT.remap(pos, nrm, uv, tris, choice, MT.RoofMapping("crop", crop=crop, slot=slot, k=k))
    assert MT.uv_region_problems(uv2, t2, [slot]) == []
    assert _uv_frame_ok(uv2, t2).all()
    # The roof corner at the displaced position maps to the crop pixel of that position.
    roof = MT.triangle_classes(uv2, t2)[1] == MT.CLS_ROOF
    ids = np.unique(t2[roof])
    got = np.column_stack([uv2[ids, 0] * A.WIDTH - slot.x, uv2[ids, 1] * A.HEIGHT - slot.y])
    want = crop.to_px(MT.displaced_en(p2[ids], k))
    assert np.allclose(got, want, atol=1e-6)


# ---------------------------------------------------------------- choice

def test_choose_by_tags_and_shape():
    c = MT.choose("way/1", "", {"building": "static_caravan"}, "lod1/prism/flat", 3.5, 25.0, "residential", None)
    assert c.wall == "airstream"
    c = MT.choose("way/2", "", {"man_made": "storage_tank"}, "lod1/vtank/dome", 12.0, 80.0, "tank_skin", None)
    assert c.wall.startswith("tank_") and c.category == "tank"
    c = MT.choose("way/3", "Mega Bay", {"building": "hangar", "height": "99"}, "lod2/hangar/flat", 99.0, 9000.0,
                  "industrial", 0.95)
    assert c.wall in ("panel_white", "panel_grey")
    house = [MT.choose(f"way/{i}", "", {"building": "house"}, "lod1/prism/gable", 6.0, 150.0, "residential", None).wall
             for i in range(400)]
    assert set(house) <= {"siding_black", "siding_white", "stucco_grey", "stucco_tan"}
    assert house.count("siding_black") > 100            # the dark village houses dominate
    # Stable: the same building always gets the same trim.
    assert house == [MT.choose(f"way/{i}", "", {"building": "house"}, "lod1/prism/gable", 6.0, 150.0, "residential",
                               None).wall for i in range(400)]


def test_no_roof_test_rejects_ground_coloured_roofs():
    assert looks_like_no_roof((0.40, 0.42, 0.40), (0.41, 0.42, 0.40))[0]
    assert not looks_like_no_roof((0.92, 0.94, 0.95), (0.45, 0.45, 0.42))[0]


# ---------------------------------------------------------------- relief displacement

class _SyntheticPhoto:
    """A grey field with one bright roof, displaced by k * height (east, north), sampled like a Mosaic."""

    name = "synthetic"
    native_m = 0.25

    def __init__(self, frame, outline, height, k):
        from matplotlib.path import Path as MPath
        self.frame = frame
        self.roof = MPath(outline + np.asarray(k) * height)

    def sample(self, lat, lon, footprint_px=1.0):
        e, n = self.frame.project_en(lat, lon)
        inside = self.roof.contains_points(np.column_stack([np.ravel(e), np.ravel(n)])).reshape(np.shape(e))
        lum = np.where(inside, 0.9, 0.35)
        rgb = np.stack([lum, lum, lum], axis=-1)
        return rgb, np.ones(np.shape(e), bool)


def test_estimate_lean_recovers_synthetic_displacement():
    frame = TangentFrame(25.99, -97.18)
    outline = np.array([[-30.0, -20.0], [30.0, -20.0], [30.0, 20.0], [-30.0, 20.0]])
    k = (0.03, -0.27)
    est = estimate_lean(_SyntheticPhoto(frame, outline, 60.0, k), frame, outline, 60.0)
    assert est is not None and est.accepted
    assert abs(est.k[0] - k[0]) < 0.02 and abs(est.k[1] - k[1]) < 0.02


def test_lean_field_interpolates_and_drops_outliers():
    samples = [LeanSample(0, 0, (0.0, -0.27), 1.0), LeanSample(500, 0, (0.03, -0.25), 1.0),
               LeanSample(0, 500, (0.02, -0.28), 1.0), LeanSample(500, 500, (0.01, -0.26), 1.0),
               LeanSample(250, 250, (0.4, 0.3), 1.0)]
    f = LeanField(samples).robust()
    assert len(f.samples) == 4
    k = f.at(10, 10)
    assert abs(k[0] - 0.0) < 0.02 and abs(k[1] + 0.27) < 0.02
