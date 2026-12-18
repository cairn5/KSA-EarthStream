"""Offline geometry and site checks, with optional local pack validation."""
import json
from pathlib import Path
import sys

import numpy as np
import pytest
from shapely.geometry import box

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from esbuildings import industrial
from esbuildings.geo import TangentFrame
from esbuildings.meshbuilder import MeshBuilder
from esbuildings.osm import OsmExtract
from esbuildings.validate import validate_mesh
from esbuildings.paths import DATA


@pytest.mark.parametrize("shape, length, width, height", [
    (industrial.tower, 14, 12, 100),
    (industrial.sphere, 22, 22, 22),
])
def test_industrial_lods(shape, length, width, height):
    counts = []
    for far in (False, True):
        mesh = MeshBuilder()
        geom = box(0, 0, length, width)
        shape(mesh, geom, -1, 0, height, far)
        p, n, uv, t = mesh.arrays()
        assert not validate_mesh(p, n, uv, t)["problems"]
        assert np.min(p[:, 2]) == pytest.approx(-1)
        assert np.max(p[:, 2]) == pytest.approx(height)
        counts.append(len(t))
    assert counts[0] > counts[1] > 0


def pipes(*lines, location="overground"):
    """Lines of (node, metres east) at one latitude."""
    nodes = {n: e for line in lines for n, e in line}
    return OsmExtract({"elements": [{"type": "node", "id": n, "lat": 28.6, "lon": -80.6 + np.degrees(e/6371000/np.cos(np.radians(28.6)))}
                                    for n, e in nodes.items()] +
                       [{"type": "way", "id": 100+i, "nodes": [n for n, _ in line],
                         "tags": {"man_made": "pipeline", "location": location}} for i, line in enumerate(lines)]})


SITE = TangentFrame(28.6, -80.6)


def mound(lat, lon):
    """Level ground, a slope up to a pad 12 m high from 60 m to 120 m east, and a kerb on the way."""
    e, _ = SITE.project_en(lat, lon)
    return 2+np.clip((e-60)/60, 0, 1)*10+((e > 30) & (e < 32))*.8


def test_pipes_climb_without_steps():
    osm = pipes([(1, 0), (2, 200)])
    path = industrial.pipe_paths(osm, SITE, mound)[100, "pipe_0"]
    climb = np.diff(path[:, 2])/np.maximum(np.diff(path[:, 0]), .01)
    assert np.all(climb > -.03) and climb.max() < .25           # up all the way, no steeper than the mound and a little
    assert np.abs(np.diff(climb)).max() < .03                   # and no kink
    assert np.all(path[:, 2]-path[:, 3] > .4)
    assert path[-1, 2]-path[0, 2] == pytest.approx(10, abs=.3)


def test_pipes_meet_at_one_height():
    paths = industrial.pipe_paths(pipes([(1, 0), (2, 90)], [(2, 90), (3, 170)]), SITE, mound)
    assert paths[100, "pipe_0"][-1, 2] == pytest.approx(paths[101, "pipe_0"][0, 2], abs=1e-6)


def test_long_pipes_are_cut_without_a_gap():
    osm = pipes([(1, 0), (2, 1200)])
    prints = list(industrial.pipe_footprints(osm, SITE))
    paths = industrial.pipe_paths(osm, SITE, mound)
    assert {(p.osm_id, p.osm_type) for p in prints} == set(paths) and len(paths) == 3
    assert np.allclose(paths[100, "pipe_0"][-1], paths[100, "pipe_1"][0])


def test_only_pipes_above_ground():
    assert not list(industrial.pipe_footprints(pipes([(1, 0), (2, 90)], location="underground"), SITE))


def test_pipe_mesh():
    path = industrial.pipe_paths(pipes([(1, 0), (2, 200)]), SITE, mound)[100, "pipe_0"]
    counts = []
    for far in (False, True):
        mesh = MeshBuilder()
        industrial.pipe_run(mesh, path, far, water=True)
        p, n, uv, t = mesh.arrays()
        assert not validate_mesh(p, n, uv, t)["problems"]
        assert p[:, 2].min() < path[:, 3].min() - 1              # the posts go into the ground
        counts.append(len(t))
    assert counts[0] > 3*counts[1] > 0


def test_cape_pack():
    path = DATA / "buildings/lc39a/manifest.json"
    if not path.exists():
        pytest.skip("LC-39A is not baked locally")
    manifest = json.loads(path.read_text(encoding="utf-8"))
    if "cleared" not in manifest:
        pytest.skip("the local LC-39A was baked before the towers were left out")
    objects = {b["osm"]: b for b in manifest["buildings"]}
    assert not set(objects).intersection(manifest["exclusions"]["ids"])
    assert not any("/tower/" in b["kind"] for b in objects.values())
    assert objects["way/475501780"]["material"]["roofSource"] == "milton2024"
    assert all(b["material"]["roofSource"] in (None, "milton2024") for b in objects.values())
