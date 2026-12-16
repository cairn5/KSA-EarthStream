"""Building heights: OSM tag parsing, lidar nDSM statistics and class defaults.

Priority (research 01 section 2.5): OSM height / building:levels, then the nDSM
(USGS maximum surface height minus bare-earth DEM) inside the footprint, then a
default for the building class.
"""

from __future__ import annotations

import math
import re
from dataclasses import dataclass

import numpy as np

STOREY_M = 3.0

_FEET_INCHES = re.compile(r"^\s*(\d+(?:\.\d+)?)\s*'\s*(?:(\d+(?:\.\d+)?)\s*\")?\s*$")
_NUMBER_UNIT = re.compile(r"^\s*(-?\d+(?:[.,]\d+)?)\s*([a-zA-Z]*)\s*$")
_UNIT_M = {"": 1.0, "m": 1.0, "meter": 1.0, "meters": 1.0, "metre": 1.0, "metres": 1.0,
           "ft": 0.3048, "feet": 0.3048, "foot": 0.3048, "cm": 0.01, "km": 1000.0}


def parse_length(value: str | None) -> float | None:
    """Parse an OSM length ("50.3 m", "12", "30 ft", "12'6\"", "10,5") to metres, or None."""
    if value is None:
        return None
    s = str(value).strip().replace("~", "")
    if not s:
        return None
    m = _FEET_INCHES.match(s)
    if m:
        feet = float(m.group(1))
        inches = float(m.group(2) or 0.0)
        return (feet * 12.0 + inches) * 0.0254
    m = _NUMBER_UNIT.match(s)
    if not m:
        return None
    unit = m.group(2).lower()
    if unit not in _UNIT_M:
        return None
    v = float(m.group(1).replace(",", ".")) * _UNIT_M[unit]
    return v if math.isfinite(v) else None


def parse_levels(value: str | None) -> float | None:
    if value is None:
        return None
    try:
        v = float(str(value).strip().replace(",", "."))
    except ValueError:
        return None
    return v if v >= 0 else None


# Compass words used in roof:direction.
_COMPASS = {d: i * 22.5 for i, d in enumerate(
    "N NNE NE ENE E ESE SE SSE S SSW SW WSW W WNW NW NNW".split())}


def parse_direction(value: str | None) -> float | None:
    """roof:direction to degrees clockwise from north."""
    if value is None:
        return None
    s = str(value).strip().upper()
    if s in _COMPASS:
        return _COMPASS[s]
    try:
        return float(s) % 360.0
    except ValueError:
        return None


# Total height (ground to top) when nothing better is known. Values follow typical
# construction for each OSM building class; "yes" depends on the surrounding land use.
CLASS_DEFAULT_HEIGHT = {
    "house": 5.5, "detached": 6.0, "semidetached_house": 6.0, "residential": 6.0,
    "static_caravan": 3.5, "apartments": 12.0, "dormitory": 10.0, "hotel": 12.0,
    "garage": 3.0, "garages": 3.0, "shed": 2.8, "carport": 3.0, "roof": 4.0,
    "container": 2.6, "kiosk": 3.0, "hut": 3.0, "cabin": 3.5,
    "industrial": 10.0, "warehouse": 9.0, "hangar": 15.0, "manufacture": 10.0,
    "construction": 8.0, "office": 9.0, "commercial": 7.0, "retail": 6.0,
    "service": 4.0, "transformer_tower": 6.0, "bunker": 3.5,
    "public": 7.0, "civic": 7.0, "government": 8.0, "school": 7.0,
}
DEFAULT_YES_RESIDENTIAL = 5.0
DEFAULT_YES_INDUSTRIAL = 8.0


# A class default must not turn a pole-sized footprint (a vaporizer, a GSE box, a
# mapped post) into a 10 m column: defaults are capped at this many times the
# footprint's side length, but never below MIN_DEFAULT_M.
DEFAULT_ASPECT_CAP = 2.5
MIN_DEFAULT_M = 3.0


def class_default_height(tags: dict, industrial_context: bool, diameter: float | None = None,
                         area_m2: float | None = None) -> float:
    if tags.get("man_made") in ("storage_tank", "silo") and diameter:
        # Vertical tanks are usually about as tall as they are wide; small ones a bit taller.
        return max(3.0, min(25.0, diameter * 1.1))
    if tags.get("man_made") == "tower":
        return 30.0   # towers are tall and thin by nature: no footprint cap
    if "bunker" in (tags.get("name") or "").lower():
        h = CLASS_DEFAULT_HEIGHT["bunker"]   # "Power Bunker" is a low blast-proof block, not a 10 m hall
    else:
        b = tags.get("building") or tags.get("building:part") or "yes"
        if b in CLASS_DEFAULT_HEIGHT:
            h = CLASS_DEFAULT_HEIGHT[b]
        else:
            h = DEFAULT_YES_INDUSTRIAL if industrial_context else DEFAULT_YES_RESIDENTIAL
    if area_m2 is not None and area_m2 > 0:
        h = min(h, max(MIN_DEFAULT_M, DEFAULT_ASPECT_CAP * math.sqrt(area_m2)))
    return h


_NOTE_LEVELS = re.compile(r"(\d+)\s*-?\s*(?:stor(?:e)?y|stories|storeys|levels?|floors?|decks?)\b", re.I)


def levels_from_text(tags: dict) -> float | None:
    """Storeys stated in free text ("6-storey parking structure.") when building:levels is missing.

    Only read for multi-storey car parks, where mappers often put the deck count in a note.
    """
    if tags.get("parking") != "multi-storey":
        return None
    for k in ("note", "description"):
        m = _NOTE_LEVELS.search(tags.get(k) or "")
        if m and 0 < int(m.group(1)) < 50:
            return float(m.group(1))
    return None


