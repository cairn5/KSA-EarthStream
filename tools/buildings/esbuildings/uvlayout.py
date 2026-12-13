"""Texture-coordinate layout of the shared building trim sheet.

One material serves every building in a tile, so walls, tanks and roofs share one
texture and are told apart by horizontal bands in V. The game samples part models
with a Repeat sampler (KSAsource.cs PartModelColorSampler, ~144670), so U may run
freely past 1 and tiles horizontally; V must stay inside a band. That is why walls
are cut into one row per storey and roofs into strips: each row or strip maps onto
its band exactly once.

Texel density is isotropic when the texture is square: the full U range covers
WALL_U_M metres of wall and ROOF_U_M metres of roof, and each band's V height
covers the matching number of metres.
"""

from __future__ import annotations

from dataclasses import dataclass

# Metres of wall per unit U. A wall band is 1/8 of the texture tall and holds one
# 3 m storey, so 24 m of width keeps texels square.
WALL_U_M = 24.0
STOREY_M = 3.0
# Roof band: V 0.5..1.0 covers ROOF_STRIP_M metres across the roof, U covers ROOF_U_M.
ROOF_U_M = 16.0
ROOF_STRIP_M = 8.0


@dataclass(frozen=True)
class Band:
    name: str
    v0: float
    v1: float

    @property
    def height(self) -> float:
        return self.v1 - self.v0

    @property
    def mid(self) -> float:
        return 0.5 * (self.v0 + self.v1)


# glTF UV origin is the top-left of the image, and the game's loader passes TEXCOORD_0
# through unchanged (Planet.Render.Core RenderCore.Gltf.GltfUtils), so bands are listed
# top to bottom and each storey is drawn upright: its floor at the band's v1 edge.
INDUSTRIAL = Band("industrial_wall", 0.000, 0.125)   # corrugated metal, one storey
RESIDENTIAL = Band("residential_wall", 0.125, 0.250)  # siding with a window, one storey
TANK = Band("tank_skin", 0.250, 0.375)               # white painted steel, one 3 m ring
CONCRETE = Band("concrete", 0.375, 0.500)            # foundations, bunkers, plinths
ROOF = Band("roof", 0.500, 1.000)                    # flat or sloped roof, 8 m strip

ALL_BANDS = (INDUSTRIAL, RESIDENTIAL, TANK, CONCRETE, ROOF)


def describe() -> dict:
    """The layout as JSON, written into the tile manifest so the mod and the texture artist agree."""
    return {
        "sampler": "repeat (U tiles freely; V stays inside one band)",
        "wallMetresPerU": WALL_U_M,
        "storeyMetres": STOREY_M,
        "roofMetresPerU": ROOF_U_M,
        "roofStripMetres": ROOF_STRIP_M,
        "bands": [{"name": b.name, "v0": b.v0, "v1": b.v1} for b in ALL_BANDS],
        "notes": "V grows down the image (glTF). Walls: one row per storey, floor at the band's v1 edge (storey height = wall height / round(wall height / 3 m)), "
                 "u = distance along the perimeter / 24 m. Roofs: planar, u = distance along the "
                 "building's long axis / 16 m, cut into 8 m strips across it. Tank caps, LOD1 roofs and "
                 "horizontal tanks use the band's middle row (a plain colour).",
    }
