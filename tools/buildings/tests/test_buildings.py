"""Unit tests for the building generator. Run: D:\\KSAData\\venv\\Scripts\\python.exe -m pytest tools/buildings/tests"""

from __future__ import annotations

import math
import sys
from pathlib import Path

import numpy as np
import pytest
from shapely.geometry import Point, Polygon

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from esbuildings import heights as H  # noqa: E402
from esbuildings import uvlayout as uvl  # noqa: E402
from esbuildings.geo import EARTH_RADIUS_M, TangentFrame, TileGrid, curvature_drop, latlon_to_ccf  # noqa: E402
from esbuildings.glb import read_glb, write_glb  # noqa: E402
from esbuildings.meshbuilder import MeshBuilder, to_ksa  # noqa: E402
from esbuildings.osm import stitch_rings  # noqa: E402
from esbuildings.shapes import (PrismSpec, add_horizontal_tank, add_prism, add_vertical_cylinder,  # noqa: E402
                                clip_convex_band, principal_frame)
from esbuildings.validate import validate_mesh  # noqa: E402

OLM_A = (25.996143841726674, -97.15441574026951)


# ---------------------------------------------------------------- frames

def test_axes_match_game_at_lat0_lon0():
    ax = TangentFrame(0.0, 0.0).axes
    np.testing.assert_allclose(ax, np.eye(3), atol=1e-12)   # up=+X, east=+Y, north=+Z in CCF


def test_axes_right_handed_and_orthonormal():
    ax = TangentFrame(*OLM_A).axes
    np.testing.assert_allclose(ax @ ax.T, np.eye(3), atol=1e-12)
    np.testing.assert_allclose(np.cross(ax[0], ax[1]), ax[2], atol=1e-12)   # up x east = north


def test_project_unproject_roundtrip():
    f = TangentFrame(*OLM_A)
    e = np.array([0.0, 123.4, -2500.0, 4000.0])
    n = np.array([0.0, -77.0, 1800.0, -3000.0])
    lat, lon = f.unproject_en(e, n)
    e2, n2 = f.project_en(lat, lon)
    np.testing.assert_allclose(e2, e, atol=1e-6)
    np.testing.assert_allclose(n2, n, atol=1e-6)


def test_east_offset_matches_sphere_arc():
    f = TangentFrame(*OLM_A)
    dlon = 0.001
    e, n = f.project_en(OLM_A[0], OLM_A[1] + dlon)
    arc = EARTH_RADIUS_M * math.cos(math.radians(OLM_A[0])) * math.radians(dlon)
    assert abs(e - arc) < 1e-3 and abs(n) < 0.01


def test_unprojected_points_lie_on_sphere():
    f = TangentFrame(*OLM_A)
    lat, lon = f.unproject_en(np.array([300.0]), np.array([-200.0]))
    p = latlon_to_ccf(lat, lon)
    rel = (p - f.origin) @ f.axes[0]
    np.testing.assert_allclose(-rel, curvature_drop(300.0, -200.0), rtol=1e-6)


def test_tile_ids():
    assert TileGrid.tile_id("sb", 0, 0) == "sb_e000_n000"
    assert TileGrid.tile_id("sb", -3, 2) == "sb_w003_n002"
    g = TileGrid(TangentFrame(*OLM_A), 250.0)
    assert g.index_of(-0.1, 249.9) == (-1, 0)


# ---------------------------------------------------------------- heights

@pytest.mark.parametrize("text,metres", [("50.3 m", 50.3), ("69 m", 69.0), ("12", 12.0), ("10,5", 10.5),
                                         ("30 ft", 9.144), ("12'6\"", 3.81), ("143", 143.0)])
def test_parse_length(text, metres):
    assert H.parse_length(text) == pytest.approx(metres, abs=1e-3)


@pytest.mark.parametrize("text", ["tall", "", None, "5 storeys"])
def test_parse_length_rejects(text):
    assert H.parse_length(text) is None


def test_parse_direction():
    assert H.parse_direction("ENE") == 67.5
    assert H.parse_direction("300") == 300.0


def test_ndsm_rejects_crane_spike():
    rng = np.random.default_rng(1)
    roof = rng.normal(10.0, 0.3, 400)
    spikes = np.array([150.0, 180.0, 201.0])
    st = H.ndsm_height(np.concatenate([roof, spikes]))
    assert st.rejected == 3
    assert 9.5 < st.height < 11.0
    assert any("crane" in f for f in st.flags)


def test_height_priority():
    nd = H.ndsm_height(np.full(50, 12.0))
    assert H.decide_height({"height": "7.1"}, nd, False).source == "osm_height"
    lv = H.decide_height({"building:levels": "2"}, nd, False)
    assert lv.source == "osm_levels" and lv.height == 6.0
    assert H.decide_height({"building": "house"}, nd, False).source == "ndsm"
    d = H.decide_height({"building": "house"}, None, False)
    assert d.source == "default" and d.height == H.CLASS_DEFAULT_HEIGHT["house"]
    low = H.decide_height({"building": "warehouse"}, H.ndsm_height(np.full(50, 0.3)), True)
    assert low.source == "default" and any("no structure" in f for f in low.flags)