@dataclass
class NdsmStats:
    count: int          # samples inside the (eroded) footprint with valid data
    p50: float
    p90: float
    p98: float
    max: float
    rejected: int       # samples thrown out as spikes (cranes, birds, wires)
    cover: float        # fraction of kept samples at least NDSM_MIN_STRUCTURE_M above ground
    height: float       # the robust height estimate
    flags: list[str]


def ndsm_height(values: np.ndarray, tower_like: bool = False) -> NdsmStats | None:
    """Robust structure height from nDSM samples inside one footprint.

    Spikes (a crane jib or the Pad A tower's crane reaching ~200 m beside a 10 m shed)
    are rejected with an upper fence at Q3 + 3*IQR + 2 m. The height is the 90th
    percentile of what is left, which sits near the roof line of flat and pitched roofs
    alike. Lattice towers return few hits on their frame, so they use the 98th percentile
    and skip the fence.
    """
    v = np.asarray(values, dtype=np.float64)
    v = v[np.isfinite(v)]
    if v.size < 3:
        return None
    flags: list[str] = []
    q1, q3 = np.percentile(v, [25, 75])
    fence = q3 + 3.0 * (q3 - q1) + 2.0
    kept = v if tower_like else v[v <= fence]
    rejected = int(v.size - kept.size)
    if rejected:
        flags.append(f"rejected {rejected} spike sample(s) above {fence:.1f} m")
    p50, p90, p98 = np.percentile(kept, [50, 90, 98])
    height = float(p98 if tower_like else p90)
    if float(v.max()) - height > 30.0:
        flags.append(f"tall spike {v.max():.0f} m (crane?)")
    cover = float(np.mean(kept >= NDSM_MIN_STRUCTURE_M))
    return NdsmStats(int(kept.size), float(p50), float(p90), float(p98), float(v.max()), rejected, cover,
                     height, flags)


# Below this the lidar saw no structure: built after early 2023, demolished, or a canopy.
NDSM_MIN_STRUCTURE_M = 1.5
# A roof standing in early 2023 covers most of its (eroded) footprint. When less than this
# fraction is raised, the raised samples are bushes, a slab being built, or a neighbour's
# edge; at Starbase that is typically a house or apartment block mapped after 2023 whose
# p90 would otherwise make it 2 m tall.
NDSM_MIN_COVER = 0.5
# Below this area a footprint is only a few lidar pixels across; its cover fraction is
# noise from the 1 m grid and the ~1-1.5 m WGS84/NAD83 offset, so the rule is skipped.
NDSM_COVER_MIN_AREA_M2 = 12.0
# Car parks: a deck is lower than a habitable storey.
PARKING_DECK_M = 3.0


@dataclass
class HeightDecision:
    height: float           # top above ground
    min_height: float       # bottom above ground (building:part hovering above the ground)
    roof_height: float | None  # part of `height` that is roof; None = untagged, the shape picks one
    source: str             # osm_height | osm_levels | ndsm | default (classify adds footprint)
    flags: list[str]


def decide_height(tags: dict, ndsm: NdsmStats | None, industrial_context: bool,
                  diameter: float | None = None, tower_like: bool = False,
                  area_m2: float | None = None) -> HeightDecision:
    flags: list[str] = []
    min_h = parse_length(tags.get("min_height"))
    if min_h is None:
        lv = parse_levels(tags.get("building:min_level"))
        min_h = lv * STOREY_M if lv is not None else 0.0
    roof_h = parse_length(tags.get("roof:height"))
    if roof_h is None:
        rl = parse_levels(tags.get("roof:levels"))
        roof_h = rl * STOREY_M if rl is not None else None

    h = parse_length(tags.get("height"))
    if tags.get("height") is not None and h is None:
        flags.append(f"unparsed height '{tags.get('height')}'")
    source = None
    if h is not None and h > 0:
        source = "osm_height"
    else:
        lv = parse_levels(tags.get("building:levels"))
        if lv is not None and lv > 0:
            h = lv * STOREY_M + (roof_h or 0.0)
            source = "osm_levels"
        else:
            lv = levels_from_text(tags)
            if lv is not None:
                h, source = lv * PARKING_DECK_M, "osm_levels"
                flags.append(f"{lv:.0f} levels read from the note (parking=multi-storey)")
    small = area_m2 is not None and area_m2 < NDSM_COVER_MIN_AREA_M2
    if source is None and ndsm is not None:
        if ndsm.height < NDSM_MIN_STRUCTURE_M:
            flags.append(f"nDSM {ndsm.height:.1f} m: no structure in the 2023 lidar")
        elif ndsm.cover < NDSM_MIN_COVER and not tower_like and not small:
            flags.append(f"nDSM p90 {ndsm.height:.1f} m but only {ndsm.cover:.0%} of the footprint raised: "
                         f"not standing in the 2023 lidar (or vegetation)")
        else:
            h, source = ndsm.height, "ndsm"
            flags.extend(ndsm.flags)
    if source is None:
        h, source = class_default_height(tags, industrial_context, diameter, area_m2), "default"

    if h <= min_h:
        flags.append(f"height {h:.1f} <= min_height {min_h:.1f}; using min_height + 1 m")
        h = min_h + 1.0
    if roof_h is not None and roof_h > h - min_h:
        flags.append(f"roof:height {roof_h:.1f} exceeds the part's height; clamped")
        roof_h = h - min_h
    return HeightDecision(float(h), float(min_h), float(roof_h) if roof_h is not None else None, source, flags)
