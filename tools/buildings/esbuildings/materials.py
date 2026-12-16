"""Per-building material choice and the remap of trim-band UVs into the site atlas (research 06 §5.3, M7b).

Pure functions only; texture_buildings.py does the IO.

Each merged mesh comes with the trim-band UVs both generators write (industrial wall, residential wall, tank skin,
concrete, roof strips; atlas.SRC_BANDS). Every triangle stays inside one source band, so its band says what the
surface is. The remap rewrites UVs per triangle class:

  walls     -> the building's wall trim (one of trims.TRIMS), U rescaled to the atlas's 256 m period
  tank skin -> the building's tank trim (stainless or white), same rescale
  concrete  -> the concrete trim
  roof      -> its photo crop (planar, with the photo's relief displacement folded in), or a palette cell
               (flat colour) for roofs without a photo or too small to hold one at a distance; tank and rocket
               caps take the tank trim

Vertices shared by triangles of different classes are split, so each class keeps its own UVs.
"""

from __future__ import annotations

import re
from dataclasses import dataclass, field

import numpy as np

from . import atlas as A
from . import trims as T

RESIDENTIAL = {"house", "detached", "apartments", "residential", "terrace", "semidetached_house", "bungalow",
               "dormitory", "hotel", "office", "commercial", "retail", "civic", "public", "school", "church"}
INDUSTRIAL = {"industrial", "warehouse", "hangar", "manufacture", "construction", "roof", "carport", "shed",
              "service", "transformer_tower", "garage", "garages", "storage_tank", "silo"}
DISPLAY_RE = re.compile(r"\b(B\d{1,2}|S\d{1,2}|SN\d{1,2}|Starhopper|HLS|Booster \d+|Ship \d+)\b", re.I)

# Roof surface values (AoRoughMetal) per kind of roof.
ROOF_ORM = {
    "metal": (0.45, 0.35),          # standing-seam / corrugated metal roofs of the industrial halls
    "membrane": (0.75, 0.0),        # bright flat membrane roofs
    "shingle": (0.85, 0.0),         # houses
    "aluminium": (0.30, 0.85),      # trailers
    "fabric": (0.80, 0.0),          # tents
    "concrete": (0.90, 0.0),
}

DEFAULT_ROOF_RGB = {            # sRGB, for roofs with no usable photo
    "industrial": (0.74, 0.75, 0.75),
    "residential": (0.30, 0.30, 0.31),
    "concrete": (0.60, 0.59, 0.56),
    "tank": (0.72, 0.73, 0.74),
}


@dataclass
class Choice:
    wall: str                   # trims key for walls
    tank: str                   # trims key for tank skin and caps
    roof_kind: str              # ROOF_ORM key
    category: str               # industrial / residential / tank / concrete
    reasons: list = field(default_factory=list)


def stable_unit(key: str, salt: str = "") -> float:
    """A repeatable 0..1 number per building."""
    return (T.hash_str(key + "|" + salt) % 10007) / 10007.0


def _hex_rgb(s: str):
    s = (s or "").strip()
    named = {"black": (0.1, 0.1, 0.1), "white": (0.9, 0.9, 0.9), "grey": (0.5, 0.5, 0.5), "gray": (0.5, 0.5, 0.5),
             "silver": (0.75, 0.75, 0.76), "darkgrey": (0.3, 0.3, 0.3), "darkgray": (0.3, 0.3, 0.3),
             "lightgrey": (0.8, 0.8, 0.8), "lightgray": (0.8, 0.8, 0.8), "beige": (0.85, 0.8, 0.65),
             "brown": (0.45, 0.3, 0.2), "red": (0.6, 0.2, 0.15), "blue": (0.2, 0.3, 0.55)}
    if s.lower() in named:
        return named[s.lower()]
    m = re.fullmatch(r"#?([0-9a-fA-F]{6})", s)
    if m:
        v = int(m.group(1), 16)
        return ((v >> 16) / 255.0, ((v >> 8) & 255) / 255.0, (v & 255) / 255.0)
    return None


def nearest_trim(rgb, candidates: list[str]) -> str:
    target = np.asarray(rgb, float)
    best, dist = candidates[0], 1e9
    for key in candidates:
        d = float(np.sum((np.asarray(T.TRIMS[T.TRIM_INDEX[key]].base) - target) ** 2))
        if d < dist:
            best, dist = key, d
    return best


