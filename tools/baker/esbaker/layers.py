"""Layer definitions: config, source discovery, cut-outs and the final 8-bit encoding."""
from __future__ import annotations

import glob
import hashlib
import json
import os
import re
import tomllib
from dataclasses import dataclass, field

import numpy as np

from . import colour, geom
from .sources import GibsTileSource, ReflectanceSource, RGB8Source, Source

SEA_FILL_FIELD = "sea_fill.npz"   # per layer, under fields/: water.sea_fill_field (same file in every layer)

# Profile of the open-sea sand fill (layers.toml [sea_fill] overrides these; a layer's own `sea_fill` table
# overrides that). Distances in metres, seaward of the waterline unless said otherwise.
SEA_FILL_DEFAULTS = {
    "inland_m": [40.0, 80.0],        # the fill stops this far landward (ramp), under the photo
    "alpha_m": [500.0, 1600.0],      # coverage 1 -> 0 (smoothstep) ...
    "alpha_noise_m": 400.0,          # ... with the ramp shifted by up to this much by ground noise
    "colour_mode": "stock_luma",     # "stock_luma": stock hue brightened towards the beach; "beach": beach colour
    "luma_strength": 0.5,            # stock_luma: how far towards the beach's luminance at the waterline
    "luma_gain_max": 4.0,
    "colour_m": [0.0, 1100.0],       # colour -> plain stock (smoothstep) ...
    "colour_noise_m": 350.0,         # ... likewise shifted by noise
    "noise_wavelengths_m": [3000.0, 1500.0, 750.0, 375.0, 190.0],
    "noise_gain": 0.6,
    # mode "seabed" (heights release): the fill is the sea bed under the carved water, not sand over stock land.
    "mode": "sand",
    "offshore_field": None,          # seabed: bake_heights.py's offshore.npz (sea ramp, water distance from land, signed distance)
    "seabed_m": [0.0, 700.0],        # seabed: beach colour -> seabed_colour over this water distance from land
    "seabed_colour": [0.010, 0.014, 0.017],
    # seabed depth colouring: with `seabed_height_root` set, depth comes from the baked height layer instead of the
    # water-distance proxy, and the colour is beach + (deep - beach) * (1 - exp(-depth / seabed_efold_m)).
    "seabed_height_root": None,
    "seabed_efold_m": 3.0,
    "seabed_deep_colour": [0.010, 0.030, 0.045],
}


def depth_colour(beach, deep, depth_m, efold_m: float):
    """Sea-bed colour at depth: the beach colour at 0 m, the deep colour with depth, exponential (e-folding efold_m)."""
    w = np.exp(-np.clip(np.asarray(depth_m, np.float64), 0.0, None) / float(efold_m))[..., None]
    return (np.asarray(deep, np.float32) + (np.asarray(beach, np.float32) - np.asarray(deep, np.float32)) * w).astype(np.float32)


def surf_keep(sdist_m, keep_m, texel_m: float = 0.0):
    """Weight of the photo's open-sea pixels: 1 up to keep_m[0] seaward of the waterline, 0 from keep_m[1]; land (sdist > 0) is 1.
    sdist_m is the signed distance, land positive."""
    from .fields import filtered_smoothstep
    return 1.0 - filtered_smoothstep(float(keep_m[0]), float(keep_m[1]), -np.asarray(sdist_m, np.float64), texel_m)


TOOL_DIR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
CONFIG_DIR = os.path.join(TOOL_DIR, "config")
DEFAULT_CONFIG = os.path.join(CONFIG_DIR, "layers.toml")


def load_config(path: str = DEFAULT_CONFIG) -> dict:
    with open(path, "rb") as f:
        return tomllib.load(f)


