# Research 05: stock ground clutter over imagery (M8)

Problem (c) from the 2026-12-13 runs: stock pines, small trees and shrubs are drawn densely over the Starbase imagery. They stand on tidal flats, on the industrial site and on the cyan "sea" pixels that the photo shows on KSA land (`D:\KSAData\screens\20261213-035845-starbase-descent\04-olm-a-1500m-nadir.png`, `05-olm-a-300m-nadir.png`). This document says how KSA places clutter and how EarthStream should thin it where imagery covers the ground.

Status labels: **V** means verified against `KSAsource.cs` or the Core shader files; **I** means inferred.

All line numbers are for KSA 2026.12.7.6067 (`C:\Users\Oliver\Code\KSAsource.cs`, `Content\Core`).

## 0. Recommendation in one paragraph

Bake a small **clutter density mask** offline from the raw imagery: NDVI from the NIR band for NOAA and NAIP, and an RGB greenness index for Landsat. Each texel holds vegetation density and imagery coverage on the format.md face-uv texel grid. Upload it once as bindless textures and pass a directory handle plus a per-ecotype policy word in the **unused `TextureHandles.Padding1/Padding2` fields of the per-ecotype `EcotypeData` UBO**, through a postfix on `GroundClutterPlacementData.BuildEcotypeData`. Splice one call into **both** `Generate.comp` and `GenerateCollision.comp`, just before `// Biome sampling`, through a Harmony prefix on `ComputePipelineWrapper.BuildPipeline`. The call thins instances by the mask with a per-instance hash, so the trees you see and the trees you collide with are the same set.

Do not sample the live virtual texture for this. It is camera-centred and frame-lagged at clutter-generation time, it has no NIR, and collision generation is vessel-centred.

## 1. How KSA places clutter today

### 1.1 Data (V)

`Content\Core\Astronomicals.xml:1621-1859`, Earth `<GroundClutter>`, has four ecotypes:

| Ecotype | Objects | Separation | Range | Collision | Snap to mesh | Distribution texture (tiling) |
|---|---|---|---|---|---|---|
| Grass | Grass | 1.45 m | 80 m | None | yes (non-collideable) | `Grass_Distribution.dds` (250) |
| Tree | TreeType1-3 | 18.3 m | 5500 m | PrimitiveList | no | `Tree_Distribution.dds` (450) |
| SmallTree | TreeType4-6 | 30 m | 2500 m | PrimitiveList | no | `Tree_Distribution_Clusters.dds` (450) |
| Shrub | TreeType10-12 | 5 m | 750 m | PrimitiveList | no | `Shrub_Distribution.dds` (450) |

