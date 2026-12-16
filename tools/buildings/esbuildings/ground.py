"""Paint only reviewed building silhouettes and the dark pixels of their shadow corridors.

All coordinates here are in metres, east and north of the site origin. A displacement
is where the *photo* shows the roof, never an adjustment to a mesh anchor.
"""
from dataclasses import dataclass

import numpy as np
from scipy import ndimage as ndi
from shapely.affinity import translate
from shapely.geometry import Polygon, box
from shapely.ops import unary_union
from rasterio.features import rasterize
from rasterio.transform import from_origin

STEP = .5

# Frame-by-frame checks against the original flights. Each entry is the measured
# displacement to the photographed top and the end of the visible shadow.
# No shadow corridor where the receiving surface cannot be identified reliably.
OFFSETS = {
    "way/475501780": ((10, 3.5), (57, 22)),      # Cape integration hangar
    "way/1445875980": ((82, 51), (205, 84)),     # integration tower
    "way/153125071": ((5, 5), (45, 19)),         # west sphere
    "way/153125073": ((11, 7), (44, 18)),
    "way/510015142": ((2, 1), None),
    "way/577551222": ((4, 1.5), None),
    "way/984432804": ((-35, 0), (-112, 72)),  # Mega Bay, NAIP
    "way/1174313744": ((-37.5, 1), (-112, 72)),
    "way/1207227015": ((46, -3), (-182, 112)),   # Pad B, NAIP
    "way/1193021635": ((2, -2.5), (-18, 27)),
    "relation/20322867": ((-4, -2), None),
}
# Sites which changed after the ground flight. Grade the mapped base only.
NEW_BASES = {"way/1413320503", "way/1252887571",
             "way/1498624693", "way/1498624694", "relation/20589023"}
# Fixed, disjoint regions. Each has one ground source. Avoid changing anything
# around the protected launch surfaces or extending a site into the surrounding town.
REGIONS = {
    "lc39a": [
        ("hangar", (-142, -840, 153, -345), "milton2024"),
        ("east", (120, -260, 555, 340), "milton2024"),
        ("west", (-488, 120, -277, 315), "milton2024"),
    ],
    "starbase": [
        ("factory", (-3750, -1660, -2820, -590), "naip2024"),
        ("assembly", (-2740, -428, -2490, -190), "noaa2022"),
        ("pad-b", (-594, -16, -250, 255), "naip2024"),
    ],
}


@dataclass
class Patch:
    name: str
    west: float
    north: float
    original: np.ndarray
    rgb: np.ndarray
    alpha: np.ndarray
    keys: list

    def composite(self):
        w = self.alpha[..., None]
        return self.original * (1-w) + self.rgb * w


def sweep(poly, shift):
    """Exact sweep of polygon edges, retaining courtyards and concavities."""
    dx, dy = shift
    pieces = [poly, translate(poly, dx, dy)]
    pts = list(poly.exterior.coords)
    for a, b in zip(pts, pts[1:]):
        quad = Polygon([a, b, (b[0]+dx, b[1]+dy), (a[0]+dx, a[1]+dy)])
        if quad.area > .001:
            pieces.append(quad)
    return unary_union(pieces)


def masks(buildings, rules, region, photo):
    roofs, shadows, pads, towers, keys = [], [], [], [], []
    bounds = box(*region)
    for b in buildings:
        key = b["osm"]
        if key not in rules or len(b["footprint"]) < 3:
            continue
        poly = Polygon(np.asarray(b["footprint"]) + b["siteEN"])
        if not bounds.contains(poly) or not poly.is_valid:
            continue
        rule = rules[key]
        if key in OFFSETS:
            shift, shadow = OFFSETS[key]
            if "/tower/" in b["kind"]:
                towers.append(sweep(poly, shift).buffer(3))
            else:
                roofs.append(sweep(poly, shift).buffer(2))
            if shadow:
                # The Mega Bay shadow crosses the marsh at an angle to the bay.
                width = 12 if key == "way/984432804" else 5
                shadows.append(sweep(poly, shadow).buffer(width))
        elif key in NEW_BASES or (photo == "milton2024" and "/htank/" in b["kind"]
                                 and (rule["lidar90"] or 0) < 2):
            pads.append(poly.buffer(1.25, join_style="mitre"))
            if key in {"way/1315228817", "way/1315228818", "way/1315228819"}:
                shadows.append(sweep(poly, (13, 5)).buffer(3))
        elif (rule["roof"] == photo and b["areaM2"] >= 120 and
              .65*b["heightM"] <= (rule["lidar90"] or 0) <= 1.35*b["heightM"]):
            shift = np.array(rule["k"]) * b["heightM"]
            roofs.append(sweep(poly, shift).buffer(1))
            if key == "way/1174316205" and photo == "naip2024":
                shadows.append(sweep(poly, (-16, 10)).buffer(2))
            if photo == "noaa2022":
                shadows.append(sweep(poly, (-b["heightM"], 1.45*b["heightM"])).buffer(1))
        else:
            continue
        keys.append(key)
    return roofs, shadows, pads, towers, keys


