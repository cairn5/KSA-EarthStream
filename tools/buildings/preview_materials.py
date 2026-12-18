"""Offline renders of the textured Starbase buildings (M7b), before and after, with no game.

    D:\\KSAData\\venv\\Scripts\\python.exe tools\\buildings\\preview_materials.py [--out D:\\KSAData\\previews\\buildings]

A small software rasteriser of our own: perspective camera, z-buffer, perspective-correct UVs, bilinear atlas
sampling (mip 0, U wrapping as the game's repeat sampler), Lambert sun plus a GGX-flavoured highlight driven by the
AoRoughMetal map, and a ground plane textured with the same orthophoto (no shadows, no normal map). Each view is
written twice: "before" with the plain M7a material (uniform light grey) and "after" with the site atlas, plus a
side-by-side sheet. Buildings stand at x = 0 on a flat ground, so this checks materials, not placement.
"""

from __future__ import annotations

import argparse
import json
import logging
import math
import sys
import time
from dataclasses import dataclass
from pathlib import Path

import numpy as np

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
from esbuildings.atlas import linear_to_srgb, srgb_to_linear  # noqa: E402
from esbuildings.geo import TangentFrame  # noqa: E402
from esbuildings.glb import read_glb_meshes  # noqa: E402
from esbuildings.roofortho import Mosaic  # noqa: E402
from esbuildings.paths import DATA  # noqa: E402

log = logging.getLogger("preview-materials")
SUN = np.array([-0.35, -0.45, 0.82])             # east, north, up: high sun from the south-west (afternoon)
SUN = SUN / np.linalg.norm(SUN)


@dataclass
class View:
    name: str
    eye: tuple[float, float, float]      # site east, north, up (m)
    target: tuple[float, float, float]
    fov_deg: float = 55.0


VIEWS = [
    View("build-site-600m", (-2950, -1550, 380), (-3330, -1050, 10)),
    View("megabay-street-40m", (-3300, -1180, 40), (-3420, -1060, 30), 65),
    View("village-150m", (-2520, -560, 150), (-2700, -380, 0)),
    View("starfactory-250m", (-3000, -1150, 250), (-3220, -950, 10)),
    View("launch-site-500m", (-50, -200, 300), (-300, 150, 10)),
]


def stock_pad_intersects(b):
    from shapely.geometry import Point, Polygon
    frame = TangentFrame(b["anchor"]["lat"], b["anchor"]["lon"])
    point = Point(*frame.project_en(28.60829876577433, -80.60412690984597))
    footprint = Polygon(b["footprint"]) if len(b["footprint"]) >= 3 else Point(0, 0)
    return footprint.distance(point) <= 108.3 + 5


def load_scene(set_dir: Path, lod: int = 0, stock_pad=False):
    man = json.loads((set_dir / "manifest.json").read_text(encoding="utf-8"))
    site = TangentFrame(man["site"]["origin"]["lat"], man["site"]["origin"]["lon"])
    s_ax = site.axes
    meshes = {}
    for t in man["tiles"]:
        for name, pos, nrm, uv, tris, _, _ in read_glb_meshes(set_dir / t["file"]):
            meshes[name] = (pos, nrm, uv, tris)
    P, N, UV, T = [], [], [], []
    base = 0
    for b in man["buildings"]:
        if stock_pad and man["set"] == "lc39a" and stock_pad_intersects(b):
            continue
        entry = {m["lod"]: m for m in b["meshes"]}
        m = entry.get(lod) or entry.get(0)
        pos, nrm, uv, tris = meshes[m["mesh"]]
        a_ax = TangentFrame(b["anchor"]["lat"], b["anchor"]["lon"]).axes
        anchor = TangentFrame(b["anchor"]["lat"], b["anchor"]["lon"]).origin
        ccf = anchor + pos.astype(np.float64) @ a_ax
        rel = ccf - site.origin
        p = np.stack([rel @ s_ax[1], rel @ s_ax[2], pos[:, 0].astype(np.float64)], axis=1)
        nn = nrm.astype(np.float64) @ a_ax
        nn = np.stack([nn @ s_ax[1], nn @ s_ax[2], nn @ s_ax[0]], axis=1)
        P.append(p)
        N.append(nn)
        UV.append(uv.astype(np.float64))
        T.append(tris + base)
        base += len(p)
    return man, site, np.concatenate(P), np.concatenate(N), np.concatenate(UV), np.concatenate(T)


