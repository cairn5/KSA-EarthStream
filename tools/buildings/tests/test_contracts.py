"""Contracts the mod relies on: exclusion switches, the tile's vertical reference, whole-tile placement.

Run: D:\\KSAData\\venv\\Scripts\\python.exe -m pytest tools/buildings/tests
"""

from __future__ import annotations

import sys
from pathlib import Path

import numpy as np
import pytest
from shapely.geometry import Polygon

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from esbuildings import heights as H  # noqa: E402
from esbuildings.classify import classify  # noqa: E402
from esbuildings.exclusions import ExclusionList, is_display_vehicle  # noqa: E402
from esbuildings.geo import TangentFrame, TileGrid, curvature_drop  # noqa: E402
from esbuildings.osm import Footprint  # noqa: E402
from esbuildings.tiles import (GROUND_AT_ANCHOR, GROUND_FROM_BUILDINGS, GROUND_NONE, LOD0, build_tile,  # noqa: E402
                               tile_ground_ref)

SITE = TangentFrame(25.996143841726674, -97.15441574026951)


def _poly_ll(frame: TangentFrame, e, n) -> Polygon:
    lat, lon = frame.unproject_en(np.asarray(e, float), np.asarray(n, float))
    return Polygon(zip(lon, lat))


def _circle_ll(frame: TangentFrame, ce, cn, r, n=32) -> Polygon:
    a = np.linspace(0, 2 * np.pi, n, endpoint=False)
    return _poly_ll(frame, ce + r * np.cos(a), cn + r * np.sin(a))


class PlaneDem:
    """A stand-in DEM: height = z0 + slope * east metres from the site origin; NaN outside `max_east`."""

    def __init__(self, z0: float, slope: float = 0.0, max_east: float = np.inf):
        self.z0, self.slope, self.max_east = z0, slope, max_east

    def sample_lonlat(self, lon, lat):
        e, _ = SITE.project_en(np.asarray(lat, float), np.asarray(lon, float))
        z = self.z0 + self.slope * e
        return np.where(e <= self.max_east, z, np.nan)


# ---------------------------------------------------------------- exclusions

def _tank_farm_data(active: bool) -> dict:
    zone = [[25.99, -97.16], [25.99, -97.15], [26.00, -97.15], [26.00, -97.16]]
    return {
        "zones": [{"name": "pad_a_tank_farm", "match": "tanks_and_vaporizers", "active": active,
                   "reason": "tank farm", "polygon": zone}],
        "groups": [{"name": "display_vehicles", "active": False, "reason": "display"}],
        "osm": [{"type": "way", "id": 10, "zone": "pad_a_tank_farm", "reason": "tank farm"},
                {"type": "way", "id": 20, "group": "display_vehicles", "reason": "display"},
                {"type": "way", "id": 30, "reason": "pinned with no owner"}],
    }


def _fp(osm_id, tags, poly=None):
    return Footprint("way", osm_id, tags, poly or _poly_ll(SITE, [0, 5, 5, 0], [0, 0, 5, 5]))


def test_inactive_zone_releases_its_id_entries():
    tank = _fp(10, {"man_made": "storage_tank"})
    assert ExclusionList(_tank_farm_data(True)).reason_for(tank) is not None
    assert ExclusionList(_tank_farm_data(False)).reason_for(tank) is None   # the tanks come back


def test_group_switch_and_unowned_ids():
    data = _tank_farm_data(True)
    rocket = _fp(20, {"building": "industrial", "historic": "monument"})
    assert ExclusionList(data).reason_for(rocket) is None              # group off by default
    data["groups"][0]["active"] = True
    assert ExclusionList(data).reason_for(rocket) is not None
    assert ExclusionList(data).reason_for(_fp(30, {"building": "yes"})) is not None
    data["osm"][2]["active"] = False
    assert ExclusionList(data).reason_for(_fp(30, {"building": "yes"})) is None


def test_display_vehicle_detection():
    assert is_display_vehicle({"building": "industrial", "historic": "monument", "name": "B12"})
    assert is_display_vehicle({"building": "rocket", "name": "Starhopper"})
    assert is_display_vehicle({"building": "yes", "description": "Ship 22 was a Starship 2nd stage prototype"})
    assert not is_display_vehicle({"building": "yes", "name": "Starship MK1 Fin Patio",
                                   "description": "Possibly use as some sort of picnic shelter?"})


# ---------------------------------------------------------------- ground reference

def test_ground_ref_is_dem_at_anchor():
    grid = TileGrid(SITE, 250.0)
    anchor = grid.anchor(0, 0)                         # centre at 125 m E
    dem = PlaneDem(z0=2.0, slope=0.01)                 # 3.25 m at the anchor
    ref, src = tile_ground_ref(dem, anchor, [9.0, 9.5])
    assert src == GROUND_AT_ANCHOR and ref == pytest.approx(3.25, abs=0.02)


def test_ground_ref_falls_back_when_anchor_has_no_dem():
    anchor = TileGrid(SITE, 250.0).anchor(0, 0)
    ref, src = tile_ground_ref(PlaneDem(2.0, max_east=50.0), anchor, [4.0, 5.0, None, 6.0])
    assert src == GROUND_FROM_BUILDINGS and ref == pytest.approx(5.0)
    assert tile_ground_ref(None, anchor, []) == (None, GROUND_NONE)