- **Biome mask.** All four ecotypes are allowed only in the `Grass` and `GrassMountains` biomes. The biomes come from the `Earth_Biome_ID.ktx2` and `Earth_Biome_Control.ktx2` cube maps.
- **Altitude curve.** The three tree ecotypes have `AltitudeDensityCurve` 0 below 7 m, 0.7 at 50 m and 1 from 75 m up. On datum A, the 65 m plateau, Starbase gets about 0.95 of full tree density. Under datum B (real elevation, a few metres) the stock curve alone would clear most coastal trees.
- **Distribution textures.** These are tiled noise (`textureNoTileLod(..., uv * tiling)` on the clutter grid's QSC uv). They are not geo-referenced, so they cannot carry a map.
- `Earth: BiomeMaterials ClutterEdgeSoftness 0.01`, `BiomeEdgeNoiseFrequency 4247` (Astronomicals.xml:1531-1534) soften biome edges for clutter.

### 1.2 GPU pipeline (V)

- **Shader IDs** (`DefaultAssets.xml:403-410`):
  - `GroundClutterGenerator` (Generate.comp)
  - `GroundClutterGeneratorFinalize` (FinalizeGenerate.comp)
  - `GroundClutterCollisionGenerator` (GenerateCollision.comp)
  - `GroundClutterFinalizeCollisionGenerator` (FinalizeGenerateCollision.comp)
  - `GroundClutterCull`, `GroundClutterPrepare`, `GroundClutterUnloader`
  - Graphics: `ClutterSolidVert/Frag`, plus the depth and shadow variants (:172-177).
- **Per cell, per ecotype.** A cell is a 16x16 grid of candidate instances on a QSC cube grid (`NUM_OBJECTS_PER_CELL_EDGE 16`, GroundClutterCommon.glsl:14). The cell edge is 16 × separation. One workgroup runs per cell.
- **Generate.comp:347-642** decides `bool valid` for each candidate, in this order:
  1. `IsInstanceIncluded`: the per-cell CPU exclusion bitmask for felled or displaced objects (:393).
  2. Distribution texture against `randomFloats.x` (:395-398).
  3. **Launch-pad exclusion zones**: 6 × `vec4` (CCF direction, chord radius) in `ecotypeInfo.placementParams.exclusionZones` (:404-410).
  4. Biome ID/control cube sample plus `IsBiomeAllowed` with edge noise (:412-429).
  5. Optional curvature LUT (:431-437).
  6. Then mesh snap or heightfield probes, and the survivor is written to `outObjectData`.
- **FinalizeGenerate.comp** has the terrain height. It applies the slope mask, the altitude LUT and the `MATERIAL_WEIGHT_CUTOFF 0.8` allowed-material weight (:424-440), then compacts survivors (:443-467). It also computes each instance's **tint**, `GetPlanetSurfaceColor` (stock colour map plus biome detail, ClutterSurfaceColor.glsl:7-107), stored in `packedColor` (:414-415).
- **The collision path is a separate pair**: `GenerateCollision.comp:296-` and `FinalizeGenerateCollision.comp`. It uses identical placement logic (exclusion loop :353-359, `// Biome sampling` :361) on the vessel grid. It reads stock height, normal and diffuse through **ClutterSparseTextures** (32 px CPU-staged pages of the stock maps, `KSAsource.cs:253008`, built on `SparseCubeMap` :320847, 512 pages max). Its results are read back to the CPU as BEPU static colliders (`ClutterEcotypePhysicalData`, :251325). Both paths hash the same `hashCoord`, so the visual and physical instances agree.
- **CullInstances.comp** runs per view per frame: frustum, range and LOD. It binds only set 0, its own set 1 and the cell anchors, with no textures or planet UBOs, so it cannot read a mask (CullInstances.comp:1-60).
- **Solid.frag** re-samples the stock colour map at clutter fragments to blend grass bases into the terrain (Solid.frag:129-134, 320-367).

### 1.3 CPU side (V)

- **`GroundClutterRenderer.BuildFrameResources()`** (`KSAsource.cs:257451`) runs from the `PlanetRenderer` constructor (:189697-189699) and from rebuilds (:190474-190478). It:
  1. compiles the compute pipelines through `ComputePipelineWrapper.BuildPipeline(layout, ShaderReference, renderer, spec, compileOptions)` (:257524-257537);
  2. then calls `GroundClutterPlacementData.BuildResources(stagingPool, cb)` for each ecotype (:257703-257710), which builds the altitude and curvature LUTs (:245069-245130);
  3. then `ClutterEcotypeRenderData.BuildRenderResources` (:257711-257718), which calls `PopulateEcotypeDataBuffer` (:254047, :254423);
  4. then the physical data, `ClutterEcotypePhysicalData.BuildFrameResources`, which calls `PopulateEcotypeDataBuffer` again (:251761, :252058).
- **`BuildPipeline` has two paths** (:323069-323112).
  - With `compileOptions == null` it uses `shaderReference.Shader`, the module compiled by `ShaderReference.DoLoad`.
  - With options it **recompiles from `shaderReference.ModPath` on disk** (`device.CreateShaderStages(ModPath, options)`). The `SNAP_TO_MESH` variants of Generate and Finalize go this way (:257524-257531). Grass uses them, because non-collideable ecotypes have `SnapToMesh = 1` (:245330).
  - So swapping `ShaderReference.Shader`, as `PlanetShaderSwap` does for Planet.frag, would reach trees but **not grass**.
- **`EcotypeData`** is one std140 UBO per ecotype (render and physical each have a copy). The C# struct is `GroundClutterGpuResources.EcotypeData` (:255706-255785); the GLSL struct is in GroundClutterCommon.glsl:366-416.
  - It is built by `GroundClutterPlacementData.BuildEcotypeData()` (:245133-245142), which calls `ToParameters()` (:245306-245332), fills the LUT handles and `PopulateLaunchPadExclusionZones` (:245144-245171).
  - **Unused fields:** `TextureHandles.Padding1` and `TextureHandles.Padding2` (never written, never read), plus `PlacementParams.ReservedForMoreBiomes0..2`.
  - Every clutter compute shader declares the struct, so a value written there reaches Generate, GenerateCollision and both Finalize shaders with no layout change.
- **Exclusion zones.** Only `LandmarkReference.IsLaunchPad` objects with `FootprintRadius > 0` are used, with radius `FootprintRadius + 50 m`. The method throws if more than 6 launch pads exist. Research 01 found all 6 slots in use with KSAStarship installed.
- **Per-instance exclusion** (`ExcludeInstance`/`ExcludeCell`, :244885-244905) is for felled and displaced clutter. It is **serialized into the save** (`SerializeSave`, :245187-245200). EarthStream must never use it.
- **Regeneration APIs** (the game's own debug UI uses exactly this sequence, :259365-259376):
  - `ClutterEcotypeRenderData.PopulateEcotypeDataBuffer(stagingPool, cb)` and `ClutterEcotypePhysicalData.PopulateEcotypeDataBuffer(stagingPool, cb)` re-upload the UBO;
  - `ClutterEcotypeRenderData.RequestRegeneration()` (:253755) regenerates every resident render cell;
  - `ClutterEcotypePhysicalData.InvalidateGeneratedClutter()` (:252422) unloads the collision cells so they regenerate on demand.
- **Frame order.** Clutter generation is recorded in `PlanetRenderer.OnPreRender` (:190966-190986, via `GroundClutterRenderer.OnFrame`). `PlanetRenderer.UpdateUvOffsets`, our parameter channel, runs later in `RenderViewport` (:172262).
  - The generate pass does bind the viewport's UVOffsets range: set 4 binding 1, dynamic offset `UvOffsetsDynamicOffset(viewport, frameIndex)`, :258770-258856.
  - **But it reads the block left in that frame-index slot `MaxFramesInFlight` frames ago**, and an all-zero block on the first frames.

## 2. Options considered

| | A. Runtime VT splice | B. Baked density mask (recommended) | C. Exclusion-zone enlargement only |
|---|---|---|---|
| What decides | Live VT coverage and colour at the instance | Offline NDVI/greenness × coverage, per texel | One CCF disk per zone |
| Render and collision agree | **No.** VT residency follows the camera; collision cells follow vessels | Yes. Static data, same hash | Yes |
| Parameter path | UVOffsets tail, frame-lagged, zero at boot | EcotypeData padding, written once at build | EcotypeData exclusion zones |
| Vegetation signal | RGB only (no NIR); sea, roof and pad colours confuse it | NDVI for NOAA and NAIP (both carry NIR, checked below); RGB index for Landsat | None, all or nothing |
| Stale decisions | Cells generated before pages are resident keep stale trees until regenerated: residency churn forces constant `RequestRegeneration` | None; regenerate once if toggled | None |
| Shader splice | Generate and GenerateCollision, plus the whole VT library in compute (no derivatives) | Generate and GenerateCollision, about 50 lines | None |
| VRAM | 0 | About 35 MB (section 3.3) | 0 |
| Look | Matches pixels exactly | Matches at 3-400 m texels, dithered edges | Round hole in the forest |

- **Why A fails for kill decisions.** Collision generation is driven by vessels, not by the camera. In map view, or with the camera far from the vessel, the VT window is elsewhere. Visible trees would then lack colliders, or invisible colliders would stand on bare imagery. The latter is a crash hazard on the landing zone.
- **Where A still helps.** A is fine for the cosmetic tint in phase 2.
- **C** is kept as the fail-soft fallback (section 5).

Data check, read-only, on 600×600 overviews of `D:\KSAData\raw\imagery` (V):
- **NOAA 2022 25 cm.** Four bands. Band 4 is continuous 15..248, so it is NIR, not an alpha mask. NDVI 5/50/95 percentiles: -0.50 / -0.12 / 0.36.
- **NAIP 2024 60 cm.** Four bands (RGBN). NDVI: -0.94 / -0.37 / 0.19.
- **Landsat OpenLandMap July 2025.** Only red, green and blue are on disk.
- `m_2509707_nw_14_060_20241014.tif` is still a `.part` file; the mask bake must skip it until the download is complete.

## 3. Design (option B)

### 3.1 Mask data (offline, `tools\clutter\`, Python venv)

- **One mask per imagery layer.** It is written to `D:\KSAData\pyramid\<layer>\clutter_L<level>.esmk`, plus a `clutter.json` sidecar with the curve parameters, sources and build time.
- **Grid.** Texels lie on format.md's face-uv payload grid at level L, with no gutter: texel (i, j) has its centre at `u = (x0 + i + 0.5) / (240·2^L)`, and likewise v with y0. Faces and uv follow `DirectionToCubemap` exactly, so the baker reuses its existing reprojection code and test vector. OLM-A is on face 3 at (0.437, 0.254).
- **Channels, RG8 UNORM.**
  - R = vegetation density 0..1 for that layer.
  - G = coverage 0..1: the fraction of valid source pixels, with the same feather as the albedo pages' alpha, so mask edges fade where the photo fades.
- **Density.**
  - *NOAA and NAIP:* per source pixel `veg = smoothstep(ndvi_lo, ndvi_hi, NDVI)`, with defaults 0.10 / 0.35 to be tuned on previews. Water (NDVI < 0, low NIR) gives 0. Then average the area into the mask texel to get the vegetated fraction.
  - *Landsat RGB:* VARI = (G - R)/(G + R - B), or ExG = 2g - r - b on chromaticities, with layer-specific thresholds; area-averaged the same way.
  - *Optional overrides, Starbase:*
    - zero density inside OSM building, road and pad footprints buffered by 5 m (from the saved `starbase_osm_map_20261212.json`, ODbL);
    - zero density inside KSAStarship's modelled footprints. Reading KSAStarship for site exclusions only is allowed by rule 1.
- **Levels, defaults.** The texel at Starbase is about 0.85 of the face-centre size.

  | Layer | Level | Texel at Starbase | Size |
  |---|---|---|---|
  | NOAA and NAIP | L14 | ~2.8 m | the ~7×8 km union is about 2600×2900 RG8, about 15 MB |
  | Gulf Landsat | L7 | ~350 m | 10×10° is about 3000² RG8, about 18 MB |

  L8 is a config option for Landsat at about 72 MB. Every dimension stays under 16384.
- **File.** The header is magic `"ESCM"`, uint32 version 1, face, level, x0, y0, width, height, channels (2), then a zlib stream of rows with row 0 = smallest v. Propose this as format.md §3b in the same commit as the baker, since format.md is binding.
- **Previews** go to `D:\KSAData\previews\clutter\`: the mask over imagery at Starbase and over Houston. Check that pads, roads, tidal flats and the cyan sea come out 0 and the vegetated dunes come out above 0.

### 3.2 Runtime (mod, `src\EarthStream\Clutter\`)

**Hooks.** All are Harmony; each target is resolved by reflection with `AccessTools`. If one is missing, nothing installs and clutter stays stock.

| # | Hook | Target | Purpose |
|---|---|---|---|
| H1 | Prefix | `ComputePipelineWrapper.BuildPipeline(VkPipelineLayout, ShaderReference, Renderer, VkSpecializationInfo?, CompileOptions?)` (`KSAsource.cs:323069`), filtered to `shaderReference.Id` ∈ {`GroundClutterGenerator`, `GroundClutterCollisionGenerator`} (phase 2 adds the two Finalize IDs) | Splices the stock text (read from `Path.GetFullPath(ModPath)`) and compiles it with `ShaderModuleUtils.FromString(device, src, ComputeBit, options, debugName: stock path)`. `options` = `ShaderCompilerResolve.GetCompileOptionsWithIncludeCallback()`, the same global macros as stock (incl. `RAY_QUERIES_SUPPORTED`), plus `AddMacroDefinition("SNAP_TO_MESH")` when the call carried `compileOptions`; `BuildFrameResources` passes options only for that macro (:257522-257531). It then builds the compute pipeline the same way (`CreateComputePipelines(PipelineCaches.Shared, …)`), destroys our module and sets `__result`. It returns `false` to skip the original. On any failure it returns `true`, so that pipeline is stock, and it records which pipelines spliced. |
| H2 | Prefix | `GroundClutterPlacementData.BuildResources(StagingPool, CommandBuffer)` (:245069) | On the first call for the EarthStream body, load the masks synchronously (a few MB deflated, under 0.5 s at load) and create one RG8 2D image per mask plus a 16×1 RGBA32F directory image. Use the game's `SimpleVkTexture` + `CreateImageView` + `Program.Instance.BindlessTextures.AddTexture` route, the same API the curve LUTs use (:245081-245130). Record the uploads into the supplied command buffer; they complete before any Generate dispatch reads them. |
| H3 | Postfix | `GroundClutterPlacementData.BuildEcotypeData()` (:245133), `ref EcotypeData __result` | Only if the body is Earth, the masks loaded, **and H1 spliced every Generate and GenerateCollision variant that the device uses**, write `TextureHandles.Padding1 = directoryHandle + 1` and `Padding2 = policy(ecotype key)`. First assert that both are 0 as the game left them; otherwise log "game now uses EcotypeData padding" and write nothing. |
| H4 | Postfix | `GroundClutterPlacementData.Dispose()` (:245226) | Release the masks and the directory on the last placement data for the body, through `RetiredResourceQueue`, as `PlanetShaderSwap` already does. |
| H5 | none | Debug-window toggle | Runs the game's own sequence (:259365-259376): its own staging pool; `PopulateEcotypeDataBuffer` on render and physical data; `RequestRegeneration()`; `InvalidateGeneratedClutter()`. Used for on/off and policy edits at run time. |

**Splice anchors.** Each must be found exactly once; ShaderCheck enforces this. The text is the same in both files.

- **Declarations**, after `#include "../../Common/TextureSet.glsl"`: Generate.comp:50, GenerateCollision.comp:29. Everything the helper needs is declared by then: `globalTextures` (TextureSet), `planetHeightSampler` (MeshDataCommon, set 2), `DirectionToCubemap` (SamplingFunctions via GroundClutterCommon) and `pcg32` (GroundClutterCommon).
- **Kill**, inserted before `    // Biome sampling`: Generate.comp:412, GenerateCollision.comp:361. `valid`, `sphereDir` and `hashCoord` are in scope. The stock biome and curvature steps after it are already guarded by `valid &&`, so killed candidates also skip the FBM edge noise and the BVH or ray query.

  ```glsl
      if (valid && !EsClutterKeep(ecotypeInfo.textureHandles.padding1, ecotypeInfo.textureHandles.padding2, sphereDir, hashCoord)) valid = false; // EarthStream
  ```

**Helper.** This is our own code; the final version goes in `mod\Shaders\EarthStreamClutter.glsl`. Bilinear filtering is done by hand with `texelFetch`, so the result does not depend on the sampler's filter or wrap mode, and a C# replay can reproduce it bit for bit.

```glsl
#define ES_CM_MAX_REGIONS 8
#define ES_CM_PAYLOAD     240.0

vec4 EsCmTexel(int handle, ivec2 p) { return texelFetch(sampler2D(globalTextures[handle], planetHeightSampler), p, 0); }

// Directory texel 2r: (face, level, x0, y0); texel 2r+1: (width, height, mask handle, tint handle or -1).
// Regions are sorted by layer priority, highest first; face < 0 ends the list.
// Returns the clutter density multiplier at a CCF direction: 1 = stock, 0 = none.
float EsClutterDensity(int directory, vec3 dir, float lo, float hi)
{
    int face;
    vec2 uv = DirectionToCubemap(dir, face);
    float keep = 0.0, left = 1.0;
    for (int r = 0; r < ES_CM_MAX_REGIONS && left > 1e-3; r++)
    {
        vec4 a = EsCmTexel(directory, ivec2(2 * r, 0));
        if (a.x < -0.5) break;
        if (int(a.x + 0.5) != face) continue;
        vec4 b = EsCmTexel(directory, ivec2(2 * r + 1, 0));
        vec2 t = uv * (ES_CM_PAYLOAD * exp2(a.y)) - a.zw - 0.5;   // texel-centre space of this region
        if (any(lessThan(t, vec2(-0.5))) || any(greaterThan(t, b.xy - 0.5))) continue;
        t = clamp(t, vec2(0.0), b.xy - 1.0);
        ivec2 i0 = ivec2(t), i1 = min(i0 + 1, ivec2(b.xy) - 1);
        vec2 f = t - vec2(i0);
        int m = int(b.z + 0.5);
        vec2 s = mix(mix(EsCmTexel(m, i0).rg,               EsCmTexel(m, ivec2(i1.x, i0.y)).rg, f.x),
                     mix(EsCmTexel(m, ivec2(i0.x, i1.y)).rg, EsCmTexel(m, i1).rg,               f.x), f.y);
        keep += left * s.g * smoothstep(lo, max(hi, lo + 1e-3), s.r);   // r density, g coverage
        left *= 1.0 - s.g;
    }
    return keep + left;   // ground no layer covers keeps stock density
}

// policy: bits 0-7 lo, 8-15 hi, 16-23 strength, bit 24 enabled
bool EsClutterKeep(uint directoryPlusOne, uint policy, vec3 dir, uvec2 hashCoord)
{
    if (directoryPlusOne == 0u || (policy & (1u << 24)) == 0u) return true;
    float lo = float(policy & 0xFFu) / 255.0, hi = float((policy >> 8) & 0xFFu) / 255.0;
    float k = mix(1.0, EsClutterDensity(int(directoryPlusOne - 1u), dir, lo, hi), float((policy >> 16) & 0xFFu) / 255.0);
    float h = float(pcg32(hashCoord ^ uvec2(0x45534D31u, 0x434C5452u))) * (1.0 / 4294967295.0); // own salt, not the stock 0x5bd1e995
    return h < k;
}
```

**Notes on the helper.**
- **Precision.** `sphereDir` is collapsed fp32, about 6e-8 rad, or about 0.4 m. At L14, `uv·240·2^14` is about 3.9M texels, which leaves 2-3 fractional bits, so the addressing error is under 0.2 texel (0.6 m). That is enough for density decisions. No anchored maths is needed, unlike Planet.frag.
- **Uniform handles.** Every invocation reads the directory at constant coordinates, so the handles are dynamically uniform and `nonuniformEXT` is not needed.
- **Default policies** (density thresholds lo/hi, strength 1.0). They are tuned on previews and shown in the EarthStream window.

  | Ecotype | lo | hi | Effect |
  |---|---|---|---|
  | Tree (pines, 18 m) | 0.60 | 0.90 | Almost none at Starbase, whose real vegetation is low scrub |
  | SmallTree | 0.50 | 0.85 | |
  | Shrub | 0.20 | 0.60 | |
  | Grass | 0.15 | 0.45 | |

- **What the mask cannot do.** It only thins. It cannot add trees where the stock biome forbids them. Densifying would need a biome-mask bypass; that is out of scope.

### 3.3 Cost

- **GPU per candidate:**
  - one cube projection;
  - per region tested, 2 directory `texelFetch`es (uniform, L1-resident);
  - 4 mask `texelFetch`es for the covering region.

  That is under 10% of what Generate already does per candidate (distribution sample, two cube samples, FBM edge noise, BVH or ray query).
- **A full tree regeneration** is about 1100 cells × 256 candidates within the 5.5 km range, which is about 0.3 M invocations; the added cost is well under 0.1 ms. Normal generation is incremental.
- **Killed candidates** never reach Finalize, Cull, the draw or the shadow cascades, and colliders are never created for them. At Starbase this is a net saving.
- **CPU.** About 0.5 s once at load (inflate and upload), then nothing per frame. A toggle costs one full regeneration.
- **VRAM.** About 35 MB with the defaults (15 MB Starbase, 18 MB Gulf). This is separate from the 344 MiB page pool.

## 4. Interactions

- **Saves.** Nothing goes into `_exclusionCache`, so saves are unchanged. Removing the mod brings the stock trees back. A tree felled before the mask existed stays a displaced record; that is harmless.
- **Datum A/B (D3).** The mask is on the photo grid, so it also clears trees from the cyan sea pixels on KSA land (problem b). Under datum B the stock altitude curve adds its own thinning; the two multiply.
- **KSAStarship and launch pads.** The stock exclusion zones still apply first; the mask only removes more.
- **GEE (D1).** GEE text-patches the GroundClutter shaders through `ShaderModuleUtils.FromFile`. If GEE is detected, follow D1. H1 also checks that the `ShaderReference.Mod?.Id` of each target is `Core`; otherwise it leaves the target alone, as `PlanetShaderSwap` does.
- **Hard rectangles (problem a).** Coverage in G fades with the imagery alpha and is dithered by the per-instance hash. The tree line therefore thins out over a mask texel or two instead of stopping at a straight layer edge.
- **Shader reload.** If `ShaderReference.DoLoad` recompiles a clutter shader, the next `BuildFrameResources` or rebuild goes through H1 again. ShaderCheck should confirm that no other caller of `BuildPipeline` uses these IDs.

## 5. Failure handling (fail-soft, in order)

1. **Hook target missing, signature changed, or the EcotypeData padding is non-zero.** Install nothing; stock clutter; one log line.
2. **Anchor missing, or a spliced compile fails, for any one of the Generate or GenerateCollision variants that the device uses** (RQ or BVH, snap or no snap). That pipeline is built stock by the original method. H3 then **writes no handle**, so render and collision cannot disagree, and the mask is off.
3. **Optional tier C, when 2 applies and the config allows it.** H3 instead enlarges the existing exclusion zone nearest to the high-resolution coverage centre to the coverage radius, about 3.5 km/R at Starbase. If a slot is free, H3 adds a zone instead. This changes only EcotypeData, which both paths share, so it stays consistent. The result is a hole in the forest rather than a map-shaped one.
4. **Mask files missing or corrupt** (bad header, size mismatch). Skip that region; the directory lists only valid ones. No regions at all means handle 0, which is stock.
5. **An exception inside any hook** goes to `FailSoft.Trip`, the same as the Planet.frag hooks. A pipeline already built with the splice reads handle 0 after the next `PopulateEcotypeDataBuffer`. H5's toggle re-uploads it, and RequestRegeneration restores stock clutter.

## 6. Phase 2 (optional, after B ships)

- **Tint.** Before `outData.packedColor = EncodeColor(color);` (FinalizeGenerate.comp:415, unique) and the equivalent call in FinalizeGenerateCollision.comp:249, mix the stock tint towards a low-pass imagery colour. This is the "tint handle" in directory texel 2r+1.w: an RGBA8 sRGB texture one level coarser than the density mask. The tint is cosmetic, so sampling the VT through the UVOffsets tail would also be acceptable here.
- **Grass base blend.** Solid.frag:129 blends grass bases into the stock colour map. Under imagery, grass that survives (green fields only) shows a stock-coloured skirt. This needs a Solid.frag splice and a parameter route; see research 01 §1 hook #8 (ring-field stash). It is low priority, because grass over non-green imagery is already gone.

## 7. Test plan

**Offline** (no game; part of the offline gate):
1. **ShaderCheck `clutter` self-test.**
   - Both anchors are found exactly once in Generate.comp and GenerateCollision.comp (and in Finalize* for phase 2).
   - Every variant compiles through the game's shaderc: Generate with SNAP_TO_MESH and with ray queries each on and off; GenerateCollision with ray queries on and off.
   - Reflection on the installed KSA.dll: the `BuildPipeline` signature; `BuildEcotypeData` returns `EcotypeData`; `TextureHandles.Padding1/2` exist; `Marshal.SizeOf<EcotypeData>()` matches the std140 size of the GLSL struct; `BuildResources`, `RequestRegeneration`, `InvalidateGeneratedClutter` and both `PopulateEcotypeDataBuffer` methods exist.
2. **C# replay** of `EsClutterDensity`/`EsClutterKeep` in fp32 (Core tests) against the Python baker's sampler on 10k random directions over the masks: same face, same texel and density within 1/255. Also test region priority compositing and the policy pack/unpack.
3. **pytest for `tools\clutter`.**
   - Synthetic tiles: water gives 0, vegetation gives 1, a half-covered texel gives G = 0.5.
   - The OLM-A test vector lands in the expected texel.
   - The file format round-trips.
   - The `.part` source is skipped.
4. **Previews** in `D:\KSAData\previews\clutter\`, judged by eye before any game run.

**In game** (windowed, test profile, today's approval):
1. **`starbase-descent` with the mask off, then on**, at the same poses. Contact-sheet compare at 1500 m, 300 m and 50 m. Expected:
   - no pines on tidal flats, the industrial site, roads or the cyan photo sea;
   - shrubs only on green dunes;
   - no straight tree line at layer edges.
2. **Collision agreement.**
   - Turn on the game's "Draw Colliders" (`ClutterEcotypePhysicalData.DebugDrawColliders`) at 300 m and 50 m over the masked area and over a stock area.
   - Colliders should appear only where trees are drawn.
   - Also land or place a vessel in a masked area and confirm no contact with invisible objects.
3. **Toggle** from the EarthStream window (H5).
   - Trees should go and come back within about 1 s.
   - The log should have no errors and the game no validation errors.
4. **Fail-soft.** Set a config switch that breaks one anchor.
   - Check the log line, that Padding1 = 0 and that stock clutter is unchanged.
   - Repeat with tier C enabled: expect the disk hole.
5. **`gulf-overview`, plus a 1500 m pose over Houston.** Fewer trees on the city and on water at the Landsat mask resolution.
6. **Performance.** Frame time and the profiler's clutter generation region at 300 m over Starbase, before and after.
