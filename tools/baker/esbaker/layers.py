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

    def factor(self, lat, lon, feather_m: float) -> np.ndarray:
        lat0, lon0 = self.ring_latlon.mean(axis=0)
        px, py = geom.to_local(self.ring_latlon[:, 0], self.ring_latlon[:, 1], lat0, lon0)
        x, y = geom.to_local(lat, lon, lat0, lon0)
        d = geom.signed_distance(x, y, np.stack([px, py], -1))
        # Fully cut inside the polygon, fully kept `feather_m` outside it.
        return geom.smoothstep(0.0, feather_m, d)


@dataclass
class Layer:
    name: str
    cfg: dict
    paths: dict
    sources: list = field(default_factory=list)
    cutouts: list = field(default_factory=list)
    lut: dict | None = None   # {"in": (3, N), "out": (3, N)} linear-light colour match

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

    def params_hash(self) -> str:
        """Everything except the sources that changes page content. Part of each page's signature."""
        from . import BUILDER_VERSION
        blob = json.dumps({
            "v": BUILDER_VERSION, "cfg": self.cfg,
            "cut": [c.ring_latlon.round(9).tolist() for c in self.cutouts],
            "lut": None if self.lut is None else {k: np.round(v, 6).tolist() for k, v in self.lut.items()},
        }, sort_keys=True, default=str)
        return hashlib.sha1(blob.encode()).hexdigest()[:16]

    # ---- final encoding ------------------------------------------------------------
    def encode(self, rgb_lin: np.ndarray) -> np.ndarray:
        """Unpremultiplied linear colour (H, W, 3) -> encoded [0, 1] colour (H, W, 3)."""
        enc = self.cfg.get("encoding", "srgb")
        if self.lut is not None:
            rgb_lin = colour.apply_lut(rgb_lin, self.lut["in"], self.lut["out"])
        if enc == "srgb":
            return colour.linear_to_srgb(rgb_lin)
        if enc == "reflectance":
            t = self.cfg["tone"]
            black = np.asarray(t.get("black", [0, 0, 0]), np.float32)
            out = np.empty_like(rgb_lin)
            for ch in range(3):
                out[..., ch] = colour.reflectance_tone(rgb_lin[..., ch], t["gain"], float(black[ch]),
                                                       t.get("knee", 0.8), t.get("exposure_gamma", 1.0))
            return colour.linear_to_srgb(out)
        if enc == "srgb-grey":
            # Night radiance proxy: one value in R=G=B, sRGB-encoded like the albedo layers.
            g = colour.linear_to_srgb(rgb_lin[..., 0])
            return np.repeat(g[..., None], 3, axis=-1)
        raise ValueError(f"unknown encoding {enc!r}")

    def cut_factor(self, lat, lon) -> np.ndarray | None:
        if not self.cutouts:
            return None
        f = np.ones(np.shape(lat))
        feather = float(self.cfg.get("cutout_feather_m", 10.0))
        for c in self.cutouts:
            f = np.minimum(f, c.factor(lat, lon, feather))
        return f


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


def load_layer(name: str, config: dict | None = None) -> Layer:
    config = config or load_config()
    cfg = config["layers"][name]
    paths = config["paths"]
    layer = Layer(name=name, cfg=cfg, paths=paths)
    layer.sources = discover_sources(name, cfg, paths)
    layer.cutouts = load_cutouts(cfg)
    lut_path = os.path.join(layer.work_dir, "colour_match.json")
    if cfg.get("colour_match_to") and os.path.exists(lut_path):
        with open(lut_path) as f:
            d = json.load(f)
        layer.lut = {"in": np.asarray(d["in"], np.float32), "out": np.asarray(d["out"], np.float32)}
    return layer
