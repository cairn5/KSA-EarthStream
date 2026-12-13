# Buildings in game (M7): design

**Build:** 2026.12.7.6067 (`C:\Users\Oliver\Code\KSAsource.cs`, `KSAsource.version.txt`). Line numbers below are from that file.

**Legend**
- **[V]**: checked against the decompiled source, the installed Content, the data on `D:\KSAData` or today's logs.
- **[I]**: inference, to be confirmed by the first test that touches it.

**Inputs read:** `tools\buildings\README.md`, `tools\roofs\README.md`, research 01 §2.5, both manifests and CSVs under `D:\KSAData\buildings\`, `tools\buildings\exclusions.json`, the `starbase-descent` screenshots (taken 20261213-035845).

---

## 1. Verdict

Buildings can go in as a pure mod with no Vulkan code of our own [V]:

- **Loading meshes.** The game's own glTF path builds the GPU meshes: `RenderCore.Gltf.GltfLoader`, then `MeshReference.Load`, then `DeviceMeshInterleaved`.
  - The catch: every interleaved mesh shares **one vertex buffer and one index buffer**. They are sized when the first mesh binds, in `ModLibrary.Bind`.
  - So our meshes must be created **before `ModLibrary.Bind`**. A Harmony prefix on `ModLibrary.Bind(Renderer)` does this. EarthStream's `[StarMapImmediateLoad]` already runs during `PrepareAll`, long before `Bind`. Today's log shows it: "Loading from…" at 05:12:04.377, with the `Bind` boot stage at 05:12:07.146.
- **Drawing.** Each building is a `PartModelModule.Template` that we build in code. Every frame, in a postfix on `Celestial.UpdateRenderData(IViewport,int)` for Earth, we call `PartModel.Get(template).AddInstance(...)` with a camera-relative (Ego) model matrix.
  - The matrix is built the same way the game places launch-pad static objects (`LandmarkReference.UpdateStaticObjectRenderData`).
  - What this path gives: GPU instancing, multi-draw-indirect and cascaded shadow casting.
- **Height.** Each building's base comes from **KSA's own terrain**, sampled at its footprint with `Celestial.GetTerrainHeightFromDirCcf(dir, accurate: true)`. That is the same call physics uses. It is sampled once per session, when the terrain is ready.
  - This works on the 65-110 m datum-A ground today, on an M6-flattened plateau, and on datum B later. Nothing in the data changes.

**The main data change: per-building meshes, not merged tiles.**
- Under datum A, buildings in the same 250 m tile stand on different KSA heights. KSA's grass TilingDetail rolls the build site by tens of metres (research 01 §2.4).
- A merged tile mesh has one vertical offset, so it cannot follow that.
- The merge therefore writes one mesh per building per LOD. The meshes are still grouped in 250 m tile files, and there is one manifest.

---

## 2. The merge: one Starbase set, LoD2 where fitted, LoD1 otherwise

### 2.1 What exists [V]

| Set | Path | Content |
|---|---|---|
| LoD1 (`tools\buildings`) | `D:\KSAData\buildings\starbase\` | 20 tiles × LOD0 and LOD1, merged per tile, `groundMode: relative` |
| | | 501 buildings; height sources: default 267, nDSM 180, OSM height 34, footprint 18, OSM levels 2 |
| LoD2 (`tools\roofs`) | `D:\KSAData\buildings\starbase_lod2\` | 20 tiles, `*_LOD2.glb`, 114k triangles |
| | | 497 footprints: 148 fitted, 344 fallback, 4 skipped (no ground), 1 lattice prism (Tower 2) |
| | | Per building: `buildings\<type>_<id>.json` (with `fallback`, `trim`, `ground`, `heights`, `fit`), `.npz` (soup and parts), `parts\*.glb`, `roof_ortho\*.jpg` |

The two sets share the same tile grid, tile ids, tile anchors and `groundRef`. Both have the same 57 KSAStarship exclusions applied. The LoD2 manifest already lists `lod1Keep`, `lod1Covered` and `lod1BuiltInOtherTile`, and `replacesLod1TileWhole = true` on all 20 tiles.

Footprint area totals 196,576 m². The Starfactory alone is 88,535 m². The 148 fitted buildings cover 113,256 m².

### 2.2 Selection rule (per OSM id)

Take the union of LoD1-built and LoD2-built ids. Remove the active `exclusions.json` entries; the merge re-checks this even though both generators already applied it. Then, per building:

1. **Use LoD2** when its `meta.fallback` is null, `solid.watertight` is true, and the fit is good: `fit.rmse_inlier ≤ 1.0 m` and `within_0_5m ≥ 0.5`.
   - This covers roof types flat, gable, hip, shed, complex and cylinder, and the htank kind.
   - Hybrids such as the Starfactory are accepted but flagged.
2. **Use LoD1** for every LoD2 fallback: `no_lidar` 194, `low_lidar_coverage` 99, `low_roof_2023` 40, `fit_failed` 5, `tank_lidar_mismatch` 4, `too_few_points` 1, `under_construction_2023` 1, and `lattice_prism` (Tower 2).
   - Why: the LoD2 stand-in is a flat p90 prism. LoD1 keeps the OSM `roof:shape` roofs, tank and htank shapes, and better-documented heights.
   - The roofs README says to keep the LoD1 prism when its height source is better. This rule applies that to every fallback.
3. **lod1Covered** pieces (building:parts, footprints inside a bigger one) are dropped only when their covering building is LoD2. With LoD1 they stay, as LoD1 built them.
4. **Skip** the `no_ground` and `outsideDem` footprints: the 4 sheds in Mexico. Both tools agree on these.
5. **Display vehicles** (B12, S20, Starhopper, the HLS nosecone) follow `exclusions.json` → `groups.display_vehicles.active`. They are inactive today, so they are built. That is still Oliver's call (tools\buildings README).

Expected result: about 493 buildings, about 148 of them LoD2. The merge report must reconcile the counts exactly against both inputs. Every id must end up in exactly one of: chosen-LoD2, chosen-LoD1, covered, excluded, skipped.

### 2.3 Geometry changes in the merge

All of these are done by our own new code (a merge step in `tools\buildings`). It reads both tools' outputs and the per-building arrays.

- **Per-building frame.** The anchor is the footprint centroid on the sphere. Axes are KSA Asmb: +X up, +Y east, +Z north, CCW, metres, sphere drop included, the same frame as the tiles now.
  - x = 0 is **the building's own ground**, not the tile's `groundRef`.
  - For LoD2 that is `meta.ground` (the ring median of class-2 points). For LoD1 it is `ground_navd88` from its CSV.
  - The structure keeps its real height above its own ground. Only the base moves, at run time.
- **Deep plinth.** Every vertex at the foundation level (x at or below the current −2.5 m foundation plus the ground dip, ±1 mm) is moved down to x = −`plinthM`, default 8 m.
  - LoD2 exterior walls and LoD1 foundation rows both end at that level, so this only stretches the bottom wall quads.
  - Those quads are in the concrete band, which is uniform, so the stretched UV does not show.
  - Why: the plinth hides the downhill gap the base rule allows (§4), plus the difference between the render mesh and the CPU terrain height.
- **Far LOD for LoD2 buildings.** This is the LoD1 LOD1 shape of the same footprint, re-extruded to the LoD2 area-weighted mean roof height (from `meta.faces`).
  - Tanks use the LoD2 fitted radius and height.
  - Otherwise the LoD1 nDSM-p90 heights could pop by metres at the LOD switch. The Starfactory's ridge differs from the MSH raster by up to 24.7 m.
- **UVs.** The merge remaps the existing trim bands affinely into the atlas layout of §5.3.
  - LoD1 roofs and far-LOD roofs point at the building's palette cell.
  - LoD2 near roofs point at the building's roof crop in the atlas. The planar ortho UVs come from `res.parts["roof"]`, remapped into the crop rectangle.
- **Mesh names** are globally unique and prefixed, for example `EarthStream_SB_way_984432804_L0` and `…_L1`. KSA uses the glTF mesh name as the `MeshReference` id. Never start a name with `_Col` (`MeshAtlasFileReference.GetMeshId`, KSAsource.cs:106095).
- **Every mesh:** one primitive, one material, POSITION + NORMAL + TEXCOORD_0, uint32 indices, one node with no transform.
  - The game ignores node transforms. Its interleaved path always uses a 32-byte stride and uint32 indices (KSAsource.cs:49101-49146).

### 2.4 Output: `D:\KSAData\buildings\starbase_merged\`

- `tiles\<tileId>.glb`: all buildings whose centroid lies in the tile, as separate meshes, both LODs. That is 20 files, about 10 MB.
- `manifest.json`: format `earthstream-buildings`, **version 2**:

```jsonc
{
  "format": "earthstream-buildings", "version": 2, "set": "starbase",
  "site": { "originLandmark": "Starbase OLM A", "origin": {"lat": .., "lon": ..}, "tileSizeM": 250, "planetRadiusM": 6371000 },
  "frame": "+X up, +Y east, +Z north about each building's anchor; x = 0 at the building's own ground",
  "plinthM": 8.0,
  "material": "EarthStream_Buildings_Starbase",
  "lod": { "lod0MaxM": 1500, "hysteresis": 0.1, "minPixels": 2.0, "maxDistanceM": 40000 },
  "exclusions": { "source": "tools/buildings/exclusions.json", "activeZones": [..], "ids": [..] },   // snapshot, for the run-time guard
  "attribution": [ "(c) OpenStreetMap contributors, ODbL 1.0", "USGS 3DEP lidar (public domain)", "NOAA NGS / USDA NAIP imagery (public domain)" ],
  "tiles": [ { "id": "sb_w012_s003", "anchor": {..}, "radiusM": .., "file": "tiles/sb_w012_s003.glb", "buildings": ["way/..", ..] } ],
  "buildings": [ {
      "osm": "way/984432804", "name": "...", "tile": "sb_w012_s003",
      "source": "lod2",                       // or "lod1"
      "reason": "fitted:gable",               // or "lod2-fallback:no_lidar", "lattice", ...
      "anchor": {"lat": .., "lon": ..},
      "groundNavd88M": 1.62,                  // the building's own DEM/lidar ground, kept for datum B
      "heightM": 23.4, "radiusM": 41.0,       // above x = 0, plinth excluded
      "footprint": [[e, n], ..],              // simplified 1 m, metres about the anchor, ≤ 32 vertices (pad-clearance test)
      "terrainSamples": [[lat, lon], ..],     // §4.1, precomputed
      "palette": [u, v],
      "meshes": [ {"lod": 0, "mesh": "EarthStream_SB_way_984432804_L0", "triangles": .., "shadow": true},
                  {"lod": 1, "mesh": "EarthStream_SB_way_984432804_L1", "triangles": .., "shadow": false} ],
      "flags": ["hybrid", "post2023"]
  } ]
}
```

- `buildings.csv`, `report.json`: the selection per id with its reason, reconciled counts, triangle totals and the validation results below.
- `materials\EarthStream_Buildings_Starbase_{Diffuse,Normal,AoRoughMetal}.ktx2` (§5.3).

**Validation** (our own code, offline):
- every glb reads back;
- one primitive per mesh, unit normals, at least 99.8 % of triangles wound to agree with their normals;
- no triangle crosses an atlas region;
- x ≥ −plinthM on every vertex;
- the minimum x of every mesh is −plinthM ± 1 mm;
- mesh names are unique and prefixed;
- `exclusions.json` ids ∩ output = ∅.

---

## 3. How KSA loads, places and draws static meshes

### 3.1 Loading a glb [V]

- XML `<MeshAtlas Path=…>` creates a `MeshAtlasFileReference` (106016).
- `ReadMeshes` (106116) creates one `MeshReference { Simple=false, Interleaved=true }` per glTF mesh and calls `Load(gltfLoader, i, createDeviceMesh: true)` (106515):
  - `GltfUtils.LoadMeshAssetForPrim(…, Normals | UVs)` builds the host mesh. Node transforms are ignored and there is no axis conversion.
  - `CreateDeviceMeshes` (106578) calls `ModLibrary.RegisterBinder` (38387) and runs `new DeviceMeshInterleaved(host)` (49088).
  - That constructor **reserves** `VerticesOffset` and `IndicesOffset` by atomically bumping `DeviceMeshInterleaved.Shared.RunningVertexBufferSize` and `RunningIndexBufferSize` (49113-49145).
- `ModLibrary.Bind` (39589, called at 168289 after `LoadAll`) runs every binder. The first `DeviceMeshInterleaved.Bind` calls `Shared.Build()`, which allocates both buffers at the running sizes (48990-49024).
  - Later meshes would write past the end. `Shared.Rebuild` (49026) only re-creates the buffers when ray tracing is toggled.
- **So the mod does not build Vulkan meshes.** It runs this same loader itself, from a **prefix on `ModLibrary.Bind(Renderer)`**:

```csharp
// pseudo, not final code
if (DeviceMeshInterleaved.Shared.IsBuilt) { Log.Error("buildings: shared mesh buffer already built; skipped"); return; }
using var gltf = new GltfLoader(tilePath);              // RenderCore.Gltf, Planet.Render.Core.dll
for (int i = 0; i < gltf.GltfJson.Meshes.Length; i++) {
    var mesh = new MeshReference { Id = gltf.GltfJson.Meshes[i].Name, Simple = false, Interleaved = true };
    mesh.Load(gltf, i, createDeviceMesh: true);          // registers the binder and reserves shared space
    Keep(mesh);                                          // keep a strong reference for the session
}
```

- The data stays under `D:\KSAData`, read from `dataRoot`. No XML has to be regenerated per data set.
- The `IsBuilt` guard is essential. If a game update moves `Bind` earlier, buildings switch off instead of overrunning the shared buffer (that would mean device-lost).
- Host meshes also keep `PositionsCompare` (one `double3` per index), about 11 MB managed for the Starbase set. That is acceptable.
- **Not for v1:** meshes after `Bind` (any-region generation at run time). That needs the grow-and-copy pattern of `Shared.Rebuild` at a device-idle point, or an arena mesh reserved before `Bind` (research 01 §2.5, "Future"). `GenericMeshRenderer` (80009) can draw from other buffers but casts no CSM shadows.

### 3.2 How the game places static objects [V]

- `Celestial.UpdateRenderData(viewport, frameIndex)` (13480) loops over the body's Locations. `LandmarkReference.UpdateStaticObjectRenderData` (13861) draws statics **only for `IsLaunchPad` landmarks**:
  - `camera.IsVisibleTo(dirCce, celestial)` (11914) is a horizon test.
  - The origin is `camera.EclToEgo(celestial.GetSurfacePositionEclFromCce(dirCce))`, which samples terrain every frame, plus `GroundOffset` along up.
  - Axes come from `GetAxesCcf` (13853): up = the landmark direction, north = −normalize((Z × up) × up), east = up × (−north).
  - The matrix is `double4x4(rows: up, east, north, originEgo)`, row-vector convention, given to `StaticObject.UpdateRenderData` (235270). That packs `Model2Asmb * Asmb2Ego` to float and calls `StaticObjectModel.AddInstance`.
- Do not add Landmarks per building or tile (research 01 §2.5): they show in launch lists, and a new Earth location throws in `PopulateLaunchPadExclusionZones`.

### 3.3 Floating origin and camera-relative rendering [V]

- Everything is drawn in the **Ego frame**: ECL axes, translated so the camera is at the origin (`Camera.EclToEgo`, 11703, is `posEcl − PositionEcl`).
- `StaticObject.vert` and `MeshIndirect.vert` compute `worldMatrix * pos`, then `global.camera.viewProjection`, whose view matrix is a pure rotation (`UpdateViewMatrices`).
- So the per-instance `float4x4` carries a camera-relative translation built in double on the CPU. At 40 km that is about 4 mm of float spacing, fine for buildings.
- Vertices are local to the building and at most about 300 m from its anchor, so they stay well within float precision.

### 3.4 Which renderer: `PartModel` (recommended) or `StaticObjectModel`

Both take a `PartModelModule.Template` and a `float4x4` per instance, so the mod can offer both behind a switch.

| | `PartModel` (`MeshIndirect.vert/.frag`) | `StaticObjectModel` (`StaticObject.vert/.frag`) |
|---|---|---|
| Add instance | `PartModel.Get(t).AddInstance(PerInstanceData{ModelMatrix, StateBitFlag, EmissiveColor, Wetness}, vp, frame)` (143150, 143200); dropped unless the viewport has `RenderPartModels` (143207) | `StaticObjectModel.Get(t).AddInstance(PerInstanceData{ModelMatrix}, vp)` (235643, 235663) |
| Casts CSM shadows | **Yes**: `PartModelRenderer.DepthData.AddCommandsCSM` (145225) when `GameSettings.ShowVesselInCascadeShadows()` (172614-172619) | **No**: no static-object CSM pass exists |
| Receives terrain sun shadow beyond CSM | No (no `getSunShadowFiltered`) | Yes (StaticObject.frag:325) |
| Ambient | `getPBRLightingAmbient` (vessel IBL) | Atmosphere ambient LUT (`ATMOS_LIGHTING`), matched to the pads |
| Emissive (night windows, M9) | Yes, per-instance colour plus an emissive map | No |
| Draws into reflection probes | Yes (probes have `RenderPartModels`) | Yes |

**Recommendation: `PartModel` for v1.**
- Without cast shadows, buildings look pasted on at low sun.
- KSAStarship's Tower 1 is a vessel part, so it is already drawn this way.
- Emissive gives M9 lit windows for free.
- Keep `buildingsRenderer = "staticobject"` as a switch for an A/B.

Per-instance settings:
- `StateBitFlag`: 0 (celestial shadows on). Test bit 5 ("no planet shine"): MeshIndirect.frag adds planet light with `taperFactor` about 1 at the surface, which may light buildings from below.
- `Wetness` 0, `EmissiveColor` 0.

### 3.5 The per-frame hook [V]

- **Postfix on `Celestial.UpdateRenderData(IViewport viewport, int frameIndex)`** (13480), only for Earth.
  - Call order: the per-viewport loop (172122-172181) runs `Universe.UpdateRenderData`, then `PartModelRenderer.UpdateRenderData` (172158), then `StaticObjectRenderer.UpdateRenderData` (172161). Instances added in the postfix are written to the GPU in the same frame.
  - The postfix runs even when Earth has no Locations, because the stock method returns early but postfixes still run.
- Skip a viewport when any of these holds:
  - it lacks `RenderTerrain`;
  - `camera.NearbyCelestial != earth`;
  - `viewport.Mode == CameraMode.Map`;
  - it is a `ReflectionProbe` viewport. Probes are 6 faces of 128 px, so they cost draws for little gain; a config switch turns them back on.
- Wrap the hook in the existing `FailSoft` pattern. An exception switches buildings off for the session, and the game keeps drawing.

### 3.6 Templates [V]

For each building and LOD, created once in the `Bind` prefix after the mesh loads:
- `new PartModelModule.Template { Key = "EarthStream.SB.way_984432804.L0", Mesh = new DataReference<MeshReference>{ Value = mesh }, Material = new DataReference<PbrMaterialReference>{ Value = mat }, ShadowCaster = lod == 0 }` (144579).
- `DataReference<T>.Value` is a public field (37501).
- `Hash` is computed lazily from `Key` (113811), so **set `Key` before anything reads `Hash`**.
- `PartModel.Get` aliases templates by `Key` (143150). Keys must be unique; the prefix makes them so.
- `ContentResolveScope.Track` does nothing outside a content load (36398), so constructing these objects in code is safe.
- `PartModel.Instances` is never pruned. Turning buildings off at run time only stops `AddInstance`.

### 3.7 Placement matrix per building (run time)

Precompute once, after the base height is known (§4):
- `dirCcf = (cosφ cosλ, cosφ sinλ, sinφ)`. This is format.md §1 and the same as `LocationReference.OnDataLoad`.
- `up`, `east`, `north` as `GetAxesCcf`.
- `originCcf = dirCcf · (MeanRadius + base)`.

Per frame and viewport:
- `q = earth.GetCcf2Cce()` (13082);
- `earthEgo = camera.EclToEgo(earth.GetPositionEclFromCce(double3.Zero))`;
- `originEgo = originCcf.Transform(q) + earthEgo`;
- `M = double4x4(up·q, east·q, north·q, originEgo)` in the 13881 layout, then `float4x4.Pack(M)`.

That is about 15 double operations per building. No terrain is sampled per frame (unlike the stock static path).

### 3.8 LOD and culling

- **Site gate.** Skip everything when the camera is more than 60 km from the site origin.
- **Tile gate.** Skip a tile whose bounding sphere is below the horizon or outside the view frustum. Use a cheap dot-product horizon test and `camera.IsSphereOutsideFov(egoCentre, radius)` (12030).
  - Within 2 km, do not frustum-cull tiles and buildings. CSM casters just off-screen still have to throw their shadows into view.
- **Per building:**
  - Cull when the projected diameter `2·radiusM / dist · (viewportHeight / FOV)` is under `minPixels` (2 px).
  - Otherwise use LOD0 below `lod0MaxM` (1500 m), switching back at 1650 m (10 % hysteresis), and LOD1 beyond.
  - Hard cap at `maxDistanceM` (40 km).
  - At 1080p and 60° FOV, a 5 m house drops out at about 5 km, while a Mega Bay (radius about 100 m) stays until the 40 km cap.
- **Shadows:** `ShadowCaster` is true on LOD0 only. The CSM cascades only cover the near range anyway.
- **Budget:**
  - At most about 500 instances; the 1,000 PartModels are LOD0 and LOD1 per building.
  - One multi-draw-indirect call, plus 4 CSM cascades.
  - Under 150k triangles in view. Vertex/index memory is about 10 MB in the shared buffer.
  - The only CPU risk is the game's own loop: `PartModel.WriteInstancesToGpu` for every PartModel × every visible viewport (§7, risk 5).

---

## 4. Vertical datum A: base height per building

### 4.1 Samples (offline, in the manifest)

- The centroid.
- Up to 16 points along the simplified footprint outline, spaced evenly by perimeter and **inset 1.0 m** towards the centroid.
- For footprints over 1,500 m², an interior grid at 20 m spacing, capped at 48 points. The Starfactory, Mega Bays and Raptor Nest are much bigger than one terrain wavelength's flat patch.
- That is at most 65 samples per building, about 6k for the whole site.

### 4.2 Sampling (run time, once per session)

- Start when the camera is within 200 km of the site and `earth.HasTerrainHeightmap` (12695) is true.
- Readiness check: sample the landmark first. `Terrain.GetTerrainHeight` (15567) returns **exactly 0.0 when there is no heightmap**. The stock pad decal puts OLM-A at about 65 m.
  - Accept when the value is in [40, 120] m. Otherwise retry for up to 600 frames, then give up with a log line.
- Call `earth.GetTerrainHeightFromDirCcf(dir, accurate: true)` (13344, to `Terrain.GetTerrainHeight`). This is the bicubic heightmap plus TilingDetail plus decals, i.e. **what physics uses**: `BubbleTerrainGrid` samples the same call (research 01 §2.4).
  - Run it on the main thread, time-sliced at about 300 samples per frame (about 20 frames in all).
  - Buildings appear once their tile's samples are done, far from the camera (the activation distance is 200 km).
- If the stock or KSAStarship pad decal or the M6 decal changes (hot reload), resample. Today it does not change.

### 4.3 Rule

All heights are metres above `MeanRadius`; KSA ocean is level 0.

```
h_min, h_med, h_max = min / median / max of the samples
spread = h_max − h_min
base   = h_min                                   if spread ≤ 2.0 m
base   = min(h_med, h_min + plinthM − 1.5 m)     otherwise          (plinthM = 8 m from the manifest)
skip the building (and log it) if base < 0.5 m  (under KSA sea; not expected at Starbase under datum A)
```

- **Nothing floats.** `base ≥ h_min` at every sample.
- **Downhill gap.** Where the ground drops below `base`, the gap is at most `plinthM − 1.5 m`, so the concrete plinth always reaches the terrain with at least 1.5 m to spare. The margin also covers:
  - the render terrain mesh (2.5 m grid, ±0.5 m tessellation) differing from the CPU height;
  - fp32 decal jitter, about 0.5 m (research 01 §2.4).
- **Uphill burial** is `h_max − base`.
  - On flat ground (pad decal, M6 plateau) the spread is under 2 m, and buildings sit exactly on the terrain with their real height.
  - On the raw datum-A hills a large hangar is cut into the slope. That is acceptable until M6 flattens the site.
- **Logging.** Per building: `h_min`, `h_med`, `h_max` and the base. Show a histogram of the spread in the EarthStream window. List buildings with spread over 6 m, so M6's decal footprint can be sized from real numbers.

### 4.4 Other datums and exclusions

- **Datum B later.** The same code applies: the terrain then follows the DEM, and the spread becomes the real relief, which is a few metres. The manifest keeps `groundNavd88M` for a terrain-free placement (`R + groundNavd88M + siteOffset`) if ever needed.
- **KSAStarship exclusions, three layers:**
  1. Offline: `exclusions.json` (Tower 1, the OLM-A mount, the Pad A slab plus 3 m, the Pad A tank farm's tanks and vaporizers).
  2. The merge re-asserts it and writes a snapshot into the manifest.
  3. A **run-time pad clearance**. On load, for every `IsLaunchPad` landmark on Earth with a static object, take `GetStaticObject().FootprintRadius`:
     - 108.3 m stock (`CoreLaunchPadAGameData.xml`);
     - 77 m with KSAStarship's patch (`KSAStarbaseGameData.xml:124-128`).
     Skip any building whose `footprint` polygon comes within that radius plus 5 m. This holds whether or not KSAStarship is installed; the test profile may not have it.
  - Today no building lies within 150 m of OLM-A. The nearest, `way/1240890709`, is at 152 m, so the clearance rule changes nothing at Starbase. It is a guard for other sites.
- **Visual only (D8).** No colliders, no Landmark and no physics hook.

---

## 5. Materials

### 5.1 What the shaders need [V]

- The vertex layout is fixed: position, normal, uv (no vertex colour) (`StaticObjectRenderer` 235866; same for MeshIndirect).
- One `PbrMaterialReference` (107391) per template, with **Diffuse, Normal and AoRoughMetal all required**. `WriteInstancesToGpu` dereferences all three `BindlessHandle`s (143254 onward; 235690-235692).
- Stock textures are KTX2 with zstd supercompression:
  - diffuse `vkFormat 145` (BC7_UNORM). The shader applies `gammaToLinear` itself, so **store sRGB-encoded values in a UNORM format**;
  - normal `141` (BC5_UNORM: RG);
  - AoRoughMetal `145`: R = AO, G = roughness, B = metallic.
  Source: the `CoreLaunchPadA_TextureAtlas_*.ktx2` headers.
- Per-instance data carries no tint. All per-building colour must come from UVs.

### 5.2 Staged

- **M7a, placement test (no new texture files).**
  - Build the material in code from the game's static `TextureReference.EmptyWhite` (diffuse), `EmptyNormal` (normal) and `EmptyBlack` (AoRoughMetal).
  - The result is white with no ambient and glossy: readable in sun, enough to check position, height and LOD.
  - [V] `ModLibrary.AssignDefaults` (38697) sets these statics right after `LoadAll` (168241), before `Bind` (168289). So they exist in the `Bind` prefix and are bound when `Bind` ends. Read their handles only at draw time, and check `IsBound`; if one is not bound, fall back to `CoreLaunchPadA_Material`.
- **M7b:** the site atlas (§5.3), deployed with a 3-texture asset XML.
- **M7c:** roof crops from the ortho.

### 5.3 Site atlas (one material for the whole set, one draw stream)

2048² for v1. Regions run along V (glTF V grows down):

| V range | Region | Content |
|---|---|---|
| 0.000-0.250 | 8 wall bands, 64 px each, full width (U repeats) | white corrugated steel, light-grey corrugated, dark-grey corrugated, tan siding with windows, white siding with windows, blue-grey panel, concrete (foundations, plinth, bunkers), white tank steel |
| 0.250-0.3125 | roofing, full width, tileable | 8 m strips |
| 0.3125-0.375 | palette | 4×4-texel cells, about 2,000 cells. One per building: the median ortho colour inside its footprint eroded by 1 m. LoD1 and far-LOD roofs point here with a constant UV, so the mip level is 0 and the colour stays exact. |
| 0.375-1.000 | roof crops | LoD2 near roofs only, packed with 8 px gutters |

- **Wall variant per building.** The merge picks one of the 8 bands from the class (industrial, residential, tank, concrete) and the roof's ortho colour: a bright roof gives white steel, a dark roof gives dark grey, and so on. This is the "tint walls from NOAA" option, done without vertex colours.
- **Roof crops:**
  - Source: NOAA 2022 25 cm, or NAIP 2024 60 cm for buildings flagged as built after 2023.
  - Packed at 0.5 m/px: 113k m² of LoD2 roof is about 0.45 Mpx, which fits easily.
  - At native 0.25 m (1.8 Mpx) a 4096² atlas would be needed. That is only worth it with BC7 (16 MB plus mips); as RGBA8 it would be 85 MB.
- **Formats.**
  - v1 writes RGBA8 KTX2 (UNORM, full mip chain, zstd) with our own minimal writer, following the published KTX2 spec. That is 2048² × 4 B × 4/3 ≈ 21 MB of VRAM for the diffuse; normal and AoRoughMetal can be 1024².
  - [I] The game accepts RGBA8 KTX2: `TextureManifest` defaults to `R8G8B8A8UNorm` (107450). Verify offline by loading through the game's KTX code in `tools\ShaderCheck`.
  - BC7 is an optimisation for later, once we have an encoder of our own or the game's `Ktx.dll` proves to have one.
- **Shipping.** The three KTX2 files plus `EarthStreamBuildings.xml` (`<Texture …Category="Vessel"/>` ×3 and `<PbrMaterial Id="EarthStream_Buildings_Starbase">`) go into the deployed `mod\Buildings\`. They are listed in mod.toml `assets = [...]`, as Core does.
  - `deploy-test.ps1` copies them from `D:\KSAData\buildings\starbase_merged\materials\`. Nothing goes into the repo.
  - If the set is missing, it ships a 4×4 placeholder material, so a listed asset never fails to load.
- **PBR values** (procedural, drawn by our own tool code):
  - painted steel and siding: roughness 0.55, metallic 0 (paint is dielectric);
  - concrete: roughness 0.85;
  - roofing: roughness 0.6, metallic 0.2;
  - tank steel: roughness 0.35, metallic 0;
  - AO strips darken eaves and the bottoms of storeys.
- **Known look issues:**
  - The NOAA ortho is not a true ortho. Tall roofs lean off their footprints, so the 2D imagery leaves a "ghost roof" and a baked winter shadow next to each 3D building. CSM shadows then double up with the baked ones.
  - A later baker option can inpaint building footprints, plus a lean-direction margin, with nearby ground colour (§8).

---

## 6. Mod integration (where code goes; nothing written here)

- **`src\EarthStream\Buildings\`:**
  - `BuildingSet` (manifest v2 reader, pure, in Core for tests);
  - `BuildingLoader` (the `ModLibrary.Bind` prefix: meshes, templates, material);
  - `BasePlacer` (the §4 rule, time-sliced sampling);
  - `BuildingDrawer` (the `Celestial.UpdateRenderData` postfix, LOD and culling).
- **The pure parts live in `EarthStream.Core`** so the offline tests cover them: manifest parsing, the base rule, LOD and cull selection, and ENU axes plus matrix maths.
- **`mod.toml [EarthStream]` keys:**
  - `buildings = true`;
  - `buildingsSet = 'buildings\starbase_merged'` (relative to `dataRoot`);
  - `buildingsRenderer = "partmodel"`;
  - `buildingsShadows = true`;
  - `buildingsLod0M = 1500`, `buildingsMinPixels = 2`, `buildingsMaxKm = 40`;
  - `buildingsInProbes = false`.
  - `safeMode = true` disables buildings.
- **EarthStream window:**
  - status (meshes registered, terrain ready, bases placed);
  - instances per LOD this frame;
  - the base-spread histogram;
  - the skipped list with reasons;
  - the attribution line "© OpenStreetMap contributors". ODbL requires it in game while buildings are drawn.
- **Fail-soft:**
  - if the manifest or any glb is missing, or `Shared.IsBuilt` is already true, log once and keep buildings off;
  - an exception in the drawer turns buildings off for the session;
  - the imagery VT is untouched.

---

## 7. Risks, ranked

1. **Shared mesh buffer timing.** Meshes made after `ModLibrary.Bind` overrun the shared interleaved buffer and crash the device. Today it is safe ([V]: ImmediateLoad runs before Bind). The `Shared.IsBuilt` guard is mandatory, and `ModLibrary.Bind` belongs in the ksa-compat-check hook list.
2. **KSA terrain under datum A is not flat at the build site.** The grass TilingDetail adds +18 to +150 m. Large footprints may be buried by many metres on the uphill side, or stand on tall plinths. M6's local decal is the real fix; the logged spreads size it.
3. **Imagery and geometry disagree.** Causes: the non-ortho lean and baked winter shadows in NOAA, the 2023 lidar and ortho against 2026 OSM, and building footprints left visible as flat roofs in the ground imagery.
4. **Tree clutter through roofs.** Today's 300 m shot already shows dense pines over the site. Buildings need the M8 clutter exclusion: the Starbase zone enlarged, or footprint masks. Without it, trees poke through roofs and walls.
5. **CPU cost of the game's PartModel loop.** It is O(PartModels × viewports) per frame; we add about 1,000 PartModels. Check the `UpdateRenderDataPartModelsStatic` profiler tag. If it exceeds 0.3 ms, fall back to per-tile far-LOD meshes (20 PartModels) with deep plinths.
6. **Vessel shader on ground objects.** MeshIndirect has no terrain sun-shadow beyond CSM range, a planet-shine uplight, and vessel-style ambient. Buildings may look different from the StaticObject-lit pads. Keep the `staticobject` switch for an A/B.
7. **CPU height vs render mesh.** About ±0.5 m tessellation and the 2.5 m mesh, plus `GetTerrainHeight` returning 0 before the heightmap exists. The plinth and the readiness check cover these.
8. **Texture format acceptance.** [I] Uncompressed RGBA8 KTX2 has not been tried in game, and a BC7 encoder may not be available. The M7a code-only material decouples placement from this.
9. **Mesh id and key collisions with other mods.** Mitigated by the `EarthStream_` / `EarthStream.` prefixes.
10. **Exclusions without KSAStarship.** The Tower 1 and tank-farm areas are empty in the test profile. That is accepted. The display-vehicle cylinders could be confused with KSAStarship's flyable B12 and S20 (Oliver to decide).
11. **Harmony targets drift with game updates** (`ModLibrary.Bind`, `Celestial.UpdateRenderData`, the `PartModel` and `Template` fields). Each must be checked by reflection at install and fail soft. Add them to ShaderCheck's hook-target selftest.

---

## 8. Test plan

### Offline (no game; part of the offline gate)

1. **pytest for the merge** (`tools\buildings\tests`):
   - The selection rule on synthetic metadata: fitted gives LoD2, each fallback code gives LoD1, lattice gives LoD1.
   - `lod1Covered` pieces are dropped only under a chosen LoD2 building.
   - Exclusions are never emitted.
   - The real Starbase set reconciles exactly to the input counts.
   - The plinth extension: minimum x is −plinthM, and nothing else moves.
   - The UV remap stays inside its band.
   - Mesh names are unique and prefixed.
   - The far-LOD height matches the LoD2 mean roof height within 0.5 m.
2. **Readback validation of every merged glb with pygltflib:** one primitive per mesh, 32-byte stride, unit normals, winding at least 99.8 %, no region crossing. Plus a **top-down overlay** (merged set coloured by source over the NOAA ortho) and an oblique preview in `D:\KSAData\previews\buildings\merged_*.png`. Look at both by eye.
3. **`EarthStream.Core.Tests`:**
   - Manifest v2 parse, including bad and missing fields.
   - The §4.3 base rule on flat, sloped, single-outlier and all-zero ("not ready") samples, and the sea skip.
   - ENU axes against a from-scratch reference: up × east = north, and east points east at Starbase.
   - Ego matrix composition in double against a direct `posEcl − camEcl`, error under 1 mm at 40 km.
   - LOD hysteresis, pixel culling and the pad-clearance polygon-vs-disc test.
4. **`tools\ShaderCheck` selftest additions:**
   - Reflection check that `ModLibrary.Bind(Renderer)`, `Celestial.UpdateRenderData(IViewport,int)`, `PartModel.AddInstance(PerInstanceData,IViewport,int)`, `PartModelModule.Template.{Mesh,Material,ShadowCaster}` and `DeviceMeshInterleaved.Shared.IsBuilt` exist.
   - Load every merged glb through the game's own `GltfLoader` and `GltfUtils.LoadMeshAssetForPrim` (host only, `createDeviceMesh: false`) and match vertex and index counts with the manifest.
   - Load the three KTX2 files through the game's KTX reader.

### In game (windowed, test profile, through `deploy-test.ps1` and `run-windowed.ps1` only; today's approval)

5. **New driver scenario `starbase-buildings`**, sun at 30-35° and at local noon:
   - 2 km oblique at 30° down over the build site;
   - 600 m oblique over the Mega Bays and Starfactory;
   - 150 m over the tank row and houses;
   - a 2 m-AGL ground view of a Mega Bay wall base;
   - 300 m nadir over the build site (roofs on their imagery);
   - 8 km and 30 km obliques (LOD1 and cull).

   Then the same poses with `buildings = false` for A/B. Contact sheets go to `D:\KSAData\screens\<stamp>-starbase-buildings\`.
6. **Log checks:**
   - `Bind` prefix: meshes registered = manifest meshes, `IsBuilt` false at the prefix.
   - Terrain-ready frame, and the OLM-A sample at about 65 m.
   - Bases placed for all buildings.
   - Spread histogram and steep list.
   - Instances per LOD per pose.
   - No content or validation errors.
   - `UpdateRenderDataPartModelsStatic` time.
   - Frame-time delta on/off from the driver's timing, target under 1 ms.
7. **Visual pass/fail (judge the shots by eye):**
   - No sky gaps under walls in the grazing ground view.
   - Burial is plausible.
   - Roof outlines within about 2 m of the imagery roofs in the 300 m nadir shot, apart from known lean.
   - No z-fighting.
   - CSM shadows from buildings at 600 m and 150 m.
   - No building on the pad disc.
   - No LOD pop worse than about 1 m at 1.5 km.
   - Nothing drawn in map view.
   - Note honestly what still looks wrong: ghost roofs, double shadows, trees through roofs.

**Build order:**
- M7a: merge plus code-only material. Placement passes 5-7.
- M7b: atlas and palette.
- M7c: roof crops.
- M7d: shadow and renderer A/B, perf.

Each step has its own commit, offline gate and in-game run.
