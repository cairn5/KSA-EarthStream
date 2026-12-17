"""The general site bake, on a small made-up site. No model, network or local data."""
import json

import numpy as np
import pytest

from . import facility, launchsite, materials
from .facility import ASPHALT, CONCRETE, GREEN, UNMAPPED, WATER
from .launchsite import Site


def square(i, west, south, east, north, **tags):
    return i, [(west, south), (east, south), (east, north), (west, north), (west, south)], tags


@pytest.fixture
def site(tmp_path, monkeypatch):
    """256 m: a compound with a works area, a pond, a tank, a tower, a road and a wood over its east edge."""
    config = dict(name='x', title='X', marker=dict(lat=10., lon=20.), boundsENMetres=[-100, -128, 156, 128], compoundWays=[1],
                  finishedWays=dict(ways=[2]), removedWays=dict(ways=[5]), basins=dict(ways=[3]), seed=1)
    ways = [square(1, -90, -110, 130, 110, landuse='industrial'), square(2, -80, -100, 40, 0, landuse='construction'),
            square(3, 60, -60, 100, -20, natural='water'), square(4, -50, -60, -40, -50, building='yes', man_made='storage_tank'),
            square(5, 0, -60, 10, -50, building='yes', man_made='tower'), (6, [(-80, 50), (120, 50)], dict(highway='service')),
            square(7, 120, -128, 156, 128, natural='wood')]
    monkeypatch.setattr(launchsite, 'SITES', tmp_path)
    (tmp_path/'x.json').write_text(json.dumps(config))
    s = Site('x', tmp_path)
    elements, n = [], 0
    for way, points, tags in ways:
        ids = []
        for east, north in points:
            n += 1
            lat, lon = s.latlon(east, north)
            elements.append(dict(type='node', id=n, lat=float(lat), lon=float(lon)))
            ids.append(n)
        elements.append(dict(type='way', id=way, nodes=ids, tags=tags))
    s.folder.mkdir(parents=True)
    (s.folder/'map.json').write_text(json.dumps(dict(elements=elements)))
    return s


def at(s, pixels, east, north):
    return pixels[int(s.bounds[3]-north), int(east-s.bounds[0])]


def test_works_are_drawn_finished(site):
    ids, inside = facility.surfaces(site)
    assert at(site, inside, -20, -20) and not at(site, inside, 80, 80)
    assert at(site, ids, -70, -10) == GREEN                 # the works are grass
    assert at(site, ids, -36, -55) == CONCRETE              # but for a pad round what stands there
    assert at(site, ids, 5, -55) == GREEN                   # and nothing where a tower was left out
    assert any(at(site, ids, e, -20) == ASPHALT for e in range(-60, -30))               # a road from the pad to the mapped one
    assert at(site, ids, 80, -40) == WATER
    assert at(site, ids, 20, 50) == ASPHALT
    assert at(site, ids, 80, 80) == UNMAPPED


def test_the_plate_ends_softly_and_leaves_the_woods(site):
    cover = facility.coverage(site, None)
    assert at(site, cover, 0, 0) == 1 and at(site, cover, -95, 0) == 0 and at(site, cover, 125, 0) == 0
    assert 0 < at(site, cover, -84, 0) < 1 and 0 < at(site, cover, 114, 0) < 1
    assert np.abs(np.diff(cover, axis=1)).max() < .15


def test_surfaces_take_the_streamed_colours():
    ids = np.full((200, 200), GREEN, np.uint8)
    ids[:, 100:] = CONCRETE
    cover = np.ones(ids.shape)
    cover[:, 0] = cover[:, -1] = cover[0] = cover[-1] = 0
    made = np.where((ids == GREEN)[..., None], (70, 110, 50), (230, 230, 230)).astype(np.float32)
    streamed = np.where((ids == GREEN)[..., None], (90, 104, 94), (200, 196, 180)).astype(np.uint8)
    out, palette = materials.match(made, ids, np.ones(ids.shape, bool), streamed, np.zeros(ids.shape, bool), cover)
    assert np.allclose(out[100, 40], (90, 104, 94), atol=2) and np.allclose(out[100, 160], (200, 196, 180), atol=2)
    assert np.allclose(palette[CONCRETE], (200, 196, 180))


def test_enlarged_edges_stay_true():
    """A slanting border keeps both colours, with nothing in between."""
    from PIL import Image
    y, x = (np.mgrid[0:160, 0:160]+.5)/4
    fine = np.where(x+.3*y < 22, CONCRETE, UNMAPPED).astype(np.uint8)
    coarse = fine[2::4, 2::4]
    rgb = np.where((coarse == CONCRETE)[..., None], (204., 200., 185.), (88., 103., 90.))
    big = materials.sharpen(rgb, coarse, fine, lambda a, how=Image.Resampling.BICUBIC: np.asarray(Image.fromarray(a).resize((160, 160), how)))
    assert np.abs(big-np.where((fine == CONCRETE)[..., None], (204, 200, 185), (88, 103, 90))).max() <= 2


def test_only_mapped_water_stays():
    rgb = np.full((80, 80, 3), (90, 110, 80), np.float32)
    rgb[20:40, 20:40] = rgb[50:70, 50:70] = (30, 60, 90)
    mapped = np.full((80, 80), UNMAPPED, np.uint8)
    mapped[50:70, 50:70] = WATER
    out = materials.only_mapped_water(rgb, mapped)
    assert out[30, 30, 1] > 95 and out[60, 60, 2] == 90


def test_real_sites_are_complete():
    for name in launchsite.names():
        config = json.loads((launchsite.Path(launchsite.__file__).with_name('sites')/f'{name}.json').read_text(encoding='utf-8'))
        west, south, east, north = config['boundsENMetres']
        assert config['name'] == name and east-west == north-south == 1024
        assert config['photo']['date'] and config['reference']['item'] and config['compoundWays'] and config['lidar']['dem']
