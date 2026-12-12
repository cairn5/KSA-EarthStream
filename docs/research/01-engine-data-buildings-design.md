# KSA Earth texture streaming, Starbase HD patch and building generation: design brief

**Build:** 2026.12.7.6067 (KSAsource.cs).

**Legend**
- **[V]**: checked against the code or a live source.
- **[I]**: inference.

Where a verifier refuted or corrected a researcher claim, this brief uses the corrected version.

---

## 1. Verdict

**Feasible now, as a pure mod with no engine fork.** [V] Every piece it needs exists and is reachable:
- **Bindless texture arrays in Planet.frag.** `texture2DArray globalTextureArrays[]` is set 1 binding 0 (TextureSet.glsl:28-33). It is bound for the render, prepass and shadow paths (KSAsource.cs:190729-190731, 190764-190766).
- **Runtime texture registration.** `Program.Instance.BindlessTextures.AddTexture(view, layout)` and `TextureSystem.BindTexture`. The library is capped at 1024 handles and uses UpdateAfterBind (KSAsource.cs:168142, 195686-195735).
- **A command-buffer hook that runs before any planet draw.** `PlanetRenderer.OnPreRender(ReadOnlySpan<IViewport>, CommandBuffer, int)` at KSAsource.cs:190966, called at 172519 after `commandBuffer.Begin`.
- **A per-viewport, per-frame UBO that Planet.frag already reads, with about 29 KB free** (details below).
- **A precision template.** Planet.frag:142-143 already rebuilds precise CCF positions as `uboPlanet.cce2CcfMatrix * inWorldPosition` plus CPU double offsets.

Nothing existing can be reused as the virtual texture itself:
- `SparseCubeMap` (320847) is sealed, has 512 layers, a single level, a RAM source, and compute-only barriers.
- `StreamingUploader.RecordCopy` transitions every array layer from UNDEFINED (321841-321920), so it would wipe a shared pool.

We copy their patterns instead: per-frame staging rings, refcount plus LRU, and dirty page-table copies.

### Injection design: hook points

| # | Hook | Location | Purpose |
|---|---|---|---|
| 1 | StarMap `ImmediateLoad` | — | Install the Harmony patches. Read the config (pyramid root on `D:\KSAData`). |
| 2 | StarMap `AllModsLoaded` | — | Register generated building MeshReferences and PbrMaterials. [V] The game log `KittenSpaceAgency.261212-171915.1464.log:37-47` shows AllModsLoaded runs **before** boot stage `Bind` (168289), so the stock Bind uploads them. No Bind prefix is needed. |
| 3 | **Prefix `PlanetRenderer..ctor`** | 188882 (stages built at 188927) | Read Core `Shaders/Planet/Planet.frag` and splice in the VT GLSL at anchor lines. Compile with `ShaderModuleUtils.FromString(device, src, Fragment, ShaderCompilerResolve.GetCompileOptionsWithIncludeCallback(), debugName: <Core Planet.frag absolute path>)`. The options argument is required: `options=null` has no include callback. The debugName makes relative `#include`s resolve against Core (ShaderC resolver = `Path.Combine(dirname(requestingSource), include)`). Set `ModLibrary.Get<ShaderReference>("PlanetFrag").Shader` through reflection (private setter). If any anchor is missing, log it and keep the stock module. |
| 4 | **Postfix `ShaderReference.DoLoad`**, filtered to Id `PlanetFrag` | 107182-107327 | DoLoad destroys the current module (107316-107327), which may be ours. Keep our own module reference, re-apply the swap here, and destroy our superseded modules ourselves. ShaderStages use `ownsModules:false` (3124). |
| 5 | Lazy one-time GPU init in the first #6 call, **once per process, not per ctor** | — | Create the pool and indirection images and register them in bindless. The ctor runs again on every system swap (169222/169254). **Do not call `AddSampler`:** there are 16 slots, they cannot be freed, and about 8 are already used. Reuse the planet's existing `linearRepeatSampler` (aniso 8, 189120); the page gutters make repeat addressing safe. |
| 6 | **Prefix `PlanetRenderer.OnPreRender(views, cb, frameIndex)`** | 190966 | Main thread, all viewports. Steps: (a) page selection; (b) drain decoded pages from the worker queue, up to K per frame; (c) record the pre-barrier, `CopyBufferToImage` per page, indirection copies, and the post-barrier. Use a **Prefix, not a Postfix**: ground-clutter compute is recorded inside OnPreRender (190966-190986), and a later clutter-tint patch must see this frame's pages. Do not use `PlanetRenderer.OnFrame` for selection: it has one call site (170370) and covers the main viewport only. |
| 7 | **Postfix `PlanetRenderer.UpdateUvOffsets(cb, viewport, frameIndex)`** | 190899-190925 | Per-viewport VT constants, written into the **free tail of the UVOffsets UBO** (next section). |
| 8 | Postfix `PlanetRenderer.UpdateRenderUbo(Celestial,int)` (private) | 190823 | **Later milestone only.** Writes VT handles into Earth's unused ring fields (`ringTextureId`, `ringInner/OuterRadius`, `ringNormal`; only read under `useRingShadows>0`, Planet.frag:334-357). The same per-celestial slot is bound by StaticObject.frag (236074) and ground clutter (252573, 254874), which have no UVOffsets/push-constant access. Assert at runtime that Earth has no rings. |
| 9 | Prefix `PlanetRenderer.Dispose` (190135) plus StarMap `Unload` | — | Cancel the IO workers. Use `RetiredResourceQueue.Retire` / `RetireHandle(Program.Instance.TextureSystem, h)` (319524-319627) for the process-lifetime resources on Unload. |
| 10 | Dev-only GLSL hot reload | 190442 | Shipping ShaderReloader is inert: `_fileWatcher` is never assigned (307785-307945). Our own watcher does recompile, then `Device.WaitIdle`, then `PlanetRenderer.RebuildFrameResources(device, _renderPassInfo)`. This is fine on Oliver's RTX 3070 Ti; it is slow on AMD (169124). |

