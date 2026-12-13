"""Baking a layer: mip chains -> page plan -> parallel page bake -> packs + metadata.

Re-runs are incremental per page. Each page's signature hashes the layer parameters and
the identity (name, size, mtime) of every source that can touch it; pages whose signature
is unchanged are copied from the existing pack instead of being rebaked. So when more
Landsat tiles finish downloading, only pages near the new tiles are redone.
"""
from __future__ import annotations

import hashlib
import json
import os
import time
from concurrent.futures import ProcessPoolExecutor
from datetime import datetime, timezone

import numpy as np

from . import BUILDER_VERSION, colour, pack, resample
from .layers import Layer
from .pages import PAGE_SIZE, Page, page_latlon_bounds, pages_covering_latlon_points
from .sources import create_mip_files, finish_mips, mip1_strip_tasks, build_mip1_strip

PAGES_PER_TASK = 6
ALPHA_EPS = 0.5 / 255.0


def log(msg: str):
    print(f"[{datetime.now().strftime('%H:%M:%S')}] {msg}", flush=True)


# ---- mip chains -----------------------------------------------------------------------

def mip_root(layer: Layer) -> str:
    return os.path.join(layer.work_dir, "mips")


def _mip_strip_job(args):
    src, root, lo, hi = args
    build_mip1_strip(src, root, lo, hi)
    return src.name


def _mip_finish_job(args):
    src, root = args
    finish_mips(src, root)
    return src.name


def ensure_mips(layer: Layer, workers: int):
    root = mip_root(layer)
    todo = [s for s in layer.sources if not s.open_mips(root)]
    if not todo:
        return
    t0 = time.time()
    log(f"{layer.name}: building linear-light mip chains for {len(todo)} source(s)")
    for s in todo:
        create_mip_files(s, root)
    strips = [(s, root, lo, hi) for s in todo if s.mip_count() > 1 for lo, hi in mip1_strip_tasks(s)]
    with ProcessPoolExecutor(max_workers=workers) as ex:
        list(ex.map(_mip_strip_job, strips, chunksize=1))
        list(ex.map(_mip_finish_job, [(s, root) for s in todo]))
    for s in todo:
        if not s.open_mips(root):
            raise RuntimeError(f"mip chain for {s.name} did not complete")
    log(f"{layer.name}: mips done in {time.time() - t0:.1f}s")


# ---- page planning --------------------------------------------------------------------

def plan_pages(layer: Layer, levels, bbox=None) -> dict:
    """{level: {Page: [source indices]}} for every page that any source may touch.

    bbox (lat_min, lat_max, lon_min, lon_max) optionally restricts the plan, for quick tests.
    """
    sb = np.array([s.latlon_bounds() for s in layer.sources]) if layer.sources else np.zeros((0, 4))
    pts = [s.footprint_points(17) for s in layer.sources]
    plan = {}
    for L in levels:
        cand = set()
        for lat, lon in pts:
            for face, (x0, y0, x1, y1) in pages_covering_latlon_points(L, lat, lon, margin=1).items():
                cand.update(Page(face, L, x, y) for y in range(y0, y1 + 1) for x in range(x0, x1 + 1))
        level_plan = {}
        for p in sorted(cand):
            la0, la1, lo0, lo1 = page_latlon_bounds(p)
            if bbox is not None and (la1 < bbox[0] or la0 > bbox[1] or lo1 < bbox[2] or lo0 > bbox[3]):
                continue
            hit = (sb[:, 0] <= la1) & (sb[:, 1] >= la0) & (sb[:, 2] <= lo1) & (sb[:, 3] >= lo0)
            ids = [int(i) for i in np.nonzero(hit)[0]]
            if ids:
                level_plan[p] = ids
        plan[L] = level_plan
    return plan


def page_signature(layer: Layer, params: str, ids) -> str:
    h = hashlib.sha1(params.encode())
    for sig in sorted(layer.sources[i].signature for i in ids):
        h.update(sig.encode())
    return h.hexdigest()[:20]


# ---- the per-page work (runs in worker processes) -----------------------------------------

_LAYERS: dict = {}


def _init_worker(layers):
    import atexit
    os.environ.setdefault("GDAL_CACHEMAX", "256")
    # Close GDAL datasets before interpreter teardown; otherwise their destructors run
    # after the modules they need are gone and print excepthook noise.
    atexit.register(lambda: [s.close() for layer in layers for s in layer.sources])
    for layer in layers:
        for s in layer.sources:
            s.open_mips(mip_root(layer))
        _LAYERS[layer.name] = layer


