"""Offline tests of the prefetch analyser on synthetic telemetry (research 07 section 7.2)."""
import json
import math
import os

import numpy as np
import pytest
from PIL import Image

import prefetch_report as pr

SITE = (25.9967, -97.1544)


def page_of(lat, lon, level):
    """The (face, level, x, y) page containing lat/lon, by brute-force inversion of face_uv_to_direction."""
    d = pr.latlon_to_direction(lat, lon)
    ax = np.abs(d)
    i = int(np.argmax(ax))
    face = {(0, True): 0, (0, False): 1, (1, True): 2, (1, False): 3, (2, True): 4, (2, False): 5}[(i, d[i] > 0)]
    # Invert the face formulas (a = 2u-1, b = 2v-1).
    x, y, z = d / ax[i]
    a, b = {0: (-z, -y), 1: (z, -y), 2: (x, z), 3: (x, -z), 4: (x, -y), 5: (-x, -y)}[face]
    n = 1 << level
    u, v = (a + 1) / 2, (b + 1) / 2
    return face, level, min(int(u * n), n - 1), min(int(v * n), n - 1)


def test_cube_geometry_round_trips_starbase():
    face, level, x, y = page_of(*SITE, 14)
    assert face == 3  # format.md: Starbase OLM-A is on face 3 at about (0.437, 0.254)
    assert abs(x / 2 ** 14 - 0.437) < 0.001 and abs(y / 2 ** 14 - 0.254) < 0.001
    centre, cap = pr.page_centre_and_cap(face, level, x, y)
    lat, lon = pr.direction_to_latlon(centre)
    assert pr.ground_distance(lat, lon, *SITE) < cap * pr.EARTH_RADIUS


def test_ground_distance_one_degree_of_latitude():
    assert pr.ground_distance(0, 0, 1, 0) == pytest.approx(pr.EARTH_RADIUS * math.pi / 180, rel=1e-9)


def test_disc_membership_by_level():
    impact = pr.latlon_to_direction(*SITE)
    assert pr.page_in_disc(page_of(*SITE, 18), impact)
    # 2 km east: outside r_18 = 100 m but inside r_14 = 1600 m + page cap.
    east = (SITE[0], SITE[1] + 2000 / (111_320 * math.cos(math.radians(SITE[0]))))
    assert not pr.page_in_disc(page_of(*east, 18), impact)
    assert pr.page_in_disc(page_of(*east, 13), impact)
    assert pr.disc_radius(11) == 5000 and pr.disc_radius(18) == 100


def write_run(folder, impact_sim=1000.0, plans=(), res=(), frames=(), impact=True, shots=None):
    os.makedirs(os.path.join(folder, "logs"), exist_ok=True)
    lines = [{"event": "session"}]
    lines += list(plans) + list(res) + list(frames)
    if impact:
        lines.append({"event": "impact", "sim": impact_sim, "lat": SITE[0], "lon": SITE[1], "how": "contact",
                      "coverage": {"L18": [3, 4]}})
    with open(os.path.join(folder, "logs", "EarthStream-telemetry-20261213-120000.jsonl"), "w") as f:
        for l in lines:
            f.write(json.dumps(l) + "\n")
        f.write('{"event":"res","sim":')  # a line cut short by a killed game is ignored
    driver = {"flight": {"impact": {"simTime": impact_sim, "latitude": SITE[0], "longitude": SITE[1], "how": "agl"}},
              "shots": shots or []}
    with open(os.path.join(folder, "driver-result.json"), "w") as f:
        json.dump(driver, f)


def plan(ref, err_m, a=500.0, b=200.0, seq=0):
    dlat = err_m / 111_195.0
    return {"event": "plan", "seq": seq, "ref": ref, "impact_lat": SITE[0] + dlat, "impact_lon": SITE[1],
            "ellipse_a": a, "ellipse_b": b, "low_conf": False}


def res(sim, key, up=True):
    f, l, x, y = key
    return {"event": "res", "sim": sim, "face": f, "level": l, "x": x, "y": y, "ev": "up" if up else "ev", "planned": True}