### How handles and parameters reach the shader

**The UVOffsets tail is the primary channel.** [V]
- It is `vec4 biomeMaterialOffsets[128][16]` (2048 vec4 = 32 KiB) at set 2 binding 1 (Planet.glsl:185-189).
- It has a dynamic offset per (frame, viewport): `stride*(frameIndex*14 + ShaderSlot)` (188827-188830). It is visible to fragment, tessellation and compute.
- Earth has 7 biomes, so the engine copies only 7×32 = 224 vec4 (190908).
- We use rows [112..127], which is 256 vec4 (4 KiB) per viewport per frame:
  1. In the #7 postfix, write into `planetViewportData.UvOffsetsStagingMemory` at `stride*frameIndex`.
  2. Record our own `CopyBuffer` to the private `_uvOffsetsBuffer` at `UvOffsetsDynamicOffset(viewport, frameIndex) + 112*16*16`.
  3. Add a barrier from TRANSFER to FRAGMENT|TESS_EVAL|COMPUTE. The engine's own barrier covers only its sub-range.
- Assert at runtime that `numBiomes*2 < 112`.
- The block contains:
  - pool and indirection bindless handles;
  - the per-viewport double-precision anchor (dirHi/dirLo, face, uvHi/uvLo);
  - `camToAnchorCcf`;
  - clip-stack window origins per level and face slot (14×3 int4);
  - the fade and debug mode.
- This replaces both the PlanetUbo-stride transpiler and the bit-exact `bodies[]` matching hack.

**Fallback channel.** `RenderPushConst.TextureMatrix` column 3 is free. It is a pure rotation and every consumer uses `mat3()`, verified via M44 at 190624/190631. Note that StaticObject and clutter shaders do not receive it.

**Debug views.** Reuse `uboPlanet.debugMode`, driven by the existing Terrain Editor "Debug Mode" combo (188541-188553). Every stock debug branch in Planet.frag:374-414 is commented out, so the field is free. Use it for page level, residency and missing-page heat.

---

## 2. Architecture

### 2.1 Address space: one cube-face quadtree for everything

- A page is (face, L, x, y): 256×256 texels in a 2D array layer, with an **8-texel gutter and a 240×240 payload**. The payload is 60 BC blocks, block-aligned.
- Face convention is the game's: CCF dir = (cosφcosλ, cosφsinλ, sinφ) (13227-13235), gnomonic faces as in `DirectionToCubemap` (16419-16460) and SamplingFunctions.glsl:195-230.
- Starbase is on **face 3 (−Y) at uv ≈ (0.437, 0.254)**, well inside the face (verified twice).
- Texel size at face centre is `2R/(240·2^L)`. At Starbase multiply by about 0.85.

| Level | Texel at face centre | Role |
|---|---|---|
| L5 | 1.66 km | |
| L9 | 104 m | |
| L10 | 52 m (≤52 m everywhere) | Global "60 m" layer |
| L11 | 26 m | Native Landsat 30 m |
| L16 | 0.81 m | NAIP 60 cm |
| L17 | 0.41 m | |
| L18 | 0.20 m (~0.17 m at Starbase) | NOAA 25 cm |

The verifier corrected the earlier "2^17 per face" figure: true ≤60 m needs about 2^18 texels per face, and L10 = 245,760 texels per face meets that.

- **One address space serves the global Landsat layer, the Starbase patch and future any-region patches.** Starbase is just a region where the existence bitmask has pages down to L18. This is the route to "client-side, any Earth region" later.
- The stock 4096² Earth_Diffuse cubemap (about L4) remains the fallback, with a caveat [V]: it is itself streamed. Only the 512 px mips are guaranteed resident (319807); mip 0 is evicted after 10 s, or 1 s under budget pressure.

### 2.2 Offline pipeline

Lives in the new repo; outputs go to `D:\KSAData`.

1. **Source ingest** (Python 3.13 + rasterio/pyproj + numpy).
   - Inputs are windowed COG reads of NOAA, NAIP and OLM Landsat (EPSG:6343, 26914, 4326).
   - Georeference with WGS84 lat/lon used directly on the game sphere. This is the landmark convention (13853-13859); OLM-A is `25.996143841726674, -97.15441574026951` (Astronomicals.xml:2490-2497).
   - Do not use metre offsets: the scale differs by 0.37% N-S and 0.18% E-W versus WGS84 at 26°N, about 12 m over 3.3 km.
2. **Reprojection to faces.** Custom resampler: for each page texel, face uv → direction → lat/lon → source pixel. Area-average when downsampling. gdalwarp has no cube-sphere CRS.
   - Gutters come from the same mapping extended past the payload edge, which also handles face edges.
   - Ocean and no-data texels get alpha = 0, filled from the stock Earth_Diffuse colour to avoid halo seams.