def look_at(eye, target):
    eye, target = np.asarray(eye, float), np.asarray(target, float)
    f = target - eye
    f /= np.linalg.norm(f)
    r = np.cross(f, [0, 0, 1.0])
    r /= np.linalg.norm(r)
    u = np.cross(r, f)
    return np.stack([r, u, f])             # rows: right, up, forward


def sample_bilinear(img: np.ndarray, u: np.ndarray, v: np.ndarray, wrap_u: bool = True) -> np.ndarray:
    h, w = img.shape[:2]
    x = u * w - 0.5
    y = np.clip(v * h - 0.5, 0, h - 1.001)
    x0 = np.floor(x).astype(np.int64)
    y0 = np.floor(y).astype(np.int64)
    fx, fy = (x - x0)[:, None], (y - y0)[:, None]
    if wrap_u:
        xa, xb = x0 % w, (x0 + 1) % w
    else:
        xa, xb = np.clip(x0, 0, w - 1), np.clip(x0 + 1, 0, w - 1)
    ya, yb = y0, np.minimum(y0 + 1, h - 1)
    return (img[ya, xa] * (1 - fx) * (1 - fy) + img[ya, xb] * fx * (1 - fy) + img[yb, xa] * (1 - fx) * fy
            + img[yb, xb] * fx * fy)


def ground_image(mosaics: list[Mosaic], site: TangentFrame, box, mpp: float) -> np.ndarray:
    e0, n0, e1, n1 = box
    es = np.arange(e0, e1, mpp)
    ns = np.arange(n1, n0, -mpp)
    E, N = np.meshgrid(es, ns)
    lat, lon = site.unproject_en(E, N)
    out = np.full(E.shape + (3,), 0.55)
    have = np.zeros(E.shape, bool)
    for m in mosaics:
        rgb, ok = m.sample(lat, lon, footprint_px=mpp / m.native_m)
        take = ok & ~have
        out[take] = rgb[take]
        have |= ok
    return out