def composite(layer: Layer, page: Page, ids, apply_cutouts: bool = True):
    """Weighted-mean mosaic of the layer's sources on one page.

    Returns (rgb_linear_unpremultiplied (256,256,3), alpha (256,256)) or None if empty.
    Same-layer tiles normally abut (alphas sum to 1 across a seam) or overlap with the same
    imagery; summing premultiplied colour and coverage, then dividing, handles both.
    """
    acc = np.zeros((PAGE_SIZE, PAGE_SIZE, 4), np.float32)
    any_data = False
    for i in ids:
        img, _ = resample.reproject(page, layer.sources[i], int(layer.cfg.get("max_sub", 4)))
        if img is not None:
            acc += img
            any_data = True
    if not any_data:
        return None
    a = acc[..., 3]
    rgb = acc[..., :3] / np.maximum(a, 1e-6)[..., None]
    alpha = np.minimum(a, 1.0)
    if apply_cutouts and layer.cutouts:
        lat, lon = resample.texel_latlon(page)
        alpha = alpha * layer.cut_factor(lat, lon).astype(np.float32)
    if alpha.max() < ALPHA_EPS:
        return None
    return rgb, alpha


def fill_transparent(rgb: np.ndarray, valid: np.ndarray, iterations: int = 24) -> np.ndarray:
    """Bleed colour into transparent texels so runtime bilinear filtering of straight-alpha
    pages does not pull dark nodata colour into the edges; the rest gets the mean colour."""
    if valid.all():
        return rgb
    if not valid.any():
        return np.zeros_like(rgb)
    out = rgb * valid[..., None]
    w = valid.astype(np.float32)
    filled = valid.copy()
    for _ in range(iterations):
        if filled.all():
            break
        s = _box3(out * filled[..., None])
        n = _box3(filled.astype(np.float32))
        grow = ~filled & (n > 0)
        out[grow] = s[grow] / n[grow][:, None]
        filled |= grow
    if not filled.all():
        mean = (rgb * w[..., None]).sum(axis=(0, 1)) / w.sum()
        out[~filled] = mean
    return out


def _box3(a: np.ndarray) -> np.ndarray:
    p = np.pad(a, [(1, 1), (1, 1)] + [(0, 0)] * (a.ndim - 2))
    return sum(p[dy:dy + a.shape[0], dx:dx + a.shape[1]] for dy in range(3) for dx in range(3))


def render_page(layer: Layer, page: Page, ids) -> np.ndarray | None:
    """Final RGBA8 page, or None when it holds no data."""
    res = composite(layer, page, ids)
    if res is None:
        return None
    rgb, alpha = res
    a8 = colour.quantise8(alpha)
    if not a8.any():
        return None
    enc = layer.encode(rgb)
    enc = fill_transparent(enc, a8 > 0)
    out = np.empty((PAGE_SIZE, PAGE_SIZE, 4), np.uint8)
    out[..., :3] = colour.quantise8(enc)
    out[..., 3] = a8
    return out


def _bake_job(args):
    layer_name, items = args
    layer = _LAYERS[layer_name]
    results = []
    for key, ids in items:
        t0 = time.perf_counter()
        rgba = render_page(layer, Page.from_key(key), ids)
        if rgba is None:
            results.append((key, None, 0, time.perf_counter() - t0))
        else:
            blob, flags = pack.encode_page(rgba)
            results.append((key, blob, flags, time.perf_counter() - t0))
    return results


# ---- colour matching (NAIP -> NOAA) -------------------------------------------------------

def _match_job(args):
    layer_name, ref_name, key, ids, ref_ids = args
    layer, ref = _LAYERS[layer_name], _LAYERS[ref_name]
    page = Page.from_key(key)
    a = composite(layer, page, ids, apply_cutouts=False)
    b = composite(ref, page, ref_ids, apply_cutouts=False)
    if a is None or b is None:
        return None
    ok = (a[1] > 0.999) & (b[1] > 0.999)
    if ref.cutouts:
        lat, lon = resample.texel_latlon(page)
        far = np.ones(ok.shape, bool)
        for c in ref.cutouts:   # stay well clear of the override areas (different era)
            far &= c.factor(lat, lon, 60.0) >= 1.0
        ok &= far
    ok[::2] = False             # every other row is plenty and halves the payload
    if not ok.any():
        return None
    return a[0][ok], b[0][ok]


