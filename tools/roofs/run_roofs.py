"""LoD2 roof reconstruction for Starbase from USGS 3DEP lidar (EPT) and OSM footprints.

    D:\\KSAData\\venv\\Scripts\\python.exe run_roofs.py all            # cells -> build -> tiles -> validate -> previews
    ... run_roofs.py fetch --network      # fetch missing EPT nodes (sequential, polite, stops on 403/429/5xx)
    ... run_roofs.py plan                 # what would be fetched, no network
    ... run_roofs.py build --only way/984432804,way/1174313744
    ... run_roofs.py previews

Steps are re-runnable; each reads what the previous one wrote. See README.md.
"""

from __future__ import annotations

import argparse
import collections
import json
import logging
import os
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

from esroofs import config  # noqa: E402
from esroofs.catalog import build_catalog  # noqa: E402
from esroofs.ept import Ept  # noqa: E402
from esroofs import points  # noqa: E402

log = logging.getLogger("roofs")


def _log(*a):
    log.info(" ".join(str(x) for x in a))


def cmd_plan(args, fetch=False):
    items, excluded, _, stats = build_catalog(args.osm, args.exclusions, _log)
    _log(f"catalog: {stats}")
    ept = Ept(args.ept, allow_network=args.network, log=_log)
    rows, missing = points.plan(ept, items, args.max_depth, config.GROUND_RING_M[1] + 1.0,
                                None if args.no_defer else config.DEFER_AREA)
    by = collections.Counter((r["priority"], r["deferred"], r["cached"]) for r in rows)
    _log(f"plan: {len(rows)} nodes, {sum(r['points'] for r in rows):,} points, missing hierarchy pages: {missing}")
    for k in sorted(by):
        _log(f"  priority {k[0]} deferred={k[1]} cached={k[2]}: {by[k]}")
    if fetch:
        if not args.network:
            _log("fetch: --network not given; nothing fetched")
        else:
            points.fetch(ept, rows, _log, args.budget)
    return items, rows, ept


def cmd_cells(args):
    items, excluded, _, _ = build_catalog(args.osm, args.exclusions, _log)
    ept = Ept(args.ept, allow_network=False, log=_log)
    rows, _ = points.plan(ept, items, args.max_depth, config.GROUND_RING_M[1] + 1.0, None)
    return points.build_cells(ept, rows, items, args.work, config.GROUND_RING_M[1] + 1.0, config.CELL_M,
                              args.workers, _log)


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("step", choices=["plan", "fetch", "cells", "build", "tiles", "validate", "previews", "all"])
    ap.add_argument("--osm", type=Path, default=config.OSM)
    ap.add_argument("--exclusions", type=Path, default=config.EXCLUSIONS)
    ap.add_argument("--ept", type=Path, default=config.EPT_CACHE)
    ap.add_argument("--work", type=Path, default=config.WORK)
    ap.add_argument("--out", type=Path, default=config.OUT)
    ap.add_argument("--previews", type=Path, default=config.PREVIEWS)
    ap.add_argument("--max-depth", type=int, default=16, help="deepest EPT level to use (default: all)")
    ap.add_argument("--network", action="store_true", help="allow fetching missing EPT nodes / ortho windows")
    ap.add_argument("--no-defer", action="store_true", help="do not postpone nodes in the pointcloud workflow's area")
    ap.add_argument("--budget", type=int, default=None, help="fetch at most this many node files")
    ap.add_argument("--workers", type=int, default=max(1, (os.cpu_count() or 4) - 2))
    ap.add_argument("--only", default=None, help="comma-separated OSM keys (way/123) to build")
    ap.add_argument("--limit", type=int, default=None, help="build only the first N buildings (priority order)")
    ap.add_argument("-v", "--verbose", action="store_true")
    args = ap.parse_args(argv)
    args.work.mkdir(parents=True, exist_ok=True)
    logging.basicConfig(level=logging.DEBUG if args.verbose else logging.INFO,
                        format="%(asctime)s %(levelname)s %(message)s", datefmt="%H:%M:%S",
                        handlers=[logging.StreamHandler(sys.stdout),
                                  logging.FileHandler(args.work / "run_roofs.log", encoding="utf-8")])
    t0 = time.time()
    if args.step == "plan":
        cmd_plan(args)
    elif args.step == "fetch":
        cmd_plan(args, fetch=True)
    else:
        from esroofs import pipeline
        if args.step in ("cells", "all"):
            cmd_cells(args)
        if args.step in ("build", "all"):
            pipeline.build(args, _log)
        if args.step in ("tiles", "all"):
            pipeline.tiles(args, _log)
        if args.step in ("validate", "all"):
            pipeline.validate(args, _log)
        if args.step in ("previews", "all"):
            from esroofs import render
            render.all_previews(args, _log)
    _log(f"{args.step}: done in {time.time() - t0:.0f}s")


if __name__ == "__main__":
    main()