def test_partial_ndsm_cover_falls_back_to_default():
    # A house mapped after the 2023 lidar: bushes give a 2 m p90 over a quarter of the plot.
    v = np.concatenate([np.full(75, 0.2), np.full(25, 2.2)])
    d = H.decide_height({"building": "house"}, H.ndsm_height(v), False)
    assert d.source == "default" and any("raised" in f for f in d.flags)
    # Lattice towers return few hits on their frame and keep the lidar height.
    tw = H.decide_height({"man_made": "tower"}, H.ndsm_height(v, tower_like=True), True, tower_like=True)
    assert tw.source == "ndsm"


def test_outline_capped_under_floating_part():
    from esbuildings.classify import classify, suppress_outlines_with_parts
    from esbuildings.osm import Footprint
    site = TangentFrame(*OLM_A)

    def ll(e, n):
        lat, lon = site.unproject_en(np.asarray(e, float), np.asarray(n, float))
        return Polygon(zip(lon, lat))
    body = Footprint("way", 1, {"building": "yes", "height": "144.5"}, ll([0, 20, 20, 0], [0, 0, 20, 20]))
    crown = Footprint("way", 2, {"building:part": "yes", "height": "144.5", "min_height": "138.5"},
                      ll([0, 20, 20, 0], [0, 0, 20, 20]), is_part=True)
    keep, dropped = suppress_outlines_with_parts([body, crown], site)
    assert not dropped and body.height_cap == pytest.approx(138.5)
    spec = classify(body, site, None, None, [])
    assert spec.height == pytest.approx(138.5)


def test_lying_tank_height_from_footprint():
    from esbuildings.classify import classify
    from esbuildings.osm import Footprint
    site = TangentFrame(*OLM_A)
    lat, lon = site.unproject_en(np.array([0, 30, 30, 0.0]), np.array([0, 0, 4, 4.0]))
    fp = Footprint("way", 3, {"building": "yes", "man_made": "storage_tank", "roof:shape": "round"},
                   Polygon(zip(lon, lat)))
    spec = classify(fp, site, None, None, [])
    assert spec.kind == "htank" and spec.height_source == "footprint"
    assert spec.height == pytest.approx(4.0, abs=0.05)


def test_bunker_default_is_low():
    assert H.class_default_height({"building": "industrial", "name": "Power Bunker"}, True) < 5.0

# ---------------------------------------------------------------- OSM

def test_stitch_rings_handles_reversed_pieces():
    rings, bad = stitch_rings([[1, 2, 3], [5, 4, 3], [5, 6, 1]])
    assert bad == 0 and len(rings) == 1
    assert rings[0][0] == rings[0][-1] and sorted(set(rings[0])) == [1, 2, 3, 4, 5, 6]


def test_stitch_rings_reports_open():
    rings, bad = stitch_rings([[1, 2, 3]])
    assert rings == [] and bad == 1


# ---------------------------------------------------------------- geometry

def test_clip_convex_band():
    quad = [(0, 0), (4, 0), (4, 2), (0, 6)]
    piece = clip_convex_band(quad, 1.0, 3.0)
    ys = [p[1] for p in piece]
    assert min(ys) == pytest.approx(1.0) and max(ys) == pytest.approx(3.0)


def _centroid_outward(pos, tris, centre):
    a, b, c = pos[tris[:, 0]], pos[tris[:, 1]], pos[tris[:, 2]]
    face = np.cross(b - a, c - a)
    mid = (a + b + c) / 3.0
    return np.einsum("ij,ij->i", face, mid - centre)


def test_box_prism_faces_outward_and_bands():
    mb = MeshBuilder()
    sq = Polygon([(0, 0), (0, 10), (20, 10), (20, 0)])   # clockwise on purpose
    add_prism(mb, PrismSpec(sq, 0.0, 0.0, 9.0, "flat", 0.0, None, uvl.INDUSTRIAL, -2.5))
    pos, nrm, uv, tris = mb.arrays()
    assert (_centroid_outward(pos, tris, np.array([10.0, 5.0, 3.0])) > 0).all()
    rep = validate_mesh(pos, nrm, uv, tris)
    assert rep["problems"] == []
    # 9 m wall = 3 storeys + foundation row; roof faces up.
    top = pos[tris].mean(axis=1)[:, 2] > 8.99
    assert top.any()



