# Addendum: night side, city lights and the PlanetFrag override (KSA 2026.12.7.6067)

Status labels: **V** means verified against source or files; **I** means inferred.

## 1. What KSA does on the night side today

- **No surface night or emissive term anywhere (V).**
  - The final colour is sun + environment + punctual only: `Content\Core\Shaders\Planet\Planet.frag:368` `finalColor = lightColor*selfShadowFactor*combinedShadowFactor + environmentLighting*ao + punctualLighting`, then `:417` `outColor`.
  - UboPlanet (`Shaders\Common\Planet.glsl:43-94`) has colour, normal, biome, scattering, surge and ring IDs. It has no night or emissive ID and no spare field; `debugMode` is the only unused one.
  - CelestialTemplate XML (`KSAsource.cs:13890-13950`) has no night element. `<City>` is only a location marker (`CityReference : LocationReference`, `KSAsource.cs:13711`; `Astronomicals.xml:2282-2300`).
  - No night texture ships in `Content\Core\Textures`. The `*_Emissive.ktx2` files are part and IVA atlases.
- **How the night side is built in Planet.frag (V).**
  - The sun term goes to zero through `selfShadowFactor` (:293), the shadow prepass (:298-302) and `transmittanceToSun` (:315-318).
  - Ambient is `selfShadowFactor * GetAmbient(...) * sunColor` (:321-331), so it is about 0 at night.
  - Punctual lights are added outside every shadow term (:365-366). Ring shadow multiplies only the combined shadow and the environment term (:359-360).
- **Atmosphere and clouds are composited after Planet.frag (V).**
  - The compose is `mainImage.rgb * transmittance + inscatter` (`TransparenciesMsaa\TransparencyMsaaCompose.glsl:22-25`). It is called from `Atmosphere.comp:613`, `Clouds\2DCloud.comp:369` and `UpscaleCloud.comp:246`.
  - So anything added at :368 is dimmed by air and cloud without extra work. This is V for the non-MSAA branch and I for MSAA.
  - The HDR target is `r11f_g11f_b10f`.
- **Exposure is fixed (V).**
  - `PbrExposure = 1f` (`KSAsource.cs:168711`) and `TonemapExposure = 1.25` is a user setting (`:67996-67997`). There is no auto-exposure or eye adaptation.
  - Bloom has three paths:
    - `_blurThreshold = 5` (`:179382`, `:185767`).
    - OverallBloomRenderer (`:186262-186285`): a 0.1 threshold-free blur mix with the original scaled by 0.85, which redistributes energy rather than purely adding.
    - A threshold pass at luminance 3, tunable in ImGui.
  - Scale reference: part emissive tops out at about 1.6 linear (`Mesh\MeshIndirect.frag:279-294`, `Lighting.glsl:13` `EMISSIVE_MULTIPLIER 1.25`).
- **The only stock night glow is aurora and airglow (V).** It is atmospheric inscatter: `Atmosphere.comp:80-110,611` and `Aurora.glsl:25-26,83-85`. Its night ramp is `smoothstep(0.05, -0.25, cosSunZenith)`.
- **DistantSphere (V).**
  - `inEmissive` is a push constant from `SpriteSphereBlend(pixelDiameter)` (`KSAsource.cs:183846,183858,234922-234926`), not an XML field.
  - It is multiplicative: `color + color*inEmissive` (`DistantSphere.frag:156-157`). A distant Earth's night side is therefore always black.
  - Every body that is not `GetEffectiveNearbyCelestial()` and is over 2 px is drawn as a DistantSphere (`KSAsource.cs:235006-235031`). Earth seen from the Moon or deep space never goes through Planet.frag. The exact SOI hand-off is I.
- **Punctual lights (V).**
  - Terrain uses only the forward list (`Planet.frag:19-21`): 8 lights in the main viewport, ranked by `Intensity*Range²/dist²` (`KSAsource.cs:341284-341329`).
  - Ranking only covers the **first 256 lights submitted** per viewport (`CreateLightInstance`, `:341245-341269`), so submission order matters.
  - Terrain response is diffuse-only and unshadowed (`PunctualLighting.glsl:51-80`).
  - Meshes get the clustered path: 1024 lights, shadow slots 4/9/16/25 with a cap of 64.
