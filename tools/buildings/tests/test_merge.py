"""Tests for the LoD1 + LoD2 merge (research 06 §2, §8.1). Run: D:\\KSAData\\venv\\Scripts\\python.exe -m pytest tools/buildings/tests"""

from __future__ import annotations

import json
import sys
from pathlib import Path

import numpy as np
import pytest
from shapely.geometry import Polygon, box

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from esbuildings import merge as M  # noqa: E402
from esbuildings.exclusions import ExclusionList  # noqa: E402
from esbuildings.glb import read_glb_meshes, write_glb_meshes  # noqa: E402
from esbuildings.paths import DATA  # noqa: E402

MERGED = DATA / "buildings/starbase_merged2"


def fitted(roof="gable", rmse=0.3, within=0.9, watertight=True):
    return {"fallback": None, "fallback_code": None, "kind": "building", "roof_type": roof,
            "solid": {"watertight": watertight}, "fit": {"rmse_inlier_m": rmse, "within_0_5m": within}}


def fallback(code):
    return {"fallback": f"reason {code}", "fallback_code": code, "kind": "prism", "roof_type": "fallback",
            "solid": {"watertight": True}, "fit": None}


# ---------------------------------------------------------------- selection

def test_fitted_lod2_wins():
    ch = M.select({"way/1"}, {"way/1": fitted()}, {}, set(), set())
    assert ch["way/1"].category == M.CAT_LOD2 and ch["way/1"].reason == "fitted:gable"


@pytest.mark.parametrize("code", ["no_lidar", "low_lidar_coverage", "low_roof_2023", "fit_failed",
                                  "tank_lidar_mismatch", "too_few_points", "under_construction_2023",
                                  "lattice_prism"])
def test_every_fallback_code_gives_lod1(code):
    ch = M.select({"way/1"}, {"way/1": fallback(code)}, {}, set(), set())
    assert ch["way/1"].category == M.CAT_LOD1 and code in ch["way/1"].reason


@pytest.mark.parametrize("meta", [fitted(rmse=1.2), fitted(within=0.4), fitted(watertight=False)])
def test_poor_fits_give_lod1(meta):
    assert M.select({"way/1"}, {"way/1": meta}, {}, set(), set())["way/1"].category == M.CAT_LOD1


def test_covered_dropped_only_under_lod2():
    metas = {"way/big": fitted(), "way/other": fallback("no_lidar")}
    covered = {"way/part": "way/big", "way/part2": "way/other"}
    ch = M.select({"way/big", "way/other", "way/part", "way/part2"}, metas, covered, set(), set())
    assert ch["way/part"].category == M.CAT_COVERED and ch["way/part"].by == "way/big"
    assert ch["way/part2"].category == M.CAT_LOD1


def test_exclusions_never_built():
    ch = M.select({"way/1", "way/2"}, {"way/1": fitted()}, {}, set(), {"way/1", "way/2"})
    assert all(c.category == M.CAT_EXCLUDED and not c.built for c in ch.values())


def test_skipped_and_replaced():
    metas = {"way/mx": {"kind": "skipped", "fallback": "no ground", "fallback_code": "no_ground"},
             "way/hop": fallback("under_construction_2023"), "way/only2": fallback("no_lidar")}
    ch = M.select(set(), metas, {}, {"way/hop"}, set())
    assert ch["way/mx"].category == M.CAT_SKIPPED
    assert ch["way/hop"].category == M.CAT_REPLACED
    assert ch["way/only2"].category == M.CAT_LOD2 and "stand-in" in ch["way/only2"].reason


def test_reconciliation_covers_union():
    lod1, metas = {"way/1", "way/2"}, {"way/2": fitted(), "way/3": fallback("no_lidar")}
    ch = M.select(lod1, metas, {}, set(), set())
    assert M.check_reconciliation(ch, lod1, set(metas)) == []


# ---------------------------------------------------------------- geometry

