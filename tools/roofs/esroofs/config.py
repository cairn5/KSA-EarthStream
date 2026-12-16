"""Default paths and tuning constants (all overridable from run_roofs.py)."""

from __future__ import annotations

from pathlib import Path

HERE = Path(__file__).resolve().parent.parent           # tools/roofs
REPO_TOOLS = HERE.parent                                # tools/

OSM = Path(r"D:\KSAData\raw\osm\starbase_osm_map_20261212.json")
EPT_CACHE = Path(r"D:\KSAData\raw\lidar_ept")
DEM_DIR = Path(r"D:\KSAData\raw\elevation\usgs_1m")
MSH_DIR = Path(r"D:\KSAData\raw\elevation\usgs_msh")
ORTHO_DIR = Path(r"D:\KSAData\raw\imagery\noaa_14632")
ORTHO_URLS = [
    "https://coastalimagery.blob.core.windows.net/digitalcoast/BrownsvilleTX_RGBN_2022_14632/2022_684000e_2877000n_orthomosaic.tif",
    "https://coastalimagery.blob.core.windows.net/digitalcoast/BrownsvilleTX_RGBN_2022_14632/2022_681000e_2877000n_orthomosaic.tif",
]
EXCLUSIONS = REPO_TOOLS / "buildings" / "exclusions.json"
OUT = Path(r"D:\KSAData\buildings\starbase_lod2")
PREVIEWS = Path(r"D:\KSAData\previews\roofs")
WORK = Path(r"D:\KSAData\work\roofs")

# Area the tools/pointcloud workflow fetches for Pad A (lat0, lat1, lon0, lon1). Nodes inside it are
# fetched last so the two workflows do not download the same files at the same time.
DEFER_AREA = (25.99, 26.002, -97.163, -97.15)

# Point gathering
FOOTPRINT_BUFFER_M = 0.5      # roof points: footprint grown by this much
GROUND_RING_M = (2.0, 12.0)   # ground points: ring this far outside the footprint
CELL_M = 50.0                 # point cache cell size (working CRS)

# Solid
FOUNDATION_DEPTH_M = 2.5      # walls go this far below the lowest ground at the footprint
WALL_STOREY_M = 3.0           # wall UV: one V repeat per storey
WALL_U_M = 3.0                # wall UV: one U repeat per this many metres along the wall

# LoD1 outputs of tools/buildings (read-only): heights for prism fallbacks, groundRef per tile
LOD1_DIR = Path(r"D:\KSAData\buildings\starbase")
LOD1_CSV = LOD1_DIR / "buildings.csv"
LOD1_MANIFEST = LOD1_DIR / "manifest.json"