def colour_match(layer: Layer, ref: Layer, workers: int, n_quantiles: int = 129):
    """Per-channel quantile mapping of `layer` onto `ref` in linear light."""
    L = int(layer.cfg.get("colour_match_level", 14))
    p_layer = plan_pages(layer, [L])[L]
    p_ref = plan_pages(ref, [L])[L]
    common = sorted(set(p_layer) & set(p_ref))
    if not common:
        log(f"{layer.name}: no overlap with {ref.name}; colour match skipped")
        return None
    jobs = [(layer.name, ref.name, p.key, p_layer[p], p_ref[p]) for p in common]
    xs, ys = [], []
    with ProcessPoolExecutor(max_workers=workers, initializer=_init_worker, initargs=([layer, ref],)) as ex:
        for r in ex.map(_match_job, jobs, chunksize=2):
            if r is not None:
                xs.append(r[0])
                ys.append(r[1])
    if not xs:
        log(f"{layer.name}: overlap with {ref.name} has no clean texels; colour match skipped")
        return None
    x = np.concatenate(xs)
    y = np.concatenate(ys)
    q = np.linspace(0, 1, n_quantiles)
    lut_in = np.stack([np.quantile(x[:, c], q) for c in range(3)])
    lut_out = np.stack([np.quantile(y[:, c], q) for c in range(3)])
    # np.interp needs strictly increasing inputs; nudge flat runs (e.g. clipped whites).
    lut_in = np.maximum.accumulate(lut_in + np.arange(n_quantiles)[None, :] * 1e-7, axis=1)
    d = {"in": lut_in.tolist(), "out": lut_out.tolist(), "level": L, "pages": len(common),
         "texels": int(len(x)), "reference": ref.name,
         "mean_in": x.mean(axis=0).tolist(), "mean_ref": y.mean(axis=0).tolist()}
    os.makedirs(layer.work_dir, exist_ok=True)
    with open(os.path.join(layer.work_dir, "colour_match.json"), "w") as f:
        json.dump(d, f)
    log(f"{layer.name}: colour match from {len(x)} texels on {len(common)} L{L} pages; "
        f"mean linear {np.round(x.mean(0), 4)} -> {np.round(y.mean(0), 4)}")
    return {"in": lut_in.astype(np.float32), "out": lut_out.astype(np.float32)}


# ---- the bake -------------------------------------------------------------------------

def coverage_rects(keys) -> list:
    """Exact cover of present pages by rectangles (row runs merged vertically). Inclusive bounds."""
    by = {}
    for k in keys:
        p = Page.from_key(k)
        by.setdefault((p.level, p.face), {}).setdefault(p.y, []).append(p.x)
    rects = []
    for (L, f), rows in sorted(by.items()):
        open_runs = {}   # (x0, x1) -> y0 of a rectangle still growing
        prev_y = None
        for y in sorted(rows):
            xs = sorted(rows[y])
            runs, start = [], xs[0]
            for a, b in zip(xs, xs[1:] + [None]):
                if b != a + 1:
                    runs.append((start, a))
                    start = b
            nxt = {}
            for r in runs:
                if prev_y is not None and y == prev_y + 1 and r in open_runs:
                    nxt[r] = open_runs.pop(r)
                else:
                    nxt[r] = y
            for (x0, x1), y0 in open_runs.items():
                rects.append({"level": L, "face": f, "x0": x0, "y0": y0, "x1": x1, "y1": prev_y})
            open_runs, prev_y = nxt, y
        for (x0, x1), y0 in open_runs.items():
            rects.append({"level": L, "face": f, "x0": x0, "y0": y0, "x1": x1, "y1": prev_y})
    return sorted(rects, key=lambda r: (r["level"], r["face"], r["y0"], r["x0"]))


