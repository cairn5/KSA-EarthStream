# 09 · Real heights and water in the stock mesh: design

Status: design, 13 Dec 2026, with the same day's review folded in (section 13 lists what changed). Step 1 of design 08 (F4, F5, F7). Nothing here has been run in game.
Game build v2026.12.7.6067.

## Decisions

| # | Decision |
|---|---|
| H1 | **Heights enter as one extra entry at the end of Earth's own terrain-modifier list.** It is our own class, added in code at load. No binding, layout or buffer of the game is patched. |
| H2 | **The GPU reads a height "clipmap"**: one texture holding 11 nested square windows around the camera, each twice as coarse as the last (1.4 m texels near the camera, 1.4 km far away). It sits in one of the four free texture slots the modifiers already have. By default the 2.2 m ground mesh reads the 2.7 m window, which shimmers less; trees and collisions read the 1.4 m one. |
| H3 | **Physics reads the same data through the game's own height function**, which calls our entry last. It always answers from the finest data on disk, so the ground never moves under a craft while pages stream. |
| H4 | **Data is a new layer kind `height`** in the same page pyramid as the imagery. One fused layer per region. Each texel holds a height in 5 mm steps and a coverage weight (how much our height replaces KSA's). |
| H5 | **Sea level:** KSA 0 m = NAVD88 + 0.02 m (mean sea level at Port Isabel). The tidal flats (0.3-0.6 m) are dry land. |
| H6 | **Water is carved by the bake.** Water texels are at -0.3 m or lower, land at +0.15 m or higher. KSA's one ocean then shows wherever the ground is below it. Depths are invented for now; real sea-bed data (CUDEM) is a later download that needs your yes. |
| H7 | **Back to KSA's 65-110 m plateau** over the outer 25 km of a 1° x 2° region, so the rise starts 60 km or more from Starbase. Offshore the layer drowns KSA's false land out to 10 km, then fades to KSA's own sea bed by 20 km. |
| H8 | **Sea from high up:** KSA's 2.4 km land mask is overridden inside our coverage by a small patch to the ocean shader that reads the same clipmap. |
| H9 | **Imagery is rebaked with the sea kept** (the photo is the sea bed you see through the water), into a new data folder. The current folder stays as the fallback when heights are off. |
| H10 | **Land is not sea:** three small CPU patches stop a craft on low ground from counting as "in the ocean" (KSA tests a bounding sphere against sea level). A craft that is already floating is left alone. |
| H11 | **All or nothing, once per session.** Heights switch on for drawing and physics in the same frame, or not at all. After that a failure freezes detail; it never drops back to the plateau under a landed craft. |
| H12 | **The stock 65 m pad decal stays** as the fallback. Our entry runs after it and wins where coverage is full. |
| H13 | **KSAStarship:** branch `feature/earthstream-ground`, slab removed, floodlight-only pad object, released together with this. The bake levels the real Pad A at 2.90 m. |
| H14 | **Every game run and every deploy is asked first**, each time, with what runs and how long. |

## How it works, in five lines

1. The baker fuses lidar (1 m), Copernicus (30 m) and a water outline into one height layer, with the sea carved in.
2. At load the mod adds one entry to Earth's terrain modifiers. The game then runs it for the mesh, the trees, tree collisions and physics alike.
3. Each frame the mod keeps 11 height windows around the camera up to date in one texture. The patched modifier shader looks each vertex up in the window that matches its mesh spacing.
4. Physics asks the same entry on the CPU, which reads the page files directly.
5. The ocean shader reads the same texture so that lagoons and the real coast keep their sea from orbit.

**Yours to decide** (details in section 12): the CUDEM download; where the wave-off apron and the four masts stand on the real pad; whether KSAStarship without EarthStream is still supported at Starbase; how lagoons should look from orbit (judged in the M2 run).

---

# Implementer sections

**Marks.** [V] I read it in the source this session. [R] a reader reported it as read; I did not re-read it. [I] inferred, not verified. Nothing is "seen in game".

**Paths.** Game source: `C:/Users/Oliver/Code/KSAsource.cs` (line numbers below). Shaders: `C:/Program Files/Ahwoo/Games/Kitten Space Agency/Content/Core/Shaders`. Repo: this worktree.

**Where the two designs disagreed, and what I checked**

| Question | Decision | Basis |
|---|---|---|
| Finest mesh spacing: 2.22 m or 3.14 m | 2.22 m | [V] `CubeMeshProcedural.glsl:132-139`: sphere scale is `sqrt(1 - (a+b)/2 + ab/3)`, which is 1/√2 at a face centre. EarthScale025 (`EarthScaleMesh.xml:305-343`) gives 2/32/8/31/2^9 cube units = 2.22 m. The 3.14 m figure left out the 1/√2. So the GPU does need L15: clutter and collision cells read it; the 2.22 m mesh ring itself reads L14 by default (1.6 step 3). |
| GPU store: clipmap in 1 slot, or page pool + page tables in 2 slots | Clipmap, 1 slot | Mesh rings are camera-centred, so camera-centred windows fit them. The shader needs no page table. The ocean shader can read the same texture with a few lines. The whole GPU state is a pure function of camera position and files, so it is testable offline. |
| Texel code: 22-bit height + 10-bit coverage, or 20 + 12 | `h22c10` | 5 mm steps; range covers all of Earth; the alpha byte is the top 8 bits of coverage, like imagery. Coverage quantisation is dithered by the baker. |
| Reserve the slot through `Requirements.Texture`, or overwrite an EmptyBlack slot | Reserve it | [V] `SetupCelestialTerrainMods` (260259-260296) hands out slots in chain order only for entries with the flag. Reserving keeps the game's own accounting right. |
| When the CPU switches on | Once, in the first idle window after both renderers exist | See 2.4. |
| Fix for false ocean contact | Postfix on `PhysicsEnvironment.RecomputePositionalValues` | [V] the bit is set in an inlined method from `Environment.OceanRadius` (157125-157131) and is read inside the step for structural loads (159395). Clearing it afterwards is too late; zeroing the radius is the root, except for a craft that is Floating. See 5.5. |
| First milestone: stock-decal "probe", or the real path | The real path | The probe is a different code path (planar fp32 mapping, R16 linear filter), not a subset. Offline compile and replay cover the splice instead. |
| Aerials: `water_cut = "none"`, or a new de-waved "seabed" mode | `none` first | Config only. De-waving is added only if frozen waves show in the M2 run. |
| Ocean shader swap hook: `OceanRenderer.Build` or the constructor | Constructor prefix plus `ShaderReference.DoLoad`, as `PlanetShaderSwap` does | [V] `Build()` (325047) fetches `OceanFrag` from `ModLibrary` each time, so a module swapped before the first build stays. |

## 1. GPU injection

### 1.1 Facts this rests on

- [V] The terrain compute runs one dispatch per enabled modifier, in `Order`, through `ProceduralModifiers.comp`. All four variants (TERRAIN, GROUND_CLUTTER, PLANET_HEIGHT_BAKER, MAP) call `ApplyModifier(mod, commonData, cubemapAnchor, ...)` (`ProceduralModifiers.comp:217`, callers at 373, 432, 462, 556).
- [V] The `MODIFIER_DECAL` branch is two lines (`ProceduralModifiers.comp:247-248`): `int lutId = mod.intParam1;` then `return Modifier_Decal(...)`.
- [V] `#include "Modifiers.glsl"` is line 12 and occurs once. [V] `int lutId = mod.intParam1;` (line 247) occurs once.
- [V] Binding 13 of the mesh set is `texture2D planetModifierTextures[16]` (`MeshDataCommon.glsl:131`); samplers at 14 (`planetHeightSampler`), 15 (`planetBiomeSampler`), 16.
- [V] Stock Earth uses 12 of the 16 slots: 4 TilingDetail, 2 TilingColor, 6 Decal (`Astronomicals.xml`, Earth block). KSAStarship's XML adds none (grep).
- [V] Binding 13 is written once, in the `PlanetRenderer` constructor, from `ModifierTexturesImageViews`, with layout `ShaderReadOnlyOptimal` (189915-189939).
- [V] Load order: `Universe.SetupRenderData()` (276371) runs inside `PlanetMeshLibrary.Create` / `GenerateForCurrentSystem` (181714, 181641), and `BuildSystemRenderers()` follows on both paths (168483-168485, 169221-169222). So the modifier list is final before `new PlanetRenderer` (169128).
- [V] `CelestialTerrain.SetupModifierRenderData()` (15552-15559) is the only place that builds a body's `ProceduralModifiersRenderData` with a renderer, and it does nothing once one exists. It has two callers: `Universe.SetupRenderData` (276387, inside a `Parallel.ForEach`) and `Vehicle.GetSituationState` (280714-280716), which runs while the system is created, before `SetupRenderData`, for a template vehicle that starts at a surface location. [R] Stock `SolSystemVehicles.xml` has only orbit starts, so the second caller is not hit today. G1 hooks the method itself, so the order of callers does not matter.
- [V] Six Decal variants of `ProceduralModifiers.comp` exist: TERRAIN (189548-189557); GROUND_CLUTTER, and GROUND_CLUTTER + GROUND_CLUTTER_COLLISIONS + `SPARSE_TEXTURES_SET 6` (257577-257590); PLANET_HEIGHT_BAKER, and PLANET_HEIGHT_BAKER + `SPARSE_TEXTURES_SET 5` (259689-259703); MAP (263518-263529). The first five are built inside the `PlanetRenderer` constructor: the clutter and baker ones only when `GameSettings.GenerateGroundClutter()` is true (189696-189700 → 257451, 257502 → 259663). MAP is built when the map exporter is switched on (`CreateGenerationPass`, 263330, 263346). Bindings 13-16 are declared without any `#if` (`MeshDataCommon.glsl:126-134`).
- [V] `PlanetRenderer.ApplyModifierChanges` (190555-190576; called by the Procedural Modifiers debug UI at 191151 and the beach toggle at 323436) re-runs `ProcessModifiers` and `SetupCelestialTerrainMods`. That calls every entry's `ToRenderData` again with a freshly counted texture index and resets `ModifierTexturesImageViews`, but it does not rewrite descriptor binding 13. So after a textured stock modifier is switched off there, the index offered to our entry drops while the atlas stays bound where it was. See 1.3.
- [V] `ModifierReference` (246266) is a concrete public class. `ToRenderData`, `Evaluate` and `OnDataLoad` are virtual. Its constructor gives a flat `AmplitudeHeightCurve` of 1, `Order` 0 and an empty `TextureReferences`. Base `OnDataLoad` clears `TextureReferences`.
- [V] `KeyedTemplate`'s constructor calls `ContentResolveScope.Track`, which is null-safe outside a load scope (36427-36430). So building the entry in code is allowed.
- [V] The weight gate: each pass returns early if `GetModifierWeight(...) < 1e-6` (`ProceduralModifiers.comp:359-362`). The weight is the normalised biome-control sum for the entry's biome mask, times its height-curve LUT (`ModifiersCommon.glsl:196-209`). With no `<Biomes>` the mask is all ones [R], and our curve is flat 1 [V], so the weight is 1 wherever the biome-control texture is not all zero.
- [R] Biome-control channel sum is 254-255 over lon -98..-96.5, lat 25..27, sea included (one designer's scan; re-run in M0).

### 1.2 Patch points

All use a new Harmony id `earthstream.heights`. None checks `FailSoft.Disabled`: heights do not go down with imagery.

| # | Hook | Does | If it fails |
|---|---|---|---|
| G1 | Prefix and postfix on `KSA.CelestialTerrain.SetupModifierRenderData()` (15552; public instance method of a sealed class; the private `_template` arrives as Harmony's `___template`) | The postfix only records the load-time `Evaluate` count (2.4). The prefix acts only when `___template.Id == config.Body`, `___template.TerrainReference` is not null and `__instance.ModifiersRenderData` is null; under one static lock (a caller is a `Parallel.ForEach`). If `TerrainReference.ProceduralModifiers.Modifiers` has no entry with Key `EarthStream_Heights`: checks free slots (enabled entries with `Requirements.Texture`, sum of `TextureReferences.Count`, must be 15 or less), adds a `HeightModifier`, calls its `OnDataLoad(null)` and `TerrainReference.ProcessModifiers()` (249223). Opens the height catalog and block-loads the pinned pages first; if that fails nothing is added. The stock method then builds the render data with the entry in it, whoever called it (1.1). It does not read `Universe.CurrentSystem`, which is not yet assigned on the vehicle path. | No entry. Everything stays stock. |
| G2 | `HeightModifier : ModifierReference` | See 1.3. | n/a |
| G3 | Prefix on the one instance constructor of `PlanetRenderer` (same target as `PlanetShaderSwap.cs:105`) | Creates `HeightGpu` once. Writes its image view into `celestial.TerrainModifiersRenderData.ModifierTexturesImageViews[slot]`. Runs again at every renderer rebuild. | Slot keeps EmptyBlack. Never arm. |
| G4 | Prefix on `ComputePipelineWrapper.BuildPipeline(VkPipelineLayout, ShaderReference, Core.Renderer, VkSpecializationInfo?, CompileOptions?)`, only for `shaderReference.Id == "ProceduralModifiers"` and `Mod.Id == "Core"` | Variant probe, then splice and build (1.5). Same build code shape as `ClutterRuntime.cs:119-199`. | That pipeline is built stock. A failed required variant before arming means never arm. |
| G5 | Prefix on `PlanetRenderer.OnPreRender(ReadOnlySpan<IViewport>, CommandBuffer, int)` | Records atlas uploads: barrier to `TransferDstOptimal`, `CopyBufferToImage`, barrier back to `ShaderReadOnlyOptimal`. Header texels go in the same command buffer. [V] It is recorded before any viewport's `GenerateMeshData` (172519). | Uploads stop. The atlas keeps its last content. |
| G6 | Prefix on static `Universe.ApplyVehicleSolvers()` (275886) | The arming point (2.4). Then, each frame: camera ground point, window plan, prewarm requests. [R] All job systems are idle here (169783-169797). | Not armed, or no new windows. |

### 1.3 The entry (`HeightModifier`)

| Member | Value | Why |
|---|---|---|
| `Key` | `EarthStream_Heights` | `ProceduralModifiersReference.OnDataLoad` throws on an empty key [V] 246249-246262 |
| `Type` | `ModifierType.Decal` (4) | Selects the `MODIFIER_DECAL` pipelines [V] 260154-260172 |
| `Requirements` | `ModifierRequirements.Texture` | Reserves one slot |
| `TextureReferences` | `[TextureReference.EmptyBlack]`, re-added in an `OnDataLoad` override after `base.OnDataLoad` | Base clears the list [V] 246392-246398 |
| `Biomes` | empty | Mask all ones |
| `Order` | 1,000,000 | After BeachProfile (100) and the launch-site decals (9999) |
| `Enabled` | true | |

`ToRenderData(modifierIndex, modifierTextureIndex)` returns the base result with:

| Field | Value | Meaning under the stock decal shader |
|---|---|---|
| `NoiseType` | `Decal` | |
| `Seed` | `0x45534831` ("ESH1") | Unused by stock decals. Our marker. The six stock decals have Seed 0. |
| `IntParam1` | `HeightRuntime.Slot` (12 on stock Earth; see below) | Texture slot |
| `IntParam2` | 1 | Additive |
| `Amplitude` | 0 | Adds `(tex - 0.5) * 0`: exactly nothing [V] `Modifiers.glsl:531-537` |
| `FloatParam1..3` | 0, 0, 1 | Decal centre at the north pole |
| `FloatParam4` | 1.0 | Radius 1 m. Must not be 0: `local.x / radius` would give NaN [V] `Modifiers.glsl:517` |
| `FloatParam5..8` | 0, 0, 0, 1 | Identity rotation |
| `FloatParam10` | 0.5 | Smooth factor. Must not be 0: the feather is `smoothstep(1 - smooth, 1, dist)` [V] `Modifiers.glsl:531`, and `smoothstep` with equal edges is undefined in GLSL. A NaN there times amplitude 0 is still NaN. |

So an unspliced pipeline treats the entry as a decal that adds 0.

**The slot is recorded once.** `HeightRuntime.Slot` is set from `modifierTextureIndex` at the first `ToRenderData` call of the session and never changes. Every later call returns the recorded slot in `IntParam1`, whatever index it is offered, because the atlas stays bound at the recorded slot (1.1, `ApplyModifierChanges`). G3 always writes the view into the recorded slot. An offered index that differs is counted as slot drift and shown in the debug window:
- before arming: never arm;
- after arming: logged in red, nothing else (H11). Heights stay right. [I] The stock modifiers behind the one the user toggled read shifted textures; that follows from the same code and is stock behaviour of that debug UI.
- an offered index above the recorded slot means some other textured entry now claims our slot. Not reachable on stock Earth (no disabled textured modifier exists to switch on); logged in red.

### 1.4 The atlas

One image, `R8G8B8A8_UNORM` (not sRGB), 4096 x 3072, 1 mip, 2D view, usage `TransferDst | Sampled`. 48 MiB. Kept in `ShaderReadOnlyOptimal`. Created zeroed.

- 12 tiles of 1024 x 1024. Tile `k` is at `((k mod 4) * 1024, (k div 4) * 1024)`.
- Tiles 0..10 hold levels L5..L15 (`k = L - 5`). Tile 11 holds the header.
- A tile is a window of the face-uv payload grid of level L (240 x 2^L texels across a face), on one cube face (the "window face": the face under the main camera's ground point). Window texel `(i, j)` is face-grid texel `(Ox + i, Oy + j)`; its centre is at `u = (Ox + i + 0.5) / (240 * 2^L)`.
- Each texel is the page texel code unchanged (3.2). Where the window leaves the face, the composer fills through the direction and the neighbouring face, as page gutters do (format.md §2).
- Read only with `texelFetch`. No filtering, no mips.

**Header** (tile 11, row 0, texel index `t`; all values are bytes of the RGBA8 texel):

| t | R, G, B, A |
|---|---|
| 0 | magic `45 53 48 31` |
| 1 | version (1); flags (bit 0 armed, bit 1 debug tint); min level; max level |
| 2 | window face 0..5; level bias + 128 (signed eighths of a level); sag factor (units of 0.0005); sag cap (decimetres) |
| 3 | ocean mask depth d0 (cm, 0..255); d1 (decimetres); ocean max level; reserved |
| 8 + 4n | level `5 + n`: origin x, int32 little-endian |
| 9 + 4n | origin y, int32 little-endian |
| 10 + 4n | flags (bit 0 valid); reserved x3 |

A new image is all zero, so the magic is missing and the spliced shader returns false (stock). **The header is the switch.** Header and tiles change in the same command buffer, so every frame in flight sees a consistent pair. Nothing is written to the game's modifier buffer at run time.

### 1.5 The splice

`src/EarthStream/Shader/HeightPatch.cs` (pure, linked into ShaderCheck) builds the text with the existing `ShaderSplicer`.

- **Anchor A**, after the line `#include "Modifiers.glsl"`: insert `#if defined (MODIFIER_DECAL)`, the text of `mod/Shaders/EarthStreamHeight.glsl`, `#endif`.
- **Anchor B**, before the line `int lutId = mod.intParam1;`: insert
  `if (mod.seed == ESH_SEED) return EsHeightApply(mod, commonData, cubemapAnchor, heightGradient, color);`

**Variant probe.** The prefix cannot read macros from `CompileOptions` [R]. So it first compiles, with the caller's options, a five-line shader: `#version 450`, `#if defined (MODIFIER_DECAL)`, `#error ESH_DECAL`, `#endif`, `void main(){}`.

| Probe result | Action |
|---|---|
| Compiles | Not a Decal variant. Return true; stock builds it. |
| `ShaderException` | Decal variant. Probe again for TERRAIN, GROUND_CLUTTER, GROUND_CLUTTER_COLLISIONS, PLANET_HEIGHT_BAKER, SPARSE_TEXTURES_SET, MAP to name it (one of the six in 1.1). Splice, compile with the caller's options, build the pipeline. |
| Anything else | Splice anyway (the inserted text is guarded). Count it as unknown. |

[I] `#error` surfaces as `ShaderException` through `ShaderModuleUtils.FromString`. ShaderCheck tests it; if it does not, splice every variant.

**Required for arming:** the TERRAIN Decal variant spliced; and, when `GameSettings.GenerateGroundClutter()` is true, the two clutter variants and the two baker variants as well (all five are built in the `PlanetRenderer` constructor, so their result is known before the arming frame [V] 1.1; [I] the baker's heights go into the ground-clutter terrain data, `BakeTerrain` 259735-259811, so it must not stay stock while the mesh is real). With ground clutter off in the game settings only TERRAIN is built and only TERRAIN is required. MAP is built lazily [V]; a failure there is logged and shown in the debug window, and the map exporter keeps stock heights.

### 1.6 `EsHeightApply` (`mod/Shaders/EarthStreamHeight.glsl`)

Uses only names present in all variants [V for each]: `planetModifierTextures[]`, `planetBiomeSampler`, `mod.seed`, `mod.intParam1`, `commonData.dir.direction`, `commonData.vertexSpacing`, `CubemapAnchor` (`PrecisionFuncs.glsl:186-193`), `radius`.

1. **Header.** `texelFetch(sampler2D(planetModifierTextures[mod.intParam1], planetBiomeSampler), p, 0)`; bytes are `uvec4(v * 255.0 + 0.5)`. No magic or no armed bit: return false.
2. **Face uv on the window face.**
   - If `cubemapAnchor.face == windowFace` and `CubemapAnchorIsUsable`: exact path. For level L, `N = 2^L`: `P = floor(uvHi * N)` (exact, a power-of-two scale, as `EsTableEntry` does in `EarthStream.glsl:316-321` [V]); `f = (uvHi * N - P) + (uvLo + uvDelta) * N`, carry the integer part of `f` into `P`.
   - Otherwise: project `direction` onto the window face in plain fp32 (own function, per-face formula as in `PrecisionFuncs.glsl:208-214` [V]). About 0.5 m. Behind the face: return false.
3. **Level wanted.** TERRAIN: `L = clamp(ceil(log2(2 / (240 * vertexSpacing)) + bias), min, max)`. [V] `vertexSpacing` is on the unit sphere (`CubeMeshProcedural.glsl:203-216`) and is 0.0 in the clutter, baker and map variants (`ProceduralModifiers.comp:435, 471, 549`); 0 means the max level, with no bias.
   - [V] `vertexSpacing` is the mean of the two grid steps and the diagonal, 1.138 x the grid step (`CubeMeshProcedural.glsl:224`). For the 2.22 m ring the formula gives 14.36. With bias 0 that is L15: 1.37 m texels point-sampled every 2.22 m, so everything in L15 shorter than a 4.4 m wavelength aliases and can shimmer as the mesh re-centres. The mesh cannot draw that detail anyway.
   - **Default bias -0.5** (header value -4 eighths; `heightsLevelBias`): the 2.22 m ring reads L14 (2.73 m texels), the 4.43 m ring L13, and so on. Bias 0 against -0.5 is compared in M1.
4. **Sample level L.** Window texel `p = vec2(P * 240 - O) + f * 240 - 0.5` (the integer part in `ivec2`, so it is exact). `i0 = floor(p)`. If the level is not valid, or `i0` is not in [2, 1020] on both axes: try L - 1, down to the min level. None: return false.
5. **Decode and blend.** Four `texelFetch`. `code = r | g<<8 | b<<16 | a<<24`; `h = (float(code & 0x3FFFFF) - 2200000.0) * 0.005`; `c = float(code >> 22) / 1023.0`. Bilinear on coverage-premultiplied values: `C = Σ w c`, `H = Σ w c h / C`.
6. **Edge blend.** Within 32 texels of a tile edge, blend to level L - 1 (same premultiplied rule) so a window edge is not a step.
7. **Far water (TERRAIN only, render only).** If `H < 0`: `H -= min(vertexSpacing * radius * sagK, sagCap)`. Defaults 0.003 and 5 m, from the header. It keeps shallow far water under the ocean mesh, which sags between its vertices (5.3). It never reaches the CPU.
8. **Write.** `heightGradient.x = mix(heightGradient.x, H, C)`; `heightGradient.yzw *= (1 - C)`. Return `C > 0`.

No lighting work is needed: [R] `FinalizeModifiers.comp:41` displaces along the sphere normal and `GenerateMeshNormals.comp` rebuilds normals from the displaced vertices every frame.

Cost: one more dispatch per terrain viewport (stock Earth has 18 [R]), about 9-14 texel fetches per covered vertex, 2 for an uncovered one. GPU time not measured.

### 1.7 Bindings used (nothing new is declared)

| Shader | Resource | Where |
|---|---|---|
| `ProceduralModifiers.comp` (all Decal variants) | atlas | mesh set, binding 13, element `slot`; sampler binding 15 |
| `Ocean.frag` | atlas | bindless set 1 (`#define SET_TEXTURE 1`, [V] `Ocean.frag:9`), `globalTextures[handle]` |
| `Ocean.frag` | handle + 1 | `uboDynamicOceanData.frameTangent.w` (set 3, binding 4) |

## 2. CPU path

### 2.1 Hook

No Harmony patch on the height function. [V] `CelestialTerrain.GetTerrainHeight(double3, bool accurate)` (15567-15675) walks `TerrainModifiers` and, when `accurate`, calls the virtual `modifierReference.Evaluate(ModifiersRenderData, ref modData, ref heightKm, ref gradient)` (15668-15671). Our entry is last.

```
override Evaluate(...):
    if (!HeightField.Active) return;
    if (HeightField.TrySample(modData.Direction, out float h, out float c) && c > 0) {
        heightKm = heightKm + (h - heightKm) * c;      // metres, despite the name [V]
        gradient *= (1 - c);
    }
```

- [V] `modData.Direction` is the `double3` direction (15626-15637), so there is no 0.5 m quantisation on the CPU.
- [V] The CPU gate is the same biome weight as the GPU's (15640-15647). The height-curve LUT does not gate the CPU call; ours is flat 1 on both sides.
- `Evaluate` never throws: it catches everything, counts, and returns without change. It clamps NaN. **On a hit** (page in the table) it takes no lock and allocates nothing. **On a miss** it loads the page on the calling thread (2.2): one 262 kB array (large-object heap), a zlib inflate and a short lock. That thread can be the vehicle solver thread; prewarm exists to make it rare, and the debug window counts every one.
- [R] It runs on the main thread, the vehicle solver thread, worker-pool threads and `Parallel.For` threads at load (`UpdateApproxTerrainAltitudes`, 15743).

**Followers, with no further work** [R]: physics grid and patches, spawn height, pad colliders and pad models, camera clamp and mesh LOD altitude, radar altitude, EarthStream's building sampler.

**Not covered:** `accurate: false` callers [V] (impact finder 244515, markers 47098, explosion shapes 207755 and 207891) keep the bare base map: 8.5 m at the pad against 2.7 m real. Stock disagrees with itself by more today (8.5 against 65).

### 2.2 `HeightField` (`src/EarthStream.Core/Heights/`, pure)

`bool TrySample(Vec3d dirCcf, out float heightM, out float coverage)`

1. Direction to face and uv in double (existing `CubeMap`).
2. Quick reject by the layers' coverage rectangles. Other places on Earth cost a few compares.
3. Finest level with a page at that point (pack index lookup; memoised per L15 page key).
4. Page from `HeightPageStore`; bilinear with the arithmetic of 1.6 step 5 (`HeightSampling.Bilinear`, the one reference). Bilinear needs one neighbour texel, which the 8-texel gutter always has.

`HeightPageStore`:

| Part | Rule |
|---|---|
| Table | Immutable key table swapped with `Volatile.Write`; readers do one `Volatile.Read`. No locks, no allocation on a hit. **One writer at a time:** every change (insert after a miss, prewarm insert, eviction, a cached failure) takes the one writer lock, builds the next table from the current one and publishes it. Without that, two threads inserting at once would each publish a table that lacks the other's page. Readers never take the writer lock. The LRU stamp on a hit is a plain write into the entry, no lock. |
| Pinned | Every page of levels L5..L9 of every height layer (about 100 pages, 25 MiB at Starbase [I]). Loaded at G1. |
| LRU | 256 pages (64 MiB), used by `TrySample` and prewarm only. Evicted arrays are dropped, never reused, so a reader can never see a recycled buffer. |
| Composer cache | The composer (4.2) has its own 64-page cache (16 MiB). It may read a page that is pinned or already in the LRU, without stamping it, but it never inserts into the LRU and never evicts from it. So composing windows cannot push out the pages physics is standing on. |
| Miss | Synchronous load on the calling thread, behind a striped per-key lock so two threads missing the same page load it once; then one insert under the writer lock. [R] Pack reads are positional and thread-safe (`PackFile.cs:138-164`). |
| IO error | Cache the failure for the session and answer from the finest loadable ancestor. Never from stock: a pinned level always exists. |
| Prewarm | One background thread loads L15 pages within 300 m of: every vehicle in physics range, the camera ground point, launch pads in range, the predictor's impact point. |

### 2.3 Why CPU and GPU cannot disagree badly

- The CPU answer for a point is fixed after arming: the finest level on disk. It does not depend on streaming. So the game's caches never go stale after arming ([R] `BubbleTerrainGrid` tiles kept 900 steps, `TerrainPatchState`, clutter cells; [V] `TerrainRadiusCache`). What they hold from before arming is 2.4's business.
- The GPU reads the level that matches the mesh ring, or a coarser one for a few frames. Under the camera the mesh reads L14 by default (L15 with bias 0) while the CPU reads L15.
- Where fine pages end (L15 inside the lidar, L11 outside), the CPU answer changes level. The step there is the downsample residual at that line. The bake keeps it small (3.3) and M0 measures it.
- The gap is the pyramid's downsample residual: centimetres on flats, decimetres on kerbs and dune faces. Stock has the same kind of gap between mesh vertices and its 2 m physics grid.
- They never differ as stock against real: the pinned levels give a real value on both sides from the arming frame on.
- Known gaps: a vessel far from the main camera stands on coarser drawn ground (the mesh is coarse there too). With the coarse windows anchored on the region (4.1) the GPU has real heights over the whole region from any camera position; only if a level cannot be anchored (several regions, later) is the GPU stock beyond its window while the CPU is real.

### 2.4 Arming

Once per session, in G6 (main thread, jobs idle):

| Condition | Set by |
|---|---|
| Entry inserted, slot < 16 | G1, G2 |
| Pinned pages all loaded | G1 |
| Atlas created, view written, bindless handle taken | G3 |
| Required Decal variants spliced | G4 |
| `PlanetRenderer` built; `GroundClutterRenderer` too when ground clutter is on in the game settings (1.5) | G3, G4 seen |
| No slot drift so far (1.3) | G2 |

Then, in that frame: set `HeightField.Active`; compose L5 and L9 from pinned pages (in memory; L5 at its anchored origin, L9 for the camera's ground point, 4.1); upload them and the header with the magic in this frame's G5.

- Before arming `Evaluate` is a no-op, so load-time `UpdateApproxTerrainAltitudes` sees stock. Harmless: Starbase does not set Earth's minimum or maximum. [V] That call runs inside `SetupModifierRenderData` (15557) and makes 4096 `Evaluate` calls, so the pre-arm counter is read twice: once in a G1 postfix on the same method (the load-time count) and once at arming. Only the difference is a warning sign.
- [I] No physics step has run before the first `ApplyVehicleSolvers`. `BubbleTerrainGrid.Invalidate()` (public, 251113) is called on any existing bubble at arming.
- **Condition on G6: `TerrainRadiusCache`.** [V] Each vehicle's `PhysicsEnvironment` holds one cached terrain radius (253535-253568), reused while the craft stays within 0.25 m of the sampled direction. It is filled whenever `RecomputePositionalValues` runs, which includes vehicle creation (`SetClosestParent`, 156972-156976, from 279891), and `Invalidate()` does not clear it (it is a private field of a struct). So arming is only clean for vehicles created after it. [I] That is every craft on the ground in a normal session: arming happens in the first frame, saves load later, and stock's own start vehicles are in orbit [R]. At arming G6 counts the vehicles whose closest parent is the covered body and whose ground point has coverage above 0, logs each by name and shows the count in the debug window. Such a craft keeps a stock terrain radius (radar altitude off by up to 62 m) until it moves 0.25 m sideways. Nothing else is done about it in step 1; O1 does not read `TerrainRadius` for this reason (5.5).
- A renderer rebuild after arming (system swap) repeats G3 and G4. A splice that fails then cannot disarm; it is logged in red. The text is the same text that compiled before.

## 3. Page format and bake

### 3.1 Layer

`D:/KSAData/pyramid_h1/starbase_heights/`. Same keys, 256 px pages (240 payload + 8 gutter), ESPK packs and coverage.json as imagery (format.md §2-3).

```json
{ "name": "starbase_heights", "kind": "height", "format": "rgba8-deflate",
  "minLevel": 5, "maxLevel": 15, "priority": 100,
  "heightCoding": { "name": "h22c10", "stepM": 0.005, "zeroCode": 2200000 },
  "verticalDatum": { "source": "NAVD88", "offsetM": 0.02 },
  "seaBand": { "waterMaxM": -0.3, "landMinM": 0.15 },
  "sources": ["..."] }
```

- `LayerInfo.Kinds` gains `height` (`LayerInfo.cs:38`). [V] A build without it skips the folder (`Validate` throws, `LayerCatalog.Open` logs and continues).
- The imagery stack ignores the kind: it only asks `OfKind("albedo")` and night [V] `LayerCatalog.cs:66, 77`; `VtRuntime.cs:225, 231`.
- One layer wins per point: the highest priority whose coverage rectangles contain it. No per-texel compositing across height layers in step 1.

### 3.2 Texel code `h22c10`

One little-endian uint32 in the four page bytes.

| Bits | Content |
|---|---|
| 0-21 | `code22`; height = `(code22 - 2,200,000) * 0.005` m. Range -11,000 to +9,971.5 m. |
| 22-31 | coverage 0..1023 |

- Encode: `code22 = clamp(floor(h / 0.005 + 0.5) + 2200000, 0, 4194303)`; `cov = floor(c * 1023 + 0.5)`.
- Golden vectors (bytes in file order): h 2.67, c 1 → `D6 93 E1 FF`; h -0.30, c 0.5 → `84 91 21 80`; h 0, c 0 → `C0 91 21 00`. Both codecs carry these as tests.
- The alpha byte is the top 8 bits of coverage, the same meaning as albedo alpha.
- A constant page is still a 4-byte blob (flag bit 0).
- Why this code: [R] 4 bytes per texel is hard-wired in `PageLayout.PageBytes`, `PageLoader`, `LoadedPage`, `PackFormat.DecodeBlob` and `pack.py`. None of them changes. An atlas texel is a page texel, so composing a window is a row copy.

**Rules**
- Coverage is a function of ground position, prefiltered per texel, equal at every level and in gutters (as alpha, format.md §3). The baker dithers its quantisation.
- **Coverage is deterministic.** The dither, and the ground noise that bends the edge (3.3), are pure functions of (face, level, face-grid texel x, y), never of the page key, the tile being baked or the bake order. So a gutter texel is byte-equal to the neighbour's payload texel, and two bakes of one page are byte-equal. Across levels coverage agrees to within the prefilter plus one quantisation step. M0 tests both (9).
- Height is defined at least 2 texels beyond coverage > 0.
- Readers interpolate coverage-premultiplied values. Never filter, mip or byte-blend these pages.
- Final height = `mix(stock chain result, layer height, coverage)`.

### 3.3 Sources and fusion (one layer, fused offline)

Region: lon -98.0..-96.95, lat 25.0..27.0.

| Order | Source | Where | To level |
|---|---|---|---|
| 1 | USGS 3DEP 1 m, `D:/KSAData/raw/elevation/usgs_1m` (5 tiles; [R] 206 km² valid, 39 % of it hydro-flattened water) | valid and not exactly flat | L15 (1.37 m texels at Starbase [R]) |
| 2 | CUDEM 1/9" and 1/3" (not on disk; section 12) | water depths, and land outside 3DEP inside its box | L13-L14 |
| 3 | Copernicus GLO-30, `raw/elevation/copdem_glo30` (2 tiles) | elsewhere; exact-zero flats removed; 90 m opening + 45 m Gaussian against buildings and trees (a per-layer setting) | L11 |
| 4 | KSA stock, through coverage | outside | n/a |

- Each source feathers into the next over 250 m.
- **Where fine pages end.** A page at level L above 11 is written wherever a source whose own level is L or finer has a feather weight above 0, plus one more page beyond that. So along the line where level-L pages stop, the fused field is made of coarser sources alone, which the next level down already holds almost exactly (at the L11 line: GLO-30 after a 45 m Gaussian, on 22 m texels). The CPU switches level on that line (2.3); the step is then the residual of a smooth field. The baker measures it (3.5): target 0.05 m or less at the 99th percentile.
- **Datum:** `h_KSA = h_NAVD88 + 0.02 m`. [R] MSL is 0.012 m (Port Isabel 8779770) and 0.036 m (South Padre) below NAVD88, 1983-2001 epoch; the lidar's own waterline is at 0.0 to -0.06 m. [R] The 3DEP tiles carry no vertical CRS; NAVD88 is from the product spec [I]. The epoch is old on purpose: [R] sea level at Port Isabel has risen by more than the 0.02 m since, but by less than the carve band (-0.3 to +0.15 m), so nothing visible depends on it. Do not tune the offset to a newer epoch; the lidar waterline and the band are what place the shore.
- **Coverage (blend to stock):** 1 inside. On land it ramps to 0 over the outer 25 km with a smoothstep (peak slope 0.66 % for a 110 m step), bent by ground noise so the edge is not straight. Offshore it is 1 out to 10 km from the real coast, and beyond that wherever the stock base height map is above -1 m (stock false land, with a margin); from there it ramps to 0 over the next 10 km. The 10 km figure rests on [R] "KSA's sea bed is -12 to -20 m there", which nobody has measured over the whole coast; the extra rule and the baker's validation (3.5) make the bake check it. [V] The stock map is readable offline: `Content/Core/Textures/Earth_Height.ktx2` is R16_UNORM (vkFormat 70), 4096 x 4096 x 6 faces, 13 levels, not supercompressed. [I] Its metres come from the body's min and max terrain height in `Astronomicals.xml`; modifiers (BeachProfile, noise) are not in it and can move the stock coast by a texel.
- **Flatten polygons** (site extras, `tools/baker/config/flatten_starbase.json`): first entry the real raised Pad A, levelled to 2.90 m NAVD88 with a 5 m feather. Without it the one-piece launch site leans about 0.6° ([R] mount 2.73-2.95 m, tower base 2.29-2.71 m). The baker proposes the outline from the 2.2 m lidar contour around the landmark; Oliver confirms it on a preview.
- **Coarser levels:** area average of premultiplied height and of coverage, then re-carved (3.4). Pages at L12..L15 exist only where a fine source contributes; elsewhere the finest page is L11.
- **Clamp:** synthetic depths never below -95 m ([R] `Planet.frag:67-79` paints terrain black below about -100 m).

Expected values to check [R, measured from the lidar, NAVD88]: landmark 2.92, OLM-A 2.67, median within 300 m 1.10, Highway 4 0.95, flats 0.34-0.48, dunes 2.3-4.2 m.

### 3.4 Water classification and depths

One ground field `water_class`, shared with the imagery bake.

Water is any of:
- NDWI water in the displayed aerial, on lidar ground below +0.5 m (rejects shadows and dark roofs). [R] NIR aerials cover only a 7 x 7.5 km box.
- 3DEP exactly-flat regions whose flat value is below +0.6 m.
- CUDEM below -0.3 m (once on disk).
- Outside the aerial box: GLO-30 exact zeros.

| Class | Stored height |
|---|---|
| Water | `min(bathymetry, -(0.3 + min(k * d, cap)))`; `d` = distance from the bank; `k` 0.05-0.10; cap 1 m for flats and creeks, 3 m for the Rio Grande; open Gulf 0.3 m + 1 % of distance, cap 15 m |
| Land | at least +0.15 m, ramped over 3 m from the bank |

- The class boundary is therefore the zero contour. No stored height lies in the open band (-0.3, +0.15) m except across a shoreline texel.
- Every coarser level is re-carved from its own prefiltered water fraction (water where 0.5 or more), so the shoreline does not drift with level.
- Ponds whose real surface is above +0.6 m stay land with painted water. The engine has one ocean level per body [R].
- Invented depths are plausible, not real. The three sources differ in tide stage; on low ground the displayed photo wins.

### 3.5 Baker work (`tools/baker/`)

- New: `esbaker/heights.py`, `esbaker/heightcodec.py`, `esbaker/waterclass.py`, `bake_heights.py`, `config/heights_starbase.toml`, `config/flatten_starbase.json`, `tests/test_heights.py`.
- Needs its own float32 reprojection: a new function in `heights.py`, not a flag on the colour one. [V] `resample.reproject` clips colour to `[0, 4 * alpha]` (`resample.py:167-171, 177`), which would cut every height below 0, and source mips are float16 (`sources.py:30`), which is 0.06 m steps at 110 m. `test_heights.py` carries its own cases for it: a synthetic plane from -40 m to +110 m comes back within 2 mm, negative values included; a cubic kernel does not ring across a nodata edge.
- **Validation the bake runs and reports** (`bake_heights.py --validate`, results in the bake log and as preview images under `D:/KSAData/work/`):
  - stock false land: every texel where the stock base map is above 0 m, the real class is water and coverage is below 1 (3.3). Target: none.
  - level-availability residual: along every line where pages of a finer level stop, `|fine sample - coarse sample upsampled|` (3.3). Target 0.05 m at the 99th percentile; the worst value and its place are reported.
  - coverage determinism: a page baked alone equals the same page baked in a batch, byte for byte; every gutter equals its neighbour (3.2).
  - biome-control sum over the layer's coverage is never 0 (risk 6).
- Reused as is [R]: `cubemap.py`, `pages.py`, `pack.py`, `fields.py`, `coverage.py`, `datum.py`, the NDWI functions in `water.py`.
- Size: 200-350 MB for the layer [I, estimate from 80-160 kB per noisy L15 page; not measured]. If far larger, add a delta predictor; that changes the format.

## 4. Selection and budgets

There is no residency manager and no page pool for heights. The windows are the selection.

### 4.1 Windows

- Centre: the main viewport camera's ground point (as `VtRuntime` picks its camera), in the body's CCF, as face + uv in double.
- **Window face:** the face under the camera's ground point, if any height layer has coverage on that face; otherwise the face that holds the first height layer's coverage centre. With one region that is always Starbase's face, also for a camera over another face.
- **Anchored levels.** The coverage box of a level is the bounding rectangle, in that level's face texels on the window face, of all height layers' coverage rectangles (coverage.json), grown by 16 texels. A level whose box is at most 896 texels on both axes is anchored: its origin is the box centre minus 512, snapped to 128, a pure function of the layer set. It never follows the camera, is composed once, and stays valid. At Starbase that is L5, L6 and L7 [V, computed with the baker's `cubemap.py` for the region rectangle of 3.3: 72 x 172, 143 x 344 and 286 x 688 texels; at L8 it is 573 x 1375]. A Core test pins those three. So from orbit the whole region has real heights and the real coast wherever the camera is; it no longer switches between the stock and the real coast as the region enters or leaves a camera-centred window. With several regions a level whose box no longer fits falls back to camera-centred.
- **Camera-centred levels** (the rest). `c` = the camera's texel coordinate. The window origin is snapped to multiples of 128 texels. A window is recomposed when the camera is more than 128 texels from its centre. So at least 384 texels are covered on every side. If the camera's ground point is not on the window face, these levels are invalid.
- A window keeps its old origin and stays valid until its replacement is uploaded.

| Level | Texel at Starbase | Covered each side | Mesh ring it serves (EarthScale025, [R]) | Ring half-width |
|---|---|---|---|---|
| L15 | 1.37 m | 526 m | 2.22 m | 142 m |
| L14 | 2.73 m | 1.05 km | 4.43 m | 319 m |
| L13 | 5.46 m | 2.1 km | 8.87 m | 1.67 km |
| L12 | 10.9 m | 4.2 km | 17.7 m | 3.3 km |
| L11 | 21.9 m | 8.4 km | 35.5 m | 6.7 km |
| L10 | 43.7 m | 16.8 km | 71 m | 13.3 km |
| L9 | 87 m | 34 km | 142 m | 26.7 km |
| L8 | 175 m | 67 km | 284 m | 53 km |
| L7 | 350 m | 134 km | 568 m | 107 km |
| L6 | 700 m | 268 km | 1135 m | 176 km |
| L5 | 1.4 km | 537 km | orbit LODs | n/a |

Higher-altitude meshes [R]: EarthScale8 (1-12 km) finest 93.6 m to 17.6 km reads L10 (edge falls to L9); EarthScale16 finest 250 m to 70 km reads L8. A vertex outside its window falls to the next coarser level. That costs sharpness, never correctness.

Three corrections to read the table with:
- The table is the bias-0 assignment. With the default bias of -0.5 (1.6 step 3) each ring reads one level coarser than its row: the 2.22 m ring reads the L14 window, which covers it with room to spare.
- [V] The texel is not square at Starbase: 1.43 m along u and 1.30 m along v at L15 (gnomonic stretch on face 3 at cube coordinates -0.13, -0.49, computed with the baker's `cubemap.py`; 1.37 m is the mean). "Covered each side" uses the mean; along v it is 5 % less (499 m at L15).
- [V] The mesh is turned to the camera, not to the face axes (`GetBillboardRotation`, 334285-334303), so a ring's corner lies up to √2 x its half-width from the camera. L15 and L14 still cover their rings. From L13 down the ring corners pass the window (2.4 km against 2.0 km at L13) and read one level coarser at bias 0. Corners only, and the edge blend (1.6 step 6) hides the line.

ShaderCheck recomputes the table from `EarthScaleMesh.xml` with all three in it and prints it for both biases (9).

### 4.2 Composing

- `ClipmapComposer.ComposeTile(level, face, originX, originY, dst, pinnedOnly)` in Core (10.3). Per page rectangle of the window: if the layer has that page at this level, row-copy its payload; else upsample the finest existing ancestor (bilinear, premultiplied). Off-face texels go through the direction (slow path, only near a face edge). `pinnedOnly` is for the main thread's jump compose: it reads pinned pages only and never does IO.
- A tile with no coverage at all is not uploaded; its valid bit is cleared.
- One composer worker thread. It loads pages synchronously through its own cache in `HeightPageStore` (2.2), so the main thread never waits on IO and the physics LRU is never touched. A tile is published only when complete.
- **Jump** (first frame after arming, window face change, or camera more than 384 texels from the centre of the coarsest camera-centred level, L8 at Starbase): the main thread composes L9 from pinned pages (when the camera's ground point is on the window face), and L5 too if L5 is not valid (first frame, face change), and uploads them in that frame. All other camera-centred levels are marked invalid and follow coarse to fine. Anchored levels stay valid; after a face change they follow coarse to fine. So a teleport shows 87 m texels for a few frames, never stock.

### 4.3 Budgets

| Item | Value |
|---|---|
| Atlas VRAM | 48 MiB |
| Uploads | at most 2 tiles (8 MiB) + header per frame |
| Staging | 8 MiB + 4 KiB per frame in flight |
| Upload rate in low fast flight | about 12 MiB/s at 250 m/s [I] (L15 recomposes every 175 m) |
| CPU pages | 25 MiB pinned + 64 MiB LRU + 16 MiB composer cache |
| Threads | 1 composer, 1 prewarm |
| Sync page load on a physics thread | 1-3 ms from SSD [I, not measured]; rare with prewarm |

## 5. Water

### 5.1 How the sea appears

[R] The ocean is one sphere at MeanRadius + 0, drawn after the opaque pass with a depth test. Below 10 km camera altitude water shows exactly where the rendered mesh is below it. So the carved heights are the sea. Our entry runs after BeachProfile (Order 100), which would otherwise remap everything between -20 and +12 m.

### 5.2 The gap around sea level

- Near the camera the limit is render-only tessellation displacement: up to ±0.125 m within 50 m [R]. The band (-0.3, +0.15) clears it.
- Depth-buffer precision is not a limit (1 cm at 100 km [R]).

### 5.3 Far water

[I, not checked] The ocean mesh is flat between its vertices and sags below true sea level: about 0.1 m at 20 km distance, 0.5 m at 40 km, 2 m at 80 km, 3-4 m from orbit. These figures were estimated, never computed. Chord sag is `s² / 8R` for a vertex spacing `s`, so they imply ocean-mesh spacings of about 2.3, 5, 10 and 12-14 km at those distances, which looks too coarse to be right. [V] Earth's ocean has its own mesh collection (`OceanEarth`, `Content/Core/MeshCollections/OceanMeshes.xml:197`, meshes Ocean16k..Ocean16; referenced at `Astronomicals.xml:1918`). M0 computes the spacing and the sag at each distance from that file (ShaderCheck, with the reader it uses for the ring table) and the result replaces these figures and the header defaults `sagK` and `sagCap` before anything is tuned by eye. Shallow carved water would poke through a sagging ocean in patches. Two measures:
- Step 7 of 1.6 lowers far, coarse water vertices on the GPU only.
- Where the ocean still loses the depth test, the photo shows as sea-bed albedo (5.6), which is close in colour.
Both factors are header values, calibrated in the M2 run.

### 5.4 High-altitude mask (must ship with heights, F5)

[V] `GetShoreFilterFade` (`OceanFragmentShaderFunctions.glsl:48-65`) is off below 10 km camera altitude and full at 20 km. It thresholds the stock 2.4 km heightmap at 0 m. [V] `Ocean.frag:244` then removes the ocean where it says land, and `shoreFilterFadeIn` forces water opaque elsewhere (the `GetWaterScatteringAndTransmittance` call at `Ocean.frag:203-204`; the line is `OceanFunctions.glsl:146`). [V] `Ocean.frag:197-200` is a different thing: it zeroes the fade on anything more than 10 km above the sea and nearer than 200 km (vessels). It comes after anchor O-B, so it overrides our value too, as it should. The mask can never add ocean. [R] At Starbase it calls most of Laguna Madre and a 2 km nearshore strip land.

**Swap.** New `OceanShaderSwap` for `ShaderReference` id `OceanFrag`, built like `PlanetShaderSwap`: prefix on the `OceanRenderer` constructor (324974), plus the `ShaderReference.DoLoad` pair for reloads. Missing anchor or compile error: stock module stays, mask stays stock, heights still arm.

- **Anchor O-A**, after `#include "OceanRefraction.glsl"` (`Ocean.frag:29` [V]): the text of `mod/Shaders/EarthStreamOceanMask.glsl`.
- **Anchor O-B**, after the line `float shoreFilterFade = GetShoreFilterFade(` ... (`Ocean.frag:192` [V]):
  `EsOceanShore(planetTextureNormal, dxPlanetCubemap, dyPlanetCubemap, shoreFilterFadeIn, shoreFilterFade);`

**`EsOceanShore`**
1. `shoreFilterFadeIn <= 0`: return. `handle = int(uboDynamicOceanData.frameTangent.w) - 1`; negative: return.
2. Header from `globalTextures[handle]` with `texelFetch`. No magic: return.
3. Project `planetTextureNormal` onto the window face in fp32. Level from the pixel footprint (`dxPlanetCubemap`, `dyPlanetCubemap`), clamped to [min, ocean max level (12)]. Same window sampling as 1.6 steps 4-5.
4. `land = 1 - smoothstep(d0, d1, -h)`; `w = mix(smoothstep(0.90, 0.999, c), c, land)`; `shoreFilterFade = mix(shoreFilterFade, land * shoreFilterFadeIn, w)`.

Step 4 says "land" with the full coverage weight but "ocean" only where coverage is nearly 1. In the blend ring (0 < c < 1) the drawn ground is `mix(stock, h, c)`, which can stand above the sea while the stored `h` says water; there the stock mask keeps deciding, so our mask cannot let the far ocean eat visible land at the coverage edge. The two numbers are `ESH_OCEAN_COVER_LO` and `ESH_OCEAN_COVER_HI` in the GLSL.

Defaults `d0 = 0.15 m`, `d1 = 0.8 m`: nearly all carved water is ocean from orbit, opaque like every stock sea. Raising them (for example 1.5 and 4 m) keeps shallow lagoons photo-coloured from orbit instead. This is a look choice for the M2 run.

**Handle transport.** The atlas view is registered once in the bindless library: `TextureSystem.BindTexture(view, VkImageLayout.ShaderReadOnlyOptimal)` ([V] the overload exists, 195727-195732; stock precedent 192429). Do not copy `VtGpu`'s `General` layout (`VtGpu.cs:111-112`). A postfix on `OceanRenderData.UpdateTangentFrameData` (313356) writes `handle + 1` into `FrameTangent.W` of that frame's `DynamicOceanData`. [V] Stock writes 0 there (313379). [V] No stock shader reads `.w`: the only use in `Content` is `frameTangent.xyz` at `OceanFunctions.glsl:62` (ShaderCheck greps for it again at every game update). Only for the covered body's `OceanRenderData` [I: found through `OceanRenderer`'s map keyed by `Celestial.Hash`, 325471].

Limits: the mask reads L5-L7 from orbit, which are anchored on the region (4.1), so it holds for the whole region from any camera position. Outside coverage the stock mask applies, as it should. [R] The per-frame ocean UBO is per frame, not per viewport.

### 5.5 Land is not sea (CPU)

New problem at real elevation. [V] `UpdateInOceanContact` (157125-157131) sets the ocean bit when the craft's bounding sphere, grown by speed x step, reaches `Environment.OceanRadius`. [V] `ComputeOceanRadius` (156363-156381) returns still sea level, or the undamped wave height when terrain is under about 10.5 m. At 3 m ground a standing Starship trips it. [V] The bit feeds splash events (159323), hydrodynamic structural loads (159395), destruction cause (159409) and float-on-rails (157270). [R] AFC treats any contact as touchdown.

| # | Patch | Rule | Switch |
|---|---|---|---|
| O1 | Postfix on `PhysicsEnvironment.RecomputePositionalValues(double3, double3, in VehicleProperties)` (156321; public method of a public struct, patched with `ref PhysicsEnvironment __instance`) | If the closest parent is the covered body, **`props.Situation` is not `Situation.Floating`**, and the craft's direction is dry land (below): set `OceanRadius = 0`, `OceanVolume = 0`, `OceanSurfaceArea = 0`. When the craft is Floating it changes nothing. | `heightsOceanContactFix` |
| O2 | Postfix on `OceanRenderer.GetOceanHeightAtPositionCcf(Celestial, double3)` (325469) | Same dry-land test at that position: return the ocean level, not the wave height. Radar altitude (283057) then reads to the ground. | `heightsOceanQueryFix` |
| O3 | Prefix on `OceanRenderer.RenderUnderwater(Celestial?, CommandBuffer, IViewport, int)` (325426) | Skip the pass when the ground under that viewport's camera is dry land by the same test. [R] `UnderwaterPostProcess.comp` has no terrain check. | `heightsUnderwaterFix` |

**Dry land** is one test for all three patches, `DryLandRule.IsDryLand` in Core: `HeightField.TrySample` at that direction succeeds, coverage is 0.999 or more, and the layer height is above ocean level + 0.10 m.
- It uses the layer's own height, not `Environment.TerrainRadius`. [V] `TerrainRadius` comes from the per-vehicle `TerrainRadiusCache` and can still be a stock radius from before arming (2.4); O2 and O3 have no environment to read anyway.
- At coverage 0.999 or more the drawn height and the layer height differ by at most 0.11 m (0.001 x a 110 m plateau), and no stored height lies between -0.3 and +0.15 m (3.4), so both classify a point the same way.

**`OceanRadius = 0`, and the one reader that cannot take it.**
- [V] 0 is the value the game itself uses for a body with no ocean and outside the physics radius (156346-156358, 156421). On a body with an ocean, inside the physics radius, stock never produces 0: `ComputeOceanRadius` returns sea level or a wave height (156363-156381).
- [V] These readers handle 0: `RecomputeImmersion` (156390), `UpdateInOceanContact` (157130), `UpdateActivity` (157216-157246) and `CanInstantlyFloatOnRails` (157270-157295). [R] So do 160116, 66594, 12898/159336 and 283945.
- [V] **`UpdateFlotationRadius` (161043-161052) does not.** It calls `RecomputePositionalValues` itself, so the O1 postfix runs inside it, and then returns `OceanRadius + offset + bounding radius - Draft` as the craft's new distance from the planet centre. Both callers move the craft to that radius: `ApplySurfaceMotion`, every step, for a floating craft on rails (160987-160991; `isFloating` set at 160745), and the wake from rails (159841-159845). With `OceanRadius` 0 that is a few metres from the centre of the Earth.
- [V] Both callers run only when `Props.Situation == Situation.Floating` (value 5: ocean contact, on rails; 278274-278284). [V] Situation is restored from a save (279880). So this is reachable: a craft saved Floating where the real ground is dry (stock has lagoon water over real spoil banks and barrier islands, for example near 26.0N 97.2W [R]), loaded with heights armed; or a Floating craft at the waterline when a page answer changes (IO-error fallback, 2.2).
- **Hence the exception in O1.** A Floating craft keeps the stock ocean radius. The decision is the pure function `DryLandRule.ShouldZeroOcean(bool dryLand, bool floating)` = `dryLand && !floating` in Core, with its unit test (dry + Floating → false). B passes `props.Situation == Situation.Floating`. ShaderCheck checks by reflection that `(byte)Situation.Floating == 5` still means ocean contact plus on rails.
- A Floating craft that really is over dry real ground stays where stock puts it: at sea level, so inside the drawn ground, asleep. O1 logs it once by name. On wake it becomes Sailing, O1 applies from the next call, and [I] the solver pushes it out of the terrain. Re-seating it on the ground is not in step 1. M2 has the save-load case.
- Since the call at 161048 is only reached while Floating, and O1 does nothing then, O1 only has to fire from the other call site (156985).

Other notes:
- The test uses the craft's centre, the same point stock uses for buoyancy (`OceanRadius > TerrainRadius`, 156390). A craft half over the waterline is classed by its centre.
- All three act only inside height coverage. Stock behaviour elsewhere is unchanged.
- [I] Harmony can patch the struct method, and the postfix runs for the call at 156985. What speaks for it: [V] the method has no `AggressiveInlining` (156321), unlike `UpdateFlotationRadius`; [V] `KSA.dll` is IL-only, not a ReadyToRun image (CLR header flags 0x1, no managed native header), so no caller holds a pre-compiled inlined copy and every caller is compiled at run time, after the patch is installed; [I] Harmony marks a patched method as not inlinable for callers compiled afterwards. ShaderCheck checks the flag by reflection and prints the method's IL size (M0). None of that proves the postfix fires; the M1 Situation check does. If the M1 run still shows the ocean bit on a landed craft, the fallback is a postfix on `PhysicsBubble.EndStepFrame` (158944) that clears the bit, as KSAStarship's site patch does for its own craft.

Not in step 1: wave damping over our water (rendered waves at Starbase are already flat; [R] stock damping is zero out to 82 km east of the pad, while CPU waves are not damped: stock behaviour, unchanged).

### 5.6 Imagery changes (same release)

[R] Water opacity is view path / 100 m and the sea bed shows untinted. Half a metre of lagoon is 0.5 % opaque. So shallow water looks like its sea-bed albedo. The current open-sea alpha 0 and sand-to-stock sea fill would show flooded stock grass between the real and the stock coast.

- Rebake `starbase_noaa2022` and `starbase_naip2024` with the existing `water_cut = "none"` [R] (`water.py:238-262`).
- Retarget the Landsat `seaFill` from "sand over stock land" to a sea-bed fill: beach colour at the waterline fading to a dark neutral with depth, coverage following the height layer's offshore ramp.
- Output root `D:/KSAData/pyramid_h1/` (height layer, three rebaked albedo layers, night layer copied). `D:/KSAData/pyramid_blend3` is untouched and stays the heights-off fallback. D: has 99 GB free [V].
- Re-run `tools/clutter` for the new root (config only).
- format.md §3 gains the exception: under a carving height layer, open sea keeps alpha.
- Only if the M2 run shows frozen waves or glint: a `seabed` water-cut mode with a 30-50 m low-pass over open sea, foam excluded by `foam_mask`.

**Root choice at run time.** `heightsPyramid` is used when `heights = true` and the height layer validates at load; else `pyramid`. If arming then fails, `VtRuntime` opens `pyramid` when it wakes [I: it opens its catalog lazily, after the arming frame]. Clutter masks are read at install and may come from the heights root; harmless.

## 6. Stock pad decal, buildings, clutter

| Item | Consequence | Action |
|---|---|---|
| Stock decal `LaunchSite_Starbase-OLM-A` (Order 9999, 65 m, radius 300 [R]) | Out-ordered where coverage is 1. Still gives a flat 65 m pad when heights are not armed. | None. The other five launch-site decals are outside coverage. |
| Stock pad object, colliders, spawn offset | [R] All follow the height function at the landmark point (13861-13885, 31573-31660, 284117-284191). They drop to real ground by themselves. | None. |
| Clutter exclusion zone (FootprintRadius + 50 m) | Unchanged. | None. |
| `BasePlacement.LandmarkReady` (40-120 m, `BuildingPlacement.cs:65` [V]) | Warns at real heights. | Datum-free test when heights are armed (finite, not 0). |
| `BasePlacement.MinBaseM = 0.5` (`BuildingPlacement.cs:33, 57` [V]) | Would skip buildings on ground below 0.5 m as "under the sea". Flats are 0.34-0.48 m. | Make it a parameter; 0.10 m when heights are armed. |
| `BuildingRuntime.SampleTerrain` (`BuildingRuntime.cs:445-485` [V]) | Samples once, through the accurate path, so it gets real heights if it runs after arming. | Start sampling only when `HeightRuntime` is armed or has given up. |
| Collidable clutter | [R] Altitude comes from the GPU chain (`GenerateCollision.comp`), so it follows at the level in the atlas when the cell generates: L15 near the camera, coarser further out. | None. No regeneration when finer data arrives. A cell generated 3 km out holds L12 heights (10.9 m texels): centimetres off on flats, but decimetres to about 1 m on dune faces and kerbs [R]. M1 looks at clutter by the dunes after an approach from far off. |
| Stock trees | [R, design 08] They do not grow below 7 m, so most fake pines at Starbase go. | Check in M1. |
| `hideGroundObjects` (`mod/mod.toml:135`) | Still needed until the KSAStarship branch merges. | Empty the default at M3. |
| `pad_a_base` in `tools/buildings/exclusions.json:220-224` | Equals the old slab. | Redraw to the real pad at M3. |
| KSAStarship main with heights armed | Its slab collider becomes an invisible floor up to 2.4 m above the drawn ground [R]. | Log a warning when the slab object is present and heights are armed. |

## 7. KSAStarship branch `feature/earthstream-ground`

Repo `C:/Users/Oliver/Code/KSAStarship`, now on `feature/launch-clamps` [V]. Cut after that merges. Merge only with EarthStream's heights (F7). All of this section is [R] (read by the KSAStarship reader, not re-read by me). Shape: keep static object id `KSAStarbasePad_Prefab_BaseA` on the landmark as a floodlight-only object, so the stock pad stays replaced and the lights keep their host.

| # | File | Change |
|---|---|---|
| 1 | `tools/blender/starbase/sb_common.py:89-102` | Drop `base_x`, `base_y`, `base_tile`, `base_skirt`; `base_top = 0`; explicit positions for the four masts |
| 2 | `tools/blender/starbase/base.py` | Delete `_tile`, `_edge`, `LAYOUT`, the tile and edge objects, and the BaseSlab collider (line 198). Keep `build_floodlights`; footings (line 93) and mast colliders run 3 m below grade. Move the SE mast (real ground there is 0.76 m). |
| 3 | `sb_uv.py` SETS; `sb_textures.py:164-167, 200-202`; `sb_texture_render.py:47`; `build_starbase.py:82-83` | Remove the pad sets and rules; base offset 0 |
| 4 | `mount.py:213, 319, 428`; `tower.py:258` | Foundations down to about -3 m, mesh only. Collider lowest points stay at X 0 (spawn height reads the collider box). |
| 5 | `build_starbase.py:197` | Move `divertPad` (38 m east, on the 1.4 m pad-edge step today) onto the levelled pad. Fix the comment at `tools/Bundle/StarbaseCatch.cs:420-421`. |
| 6 | `model/KSAStarbase.blend`, textures | Rebuild with `build_starbase.py -- --stats --save`, bake with `sb_textures.py`, then `dotnet run --project tools/Bundle -- starbase` |
| 7 | `mod/KSAStarbaseGameData.xml:112-128` | `SurfaceHeight` 0.3 → 0; `GroundOffset` stays 0; `FootprintRadius` stays 77 |
| 8 | `mod/KSAStarbaseLaunchSite.xml`; `mod/KSAStarbaseLights.toml` | Keep line 21; rewrite the header. Lights: `posX` 25.3 → 25.0; new positions for moved masts |
| 9 | `src/KSAStarbase.Tests/PadLightChecks.cs:27-38`; `OceanChecks.cs:52-64, 136` | Slab-corner bounds; `SlabAboveSeaM` 65.0 → about 2.9, plus thin-margin cases |
| 10 | `src/KSAStarbase/Core/SiteOceanContact.cs:9-11, 33-36` | Keep the patch as a second line of defence. Compare against still sea level in its margin rule. |
| 11 | `mod/mod.toml`, READMEs, `docs/DEVELOPMENT.md`, `TowerSeat.cs:22-23` | Wording |
| 12 | Offline verification | `dotnet build src/KSAStarbase -c Release`; `dotnet run --project src/KSAStarbase.Tests`; `dotnet run --project tools/Bundle -- check` and `-- merge`. Nothing deploys. |

Same release, elsewhere:
- **EarthStream:** Pad A flatten polygon (3.3); empty `hideGroundObjects`; redraw `pad_a_base`; O1-O3.
- **AFC:** no code change expected: O1 removes the false ocean bit at its source. Confirm in M3. Its harness saves that hold the site craft (`bellyflop_catch_high`, `sh_catch`) must be re-made.
- **Saves:** no migration (F7). A craft saved on the 65 m slab hangs about 62 m up, asleep, until woken. Recover craft at OLM A first.

## 8. Fail-soft

| When | What happens |
|---|---|
| `heights = false`, safe mode, no or invalid height layer, fewer than 1 free slot, a hook target missing | No entry is added. Stock everywhere. Imagery uses `pyramid`. |
| A pinned page fails to load at G1 | No entry. Stock. |
| A required Decal variant does not splice or compile; view not written; atlas not created | Never arm. The entry is inert on both sides (stock decal adding 0; `Evaluate` a no-op). Stock, consistent. |
| Ocean shader swap fails | Heights still arm. The mask is stock: lagoons lose their sea above 10-20 km. Logged. |
| O1-O3 target missing | That patch is skipped and logged. Heights still arm. |
| After arming: IO error, corrupt page | Freeze, not revert. The CPU caches the failure and answers from the finest loadable ancestor. The composer does the same. |
| After arming: composer or upload throws | Uploads stop. The atlas keeps its content. Physics unchanged. |
| After arming: imagery `FailSoft.Trip` | Imagery goes stock. Heights stay (own flag, own Harmony id). |
| After arming: a rebuilt pipeline fails to splice | That consumer is stock while the rest is real. Logged in red. Cannot disarm. |
| A textured stock modifier is toggled in the game's Procedural Modifiers debug UI (slot drift, 1.3) | Before arming: never arm. After arming: our entry keeps the recorded slot, where the atlas is still bound, so heights stay right. Logged in red. |
| A craft is Floating over ground that is dry in the real data (old save, or a page fallback at the waterline) | O1 leaves it alone (5.5). It stays at stock sea level. Logged once per craft. |
| A vehicle already rests inside coverage at arming | Its cached terrain radius is stock until it moves 0.25 m (2.4). Counted and logged. |
| `Evaluate` throws | Caught, counted, height unchanged for that call. |

Reverting after arming would move the ground 62 m under landed craft, so it is never done.

Debug window (`Gui/DebugWindow.cs`): state (off / staged / armed / frozen), recorded slot and slot-drift count, splices by variant (six), `Evaluate` count at load and at arming, vehicles inside coverage at arming, per-level window origin, valid bit and anchored flag, GPU level and CPU level under the active vessel, sync-load count and worst time, composer cache use, O1-O3 hit counts and O1 Floating skips, the height-marker switch (9, M1).

## 9. Milestones

Every in-game check below needs Oliver's yes first, for the deploy and for the run, each time. Runs use the test profile `%USERPROFILE%\KSA-TexProfile` through `scripts/deploy-test.ps1` and `scripts/run-windowed.ps1` (about 35 s boot plus the scenario).

### M0 · Offline (no game)

**Built**
- Contracts frozen: `h22c10`, atlas and header layout, marker `0x45534831`, `HeightField` signature, hook list, config keys.
- Core: codec, sampler, page store, `HeightField`, composer, windows, `DryLandRule`.
- Shaders: `EarthStreamHeight.glsl`, `EarthStreamOceanMask.glsl`, the two patch builders.
- Baker: `starbase_heights` L5..L15 with synthetic depths; the imagery rebake into `pyramid_h1`; clutter masks.
- Mod runtime: all hooks, behind `heights = false`.

**Offline checks**
- Core tests: golden vectors; sampler continuity across page borders; coverage equal across levels; composer equals the sampler at texel centres; window snap and jump rules; concurrent readers; IO-error ancestor fallback. Added by the review:
  - level-availability border: a ramp field with L15 pages over half the area; `TrySample` is continuous across the line to within 2 codes, and the composer equals the sampler there;
  - `DryLandRule`: dry + not Floating → zero the ocean; dry + Floating → no change; coverage 0.998, height exactly +0.10 m, NaN, no sample → not dry;
  - anchored levels: for the Starbase rectangle L5, L6, L7 are anchored and L8 is not, and an anchored origin does not depend on the camera;
  - one writer: two threads inserting different pages at once, both pages are present afterwards; composer loads leave the LRU's content and order unchanged;
  - a negative-height page (a sea bed down to -95 m) round-trips through codec, sampler and composer.
- Python tests: codec twin; no texel in (-0.3, +0.15) m except across a shoreline, at every level; water below 0 at every level; gutters equal neighbours; OLM-A reads 2.69 m; the lidar waterline is the shoreline. Added by the review: the float32 reprojection cases of 3.5 (negative heights); a page baked alone is byte-equal to the same page baked in a batch; and the three bake validations of 3.5 (stock false land, level-availability residual, coverage determinism) run on the real bake with their numbers in the report.
- ShaderCheck: probe behaviour; splice and compile of `ProceduralModifiers.comp` for the six Decal variants of 1.1, each with the macros its stock builder passes (the two `SPARSE_TEXTURES_SET` ones included), and all 15 `MODIFIER_` types; splice and compile of `Ocean.frag`; fp32 replay of `EsHeightApply` against `HeightSampling.Bilinear`, first on synthetic pages made with A's codec (always runs), then on real pages from `pyramid_h1` (prints SKIP when D's layer is not on disk yet; the lead re-runs it after the bake); `ESH_*` defines equal the C# constants; reflection checks of every hook target (G1-G6, O1-O3, the ocean hooks, `Celestial.DebugDrawTerrainHeight`); `(byte)Situation.Floating == 5`; `RecomputePositionalValues` has no `AggressiveInlining` (its IL size is printed), and `KSA.dll` is still IL-only; grep that no Core shader reads `frameTangent.w`; biome-control sum over the region; ring table recomputed from `EarthScaleMesh.xml` with the corrections of 4.1, for bias 0 and -0.5; ocean-mesh spacing and sag by distance from `OceanMeshes.xml` (5.3).
- `dotnet build -p:DeployToMods=false`.

**In-game check:** none.

### M1 · Real ground, drawn and physical

**Built:** nothing new; `heights = true`, `heightsPyramid = D:\KSAData\pyramid_h1`, `heightsDebugMarkers = true`. Ocean mask swap off (`heightsOceanMask = false`).

**Height markers** (the review's answer to "GPU against CPU is only judged by eye"). [V] `Celestial.DebugDrawTerrainHeight(Camera)` (13639-13655) is public and has no stock caller. It draws 256 spheres of 0.5 m radius at the CPU's terrain height, scattered within about 425 m of the camera's ground point. With `heightsDebugMarkers` on, the mod calls it every frame for the covered body [I: that a call from the mod's frame hook draws]. Where drawn ground and physics agree, every sphere sits half-sunk in the ground. A sphere that floats, or is buried by more than its radius, is a GPU/CPU offset, readable to a few decimetres on a screenshot. On kerbs and dune faces a few decimetres is the expected L14 against L15 residual (2.3); the same offset everywhere, or metres anywhere, is a fault. The driver cannot read heights back from the GPU; this is the nearest thing to a number.

**In-game check** (two runs, about 4 minutes each; a third only if run 1 shows shimmer):
1. Scenario `heights-pad` (new; free camera): OLM-A at 25 m, 300 m oblique, the beach at 30 m, the dunes at 30 m after an approach from 5 km, South Bay at 1500 m, a 5 km nadir.
   - Expect: ground near 0-3 m with correct lighting; `driver-result.json` terrain height at OLM-A 2.6-3.0 m; the Gulf at the real beach about 500 m east; water in South Bay; flats dry; the stock pad object on the ground; few or no pines; debug window armed, slot 12, no slot drift, no vehicle inside coverage at arming.
   - Marker screenshots at OLM-A, the beach and the dunes: all spheres half-sunk. Rocks and other collidable clutter by the dunes stand on the drawn ground to within about 1 m (6).
   - No shimmer on kerbs and dune faces while the camera creeps.
2. Scenario `heights-drop` (the `prefetch-drop` capsule): lands by OLM-A.
   - Expect: rests on the drawn ground; radar altitude near 0; Situation Landed, never Sailing or Floating; under the vessel the debug window shows CPU level 15 and GPU level 14 (the default bias); no underwater fog; sync-load count small.
3. Only if run 1 shimmers or looks soft: `heights-pad` again with `heightsLevelBias = 0` (the mesh reads L15), to compare.

### M2 · The sea at every altitude

**Built:** `heightsOceanMask = true`; calibration of `sagK`, `d0`, `d1`.

**In-game check** (three runs, about 4 minutes each):
1. Scenario `heights-coast` (new): the coast from 0.3, 5, 15, 25 and 100 km, nadir and oblique; then from 400 km with the region near the horizon, 700 km away; then 80 km inland at 3 km.
   - Expect: the sea meets the real beach at every altitude; lagoons keep water or photo colour (your choice of `d0`, `d1`); no blobby seam 2 km offshore between 10 and 20 km; no flicker on the flats; no patchy water towards the horizon; from 400 km the coast is the real one and does not switch as the camera moves away; no ocean over visible land along the offshore edge of the region; inland the ground rises smoothly to the plateau with no terraces.
2. Scenario `heights-splash` (new): the capsule dropped 1 km offshore, left until it sleeps (Situation Floating), then a quicksave (by hand if the driver has no save step).
   - Expect: Situation gains ocean contact at the water, floats, no early contact in the air; once Floating it stays at sea level.
3. Save-load, heights armed (the O1 blocker, 5.5): load the quicksave of run 2.
   - Expect: the craft is where it was, at sea level, Situation Floating, radar altitude sane; the debug window shows O1 Floating skips above 0.
   - If a save can be made with `heights = false` of a craft Floating on stock lagoon water where the real ground is dry (it needs one earlier run, also asked first): load it armed. Expect the craft still there at sea level, inside the drawn ground, named once in the log; then wake it and note what the solver does. It must not vanish.

### M3 · KSAStarship branch and the pad

**Built:** section 7; Pad A flatten polygon rebaked; `hideGroundObjects` emptied; `pad_a_base` redrawn.

**In-game check** (deploy of both mods into the test profile, then about 10 minutes): the site craft spawns level on the real pad and sleeps without jitter; no invisible plate; floodlights lit; SEAT TOWER works; the site log line reads about 2.9 m above the water; one AFC booster catch and one ground landing at the apron end with touchdown at the ground.

### M4 · Hardening and real depths

**Built:** fail-soft drills as switches; with your yes, CUDEM downloaded and depths rebaked.

**In-game check** (about 10 minutes): rename the height layer → stock everywhere; corrupt one L15 page → frozen but consistent; force a splice failure → stock everywhere; none shows a 62 m step, judged with the height markers on and `driver-result.json` terrain height, not by eye alone. GPU time of the extra pass read from the game's profiler tag `Procedural Modifier: Decal`. With CUDEM: lagoon and channel depths look right from 300 m.

### Later (each its own decision)

Toroidal strip updates in place of whole-tile recomposition; a postfix for `accurate: false` callers; a real gradient; de-waved sea-bed albedo; shallow tint and calm lagoons; per-viewport windows; wave damping from our heights; the on-demand tier feeding the same layer kind.

## 10. Work split (disjoint file ownership)

Frozen first, by this document: 3.2 (codec), 1.4 (atlas and header), 1.2 and 5.4-5.5 (hook targets), 3.1 (layer.json keys), the cross-package signatures in 10.3, the config keys in 10.5.

### 10.1 Rules

1. **Every file has exactly one owner.** Nobody else edits it, however small the change. A package that needs something in another package's file codes against the interface in 10.3 and reports the need to the lead.
2. **Files not listed in 10.2 are read-only for everyone.** In particular: `src/EarthStream/Shader/ShaderSplicer.cs` ([V] it matches whole lines, Before or After, and all four anchors of 1.5 and 5.4 are whole single lines, O-B being the entire statement on `Ocean.frag:192`), `PlanetShaderSwap.cs`, `PlanetFragPatch.cs`, `ClutterPatch.cs`, `src/EarthStream/Streaming/` (the existing `LayerCatalog.OfKind("height")` is all B needs), `src/EarthStream/Clutter/`, `FailSoft.cs`, `Log.cs`, `mod/Shaders/EarthStream.glsl`, `mod/Shaders/EarthStreamClutter.glsl`, `EarthStream.slnx`, `Directory.Build.props`, every `.csproj` except ShaderCheck's, `scripts/*.ps1`, the root `README.md`, and this document (the lead's).
3. **No new projects.** New `.cs` files are picked up by the projects' default globbing, so no `.csproj` changes except C's link lines.
4. **Who builds what.** [V] `src/EarthStream/EarthStream.csproj` copies its DLLs into `mod/` after every build (`CopyToModFolder`), so only B builds it. A builds and runs `src/EarthStream.Core` and `tests/EarthStream.Core.Tests`. C builds and runs `tools/ShaderCheck` (Core by project reference, plus linked files). D runs the Python tests. E works in the other repo.
5. **Order of first compile:** A's public types → C's two pure patch files → B. B's project compiles every `.cs` under `src/EarthStream`, C's two files included, and calls A's types; until those exist B writes against 10.3 and says so in its report.

### 10.2 Ownership

| Package | Owns: new files | Owns: edits to existing files |
|---|---|---|
| **A · Core** | `src/EarthStream.Core/Heights/`: `HeightCodec.cs`, `HeightSampling.cs`, `HeightLayerSet.cs`, `HeightPageStore.cs`, `HeightField.cs`, `ClipmapLayout.cs`, `ClipmapComposer.cs`, `ClipmapWindows.cs`, `HeightLevelMath.cs`, `DryLandRule.cs`. Tests: `tests/EarthStream.Core.Tests/Height*.cs`, `Clipmap*.cs` (the `DryLandRule` test is `HeightDryLandTests.cs`). | `src/EarthStream.Core/Packs/LayerInfo.cs` (sole owner: `Kinds` gains `height`, plus the optional keys of 3.1). `src/EarthStream.Core/Buildings/BuildingPlacement.cs`. Any other file under `tests/EarthStream.Core.Tests/` that those two edits break (`BuildingTests.cs`, `PackTests.cs`). `src/EarthStream.Core/README.md`. `docs/format.md` (height section, §3 exception). |
| **B · Mod runtime** | `src/EarthStream/Heights/`: `HeightRuntime.cs` (state, install, arming, G1, G3, G5, G6), `HeightModifier.cs` (G2), `HeightGpu.cs`, `HeightPipelines.cs` (G4), `LandNotSea.cs` (O1-O3), `OceanMaskHandle.cs` (the UBO postfix). `src/EarthStream/Shader/OceanShaderSwap.cs` (moved here from C by the review: it is Harmony code that only the mod project can compile, and it needs B's config and install call). | `src/EarthStream/EarthStreamMod.cs` (sole owner: every install call, the ocean swap's included). `Config/EarthStreamConfig.cs`. `Gui/DebugWindow.cs`. `Gpu/VtRuntime.cs` (root choice only). `Buildings/BuildingRuntime.cs`. `mod/mod.toml`. `scripts/scenarios.json`. `src/EarthStream.Driver/` if a scenario needs a new step. |
| **C · Shaders and the offline gate** | `mod/Shaders/EarthStreamHeight.glsl`, `mod/Shaders/EarthStreamOceanMask.glsl`. `src/EarthStream/Shader/HeightPatch.cs`, `src/EarthStream/Shader/OceanFragPatch.cs` (both pure: BCL and `ShaderSplicer` only, no game types, no Harmony, because ShaderCheck links them). `tools/ShaderCheck/HeightSelfTest.cs`. | Everything under `tools/ShaderCheck/`: `SelfTest.cs` (one call to `HeightSelfTest.Run`), `ShaderCheck.csproj` (sole owner: two link lines, for `HeightPatch.cs` and `OceanFragPatch.cs`), and `GameShaderCompiler.cs`, `GameAssemblies.cs`, `Program.cs` if the new checks need them. |
| **D · Baker** | In `tools/baker/`: the files of 3.5, plus `config/layers_h1.toml`. Data: `D:/KSAData/pyramid_h1/`, `D:/KSAData/work/`. | Everything else under `tools/baker/` (the sea-fill change in `esbaker/water.py` and `layers.py`, `README.md`, tests). `tools/clutter/config/`. `tools/buildings/exclusions.json` (M3). `tools/viewer/` (height preview). |
| **E · KSAStarship** | The other repo, section 7. | Nothing in this repo. |

### 10.3 Interfaces between packages

Names and signatures below are frozen. Bodies, private members and anything not listed are the owner's business.

**A provides** (`namespace EarthStream.Core.Heights`, all public):

```csharp
static class HeightCodec {                       // 3.2
    const double StepM = 0.005;  const int ZeroCode = 2_200_000, MaxCode = 4_194_303, MaxCoverage = 1023;
    static uint Encode(double heightM, double coverage);
    static float DecodeHeight(uint code);        // metres
    static float DecodeCoverage(uint code);      // 0..1
}
static class HeightSampling {                    // the one bilinear; 1.6 step 5
    // x, y: texel coordinates in the 256 x 256 page, gutter included (texel centres at +0.5)
    static void Bilinear(ReadOnlySpan<byte> pageRgba, double x, double y, out float heightM, out float coverage);
}
static class ClipmapLayout {                     // 1.4
    const int AtlasWidth = 4096, AtlasHeight = 3072, TileSize = 1024, MinLevel = 5, MaxLevel = 15, HeaderTile = 11;
    const int Seed = 0x45534831;                 // the entry's Seed; its bytes 45 53 48 31 are the header magic
    static (int X, int Y) TileOrigin(int tile);
    static void WriteHeader(Span<byte> headerRowRgba, ClipmapHeader header);   // 4096 bytes: tile 11, row 0
}
sealed class ClipmapHeader {                     // plain data, the fields of 1.4
    bool Armed, DebugTint;  int MinLevel, MaxLevel, WindowFace, OceanMaxLevel;
    float LevelBias, SagK, SagCapM, OceanD0M, OceanD1M;
    (int OriginX, int OriginY, bool Valid)[] Levels;     // 11 entries, L5..L15
}
sealed class HeightLayerSet { static HeightLayerSet Open(IEnumerable<PackLayer> heightLayers); }   // throws InvalidDataException
sealed class HeightPageStore : IDisposable {     // 2.2
    HeightPageStore(HeightLayerSet layers);
    void LoadPinned();                           // throws if any pinned page fails
    void Prewarm(Vec3d dirCcf, double radiusM);  // queues; returns at once
    // counters for the debug window: SyncLoads, WorstSyncLoadMs, CachedPages, ComposerPages, Failures
}
sealed class HeightField {                       // 2.1, 2.2; B holds the one instance in HeightRuntime
    HeightField(HeightLayerSet layers, HeightPageStore store);
    bool Active { get; set; }                    // B sets it once, in the arming frame
    bool TrySample(Vec3d dirCcf, out float heightM, out float coverage);
    int FinestLevelAt(Vec3d dirCcf);             // for the debug window
}
static class ClipmapWindows {                    // 4.1; pure
    static ClipmapPlan Plan(HeightLayerSet layers, int cameraFace, double cameraU, double cameraV, ClipmapPlan? previous);
}
sealed class ClipmapPlan {                       // window face; per level: origin, Anchored, NeedsCompose; Jump
    int WindowFace;  bool Jump;
    (int OriginX, int OriginY, bool Anchored, bool NeedsCompose)[] Levels;
}
sealed class ClipmapComposer {                   // 4.2
    ClipmapComposer(HeightLayerSet layers, HeightPageStore store);
    // dstRgba is 1024 x 1024 x 4. False: no coverage in the window (do not upload; clear the valid bit).
    bool ComposeTile(int level, int face, int originX, int originY, Span<byte> dstRgba, bool pinnedOnly);
}
static class DryLandRule {                       // 5.5
    const double FullCoverage = 0.999, DryMarginM = 0.10;
    static bool IsDryLand(bool sampled, float coverage, float heightM, double oceanLevelM);
    static bool ShouldZeroOcean(bool dryLand, bool floating);    // dryLand && !floating
}
```

In `BasePlacement` (`BuildingPlacement.cs`) A adds, without breaking today's callers: `Compute(ReadOnlySpan<double> heights, double plinthM, double minBaseM = MinBaseM)`; `const double MinBaseHeightsM = 0.10`; `static bool LandmarkReadyAnyDatum(double height)` (finite and not 0). B passes them when heights are armed (section 6).

**C provides** (`namespace EarthStream.Shader`, pure):

```csharp
static class HeightPatch {
    const string LibraryRelativePath = "Shaders/EarthStreamHeight.glsl";
    const string ShaderId = "ProceduralModifiers";
    static SpliceResult Build(string stockSource, string library);      // anchors A and B of 1.5
    static string ProbeSource(string macro);                             // the five-line probe of 1.5
    static readonly string[] VariantMacros;   // TERRAIN, GROUND_CLUTTER, GROUND_CLUTTER_COLLISIONS, PLANET_HEIGHT_BAKER, SPARSE_TEXTURES_SET, MAP
}
static class OceanFragPatch {
    const string LibraryRelativePath = "Shaders/EarthStreamOceanMask.glsl";
    const string ShaderId = "OceanFrag";
    static SpliceResult Build(string stockSource, string library);      // anchors O-A and O-B of 5.4
}
```

- Every `ESH_*` define in C's GLSL has its value from A's constants (`ClipmapLayout`, `HeightCodec`); ShaderCheck asserts they are equal. C never copies a number that A owns without that assert.
- C's hook-target reflection checks are written from the tables in 1.2, 5.4 and 5.5 of this document, not from B's code. If B finds a target must change, B reports it; the document and C's check change first.

**B provides** nothing that A, C or D compile against. `OceanShaderSwap.Install(Harmony, string library)` and `Restore()` are B's own, shaped like `PlanetShaderSwap`; B calls `OceanFragPatch.Build` inside it and installs it from `EarthStreamMod.cs` when `heightsOceanMask` is on.
- [V] ShaderCheck links `Config/EarthStreamConfig.cs` and `Streaming/LayerCatalog.cs` (`ShaderCheck.csproj`). B keeps `EarthStreamConfig.cs` free of game types and of anything outside the BCL, Tomlet, Core and the files ShaderCheck already links, or ShaderCheck stops compiling.

**D provides** data, not code: the layer at `D:/KSAData/pyramid_h1/starbase_heights/` in the format of 3.1-3.2. D's codec twin is tied to A's by the golden vectors of 3.2 only; neither reads the other's source. D does not edit `docs/format.md`; sections 3.1-3.4 here are D's contract and A writes them into format.md.

### 10.4 Dependencies

| Package | Needs | From | If it is not there yet |
|---|---|---|---|
| A | nothing | | |
| B | the types of 10.3 | A | Write against 10.3; build when A's files exist. |
| B | `HeightPatch`, `OceanFragPatch` | C | Same. |
| B | the GLSL library files at run time | C | Read from `mod/Shaders/` at install; a missing file means that swap or splice fails soft (section 8). |
| C | `ClipmapLayout`, `HeightCodec`, `HeightSampling`, `ClipmapComposer` for the fp32 replay and the constant asserts | A | The compile and splice checks do not need A; the replay and the asserts wait for A's files. |
| C | real pages for the second fp32 replay | D | Prints SKIP; the lead re-runs ShaderCheck after the bake. |
| C | the hook list | this document | |
| D | the codec, layer.json keys, coverage and carve rules | this document (3.1-3.4) | |
| D | `Earth_Height.ktx2`, `Earth_Biome_Control.ktx2` (read only) | the game install | |
| E | Pad A's levelled height, 2.90 m | D's flatten polygon (3.3) | |

### 10.5 Config keys

`[EarthStream]` in `mod/mod.toml`, all off in safe mode (B owns the file and `EarthStreamConfig.cs`): `heights` (default false until M1 passes), `heightsPyramid`, `heightsOceanMask`, `heightsOceanContactFix`, `heightsOceanQueryFix`, `heightsUnderwaterFix`, `heightsSagK`, `heightsSagCapM`, `heightsOceanMaskDepthM = [0.15, 0.8]`, `heightsLevelBias` (default -0.5, 1.6 step 3), `heightsDebugTint`, `heightsDebugMarkers` (default false; M1).

## 11. Risks and how each is tested

| # | Risk | Status | Test |
|---|---|---|---|
| 1 | A `ModifierReference` subclass added in code behaves like an XML one (LUT row, buffer sizing, debug UI) | [I] from 246266-246440, 260236-260296 | ShaderCheck reflection; M1 |
| 2 | The view written into `ModifierTexturesImageViews[slot]` in the constructor prefix is what binding 13 holds, also after a rebuild | [I] from 189915-189939 | M1: real ground is drawn or it is not |
| 3 | `texelFetch` on an RGBA8 view through `sampler2D(texture2D, sampler)` returns exact bytes | [I], standard GLSL | ShaderCheck compile; fp32 replay; M1 |
| 4 | The image must be `ShaderReadOnlyOptimal` for binding 13 and the bindless set while also a per-frame copy target. A missed barrier may corrupt on some drivers. | [I] | Code review; a validation-layer run if available |
| 5 | The probe (`#error`) does not raise `ShaderException` | [I] | ShaderCheck. Fallback: splice every variant |
| 6 | Biome-control sum is zero somewhere in a future region, which skips our entry on GPU and CPU alike | [R] not at Starbase | M0 scan, per layer, in the baker's validation |
| 7 | `XmlSerializer` does not know the subclass | [V] no serialise call on the modifier list found; the debug UI only draws it (191143-191152) | M1: open the Procedural Modifiers UI once, changing nothing. Then switch one textured stock modifier off and on: our ground must not move and the drift counter must show it (risk 26) |
| 8 | Another mod adds textured modifiers to Earth; a 17th texture throws in the game | [V] no bounds check (260270-260281) | G1 counts first and stays stock if full |
| 9 | Something caches stock heights before arming | [V] the per-vehicle `TerrainRadiusCache` can, for a vehicle created before arming (2.4). [I] nothing else | Count of vehicles inside coverage at arming; `Evaluate` counts at load and at arming; `Invalidate()` |
| 10 | Sync page load hitches a physics thread | [I] 1-3 ms | Counter and worst time in the debug window, M1 |
| 11 | O1: Harmony on a struct instance method with an `in` parameter; inlining | [I]. [V] no `AggressiveInlining` on the method; `KSA.dll` is IL-only; only the 156985 call site matters (5.5) | Reflection check offline (flag, IL-only); Situation in `heights-drop`. Fallback: `EndStepFrame` postfix |
| 12 | Mesh ring extents are good to about 2x; the ocean sag figures are unchecked | [R] rings; [I] sag | M0 recomputes both from the mesh XML (4.1, 5.3); debug tint by level (M1); calibration (M2) |
| 13 | Whole-tile uploads cost frame time in fast low flight | [I] 12 MiB/s | Frame-time graph in a `prefetch-entry-chase` run, M2 |
| 14 | Coast wobble: from 1-12 km altitude the mesh has 94 m vertices, above 12 km 250 m | [R] | Judge in M2. The fix (water shading in `Planet.frag`) is out of step 1 |
| 15 | Vertices on another cube face than the window face use fp32 uv (0.5 m) | [V] by design | Not at Starbase (2,000 km from an edge). Unit test for the path |
| 16 | Second viewport or far vessel gets coarse or stock GPU heights | accepted | Debug line shows GPU against CPU level |
| 17 | Invented depths; hydro-flat test misclasses a pond; tide-stage conflicts | [R] | Baker previews; M1 screenshots |
| 18 | Layer size on disk is an estimate | [I] | Measured at M0 |
| 19 | The 12,800 t launch site resting on the 2 m terrain grid may jitter | [R] untested | M3 |
| 20 | One repo merged without the other: invisible slab plate, or the site on stock grass | certain | Warning in the log; merge both together |
| 21 | A game update moves an anchor or a hook target | certain, some day | ShaderCheck offline first; then never arm, stock everywhere |
| 22 | Imagery with the sea kept, but heights failed to arm | [I] | `VtRuntime` falls back to `pyramid` (5.6) |
| 23 | O1 zeroing `OceanRadius` sends a Floating craft to the planet centre through `UpdateFlotationRadius` | [V] 161043-161052; closed by the Floating exception (5.5) | `DryLandRule` unit test (M0); save-load case (M2) |
| 24 | A step in the CPU answer where fine pages end | [I] small after 3.3's rule | Core border test; the bake's residual report (M0) |
| 25 | The 2.22 m mesh under-samples L15 and shimmers; or L14 looks too soft | [V] the arithmetic (1.6 step 3); the look is unknown | M1 run 1, and run 3 with bias 0 |
| 26 | Slot drift: the debug UI or the beach toggle re-runs `ToRenderData` with another texture index | [V] 190555-190576; handled by the recorded slot (1.3) | Risk 7's M1 step |
| 27 | A system-template vehicle at a surface location builds the modifier render data before `Universe.SetupRenderData` | [V] 280714-280716; closed by hooking `SetupModifierRenderData` itself (G1) | Reflection check of the G1 target (M0); armed state in M1 |
| 28 | Our ocean mask asserts sea over land in the blend ring | [I]; gated on coverage near 1 (5.4) | `heights-coast` (M2) |
| 29 | Stock false land beyond the 10 km full-coverage zone | [R] none; now enforced by the coverage rule and listed by the bake (3.3, 3.5) | Bake validation (M0) |

## 12. Data to download, and what Oliver must do

**Needed for M0-M3: nothing.** All land sources are on disk [R]. No request goes to overpass-api.de or rockyweb.usgs.gov.

**For M4, only with your yes:** NOAA CUDEM topo-bathy (US Government work, NAVD88, NAD83, float32). Base `https://noaa-nos-coastal-lidar-pds.s3.amazonaws.com/dem/`. Sizes [R] from the S3 listing. Note the capital X.

| File | Bytes |
|---|---|
| `NCEI_ninth_Topobathy_2014_8483/TX/ncei19_n26X00_w097X25_2020v1.tif` (contains the pad) | 102,968,780 |
| `NCEI_ninth_Topobathy_2014_8483/TX/ncei19_n26X25_w097X25_2020v1.tif` | 112,315,125 |
| `NCEI_ninth_Topobathy_2014_8483/TX/ncei19_n26X00_w097X50_2020v1.tif` | 154,424,592 |
| `NCEI_ninth_Topobathy_2014_8483/TX/ncei19_n26X25_w097X50_2020v1.tif` | 153,907,934 |
| `NCEI_third_Topobathy_2014_8580/TX/ncei13_n26X00_w097X00_2020v1.tif` | 6,337,347 |
| `NCEI_third_Topobathy_2014_8580/TX/ncei13_n26X25_w097X00_2020v1.tif` | 6,475,754 |

Total 536,429,532 bytes. The first two (215 MB) cover the pad area. [I] Tile names give the north-west corner. Unknown until opened: the nodata value, and whether Mexico has data.

**By hand, or yours to decide**

| # | Item | Default if you say nothing |
|---|---|---|
| 1 | Yes or no to each deploy and each game run (M1-M4) | Nothing runs |
| 2 | The CUDEM download (215 MB or 536 MB) | Invented depths stay |
| 3 | Tidal flats: dry land (follows from H5) or shallow water | Dry |
| 4 | The Pad A flatten outline and its 2.90 m level, on a preview | The baker's contour proposal |
| 5 | Where the wave-off apron and the four masts stand on the real pad | KSAStarship package proposes from the imagery |
| 6 | Whether KSAStarship without EarthStream is still supported at Starbase (it would stand on stock grass at 65 m with no pad) | Not supported |
| 7 | Lagoons from orbit: dark ocean with glint, or photo colour (`heightsOceanMaskDepthM`) | Dark ocean; judged in M2 |
| 8 | Flatten polygons for Pad B and the Gigabay (built after the lidar) | Not in step 1 |
| 9 | Recover any craft at Starbase OLM A before the first run on a real save | n/a |

## 13. Review of 13 Dec 2026: what changed

An adversarial review read this design against the source before any code was written. Every finding was re-checked in the source and folded in. Nothing was rejected outright; three were taken in a different form than proposed, marked (*).

| Finding | Change | Where |
|---|---|---|
| **Blocker.** O1 zeroing `OceanRadius` teleports a Floating craft to the planet centre through `UpdateFlotationRadius` | Confirmed. O1 does nothing when `props.Situation == Situation.Floating`. Pure rule `DryLandRule.ShouldZeroOcean` in Core with a unit test. M2 gains a save-load case. | 5.5, 9 (M0, M2), 10.3, risk 23 |
| G1 can run too late: a template vehicle at a surface location builds the modifier render data first | G1 moved from `Universe.SetupRenderData` to `CelestialTerrain.SetupModifierRenderData`, the one place the data is built | 1.1, 1.2, risk 27 |
| Baker pipelines are built eagerly, with a `SPARSE_TEXTURES_SET` variant: six Decal variants, not five | Six variants listed with their build sites; the two baker ones are required for arming when ground clutter is on; MAP confirmed lazy; the probe names `SPARSE_TEXTURES_SET` | 1.1, 1.5, 9 (M0) |
| `ApplyModifierChanges` re-assigns texture indices without rewriting binding 13 | The slot is recorded once at the first `ToRenderData` and returned ever after. (*) Drift before arming means never arm; after arming it is logged, not disarmed (H11), because the recorded slot is still where the atlas is bound | 1.1, 1.3, 2.4, 8, risks 7 and 26 |
| Smooth factor 0 makes `smoothstep` undefined on the unspliced path | `FloatParam10 = 0.5` | 1.3 |
| Two wrong citations | `Ocean.frag:203-204` and `OceanFunctions.glsl:146` for the opaque forcing; `LayerCatalog.cs:66, 77` | 5.4, 3.1 |
| The ocean mask can assert sea over land in the blend ring | "Ocean" only where coverage is nearly 1; "land" keeps the full weight | 5.4, risk 28 |
| The L5 window follows the camera, so the coast switches from orbit | Levels whose coverage box fits (L5-L7 at Starbase) are anchored on the region and never move; the window face follows the coverage when the camera is elsewhere | 4.1, 4.2, 2.3, 2.4, 5.4 |
| The ring table ignores the mesh's rotation and the texel's shape | Three corrections stated; ShaderCheck's recomputed table includes them | 4.1 |
| `ceil` picks L15 for the 2.22 m mesh, below Nyquist | Default level bias -0.5: the mesh reads L14, clutter and collisions still L15. M1 compares | 1.6 step 3, H2, 9 (M1), 10.5, risk 25 |
| "Never lock or allocate" contradicts the miss path; lost inserts; the composer can evict physics pages | The real rule per hit and per miss; one writer lock for table changes; a separate 64-page composer cache | 2.1, 2.2, 4.2, 4.3 |
| `TerrainRadiusCache` survives `Invalidate()` | Stated as a condition of G6, counted and logged at arming. (*) Not cleared: it is a private field of a struct held per vehicle. O1 no longer reads `TerrainRadius`, so the ocean decision cannot be stale | 2.3, 2.4, 5.5, 8, risk 9 |
| A step in the CPU answer where fine pages end | Fine pages reach one page past the feather, so the border lies in the coarse source alone; Core test and a bake report | 2.3, 3.3, 3.5, 9 (M0), risk 24 |
| GPU against CPU is only judged by eye | `Celestial.DebugDrawTerrainHeight` markers behind `heightsDebugMarkers`; screenshots in M1 and the M4 drills | 9 (M1, M4), 10.5 |
| Package dependencies and shared files not stated | Section 10 rewritten: one owner per file, interfaces, dependencies, who builds what. `OceanShaderSwap.cs` moved from C to B | 10 |
| Clutter altitude is fixed at the level present when a cell generates | "Centimetres" corrected to up to about 1 m on dune faces; an M1 look | 6, 9 (M1) |
| Coverage must be deterministic | Rule and tests | 3.2, 3.5, 9 (M0) |
| O1 must not be inlined; confirm it fires from both call sites | (*) An offline run cannot show a postfix firing. Instead: the second call site (161048) is only reached while Floating, where O1 is now a no-op, so only one site matters; `KSA.dll` was checked to be IL-only (no pre-inlined code); ShaderCheck checks the inlining flag by reflection; M1's Situation check is the proof | 5.5, 9 (M0), risk 11 |
| The far-water sag figures are unchecked | Marked [I]; the spacing they imply is stated (2-14 km, implausible); M0 computes them from `OceanMeshes.xml` | 5.3, 9 (M0), risk 12 |
| Stock false land beyond 10 km offshore is only [R] | Coverage stays 1 over stock land (base map above -1 m); the bake lists any that remains | 3.3, 3.5, risk 29 |
| Datum epoch | Note: do not tune the offset to a newer epoch | 3.3 |
| The colour reprojection cannot carry heights | Own float32 function with negative-height tests | 3.5, 9 (M0) |

Still not verified by anyone, and marked so in place: that a mod call to `DebugDrawTerrainHeight` draws (9, M1); what the solver does with a woken craft inside the ground (5.5); that arming precedes every grounded vehicle in a normal session (2.4); the ocean-mesh sag (5.3); that the stock base height map without modifiers is a good enough stand-in for stock land (3.3).