def _spec_at(grid: TileGrid, tags: dict, poly_ll, dem) -> object:
    spec = classify(_fp(1, tags, poly_ll), SITE, None, dem, [])
    c = spec.outline_site.centroid
    spec.tile = grid.index_of(c.x, c.y)
    return spec


def test_building_at_anchor_ground_has_base_at_zero():
    grid = TileGrid(SITE, 250.0)
    anchor = grid.anchor(0, 0)
    dem = PlaneDem(z0=1.0, slope=0.02)                 # ground rises 5 m across the tile
    ae, an = grid.centre_en(0, 0)
    shed = _spec_at(grid, {"building": "yes", "height": "6"},
                    _poly_ll(SITE, [ae - 5, ae + 5, ae + 5, ae - 5], [an - 4, an - 4, an + 4, an + 4]), dem)
    ref, _ = tile_ground_ref(dem, anchor, [shed.ground_navd88])
    res = build_tile([shed], SITE, anchor, ref, "relative", LOD0)
    up = res.positions[:, 0]
    assert up.max() == pytest.approx(6.0, abs=0.1)     # roof 6 m above x = 0: base at 0
    # A building 100 m east stands 2 m higher than the anchor ground, and its base says so.
    far = _spec_at(grid, {"building": "yes", "height": "6"},
                   _poly_ll(SITE, [ae + 95, ae + 105, ae + 105, ae + 95], [an - 4, an - 4, an + 4, an + 4]), dem)
    res2 = build_tile([far], SITE, anchor, ref, "relative", LOD0)
    assert res2.positions[:, 0].max() == pytest.approx(8.0, abs=0.1)
    res3 = build_tile([far], SITE, anchor, ref, "flat", LOD0)
    assert res3.positions[:, 0].max() == pytest.approx(6.0, abs=0.1)


def test_tank_tile_bounds_and_curvature():
    grid = TileGrid(SITE, 250.0)
    anchor = grid.anchor(0, 0)
    ae, an = grid.centre_en(0, 0)
    # A 10 m storage tank 100 m north of the anchor, 12 m tall, on flat ground.
    tank = _spec_at(grid, {"man_made": "storage_tank", "height": "12", "roof:shape": "flat"},
                    _circle_ll(SITE, ae, an + 100.0, 5.0), PlaneDem(2.0))
    assert tank.kind == "vtank"
    res = build_tile([tank], SITE, anchor, 2.0, "relative", LOD0)
    p = res.positions
    drop = curvature_drop(0.0, 100.0)
    assert p[:, 0].max() == pytest.approx(12.0 - drop, abs=0.02)        # top, lowered by the curvature
    assert p[:, 0].min() == pytest.approx(-2.5 - drop, abs=0.05)        # foundation below grade
    assert p[:, 1].min() == pytest.approx(-5.0, abs=0.1) and p[:, 1].max() == pytest.approx(5.0, abs=0.1)
    assert p[:, 2].min() == pytest.approx(95.0, abs=0.1) and p[:, 2].max() == pytest.approx(105.0, abs=0.1)


# ---------------------------------------------------------------- classification of small and round things

def test_tiny_footprint_keeps_lidar_height():
    # A 1 m^2 vaporizer: 4 of 9 samples raised is pixel noise, not "not standing yet".
    v = np.concatenate([np.full(5, 0.3), np.full(4, 5.2)])
    d = H.decide_height({"building": "industrial", "name": "Vaporizer"}, H.ndsm_height(v), True, area_m2=1.1)
    assert d.source == "ndsm" and d.height == pytest.approx(5.2, abs=0.1)
    big = H.decide_height({"building": "house"}, H.ndsm_height(np.concatenate([np.full(75, 0.2), np.full(25, 2.2)])),
                          False, area_m2=120.0)
    assert big.source == "default"


def test_class_default_capped_by_footprint():
    assert H.class_default_height({"building": "industrial"}, True, area_m2=0.7) == pytest.approx(3.0)
    assert H.class_default_height({"building": "industrial"}, True, area_m2=4.0) == pytest.approx(5.0)
    assert H.class_default_height({"building": "industrial"}, True, area_m2=500.0) == pytest.approx(10.0)
    assert H.class_default_height({"man_made": "tower"}, True, area_m2=4.0) == pytest.approx(30.0)


def test_parking_levels_from_note():
    d = H.decide_height({"building": "yes", "parking": "multi-storey", "note": "6-storey parking structure."},
                        None, True, area_m2=4000.0)
    assert d.source == "osm_levels" and d.height == pytest.approx(18.0)
    assert H.levels_from_text({"building": "yes", "note": "6-storey"}) is None   # only car parks


def test_round_building_is_a_prism_but_rockets_are_cylinders():
    from esbuildings import uvlayout as uvl
    round_ll = _circle_ll(SITE, 0.0, 0.0, 4.0)
    kiosk = classify(_fp(1, {"building": "kiosk"}, round_ll), SITE, None, None, [])
    assert kiosk.kind == "prism" and kiosk.band is not uvl.TANK
    rocket = classify(_fp(2, {"building": "industrial", "historic": "monument", "height": "69 m"}, round_ll),
                      SITE, None, None, [])
    assert rocket.kind == "vtank" and rocket.band is uvl.TANK
    tank = classify(_fp(3, {"man_made": "storage_tank"}, round_ll), SITE, None, None, [])
    assert tank.kind == "vtank" and tank.band is uvl.TANK