3. **Colour matching.** Per source, fit a gain/gamma so the L5-L7 means match Earth_Diffuse in linear space. This matters because Planet.frag:127 divides by `meanDiffuseLuminosity`.
   - For Starbase, re-stretch from the uint16 OLM bands: the fixed 0.52 stretch clips pad concrete at 251/237/229 out of 254.
   - Histogram-match the NAIP patches into NOAA.
4. **Encode.** A small C# baker tool that references the game's Brutal.KtxApi (Ktx.dll), the way `KSAStarship/tools/Bundle` loads game DLLs.
   - Global L5-L10: BC1_SRGB, 32 KiB per page.
   - Starbase L11-L18: BC7_SRGB, 64 KiB per page. Encode via `CompressBasisEx` (UASTC) then `TranscodeBasis(Bc7Rgba)`, or an external BC7 encoder if Ktx.dll lacks the encoder [I, unverified].
   - Each page is stored as a tiny KTX2 with zstd supercompression (`DeflateZstd`). At runtime it is decoded by `KtxTexture2.CreateFromMemory(LoadImageDataBit)`, which inflates zstd. Tiles must be pre-transcoded, because `Loader.LoadFromMemory` never transcodes Basis.
   - Option to test at milestone M5: Basis ETC1S on disk for the global layer (about 8-12 GB instead of tens of GB) with a runtime transcode on the workers.
5. **Pack format**, per (region, face, level band): a `.pak` file plus a sorted index (key → u64 offset, u32 size) plus a per-face existence quadtree bitmask. The CPU uses the bitmask to know the deepest available level per node and never requests a missing page.

### 2.3 Runtime

**Pools.** Two `SimpleVkTexture` 2D arrays, 1 mip each, created once and kept in GENERAL layout (like SparseCubeMap):
- `BC1_SRGB` × 1024 layers (32 MiB), for global levels L5-L11;
- `BC7_SRGB` × 1024-2048 layers (64-128 MiB), for L12-L18.

The 3070 Ti allows 2048 layers. Cap the count at `min(Limits.MaxImageArrayLayers, setting)`. Register with `AddTexture(view, General)`. The level decides which pool, so the shader needs no extra bit.

**Indirection: a toroidal clip-stack.**
- R32_UINT 2D array, 64×64 texels × (14 levels × 3 face slots) = 42 layers, about 688 KiB.
- Each entry packs: layer (12 bits), resident level (5), fade (8), valid (1).
- The CPU propagates the best resident ancestor into every entry, so the shader does one fetch per level and never loops.
- Camera motion only rewrites the new rows and columns.
- Read it through an extra GLSL alias inlined in our splice: `layout(set=SET_TEXTURE,binding=0) uniform utexture2DArray vtU[];`. If validation complains, fall back to R32_SFLOAT holding exact integers.
- v1 has one clip-stack, centred on the main viewport. Other viewports fall back to coarser levels when outside the windows (the shader checks the window).