def test_errors_containment_and_error_at(tmp_path):
    plans = [plan(1000 - t, err, seq=i) for i, (t, err) in enumerate([(150, 3000), (120, 900), (60, 300), (10, 50)])]
    write_run(str(tmp_path), plans=plans)
    run = pr.load_run(str(tmp_path))
    impact = pr.actual_impact(run)
    assert impact["source"] == "mod" and impact["sim"] == 1000.0
    rows = pr.impact_errors(run, impact)
    assert [round(r["error_m"]) for r in rows] == [3000, 900, 300, 50]
    assert pr.error_at(rows, 60) == pytest.approx(300, rel=1e-3)
    assert pr.error_at(rows, 10) == pytest.approx(50, rel=1e-2)
    c = pr.containment(rows, skip_seconds=30)
    # Plans 30 s or more after the first (T-150): T-120 (900 m: outside both), T-60 (300 m: inside the major only)
    # and T-10 (50 m: inside both).
    assert c["plans"] == 3
    assert c["inside_minor"] == pytest.approx(1 / 3) and c["inside_major"] == pytest.approx(2 / 3)


def test_coverage_rebuilt_from_residency_events(tmp_path):
    k18 = page_of(*SITE, 18)
    k12 = page_of(*SITE, 12)
    far = page_of(SITE[0] + 1.0, SITE[1], 18)  # 111 km away: never in the disc
    events = [res(900, k12), res(985, k18), res(995, k18, up=False), res(996, k18), res(950, far)]
    write_run(str(tmp_path), res=sorted(events, key=lambda e: e["sim"]))
    run = pr.load_run(str(tmp_path))
    curves = pr.coverage_curves(run, pr.actual_impact(run), times=[60, 10, 4.5, 0])
    l18 = [p["fraction"] for p in curves["L18"]]
    assert l18 == [0.0, 1.0, 0.0, 1.0]  # uploaded at T-15, evicted at T-5, back at T-4
    assert [p["fraction"] for p in curves["L12"]] == [1.0, 1.0, 1.0, 1.0]
    assert curves["L13"][0]["fraction"] is None  # no page with data at that level


def test_ab_report_with_control_and_sharpness(tmp_path):
    rng = np.random.default_rng(1)
    sharp = (rng.random((64, 64)) * 255).astype(np.uint8)
    blurry = np.full((64, 64), 128, np.uint8)
    gate_dir, control_dir = tmp_path / "gate", tmp_path / "control"
    for d, first in ((gate_dir, sharp), (control_dir, blurry)):
        os.makedirs(d)
        Image.fromarray(first).save(d / "05-impact-first-frame.png")
        Image.fromarray(sharp).save(d / "06-impact-warm.png")
    shots = lambda d: [{"pose": "impact-first-frame", "ok": True, "file": str(d / "05-impact-first-frame.png")},
                       {"pose": "impact-warm", "ok": True, "file": str(d / "06-impact-warm.png")}]
    k = page_of(*SITE, 16)
    write_run(str(gate_dir), plans=[plan(900, 100)], res=[res(950, k)],
              frames=[{"event": "frame", "tick_ms": t, "over_capacity": 0} for t in (0.5, 0.8, 1.2)], shots=shots(gate_dir))
    write_run(str(control_dir), res=[res(999.5, k)], shots=shots(control_dir))

    assert pr.main([str(gate_dir), "--control", str(control_dir), "--out", str(tmp_path / "out")]) == 0
    report = json.loads((tmp_path / "out" / "report.json").read_text())
    l16 = {p["time_to_go"]: p["fraction"] for p in report["coverage"]["L16"]}
    c16 = {p["time_to_go"]: p["fraction"] for p in report["control"]["coverage"]["L16"]}
    assert l16[10] == 1.0 and c16[10] == 0.0
    assert report["sharpness"]["ratio"] == pytest.approx(1.0)
    assert report["control"]["sharpness"]["ratio"] < 0.01
    assert report["ticks"]["p95"] == pytest.approx(np.percentile([0.5, 0.8, 1.2], 95))
    assert report["coverage_measured_at_impact"] == {"L18": [3, 4]}
    assert os.path.exists(tmp_path / "out" / "impact_error.png") and os.path.exists(tmp_path / "out" / "coverage.png")


def test_driver_impact_used_without_telemetry(tmp_path):
    write_run(str(tmp_path), impact=False)
    run = pr.load_run(str(tmp_path))
    imp = pr.actual_impact(run)
    assert imp["source"] == "driver" and imp["how"] == "agl"


def test_missing_impact_fails(tmp_path):
    os.makedirs(tmp_path / "logs")
    assert pr.main([str(tmp_path), "--no-charts"]) == 1
