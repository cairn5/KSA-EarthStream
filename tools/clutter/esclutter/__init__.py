"""EarthStream clutter density masks (docs/format.md section 3b, research 05).

One RG8 mask per imagery layer on the face-uv payload texel grid: R = vegetation density,
G = imagery coverage. The mod reads them to thin the game's stock trees, shrubs and grass
where the photo covers the ground.
"""
import os
import sys

# Reuse the baker's cube-face, page, pack and source code (same repository).
_BAKER = os.path.join(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))), "baker")
if _BAKER not in sys.path:
    sys.path.insert(0, _BAKER)

__version__ = "0.1"
