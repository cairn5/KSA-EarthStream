"""Offline checks of the solid builder, footprint cleaning, relation rings and exclusion switches.

    D:\\KSAData\\venv\\Scripts\\python.exe -m pytest tools\\roofs\\tests -q
"""

import math
import sys
from pathlib import Path

import numpy as np
import pytest
from shapely.geometry import MultiPolygon, Polygon, box

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from esroofs.catalog import skip_reason  # noqa: E402
from esroofs.exclusions import Exclusions  # noqa: E402
from esroofs.mesh import fix_winding, watertight, soup_volume, Soup  # noqa: E402
from esroofs.osm import relation_rings  # noqa: E402
from esroofs.roofmodel import repair_coverage  # noqa: E402
from esroofs.shapes import cap_z, horizontal_tank, saddles, vertical_cylinder  # noqa: E402
from esroofs.solid import build_solid, clean_footprint, polygons_of  # noqa: E402


def solid_ok(soup, tols=(1e-4, 1e-3, 5e-3)):
    for t in tols:
        w = watertight(soup, t)
        assert w["watertight"], (t, w)


def flat(poly, z):
    return [(p, (0.0, 0.0, z), 0) for p in polygons_of(poly)]


def test_flat_with_hole():
    fp = box(0, 0, 40, 20).difference(box(10, 5, 18, 12))
    soup, info = build_solid(flat(fp, 10.0), -2.5)
    solid_ok(soup)
    assert soup_volume(soup) == pytest.approx(fp.area * 12.5, rel=1e-6)


def test_gable_with_hole_across_ridge():
    fp = box(0, 0, 40, 20).difference(box(12, 6, 20, 14))
    south = fp.intersection(box(-1, -1, 41, 10))
    north = fp.intersection(box(-1, 10, 41, 21))
    faces = [(p, (0.0, 0.3, 5.0), 1) for p in polygons_of(south)] + [(p, (0.0, -0.3, 11.0), 2) for p in polygons_of(north)]
    soup, info = build_solid(faces, -2.5)
    solid_ok(soup)


def test_stepped_roof_with_hole_in_hangar():
    # Mega Bay-like: high box with a lower annex, a courtyard hole through the high part
    fp = box(0, 0, 120, 60).difference(box(40, 20, 60, 35))
    hi = fp.intersection(box(-1, -1, 90, 61))
    lo = fp.intersection(box(90, -1, 121, 61))
    faces = [(p, (0.0, 0.0, 80.0), 1) for p in polygons_of(hi)] + [(p, (0.0, 0.02, 20.0), 2) for p in polygons_of(lo)]
    soup, info = build_solid(faces, -2.5)
    solid_ok(soup)


def test_multipolygon_apart():
    fp = MultiPolygon([box(0, 0, 10, 10), box(20, 0, 30, 10)])
    soup, _ = build_solid(flat(fp, 5.0), -1.0)
    solid_ok(soup)
    assert soup_volume(soup) == pytest.approx(200 * 6.0)


def test_multipolygon_touching_corner_is_separated():
    fp = MultiPolygon([box(0, 0, 10, 10), box(10, 10, 20, 20)])
    g, notes = clean_footprint(fp)
    assert any("pinch" in n for n in notes)
    soup, _ = build_solid(flat(g, 5.0), -1.0)
    solid_ok(soup)


def test_hole_touching_outline_is_separated():
    outer = [(0, 0), (20, 0), (20, 20), (0, 20)]
    hole = [(10, 0), (15, 5), (5, 5)]          # touches the outline at (10, 0)
    fp = Polygon(outer, [hole])
    g, notes = clean_footprint(fp)
    soup, _ = build_solid(flat(g, 4.0), -1.0)
    solid_ok(soup)


def test_near_duplicates_and_tjunction():
    # two faces whose shared edge differs by sub-mm offsets and has a T-junction on one side
    a = Polygon([(0, 0), (10, 0), (10.0004, 5), (10, 10), (0, 10)])
    b = Polygon([(10, 0), (20, 0), (20, 10), (10.0003, 10), (9.9997, 7.5), (10.0002, 2.5)])
    faces = [(a, (0.0, 0.0, 6.0), 1), (b, (0.1, 0.0, 3.0), 2)]
    soup, _ = build_solid(faces, -2.0)
    solid_ok(soup)