def choose(key: str, name: str, tags: dict, kind: str, height_m: float, area_m2: float, src_wall_band: str | None,
           roof_lum: float | None) -> Choice:
    """Wall, tank and roof treatment from the OSM tags, the building's shape and the photo's roof brightness."""
    tags = tags or {}
    building = (tags.get("building") or tags.get("building:part") or "").lower()
    man_made = (tags.get("man_made") or "").lower()
    lname = (name or "").lower()
    shape = kind.split("/")[1] if "/" in kind else kind          # lod1/vtank/dome -> vtank; lod2/cylinder/... -> cylinder
    display = bool(DISPLAY_RE.search(name or "")) or tags.get("historic") == "monument" or building == "rocket"
    is_tank = shape in ("vtank", "htank", "cylinder") or man_made in ("storage_tank", "silo") or src_wall_band == "tank_skin"
    reasons = []

    # Tanks and rockets: stainless unless a lying tank (painted white GSE vessels).
    if display:
        tank = "tank_steel"
        reasons.append("display vehicle: stainless")
    elif shape == "htank":
        tank = "tank_white"
        reasons.append("horizontal tank: white paint")
    else:
        tank = "tank_steel"
    if shape == "sphere":
        return Choice("tank_white", "tank_white", "metal", "tank", ["painted spherical vessel"])
    if shape == "tower":
        return Choice("corr_dark", "tank_steel", "metal", "industrial", ["open steel frame"])
    if is_tank:
        return Choice(tank, tank, "metal", "tank", reasons + [f"tank ({shape or man_made})"])

    facade = _hex_rgb(tags.get("building:facade:colour") or tags.get("building:colour") or tags.get("facade:colour"))
    if src_wall_band == "concrete" or "bunker" in lname:
        return Choice("concrete", tank, "concrete", "concrete", reasons + ["concrete band / bunker"])
    if building == "static_caravan":
        return Choice("airstream", tank, "aluminium", "residential", reasons + ["static caravan: Airstream"])
    if building == "container":
        return Choice("container", tank, "metal", "industrial", reasons + ["container"])
    if "tent" in lname or building == "tent":
        return Choice("tent_white", tank, "fabric", "industrial", reasons + ["tent"])

    residential = building in RESIDENTIAL or (src_wall_band == "residential_wall" and building not in INDUSTRIAL)
    if residential:
        if facade is not None:
            wall = nearest_trim(facade, ["siding_black", "siding_white", "stucco_tan", "stucco_grey"])
            return Choice(wall, tank, "shingle", "residential", reasons + ["facade colour tag"])
        if building in ("office", "commercial", "retail", "civic", "public", "apartments", "hotel", "school"):
            wall = "stucco_grey" if stable_unit(key) < 0.6 else "stucco_tan"
            return Choice(wall, tank, "membrane", "residential", reasons + ["office/commercial: stucco"])
        u = stable_unit(key, "house")
        wall = "siding_black" if u < 0.45 else "siding_white" if u < 0.70 else "stucco_grey" if u < 0.85 else "stucco_tan"
        return Choice(wall, tank, "shingle", "residential", reasons + ["house: village mix"])

    # Industrial halls.
    if facade is not None:
        wall = nearest_trim(facade, ["corr_white", "corr_light", "corr_dark", "corr_black", "panel_white", "panel_grey"])
        return Choice(wall, tank, "metal", "industrial", reasons + ["facade colour tag"])
    if height_m >= 30:
        wall = "panel_white" if stable_unit(key, "tall") < 0.6 else "panel_grey"
        return Choice(wall, tank, "membrane", "industrial", reasons + ["tall bay: insulated panels"])
    if roof_lum is None:
        wall = "corr_white" if stable_unit(key, "ind") < 0.5 else "corr_light"
        reasons.append("no photo: white/light grey")
    elif roof_lum > 0.72:
        wall = "corr_white"
    elif roof_lum > 0.52:
        wall = "corr_light"
    elif roof_lum > 0.32:
        wall = "corr_dark"
    else:
        wall = "corr_black"
    roof_kind = "membrane" if (roof_lum or 0) > 0.75 and area_m2 > 1500 else "metal"
    return Choice(wall, tank, roof_kind, "industrial", reasons + [f"hall, roof luminance {roof_lum}"])


