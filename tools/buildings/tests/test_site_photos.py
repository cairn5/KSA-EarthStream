"""Tests for sparse site imagery independent of the game and network."""
import hashlib
import json
from pathlib import Path
import sys

import numpy as np
import pytest
from shapely.geometry import box, Polygon

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from esbuildings.ground import Patch, masks, restore, sweep
from esbuildings.geo import TangentFrame
from esbuildings.starbase import HALLS, GIGA, FACTORY, production_hall
from esbuildings.meshbuilder import MeshBuilder
from esbuildings.validate import validate_mesh
from esbuildings.paths import DATA, prepared_key
from prepare_site import pages, sample_page, STEP, pack


@pytest.mark.parametrize("key", sorted(HALLS))
def test_production_hall_geometry_and_budget(key):
    dims = {GIGA: (134, 115, 116), FACTORY: (344, 293, 45.9)}
    length, width, height = dims.get(key, (54, 38, 100))
    poly = box(-length/2, -width/2, length/2, width/2)
    for far, limit in [(False, 2500), (True, 160)]:
        mesh = MeshBuilder()
        production_hall(mesh, key, poly, -8, height, far)
        pos, nrm, uv, tris = mesh.arrays()
        assert not validate_mesh(pos, nrm, uv, tris)["problems"]
        assert len(tris) <= limit
        assert pos[:, 2].min() == pytest.approx(-8)
        # Distant Gigabay omits the shallow roof monitors.
        expected = height-1.15 if far and key == GIGA else height
        assert pos[:, 2].max() == pytest.approx(expected)


def test_sweep_covers_walls_without_filling_concave_courtyard():
    shape = Polygon([(0, 0), (20, 0), (20, 10), (16, 10), (16, 3), (0, 3)])
    swept = sweep(shape, (1, 2))
    assert swept.covers(box(17, 1, 19, 11))
    assert swept.disjoint(box(2, 6, 14, 9))


@pytest.mark.parametrize("far", [False, True])
def test_cape_plate_has_a_level_span_and_two_open_mouths(far):
    from esbuildings import cape_plate as plate
    slot = plate.A.Slot(plate.ID, *plate.SLOT)
    assert plate.A.pack_skyline([slot])
    p, n, uv, tri = plate.model(slot, far)
    assert np.isfinite(p).all() and np.isfinite(uv).all()
    assert len(tri) < (800 if far else 3000)
    a, b, c = p[tri].transpose(1, 0, 2)
    normals = np.cross(b-a, c-a)
    assert np.all((normals*n[tri[:, 0]]).sum(axis=1) > 0)
    # Vertical rays at deck centre and on both sides of the span.
    for x, y, height in [(0, 0, 0), (0, 44, -12.6), (0, -35, -12.6)] + [
            (e, n, float(plate.sample(plate.survey(), [(e, n)])[0])-plate.TOP) for e, n in ((25, 0), (5, -200), (-120, 110), (60, 45))]:
        faces = normals[:, 0] > 1e-6
        projected = p[tri[faces]]
        basis = np.stack((projected[:, 1]-projected[:, 0], projected[:, 2]-projected[:, 0]), axis=2)
        weights = np.linalg.solve(basis[:, 1:], (np.array([x, y])-projected[:, 0, 1:])[..., None])[..., 0]
        hit = (weights.min(axis=1) >= -1e-6) & (weights.sum(axis=1) <= 1.000001)
        z = projected[:, 0, 0]+(basis[:, 0]*weights).sum(axis=1)
        assert z[hit].max() == pytest.approx(height, abs=.25)



def test_cape_mound_follows_the_survey():
    import shapely
    from scipy import ndimage as ndi
    from esbuildings import cape_plate as plate
    survey = plate.survey()
    e, n = np.meshgrid(np.arange(1023)-plate.GRID_HALF, plate.GRID_NORTH-np.arange(1023))
    inside = shapely.contains_xy(plate.outline(), e, n)
    # Off the walls and the trench, which lidar rounds.
    walls = ndi.binary_dilation(np.hypot(*np.gradient(survey)) > 1, iterations=6)
    open_ground = ndi.binary_erosion(inside, iterations=2) & ~walls & ~((np.abs(e) < 16) & (n > -82))
    off = (plate.height(np.stack([e, n], -1))-survey)[open_ground]
    assert abs(np.median(off)) < .05 and np.mean(np.abs(off) < .3) > .9
    # The flats cover the mound once, and the drawn ground stays under them.
    cells = [p for p, _ in plate.cells()]
    trench = plate.HALF*2*(plate.BRIDGE[0]+78)
    assert sum(p.area for p in cells) == pytest.approx(shapely.union_all(cells).area, rel=1e-5)
    assert plate.outline().area-trench-600 < sum(p.area for p in cells) < plate.outline().area-trench
    low = plate.drawn(survey)
    assert np.all(low <= survey) and np.all(low[~inside & (np.hypot(e, n) > 250) & (n > 180)] == survey[~inside & (np.hypot(e, n) > 250) & (n > 180)])
    core = ndi.binary_erosion(inside, iterations=4)
    assert np.all(low[core] < plate.height(np.stack([e, n], -1))[core]-.3)