def render(view: View, scene, albedo_lin, orm, ground, ground_box, ground_mpp, size=(1280, 720), ss=2, sun_gain=2.6):
    _, _, P, N, UV, T = scene
    W, H = size[0] * ss, size[1] * ss
    R = look_at(view.eye, view.target)
    eye = np.asarray(view.eye, float)
    focal = 0.5 * W / math.tan(math.radians(view.fov_deg) / 2)
    cam = (P - eye) @ R.T                   # x right, y up, z forward
    near = 1.0
    z = cam[:, 2]
    sx = W / 2 + focal * cam[:, 0] / np.maximum(z, 1e-6)
    sy = H / 2 - focal * cam[:, 1] / np.maximum(z, 1e-6)
    colour = np.zeros((H, W, 3), np.float32)
    depth = np.full((H, W), np.inf, np.float32)

    # Sky and ground: per pixel ray against the plane up = 0.
    px, py = np.meshgrid(np.arange(W) + 0.5, np.arange(H) + 0.5)
    d = (R[0][None, None, :] * ((px - W / 2) / focal)[..., None] + R[1][None, None, :] * (-(py - H / 2) / focal)[..., None]
         + R[2][None, None, :])
    t = np.where(d[..., 2] < -1e-6, -eye[2] / np.minimum(d[..., 2], -1e-6), np.inf)
    hit = np.isfinite(t)
    t = np.where(hit, t, 0)
    ge = eye[0] + t * d[..., 0]
    gn = eye[1] + t * d[..., 1]
    e0, n0, e1, n1 = ground_box
    gi = ((n1 - gn) / ground_mpp).astype(np.int64)
    gj = ((ge - e0) / ground_mpp).astype(np.int64)
    inside = hit & (gi >= 0) & (gj >= 0) & (gi < ground.shape[0]) & (gj < ground.shape[1])
    sky = np.array([0.36, 0.55, 0.85]) * (0.7 + 0.3 * np.clip(py / H, 0, 1))[..., None]
    colour[:] = srgb_to_linear(sky)
    gcol = np.full((H, W, 3), srgb_to_linear(np.array([0.62, 0.58, 0.50])))
    gcol[inside] = srgb_to_linear(ground[gi[inside], gj[inside]])
    haze = 1 - np.exp(-np.where(hit, t, 0) / 12000.0)
    colour[hit] = (gcol[hit] * (1 - haze[hit, None]) + srgb_to_linear(np.array([0.75, 0.80, 0.88])) * haze[hit, None])
    depth[hit] = (t * (d @ R[2]))[hit]

    # Buildings.
    fn = N[T].mean(axis=1)
    fn /= np.maximum(np.linalg.norm(fn, axis=1, keepdims=True), 1e-9)
    keep = (z[T] > near).all(axis=1)
    centres = P[T].mean(axis=1)
    keep &= np.einsum("ij,ij->i", fn, eye - centres) > 0            # back faces
    tri_idx = np.flatnonzero(keep)
    view_dir_all = eye - centres
    for ti in tri_idx:
        ia, ib, ic = T[ti]
        xs = np.array([sx[ia], sx[ib], sx[ic]])
        ys = np.array([sy[ia], sy[ib], sy[ic]])
        x0, x1 = int(max(0, math.floor(xs.min()))), int(min(W - 1, math.ceil(xs.max())))
        y0, y1 = int(max(0, math.floor(ys.min()))), int(min(H - 1, math.ceil(ys.max())))
        if x1 < x0 or y1 < y0:
            continue
        area = (xs[1] - xs[0]) * (ys[2] - ys[0]) - (xs[2] - xs[0]) * (ys[1] - ys[0])
        if abs(area) < 1e-9:
            continue
        gx, gy = np.meshgrid(np.arange(x0, x1 + 1) + 0.5, np.arange(y0, y1 + 1) + 0.5)
        w0 = ((xs[1] - gx) * (ys[2] - gy) - (xs[2] - gx) * (ys[1] - gy)) / area
        w1 = ((xs[2] - gx) * (ys[0] - gy) - (xs[0] - gx) * (ys[2] - gy)) / area
        w2 = 1 - w0 - w1
        m = (w0 >= 0) & (w1 >= 0) & (w2 >= 0)
        if not m.any():
            continue
        iz = np.array([1 / z[ia], 1 / z[ib], 1 / z[ic]])
        wz = w0[m] * iz[0] + w1[m] * iz[1] + w2[m] * iz[2]
        zz = 1 / wz
        yy, xx = gy[m].astype(np.int64), gx[m].astype(np.int64)
        closer = zz < depth[yy, xx]
        if not closer.any():
            continue
        yy, xx, zz = yy[closer], xx[closer], zz[closer]
        b0, b1, b2 = (w0[m][closer] * iz[0]) * zz, (w1[m][closer] * iz[1]) * zz, (w2[m][closer] * iz[2]) * zz
        uv = b0[:, None] * UV[ia] + b1[:, None] * UV[ib] + b2[:, None] * UV[ic]
        if albedo_lin is None:
            alb = np.full((len(zz), 3), 0.6)
            ao, rough, metal = np.ones(len(zz)), np.full(len(zz), 0.7), np.zeros(len(zz))
        else:
            alb = sample_bilinear(albedo_lin, uv[:, 0], uv[:, 1])
            o = sample_bilinear(orm, uv[:, 0], uv[:, 1])
            ao, rough, metal = o[:, 0], o[:, 1], o[:, 2]
        n = fn[ti]
        v = view_dir_all[ti] / np.linalg.norm(view_dir_all[ti])
        ndl = max(float(n @ SUN), 0.0)
        h = (SUN + v) / np.linalg.norm(SUN + v)
        ndh = max(float(n @ h), 0.0)
        a2 = np.maximum(rough ** 4, 1e-4)
        dterm = a2 / (math.pi * ((ndh * ndh) * (a2 - 1) + 1) ** 2)
        f0 = 0.04 * (1 - metal)[:, None] + alb * metal[:, None]
        spec = f0 * (dterm * 0.25 * ndl)[:, None]
        sky_amb = 0.35 * (0.6 + 0.4 * n[2])
        diff = alb * (1 - metal)[:, None] * (ndl * sun_gain + sky_amb)
        env = f0 * 0.35                                    # crude sky reflection so metal is not black
        col = (diff + spec * (3.0 * sun_gain / 2.6) + env) * ao[:, None]
        haze = 1 - np.exp(-zz / 12000.0)
        col = col * (1 - haze[:, None]) + srgb_to_linear(np.array([0.75, 0.80, 0.88])) * haze[:, None]
        colour[yy, xx] = col
        depth[yy, xx] = zz
    out = linear_to_srgb(np.clip(colour / (1 + 0.15 * colour), 0, 1))
    out = out.reshape(size[1], ss, size[0], ss, 3).mean(axis=(1, 3))
    return (np.clip(out, 0, 1) * 255).astype(np.uint8)


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--set", type=Path, default=DATA / "buildings/starbase_merged2")
    ap.add_argument("--out", type=Path, default=DATA / "previews/buildings")
    ap.add_argument("--noaa", type=Path, default=DATA / "raw/imagery/noaa_14632")
    ap.add_argument("--naip", type=Path, default=DATA / "raw/imagery/naip_2024")
    ap.add_argument("--stock-pad", action="store_true", help="Apply the LC-39A stock pad keep-out to the preview")
    ap.add_argument("--views", default="", help="comma-separated view names (default: all)")
    ap.add_argument("--width", type=int, default=1280)
    args = ap.parse_args(argv)
    logging.basicConfig(level=logging.INFO, format="%(levelname)s %(message)s")
    from PIL import Image
    t0 = time.time()
    scene = load_scene(args.set, stock_pad=args.stock_pad)
    site = scene[1]
    mat = json.loads((args.set / "materials" / "materials.json").read_text(encoding="utf-8"))
    tex = mat["textures"]
    albedo = srgb_to_linear(np.asarray(Image.open(args.set / "materials" / tex["diffuse"]["png"]).convert("RGB"),
                                       np.float32) / 255.0)
    orm_small = np.asarray(Image.open(args.set / "materials" / tex["aoRoughMetal"]["png"]).convert("RGB"), np.float32) / 255.0
    orm = np.asarray(Image.fromarray((orm_small * 255).astype(np.uint8)).resize(albedo.shape[1::-1], Image.NEAREST),
                     np.float32) / 255.0
    mosaics = [m for m in (Mosaic("noaa", sorted(args.noaa.glob("*.tif"))), Mosaic("naip", sorted(args.naip.glob("*.tif"))))
               if m.rasters]
    args.out.mkdir(parents=True, exist_ok=True)
    pick = {v for v in args.views.split(",") if v}
    sheets = []
    size = (args.width, args.width * 9 // 16)
    views = VIEWS
    if scene[0]["set"] == "lc39a":
        views = [View("lc39a", (-160, -425, 445), (100, -8, 28), 50),
                 View("lc39a-hangar", (-65, -605, 43), (0, -465, 11), 58),
                 View("lc39a-tanks", (-520, 140, 50), (-390, 240, 10), 55)]
    for view in views:
        if pick and view.name not in pick:
            continue
        cx, cy = view.target[0], view.target[1]
        reach = 1600.0 if view.eye[2] >= 300 else 900.0
        box = (cx - reach, cy - reach, cx + reach, cy + reach)
        gmpp = 1.0 if view.eye[2] >= 300 else 0.5
        ground = ground_image(mosaics, site, box, gmpp)
        before = render(view, scene, None, None, ground, box, gmpp, size)
        after = render(view, scene, albedo, orm, ground, box, gmpp, size)
        Image.fromarray(before).save(args.out / f"materials_{view.name}_before.png")
        Image.fromarray(after).save(args.out / f"materials_{view.name}_after.png")
        sheets.append(np.concatenate([before, after], axis=1))
        log.info("%s rendered (%.0f s so far)", view.name, time.time() - t0)
    if sheets:
        sheet = np.concatenate(sheets, axis=0)
        Image.fromarray(sheet).resize((sheet.shape[1] // 2, sheet.shape[0] // 2)).save(
            args.out / "materials_sheet.jpg", quality=88)
    for m in mosaics:
        m.close()
    log.info("wrote %s in %.0f s", args.out, time.time() - t0)
    return 0


if __name__ == "__main__":
    sys.exit(main())
