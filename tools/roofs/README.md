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
ctx.set_neighbours(all_footprints)         # optional: [(osm key, Polygon EPSG:6343, tags)] for every footprint of the site
res = reconstruct("way/984432804", footprint, tags, ctx)
```

**Input**: the OSM key (`"way/123"` / `"relation/123"`), the footprint as a shapely `Polygon`/`MultiPolygon`
in **EPSG:6343** metres, holes allowed (`esroofs.osm.load_footprints` produces these; `esroofs.geo.lonlat_to_utm`
converts lon/lat), and the OSM tags (used for tank/tower/hangar hints, the height prior and LoD1 fallback heights).
With `set_neighbours`, lidar points well above this building's height prior that lie next to a much taller
footprint are left to that neighbour (Raptor Nest / Mega Bay 1). Without it, that step is skipped.

**Output** (`res`):

| Field | Content |
|---|---|
| `res.parts` | `{"roof": Mesh, "walls": Mesh, "base": Mesh}`; `Mesh` = `positions` (N,3 float64: E, N EPSG:6343, z NAVD88), `normals` (N,3), `uvs` (N,2), `triangles` (M,3). Roof UVs are planar into the building's ortho window: `u = (E - e0)/(e1 - e0)`, `v = (n1 - N)/(n1 - n0)` with `meta["ortho_window_6343"] = [e0, n0, e1, n1]`. Wall UVs repeat once per storey: `u` = metres along the wall / 3, `v` = metres above ground / storey height (`meta["storey_m"]`, wall height / round(height / 3 m)). Base = the footprint at foundation depth, facing down (for lying tanks also the hidden saddle tops). Together the three parts form a closed solid (edge-manifold at 0.1, 1 and 5 mm welds). `None` only for `kind == "skipped"` (no ground height at all). |
| `res.meta` | dict, also written as JSON (below) |
| `res.soup` | the solid as a triangle soup (`esroofs.mesh.Soup`), so other UV layouts can be emitted: `esroofs.mesh.trim_mesh(...)` produces the `tools/buildings` trim-band layout (pass `roof_as_wall=res.trim.get("htank")`) |
| `res.trim` | ground, eave, wall band, roof axis/origin, tank/htank flags: the arguments `trim_mesh` needs |
| `res.faces` | roof faces `[(Polygon EPSG:6343, (a, b, c))]` with `z = a E + b N + c` |

**Replacement is per building, not per tile.** To swap a prism in `tools/buildings`, call `reconstruct` for its
footprint, take `res.soup` (or `res.parts`), transform positions with the tile's frame
(`esroofs.geo.UtmToTile(anchor, groundRef).to_ksa`, normals with `dir_to_ksa`) and merge into the tile mesh.
If `meta["fallback"]` is set the mesh is a stand-in (LoD1 prism, footprint tank, flat p90 roof): keep the LoD1
prism when its height source is better. A whole LoD2 tile may replace the LoD1 tile of the same id only when the
manifest's `replacesLod1TileWhole` is true (it is for all 20 tiles of this run; `lod1Keep` lists what would be
lost otherwise).

### Metadata (`buildings/<type>_<id>.json`)

`osm`, `name`, `building`, `man_made`, `kind` (`building` / `hangar` / `cylinder` / `htank` / `prism` /
`lattice` / `skipped`), `roof_type` (`flat` / `gable` / `hip` / `shed` / `complex` / `cylinder` / `fallback` /
`lattice_prism` / `skipped`), `fallback` (null or the reason), `fallback_code`, `points` (raw, used, class 6 /
class 1 counts, removed by each cleaning step incl. `taller_neighbour` and `above_mapped_height`, density,
footprint occupancy), `neighbour_points` (what was left to a taller neighbour), `ground` (NAVD88 ground, low
ground, source, DEM value, foundation height), `planes` (per roof plane: `abc` in EPSG:6343, slope, aspect, area,
point count, plane RMSE; a `source: "fill: ..."` plane is a lifted low face), `roof_info`, `partition` (faces,
step edges, raster resolution, snapped vertices, coverage repair, thin faces merged), `low_faces` (share of the
roof under 2 m, ridge above ground), `hybrid` (faces lifted, area, fill height and source), `cylinder` (centre,
radius, circle source `footprint` / `lidar` (rim) / `lidar_walls` (side returns of a slender cylinder), offset
from the footprint, cap type `flat` / `cone` / `dome` / `ogive`, rise, cap window), `heights` (ridge and eave,
NAVD88 and above ground; lying tanks: ridge = top of the shell, eave = axis), `fit` (residuals of the roof points
to the model: RMSE, RMSE of |r| < 2 m, MAE, p90, fraction within 0.5 m, bias; points under lifted faces are
excluded), `solid` (watertight check at a 1 mm weld, volume), `storey_m`, `ortho_window_6343`, `faces`
(polygons + planes), `footprint_6343` (every polygon of the cleaned footprint as `[exterior, hole, ...]` rings),
`centroid` (E/N and lat/lon), `trim`, `notes`, `seconds`.

## Method

0. **Catalog** (`catalog.py`, `exclusions.py`, `osm.py`). Multipolygon relations: each closed member way is a
   ring of its own (two touching outers, as at Pad 2, are never merged as lines), open ways are noded and
   polygonised, outers are unioned and inners subtracted; a relation whose closed rings give nothing raises.
   Dropped with a reason: `exclusions.json` entries (only those whose zone or group is active: the
   `display_vehicles` group is inactive, so Starhopper, S20, B12 and the HLS nosecone are built), footprints
   that are not above-ground buildings (location=underground, a flame trench, layer < 0 without a height,
   building=ruins/collapsed/demolished/no; the same classes `tools/buildings` skips), and outlines lying 90 %+
   inside another kept outline (the four small tanks inside 'Gas generators'). `validate` checks that the
   excluded set equals the LoD1 report's minus building:part ids.
1. **Points** (`points.py`, `gather.py`). EPT nodes intersecting the footprints (+13 m) are decoded once,
   reprojected EPSG:3857 -> EPSG:6343 with pyproj, cropped to a 1 m mask around the buildings and stored as
   50 m cell files (rebuilt when the nodes or the footprints change). Per building: class 6 and class 1 points
   inside the footprint grown by 0.5 m; ground = median of class-2 points in a 2-12 m ring (DEM if there are
   none; no ground at all -> `skipped`); points less than 0.8 m above ground dropped; 3D statistical outlier
   removal (k = 8, mean + 3 sigma); spikes more than 4 m above the 2 m-cell p90 surface dropped.
   **Height prior** (OSM height / levels, else the LoD1 height when it is not a default): next to a footprint
   whose prior is at least 1.5x (and 6 m) taller, points more than max(4 m, 0.3 prior) above this building's
   prior are left to the neighbour when they sit at its roof height (>= 0.6 of its prior, within 25 m) or right at
   its outline (1 m). Points above 1.5x the mapped height are dropped as cranes/booms unless they cover 400 m2 or
   more (a real taller roof part, as in the Starfactory).
2. **Lattice structures** (`shapes.lattice_score`): taller than 30 m with < 30 % of the footprint covered near
   the top and > 25 % of returns in the lower half on a footprint under 1500 m2, or tagged tower/mast/crane over
   20 m: no LoD2 roof is fitted, the LoD1 prism at the mapped height is emitted (`lattice_prism`), so tiles keep
   Tower 2 (KSAStarship models only Tower 1, which exclusions.json removes).
3. **No structure in the lidar** (< 35 % of the footprint's 1 m cells hold a roof point, or the lidar is under
   half the OSM height): LoD1 prism with the OSM / LoD1 height (built or raised after the Jan-Feb 2023 survey,
   open structures). Tanks get a footprint cylinder instead.
4. **Vertical cylinders** (tanks; also the displayed boosters/ships): tagged tanks or footprints with
   circularity > 0.85. Circle fitted to the rim of the lidar top surface (algebraic fit + Gauss-Newton); accepted
   when it agrees with the footprint. Tall slender cylinders (p95 > 4 R) take their axis from a circle fitted to
   the side returns in a mid-height band (S20 and B12 stand 2.5-3.5 m off their OSM circles) and look up to 5 R
   below the top for the cap. Cap: flat, cone, dome (paraboloid) or tangent ogive, from the radial height profile.
   **Horizontal tanks**: tagged tanks with aspect >= 1.8 (axis along the footprint, radius from the width and
   height); the upper half of the shell is the roof part, two saddles carry it down to the foundation.
5. **General roofs** (`segment.py`, `roofmodel.py`): PCA normals and region growing (normal within 12 deg of
   the region's plane, 0.15 m from it; 8 deg / 0.25 m and 20 m2 minimum faces for hangars and anything over
   6000 m2), coplanar merging, absorption of leftover points. The planes label a raster over the footprint
   (nearest segmented point, gap fill, majority filter, small components and slivers thinner than 0.8 m / 3 m
   for hangars dissolved); the labelled regions are vectorised and simplified as a coverage. A face whose plane
   leaves the roof's height range over the face, or misses its own points by a median > 1 m, is made level at
   the median height of its points. Small planes far above the roof and planes mostly outside the footprint are
   dropped before labelling. Neighbouring faces whose planes meet near their common boundary are continuous
   (ridge, hip, valley): their shared vertices are moved onto the planes' intersection. Faces are clipped to the
   exact outline; faces the clip leaves thinner than the minimum width (facade bands along a Mega Bay's edge)
   take their neighbour's plane; overlaps and gaps are repaired so the faces tile the footprint.
   Planes flatter than 4 deg (3 deg for hangars) are made level.
6. **Plausibility floor**: no roof face is emitted lower than 2 m above ground (judged at the face's centre, or
   any vertex under 1.5 m). A roof that never reaches 2.5 m, or is more than half under 2 m, becomes the LoD1
   prism (vehicles or containers on a lot that was built on after 2023). Otherwise the low faces are lifted
   (`hybrid`): to the LoD1 height when they cover 15 %+ of the roof or the lidar occupancy is under 0.8 (the
   Starfactory: lidar faces where the 2023 roof stands, LoD1 height elsewhere), else to the eave level of the
   other faces. The flat p90 fallback obeys the same floor.
7. **Solid** (`solid.py`): the outline is cleaned first (spikes under 6 cm removed, near-duplicate vertices
   dropped, pinch points where the outline touches itself, a hole or another polygon separated by a 3 cm inset).
   The roof partition is snapped to a 2 mm grid, noded and polygonised, so neighbouring faces share every vertex
   (no T-junctions, no sub-mm edges); slivers between clipped faces join a neighbour, holes stay open. Roof faces
   (earcut, split again at collinear vertices earcut drops), exterior walls down to 2.5 m below the low ground,
   vertical step walls between faces at different heights (planes crossing near an edge end are levelled there;
   vertices where faces alternate high/low are levelled), and the base. Vertical wall sides are split at every
   height present at their vertex. Checked per building at a 1 mm weld, and in `validate` at 0.1, 1 and 5 mm.
8. **Fallbacks**: no planar segments, a planar model explaining < 50 % of the points within 0.5 m (and not
   clearly better than flat), or a geometry error -> flat roof at the 90th percentile of the roof points.
9. **Roof type** from the significant planes (>= 4 % of the roof): flat (one or several levels), shed (one
   sloped plane), gable (two opposed planes meeting at a ridge), hip (3-8 sloped planes in >= 3 directions, no
   steps), else complex.

## Outputs (`D:\KSAData\buildings\starbase_lod2\`)

- `tiles/<id>_LOD2.glb`: per 250 m tile, the same grid and ids as `tools/buildings`. One node (no transform),
  one mesh `EarthStream_StarbaseRoofs_<id>_LOD2`, one primitive, one material (`EarthStream_BuildingTrim_Material`),
  POSITION + NORMAL + TEXCOORD_0 interleaved (32-byte stride), uint16/uint32 indices. Vertices in KSA axes
  (+X up, +Y east, +Z north) about the tile anchor, sphere curvature included, CCW, `groundMode: relative`
  (z = NAVD88 - `groundRef`). UVs follow the trim-band layout of `tools/buildings` (walls cut per storey, the
  foundation below grade in the concrete band, roofs in 8 m strips, tank walls and lying tanks in tank_skin);
  `validate` checks every triangle stays inside one band. The base faces are not included (never visible).
- `manifest.json`: tiles with anchor, `groundRef`, bounds, radius, counts, OSM ids, and the per-building
  replacement lists against the `tools/buildings` manifest: `lod1Keep` (LoD1 buildings LoD2 does not provide),
  `lod1Covered` (LoD1 pieces a LoD2 building stands for: building:parts, contained footprints),
  `lod1BuiltInOtherTile`, and `replacesLod1TileWhole`. `groundRef` is the bare-earth DEM at the tile anchor
  (median within 5 m), the same quantity as `tools/buildings`: taken verbatim from its manifest when it has the
  tile, else sampled here from the DEM (`demAtAnchorHereNavD88M` is always recorded; it agrees with
  `tools/buildings` to 0-3 cm); the median ground of the tile's buildings only when the anchor has no DEM
  (source `buildings`). Rerun `run_roofs.py tiles` whenever `tools/buildings` rewrites its manifest; `validate`
  reports any drift.
- `buildings/<type>_<id>.json` (metadata), `buildings/<type>_<id>.npz` (the soup, the three parts with their
  UVs, and up to 40k lidar points with residuals). Outputs of footprints no longer built are removed.
- `parts/<type>_<id>.glb`: meshes `roof`, `walls`, `base` (part UVs) in KSA axes at the building's own anchor
  (centroid on the sphere, z = 0 at its ground), for inspection or per-building use.
- `roof_ortho/<type>_<id>.jpg`: the NOAA 25 cm crop of `ortho_window_6343`; the roof part UVs map onto it.
- `report.json`, `buildings.csv`: validation (below), `excluded.json`, `catalog.json` (incl. skipped footprints).

Previews (`D:\KSAData\previews\roofs\`): `site_oblique.png`, `site_oblique_area1/2.png`, `megabays_a/b.png`, `tankfarm_N.png` (+ `_topdown`),
`building_<id>.png` (houses, office), `topdown_areaN.png`, `topdown_megabays.png`. Lidar points are drawn over
the meshes coloured by residual (red above the model, blue below, white within 0.3 m).

Offline tests (no lidar needed): `D:\KSAData\venv\Scripts\python.exe -m pytest tools\roofs\tests -q`
(holes, multipolygons, pinches, T-junctions, sub-mm offsets, checkerboard vertices, all cylinder caps, lying
tanks, relation rings, exclusion switches, skip rules).

## Results (run of 2026-12-13 01:33, 497 footprints, about 70 s for `all` on 14 workers)

| roof type | count | % | median RMSE (m) |
|---|---|---|---|
| fallback (LoD1 prism / footprint tank / flat p90) | 344 | 69.2 | - |
| flat | 57 | 11.5 | 0.17 |
| complex | 38 | 7.6 | 0.13 |
| cylinder / tank | 22 | 4.4 | 0.34 |
| gable | 16 | 3.2 | 0.11 |
| shed | 9 | 1.8 | 0.26 |
| hip | 6 | 1.2 | 0.17 |
| skipped (no ground: outside lidar and DEM) | 4 | 0.8 | - |
| lattice prism (Tower 2) | 1 | 0.2 | - |

Fallback reasons: no lidar 194 (built after the 2023 survey), low lidar coverage 99, roof under 2-2.5 m in the
2023 lidar 40 (vehicles/containers on lots built later: static caravans, Starbase Medical, way/1343347732...),
fit failed 5, tank/lidar mismatch 4, too few points 1, under construction in 2023 (Mega Bay 2) 1. 33 buildings
are hybrids (low faces lifted), the Starfactory the largest (30 % of its roof at the 16.3 m LoD1 height).

Fitted buildings (148): RMSE median 0.17 m, p90 0.60 m (inlier RMSE median 0.14 m, p90 0.44 m), median 99 % of
points within 0.5 m. Ridge vs the max-surface-height raster p98: median |diff| 0.11 m, p90 1.03 m. Eave vs the
MSH band: median |diff| 0.43 m, p90 1.46 m. Lidar ground - DEM: median -0.02 m. All 493 solids are
edge-manifold at 0.1, 1 and 5 mm welds. 20 tiles (the same 20 as `tools/buildings`), 114k triangles; every tile
reads back with one primitive, unit normals, 32-byte stride, no triangle straddling two trim bands and
>= 99.85 % of triangles wound to agree with their normals. Cross-checks: excluded set = LoD1's (57 outlines),
skipped set = LoD1's, groundRef identical to the LoD1 manifest on all 20 tiles, no overlapping footprints,
whole-tile swap safe on all 20 tiles.

Known issues:
- The Starfactory (relation/20322867) is a hybrid: its 2023 roof stands over about half the outline (lidar
  faces up to 45.9 m, the tall west bay included); the rest is at the OSM 16.3 m. RMSE 3.5 m over the points
  of the lidar faces (inlier 0.48 m): the roof is a patchwork of construction-era levels.
- Mega Bay 1's roof edge in the 2023 lidar spills ~1,000 m2 beyond its OSM outline; those points are left to it,
  so the Raptor Nest is a clean 15.5 m box (RMSE 1.4 m from facade returns, inlier 0.18 m). Its MSH ridge check
  reads -84 m because the MSH raster carries the same overhang.
- S20 / B12 sit 2.5-3.5 m off their OSM circles (the cylinders follow the lidar). S20 has an ogive nose
  (ridge 53.5 m vs lidar p99 53.1 m, RMSE 0.33 m); B12 a flat top (71.0 m, RMSE 0.56 m).
- 15 houses have sloped roofs whose eaves sit 1.5-2.0 m above the ring-median ground (face centres above 2 m).
- Many residential roofs with porches or dormers classify as complex; lidar is Jan-Feb 2023, so later buildings
  stay LoD1.

## Exclusions

Footprints matched by `tools/buildings/exclusions.json` (Tower 1, the OLM-A mount, the Pad A slab, the Pad A
tank farm's tanks and vaporizers: derived from KSAStarship's `KSAStarbaseLaunchSite.xml`,
`KSAStarbasePadAssets.xml` and `KSAStarbaseTowers.toml`) are never built. The file's switches are honoured: an id
entry counts only when its own `active`, and its zone's or group's `active`, are not false (so the inactive
`display_vehicles` group excludes nothing). Without the file, built-in zones around the `Starbase OLM A` landmark
are used. Tower 2 (Pad B) and Pad 2 are not modelled by KSAStarship and are generated (Tower 2 as its LoD1 prism).

## Licence and attribution

Footprints (c) OpenStreetMap contributors, ODbL 1.0 (the meshes are a Produced Work). USGS 3DEP lidar and
rasters, NOAA NGS imagery: public domain.