def test_inventory_tent_follows_the_selected_flight():
    b = dict(osm="way/1174316205", footprint=[[0, 0], [10, 0], [10, 5], [0, 5]], siteEN=[10, 10],
             heightM=14, areaM2=4354, kind="tent")
    rule = dict(roof="naip2024", lidar90=13.69, k=[-.32, -.035])
    roofs, *_ = masks([b], {b["osm"]: rule}, (0, 0, 30, 30), "naip2024")
    assert roofs[0].bounds[0] == pytest.approx(10-14*.32-1)
    assert not masks([b], {b["osm"]: rule}, (0, 0, 30, 30), "noaa2022")[0]


def test_new_building_does_not_generate_a_fake_shadow():
    b = dict(osm="way/1413320503", footprint=[[0, 0], [10, 0], [10, 5], [0, 5]], siteEN=[5, 5])
    roofs, shadows, pads, towers, keys = masks([b], {b["osm"]: {}}, (0, 0, 30, 30), "noaa2022")
    assert not roofs and not shadows and not towers
    assert len(pads) == len(keys) == 1


def test_shadow_lift_is_local_and_respects_missing_pixels():
    rgb = np.full((120, 120, 3), .7, np.float32)
    rgb[32:50, 35:58] = .15
    valid = np.ones(rgb.shape[:2], bool)
    valid[:36] = False
    blank = np.zeros_like(valid)
    shade = blank.copy()
    shade[30:60, 30:60] = True
    colour, alpha = restore(rgb, valid, blank, shade, blank, blank)
    assert alpha[43, 47] > .9 and colour[43, 47].mean() > .55
    assert not alpha[~valid].any()
    assert alpha[56, 56] == 0 and alpha[0, 0] == 0


def test_patch_gutters_share_the_same_world_coordinates():
    left = pages.page_for_latlon(18, 28.6083, -80.6041)
    right = pages.Page(left.face, left.level, left.x+1, left.y)
    frame = TangentFrame(28.6083, -80.6041)
    data = np.random.default_rng(12).random((512, 512, 4), dtype=np.float32)
    patch = Patch("test", -128, 128, data, data, data[..., 3], [])
    a, b = [sample_page(frame, patch, p, data, STEP) for p in (left, right)]
    np.testing.assert_allclose(a[:, pages.PAYLOAD:], b[:, :2*pages.GUTTER], atol=.00001)


@pytest.mark.parametrize("site", ["lc39a", "starbase_merged2"])
def test_local_prepared_pack(site):
    root = DATA / "buildings" / site
    if not (root / "manifest.json").exists():
        pytest.skip("site not available")
    raw = (root / "manifest.json").read_bytes()
    version = root / "prepared" / ("v3" if site == "lc39a" else "v2")
    # Short key first; folders prepared before the key was shortened are named by the full hash.
    output = next((version / name for name in (prepared_key(raw), hashlib.sha256(raw).hexdigest().upper())
                   if (version / name).exists()), None)
    if output is None:
        pytest.skip("no matching site preparation")
    m = json.loads((output / "manifest.json").read_bytes())
    assert [(b["osm"], b["anchor"]) for b in m["buildings"] if b["osm"] != "site/lc39a-deck"] == [
        (b["osm"], b["anchor"]) for b in json.loads(raw)["buildings"]]
    rules = json.loads((output / "review.json").read_bytes())
    if site == "lc39a":
        assert rules["way/475501780"]["k"] == [.4136, .1447]
        assert not rules["way/569088673"].get("ground")
        assert rules["way/1445875980"]["roof"] is None
    else:
        for b in m["buildings"]:
            if b["osm"] not in HALLS:
                continue
            rule = rules[b["osm"]]
            assert rule["groundSource"] == "naip2024"
            assert rule["roof"] == (None if b["osm"] == GIGA else "naip2024")
            assert all(lod["triangles"] <= (160 if lod["lod"] else 2500) for lod in b["meshes"])
        assert all(r["roof"] in (None, "naip2024") for r in rules.values() if r.get("ground") == "factory")
        assert rules["way/1413320503"]["roof"] is None
        # The vehicle supplies both towers. The prepared set must preserve the pad exclusions.
        towers = {"way/968227813", "way/1207227015"}
        assert towers <= set(m["exclusions"]["ids"])
        assert towers.isdisjoint(b["osm"] for b in m["buildings"])
    with pack.PackReader(str(output / "ground/f3/L18.pack")) as reader:
        for key in reader.keys():
            page = pages.Page.from_key(key)
            neighbour = pages.Page(3, 18, page.x+1, page.y).key
            if neighbour in reader.by_key:
                np.testing.assert_array_equal(reader.page(key)[:, pages.PAYLOAD:],
                                              reader.page(neighbour)[:, :2*pages.GUTTER])