def test_coverage_repair_fills_gap_and_overlap():
    fp = box(0, 0, 10, 10)
    a = box(0, 0, 5.2, 10)
    b = box(5, 0, 10, 10).difference(box(4.9, 4, 6, 5))      # overlap 0.2 m, gap
    faces, info = repair_coverage([(a, (0, 0, 3.0), 0), (b, (0, 0, 4.0), 1)], fp)
    assert sum(p.area for p, _, _ in faces) == pytest.approx(100.0, abs=1e-6)
    soup, _ = build_solid(faces, -1.0)
    solid_ok(soup)


@pytest.mark.parametrize("cap,rise", [("flat", 0.0), ("dome", 2.0), ("cone", 3.0), ("ogive", 17.0)])
def test_vertical_cylinder_caps(cap, rise):
    s = fix_winding(vertical_cylinder(0.0, 0.0, 4.5, -2.5, 33.0, cap, rise, 32))
    solid_ok(s, (1e-4, 1e-3))
    z = np.array(s.pos)[np.array(s.part) == 0][:, :, 2]
    assert z.max() == pytest.approx(33.0 + rise, abs=1e-6)


def test_ogive_profile():
    R, L = 4.5, 17.0
    assert cap_z("ogive", 0.0, R, 30.0, L) == pytest.approx(47.0)
    assert cap_z("ogive", R, R, 30.0, L) == pytest.approx(30.0)


def test_horizontal_tank_has_roof_and_saddles():
    ctr, ax = np.array([0.0, 0.0]), np.array([1.0, 0.0])
    t = fix_winding(horizontal_tank(ctr, ax, 13.5, 1.45, 4.0, 24))
    sd = saddles(ctr, ax, 13.5, 1.45, 4.0, -0.5)
    solid_ok(t, (1e-4, 1e-3))
    solid_ok(sd, (1e-4, 1e-3))
    parts = np.array(t.part)
    assert (parts == 0).sum() > 0 and (parts == 1).sum() > 0
    assert np.array(sd.pos)[:, :, 2].min() == pytest.approx(-0.5)


def test_relation_rings_touching_outers_and_inner():
    o1 = [(0, 0), (10, 0), (10, 10), (0, 10), (0, 0)]
    o2 = [(10, 0), (20, 0), (20, 10), (10, 10), (10, 0)]     # shares an edge with o1
    inner = [(2, 2), (4, 2), (4, 4), (2, 4), (2, 2)]
    polys, n_closed = relation_rings([(o1, True), (o2, True)])
    assert n_closed == 2 and len(polys) == 2
    from shapely.ops import unary_union
    g = unary_union(polys).difference(unary_union(relation_rings([(inner, True)])[0]))
    assert g.area == pytest.approx(196.0)


def test_relation_rings_open_ways():
    polys, n_closed = relation_rings([([(0, 0), (10, 0), (10, 10)], False), ([(10, 10), (0, 10), (0, 0)], False)])
    assert n_closed == 0 and len(polys) == 1 and polys[0].area == pytest.approx(100.0)


def test_exclusion_switches():
    data = {"zones": [{"name": "z", "active": False, "polygon": [[25.99, -97.16], [25.99, -97.15], [26.0, -97.15]]}],
            "groups": [{"name": "display_vehicles", "active": False}, {"name": "g_on", "active": True}],
            "osm": [{"type": "way", "id": 1, "group": "display_vehicles", "reason": "r"},
                    {"type": "way", "id": 2, "zone": "z", "reason": "r"},
                    {"type": "way", "id": 3, "group": "g_on", "reason": "r"},
                    {"type": "way", "id": 4, "group": "g_on", "active": False, "reason": "r"}]}
    ex = Exclusions(data, "test")
    assert set(ex.ids) == {"way/3"}
    assert set(ex.ids_inactive) == {"way/1", "way/2", "way/4"}
    assert ex.zones == []


def test_skip_reason():
    assert skip_reason({"building": "industrial", "construction:aeroway": "flame_trench", "layer": "-1"})
    assert skip_reason({"building": "yes", "location": "underground"})
    assert skip_reason({"building": "yes", "layer": "-1"})
    assert skip_reason({"building": "yes", "layer": "-1", "height": "3"}) is None
    assert skip_reason({"building": "yes"}) is None


def test_checkerboard_vertex():
    # four faces around (10, 10), high and low alternating: two solids would touch along a vertical edge
    q = [box(0, 0, 10, 10), box(10, 0, 20, 10), box(10, 10, 20, 20), box(0, 10, 10, 20)]
    zs = [6.0, 4.0, 6.0, 4.0]
    soup, info = build_solid([(p, (0.0, 0.0, z), i) for i, (p, z) in enumerate(zip(q, zs))], -2.0)
    solid_ok(soup)
    assert info["levelled_checkerboard_vertices"] == 1