# ---------------------------------------------------------------- UV remap

CLS_WALL, CLS_TANK, CLS_CONCRETE, CLS_ROOF = 0, 1, 2, 3


@dataclass
class RoofMapping:
    """How roof vertices of one building get their UVs."""

    mode: str                      # "crop", "palette" or "trim"
    crop: object = None            # roofortho.RoofCrop (with to_px) when mode == "crop"
    slot: object = None            # atlas.Slot
    k: tuple = (0.0, 0.0)          # relief displacement per metre of height
    palette_uv: tuple = (0.0, 0.0)
    extent_m: float = 10.0         # half-size used to spread palette UVs (non-zero UV derivatives)
    trim: str = "tank_steel"


def triangle_classes(uv: np.ndarray, tris: np.ndarray) -> np.ndarray:
    """Per triangle: (source band index, class)."""
    vmean = uv[tris][:, :, 1].mean(axis=1)
    band = A.src_band_of(vmean)
    cls = np.select([band <= 1, band == 2, band == 3], [CLS_WALL, CLS_TANK, CLS_CONCRETE], CLS_ROOF)
    return band, cls


def roof_points(pos: np.ndarray, uv: np.ndarray, tris: np.ndarray) -> np.ndarray:
    """Vertex positions (KSA axes) used by roof-band triangles."""
    _, cls = triangle_classes(uv, tris)
    ids = np.unique(tris[cls == CLS_ROOF])
    return pos[ids]


def displaced_en(pos: np.ndarray, k) -> np.ndarray:
    """Photo position (east, north) of mesh vertices (KSA: x up, y east, z north): ground position + k * height."""
    h = np.maximum(pos[:, 0], 0.0)
    return np.stack([pos[:, 1] + k[0] * h, pos[:, 2] + k[1] * h], axis=-1)


def remap(pos: np.ndarray, nrm: np.ndarray, uv: np.ndarray, tris: np.ndarray, choice: Choice,
          roof: RoofMapping) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, dict]:
    """New (positions, normals, uvs, triangles) with atlas UVs, and counts per class."""
    pos = np.asarray(pos, np.float64)
    nrm = np.asarray(nrm, np.float64)
    uv = np.asarray(uv, np.float64)
    tris = np.asarray(tris, np.int64)
    band, cls = triangle_classes(uv, tris)
    # Split vertices per class: key = vertex * 4 + class.
    corner_cls = np.repeat(cls, 3)
    corner_band = np.repeat(band, 3)
    keys = tris.reshape(-1) * 4 + corner_cls
    uniq, first, inverse = np.unique(keys, return_index=True, return_inverse=True)
    src = uniq // 4
    vcls = uniq % 4
    vband = corner_band[first]
    new_pos, new_nrm, old_uv = pos[src], nrm[src], uv[src]
    new_uv = np.zeros_like(old_uv)
    counts = {}

    wall_i = T.TRIM_INDEX[choice.wall]
    tank_i = T.TRIM_INDEX[choice.tank]
    conc_i = T.TRIM_INDEX["concrete"]
    for c, trim_i in ((CLS_WALL, wall_i), (CLS_TANK, tank_i), (CLS_CONCRETE, conc_i)):
        m = vcls == c
        if not m.any():
            continue
        b0 = np.array([A.SRC_BANDS[A.SRC_BAND_NAMES[b]][0] for b in vband[m]])
        b1 = np.array([A.SRC_BANDS[A.SRC_BAND_NAMES[b]][1] for b in vband[m]])
        t = (old_uv[m, 1] - b0) / (b1 - b0)
        new_uv[m, 0] = old_uv[m, 0] * A.SRC_WALL_U_M / A.WALL_METRES_PER_U
        new_uv[m, 1] = A.trim_v(trim_i, t)
        counts[("wall", "tank", "concrete")[c]] = int(np.sum(cls == c))

    m = vcls == CLS_ROOF
    if m.any():
        counts["roof"] = int(np.sum(cls == CLS_ROOF))
        p = new_pos[m]
        if roof.mode == "crop":
            px = roof.crop.to_px(displaced_en(p, roof.k))
            cols, rows = roof.slot.w, roof.slot.h
            px[:, 0] = np.clip(px[:, 0], 0.0, cols)
            px[:, 1] = np.clip(px[:, 1], 0.0, rows)
            new_uv[m, 0] = (roof.slot.x + px[:, 0]) / A.WIDTH
            new_uv[m, 1] = (roof.slot.y + px[:, 1]) / A.HEIGHT
        elif roof.mode == "trim":
            # Tank and rocket caps: the tank trim, U along the source strip coordinate, the band's middle row.
            ti = T.TRIM_INDEX[roof.trim]
            new_uv[m, 0] = old_uv[m, 0] * A.SRC_ROOF_U_M / A.WALL_METRES_PER_U
            # Near the band's middle row, with a sliver of V from the position so no cap triangle (whose source U
            # may be constant along a ring) has a degenerate UV frame.
            new_uv[m, 1] = A.trim_mid_v(ti) + _spread(p, roof.extent_m)[:, 1] * (4.0 / A.HEIGHT)
            new_uv[m, 0] += _spread(p, roof.extent_m)[:, 0] * (4.0 / A.WIDTH)
        else:
            cu, cv = roof.palette_uv
            s = _spread(p, roof.extent_m)
            # +-1.5 texels about the cell centre: never sampled outside the 8x8 cell, but never a constant UV (the
            # game's cotangent frame divides by the UV derivatives).
            new_uv[m, 0] = cu + s[:, 0] * 1.5 / A.WIDTH
            new_uv[m, 1] = cv + s[:, 1] * 1.5 / A.HEIGHT
    new_tris = inverse.reshape(-1, 3)
    return new_pos, new_nrm, new_uv, new_tris, counts


