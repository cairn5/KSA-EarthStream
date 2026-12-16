"""Prefetch report (research 07 section 7.2): reads one run folder of a flight scenario, optionally a control run,
and writes report.json plus PNG charts.

Inputs, per run folder (as run-windowed.ps1 leaves it):
  logs/EarthStream-telemetry-*.jsonl   the mod's telemetry (predictTelemetry = true): snap, plan, res, frame, impact
  driver-result.json                   the driver's report: flight.track, flight.impact, shots (PNG paths)
  *.png                                the screenshots

Measures:
  - predicted impact error against time to go (each plan against the actual impact);
  - the fraction of plans whose ellipse holds the actual impact (bounded: within the semi-minor axis is surely
    inside, within the semi-major is possibly inside; the axis orientation is not logged);
  - coverage C_L(t) of the disc of radius r_L = min(100 m * 2^(18-L), 5 km) around the actual impact, per level
    L11..L18, rebuilt from the residency events (pages with data = pages ever uploaded in this run or the control);
  - the coverage the mod itself measured at the impact (true denominators: pages with data);
  - tick-time percentiles from the 1 Hz frame records;
  - the sharpness ratio (variance of the Laplacian) of impact-first-frame against impact-warm.

Usage:
  python prefetch_report.py RUN_DIR [--control CONTROL_DIR] [--out OUT_DIR]
"""
from __future__ import annotations

import argparse
import glob
import json
import math
import os
from dataclasses import dataclass, field

import numpy as np

EARTH_RADIUS = 6_371_000.0
LEVELS = range(11, 19)


# ---- geometry (the cube map of format.md, as EarthStream.Core.CubeMap) ----

def face_uv_to_direction(face: int, u: float, v: float) -> np.ndarray:
    a, b = 2.0 * u - 1.0, 2.0 * v - 1.0
    d = {
        0: (1.0, -b, -a),
        1: (-1.0, -b, a),
        2: (a, 1.0, b),
        3: (a, -1.0, -b),
        4: (a, -b, 1.0),
        5: (-a, -b, -1.0),
    }[face]
    d = np.asarray(d, dtype=float)
    return d / np.linalg.norm(d)


def latlon_to_direction(lat: float, lon: float) -> np.ndarray:
    la, lo = math.radians(lat), math.radians(lon)
    return np.array([math.cos(la) * math.cos(lo), math.cos(la) * math.sin(lo), math.sin(la)])


def direction_to_latlon(d: np.ndarray) -> tuple[float, float]:
    d = d / np.linalg.norm(d)
    return math.degrees(math.asin(max(-1.0, min(1.0, d[2])))), math.degrees(math.atan2(d[1], d[0]))


def angle_between(a: np.ndarray, b: np.ndarray) -> float:
    return math.atan2(np.linalg.norm(np.cross(a, b)), float(np.dot(a, b)))


def ground_distance(lat1: float, lon1: float, lat2: float, lon2: float) -> float:
    return EARTH_RADIUS * angle_between(latlon_to_direction(lat1, lon1), latlon_to_direction(lat2, lon2))


def page_centre_and_cap(face: int, level: int, x: int, y: int) -> tuple[np.ndarray, float]:
    n = float(1 << level)
    centre = face_uv_to_direction(face, (x + 0.5) / n, (y + 0.5) / n)
    cap = max(angle_between(centre, face_uv_to_direction(face, (x + i) / n, (y + j) / n)) for i in (0, 1) for j in (0, 1))
    return centre, cap


def disc_radius(level: int) -> float:
    """r_L of the acceptance gate, metres."""
    return min(100.0 * 2 ** (18 - level), 5000.0)


def page_in_disc(key: tuple[int, int, int, int], impact: np.ndarray) -> bool:
    face, level, x, y = key
    centre, cap = page_centre_and_cap(face, level, x, y)
    return angle_between(centre, impact) - cap <= disc_radius(level) / EARTH_RADIUS


# ---- inputs ----

@dataclass
class Run:
    folder: str
    records: list[dict] = field(default_factory=list)
    driver: dict = field(default_factory=dict)

    def of(self, event: str) -> list[dict]:
        return [r for r in self.records if r.get("event") == event]


def load_telemetry(path: str) -> list[dict]:
    out = []
    with open(path, encoding="utf-8") as f:
        for line in f:
            line = line.strip()
            if not line:
                continue
            try:
                out.append(json.loads(line))
            except json.JSONDecodeError:
                continue  # a line cut by a killed game
    return out


def load_run(folder: str) -> Run:
    run = Run(folder)
    files = sorted(glob.glob(os.path.join(folder, "logs", "EarthStream-telemetry-*.jsonl")))
    files += sorted(glob.glob(os.path.join(folder, "EarthStream-telemetry-*.jsonl")))
    for f in files:
        run.records.extend(load_telemetry(f))
    result = os.path.join(folder, "driver-result.json")
    if os.path.exists(result):
        with open(result, encoding="utf-8") as f:
            run.driver = json.load(f)
    return run