def bake_layer(layer: Layer, workers: int, levels=None, force: bool = False, bbox=None,
               extra_layers=()) -> dict:
    t_start = time.time()
    levels = list(levels or range(layer.min_level, layer.max_level + 1))
    out = layer.out_dir
    os.makedirs(out, exist_ok=True)
    if not layer.sources:
        log(f"{layer.name}: no complete source files yet; nothing to bake")
        return {"layer": layer.name, "pages": 0, "skipped": "no sources"}
    log(f"{layer.name}: {len(layer.sources)} source(s), levels L{levels[0]}..L{levels[-1]}, {workers} workers")

    ensure_mips(layer, workers)
    for ex_layer in extra_layers:
        ensure_mips(ex_layer, workers)
    t_mips = time.time()

    ref_name = layer.cfg.get("colour_match_to")
    if ref_name:
        ref = next((l for l in extra_layers if l.name == ref_name), None)
        if ref is not None and ref.sources:
            layer.lut = colour_match(layer, ref, workers)
        else:
            log(f"{layer.name}: reference layer {ref_name} has no sources; baking without colour match")
    t_match = time.time()

    plan = plan_pages(layer, levels, bbox)
    params = layer.params_hash()
    state_path = os.path.join(out, "bake_state.json")
    old_state = {}
    if os.path.exists(state_path) and not force:
        with open(state_path) as f:
            old_state = json.load(f).get("pages", {})
    old_packs = {}

    def old_pack(face, L):
        k = (face, L)
        if k not in old_packs:
            path = os.path.join(out, f"f{face}", f"L{L}.pack")
            old_packs[k] = pack.PackReader(path) if os.path.exists(path) else None
        return old_packs[k]

    new_state, todo, reused = {}, [], {}
    for L in levels:
        for p, ids in plan[L].items():
            sig = page_signature(layer, params, ids)
            hk = f"{p.key:016x}"
            prev = old_state.get(hk)
            if prev and prev["sig"] == sig:
                op = old_pack(p.face, L)
                if not prev["present"]:
                    new_state[hk] = prev
                    continue
                if op is not None and p.key in op.by_key:
                    e = op.by_key[p.key]
                    reused[p.key] = (e.length, e.flags)
                    new_state[hk] = prev
                    continue
            todo.append((p, ids, sig))
    planned = sum(len(plan[L]) for L in levels)
    log(f"{layer.name}: {planned} candidate pages, {len(todo)} to bake, {len(reused)} reused")

    # Bake, streaming blobs into one temp file per (face, level).
    tmp_dir = os.path.join(layer.work_dir, "tmp")
    os.makedirs(tmp_dir, exist_ok=True)
    tmp_files, fresh = {}, {}
    sig_of = {p.key: sig for p, _, sig in todo}
    todo.sort(key=lambda t: (-t[0].level, t[0].key))   # finest (most pages) first balances the tail
    jobs = [(layer.name, [(p.key, ids) for p, ids, _ in todo[i:i + PAGES_PER_TASK]])
            for i in range(0, len(todo), PAGES_PER_TASK)]
    page_time, done, t_bake0 = 0.0, 0, time.time()
    if jobs:
        with ProcessPoolExecutor(max_workers=workers, initializer=_init_worker,
                                 initargs=([layer],)) as ex:
            for results in ex.map(_bake_job, jobs, chunksize=1):
                for key, blob, flags, dt in results:
                    page_time += dt
                    done += 1
                    p = Page.from_key(key)
                    hk = f"{key:016x}"
                    if blob is None:
                        new_state[hk] = {"sig": sig_of[key], "present": False}
                        continue
                    fk = (p.face, p.level)
                    if fk not in tmp_files:
                        tmp_files[fk] = open(os.path.join(tmp_dir, f"f{p.face}_L{p.level}.blobs"), "w+b")
                    tf = tmp_files[fk]
                    tf.seek(0, os.SEEK_END)
                    fresh[key] = (tf.tell(), len(blob), flags)
                    tf.write(blob)
                    new_state[hk] = {"sig": sig_of[key], "present": True}
                if done and done % 500 < PAGES_PER_TASK:
                    el = time.time() - t_bake0
                    log(f"  {done}/{len(todo)} pages, {done / max(el, 1e-9):.1f} pages/s")
    t_bake = time.time()

    # Assemble packs: every (face, level) touched by the plan is rewritten if anything changed.
    if bbox is not None:
        # A region-limited run must not drop pages of the touched packs that lie outside it.
        planned_keys = {p.key for L in levels for p in plan[L]}
        for face, L in {(p.face, p.level) for p, _, _ in todo}:
            op = old_pack(face, L)
            for e in (op.entries if op is not None else []):
                if e.key not in planned_keys and e.key not in fresh:
                    reused[e.key] = (e.length, e.flags)
    present = sorted(set(reused) | set(fresh))
    by_pack = {}
    for k in present:
        p = Page.from_key(k)
        by_pack.setdefault((p.face, p.level), []).append(k)
    changed_packs = {(p.face, p.level) for p, _, _ in todo}
    stats = {"levels": {}}
    for L in levels:
        stats["levels"][L] = {"pages": 0, "constant": 0, "bytes": 0}
    total_bytes = 0
    for fk in sorted(set(by_pack) | changed_packs):
        face, L = fk
        path = os.path.join(out, f"f{face}", f"L{L}.pack")
        keys = by_pack.get(fk, [])
        if not keys:
            if os.path.exists(path):
                os.remove(path)
            continue
        items = []
        for k in keys:
            length, flags = (fresh[k][1:] if k in fresh else reused[k])
            items.append((k, length, flags))

        def read_blob(k, fk=fk, face=face, L=L):
            if k in fresh:
                off, length, flags = fresh[k]
                tf = tmp_files[fk]
                tf.seek(off)
                return tf.read(length), flags
            return old_pack(face, L).blob(k)

        if fk in changed_packs or not os.path.exists(path):
            def close_old(fk=fk):
                op = old_packs.pop(fk, None)
                if op is not None:
                    op.close()
            size = pack.write_pack(path, items, read_blob, before_replace=close_old)
        else:
            size = os.path.getsize(path)
        s = stats["levels"].setdefault(L, {"pages": 0, "constant": 0, "bytes": 0})
        s["pages"] += len(keys)
        s["constant"] += sum(1 for _, _, fl in items if fl & pack.FLAG_CONSTANT)
        s["bytes"] += size
        total_bytes += size
    for tf in tmp_files.values():
        tf.close()
        os.remove(tf.name)
    for op in old_packs.values():
        if op is not None:
            op.close()

    # Keep state entries for pages outside this run's levels/bbox so later runs can reuse them.
    for hk, v in old_state.items():
        new_state.setdefault(hk, v)
    with open(state_path, "w") as f:
        json.dump({"params": params, "pages": new_state}, f)

    all_keys = _present_keys_on_disk(out)
    with open(os.path.join(out, "coverage.json"), "w") as f:
        json.dump(coverage_rects(all_keys), f, indent=0)
    write_layer_json(layer, all_keys)

    t_end = time.time()
    report = {
        "layer": layer.name, "sources": len(layer.sources),
        "planned": planned, "baked": len(todo), "reused": len(reused),
        "pages": len(present), "bytes": total_bytes,
        "seconds": {"mips": round(t_mips - t_start, 1), "colour_match": round(t_match - t_mips, 1),
                    "bake": round(t_bake - t_match, 1), "pack": round(t_end - t_bake, 1),
                    "total": round(t_end - t_start, 1),
                    "cpu_per_page_ms": round(1000 * page_time / max(done, 1), 1)},
        "levels": stats["levels"],
    }
    with open(os.path.join(layer.work_dir, "last_bake_report.json"), "w") as f:
        json.dump(report, f, indent=1)
    log(f"{layer.name}: {len(present)} pages, {total_bytes / 1e6:.1f} MB, {t_end - t_start:.1f}s total")
    return report


