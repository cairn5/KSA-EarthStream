"""Offline, model-free checks for the plate and model download manifests."""
import json
from pathlib import Path

from .guides import H, W, layout, xy


def test_north_up_and_terrain_coverage():
    assert xy((-6.5, 0)) == (W//2, H//2)
    assert xy((0, 10))[1] < H//2
    for corner in [(-78, -88), (65, 88)]:
        x, y = xy(corner)
        assert 0 < x < W and 0 < y < H


def test_plate_and_observed_edges():
    ways = [{'id': i, 'nodes': [1, 2], 'type': 'way', 'timestamp': '2025-01-01'}
            for i in [568771622, 1218943722, 1496277675, 1496277676]]
    nodes = [{'type': 'node', 'id': i, 'lon': -80.60412690984597 + .0001*i,
              'lat': 28.60829876577433} for i in [1, 2]]
    guide, date = layout({'elements': nodes + ways})
    assert date == '2025-01-01'
    assert guide.getpixel(xy((15, 0))) == (255,)*3
    assert guide.getpixel(xy((8, 35))) == (235,)*3
    assert guide.getpixel(xy((-8, -35))) == (235,)*3


def test_model_downloads_are_pinned_and_local():
    for bundle in ('fullplate', 'klein4b'):
        records = json.loads(Path(__file__).with_name(bundle+'.json').read_bytes())
        assert len({r['path'] for r in records}) == len(records)
        for record in records:
            assert len(record['revision']) == 40
            for field in ('name', 'path'):
                p = Path(record[field])
                assert not p.is_absolute() and '..' not in p.parts
            if record['name'].endswith('.safetensors'):
                assert len(record['sha256']) == 64
            else:
                assert len(record['blob']) == 40