- **StaticObject.frag (V).** It declares `emissiveTextureIndex` (:51) but never uses it, so generated buildings cannot glow without a shader patch.

## 2. The city-lights mod: it was not removed

- **GEE - General Earth Enhancements by KarloDerEchte (V).**
  - Repo: https://github.com/KarloDerEchte/KSA-GEE-General-Earth-Enhancements. It is not archived, is GPL-3.0 (NOTICE.md has a linking exception for KSA, StarMap and Harmony), was created 2026-11-02 and last pushed 2026-11-09.
  - It has 8 releases up to **v0.3.0** (`GEE-0.3.0.zip`, 54.7 MB). One research pass wrongly said it had no releases.
  - Forum thread #1527 is live. The content index listing is `C:\Users\Oliver\Code\content-index\listings\GEE.toml`. `index-status.toml` delists only SillyFighterIII, PodRacer and MacOSMoltenPatcher.
  - It was never on SpaceDock. It is not in your mods folder, not in `manifest.toml`, and leaves no trace in your logs. That is probably why it seems "gone".
- **Does it still work on 6067? (I, likely yes.)**
  - Both of its Planet.frag anchors are still present exactly once: `:82` `#include "../Common/RingShadows.glsl"` and `:263` `vec3 surfaceColor = blendedDiffuse.xyz;`.
  - The APIs it uses still exist: `ShaderModuleUtils.FromFile`, `BindlessTextureLibrary.AddTexture/SetTexture`, `StaticObjectRenderer.WriteCommandsBlended` (`KSAsource.cs:172376`), `LightSystem.CreateLightInstance` and `Light.CreatePointLight`.
  - It has not been run on this build.
- **How GEE draws lights (V, source read through the GitHub API).**
  - It does not use a night texture or a terrain emissive term.
  - `RegionalLights.cs` builds lights from OpenFreeMap vector tiles at z8 (regional) and z4 (global night side):
    - Gaussian place cores with radius `clamp(30*exp(-rank/8),2,20)` km.
    - A 450 m grid over landuse.
    - Road strings every 300/400 m.
    - Spacing is ×2^(8-z), so z4 uses 16x wider spacing.
    - It fetches night-side tiles only, with a sun margin.
  - `GlowTechnique/GlowRenderer.cs` draws instanced additive sprites with `DepthTestNoWrite`. The minimum radius is 1.5 px, smaller sprites are dimmed to keep energy, they are thinned with distance, and the cap is 400k sprites. They are drawn in a postfix on `StaticObjectRenderer.WriteCommandsBlended`, before Atmosphere.comp, so they get air and cloud attenuation.
  - `NightLights.cs:39-40` uses the night ramp `smoothstep(clamp((0.03 - sinElev)/0.12))`, and `:84` adds near-camera point lights.
- **GEE overlaps EarthStream heavily (V).**
  - It hooks `RenderCore.ShaderModuleUtils.FromFile` (in `Planet.Render.Core.dll`). Its transpiler replaces `File.ReadAllBytes` (`ShaderPatch.cs:35-86`) and text-patches Planet.frag, Ocean.frag, composite.frag (colour grade), StaticObject.vert/.frag, GroundClutter and the TerrainMesh compute shaders.
  - `GroundTint.cs` reserves 2 bindless slots at compile time (:80-81, then SetTexture at :238-239):
    - a Sentinel-2 s2cloudless texture array, 256 px, 512 layers, RGBA8;
    - a 16x161 RGBA32F page table with magic 12345 and a radius check;
    - fixed lookups, no loops (the comment says loops took minutes to compile).
  - It keeps the game's luminance and takes only hue and contrast from the photo.
  - It also places the Starbase towers and tank farm.
- **Other mods (V from READMEs).**
  - Rhen's Moonlight (MIT) adds a 3x "night eyes" exposure boost, which would amplify any night emissive.
  - Real Atmospheres patches atmosphere shaders.
  - KSA Live Clouds swaps Earth's cloud maps at runtime.
  - Rhen's Earth Coast Fix lowers the height reference by 10 m; stock coasts sit 1-4 km offshore.
  - Andoya and Rhenium launch facilities have site-only lamps.
  - No other city-lights mod turned up on SpaceDock, Ahwoo Mod Releases pp. 1-6, the content index and its git history, GitHub or the web. Discord was not checked.

