# Offline building generation

For the Cape, see [LC-39A inputs, bake and previews](../../docs/research/14-lc39a.md).

For both merged sites, see [ground cleanup, roof alignment and comparisons](../../docs/research/site-photo-cleanup.md).

## Starbase

Turns OSM footprints plus USGS lidar heights into merged, tiled building meshes the mod can place as
PartModel instances (research 01 §2.5, milestone M7). Everything runs offline in the data venv and writes
under `D:\KSAData`, never into the repo.

```
D:\KSAData\venv\Scripts\python.exe tools\buildings\make_exclusions.py     # only when KSAStarship's site changes
D:\KSAData\venv\Scripts\python.exe tools\buildings\build_buildings.py     # tiles, manifest, CSV, report
D:\KSAData\venv\Scripts\python.exe tools\buildings\preview_buildings.py   # PNGs in D:\KSAData\previews\buildings
D:\KSAData\venv\Scripts\python.exe -m pytest tools\buildings\tests
```

Packages (pip, in the venv): rasterio, pyproj, numpy, shapely, mapbox_earcut, pygltflib, matplotlib, pytest.
Rasters still downloading (`*.part`) are ignored, so a rerun after the downloads finish fills in lidar heights.

## Inputs

| Input | Default path | Used for |
|---|---|---|
| OSM API `/map` extract (ODbL) | `D:\KSAData\raw\osm\starbase_osm_map_20261212.json` | footprints, tags (height, levels, roof:shape, man_made) |
| USGS Maximum Surface Height Raster, 1 m, early 2023 | `D:\KSAData\raw\elevation\usgs_msh\*.tif` | top of structures |
| USGS 3DEP 1 m bare-earth DEM | `D:\KSAData\raw\elevation\usgs_1m\*.tif` | ground under each building; nDSM = MSH - DEM |
| `exclusions.json` (this folder) | | what KSAStarship already models |

Both sources are warped once (nearest neighbour) onto one in-memory 1 m grid in the DEM's CRS (EPSG:26914)
covering every footprint plus a 3 km probe square around the origin; the MSH tiles' compound "UTM 14N + NAVD88"
CRS is reduced to its horizontal part so nothing is shifted vertically. A full run takes about 20-70 s.

The MSH raster's meaning (elevation vs height above ground) is detected at run time by comparing it with the
DEM on ground at least 1.5 m off NAVD88 zero (most of Starbase is tidal flat within a metre of zero, where both
readings fit). At Starbase it is an **elevation** (median |MSH - DEM| 0.17 m vs |MSH| 2.3 m on raised ground);
the result is in `report.json` → `inputs.mshMode`.

## Pipeline

1. **Footprints** (`esbuildings/osm.py`). Closed ways and `type=multipolygon|building` relations with
   `building=*`, `building:part=*` or `man_made=storage_tank|silo|tower|water_tower|chimney`. Relation rings
   are stitched from member ways in either direction; invalid outlines are repaired with `make_valid`.
2. **Skips**: `location=underground`, flame trenches, `building=ruins|demolished|no`, `layer<0` without a height.
   After classification, footprints with no DEM under them are skipped too (`report.json` → `outsideDem`;
   `--keep-outside-dem` builds them with bases at 0). At Starbase these are four sheds about 4.5 km south,
   across the Rio Grande in Mexico, outside USGS 3DEP coverage.
