"""Render QA previews of generated building tiles over the NOAA 2022 orthophoto.

    D:\\KSAData\\venv\\Scripts\\python.exe preview_buildings.py [--out D:\\KSAData\\previews\\buildings]

Reads manifest.json and the LOD0 (or --lod 1) glbs, puts every vertex back on the
sphere through its tile anchor, and draws:
  * top-down views: shaded roofs at 85 % opacity over the imagery, footprint edges
    coloured by height source (OSM tag, nDSM, default) so misplacement and bad
    heights stand out;
  * oblique views: a painter's-algorithm render with Lambert shading on an
    imagery-textured ground plane.
Imagery files still downloading (*.part) are skipped; the ground is then plain grey.
"""

from __future__ import annotations

import argparse
import csv
import json
import logging
import math
import sys
from pathlib import Path

import matplotlib

matplotlib.use("Agg")
import matplotlib.pyplot as plt  # noqa: E402
import numpy as np  # noqa: E402
from matplotlib.collections import PolyCollection  # noqa: E402
from matplotlib.lines import Line2D  # noqa: E402

sys.path.insert(0, str(Path(__file__).resolve().parent))
from esbuildings.geo import EARTH_RADIUS_M, TangentFrame  # noqa: E402
from esbuildings.glb import read_glb, read_glb_meshes  # noqa: E402
from esbuildings.paths import DATA  # noqa: E402

log = logging.getLogger("preview")
SUN = np.array([-0.45, 0.35, 0.82])          # from the north-west, high (east, north, up)
SUN = SUN / np.linalg.norm(SUN)
SOURCE_COLOURS = {"osm_height": "#2f7de1", "osm_levels": "#22b5c9", "ndsm": "#2fbf4a", "footprint": "#b05be0",
                  "default": "#e8422f"}
BAND_COLOURS = [(0.62, 0.66, 0.70), (0.86, 0.80, 0.68), (0.93, 0.94, 0.95), (0.70, 0.69, 0.66), (0.55, 0.55, 0.57)]
# Manifest v2 (merged set): what each building was made from.
MERGED_COLOURS = {"lod2": (0.95, 0.62, 0.20), "lod1": (0.75, 0.78, 0.82)}
MERGED_EDGES = {"lod2": "#ff9a1f", "lod1": "#3fa7ff"}


def load_scene(build_dir: Path, lod: int):
    """All tiles' triangles in the site frame: (east, north, height above the sphere)."""
    man = json.loads((build_dir / "manifest.json").read_text(encoding="utf-8"))
    site = TangentFrame(man["site"]["origin"]["lat"], man["site"]["origin"]["lon"])
    s_ax = site.axes
    tris_all, nrm_all, v_all = [], [], []
    for t in man["tiles"]:
        lod_entry = next(l for l in t["lods"] if l["lod"] == lod)
        if lod_entry["triangles"] == 0:
            continue
        pos, nrm, uv, tris, _ = read_glb(build_dir / lod_entry["file"])
        anchor = TangentFrame(t["anchor"]["lat"], t["anchor"]["lon"])
        a_ax = anchor.axes
        ccf = anchor.origin + pos.astype(np.float64) @ a_ax          # rows: up, east, north
        rel = ccf - site.origin
        e, n = rel @ s_ax[1], rel @ s_ax[2]
        h = np.linalg.norm(ccf, axis=1) - EARTH_RADIUS_M
        p = np.stack([e, n, h], axis=1)
        nn = nrm.astype(np.float64) @ a_ax                             # to CCF
        nn = np.stack([nn @ s_ax[1], nn @ s_ax[2], nn @ s_ax[0]], axis=1)
        tris_all.append(p[tris])
        nrm_all.append(nn[tris].mean(axis=1))
        v_all.append(uv[tris, 1].mean(axis=1))
    tris, nrms, vs = np.concatenate(tris_all), np.concatenate(nrm_all), np.concatenate(v_all)
    # The preview has no depth test against the ground image, so leave out what is buried
    # (foundation rows end at the base, about h = 0 at Starbase).
    above = tris[:, :, 2].max(axis=1) > 0.05
    return man, site, tris[above], nrms[above], vs[above]