## 3. Recommended EarthStream night-lights layer

**Shader, in EarthStream's Planet.frag text patch**
- Compute `nightLights` after `:366` and add it into `finalColor` at `:368`.
- Keep it outside `lightColor`, `ao` and the ring multiply. Multiply by `global.camera.pbrExposure` so a future exposure change carries through.
- Do **not** apply atmosphere or cloud transmittance yourself; the compose passes already do it.
- Night factor: `sunSine = dot(normalize(inWorldPosition.xyz - global.lighting.planetPosition.xyz), directionToSun)`. Compute it yourself, because `zenithDirection` only exists inside the `useAtmosphereLighting` branch. Then `night = smoothstep(0.05, -0.10, sunSine)`, roughly +3° to -6°, close to GEE's +1.7° to -5.2°.
- Radiance:
  - Decode `L = L0*(exp2(v*K)-1)` from the night pages.
  - Add a halo from the same layer at about lod+3, weighted by texel-to-pixel size.
  - Apply a user `nightGain` and tint.
  - Targets: about 0.02-0.3 linear for urban areas and up to about 1-1.5 for cores and pads. Stay under 3 to avoid threshold bloom, and check after bloom because the global bloom redistributes energy.
- Gate the term to land. The ocean draws over coastal lights (`Planet.frag:94-97`, Ocean.frag), so offshore lights would need an Ocean.frag hook, which is also patched by GEE.
- Close-range sparkle: a world-anchored hash on 20-25 m cells, only when a texel is under about 50 m.
- Starbase: fade out the baked pad-light footprint within 1-2 km of the camera, where the real forward lights from KSAStarship's `src\KSAStarbase\Lights\PadLightFeature.cs:121-124` take over.
  - Those lights are 4 lamps: intensity 9000, range 320 m, 25 m up, cone 40/66°. They reach full-sun level at about 32 m.
  - Give the pad its own gain, or it will look about 100x brighter than VIIRS-calibrated cities.
- Hero lights only through punctual lights, coordinated with PadLightFeature rather than a second submitter. The 8-slot terrain budget and the first-256 cutoff mean mass-submitting lights would starve engine and pad lights.
- Buildings need a StaticObject.frag emissive patch, or sprites.
- Distant Earth is low priority. It would need a DistantSphere.frag patch with a new additive term and a baked handle to a small 6×1024² BC4 night cubemap (about 4 MB).

**Streaming**
- Use a separate BC4 page pool (one texture array behind one bindless handle; the library capacity is 1024 slots, `KSAsource.cs:168141`) and its own page table.
- Use the same tile IDs and quadtree as the imagery, but cap the depth at about 500 m globally. Go finer only for Starbase and synthesised regions.
- Leave all-zero pages out of the data; the page table marks them as constant black.
- Keep a 4 km (39 MB) or 2 km (156 MB) global base level always resident, for orbit views and terminator sweeps under time warp.
- Request pages only where `night > 0`. Prefetch on the predicted ground track when sun elevation at the tile will be below +6°.
- Fade new pages in over about 0.3 s, and blend between LODs the same way as the imagery.
- Bake the handles into the shader, GEE-style, then `SetTexture` once the first upload has been submitted.

**Data (offline tool writing to D:\KSAData)**

