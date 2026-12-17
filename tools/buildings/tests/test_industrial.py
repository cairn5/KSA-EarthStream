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
from preview_materials import stock_pad_intersects


@pytest.mark.parametrize("shape, length, width, height", [
    (industrial.tower, 14, 12, 100),
    (industrial.sphere, 22, 22, 22),
    (industrial.pipe_rack, 35, 1.6, 2.5),
])
def test_industrial_lods(shape, length, width, height):
    counts = []
    for far in (False, True):
        mesh = MeshBuilder()
        geom = box(0, 0, length, width)
        if shape is industrial.pipe_rack:
            shape(mesh, geom, -1, height, far)
        else:
            shape(mesh, geom, -1, 0, height, far)
        p, n, uv, t = mesh.arrays()
        assert not validate_mesh(p, n, uv, t)["problems"]
        assert np.min(p[:, 2]) == pytest.approx(-1)
        assert np.max(p[:, 2]) == pytest.approx(height)
        counts.append(len(t))
    assert counts[0] > counts[1] > 0


def test_pipe_spans_are_short_and_only_overground():
    osm = OsmExtract({"elements": [{"type": "node", "id": i, "lat": 28.6, "lon": -80.6 + i*.001}
                      for i in range(2)] +
                     [{"type": "way", "id": i, "nodes": [0, 1],
                       "tags": {"man_made": "pipeline", "location": location}}
                      for i, location in enumerate(["overground", "underground", "unknown"])]})
    spans = list(industrial.pipe_footprints(osm, TangentFrame(28.6, -80.6)))
    assert len(spans) == 3
    assert len({s.key for s in spans}) == 3
    assert all(s.osm_id == 0 for s in spans)


def test_cape_pack():
    path = Path("D:/KSAData/buildings/lc39a/manifest.json")
    if not path.exists():
        pytest.skip("LC-39A is not baked locally")
    manifest = json.loads(path.read_text(encoding="utf-8"))
    objects = {b["osm"]: b for b in manifest["buildings"]}
    assert not set(objects).intersection(manifest["exclusions"]["ids"])
    assert stock_pad_intersects(objects["way/569088673"])
    assert not stock_pad_intersects(objects["way/1445875980"])
    assert objects["way/475501780"]["material"]["roofSource"] == "milton2024"
    assert all(b["material"]["roofSource"] in (None, "milton2024") for b in objects.values())