def load_scene_v2(build_dir: Path, lod: int):
    """Manifest v2: every building's mesh of that LOD (LOD0 if it has no other), placed through its own anchor.

    Each building's x = 0 is put at its own NAVD88 ground (groundNavd88M), so the preview shows the merged set
    over the imagery as datum B would; v is replaced by the source category (2 = LoD2, 3 = LoD1) for colouring.
    """
    man = json.loads((build_dir / "manifest.json").read_text(encoding="utf-8"))
    site = TangentFrame(man["site"]["origin"]["lat"], man["site"]["origin"]["lon"])
    s_ax = site.axes
    meshes = {}
    for t in man["tiles"]:
        for name, pos, nrm, uv, tris, _, _ in read_glb_meshes(build_dir / t["file"]):
            meshes[name] = (pos, nrm, tris)
    tris_all, nrm_all, src_all = [], [], []
    for b in man["buildings"]:
        entry = {m["lod"]: m for m in b["meshes"]}
        m = entry.get(lod) or entry.get(0)
        pos, nrm, tris = meshes[m["mesh"]]
        anchor = TangentFrame(b["anchor"]["lat"], b["anchor"]["lon"])
        a_ax = anchor.axes
        ground = b["groundNavd88M"] or 0.0
        ccf = anchor.origin + (pos.astype(np.float64) + [ground, 0.0, 0.0]) @ a_ax
        rel = ccf - site.origin
        e, n = rel @ s_ax[1], rel @ s_ax[2]
        h = np.linalg.norm(ccf, axis=1) - EARTH_RADIUS_M
        p = np.stack([e, n, h], axis=1)
        nn = nrm.astype(np.float64) @ a_ax
        nn = np.stack([nn @ s_ax[1], nn @ s_ax[2], nn @ s_ax[0]], axis=1)
        tris_all.append(p[tris])
        nrm_all.append(nn[tris].mean(axis=1))
        src_all.append(np.full(len(tris), 2.0 if b["source"] == "lod2" else 3.0))
    tris, nrms, vs = np.concatenate(tris_all), np.concatenate(nrm_all), np.concatenate(src_all)
    above = tris[:, :, 2].max(axis=1) > 0.05
    return man, site, tris[above], nrms[above], vs[above]


def footprint_lines_v2(man: dict, site: TangentFrame):
    """Manifest v2 footprints (simplified, about each anchor), grouped by source."""
    out: dict[str, list[np.ndarray]] = {}
    for b in man["buildings"]:
        if not b["footprint"]:
            continue
        anchor = TangentFrame(b["anchor"]["lat"], b["anchor"]["lon"])
        xy = np.asarray(b["footprint"] + b["footprint"][:1], dtype=np.float64)
        lat, lon = anchor.unproject_en(xy[:, 0], xy[:, 1])
        e, n = site.project_en(lat, lon)
        out.setdefault(b["source"], []).append(np.stack([e, n], axis=1))
    return out


def band_index(v: np.ndarray) -> np.ndarray:
    return np.clip(np.where(v >= 0.5, 4, np.floor(v / 0.125)), 0, 4).astype(int)


def shade(normals: np.ndarray, v: np.ndarray) -> np.ndarray:
    nl = normals / np.maximum(np.linalg.norm(normals, axis=1, keepdims=True), 1e-9)
    lam = np.clip(nl @ SUN, 0.0, 1.0)
    if v.size and v.min() >= 2.0:   # merged set: v carries the source category
        base = np.where((v == 2.0)[:, None], MERGED_COLOURS["lod2"], MERGED_COLOURS["lod1"])
    else:
        base = np.asarray(BAND_COLOURS)[band_index(v)]
    return np.clip(base * (0.35 + 0.65 * lam)[:, None], 0, 1)