| Source | Use | Licence | Size / access |
|---|---|---|---|
| NASA Black Marble **VNP46A4** v2 (yearly, 15″, HDF5; 2012-**2025** available), layer NearNadir/AllAngle `_Composite_Snow_Free` | Ship: global radiance in nW/cm²/sr | Open, no restriction; cite DOI 10.5067/VIIRS/VNP46A4.002 | 540 tiles/yr, 69-219 MB each, 52.9 GB/yr. Earthdata token needed. Download lit land tiles and one layer only. Layer name not confirmed (user guide returned 403) |
| EOG VNL v2.2 annual `average_masked` (15″ GeoTIFF) | Alternative: single file, background noise already removed | "Many ... CC BY 4.0" (product page); confirm from the readme. GEE catalog says public domain | Free account needed. Size not published |
| NASA GIBS `VIIRS_Night_Lights` 2016, `500m` TMS L7 (160×80 tiles of 512 px, about 488 m/px) | Prototype only, no login. URL: `https://gibs.earthdata.nasa.gov/wmts/epsg4326/best/VIIRS_Night_Lights/default/2016-01-01/500m/{z}/{row}/{col}.png` | NASA open | About 92 KB per tile. 8-bit tone-mapped. **Starbase reads 0** in the 2016 data |
| GHSL GHS-BUILT-S R2023A 10 m | Close-range downscaling mask | CC BY 4.0 (I) | Large tiles |
| OSM roads, buildings, landuse | Street structure, weighted by class | ODbL: rendered raster = Produced Work, credit "© OpenStreetMap contributors" (I) | — |
| EarthStream building footprints plus a pad bake from KSAStarbaseLights.toml | Starbase at 1-2 m | Own | 8×6 km at 2 m: about 6 MB (8 MB with mips) |

- Encoding:
  - Build mips in **linear** radiance (box filter, energy-preserving).
  - Store `v = log2(1+L/L0)/log2(1+Lmax/L0)` with L0 ≈ 0.5 and Lmax ≈ 1000, as BC4 UNORM.
  - Downscale dasymetrically: scale the fine pattern in each 500 m cell to the VIIRS value, so close views add detail without changing what orbit sees.
  - Calibrate Starbase against VNP46A4 2025 around 25.99N 97.16W.
- BC4 sizes (arithmetic V; lit-page fraction I):

  | Coverage | Base | With mips |
  |---|---|---|
  | 500 m global | 1.87 GB | 2.49 GB |
  | 500 m, 75N-65S | 1.45 GB | 1.94 GB |
  | 500 m, unlit pages dropped (20-30% lit, estimate) | ~0.5-0.75 GB | — |
  | 1 km | 0.47 GB | 0.62 GB |
  | 2 km | 117 MB | 156 MB |
  | 4 km | 29 MB | 39 MB |

  - A 260² BC4 page is about 34 KB, so a 1024-page pool is about 34 MB.
  - Adding colour (BC5) doubles all sizes.

## 4. Can XPathPatch override the PlanetFrag shader entry?

- **Not the installed copy (V).**
  - KittenExtensionsContinued/XPathPatch v0.5.3 is a Harmony mod. Its transpilers target `Mod.LoadAssetBundles/LoadPlanetMeshes/LoadSystems/PrepareSystems` and `XmlLoader`, and none of these exist in 6067. It is also `enabled = false` in `Documents\My Games\Kitten Space Agency\manifest.toml:21-23`.
  - Had it worked, the syntax would have been `<Patch><Merge Path="//Shader[@Id='PlanetFrag']"><Shader Path="..."/></Merge></Patch>`.
  - Unresolved conflict: ShaderExtensions v1.2.1 (SpaceDock 4164) lists 6067 and requires KXC. That suggests a newer KXC release may exist (I, unchecked). Even then it is Harmony-based and adds a dependency.
- **Native, non-Harmony alternative exists (V).** Add `<Shader Id="PlanetFrag" Modify="Patch|Replace" Path="..."/>` in the mod's assets (`ContentPrePass.IndexRow`, `KSAsource.cs:35511-35599`). It has two drawbacks:
  - The patched row keeps **Core** as its mod (`:35629-35642`, `:34688-34690`), so `Path` resolves against `Content\Core` (`Mod.GetPath`, `:107050-107053`). You would need a `..\` path or an absolute path.
  - `#include` resolves relative to the requesting file (shaderc callback, `Path.Combine`). A relocated Planet.frag must either copy its includes, which go stale on updates, or use absolute, machine-specific include paths.
  - If two mods patch the same row, the last one silently wins.