3. **Exclusions** (`exclusions.json`, see below).
4. **building:part**: an outline is replaced by its parts only when they cover ≥80 % of it and one reaches the
   ground. OSM has Tower 2 with only its 6 m crown as a part; the strict Simple-3D-Buildings rule would leave
   the crown floating at 138 m. When the covering parts all float, the outline is kept but capped at their
   lowest `min_height` (Tower 2's body stops at 138.5 m under the crown), so the two never overlap and z-fight.
5. **Heights** (`esbuildings/heights.py`), first that applies:
   1. `height` (units parsed: `"50.3 m"`, `"30 ft"`, `12'6"`, `"10,5"`), else `building:levels` × 3 m + `roof:height`,
      else, for `parking=multi-storey` only, a deck count in `note`/`description` ("6-storey parking structure")
      × 3 m (source `osm_levels`, flagged);
   2. **nDSM**: samples on a 1 m grid inside the footprint eroded by 0.75 m (keeps wall-edge pixels out),
      MSH − DEM. Spikes above Q3 + 3·IQR + 2 m are rejected (crane jibs, the ~201 m crane next to the Pad A
      tower); the height is the 90th percentile of the rest. Lattice towers (`man_made=tower`) use the 98th
      percentile with no fence. It falls through when the p90 is below 1.5 m (no structure in early 2023) or
      when less than half of the footprint is at least 1.5 m up (bushes, a slab under construction or a
      neighbour's edge; at Starbase these are mostly houses and halls mapped after the 2023 lidar). The
      cover rule is skipped below 12 m²: a footprint only a few pixels across gets its cover fraction from
      the 1 m grid and the WGS84/NAD83 offset, not from the building;
   3. class default (`CLASS_DEFAULT_HEIGHT`; `building=yes` is 8 m inside industrial land use, 5 m elsewhere;
      tanks ≈ 1.1 × diameter; anything named "...bunker" 3.5 m), capped at max(3 m, 2.5 × √area) so a
      1 m² vaporizer or post does not become a 10 m column (`man_made=tower` is exempt).

   Horizontal tanks without an OSM height take their footprint width (`footprint` source): a lying tank is as
   tall as it is wide, and the lidar over rebuilt tank rows gave 2.6-9.2 m for identical tanks.
   When OSM and nDSM disagree by more than max(3 m, 30 %) the building is flagged in `report.json`.
6. **Shapes** (`esbuildings/classify.py`, `shapes.py`):
   - `prism`: footprint extruded, walls cut into one row per storey, foundation row 2.5 m below grade (plus the
     ground dip under the footprint). Roofs: flat (default), `gabled` (also gambrel/hipped/pyramidal, on
     footprints at least 80 % rectangular; ridge along the long axis), `skillion` (honours `roof:direction`,
     else falls across the short axis), `barrel` (`roof:shape=round` on a rectangle). Holes get inward walls.
   - `vtank`: storage tanks/silos (`man_made`), plus round footprints (circularity > 0.85) that read as steel
     cylinders: rockets on display (`historic=monument`, `building=rocket`), metal-clad parts, or anything at
     least 2.5 × as tall as it is wide. Smooth cylinder in the tank band, cap from `roof:shape` (dome default for
     tanks, flat for others, cone). Other round buildings (kiosks, the observatory) are prisms with their
     class's wall band.
   - `htank`: storage tanks with aspect ≥ 1.8 (or `round` and ≥ 1.4): lying cylinder with ellipsoidal heads on two
     concrete saddles.
   - `building=roof|carport`: a 0.6 m slab at the top with nothing under it. `min_height` parts float and get
     an underside.
7. **Tiles** (`esbuildings/tiles.py`): 250 m squares on the origin landmark's tangent plane; each building goes to
   the tile holding its centroid (large ones overhang; the manifest bounds include that). Two LODs per tile.
8. **Validation** (`esbuildings/validate.py`): every glb is read back and checked for index range, unit normals,
   winding against normals, and every triangle's UVs inside one band. Results are in `report.json`.

### LODs

| | LOD0 | LOD1 |
|---|---|---|
| footprint | as mapped | simplified, 1 m tolerance |
| cylinders | ~1 m segments (12-48) | ~4 m segments (8-16) |
| dome rings | 6 | 2 |
| roof UVs | 8 m strips (textured) | one piece, band's middle row |
| small objects | all | drops < 20 m² unless ≥ 6 m tall |

Suggested switch distances (in the manifest): LOD0 to 1.5 km, LOD1 to 8 km, then cull.

## Exclusions (`exclusions.json`)

Written by `make_exclusions.py` from read-only sources:

- `Content/Core/Astronomicals.xml`: landmark `Starbase OLM A` (25.99614384 N, -97.15441574 E). It is also the
  site origin for the tile grid.
- `KSAStarship/mod/KSAStarbaseLaunchSite.xml`: the landmark's StaticObject is `KSAStarbasePad_Prefab_BaseA`.
- `KSAStarship/mod/KSAStarbasePadAssets.xml`: BaseA's slab collider (`BoxCollider1`, 120 m E-W × 80 m N-S,
  centre 5 m west of the landmark).
- `KSAStarship/mod/KSAStarbaseTowers.toml` and `vehicles/starbase/vehicle.xml`: the mount (`KSAStarbase_Prefab_MountA`)
  with its axis on the landmark and the tower (`KSAStarbase_Prefab_TowerA`) 32 m west of it. The OSM Tower 1
  outline sits 1.9 m from that position, which confirms vehicle +Y = east.

Zones (most specific first): `tower_1` (r 15 m), `olm_a_mount` (r 15 m), `pad_a_base` (slab + 3 m) match
anything; `pad_a_tank_farm` (the OSM "SpaceX Orbital Launch Pad Tank Farm" area) matches only storage tanks and
vaporizers, so the GSE buildings stay. The resolved OSM ids are listed with reasons, each naming its `zone`
(or `group`). A zone's or group's `"active"` flag switches its id entries as well, so either `"active": false`
on the zone or `--tank-farm off` brings the tanks back. KSAStarship does **not** model the tank farm today; it
is excluded because plan decision D8 lists it.

Group `display_vehicles` (no polygon) lists the retired rockets on display: B12, S20, Starhopper with its
parts, and the HLS nosecone (`historic=monument`, `building=rocket`, or a description naming a numbered
Ship/Booster or a prototype, plus any building:part standing on one). It is **inactive** by default, so they
are generated as static steel cylinders; set its `"active"` to true (or `--display-vehicles on`) to drop them
if they clash with KSAStarship's flyable vehicles.

## Outputs (`D:\KSAData\buildings\starbase\`)

- `tiles/<id>_LOD0.glb`, `tiles/<id>_LOD1.glb`: one mesh, one primitive, one material each; POSITION, NORMAL,
  TEXCOORD_0 and uint16/uint32 indices; one node with no transform.
- `manifest.json`: see below.
- `buildings.csv`: one row per generated building: OSM id, name, class, tile, lat/lon, area, shape built,
  height, min height, roof height, **height source** (`osm_height`, `osm_levels`, `ndsm`, `footprint`,
  `default`), the OSM tags it came from, nDSM count/p50/p90/p98/max and rejected samples, DEM ground, UV band,
  industrial-area flag, flags.
- `report.json`: counts, height-source and shape breakdowns, skipped/excluded/replaced lists with reasons,
  LOD vertex/triangle totals, per-tile validation, flagged buildings.

### Frame

Vertices are tile-local in the game's assembly frame: **+X up, +Y east, +Z north**, metres, CCW front faces.
This is the frame `LandmarkReference.UpdateStaticObjectRenderData` builds (KSAsource.cs ~13870-13883: matrix rows
up, east, north, origin, from `GetAxesCcf` at ~13853), so the mod can reuse that construction. The frame is
right-handed (up × east = north), so glTF's CCW rule needs no flip. The game ignores node transforms and does
no axis conversion on load (`MeshReference.Load` → `GltfUtils.LoadMeshAssetForPrim`).

Positions follow KSA's sphere (R = 6,371,000 m, geodetic lat/lon used directly as in `format.md` §1), not the
WGS84 ellipsoid, so buildings line up with imagery draped through the same mapping. Each vertex already includes
the drop of the sphere below the tile's tangent plane (≤ 3 mm inside a tile, but free).

Heights: `x = 0` is `groundRef.navd88M`, the bare-earth DEM ground **at the anchor** (median of the DEM
within 5 m of it; `groundRef.source: "anchor"`). Only when the anchor has no DEM does the median ground of the
tile's buildings stand in (`source: "buildings"`; none at Starbase today), and then x = 0 is not the terrain
at the anchor. Each building's base is placed by `groundMode`:

| groundMode | base of each building | use with |
|---|---|---|
| `relative` (default) | its median DEM ground − `groundRef` (`tiles[].baseRangeM` gives the spread, Starbase −1.6 to +6.2 m) | datum B, real elevation: game terrain follows the DEM |
| `flat` (`--ground-mode flat`) | 0 | datum A (plan D3), the levelled 65 m plateau |

Do not put `relative` tiles on a flat plateau: their bases sit up to a few metres above or below it. Foundations
reach 2.5 m below each base, plus the ground's dip under the footprint, so small mismatches with the game
terrain never show a gap.

### manifest.json

```jsonc
{
  "format": "earthstream-buildings", "version": 1,
  "site": { "name": "starbase", "originLandmark": "Starbase OLM A", "origin": {"lat": .., "lon": ..},
            "tileSizeM": 250, "planetRadiusM": 6371000, "tileGrid": "..." },
  "frame": { "axes": "+X up, +Y east, +Z north ...", "origin": "...", "winding": "CCW", "units": "metres" },
  "groundMode": "relative",          // or "flat"
  "heightDatum": "...", "placement": { "relative": "...", "flat": "..." },   // the rules below, in words
  "material": { "name": "EarthStream_BuildingTrim_Material", "uvLayout": { ...bands... } },
  "lodSuggestion": [ {"lod": 0, "maxDistanceM": 1500}, {"lod": 1, "maxDistanceM": 8000} ],
  "attribution": [ "(c) OpenStreetMap contributors, ODbL 1.0 ...", "USGS 3DEP ..." ],
  "tiles": [ {
    "id": "sb_w014_s005",            // e/w and n/s tile index from the origin tile
    "i": -14, "j": -5,
    "anchor": {"lat": .., "lon": ..},        // frame origin, on the sphere
    "siteOffsetM": {"east": .., "north": ..},
    "groundRef": {"navd88M": 1.48, "source": "anchor"},   // x = 0; "anchor" | "buildings" | "none"
    "baseRangeM": [-1.0, 6.24],       // lowest / highest building base above x = 0 in this groundMode
    "bounds": {"min": [x, y, z], "max": [x, y, z]},   // tile frame, LOD0 and LOD1 together
    "radiusM": 180.2,                 // bounding sphere about the anchor, for culling
    "buildingCount": 37,
    "lods": [ {"lod": 0, "file": "tiles/sb_w014_s005_LOD0.glb", "mesh": "EarthStream_Starbase_sb_w014_s005_LOD0",
               "vertices": .., "triangles": .., "buildings": .., "bytes": ..}, {"lod": 1, ...} ],
    "osm": ["way/123", ...]           // buildings in this tile (ODbL provenance)
  } ]
}
```

### How the mod should place a tile (not implemented here)

1. Register each glb as a `MeshAtlas` (the MeshReference Id is the glTF mesh name, which is unique per tile and
   LOD and never starts with `_Col`) and one `PartModel` per tile/LOD with the shared material. PbrMaterials
   need Diffuse, Normal and AoRoughMetal textures (KSAsource.cs ~235688-235698); the trim texture is not made yet.
2. At load, per tile: CCF direction from the anchor lat/lon, axes as `GetAxesCcf`, and the height of x = 0:
   - datum B with `relative` tiles: the game terrain at the anchor (`GetSurfacePositionEclFromCce(accurate)`),
     which is the DEM ground there, i.e. `groundRef`; or, equivalently and needed for a tile whose
     `groundRef.source` is `"buildings"`, R + `groundRef.navd88M` + the site's datum offset along the up axis;
   - datum A with `flat` tiles: the plateau surface at the anchor (terrain after the Starbase decals).
3. Each frame (prefix on `PartModelRenderer.UpdateRenderData`): cull by `radiusM`, pick the LOD by distance,
   `AddInstance` with the Asmb→Ego matrix built like `UpdateStaticObjectRenderData`.

## Trim texture UV layout

One square texture, Repeat sampler (the game's `PartModelColorSampler`). U tiles freely; V selects a band, and
geometry is cut so no triangle crosses a band edge:

| Band | V range | Content | Mapping |
|---|---|---|---|
| industrial_wall | 0.000-0.125 | corrugated metal, one storey | u = perimeter distance / 24 m, one row per storey (floor at v1) |
| residential_wall | 0.125-0.250 | siding with windows, one storey | same |
| tank_skin | 0.250-0.375 | white steel, one 3 m ring | cylinders: u = arc length / 24 m |
| concrete | 0.375-0.500 | foundations, bunkers, saddles | one row |
| roof | 0.500-1.000 | roofing, 8 m across | u = along the long axis / 16 m, 8 m strips across |

Storey height is the wall height divided by round(height / 3 m), so rows end exactly at the eaves. Tank caps,
horizontal tanks and LOD1 roofs use the middle row of their band.

V follows glTF: 0 is the top row of the image, and the game's loader passes TEXCOORD_0 through unchanged
(`RenderCore.Gltf.GltfUtils` in Planet.Render.Core.dll), so each storey and tank ring is mapped upright: its
floor at the band's lower edge (v1), its ceiling at v0. Draw the trim sheet the right way up.

## Known limitations

- **Two eras.** OSM is Dec 2026, the lidar and the NOAA imagery early 2023. About 270 buildings (the new housing
  north-west of the village, Pad 2's GSE halls, the Gigabay, Mega Bay 2) were not standing in 2023 and use OSM
  or class-default heights; the CSV's `flags` column says which. Ground under them is the 2023 DEM too, so a
  building on a pad raised since then stands on the 2023 ground in `relative` mode (Tower 2's base is at the
  2023 natural ground, 1.45 m NAVD88, level with its tile's anchor ground, not on today's raised pad). In
  game the decal-flattened terrain decides; consider `flat` there.
- **Lattice towers are solid.** Tower 2 is a 138.5 m solid prism plus its 6 m crown part.
- **Rockets on display.** B12 (69 m), S20 (50.3 m), Starhopper and the HLS nosecone are mapped as buildings and
  generated as static steel cylinders (group `display_vehicles`, inactive). Oliver to decide whether to drop them.
- **Areas mapped as buildings.** Some OSM `building=industrial` outlines are fenced GSE/tank compounds ("Pad 2
  LOX GSE", "Pad 2 CH₄ GSE", ~1,200 m² each) and come out as 10 m boxes.
- **Horizontal datum.** OSM is WGS84, the rasters NAD83; PROJ uses a null transform between them (≤ ~1.5 m),
  which the 0.75 m footprint erosion mostly absorbs. Footprints line up with the NOAA imagery in the previews.

## Licence

Meshes derived from OSM are a Produced Work under ODbL: credit "© OpenStreetMap contributors" in the game and
README. If the footprint geometry itself is ever shipped as data (e.g. a runtime generator), that data must be
ODbL. USGS rasters are public domain.

## Merged set for the game (M7, research 06)

`merge_buildings.py` joins this tool's LoD1 output with the fitted LoD2 roofs from `tools\roofs`
(`D:\KSAData\buildings\starbase_lod2`) and writes the set the mod loads, `D:\KSAData\buildings\starbase_merged2`:

```
D:\KSAData\venv\Scripts\python.exe tools\buildings\merge_buildings.py
D:\KSAData\venv\Scripts\python.exe tools\buildings\preview_buildings.py --build D:\KSAData\buildings\starbase_merged2
```

* Selection per OSM id: LoD2 where its fit passed (RMSE of inliers <= 1 m, >= 50 % of points within 0.5 m, watertight,
  not a fallback); LoD1 otherwise. Pieces of a building that LoD2 covers as one solid are dropped only when that
  cover is itself LoD2. Exclusions (`exclusions.json`, KSAStarship's pads and tank farm) are re-checked here.
* Every building is its own mesh per LOD (LOD0 detailed, LOD1 a plain prism or tank where it is big enough to be
  seen past 1.5 km), anchored at its footprint centroid, x = 0 at its own ground, with the bottom ring pushed 8 m
  down as a plinth. The mod samples the game terrain at `terrainSamples` and stands the building on it (datum A).
* `manifest.json` (version 2) lists tiles, buildings, meshes, keys, LOD settings and the attribution; `report.json`
  and `buildings.csv` summarise the choice. The merge reads every tile back and fails on any mismatch.
* Tests: `pytest tools\buildings\tests` (test_merge.py covers the selection, plinth, outlines and glb round trip).

## Materials: site atlas (M7b, research 06 §5.3)

`merge_buildings.py` ends by running `texture_buildings.py` (skip it with `--no-materials`); it can also be rerun on
its own, and it keeps the merge's trim-UV tiles in `trim\` so it can run again without a new merge:

```
D:\KSAData\venv\Scripts\python.exe tools\buildings\texture_buildings.py        # about 40 s
D:\KSAData\venv\Scripts\python.exe tools\buildings\preview_materials.py        # before/after renders, about 5 min
dotnet run --project tools\buildings\TextureCheck                              # loads the textures with the game's code
```

* **One material for the whole set** (the merged mesh's vertex layout is fixed, so no vertex colours): a 4096 x 2048
  diffuse atlas (sRGB values in R8G8B8A8_UNORM, as the game's mesh shader applies gammaToLinear) and 2048 x 1024
  normal and AoRoughMetal maps (R = AO, G = roughness, B = metallic), each as a KTX2 with a full mip chain and a PNG.
* **Rows 0-767: 16 procedural wall trims** (`esbuildings\trims.py`), one storey (3 m) in 48 rows, repeating in U every
  256 m: white, light, dark and black corrugated metal, white and grey insulated panels, black and white siding, tan
  and grey stucco, Airstream aluminium, shipping container, concrete, stainless tank steel, white tank, tent fabric.
  Trims are chosen per building (`esbuildings\materials.py`) from OSM tags (`building`, `man_made`, `building:colour`),
  shape (tanks), height and the photo's roof brightness; houses get a stable hashed mix that favours the dark
  village siding. Tanks and display vehicles are stainless (metallic 1, roughness 0.3).
* **Rows 768-831: a palette** of 8 x 8 cells for roofs with no usable photo (a plain colour by category).
* **Rows 832-2047: roof crops** from the NOAA 2022 ortho (0.25 m), or NAIP 2024 (0.6 m) for buildings put up after
  the NOAA flight (manifest flag `post2023`, a LoD1 "2023" reason, or inside the baker's NAIP override polygons).
  Each crop is an oriented rectangle around the roof, packed with a skyline packer at the finest metres per texel
  that fits (0.25 m now). Neither photo is a true ortho: a roof at height h appears displaced by k·h; k is fitted per
  photo by sliding tall buildings' outlines over the image edges (`estimate_lean`), spread to every building by a
  distance-weighted field, and applied to the roof UVs. A roof whose photo looks like vegetation or like the ground
  around it is tried in the other photo, then falls back to the palette; tall LoD1 buildings the 2023 lidar barely
  saw (Mega Bay 2, the Gigabay) are not in either photo finished and take the palette directly.
* Outputs in the set: `tiles\*.glb` with atlas UVs (`extras.uvLayout = earthstream-site-atlas-1`), `materials\`
  (`materials.json`, the KTX2 and PNG files, `atlas_preview.jpg`), `manifest.json` gains `materials` and per building
  `material` and `palette`, and `report_materials.json` gives each building's choice, source and lean.
* The mod (`src\EarthStream\Buildings\BuildingMaterials.cs`) registers the three textures from these files before
  the game binds its assets, and keeps the plain M7a material when anything is missing, mismatched (`built` in
  `manifest.json` and `materials.json` must agree) or fails to load or bind. `buildingsMaterials = false` turns it off.
* Tests: `pytest tools\buildings\tests` (test_materials.py: KTX2, mips, trims, packing, UV remap, choice, lean).