def actual_impact(run: Run) -> dict | None:
    """The mod's impact record if any, else the driver's (lat, lon, sim)."""
    impacts = run.of("impact")
    if impacts:
        r = impacts[-1]
        return {"lat": r["lat"], "lon": r["lon"], "sim": r["sim"], "source": "mod", "how": r.get("how")}
    flight = (run.driver or {}).get("flight") or {}
    imp = flight.get("impact")
    if imp:
        return {"lat": imp["latitude"], "lon": imp["longitude"], "sim": imp["simTime"], "source": "driver", "how": imp.get("how")}
    return None


# ---- measures ----

def impact_errors(run: Run, impact: dict) -> list[dict]:
    rows = []
    for p in run.of("plan"):
        if p.get("impact_lat") is None or p.get("impact_lon") is None:
            continue
        err = ground_distance(p["impact_lat"], p["impact_lon"], impact["lat"], impact["lon"])
        rows.append({
            "seq": p.get("seq"),
            "time_to_go": impact["sim"] - p["ref"],
            "error_m": err,
            "ellipse_a": p.get("ellipse_a") or 0.0,
            "ellipse_b": p.get("ellipse_b") or 0.0,
            "low_conf": bool(p.get("low_conf")),
        })
    return rows


def error_at(rows: list[dict], time_to_go: float) -> float | None:
    """Error of the last plan made at least time_to_go before the impact."""
    best = None
    for r in rows:
        if r["time_to_go"] >= time_to_go and (best is None or r["time_to_go"] < best["time_to_go"]):
            best = r
    return None if best is None else best["error_m"]


def containment(rows: list[dict], skip_seconds: float = 30.0) -> dict:
    if not rows:
        return {"plans": 0}
    start = max(r["time_to_go"] for r in rows)
    late = [r for r in rows if start - r["time_to_go"] >= skip_seconds]
    if not late:
        return {"plans": 0}
    surely = sum(1 for r in late if r["error_m"] <= max(r["ellipse_b"], 1.0))
    possibly = sum(1 for r in late if r["error_m"] <= max(r["ellipse_a"], 1.0))
    return {"plans": len(late), "inside_minor": surely / len(late), "inside_major": possibly / len(late)}


def residency_timeline(run: Run) -> list[tuple[float, tuple[int, int, int, int], bool]]:
    out = []
    for r in run.of("res"):
        key = (int(r["face"]), int(r["level"]), int(r["x"]), int(r["y"]))
        out.append((float(r["sim"]), key, r.get("ev") == "up"))
    out.sort(key=lambda e: e[0])
    return out


def coverage_curves(run: Run, impact: dict, with_data: set | None = None, times: list[float] | None = None) -> dict:
    """C_L(t) at the given times to go (seconds before the impact)."""
    imp = latlon_to_direction(impact["lat"], impact["lon"])
    events = residency_timeline(run)
    in_disc: dict[tuple, bool] = {}

    def inside(key):
        if key not in in_disc:
            in_disc[key] = page_in_disc(key, imp)
        return in_disc[key]

    universe = set(with_data) if with_data is not None else {k for _, k, up in events if up}
    universe = {k for k in universe if k[1] in LEVELS and inside(k)}
    times = times if times is not None else [120, 60, 30, 20, 10, 5, 0]
    curves = {f"L{l}": [] for l in LEVELS}
    for ttg in times:
        cutoff = impact["sim"] - ttg
        resident = set()
        for t, k, up in events:
            if t > cutoff:
                break
            if up:
                resident.add(k)
            else:
                resident.discard(k)
        for l in LEVELS:
            total = sum(1 for k in universe if k[1] == l)
            have = sum(1 for k in resident if k[1] == l and k in universe)
            curves[f"L{l}"].append({"time_to_go": ttg, "have": have, "total": total,
                                    "fraction": (have / total) if total else None})
    return curves


def uploaded_in_disc(run: Run, impact: dict) -> set:
    imp = latlon_to_direction(impact["lat"], impact["lon"])
    return {k for _, k, up in residency_timeline(run) if up and k[1] in LEVELS and page_in_disc(k, imp)}


def tick_percentiles(run: Run) -> dict:
    ticks = np.array([r["tick_ms"] for r in run.of("frame") if r.get("tick_ms") is not None], dtype=float)
    if ticks.size == 0:
        return {}
    return {"p50": float(np.percentile(ticks, 50)), "p95": float(np.percentile(ticks, 95)), "max": float(ticks.max()),
            "over_capacity_mean": float(np.mean([r.get("over_capacity", 0) for r in run.of("frame")]))}