def _present_keys_on_disk(out: str):
    keys = []
    for face in range(6):
        d = os.path.join(out, f"f{face}")
        if not os.path.isdir(d):
            continue
        for fn in sorted(os.listdir(d)):
            if fn.endswith(".pack"):
                with pack.PackReader(os.path.join(d, fn)) as r:
                    keys.extend(r.keys())
    return keys


def write_layer_json(layer: Layer, keys):
    counts, levels = {}, set()
    for k in keys:
        p = Page.from_key(k)
        counts[str(p.level)] = counts.get(str(p.level), 0) + 1
        levels.add(p.level)
    cfg = layer.cfg
    meta = {
        "name": layer.name,
        "kind": cfg["kind"],
        "format": "rgba8-deflate",
        "pageSize": PAGE_SIZE,
        "gutter": 8,
        "minLevel": layer.min_level,
        "maxLevel": layer.max_level,
        "priority": int(cfg["priority"]),
        "attribution": cfg["attribution"],
        "licence": cfg["licence"],
        "source": sorted(os.path.basename(p) for s in layer.sources for p in s.paths) or
                  [s.name for s in layer.sources],
        "built": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        "builderVersion": BUILDER_VERSION,
        # Extras beyond format.md v0; readers may ignore them.
        "colourEncoding": {"srgb": "sRGB", "reflectance": "sRGB (true-colour tone curve from reflectance)",
                           "srgb-grey": "R=G=B = sRGB-encoded brightness (GIBS overlay composited over black); decode as sRGB for linear"}[cfg.get("encoding", "srgb")],
        "alpha": "straight (not premultiplied); coverage",
        "pageCounts": counts,
        "presentLevels": sorted(levels),
        "coverageBounds": "inclusive",
        "datum": "lat/lon from WGS84 (EPSG:4326); NAD83 sources via PROJ's null datum shift",
    }
    if layer.cutouts:
        meta["cutouts"] = {"featherM": float(cfg.get("cutout_feather_m", 10.0)),
                           "polygons": [c.name for c in layer.cutouts]}
    if layer.lut is not None:
        meta["colourMatch"] = cfg.get("colour_match_to")
    with open(os.path.join(layer.out_dir, "layer.json"), "w") as f:
        json.dump(meta, f, indent=2)