**Selection** (in #6, main thread, a few hundred µs).
1. Compute the camera CCF position in double: `celestial.GetPositionCce(camera.PositionEcl).Transform(celestial.GetCce2Ccf())`. This is the engine's own form (334335-334362).
2. Traverse the per-face quadtree from L5. Refine while `texelGround(L) > dist × (FOV/viewportHeight) / Quality`, while the node is under the bitmask's maximum level, and while it is above the horizon.
3. The required set is the leaves plus all their ancestors, coarse-first, then by screen error, plus an optional velocity prefetch.
4. Use a linked-list LRU, not SparseCubeMap's O(N) scan.
5. If the set exceeds the pool minus a reserve, lower Quality.

**IO.** 2-4 dedicated BelowNormal worker threads (the StreamingUploader pattern, 321520-321598).
- Cancellable priority queue with a generation counter.
- Positional reads with `RandomAccess.Read`.
- KTX2 inflate on the worker, results into a ConcurrentQueue.
- RAM LRU of decoded pages, for example 256 MiB.
- Never run IO or decode inside OnPreRender.

**Upload** (in #6). Per frame, at most K = 32 pages (about 2 MiB) into this frame-in-flight's host-coherent staging slot.
1. Barrier: FRAGMENT|COMPUTE read → TRANSFER write on the pool and indirection images. This orders write-after-read against frame N-1's sampling on the same queue.
2. `CopyBufferToImage`, one region per page (BaseArrayLayer = layer), plus indirection row copies.
3. Barrier: TRANSFER → FRAGMENT|COMPUTE.
4. On the very first call, do the Undefined → General transition.

**Shader sampling** (spliced right after Planet.frag:123, the `colorMap = texture(globalTextureCubes[colorMapId]…)` line).
1. `d = mat3(uboPlanet.cce2CcfMatrix)*inWorldPosition + vp.camToAnchorCcf`, then `uvD = CubemapUvDelta(anchorDirHi, d/R, anchorFace)` (PrecisionFuncs.glsl:186-255).
2. Split `uv·2^L` into page index and fraction with the `AnchoredTexelCoord` hi/lo pattern. It is exact because 2^L is a power of two.
3. Gradients: `g = dFdx/dFdy(uvD)`. Level `Lf = clamp(-log2(max(minor, major/aniso)·240·…), 5, 18)`.
4. Two levels with `textureGrad` at physical uv `(8 + frac·240)/256`, mixed by `fract(Lf)` × entry fade.
5. Blend into colorMap by coverage alpha.
6. Off-anchor faces and fragments far from the camera use `sphereTextureNormal` at coarse levels only.

Why this path: `inTexturePosition` is fp32 of magnitude R, which gives 0.25-0.5 m error that swims with the camera (Planet.vert:43-55). That is unusable at L15 and above.

The tessellation path passes the same varyings (PlanetTessEvaluation.tese:86-91), so one fragment override covers both pipelines. Depth, prepass and shadow shaders sample only normals, so they need no change.

**Biome-detail suppression** (required, not optional). In Planet.frag:
- line 124 mixes in the vertex colour by `color.a*detailStrength`;
- lines 225-229 build `detailColor` (multiplicative) and `absoluteColor` (a replacement, `mix(colorMap, rawDiffuse*.5+.5, detailStrength)`).

Scale `detailStrength` at those sites by `(1 - smoothstep(L11, L14, vtLevel)·coverage)`. Real imagery then wins up close, and the tiled micro-detail survives where the imagery is coarse.

**Elsewhere that samples `colorMapId`** (later milestone):
- **StaticObject.frag:159 `SampleTerrainSurface` (`SAMPLE_TERRAIN` variant).** It compiles its own variant (235811-235826), so swapping the StaticObjectFrag reference does nothing; it needs a TerrainPipeline hook. [V] KSAStarship's pad assets set no `<Terrain>` flag (grep of `mod/*.xml`), so this does not affect v1 at Starbase.
- **GroundClutter `Solid.frag:129` and `Generate.comp:516`.** They tint clutter with the stock colour and would reach the VT through the ring-field stash (#8).

### 2.4 Heights

**Use decals, not a height VT, for v1.** [V]
- The terrain-mesh compute layout (Global, mesh set, geometry set, 189532-189538) has **no bindless set**, so a height VT would need a pipeline-layout patch.
- Decals are evaluated identically on the GPU (Modifiers.glsl:482-555) and the CPU (`DecalModifierReference.Evaluate`, 247240-247283).
- Physics sees them: `BubbleTerrainGrid` samples `GetTerrainHeightFromDirCcf(accurate=true)` on a 2 m grid (251217-251225, 158605).

**Facts that decide the design (corrected):**
- **KSA ground at Starbase is 65-110 m above sea.** The base heightmap gives +8.5 m at OLM-A. The additive grass TilingDetail (`EarthTilingHeightGrass`, Amplitude 150, additive, no −0.5) adds +18..+150 m, mean +75 m, with grass weight about 0.99 there (248699-248701; Tiling_Hills.ktx2 measured). That is why the stock pad decal is at 65 m, and why KSAStarship assumes a 65 m slab (`OceanChecks.cs:56 SlabAboveSeaM=65`).
- **Only 3 of Earth's 16 modifier texture slots are free.** 13 are used: 5 TilingDetail, 2 TilingColor, 6 decals. Nothing checks for overflow.
- **AltitudeOffset is read from the raw `Km` field as metres.** `Km="65"` means 65 m. `M="65"` passes validation and sends NaN to the GPU (247143, 42300-42303).
- **Always set `<Amplitude>`;** it defaults to 500 (246294).
- **Leave out `<Biomes>`,** or the whole decal turns off where the biome weight is about 0 (ProceduralModifiers.comp:360-363).
- **Use an Order above 9999 that is unique.** `List.Sort` is unstable.
- **Orientation at Rotation=0:** u=0 is EAST and v=0 is north, so **mirror north-up rasters horizontally** (verified numerically).
- **Format:** KTX2 R16_UNORM, 1 level, uncompressed, `Category="TerrainHeight"`. The CPU decal sampler reads `TextureAsset.Data` from offset 0, so use a single mip.
- **Precision limit:** fp32 decal UVs step by about 0.5 m along one axis at Starbase. A 1 m DEM is resolvable only approximately. Pre-filter the DEM to about 2 m.

**Two options; Oliver decides (Q1).**
- **A. Keep the 65 m datum** (no KSAStarship breakage).
  - Local DEM decal: OPR 0.25 m resampled to about 1-2 m texels, Radius about 2-4 km, centred between the pad and the build site, `AltitudeOffset Km="65"`.
  - Encode as `t = (h_real − h_pad)/Amp + 0.5`, with relief relative to the pad.
  - SmoothFactor about 0.3-0.4, so the ramp into the 65-110 m surroundings is gentle.
  - **Consequence:** water in the imagery (lagoon, ship channel, beach) is painted onto land 60+ m above KSA's sea, and the imagery coastline is about 3-5 km west of KSA's (KSA sea starts around 97.12-97.10°W).
- **B. Real elevation.**
  - A regional decal (R about 15-25 km, Copernicus GLO-30, wide feather) cancels the grass uplift and carves water below 0 so KSA's ocean shows. The local DEM decal goes on top. That uses 2 of the 3 free slots.
  - The pad drops to about 3 m. This needs a KSAStarship migration: `OceanChecks`, `SiteOceanContact`/`SiteOceanPatch` (now essential: the 120 m bounding sphere sits under ocean radius), and saved craft.
  - Imagery and terrain coastlines then agree.

**Testing heights.**
- The CPU side uses the headless harness's `HeadlessTerrain`, which installs the CPU modifier data. It **needs the decal textures loaded, otherwise it returns flat AltitudeOffset**. Headless runs need Oliver's yes.
- Not covered by decals: `TerrainImpactFinder`, markers and explosion sampling (`accurate:false`, 244515).

### 2.5 Buildings

**Generation (offline, in the repo).**
- Inputs: OSM footprints (ways and relations, `building=*`, `man_made=storage_tank`). Parse heights with units ("50.3 m").
- Height priority:
  1. OSM `height` / `building:levels`.
  2. nDSM from the USGS 1 m **Maximum Surface Height Raster** minus the 0.25 m OPR DEM (p90 inside the footprint). This covers structures standing in early 2023. Filter outliers such as the roughly 201 m crane spike beside the Pad A tower.
  3. Class defaults.
- **Exclude anything KSAStarship already models**: Tower 1, the OLM/Pad A mount and base, and possibly the Pad A tank farm. Use an explicit OSM-id/polygon exclusion list so nothing is doubled.
- Output: merged meshes per tile (about 250 m), 2 LODs, written straight to glb.
  - Single primitive, single material, **POSITION+NORMAL+TEXCOORD_0 always present** (32-byte vertex stride, 49110-49120).
  - Vertices in KSA axes (+X up, +Y east, +Z north) with no node transforms. CCW winding.
  - Foundations 2-3 m below grade.
  - PartModel Keys unique per tile (duplicate Keys silently alias, 235641-235652).
  - Shared trim-sheet PbrMaterials with Diffuse+Normal+AoRoughMetal, all mandatory (235688-235698).
  - XML MeshAtlas plus a tile manifest (lat/lon anchor).

**Placement and rendering (runtime DLL).**
- Resolve each tile anchor once at load: `GetSurfacePositionEclFromCce(accurate)`, after the decals.
- Build the Asmb frame (rows up/east/north/origin, the same as `LandmarkReference` at 13870-13883) in double, Ego-relative.
- Each frame, in a **prefix on `PartModelRenderer.UpdateRenderData(IViewport,int)`** (145582-145602): distance, frustum and horizon cull, pick the LOD, then `PartModel.Get(template).AddInstance(...)`.
- What this path gives: GPU instancing, CSM shadow casting (gated by `ShowVesselInCascadeShadows`), per-instance emissive for lit windows, and wetness.
- Caveats [V]:
  - Instances are dropped unless the viewport has `RenderPartModels` (143203-143206).
  - Set `ShadowCaster` explicitly for point-light shadows.
  - MeshIndirect.frag has no `getSunShadowFiltered` terrain shadow beyond CSM range.
- **Do not add Landmarks per tile:**
  - statics render only for `IsLaunchPad` landmarks;
  - every landmark shows in the launch lists;
  - any new Earth Location throws in `PopulateLaunchPadExclusionZones` (245150-245155).

**Collision** (phase 2, only if wanted, Q7).
- A prefix on `UpdateStaticObjectCollider` (31573-31656) builds a per-vessel compound of nearby building boxes plus the pad colliders, in `BepuHandles.StaticObjectCollider`. That is the only extra static handle the contact filter accepts.
- Side effect: contacts are flagged IsLaunchPad, which suppresses impact particles.
- Do not patch the `AggressiveInlining` filter helpers.

**Clutter masking** (correction [V]). KSAStarship patches BaseA with `FootprintRadius M="77"` (KSAStarbaseGameData.xml:124-128), so **all 6 exclusion slots are already used**. Enlarge the existing Starbase zone's radius to about 3-4 km/R with a postfix on `GroundClutterPlacementData.BuildEcotypeData` (245133-245172), rather than adding a zone. Trees already have zero density below 7 m altitude.

**Future: runtime, any region.** Two options [I]:
1. Grow the public static `DeviceMeshInterleaved.Shared.VertexAllocation/IndexAllocation` at a device-idle point, following the `Rebuild()` grow-and-copy pattern (49032-49054).
2. Reserve an "arena" mesh before Bind and point new `DeviceMeshesInterleaved[0]` sub-ranges into it.

`GenericMeshRenderer` (80009-80480) takes raw bindless indices per draw, which suits per-building roof textures, but it casts no CSM shadows.

---

## 3. Data plan

All data goes under `D:\KSAData\` in `raw\`, `work\` and `pyramid\`. The mod reads the pyramid from a configured path. Nothing big goes into a mods folder on C: (27 GB free).

| Need | Source (URL) | Date / res | Licence | Download |
|---|---|---|---|---|
| **Starbase imagery, primary** | NOAA NGS 14632 RGBN ortho, COG with 6 overviews: `https://coastalimagery.blob.core.windows.net/digitalcoast/BrownsvilleTX_RGBN_2022_14632/2022_684000e_2877000n_orthomosaic.tif` (pads) and `…/2022_681000e_2877000n_orthomosaic.tif` (build site) | 5 Dec 2022–17 Apr 2023, 25 cm. **No Pad B tower and no Gigabay;** strong winter tower shadows; not a true ortho | CC0 (cite InPort 80107; STAC says "NLPL") | 1.24 GB core; 8.2 GB for the full 7×9 km box (14 tiles) |
| **Starbase imagery, current** | USDA NAIP 2024 COGs: `https://naipeuwest.blob.core.windows.net/naip/v002/tx/2024/tx_060cm_2024/25097/m_2509707_ne_14_060_20241014.tif` (pads and most of the build site) plus `…/m_2509707_nw_14_060_20241014.tif` (west build site). **Not** m_2609763_se (verifier correction) | 14 Oct 2024, 60 cm; both towers | Public domain; TxGIO lists it as CC0 | 333 + 380 MB (all 4 quads 1.38 GB) |
| **Starbase local DEM** | USGS 3DEP TX_LowerRioGrande_D22, **0.25 m OPR bare-earth DEM** per 500 m tile, e.g. `https://prd-tnm.s3.amazonaws.com/StagedProducts/Elevation/OPR/Projects/TX_LowerRioGrande_D22/TX_LowerRioGrande_2_D22/TIFF/USGS_OPR_TX_LowerRioGrande_D22_14ROP840760_b.tif` | Lidar 22 Jan–5 Feb 2023: ground grading as of early 2023, before Pad B and Gigabay work | Public domain / CC0 | About 16 MB per tile; core about 10 tiles, about 160 MB |
| **Starbase surface heights** (for buildings) | USGS **Max Surface Height Raster** 1 m, `…/metadata/TX_LowerRioGrande_D22/TX_LowerRioGrande_2_D22/spatial_metadata/USGS/USGS_Maximum_Surface_Height_Raster/14rop840760_b.tif` (399 KB). Contractor 0.5 m version under `…/contractor_provided/maximum_height_surface_rasters/` (4.2 MB). Intensity images (shadow-free reference) under `…/contractor_provided/intensity_images/` | Early 2023; Pad A tower captured at 150-201 m | CC0 | A few MB per tile, about 50 MB core. **No LAZ or PDAL needed for v1** |
| **Regional DEM** (option B, or the edge of option A) | Copernicus GLO-30 `https://copernicus-dem-30m.s3.eu-central-1.amazonaws.com/Copernicus_DSM_COG_10_N25_00_W098_00_DEM/Copernicus_DSM_COG_10_N25_00_W098_00_DEM.tif` plus N26_00_W098_00 | TanDEM-X 2011-15 (before Starbase), DSM, EGM2008. Tiles are named by lower-left corner, so Starbase is inside N25 | Copernicus DEM licence, attribution text required | 31.7 + 35.2 MB |
| **Buildings** | OSM via API `/map` (already saved at `C:\Users\Oliver\AppData\Local\Temp\claude\s\942209554250\scratchpad\sb\osm_map.json`, 4.4 MB; copy it to D: before the scratchpad is cleared). **overpass-api.de has permanently banned this IP.** | Edits to Dec 2026: 549 ways + 4 relations, 97 tanks, 38 with height | ODbL: credit "© OpenStreetMap contributors" in game and README; any shipped footprint data must be ODbL | 4.4 MB |
| **Global Landsat** | OpenGeoHub OLM Landsat v2 monthly, RGB VRT `https://ceph.opengeohub.org/arco/image/landsat_rgb_m_30m_sg_20250701_20250731_go01_epsg4326_v2.0.0_srl04.vrt`. Tiles at `s3.opengeohub.org/prod-landsat-ard2-v2/{TILE}/…` (19,132 1°×1° ZSTD uint16, **no internal overviews**). Water is no-data; tiles overlap by 2 px (crop them) | July 2025, 30 m | CC-BY-4.0 | See the tiers below |

**Global tiers** (pick in Q3):
1. **Regional proof:** Texas/Gulf 10×10°, about 100 tiles × 37 MB ≈ 3.7 GB → L5-L11.
2. **Global hybrid:** band `.vrt.ovr` IFD0 at 0.001° (about 111 m), about 70 GB RGB uint16 (apply the stretch client-side, because the RGB .ovr returns 403), or IFD1 at about 222 m, about 18 GB. Together with tier 1 this exercises the whole engine.
3. **True global 60 m:** about 710 GB transfer (verifier-corrected from 746), stream-and-discard tile by tile.
   - OpenGeoHub warns that bulk pulls "may be systematically blocked", so Oliver should email them first.
   - Alternative: the CDSE bimonthly 8-bit mirror, about 350-420 GB (rough), which needs Oliver's free CDSE account and S3 keys.
   - Output at L5-L10: about 60 GB raw BC1 (1.82M land pages), likely about 30-45 GB with zstd, or about 8-12 GB as ETC1S. This fits on D: (131 GB) only if sources are discarded as we go.

**Starbase pyramid size** [I]:
- L18 over the core (about 3×6 km): about 11k pages, about 0.7 GB raw BC7.
- L17 over the 7×9 km box: about 9k pages.
- Together about 0.5-1 GB on disk with zstd.

**Not usable:**
- Microsoft ML buildings: 92 footprints, max 28 m.
- Google Open Buildings: no US coverage.
- EOX s2cloudless 2018 and later: non-commercial.
- Google, Bing, Mapbox, Esri: terms of service.
- USGS 2023 10 cm ortho: its tile index suggests it covers Starbase, but it is only available as 224-549 GB zips.
- No public vertical imagery from 2025-26 exists. The NOAA 2025/26 "pre-event" sets are oblique.

---

## 4. What Oliver must do vs what can be scripted

**Oliver must do himself (we can't or shouldn't):**
1. **Geo tooling install** (a system change). Either OK a `pip install rasterio pyproj numpy` into a venv on `D:\KSAData\venv` (about 100-150 MB of wheels with GDAL bundled), or install OSGeo4W/QGIS himself. PDAL and the AWS CLI are not needed for v1.
2. **If the CDSE route is chosen:** create the free Copernicus Data Space account and generate S3 keys.
3. **If true-global OLM is chosen:** email OpenGeoHub. The contact is in their STAC metadata.
4. **Optional:** RenderDoc (`https://renderdoc.org/builds`, about 30 MB, MIT), for inspecting the pool and indirection.
5. **Approvals:** say yes to each download batch above about 20 MB, each windowed or headless game run (each about 1.5-3 min: about 35 s boot plus the script), and each deploy into a profile.

**Can be scripted once approved:**
- Every URL in §3 is anonymous HTTPS/S3 with range reads.
- Offline builds (`dotnet build -p:DeployToMods=false`).
- An offline GLSL compile checker that uses the game's own `Brutal.ShaderC.dll` and `shaderc_shared.dll`. No Vulkan SDK needed.
- The page baker (C# with the game's Ktx.dll).
- The building generator.
- Pure-C# unit tests for selection, LRU and indirection.

**Already present:**
- Python 3.13 with numpy and Pillow.
- Blender 5.3. Optional, for hero-building cleanup only; procedural buildings go straight to glb.
- ilspycmd.
- KSAStarship `tools/Bundle`, as the pattern for loading game DLLs in tools.

**Test loop:**
- There is no windowed harness. The new repo gets `run-windowed.ps1`, a copy of the run-headless mechanics without `KSA_HEADLESS_HARNESS`: mutex, `STARMAP_INSTANCE_PATH`, timeout, log and screenshot collection.
- It also gets a driver mod (`[StarMapAfterGui]` state machine):
  1. `new CameraPose(lat, lon, alt, heading, pitch).Apply(earth, freeCamera:true)`, re-applied for 30 frames (12379-12410). Core's onLoad leaves the camera in Orbit mode, which overwrites `goto`/`altitude`.
  2. `Universe.AutoWarpTo` to a target sun elevation.
  3. The `screenshot 1 warm=120` console command, then wait on `IsScreenshotCaptureActive`.
  4. `RequestExit(0)`.
- Performance A/B uses the built-in `KSA_PROFILE_CAPTURE*` env mode (163510-163929): teleport, 302 frames of CPU/GPU/VRAM CSVs, then auto-exit.
- Run in a **new dedicated profile** (Windowed 1920×1080), never the Documents profile. Its KSAStarship is a feature/launch-clamps dev build.
- The deploy target must **require an explicit `ModDeployDir`**. The harness `ModDeploy.targets` defaults to Documents (line 42).

---

## 5. Milestones (build order)

Efforts are rough [I].

| # | Milestone | Effort | First test that proves it |
|---|---|---|---|
| M0 | New repo and worktree scaffold: csproj with GameRefs and an explicit-dir deploy target, StarMap entry, offline shader-compile checker, test-profile creation script, runner and driver mod | 1 day | Offline: the spliced Planet.frag compiles through the game's shaderc with Core includes resolving. Driver run (with approval) produces a screenshot at OLM-A at 1.5 km nadir. |
| M1 | Shader injection plus the UVOffsets-tail channel; the shader draws an **anchored 1 m checkerboard** in face-uv space | 1-2 days | Screenshots at 300 m and 30 m while panning: squares stay locked to the ground with no swimming, which proves sub-metre precision. Anchor-missing fallback gives stock rendering. |
| M2 | Baker v0: NOAA 2 tiles → face-3 pages L11-L18, KTX2/zstd packs plus bitmask | 2 days | Offline round-trip: decoded pages reprojected back to lat/lon put the OSM Tower 1 centroid and pad corners within 1 page texel. Asymmetric test page checks orientation. |
| M3 | Runtime VT core: pools, clip-stack, IO workers, LRU, uploads, two-level `textureGrad` sampling, debug views | 3-5 days | Pure-C# tests for selection, LRU and propagation. In game: descent from 100 km to 30 m over Starbase with no holes and residency-heatmap debug mode on. ProfilerCapture shows <0.5 ms CPU per frame and no upload hitches. |
| M4 | Blending: detail and vertex-colour suppression, colour match to Earth_Diffuse, coverage and water alpha, level fades | 1-2 days | A/B screenshots stock vs VT at 45° and 10° sun: no tiling-material overprint, no luminance step at the patch edge. |
| M5 | Global layer: regional Gulf L5-L11 first, then hybrid global; BC1 pool; ETC1S A/B | 2-3 days plus download time | Fly Starbase → Houston → Mexico interior: continuous coverage, ocean falls back to the stock cubemap, VRAM steady. Also a test near a cube corner (3 face slots). |
| M6 | Starbase heights decal (after Q1) | 1-2 days | Decal with an asymmetric test pattern first, to confirm the mirroring. Then: headless harness check (with approval) of CPU height vs DEM at 10 points, and a screenshot where imagery berms and roads sit on the relief. |
| M7 | Buildings v1: OSM + nDSM → tile glb/XML, PartModel instancing hook, culling and LOD, exclusion list | 3-4 days | Instance and draw counts logged. Screenshot overlay vs NAIP at 2 km oblique. ProfilerCapture frame-time delta under 1 ms. |
| M8 | Clutter zone enlargement; ring-field stash; clutter tint (Solid.frag/Generate.comp); StaticObject terrain variant | 2 days | No grass or shrubs through the imagery pad and road areas; clutter colour matches the imagery. |
| M9 | (Optional) building collision via the StaticObjectCollider compound | 2 days | Rover or kitten EVA contacts a Mega Bay wall (harness or windowed). |
| M10 | True global 60 m (data-bound) | Hours to days of transfer | Full-planet flight at L10 with no gaps on land. |
| Later | Client-side any-region: on-demand page baking from WorldCover/S2 COG overviews or OLM, plus runtime building gen (arena mesh) from Geofabrik/Overture extracts, not Overpass | — | — |

---

## 6. Risks and unknowns, ranked

1. **Terrain vs imagery mismatch at Starbase.** KSA ground is 65-110 m, and its coastline is 3-5 km east of the real one. With the 65 m datum, imagery water sits on a plateau. Real elevation breaks KSAStarship, its tests and saves. This needs the Q1 decision before M6.
2. **Splicing Planet.frag breaks on game updates.** Guard each anchor and fall back to stock; add it to the ksa-compat-check flow. DoLoad can destroy our module, which #4 handles.
3. **Side channels are undocumented.** The UVOffsets tail breaks if Earth gets about 56 or more biomes; the ring fields break if Earth gets rings. Mitigate with runtime asserts.
4. **Global data logistics.** About 710 GB for a true 60 m global pull, possible OpenGeoHub blocking, 131 GB free on D:, and colour seams between months and hemispheres.
5. **Imagery currency and artefacts.** The sharpest imagery is early 2023 (no Pad B tower, no Gigabay). Baked tower shadows and lean will clash with KSAStarship's 3D tower and in-game lighting. Shadows need inpainting, possibly guided by the lidar intensity images.
6. **VRAM and upload contention** with `CelestialTextureStreamer`: the live budget is 0.9 of available, and our 100-160 MiB pool makes it evict sooner. Hitching if K pages per frame is too high.
7. **Decal limits.** 3 free slots with no overflow guard, about 0.5 m fp32 jitter, and render (2.5 m mesh plus ±0.5 m visual tessellation) vs physics (2 m grid) disagreement on sharp features. Model hard edges as meshes.
8. **Precision covers one viewport only** (single clip-stack). Secondary cameras get coarse levels.
9. **Buildings.** No terrain sun-shadow beyond CSM range; OSM objects doubling KSAStarship hero assets; ODbL obligations; collision patching in the physics hot path.
10. **Tooling unknowns.** Whether the shipped Ktx.dll includes the Basis encoder; GDAL is not installed; the integer-texture alias may upset validation layers (the R32F fallback exists).
11. **Bindless sampler slots** cannot be freed (16 max). Never allocate them per ctor.
12. **Future client-side gen:** this IP is banned from overpass-api.de, so use extract files or Overture.

---

## 7. Questions for Oliver (each changes the plan)

1. **Starbase ground datum:**
   - (A) keep the 65 m plateau (imagery water painted on raised land, zero KSAStarship churn), or
   - (B) real elevation (regional decal, pad about 3 m, KSAStarship migration of `OceanChecks`, `SiteOceanContact` and saves, and coastlines that match)?
2. **Imagery era:** NOAA 25 cm early-2023 (sharpest, no Pad B tower or Gigabay, long shadows), NAIP 2024 60 cm (both towers), or a hybrid (NOAA base with NAIP patches over Pad B and the Gigabay)?
3. **Global layer scope and bandwidth:**
   - regional Gulf proof first (about 4 GB), then
   - hybrid global at about 111 m (about 70 GB), or
   - true 60 m global (about 710 GB via OLM after you email OpenGeoHub, or about 400 GB via CDSE after you create an account)?
   What is your connection speed?
4. **Tooling:** OK to create a Python venv on D: and pip-install rasterio, pyproj and numpy (about 150 MB), or would you rather install OSGeo4W yourself?
5. **Repo and test profile:**
   - New standalone repo `C:\Users\Oliver\Code\KSA-EarthStream` (engine, baker, runner), with the Starbase decal and KSAStarship changes on a worktree branch of KSAStarship? Or everything in KSAStarship?
   - OK to create a new profile `C:\Users\Oliver\KSA-TexProfile` (Windowed 1920×1080) with Core + KSAStarship + EarthStream?
6. **Test control:** fully scripted runs (driver mod, auto screenshots, auto exit, you approve each run), or you at the keyboard with me reading screenshots?
7. **Buildings:** visual-only in v1, or is collision needed (vessels and EVA around the Mega Bays)? Should OSM buildings replace or skip anything KSAStarship already models beyond Tower 1 and the Pad A base, for example the tank farm?

**Files referenced (absolute):**
- C:\Users\Oliver\Code\KSAsource.cs
- C:\Program Files\Ahwoo\Games\Kitten Space Agency\Content\Core\Shaders\Planet\Planet.frag
- C:\Program Files\Ahwoo\Games\Kitten Space Agency\Content\Core\Shaders\Common\Planet.glsl
- C:\Program Files\Ahwoo\Games\Kitten Space Agency\Content\Core\Shaders\Common\PrecisionFuncs.glsl
- C:\Program Files\Ahwoo\Games\Kitten Space Agency\Content\Core\Shaders\Common\TextureSet.glsl
- C:\Program Files\Ahwoo\Games\Kitten Space Agency\Content\Core\Astronomicals.xml
- C:\Users\Oliver\Code\KSAStarship\mod\KSAStarbaseGameData.xml (lines 124-128, FootprintRadius 77)
- C:\Users\Oliver\Code\KSAStarship\mod\KSAStarbaseLaunchSite.xml
- C:\Users\Oliver\Code\KSAStarship\src\KSAStarbase.Tests\OceanChecks.cs (line 56)
- C:\Users\Oliver\Code\KSA-HeadlessHarness\scripts\run-headless.ps1
- C:\Users\Oliver\Code\KSA-HeadlessHarness\build\ModDeploy.targets
- C:\Users\Oliver\AppData\Local\Temp\claude\s\942209554250\scratchpad\sb\osm_map.json (copy to D: before the scratchpad is cleared)
- C:\Users\Oliver\AppData\Local\Temp\claude\s\942209554250\scratchpad\decomp (decompiled Planet.Render.Core and Brutal.*)