@dataclass
class Cutout:
    """A lat/lon polygon inside which a layer's alpha fades to 0 over `feather_m`."""
    name: str
    ring_latlon: np.ndarray  # (N, 2) lat, lon

    def factor(self, lat, lon, feather_m: float, texel_m: float = 0.0) -> np.ndarray:
        from .fields import filtered_smoothstep
        d = self.signed_distance(lat, lon)
        # Fully cut inside the polygon, fully kept `feather_m` outside it; prefiltered over the texel.
        if texel_m <= 0:
            return geom.smoothstep(0.0, feather_m, d)
        return filtered_smoothstep(0.0, feather_m, d, texel_m)

    def signed_distance(self, lat, lon) -> np.ndarray:
        """Metres to the outline: negative inside the polygon, positive outside."""
        lat0, lon0 = self.ring_latlon.mean(axis=0)
        px, py = geom.to_local(self.ring_latlon[:, 0], self.ring_latlon[:, 1], lat0, lon0)
        x, y = geom.to_local(lat, lon, lat0, lon0)
        return geom.signed_distance(x, y, np.stack([px, py], -1))


@dataclass
class Layer:
    name: str
    cfg: dict
    paths: dict
    sources: list = field(default_factory=list)
    cutouts: list = field(default_factory=list)
    # Blending inputs (research 04), all functions of ground position; see load_fields().
    edge: object = None          # fields.GroundField: inward distance to the footprint edge (m)
    shore: object = None         # fields.GroundField: signed distance to the open-sea shoreline (m, land +)
    shores: list = field(default_factory=list)  # own shore field plus borrowed ones (cfg shore_from)
    gains: list = field(default_factory=list)   # 3-channel multiplicative gain fields (outside = 1)
    global_fit: np.ndarray | None = None        # (3, 2) per-channel gain, offset in display-linear
    fill_field: object = None    # fields.GroundField: the open-sea sand fill (water.sea_fill_field channels)
    offshore: object = None      # fields.GroundField: the height layer's offshore ramp (seabed fill only)
    field_digests: dict = field(default_factory=dict)

    @property
    def min_level(self) -> int:
        return int(self.cfg["min_level"])

    @property
    def max_level(self) -> int:
        return int(self.cfg["max_level"])

    @property
    def out_dir(self) -> str:
        return os.path.join(self.paths["pyramid"], self.name)

    @property
    def work_dir(self) -> str:
        return os.path.join(self.paths["work"], self.name)

    @property
    def fields_dir(self) -> str:
        return os.path.join(self.work_dir, "fields")

    def params_hash(self) -> str:
        """Everything except the sources that changes page content. Part of each page's signature."""
        from . import BUILDER_VERSION
        blob = json.dumps({
            "v": BUILDER_VERSION, "cfg": self.cfg,
            "cut": [c.ring_latlon.round(9).tolist() for c in self.cutouts],
            "fields": self.field_digests,
            "global": None if self.global_fit is None else np.round(self.global_fit, 6).tolist(),
        }, sort_keys=True, default=str)
        return hashlib.sha1(blob.encode()).hexdigest()[:16]

    # ---- blending fields -------------------------------------------------------------
    def load_fields(self, require: bool = False, need_fill: bool | None = None):
        """Loads whatever `bake.py fields` / `bake.py fit` produced for this layer."""
        from .fields import GroundField, file_digest
        self.edge = self.shore = None
        self.shores = []
        self.gains, self.global_fit, self.field_digests = [], None, {}
        self.fill_field = self.offshore = None
        d = self.fields_dir

        def load(fn):
            p = os.path.join(d, fn)
            if not os.path.exists(p):
                return None
            self.field_digests[fn] = file_digest(p)
            return GroundField.load(p)

        if float(self.cfg.get("feather_m", 0)) > 0:
            self.edge = load("edge.npz")
            if self.edge is None and require:
                raise FileNotFoundError(f"{self.name}: edge field missing; run `bake.py fields {self.name}`")
        if self.cfg.get("water_cut", "none") != "none":
            self.shore = load("shore.npz")
            if self.shore is None and require:
                raise FileNotFoundError(f"{self.name}: shore field missing; run `bake.py fields {self.name}`")
        if self.shore is not None:
            self.shores.append(self.shore)
        # Borrowed waterlines (Landsat): another layer's open-sea field cuts this layer too, so a coarse layer's
        # blocky coast does not show seaward of the fine layers' waterline where the fine layers are sea-cut.
        for other in self.cfg.get("shore_from", []):
            p = os.path.normpath(os.path.join(self.paths["work"], other, "fields", "shore.npz"))
            if not os.path.exists(p):
                if require:
                    raise FileNotFoundError(f"{self.name}: borrowed shore field {p} missing; run `bake.py fields {other}`")
                continue
            self.field_digests[f"shore:{other}"] = file_digest(p)
            self.shores.append(GroundField.load(p))
        if self.cfg.get("sea_fill"):
            self.fill_field = load(SEA_FILL_FIELD)
            if self.fill_field is None and (require if need_fill is None else need_fill):
                raise FileNotFoundError(f"{self.name}: {SEA_FILL_FIELD} missing; run `bake.py fit`")
            prof = self.sea_fill_profile()
            if prof["mode"] == "seabed":
                p = prof["offshore_field"]
                if p and os.path.exists(p):
                    self.field_digests["offshore"] = file_digest(p)
                    self.offshore = GroundField.load(p)
                elif require or need_fill:
                    raise FileNotFoundError(f"{self.name}: offshore field {p} missing; run bake_heights.py prepare")
        fit_path = os.path.join(d, "colour_fit.json")
        if os.path.exists(fit_path):
            self.field_digests["colour_fit.json"] = file_digest(fit_path)
            with open(fit_path) as f:
                fit = json.load(f)
            if fit.get("global") is not None:
                self.global_fit = np.asarray(fit["global"], np.float32)
            for fn in fit.get("gain_fields", []):
                g = load(fn)
                if g is not None:
                    self.gains.append(g)
        return self

    def alpha_factor(self, lat, lon, texel_m: float) -> np.ndarray:
        """feather x open-sea cut x cutouts at the texels, each prefiltered over the texel."""
        from .fields import filtered_smoothstep
        f = np.ones(np.shape(lat), np.float64)
        if self.edge is not None:
            w = float(self.cfg["feather_m"])
            f *= filtered_smoothstep(0.0, w, self.edge.sample(lat, lon), texel_m)
        if self.shores and self.cfg.get("water_cut") == "sea_surf":
            # keep the photo's open sea for the surf zone only (the sea bed fill shows beyond)
            for shore in self.shores:
                f *= surf_keep(shore.sample(lat, lon), self.cfg.get("surf_keep_m", [200.0, 500.0]), texel_m)
        elif self.shores:
            ws = float(self.cfg.get("water_feather_m", 10.0))
            for shore in self.shores:
                f *= filtered_smoothstep(-0.5 * ws, 0.5 * ws, shore.sample(lat, lon), texel_m)
        if self.cutouts:
            f *= self.cut_factor(lat, lon, texel_m)
        return f

    def sea_fill_profile(self) -> dict | None:
        """The fill parameters: SEA_FILL_DEFAULTS, then layers.toml [sea_fill], then the layer's own table."""
        sf = self.cfg.get("sea_fill")
        if not sf:
            return None
        return {**SEA_FILL_DEFAULTS, **(sf if isinstance(sf, dict) else {})}

    def _fill_terms(self, lat, lon, texel_m: float):
        """(field channels, seaward distance, colour noise, alpha noise) at the points."""
        from .fields import ground_noise
        p = self.sea_fill_profile()
        f = self.fill_field.sample(lat, lon)
        x, y = self.fill_field.georef.forward(np.asarray(lon, np.float64), np.asarray(lat, np.float64))
        wl, gain = p["noise_wavelengths_m"], float(p["noise_gain"])
        n_alpha = ground_noise(x, y, wl, seed=1, gain=gain, texel_m=texel_m)
        n_colour = ground_noise(x, y, wl, seed=2, gain=gain, texel_m=texel_m)
        return p, f, -f[..., 0].astype(np.float64), n_colour, n_alpha

    def sea_fill_alpha(self, lat, lon, texel_m: float) -> np.ndarray | None:
        """Coverage of the open-sea sand fill (cfg `sea_fill`), or None when the layer has none.

        1 from `inland_m` landward of the waterline (where the photo still covers the ground, so no sand is
        ever painted inland) out to `alpha_m[0]` at sea, then a smoothstep to 0 at `alpha_m[1]`. The ramp is
        shifted by up to `alpha_noise_m` of band-limited ground noise, so its iso-lines wander instead of
        running parallel to the beach; the noise is faded in over the first alpha_m[0] metres, so the fill
        is always 1 at the waterline. Times the along-shore weight of the field (it fades over a few km
        towards the ends of the coastline) and the footprint feather. Like every alpha factor it is a
        function of ground position, prefiltered over the texel (the noise loses the octaves the texel
        cannot hold).
        """
        from .fields import filtered_smoothstep, smoothstep
        if not self.cfg.get("sea_fill") or self.fill_field is None:
            return None
        if self.sea_fill_profile()["mode"] == "seabed":
            return self._seabed_alpha(lat, lon, texel_m)
        p, f, s, _, n = self._fill_terms(lat, lon, texel_m)
        a0, a1 = (float(v) for v in p["alpha_m"])
        lo, hi = (float(v) for v in p["inland_m"])
        shifted = s + float(p["alpha_noise_m"]) * n * smoothstep(0.0, a0, s)
        out = 1.0 - filtered_smoothstep(a0, a1, shifted, texel_m)
        out *= filtered_smoothstep(-hi, -lo, s, texel_m)        # landward stop: 0 at hi inland, 1 at lo inland
        out *= np.clip(f[..., 7], 0.0, 1.0)
        if self.edge is not None:
            out *= filtered_smoothstep(0.0, float(self.cfg["feather_m"]), self.edge.sample(lat, lon), texel_m)
        return np.clip(out, 0.0, 1.0)

    def _seabed_alpha(self, lat, lon, texel_m: float) -> np.ndarray:
        """Seabed fill coverage: the height layer's offshore ramp (1 within 10 km of the real coast, 0 by 20 km), stopped
        landward at `inland_m` from the waterline like the sand fill, times the Landsat footprint feather."""
        from .fields import filtered_smoothstep
        p = self.sea_fill_profile()
        off = self.offshore.sample(lat, lon)
        lo, hi = (float(v) for v in p["inland_m"])
        out = np.clip(off[..., 0], 0.0, 1.0).astype(np.float64)
        out *= filtered_smoothstep(-hi, -lo, off[..., 2], texel_m)
        if self.edge is not None:
            out *= filtered_smoothstep(0.0, float(self.cfg["feather_m"]), self.edge.sample(lat, lon), texel_m)
        return np.clip(out, 0.0, 1.0)

    def _seabed_colour(self, lat, lon, texel_m: float = 0.0) -> np.ndarray:
        from .fields import smoothstep
        p = self.sea_fill_profile()
        f = self.fill_field.sample(lat, lon)
        dist = self.offshore.sample(lat, lon)[..., 1]
        t = smoothstep(float(p["seabed_m"][0]), float(p["seabed_m"][1]), dist)[..., None]
        dark = np.asarray(p["seabed_colour"], np.float32)
        beach = f[..., 1:4]
        if p.get("seabed_height_root"):
            col = depth_colour(beach, p["seabed_deep_colour"], self._seabed_depth(lat, lon, texel_m), p["seabed_efold_m"])
            return np.where((f[..., 7] > 0.01)[..., None], col, np.asarray(p["seabed_deep_colour"], np.float32)).astype(np.float32)
        # The beach colour field only exists along the mapped coast (f[..., 7] is its weight): elsewhere it is all sea bed.
        t = np.where((f[..., 7] > 0.01)[..., None], t, 1.0)
        return (beach + (dark - beach) * t).astype(np.float32)

    def _seabed_depth(self, lat, lon, texel_m: float) -> np.ndarray:
        """Water depth (m, >= 0) from the baked height layer; deep where the layer has no data (far offshore)."""
        from .heights import PyramidReader
        p = self.sea_fill_profile()
        rd = getattr(self, "_hreader", None)
        if rd is None:
            rd = self._hreader = PyramidReader(p["seabed_height_root"])
        lvl = int(np.clip(round(np.log2(1.0e7 / 256.0 / max(texel_m, 1.0))), 8, 12))
        lat, lon = np.asarray(lat, np.float64), np.asarray(lon, np.float64)
        h, c = rd.height_at_latlon(lvl, lat, lon)
        return np.where(np.isfinite(h) & (c > 0.5), np.clip(-h, 0.0, None), 1.0e3)

    def sea_fill_colour(self, lat, lon, texel_m: float = 0.0) -> np.ndarray:
        """Display-linear RGB of the fill: the beach colour at the waterline, turning into the stock colour map's
        colour over `colour_m` (noise-shifted by up to `colour_noise_m`), so where the fill thins out it is
        already the colour the game draws there without imagery."""
        from .fields import smoothstep
        if self.fill_field is None:
            raise FileNotFoundError(f"{self.name}: {SEA_FILL_FIELD} missing; run `bake.py fit`")
        if self.sea_fill_profile()["mode"] == "seabed":
            return self._seabed_colour(lat, lon, texel_m)
        p, f, s, n, _ = self._fill_terms(lat, lon, texel_m)
        c0, c1 = (float(v) for v in p["colour_m"])
        shifted = s + float(p["colour_noise_m"]) * n * smoothstep(0.0, max(c1, 1.0), s)
        t = smoothstep(c0, c1, shifted)[..., None]
        beach, stock = f[..., 1:4], f[..., 4:7]
        if p.get("colour_mode", "beach") == "stock_luma":
            # The stock colour brightened to the beach's luminance, fading to plain stock: the hue stays the
            # ground's own, so under the stock biome detail (which multiplies it per channel) it reads as a
            # sandier version of the same ground rather than a tinted one.
            luma = np.array([0.2126, 0.7152, 0.0722], np.float32)
            k = (beach @ luma) / np.maximum(stock @ luma, 1e-4)
            k = 1.0 + (np.clip(k, 0.0, float(p.get("luma_gain_max", 4.0))) - 1.0) * float(p.get("luma_strength", 1.0))
            return (stock * (k[..., None] + (1.0 - k[..., None]) * t)).astype(np.float32)
        return (beach + (stock - beach) * t).astype(np.float32)

    def cut_factor(self, lat, lon, texel_m: float = 0.0) -> np.ndarray | None:
        if not self.cutouts:
            return None
        f = np.ones(np.shape(lat))
        feather = float(self.cfg.get("cutout_feather_m", 10.0))
        for c in self.cutouts:
            f = np.minimum(f, c.factor(lat, lon, feather, texel_m))
        return f

    # ---- colour ----------------------------------------------------------------------
    def display_linear(self, rgb_lin: np.ndarray) -> np.ndarray:
        """Filtered source colour -> the display-linear albedo the game decodes the page into."""
        enc = self.cfg.get("encoding", "srgb")
        if enc == "reflectance":
            t = self.cfg["tone"]
            black = np.asarray(t.get("black", [0, 0, 0]), np.float32)
            out = np.empty_like(rgb_lin)
            for ch in range(3):
                out[..., ch] = colour.reflectance_tone(rgb_lin[..., ch], t["gain"], float(black[ch]),
                                                       t.get("knee", 0.8), t.get("exposure_gamma", 1.0))
            return out
        return rgb_lin

    def apply_colour(self, disp: np.ndarray, lat=None, lon=None) -> np.ndarray:
        """Colour fits (research 04 section 4) in display-linear: global gain/offset, then gain fields."""
        if self.global_fit is not None:
            g, o = self.global_fit[:, 0], self.global_fit[:, 1]
            disp = np.maximum(disp * g + o, 0.0)
        if self.gains and lat is not None:
            for gf in self.gains:
                disp = disp * gf.sample(lat, lon)
        return disp.astype(np.float32)

    def display_colour(self, rgb_lin: np.ndarray, lat=None, lon=None) -> np.ndarray:
        """Filtered source colour -> final display-linear albedo (tone curve, then the colour fits)."""
        return self.apply_colour(self.display_linear(rgb_lin), lat, lon)

    def encode(self, rgb_lin: np.ndarray, lat=None, lon=None) -> np.ndarray:
        """Unpremultiplied linear colour (H, W, 3) -> encoded [0, 1] colour (H, W, 3)."""
        enc = self.cfg.get("encoding", "srgb")
        if enc in ("srgb", "reflectance"):
            return colour.linear_to_srgb(self.apply_colour(self.display_linear(rgb_lin), lat, lon))
        if enc == "srgb-grey":
            # Night radiance proxy: one value in R=G=B, sRGB-encoded like the albedo layers.
            g = colour.linear_to_srgb(rgb_lin[..., 0])
            return np.repeat(g[..., None], 3, axis=-1)
        raise ValueError(f"unknown encoding {enc!r}")


