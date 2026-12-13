# tools/roofs: LoD2 roofs for Starbase from USGS lidar

Rebuilds Starbase buildings as LoD2 solids (real roof planes, ridges, steps, tanks) from the USGS 3DEP
lidar point cloud and the OSM footprints. It is standalone: it reads the same inputs as `tools/buildings`
(and that tool's outputs, read-only, when present) and writes under `D:\KSAData`, never into the repo.
It is meant to replace the LoD1 prisms of `tools/buildings` building by building, through the interface
below.

```
D:\KSAData\venv\Scripts\python.exe tools\roofs\run_roofs.py plan              # lidar nodes needed, cached or not (no network)
D:\KSAData\venv\Scripts\python.exe tools\roofs\run_roofs.py fetch --network   # fetch missing nodes (sequential, polite)
D:\KSAData\venv\Scripts\python.exe tools\roofs\run_roofs.py all               # cells -> build -> tiles -> validate -> previews
D:\KSAData\venv\Scripts\python.exe tools\roofs\run_roofs.py build --only way/984432804,way/1174313744
D:\KSAData\venv\Scripts\python.exe tools\roofs\run_roofs.py previews
```

Every step is re-runnable and reads what the previous one wrote. `cells` is skipped when the set of cached
lidar nodes has not changed. `build` runs one process per core (`--workers`, default cores - 2).

Packages in the venv: numpy, scipy, shapely >= 2.1 (coverage_simplify), rasterio, pyproj, laspy + lazrs,
mapbox_earcut, pillow, matplotlib.

## Inputs

| Input | Default | Used for |
|---|---|---|
| USGS 3DEP `TX_LowerRioGrande_2_D22` EPT (Jan-Feb 2023), EPSG:3857, laszip | cache `D:\KSAData\raw\lidar_ept\` (`ept.json`, `ept-hierarchy/D-X-Y-Z.json`, `ept-data/D-X-Y-Z.laz`), shared with `tools/pointcloud` | roof points (class 6, class 1), ground (class 2) |
| OSM `/map` extract | `D:\KSAData\raw\osm\starbase_osm_map_20261212.json` | footprints, names, tags |
| USGS 1 m bare-earth DEM | `D:\KSAData\raw\elevation\usgs_1m\*.tif` (EPSG:26914) | ground fallback, datum check |
| USGS max surface height (MSH) | `D:\KSAData\raw\elevation\usgs_msh\*.tif` | validation of eave/ridge heights |
| NOAA 2022 25 cm ortho (14632) | `D:\KSAData\raw\imagery\noaa_14632\*.tif` (EPSG:6343); else windows over `/vsicurl/` with `--network` | roof textures, previews |
| `tools/buildings/exclusions.json` (read-only) | | what KSAStarship already models |
| `D:\KSAData\buildings\starbase\buildings.csv`, `manifest.json` (read-only) | | LoD1 heights for prism fallbacks; per-tile `groundRef` |

Lidar fetching (only with `fetch --network`): one request at a time, a descriptive User-Agent, 0.25 s
between requests, no retries; any HTTP 403/429/5xx or network error stops fetching for the rest of the run.
Files are written as `<name>.roofs-<pid>.tmp` and renamed, so the pointcloud workflow never sees a partial
file. Nodes are fetched in order of value: tanks/hangars first, then the build site, then the rest.

## Interface (for tools/buildings)

```python
import sys; sys.path.insert(0, r"tools\roofs")
from esroofs.reconstruct import Context, reconstruct

ctx = Context.open()                       # lidar cells (run `run_roofs.py cells` once), DEM/MSH/ortho, LoD1 csv
res = reconstruct("way/984432804", footprint, tags, ctx)
```

**Input**: the OSM key (`"way/123"` / `"relation/123"`), the footprint as a shapely `Polygon`/`MultiPolygon`
in **EPSG:6343** metres (`esroofs.osm.load_footprints` produces these; `esroofs.geo.lonlat_to_utm` converts
lon/lat), and the OSM tags (used for tank/tower/hangar hints and LoD1 fallback heights).

**Output** (`res`):

| Field | Content |
|---|---|
| `res.parts` | `{"roof": Mesh, "walls": Mesh, "base": Mesh}`; `Mesh` = `positions` (N,3 float64: E, N EPSG:6343, z NAVD88), `normals` (N,3), `uvs` (N,2), `triangles` (M,3). Roof UVs are planar into the building's ortho window: `u = (E - e0)/(e1 - e0)`, `v = (n1 - N)/(n1 - n0)` with `meta["ortho_window_6343"] = [e0, n0, e1, n1]`. Wall UVs repeat once per storey: `u` = metres along the wall / 3, `v` = metres above ground / storey height (`meta["storey_m"]`, wall height / round(height / 3 m)). Base = the footprint at foundation depth, facing down. Together the three parts form a closed solid. `None` for skipped lattice structures. |
| `res.meta` | dict, also written as JSON (below) |
| `res.soup` | the solid as a triangle soup (`esroofs.mesh.Soup`), so other UV layouts can be emitted: `esroofs.mesh.trim_mesh(...)` produces the `tools/buildings` trim-band layout |
| `res.trim` | ground, eave, wall band, roof axis/origin: the arguments `trim_mesh` needs |
| `res.faces` | roof faces `[(Polygon EPSG:6343, (a, b, c))]` with `z = a E + b N + c` |

To swap a prism in `tools/buildings`, call `reconstruct` for its footprint, take `res.soup` (or `res.parts`),
transform positions with the tile's frame (`esroofs.geo.UtmToTile(anchor, groundRef).to_ksa`, normals with
`dir_to_ksa`) and merge into the tile mesh. If `meta["fallback"]` starts with "no lidar" or "lidar covers only",
the lidar has no structure there and the LoD1 prism (with its better height sources) should be kept.

### Metadata (`buildings/<type>_<id>.json`)

`osm`, `name`, `building`, `man_made`, `kind` (`building` / `hangar` / `cylinder` / `htank` / `prism` /
`lattice`), `roof_type` (`flat` / `gable` / `hip` / `shed` / `complex` / `cylinder` / `fallback` /
`skipped_lattice`), `fallback` (null or the reason), `points` (raw, used, class 6 / class 1 counts, removed by
each cleaning step, density, footprint occupancy), `ground` (NAVD88 ground, low ground, source, DEM value,
foundation height), `planes` (per roof plane: `abc` in EPSG:6343, slope, aspect, area, point count, plane
RMSE), `roof_info`, `partition` (faces, step edges, raster resolution, snapped vertices), `cylinder` (centre,
radius, circle source, cap type and rise), `heights` (ridge and eave, NAVD88 and above ground), `fit`
(residuals of the roof points to the model: RMSE, RMSE of |r| < 2 m, MAE, p90, fraction within 0.5 m, bias),
`solid` (watertight check, volume), `storey_m`, `ortho_window_6343`, `faces` (polygons + planes),
`footprint_6343`, `centroid` (E/N and lat/lon), `trim`, `seconds`.

## Method

1. **Points** (`points.py`, `gather.py`). EPT nodes intersecting the footprints (+13 m) are decoded once,
   reprojected EPSG:3857 -> EPSG:6343 with pyproj, cropped to a 1 m mask around the buildings and stored as
   50 m cell files. Per building: class 6 and class 1 points inside the footprint grown by 0.5 m; ground = median
   of class-2 points in a 2-12 m ring (DEM if there are none); points less than 0.8 m above ground dropped;
   3D statistical outlier removal (k = 8, mean + 3 sigma); spikes more than 4 m above the 2 m-cell p90 surface
   (crane jibs, poles) dropped.
2. **Lattice structures** (`shapes.lattice_score`): taller than 30 m with < 30 % of the footprint covered near
   the top and > 25 % of returns in the lower half on a footprint under 1500 m2 (a hall with a crane inside is
   not a tower), or tagged tower/mast/crane over 20 m: flagged, skipped.
3. **No structure in the lidar** (< 35 % of the footprint's 1 m cells hold a roof point, or the lidar is under
   half the OSM height): LoD1 prism with the OSM / LoD1 height (built or raised after the Jan-Feb 2023 survey,
   open structures). Tanks get a footprint cylinder instead.
4. **Vertical cylinders** (tanks; also the displayed boosters/ships): tagged tanks or footprints with
   circularity > 0.85. Circle fitted to the rim of the lidar top surface (algebraic fit + Gauss-Newton); accepted
   when it agrees with the footprint, else the footprint circle is kept. The cap is flat, cone or dome from the
   radial height profile. **Horizontal tanks**: tagged tanks with aspect >= 1.8 (axis along the footprint,
   radius from the width and height).
5. **General roofs** (`segment.py`, `roofmodel.py`): PCA normals and region growing (normal within 12 deg of
   the region's plane, 0.15 m from it; 8 deg / 0.25 m and 20 m2 minimum faces for hangars and anything over
   6000 m2), coplanar merging, absorption of leftover points. The planes label a raster over the footprint
   (nearest segmented point, gap fill, majority filter, small components and slivers thinner than 0.8 m / 3 m
   for hangars dissolved); the labelled regions are vectorised and simplified as a coverage (shared edges stay
   shared). A face whose plane leaves the roof's height range over the face, or misses its own points by a
   median > 1 m, is made level at the median height of its points. Small planes far above the roof (cranes,
   masts) and planes mostly outside the footprint (a neighbour's facade) are dropped before labelling. Neighbouring faces whose planes meet near
   their common boundary are continuous (ridge, hip, valley): their shared vertices are moved onto the planes'
   intersection line (two planes) or common point (three or more). Others are steps. Faces are clipped to the
   exact OSM outline. Planes flatter than 4 deg (3 deg for hangars) are made level.
6. **Solid** (`solid.py`): roof faces (earcut), exterior walls down to 2.5 m below the low ground, vertical step
   walls between faces at different heights, and the base. Vertical wall sides are split at every height
   present at their vertex, so the solid is edge-manifold (checked per building: `solid.watertight`).
7. **Fallbacks**: no planar segments, a planar model explaining < 50 % of the points within 0.5 m (and not
   clearly better than flat), or a geometry error -> flat roof at the 90th percentile of the roof points.
8. **Roof type** from the significant planes (>= 4 % of the roof): flat (one or several levels), shed (one
   sloped plane), gable (two opposed planes meeting at a ridge), hip (3-8 sloped planes in >= 3 directions, no
   steps), else complex.

## Outputs (`D:\KSAData\buildings\starbase_lod2\`)

- `tiles/<id>_LOD2.glb`: per 250 m tile, the same grid and ids as `tools/buildings`. One node (no transform),
  one mesh `EarthStream_StarbaseRoofs_<id>_LOD2`, one primitive, one material (`EarthStream_BuildingTrim_Material`),
  POSITION + NORMAL + TEXCOORD_0 interleaved (32-byte stride), uint16/uint32 indices. Vertices in KSA axes
  (+X up, +Y east, +Z north) about the tile anchor, sphere curvature included, CCW, `groundMode: relative`
  (z = NAVD88 - `groundRef`). UVs follow the trim-band layout of `tools/buildings` (walls cut per storey, the
  foundation below grade in the concrete band, roofs in 8 m strips, tank walls in tank_skin), so the tiles can
  use that material directly. The base faces are not included (never visible).
- `manifest.json`: tiles with anchor, `groundRef` (taken from the `tools/buildings` manifest for the same tile when
  it has one, so both line up), bounds, radius, counts, OSM ids.
- `buildings/<type>_<id>.json` (metadata), `buildings/<type>_<id>.npz` (the soup, the three parts with their
  UVs, and up to 40k lidar points with residuals).
- `parts/<type>_<id>.glb`: meshes `roof`, `walls`, `base` (part UVs) in KSA axes at the building's own anchor
  (centroid on the sphere, z = 0 at its ground), for inspection or per-building use.
- `roof_ortho/<type>_<id>.jpg`: the NOAA 25 cm crop of `ortho_window_6343`; the roof part UVs map onto it.
- `report.json`, `buildings.csv`: validation (below), `excluded.json`, `catalog.json`.

Previews (`D:\KSAData\previews\roofs\`): `site_oblique.png`, `site_oblique_area1/2.png`, `megabays_a/b.png`, `tankfarm_N.png` (+ `_topdown`),
`building_<id>.png` (houses, office), `topdown_areaN.png`, `topdown_megabays.png`. Lidar points are drawn over
the meshes coloured by residual (red above the model, blue below, white within 0.3 m).

## Results (run of 2026-12-13, 501 footprints, about 70 s for `all` on 14 workers)

| roof type | count | % | median RMSE (m) |
|---|---|---|---|
| fallback (LoD1 prism / footprint tank) | 319 | 63.7 | - |
| flat | 71 | 14.2 | 0.19 |
| complex | 57 | 11.4 | 0.17 |
| cylinder / tank | 22 | 4.4 | 0.38 |
| gable | 15 | 3.0 | 0.11 |
| shed | 11 | 2.2 | 0.26 |
| hip | 5 | 1.0 | 0.15 |
| skipped lattice | 1 | 0.2 | - |

Fallback reasons: no lidar 202 (built after the 2023 survey), low lidar coverage 99, fit failed 10, tank/lidar
mismatch 4, too few points 3, under construction in 2023 (Mega Bay 2) 1, lattice 1 (Tower 2).

Fitted buildings (181): RMSE median 0.18 m, p90 0.64 m (inlier RMSE median 0.16 m, p90 0.42 m), median 98 % of
points within 0.5 m. Ridge vs the max-surface-height raster p98: median |diff| 0.11 m, p90 1.03 m. Eave vs the MSH
band: median |diff| 0.48 m, p90 1.68 m. Lidar ground - DEM: median -0.02 m. 97.6 % of the solids are
edge-manifold (12 are not: the Starfactory, Raptor Nest and a few complex house roofs). 22 tiles, 162k
triangles; every tile reads back with one primitive, unit normals, 32-byte stride, UVs inside the trim bands
and >= 99.7 % of triangles wound to agree with their normals.

Known issues: Raptor Nest (way/1265276294) picks up the Mega Bay 1 roof edge through its 0.5 m buffer (RMSE
35 m); the Starfactory roof is a patchwork (much of it changed after 2023); many residential roofs with porches
or dormers classify as complex; lidar is Jan-Feb 2023, so later buildings stay LoD1.

## Exclusions

Footprints matched by `tools/buildings/exclusions.json` (Tower 1, the OLM-A mount, the Pad A slab, the Pad A
tank farm's tanks and vaporizers: derived from KSAStarship's `KSAStarbaseLaunchSite.xml`,
`KSAStarbasePadAssets.xml` and `KSAStarbaseTowers.toml`) are never built. Without the file, built-in zones around
the `Starbase OLM A` landmark are used. Other lattice towers (Tower 2 at Pad B) and cranes are skipped by the
lattice test.

## Licence and attribution

Footprints (c) OpenStreetMap contributors, ODbL 1.0 (the meshes are a Produced Work). USGS 3DEP lidar and
rasters, NOAA NGS imagery: public domain.