class Imagery:
    """Orthophoto resampled onto a site-frame grid (nearest pixel of a decimated read)."""

    def __init__(self, folders: list[Path]):
        paths = []
        for f in folders:
            if f.exists():
                paths += [p for p in f.glob("*.tif") if not p.name.endswith(".part")]
        self.paths = sorted(paths)

    def grid(self, site: TangentFrame, e0, e1, n0, n1, res):
        import rasterio
        import rasterio.windows
        from pyproj import Transformer
        from rasterio.enums import Resampling

        w, h = int(math.ceil((e1 - e0) / res)), int(math.ceil((n1 - n0) / res))
        img = np.full((h, w, 3), 0.45)
        flat = img.reshape(-1, 3)
        filled = np.zeros(w * h, dtype=bool)
        ee, nn = np.meshgrid(e0 + (np.arange(w) + 0.5) * res, n1 - (np.arange(h) + 0.5) * res)
        lat, lon = site.unproject_en(ee.ravel(), nn.ravel())
        for path in self.paths:
            with rasterio.open(path) as ds:
                x, y = Transformer.from_crs("EPSG:4326", ds.crs, always_xy=True).transform(lon, lat)
                x, y = np.asarray(x), np.asarray(y)
                l, b, r, tp = ds.bounds
                inside = (x >= l) & (x < r) & (y > b) & (y <= tp) & ~filled
                if not inside.any():
                    continue
                # Read a decimated window at about the output resolution (COG overviews make this cheap).
                win = ds.window(x[inside].min(), y[inside].min(), x[inside].max(), y[inside].max())
                win = win.round_offsets().round_lengths().intersection(
                    rasterio.windows.Window(0, 0, ds.width, ds.height))
                scale = max(1.0, res / abs(ds.transform.a))
                ow, oh = max(1, int(win.width / scale)), max(1, int(win.height / scale))
                arr = ds.read([1, 2, 3], window=win, out_shape=(3, oh, ow), resampling=Resampling.average)
                inv = ~ds.window_transform(win)
            cols = inv.a * x[inside] + inv.b * y[inside] + inv.c
            rows = inv.d * x[inside] + inv.e * y[inside] + inv.f
            cols = np.clip((cols * ow / win.width).astype(int), 0, ow - 1)
            rows = np.clip((rows * oh / win.height).astype(int), 0, oh - 1)
            px = arr[:, rows, cols].T / 255.0
            # NOAA tiles are zero outside their footprint; leave those pixels for the next file.
            ok = px.sum(axis=1) > 0
            idx = np.flatnonzero(inside)[ok]
            flat[idx] = px[ok]
            filled[idx] = True
        return img, bool(filled.any())


def topdown(path: Path, title: str, site, tris, nrms, vs, imagery: Imagery, bounds, res, footprints):
    e0, e1, n0, n1 = bounds
    img, have_img = imagery.grid(site, e0, e1, n0, n1, res)
    cx = tris[:, :, 0].mean(axis=1)
    cy = tris[:, :, 1].mean(axis=1)
    sel = (cx > e0 - 50) & (cx < e1 + 50) & (cy > n0 - 50) & (cy < n1 + 50)
    t, nr, v = tris[sel], nrms[sel], vs[sel]
    up = nr[:, 2] > 0.05   # roofs and upward faces are what a nadir view sees
    t, nr, v = t[up], nr[up], v[up]
    order = np.argsort(t[:, :, 2].max(axis=1))
    fig_w = 12.0
    fig = plt.figure(figsize=(fig_w, fig_w * (n1 - n0) / (e1 - e0)), dpi=150)
    ax = fig.add_axes([0, 0, 1, 1])
    ax.imshow(img, extent=(e0, e1, n0, n1), interpolation="bilinear")
    ax.add_collection(PolyCollection(t[order][:, :, :2], facecolors=shade(nr[order], v[order]), edgecolors="none",
                                     alpha=0.85))
    for src, polys in footprints.items():
        for xy in polys:
            ax.plot(xy[:, 0], xy[:, 1], color={**SOURCE_COLOURS, **MERGED_EDGES}.get(src, "magenta"), lw=0.6)
    ax.set_xlim(e0, e1)
    ax.set_ylim(n0, n1)
    ax.set_axis_off()
    merged = set(footprints) <= set(MERGED_EDGES)
    legend = MERGED_EDGES if merged else SOURCE_COLOURS
    handles = [Line2D([], [], color=c, lw=2, label=k) for k, c in legend.items()]
    ax.legend(handles=handles, loc="lower left", fontsize=7,
              title="building source" if merged else "footprint: height source", title_fontsize=7)
    ax.text(0.01, 0.99, f"{title}\n{'NOAA 2022 25 cm' if have_img else 'no imagery yet'}; east/north metres from OLM A",
            transform=ax.transAxes, va="top", fontsize=8, color="white",
            bbox=dict(facecolor="black", alpha=0.5, pad=3))
    fig.savefig(path)
    plt.close(fig)
    log.info("wrote %s (%d triangles)", path, len(t))