def restore(rgb, valid, roof, shadow, pad, tower):
    """Reconstruct paving from clean nearby samples. Keep shadow detail and hue."""
    lum = rgb @ np.array([.213, .715, .072], np.float32)
    neutral = (rgb.max(axis=2) - rgb.min(axis=2) < .08) & (lum > .56) & (lum < .88)
    donors = neutral & valid & ~ndi.binary_dilation(roof | shadow | pad | tower, iterations=5)
    if donors.sum() < 100:
        raise ValueError("Too few exposed paving samples")
    # Local means on a coarse lattice keep roads and painted lines out of the fill.
    global_colour = np.median(rgb[donors], axis=0)
    def coarse(values):
        return ndi.gaussian_filter(ndi.uniform_filter(values.astype('f'), 12)[::12, ::12], 2)
    weight = coarse(donors)
    local = np.stack([(coarse(rgb[..., c]*donors) + .035*global_colour[c]) /
                      (weight + .035) for c in range(3)], axis=-1)
    ground = ndi.zoom(local, (12, 12, 1), order=1)[:len(rgb), :rgb.shape[1]]
    # Subtle aggregate and broad wear rather than a featureless block.
    rng = np.random.default_rng(39)
    noise = rng.standard_normal(lum.shape, dtype=np.float32)
    ground += (.012 * noise + .13 * ndi.gaussian_filter(noise, 4))[..., None]
    # Preserve surface detail. Recover luminance from nearby sunlit pixels, including
    # the grass beside the towers. Do not turn those strips into paving.
    dark = np.clip((.49 - lum) / .15, 0, 1) * shadow
    lit = valid & ~(shadow | roof | pad | tower)
    support = coarse(lit)
    colour = np.stack([(coarse(rgb[..., c]*lit) + .005*global_colour[c]) /
                       (support + .005) for c in range(3)], axis=-1)
    target = ndi.zoom(colour, (12, 12, 1), order=1)[:len(rgb), :rgb.shape[1]]
    detail = rgb - ndi.gaussian_filter(rgb, (3, 3, 0))
    lifted = np.clip(target + np.clip(detail*1.3, -.13, .13), 0, 1)
    shade = ndi.gaussian_filter(dark, .85) * .98
    # Tall open frames lean well beyond the apron onto grass. Extend the
    # surroundings across the silhouette, retaining changes of land cover.
    if tower.any():
        blend = ndi.gaussian_filter(tower.astype("f"), 3)
        ground = ground*(1-blend[..., None]) + (target + noise[..., None]*.018)*blend[..., None]
    cover = ndi.gaussian_filter((roof | pad).astype("f"), 1.15)
    cover = np.maximum(cover, ndi.gaussian_filter(tower.astype("f"), 2.5))
    alpha = cover + shade * (1-cover)
    colour = (ground * cover[..., None] + lifted * (shade*(1-cover))[..., None])
    colour /= np.maximum(alpha[..., None], 1e-6)
    alpha[~valid | (alpha < .01)] = 0
    return np.clip(colour, 0, 1).astype('f'), alpha


def make_patch(frame, buildings, rules, name, region, photo):
    west, south, east, north = region
    roofs, shadows, pads, towers, keys = masks(buildings, rules, region, photo.name)
    shape = (int((north-south)/STEP), int((east-west)/STEP))
    def mask(polys):
        if not polys:
            return np.zeros(shape, bool)
        return rasterize(polys, out_shape=shape, transform=from_origin(west, north, STEP, STEP),
                         dtype="uint8").astype(bool)
    rgb = np.zeros((*shape, 3), np.float32)
    ok = np.zeros(shape, bool)
    for row in range(0, shape[0], 192):
        y, x = np.mgrid[row:min(row+192, shape[0]), :shape[1]]
        lat, lon = frame.unproject_en(west+(x+.5)*STEP, north-(y+.5)*STEP)
        rgb[row:row+192], ok[row:row+192] = photo.sample(lat, lon)
    colour, alpha = restore(rgb, ok, mask(roofs), mask(shadows), mask(pads), mask(towers))
    # Feather at the domain boundary even if a long shadow crosses the edge.
    y, x = np.ogrid[:shape[0], :shape[1]]
    edge = np.minimum(np.minimum(y, shape[0]-1-y), np.minimum(x, shape[1]-1-x))
    if name == "factory":
        # Replace the earlier flight throughout the campus, feathering at the NAIP cutline.
        colour = rgb*(1-alpha[..., None]) + colour*alpha[..., None]
        alpha = np.clip(ndi.distance_transform_edt(ok)/32, 0, 1).astype("f")
    alpha *= np.clip(edge/8, 0, 1)
    return Patch(name, west, north, rgb, colour, alpha, keys)


def write_comparison(patch, path):
    import matplotlib.pyplot as plt
    fig, axes = plt.subplots(1, 2, figsize=(12, 6), layout="constrained")
    for ax, data, title in zip(axes, [patch.original, patch.composite()], ["Source aerial", "Ground under models"]):
        ax.imshow(data)
        ax.set_title(title)
        ax.axis("off")
    fig.supxlabel("NOAA NGS / USDA NAIP    |    (c) OpenStreetMap contributors (ODbL)", fontsize=9)
    fig.savefig(path, dpi=125)
    plt.close(fig)