def test_plinth_moves_only_the_foundation_ring():
    p = np.array([[-2.5, 0, 0], [-2.52, 5, 0], [0.0, 0, 0], [6.0, 0, 0], [-2.49, 0, 5]])
    q, moved = M.extend_plinth(p, 8.0)
    assert moved == 3
    np.testing.assert_allclose(q[[0, 1, 4], 0], -8.0)
    np.testing.assert_allclose(q[[2, 3]], p[[2, 3]])        # nothing else moves
    np.testing.assert_allclose(q[:, 1:], p[:, 1:])           # and only vertically


def test_floating_parts_keep_their_bottom():
    p = np.array([[138.5, 0, 0], [144.5, 0, 0]])
    q, moved = M.extend_plinth(p, 8.0)
    assert moved == 0 and np.array_equal(q, p)


def test_far_height_is_area_weighted_mean_roof():
    # Two faces: a flat 10x10 at z = 12 and a 10x10 at z = 22 (NAVD88), ground 2 -> mean 15 m above ground.
    meta = {"kind": "building", "faces": [
        {"abc": [0.0, 0.0, 12.0], "exterior": [[0, 0], [10, 0], [10, 10], [0, 10]], "holes": []},
        {"abc": [0.0, 0.0, 22.0], "exterior": [[10, 0], [20, 0], [20, 10], [10, 10]], "holes": []}]}
    assert abs(M.far_height(meta, 2.0) - 15.0) < 1e-9
    sloped = {"kind": "building", "faces": [
        {"abc": [0.5, 0.0, 2.0], "exterior": [[0, 0], [10, 0], [10, 10], [0, 10]], "holes": []}]}
    assert abs(M.far_height(sloped, 2.0) - 2.5) < 1e-9        # plane at the centroid, E = 5
    tank = {"kind": "cylinder", "heights": {"ridge_above_ground_m": 31.4}}
    assert M.far_height(tank, 2.0) == 31.4


def test_terrain_samples():
    small = box(-5, -4, 5, 4)
    s = M.sample_points_en(small)
    assert len(s) == 1 + M.OUTLINE_SAMPLES
    assert np.allclose(s[0], [0, 0])
    from shapely.geometry import Point
    for x, y in s[1:]:   # on the outline inset by 1 m: inside, 1 m from the walls
        assert small.contains(Point(x, y))
        assert abs(small.exterior.distance(Point(x, y)) - M.OUTLINE_INSET_M) < 1e-6
    big = box(-100, -60, 100, 60)          # 24,000 m2: interior grid, capped
    sb = M.sample_points_en(big)
    assert len(sb) == 1 + M.OUTLINE_SAMPLES + M.GRID_MAX
    thin = box(-20, -0.5, 20, 0.5)         # cannot be inset by 1 m: pulled to the centre instead
    st = M.sample_points_en(thin)
    assert len(st) == 1 + M.OUTLINE_SAMPLES and thin.contains(Polygon(st[1:4]).centroid)


def test_simplified_outline_vertex_cap():
    ang = np.linspace(0, 2 * np.pi, 200, endpoint=False)
    circle = Polygon(np.c_[30 * np.cos(ang), 30 * np.sin(ang)])
    out = M.simplified_outline(circle, 0.01)
    assert 3 <= len(out) <= M.FOOTPRINT_MAX_VERTICES


def test_mesh_names_unique_and_prefixed():
    names = {M.mesh_name(k, lod) for k in ("way/1", "way/12", "relation/1") for lod in (0, 1)}
    assert len(names) == 6 and all(n.startswith("EarthStream_SB_") for n in names)
    assert M.template_key("way/984432804", 1) == "EarthStream.SB.way_984432804.L1"


def test_multi_mesh_glb_roundtrip(tmp_path):
    p = np.array([[0, 0, 0], [0, 1, 0], [0, 0, 1]], float)
    n = np.tile([1.0, 0, 0], (3, 1))
    uv = np.zeros((3, 2))
    t = np.array([[0, 1, 2]])
    path = tmp_path / "t.glb"
    write_glb_meshes(path, [("EarthStream_SB_way_1_L0", p, n, uv, t), ("EarthStream_SB_way_1_L1", p * 2, n, uv, t)],
                     "mat")
    back = read_glb_meshes(path)
    assert [b[0] for b in back] == ["EarthStream_SB_way_1_L0", "EarthStream_SB_way_1_L1"]
    for name, rp, rn, ruv, rt, nprim, ibytes in back:
        assert nprim == 1 and ibytes == 4 and rt.tolist() == [[0, 1, 2]]
    np.testing.assert_allclose(back[1][1], p * 2)