- **Recommended: a compile-time text patch (V that the hook works on 6067).**
  - Use a Harmony transpiler on `RenderCore.ShaderModuleUtils.FromFile(Device,string,out VkShaderStageFlags,CompileOptions?)`, which starts with `File.ReadAllBytes(filePath)`. Apply anchor edits and fall back to the stock bytes on any mismatch.
  - The file stays in Core, so includes keep working.
  - Limit: only top-level stage files can be patched. Includes are read natively by `ShaderC.Callbacks.Resolve`, so the code must go into Planet.frag's own text.

## 5. Risks and questions that could change the plan

**Risks**
- **GEE clash.** GEE uses the same hook and the same Planet.frag anchors (:82, :263), plus Ocean.frag, composite.frag (its colour grade changes how night radiance looks) and StaticObject.
  - Two stacked transpilers mean the second sees modified text, or finds no `ReadAllBytes`.
  - The satellite recolouring, Starbase towers and city lights all duplicate EarthStream's.
  - Mitigation: detect `GEE.dll` or the `// ---- GEE` marker (`GroundTint.cs:280`), chain after GEE, or refuse to load alongside it with a logged warning.
- **Licence.** GEE is GPL-3.0. Re-implement its ideas; do not copy its code or shader text unless EarthStream is GPL.
- **Fixed exposure.** A gain that looks right from orbit may look too bright at low altitude, so it may need to depend on altitude.
  - Rhen's Moonlight's 3x boost and Real Atmospheres change the look, so tune with them on and off.
  - If Ahwoo adds auto-exposure later, the calibration has to be redone.
- **Anchor drift.** Planet.frag has a `TEMP FIX` block (:100-119) and commented debug code, so anchors can break on updates. Fail soft.
- **Data quality.** VIIRS has about 750 m footprint blooming. GIBS and Earth-at-Night tiles are tone-mapped and clipped. Filtering in log space biases brightness, so build mips in linear space.
- **Forward-light starvation.** The 8-slot budget and the first-256 cutoff are shared with engine, exhaust and pad lights.
- **No lights over water** or **from the Moon** unless Ocean.frag and DistantSphere.frag are also patched.
- **Precomputed halo.** It is dimmed by compose transmittance only, so it can leak at thick cloud edges.

**Open questions for Oliver**
1. Should EarthStream coexist with GEE (detect and chain), replace it for Earth (refuse or warn when both are installed), or simply never be run alongside it?
2. What licence does EarthStream use? That decides whether only ideas can be reused or GEE code too.
3. Is the Harmony `FromFile` text patch acceptable (recommended), or must it be the native `Modify="Patch"` XML route with its path and include drawbacks?
4. Data: VNP46A4 2025 (Earthdata token, about 53 GB raw per year, trimmed to lit tiles) or EOG VNL v2.2 (account)? Prototype on GIBS 2016 first?
5. Should the night layer be a single channel plus a tint (BC4) or colour, sodium vs LED (BC5, 2x size)? Physically calibrated or artistically graded, and does the pad get its own gain?
6. Should eclipses and ring shadow switch lights on, or only the true terminator?
7. Does distant Earth seen from the Moon (DistantSphere patch plus cubemap) and offshore lighting (Ocean.frag) belong in v1?
8. GEE 0.3.0 runtime compatibility on 6067 is untested. Checking it needs a game launch, so it needs your explicit yes.

Key paths:
- `C:\Program Files\Ahwoo\Games\Kitten Space Agency\Content\Core\Shaders\Planet\Planet.frag`
- `C:\Program Files\Ahwoo\Games\Kitten Space Agency\Content\Core\Shaders\TransparenciesMsaa\TransparencyMsaaCompose.glsl`
- `C:\Program Files\Ahwoo\Games\Kitten Space Agency\Content\Core\Shaders\DistantSphere.frag`
- `C:\Users\Oliver\Code\KSAsource.cs`
- `C:\Users\Oliver\Code\content-index\listings\GEE.toml`
- `C:\Users\Oliver\Code\KSAStarship\src\KSAStarbase\Lights\PadLightFeature.cs`
- `C:\Users\Oliver\Documents\My Games\Kitten Space Agency\manifest.toml`
- `C:\Users\Oliver\Code\KSA-EarthStream` (README only, commit 7191981)