def laplacian_variance(path: str) -> float:
    from PIL import Image

    g = np.asarray(Image.open(path).convert("L"), dtype=float)
    lap = (-4 * g[1:-1, 1:-1] + g[:-2, 1:-1] + g[2:, 1:-1] + g[1:-1, :-2] + g[1:-1, 2:])
    return float(lap.var())


def sharpness(run: Run) -> dict:
    shots = {s.get("pose"): s.get("file") for s in (run.driver or {}).get("shots", []) if s.get("ok") and s.get("file")}
    first, warm = shots.get("impact-first-frame"), shots.get("impact-warm")
    out = {}
    for name, path in (("first", first), ("warm", warm)):
        if path and not os.path.exists(path):
            path = os.path.join(run.folder, os.path.basename(path))
        if path and os.path.exists(path):
            out[name] = laplacian_variance(path)
    if "first" in out and out.get("warm"):
        out["ratio"] = out["first"] / out["warm"]
    return out


def summarise(run: Run, control: Run | None = None) -> dict:
    impact = actual_impact(run)
    report: dict = {"run": run.folder, "impact": impact}
    if impact is None:
        report["error"] = "no actual impact (no telemetry impact record and no driver flight.impact)"
        return report
    rows = impact_errors(run, impact)
    report["plans"] = len(rows)
    report["error_at"] = {f"T-{t}": error_at(rows, t) for t in (60, 30, 10)}
    report["containment"] = containment(rows)
    with_data = uploaded_in_disc(run, impact)
    if control is not None:
        c_impact = actual_impact(control) or impact
        with_data |= uploaded_in_disc(control, impact)
        report["control"] = {
            "run": control.folder,
            "impact": c_impact,
            "impact_separation_m": ground_distance(impact["lat"], impact["lon"], c_impact["lat"], c_impact["lon"]),
            "coverage": coverage_curves(control, impact, with_data),
            "ticks": tick_percentiles(control),
            "sharpness": sharpness(control),
        }
    report["coverage"] = coverage_curves(run, impact, with_data)
    mod_impacts = run.of("impact")
    if mod_impacts and "coverage" in mod_impacts[-1]:
        report["coverage_measured_at_impact"] = mod_impacts[-1]["coverage"]
    report["ticks"] = tick_percentiles(run)
    report["sharpness"] = sharpness(run)
    report["errors"] = rows
    return report


def charts(report: dict, out_dir: str) -> list[str]:
    import matplotlib

    matplotlib.use("Agg")
    import matplotlib.pyplot as plt

    written = []
    rows = report.get("errors") or []
    if rows:
        fig, ax = plt.subplots(figsize=(7, 4))
        ax.plot([r["time_to_go"] for r in rows], [r["error_m"] for r in rows], ".-", label="predicted impact error")
        ax.plot([r["time_to_go"] for r in rows], [r["ellipse_a"] for r in rows], ":", label="ellipse semi-major")
        ax.set_xlabel("time to go (s)")
        ax.set_ylabel("metres")
        ax.set_yscale("symlog", linthresh=10)
        ax.invert_xaxis()
        ax.legend()
        path = os.path.join(out_dir, "impact_error.png")
        fig.tight_layout()
        fig.savefig(path, dpi=110)
        plt.close(fig)
        written.append(path)
    if report.get("coverage"):
        fig, ax = plt.subplots(figsize=(7, 4))
        for name, pts in report["coverage"].items():
            xs = [p["time_to_go"] for p in pts if p["fraction"] is not None]
            ys = [p["fraction"] for p in pts if p["fraction"] is not None]
            if xs:
                ax.plot(xs, ys, ".-", label=name)
        ax.set_xlabel("time to go (s)")
        ax.set_ylabel("resident fraction of disc r_L")
        ax.set_ylim(-0.02, 1.02)
        ax.invert_xaxis()
        ax.legend(ncol=4, fontsize=8)
        path = os.path.join(out_dir, "coverage.png")
        fig.tight_layout()
        fig.savefig(path, dpi=110)
        plt.close(fig)
        written.append(path)
    return written


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n", 1)[0])
    ap.add_argument("run")
    ap.add_argument("--control")
    ap.add_argument("--out")
    ap.add_argument("--no-charts", action="store_true")
    args = ap.parse_args(argv)
    run = load_run(args.run)
    control = load_run(args.control) if args.control else None
    report = summarise(run, control)
    out_dir = args.out or args.run
    os.makedirs(out_dir, exist_ok=True)
    if not args.no_charts:
        report["charts"] = charts(report, out_dir)
    with open(os.path.join(out_dir, "report.json"), "w", encoding="utf-8") as f:
        json.dump(report, f, indent=2)
    err = report.get("error_at", {})
    print(f"impact {report.get('impact')}; plans {report.get('plans', 0)}; error T-60 {err.get('T-60')} T-10 {err.get('T-10')}")
    return 0 if "error" not in report else 1


if __name__ == "__main__":
    raise SystemExit(main())