# ---------------------------------------------------------------- the real Starbase set

needs_data = pytest.mark.skipif(not (MERGED / "manifest.json").exists(), reason="no merged set on D:")


@needs_data
def test_real_set_reconciles():
    man = json.loads((MERGED / "manifest.json").read_text(encoding="utf-8"))
    rep = json.loads((MERGED / "report.json").read_text(encoding="utf-8"))
    assert man["format"] == "earthstream-buildings" and man["version"] == 2
    assert rep["problems"] == [] and rep["validationProblemCount"] == 0
    assert sum(rep["counts"].values()) == rep["union"]
    assert rep["buildingsWritten"] == rep["counts"].get("lod2", 0) + rep["counts"].get("lod1", 0)
    assert len(man["buildings"]) == rep["buildingsWritten"]
    assert rep["windingAgreement"] >= 1 - M.MAX_BACKFACING_SHARE
    excl = ExclusionList.load(Path(__file__).resolve().parents[1] / "exclusions.json")
    settings = Path(__file__).resolve().parents[1] / "sitegen/sites/starbase.json"
    removed = json.loads(settings.read_text(encoding="utf-8"))["removedWays"]
    expected = set(excl.ids) | {f"{kind}/{i}" for kind in ("way", "relation") for i in removed[kind + "s"]}
    assert not ({b["osm"] for b in man["buildings"]} & expected)
    assert set(man["exclusions"]["ids"]) == expected


@needs_data
def test_real_set_meshes():
    man = json.loads((MERGED / "manifest.json").read_text(encoding="utf-8"))
    plinth = man["plinthM"]
    meshes = {}
    for t in man["tiles"]:
        for m in read_glb_meshes(MERGED / t["file"]):
            assert m[0] not in meshes
            meshes[m[0]] = m
    listed = [e["mesh"] for b in man["buildings"] for e in b["meshes"]]
    assert sorted(listed) == sorted(meshes)
    floating = 0
    for b in man["buildings"]:
        assert 1 <= len(b["terrainSamples"]) <= 1 + M.OUTLINE_SAMPLES + M.GRID_MAX
        assert len(b["footprint"]) <= M.FOOTPRINT_MAX_VERTICES
        for e in b["meshes"]:
            name, p, n, uv, tri, nprim, ibytes = meshes[e["mesh"]]
            assert name.startswith("EarthStream_SB_") and nprim == 1 and ibytes == 4
            assert p[:, 0].min() >= -plinth - 1e-3
            if p[:, 0].min() > -plinth + 1e-3:
                floating += 1
            assert np.allclose(np.linalg.norm(n, axis=1), 1.0, atol=1e-3)
    assert floating <= 10   # canopies and floating parts only


@needs_data
def test_real_far_lod_matches_lod2_mean_roof():
    man = json.loads((MERGED / "manifest.json").read_text(encoding="utf-8"))
    lod2_dir = DATA / "buildings/starbase_lod2/buildings"
    meshes = {}
    for t in man["tiles"]:
        for m in read_glb_meshes(MERGED / t["file"]):
            meshes[m[0]] = m
    checked = 0
    for b in man["buildings"]:
        if b["source"] != "lod2" or len(b["meshes"]) < 2 or not b["kind"].startswith("lod2/building/flat"):
            continue
        meta = json.loads((lod2_dir / (b["osm"].replace("/", "_") + ".json")).read_text(encoding="utf-8"))
        want = M.far_height(meta, meta["trim"]["ground"])
        p = meshes[b["meshes"][1]["mesh"]][1]
        assert abs(float(p[:, 0].max()) - want) < 0.5, b["osm"]
        checked += 1
    assert checked >= 10