# ---- source discovery ---------------------------------------------------------------

def _complete_files(pattern: str):
    return sorted(p for p in glob.glob(pattern) if not p.endswith(".part") and os.path.isfile(p))


def discover_sources(name: str, cfg: dict, paths: dict) -> list[Source]:
    raw = paths["raw"]
    kind = cfg["source_type"]
    pattern = os.path.join(raw, cfg["glob"])
    if kind == "rgb8":
        return [RGB8Source(os.path.splitext(os.path.basename(p))[0], p, cfg.get("bands", (1, 2, 3)),
                           cfg.get("datum_shift", "none"), cfg.get("datum_epoch"))
                for p in _complete_files(pattern)]
    if kind == "reflectance":
        out = []
        for d in sorted(glob.glob(pattern)):
            if not os.path.isdir(d):
                continue
            files = [os.path.join(d, f"{b}.tif") for b in cfg["bands"]]
            if all(os.path.isfile(f) for f in files):   # a tile counts once all bands have landed
                out.append(ReflectanceSource(os.path.basename(d), files, float(cfg["scale"])))
        return out
    if kind == "gibs":
        out = []
        for p in _complete_files(pattern):
            m = re.fullmatch(r"(\d+)_(\d+)\.png", os.path.basename(p))
            if m:
                out.append(GibsTileSource(f"gibs_{m[1]}_{m[2]}", p, int(m[1]), int(m[2])))
        return out
    raise ValueError(f"{name}: unknown source_type {kind!r}")


def load_cutouts(cfg: dict) -> list[Cutout]:
    fn = cfg.get("cutout_polygons")
    if not fn:
        return []
    with open(os.path.join(CONFIG_DIR, fn), encoding="utf-8") as f:
        data = json.load(f)
    return [Cutout(p["name"], np.asarray([[lat, lon] for lon, lat in p["ring_lonlat"]], np.float64))
            for p in data["polygons"]]


def load_layer(name: str, config: dict | None = None, with_fields: bool = True) -> Layer:
    config = config or load_config()
    cfg = dict(config["layers"][name])
    if cfg.get("sea_fill"):
        own = cfg["sea_fill"] if isinstance(cfg["sea_fill"], dict) else {}
        cfg["sea_fill"] = {**config.get("sea_fill", {}), **own}
    paths = config["paths"]
    layer = Layer(name=name, cfg=cfg, paths=paths)
    layer.sources = discover_sources(name, cfg, paths)
    layer.cutouts = load_cutouts(cfg)
    if with_fields:
        layer.load_fields()
    return layer