def oblique(path: Path, title: str, site, tris, nrms, vs, imagery: Imagery, target, azimuth_deg, elevation_deg,
            distance, fov_deg=40.0, width=1800, height=1100):
    """Perspective view looking at `target` (east, north, up) from the given azimuth (compass) and elevation."""
    az, el = math.radians(azimuth_deg), math.radians(elevation_deg)
    target = np.asarray(target, dtype=float)
    # Camera sits opposite the viewing direction.
    fwd = np.array([math.sin(az) * math.cos(el), math.cos(az) * math.cos(el), -math.sin(el)])
    cam = target - fwd * distance
    right = np.cross(fwd, [0.0, 0.0, 1.0])
    right /= np.linalg.norm(right)
    upv = np.cross(right, fwd)
    f = 0.5 * width / math.tan(math.radians(fov_deg) / 2)

    def project(p):
        d = p - cam
        z = d @ fwd
        return np.stack([d @ right / np.maximum(z, 1e-3) * f + width / 2,
                         height / 2 - d @ upv / np.maximum(z, 1e-3) * f], axis=-1), z

    # Ground: cast a ray per (sub-sampled) pixel onto h = 0 and look the imagery up there.
    step = 2
    px, py = np.meshgrid(np.arange(0, width, step) + 0.5, np.arange(0, height, step) + 0.5)
    rays = (fwd[None, None, :] + ((px - width / 2) / f)[..., None] * right[None, None, :]
            - ((py - height / 2) / f)[..., None] * upv[None, None, :])
    tt = -cam[2] / np.where(rays[..., 2] < -1e-6, rays[..., 2], np.nan)
    ge, gn = cam[0] + tt * rays[..., 0], cam[1] + tt * rays[..., 1]
    finite = np.isfinite(ge)
    span = 0.0
    if finite.any():
        span = max(np.nanmax(np.abs(ge[finite] - target[0])), np.nanmax(np.abs(gn[finite] - target[1])))
    span = min(span, 4000.0)
    res = max(0.5, span / 1500.0)
    e0, e1, n0, n1 = target[0] - span, target[0] + span, target[1] - span, target[1] + span
    img, have_img = imagery.grid(site, e0, e1, n0, n1, res)
    sky = np.array([0.62, 0.74, 0.88])
    ground = np.tile(sky, px.shape + (1,))
    ok = finite & (ge > e0) & (ge < e1) & (gn > n0) & (gn < n1)
    ci = ((ge[ok] - e0) / res).astype(int).clip(0, img.shape[1] - 1)
    ri = ((n1 - gn[ok]) / res).astype(int).clip(0, img.shape[0] - 1)
    ground[ok] = img[ri, ci]

    centres = tris.mean(axis=1)
    view = (centres - cam) @ fwd
    keep = (view > 1.0) & (np.linalg.norm(centres[:, :2] - target[:2], axis=1) < span)
    t, nr, v, depth = tris[keep], nrms[keep], vs[keep], view[keep]
    facing = np.einsum("ij,j->i", nr, -fwd) > -0.05   # cull back faces
    t, nr, v, depth = t[facing], nr[facing], v[facing], depth[facing]
    order = np.argsort(-depth)
    scr, _ = project(t[order].reshape(-1, 3))
    scr = scr.reshape(-1, 3, 2)
    fog = np.clip((depth[order] - 0.3 * distance) / (6.0 * distance), 0, 0.6)[:, None]
    cols = shade(nr[order], v[order]) * (1 - fog) + sky * fog

    fig = plt.figure(figsize=(width / 150, height / 150), dpi=150)
    ax = fig.add_axes([0, 0, 1, 1])
    ax.imshow(ground, extent=(0, width, height, 0), interpolation="bilinear")
    ax.add_collection(PolyCollection(scr, facecolors=cols, edgecolors=cols, linewidths=0.15))
    ax.set_xlim(0, width)
    ax.set_ylim(height, 0)
    ax.set_axis_off()
    ax.text(0.01, 0.99, f"{title}\nlooking {azimuth_deg:.0f} deg, {elevation_deg:.0f} deg down, {distance:.0f} m"
            f"{'' if have_img else '; no imagery yet'}", transform=ax.transAxes, va="top", fontsize=8, color="white",
            bbox=dict(facecolor="black", alpha=0.5, pad=3))
    fig.savefig(path)
    plt.close(fig)
    log.info("wrote %s (%d triangles)", path, len(t))