def test_wall_storeys_are_upright_in_the_band():
    # glTF V grows down the image: each storey's floor sits at the band's v1, its ceiling at v0.
    mb = MeshBuilder()
    sq = Polygon([(0, 0), (20, 0), (20, 10), (0, 10)])
    add_prism(mb, PrismSpec(sq, 0.0, 0.0, 9.0, "flat", 0.0, None, uvl.INDUSTRIAL, -2.5))
    pos, nrm, uv, tris = mb.arrays()
    wall = (np.abs(nrm[:, 2]) < 1e-6) & (pos[:, 2] > -1e-6)
    z, v = pos[wall, 2], uv[wall, 1]
    for floor in (0.0, 3.0, 6.0):
        at = np.isclose(z, floor) & (v > uvl.INDUSTRIAL.mid) & (v <= uvl.INDUSTRIAL.v1 + 1e-9)   # not the foundation row
        assert at.any() and np.allclose(v[at], uvl.INDUSTRIAL.v1)
    assert np.allclose(v[np.isclose(z, 9.0)], uvl.INDUSTRIAL.v0)

def test_gabled_roof_ridge_height():
    mb = MeshBuilder()
    rect = Polygon([(0, 0), (30, 0), (30, 10), (0, 10)])
    add_prism(mb, PrismSpec(rect, 0.0, 0.0, 8.0, "gabled", 3.0, None, uvl.RESIDENTIAL, -2.5))
    pos, nrm, uv, tris = mb.arrays()
    assert pos[:, 2].max() == pytest.approx(8.0)
    ridge = pos[np.isclose(pos[:, 2], 8.0)]
    np.testing.assert_allclose(ridge[:, 1], 5.0, atol=1e-6)   # ridge along the long (east) axis
    assert validate_mesh(pos, nrm, uv, tris)["problems"] == []


def test_holes_get_inward_facing_walls():
    mb = MeshBuilder()
    ring = Polygon([(0, 0), (20, 0), (20, 20), (0, 20)], [[(5, 5), (15, 5), (15, 15), (5, 15)]])
    add_prism(mb, PrismSpec(ring, 0.0, 0.0, 3.0, "flat", 0.0, None, uvl.INDUSTRIAL, None))
    pos, nrm, uv, tris = mb.arrays()
    rep = validate_mesh(pos, nrm, uv, tris)
    assert rep["problems"] == []
    # Courtyard walls face the courtyard centre.
    mid = pos[tris].mean(axis=1)
    court = (np.abs(mid[:, 0] - 10) < 5.01) & (np.abs(mid[:, 1] - 10) < 5.01) & (mid[:, 2] > 0.01) & (mid[:, 2] < 2.99)
    face = np.cross(pos[tris[:, 1]] - pos[tris[:, 0]], pos[tris[:, 2]] - pos[tris[:, 0]])
    to_centre = np.array([10.0, 10.0, 0.0]) - mid
    to_centre[:, 2] = 0
    assert (np.einsum("ij,ij->i", face[court], to_centre[court]) > 0).all()


def test_tanks_valid():
    mb = MeshBuilder()
    add_vertical_cylinder(mb, (0, 0), 5.0, -2.5, 12.0, "dome", 1.5, 32, 6)
    add_horizontal_tank(mb, (30, 0), (0, 1), 25.0, 2.0, 2.5, 24, 3)
    pos, nrm, uv, tris = mb.arrays()
    assert validate_mesh(pos, nrm, uv, tris)["problems"] == []
    assert pos[:, 2].max() == pytest.approx(13.5)


def test_principal_frame_long_axis():
    f = principal_frame(Polygon([(0, 0), (4, 12), (7, 11), (3, -1)]))
    assert f.length > f.width
    assert abs(f.s_axis[1]) > abs(f.s_axis[0])


def test_to_ksa_axes_and_handedness():
    p, n = to_ksa(np.array([[1.0, 2.0, 3.0]]), np.array([[0.0, 0.0, 1.0]]))
    np.testing.assert_allclose(p, [[3.0, 1.0, 2.0]])   # up, east, north
    np.testing.assert_allclose(n, [[1.0, 0.0, 0.0]])


# ---------------------------------------------------------------- glb

def test_glb_roundtrip(tmp_path):
    mb = MeshBuilder()
    add_prism(mb, PrismSpec(Point(0, 0).buffer(6, 3), 0.0, 0.0, 4.0, "flat", 0.0, None, uvl.RESIDENTIAL, -2.5))
    pos, nrm, uv, tris = mb.arrays()
    pk, nk = to_ksa(pos, nrm)
    write_glb(tmp_path / "t.glb", "EarthStream_Test", "Mat", pk, nk, uv, tris)
    p2, n2, uv2, t2, name = read_glb(tmp_path / "t.glb")
    assert name == "EarthStream_Test"
    np.testing.assert_allclose(p2, pk, atol=1e-4)
    np.testing.assert_array_equal(t2, tris)
    assert validate_mesh(p2.astype(float), n2.astype(float), uv2.astype(float), t2)["problems"] == []
