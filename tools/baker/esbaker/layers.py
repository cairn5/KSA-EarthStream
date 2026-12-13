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

# The sand fill under the open-sea cut stops this far landward of the waterline (m, ramp), where the photo
# already covers the ground (Layer.sea_fill_alpha).
SEA_FILL_INLAND_M = (20.0, 60.0)
SEA_FILL_FIELD = "sea_fill.npz"   # per layer, under fields/: the fill colour (water.beach_colour_field)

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
    fill_colour: object = None   # fields.GroundField: display-linear colour of the open-sea sand fill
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
        self.fill_colour = None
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
            self.fill_colour = load(SEA_FILL_FIELD)
            if self.fill_colour is None and (require if need_fill is None else need_fill) and self.shores:
                raise FileNotFoundError(f"{self.name}: {SEA_FILL_FIELD} missing; run `bake.py fit`")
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
        if self.shores:
            ws = float(self.cfg.get("water_feather_m", 10.0))
            for shore in self.shores:
                f *= filtered_smoothstep(-0.5 * ws, 0.5 * ws, shore.sample(lat, lon), texel_m)
        if self.cutouts:
            f *= self.cut_factor(lat, lon, texel_m)
        return f

    def sea_fill_alpha(self, lat, lon, texel_m: float) -> np.ndarray | None:
        """Coverage of the open-sea sand fill (cfg `sea_fill`), or None when the layer has none.

        1 at the waterline of any of the layer's shore fields, fading to 0 `width_m` out to sea; it stops
        SEA_FILL_INLAND_M landward, where the photo covers the ground, so it never paints sand inland
        (outside a shore field's grid the field reads +500 m, i.e. inland). It also fades out over `width_m`
        towards the end of each shore field's grid, so a borrowed shore (Landsat's) does not end in a hard
        line where the aerial's field stops. Times the footprint feather.
        Like every alpha factor it is a function of ground position, prefiltered over the texel.
        """
        from .fields import filtered_smoothstep
        sf = self.cfg.get("sea_fill")
        if not sf or not self.shores:
            return None
        width = float(sf.get("width_m", 400.0))
        lo, hi = SEA_FILL_INLAND_M
        f = np.zeros(np.shape(lat), np.float64)
        for shore in self.shores:
            d = shore.sample(lat, lon)
            fi = filtered_smoothstep(-width, 0.0, d, texel_m) * (1.0 - filtered_smoothstep(lo, hi, d, texel_m))
            fi *= filtered_smoothstep(0.0, width, shore.inset_m(lat, lon), texel_m)
            f = np.maximum(f, fi)
        if self.edge is not None:
            f *= filtered_smoothstep(0.0, float(self.cfg["feather_m"]), self.edge.sample(lat, lon), texel_m)
        return f

    def sea_fill_colour(self, lat, lon) -> np.ndarray:
        """Display-linear RGB of the fill at the texels: the beach colour field `bake.py fit` writes."""
        if self.fill_colour is None:
            raise FileNotFoundError(f"{self.name}: sea_fill.npz missing; run `bake.py fit`")
        return self.fill_colour.sample(lat, lon)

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
    cfg = config["layers"][name]
    paths = config["paths"]
    layer = Layer(name=name, cfg=cfg, paths=paths)
    layer.sources = discover_sources(name, cfg, paths)
    layer.cutouts = load_cutouts(cfg)
    if with_fields:
        layer.load_fields()
    return layer