def footprint_lines(build_dir: Path, site: TangentFrame, osm_path: Path):
    """Footprint outlines (site frame) grouped by height source, from buildings.csv + the OSM extract."""
    from esbuildings.osm import OsmExtract
    sources = {}
    with open(build_dir / "buildings.csv", encoding="utf-8") as f:
        for row in csv.DictReader(f):
            sources[row["osm"]] = row["height_source"]
    osm = OsmExtract.load(osm_path)
    fps, _ = osm.footprints()
    out: dict[str, list[np.ndarray]] = {}
    for fp in fps:
        src = sources.get(fp.key)
        if src is None:
            continue
        for poly in getattr(fp.outline_ll, "geoms", [fp.outline_ll]):
            xy = np.asarray(poly.exterior.coords)
            e, n = site.project_en(xy[:, 1], xy[:, 0])
            out.setdefault(src, []).append(np.stack([e, n], axis=1))
    return out


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--build", type=Path, default=DATA / "buildings/starbase")
    ap.add_argument("--out", type=Path, default=DATA / "previews/buildings")
    ap.add_argument("--osm", type=Path, default=DATA / "raw/osm/starbase_osm_map_20261212.json")
    ap.add_argument("--imagery", type=Path, nargs="*",
                    default=[DATA / "raw/imagery/noaa_14632"])
    ap.add_argument("--lod", type=int, default=0)
    args = ap.parse_args(argv)
    logging.basicConfig(level=logging.INFO, format="%(levelname)s %(message)s")
    args.out.mkdir(parents=True, exist_ok=True)

    version = json.loads((args.build / "manifest.json").read_text(encoding="utf-8")).get("version", 1)
    if version >= 2:
        man, site, tris, nrms, vs = load_scene_v2(args.build, args.lod)
        fps = footprint_lines_v2(man, site)
    else:
        man, site, tris, nrms, vs = load_scene(args.build, args.lod)
        fps = footprint_lines(args.build, site, args.osm)
    imagery = Imagery(args.imagery)
    log.info("%d triangles; imagery files: %s", len(tris), [p.name for p in imagery.paths] or "none")

    # Overview of the main cluster: a few sheds mapped ~4 km south would otherwise leave
    # most of the picture empty (they are still in the tiles and the CSV).
    all_e, all_n = tris[:, :, 0].ravel(), tris[:, :, 1].ravel()
    pad = 100.0
    e_lo, e_hi = np.percentile(all_e, [0.5, 99.5])
    n_lo, n_hi = np.percentile(all_n, [0.5, 99.5])
    overview = (e_lo - pad, e_hi + pad, n_lo - pad, n_hi + pad)
    views = {
        "overview": (overview, 2.0),
        "launch_site": ((-450.0, 250.0, -200.0, 300.0), 0.35),
        "build_site": ((-3950.0, -3100.0, -1750.0, -850.0), 0.5),
        "village": ((-3050.0, -2450.0, -1000.0, 0.0), 0.5),
    }
    sfx = f"_lod{args.lod}" if version < 2 else f"_merged_lod{args.lod}"
    for name, (b, res) in views.items():
        topdown(args.out / f"top_{name}{sfx}.png", f"EarthStream buildings: {name} (LOD{args.lod}, top-down)",
                site, tris, nrms, vs, imagery, b, res, fps)
    obliques = {
        "launch_site": ((-150.0, 60.0, 0.0), 30.0, 28.0, 650.0),
        "build_site": ((-3450.0, -1150.0, 0.0), 210.0, 25.0, 700.0),
        "village": ((-2750.0, -450.0, 0.0), 120.0, 30.0, 600.0),
    }
    for name, (target, az, el, dist) in obliques.items():
        oblique(args.out / f"oblique_{name}{sfx}.png", f"EarthStream buildings: {name} (LOD{args.lod})",
                site, tris, nrms, vs, imagery, target, az, el, dist)


if __name__ == "__main__":
    main()