def _spread(p: np.ndarray, extent: float) -> np.ndarray:
    """Planar east/north of vertices scaled to about -1..1 over the building."""
    extent = max(extent, 1.0)
    return np.clip(np.stack([p[:, 1], p[:, 2]], axis=-1) / extent, -1.0, 1.0)


def uv_region_problems(uv: np.ndarray, tris: np.ndarray, slots_by_px: list | None = None) -> list[str]:
    """Every triangle's UVs must lie in one atlas region: one trim band (any U), the palette, or one roof slot."""
    probs = []
    v = uv[tris][:, :, 1] * A.HEIGHT
    u = uv[tris][:, :, 0] * A.WIDTH
    vmin, vmax = v.min(axis=1), v.max(axis=1)
    in_trims = vmax <= A.TRIM_ROWS
    trim_band_ok = np.floor(vmin / T.BAND_PX) == np.floor(np.minimum(vmax, A.TRIM_ROWS - 1e-6) / T.BAND_PX)
    bad = in_trims & ~trim_band_ok
    if bad.any():
        probs.append(f"{int(bad.sum())} triangles span two trim bands")
    pal = (vmin >= A.PALETTE_ROW0) & (vmax <= A.ROOF_ROW0)
    if pal.any():
        cell_u = np.floor(u[pal] / A.CELL_PX)
        cell_v = np.floor(v[pal] / A.CELL_PX)
        spread = (cell_u.max(axis=1) != cell_u.min(axis=1)) | (cell_v.max(axis=1) != cell_v.min(axis=1))
        if spread.any():
            probs.append(f"{int(spread.sum())} palette triangles span two cells")
    roofs = vmin >= A.ROOF_ROW0
    if roofs.any() and slots_by_px is not None:
        umin, umax = u[roofs].min(axis=1), u[roofs].max(axis=1)
        vr0, vr1 = vmin[roofs], vmax[roofs]
        ok = np.zeros(int(roofs.sum()), bool)
        for s in slots_by_px:
            ok |= (umin >= s.x - 1e-3) & (umax <= s.x + s.w + 1e-3) & (vr0 >= s.y - 1e-3) & (vr1 <= s.y + s.h + 1e-3)
        if not ok.all():
            probs.append(f"{int((~ok).sum())} roof triangles outside their crop")
    straddle = ~in_trims & ~pal & ~roofs
    if straddle.any():
        probs.append(f"{int(straddle.sum())} triangles straddle atlas regions")
    if not np.isfinite(uv).all():
        probs.append("non-finite UVs")
    return probs
