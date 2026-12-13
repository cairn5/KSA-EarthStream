# EarthStream design: imagery blending quality (M4 polish)

This covers problems (a) hard edges and colour jumps between layers, (b) sea pixels on KSA land, and (d) softness at 50 m, from the in-game screenshots of 2026-12-13. Clutter (c) is in `05-clutter-design.md`. The stock pad (e) is game content and stays.

Tags: VERIFIED means checked against screenshots, baked pages, source or code. INFERRED means reasoned but not measured. Line numbers refer to the files as they are at commit 079d803.

Evidence used:
- `D:\KSAData\screens\20261213-035845-starbase-descent\` (100 km, 20 km, 5 km, 1500 m, 300 m and 50 m nadir at OLM-A).
- `D:\KSAData\screens\20261213-051202-gulf-overview\` (Houston 400 km nadir, Gulf oblique, Houston 50 km, Galveston Bay oblique).
- The baked pyramid `D:\KSAData\pyramid\*`, the raw sources' headers, and `mod\Shaders\EarthStream.glsl`.
- `src\EarthStream.Core\Packs\LayerStack.cs`, `src\EarthStream\Streaming\CoverageFillSource.cs` and `src\EarthStream.Core\Residency\PageSelector.cs`.
- `tools\baker\esbaker\engine.py` and `config\layers.toml`.
- Core `Planet.frag` (read only).

Scratch crops and the scripts behind the numbers are in `C:\Users\Oliver\AppData\Local\Temp\claude\s\942209554250\scratchpad\blend\`. They are not deliverables.

---

## 0. Decisions in one table

| # | Question | Decision |
|---|---|---|
| B1 | Where do soft edges come from? | **They are baked into page alpha.** Every alpha factor is a function of ground position (metres), evaluated per texel from lat/lon and prefiltered over the texel. The same point then gets the same alpha at every level and in every gutter. |
| B2 | How do layers composite? | **The same resolution class composites on the IO workers, as now (NOAA over NAIP). The base class (Landsat, L5..L10) composites under the detail class (aerials, L11+) in the shader, per texel.** This replaces the cross-class fill in `CoverageFillSource`. The shader then knows each contribution's resolution, so stock-detail suppression stops making bands. |
| B3 | Colour matching | **Bake time, two-scale.** The first scale is a global robust per-channel linear fit to the layer beneath, over co-located land texels. The second is a low-frequency local gain field toward the layer beneath, full strength at the layer's edge and tapering to the global fit inside. The chain is stock ← Landsat ← aerials, and NAIP is fitted to NOAA. The shader-side match stays an optional live knob, with its scale bug fixed. |
| B4 | Gulf layer vs stock | **A 25 km alpha feather at the Landsat footprint edge, plus a stock-colour gain field that tapers over 150 km.** The stock reference is `Earth_Diffuse.ktx2`, decoded offline through the game's own `Ktx.dll` and Pillow's BC7 decoder. |
| B5 | Water on KSA land | **Open sea goes to alpha 0 in every albedo layer, feathered over about 10 m at the waterline, so stock ground shows.** Landsat already does this. Inland water (lagoons, ponds, tidal flats) stays as imagery by default; one config switch cuts it too for an A/B test. The mask comes from each aerial's own NDWI (both have a NIR band), restricted to a checked-in sea polygon built from OSM `natural=coastline` and Copernicus GLO-30 heights ≤ 0.3 m connected to the Gulf. |
| B6 | 50 m softness | **Source-limited, not LOD.** L18 is drawn: the bake registers feature for feature with the screenshot. NOAA's 0.25 m pixels are about 5.4 screen pixels at 50 m. The fix is to make the magnification look better: Catmull-Rom magnification in the shader, and suppressing the stock biome normal, roughness and AO under imagery (that is the "sandpaper" grain). Bake-time sharpening is optional and off. |
| B7 | format.md | **The binary format does not change** (ESPK v1, rgba8-deflate, keys, gutters). Section 3 is reworded for alpha and water, and gains optional layer.json keys. Section 4 gains one sentence. The exact text is in §7. |

---

## 1. Diagnosis

### 1.1 (a) Hard rectangles and colour jumps

**The footprint edges are binary (VERIFIED).**
- Coverage alpha is the source's valid mask: 255 inside, 0 outside (`engine.composite`, engine.py:121-145). Only Landsat's coast and the NOAA cutouts have partial alpha.
- The rectangles in the 20 km and 5 km shots are the source tile extents:

  | Layer | Extent (UTM 14N) | Pixel |
  |---|---|---|
  | NOAA | 681000-687000 E, 2874000-2877000 N (two 3 km COGs) | 0.25 m |
  | NAIP | 681210-687966 E, 2869818-2877234 N | 0.6 m |

- So the visible regions are:
  - NAIP-only strips: 234 m north, 966 m east (all sea) and 4.2 km south of NOAA.
  - A NOAA-only strip 210 m wide in the west, directly over Landsat.

**NAIP does not match NOAA (VERIFIED visually; cause INFERRED).**
- NAIP is fitted to NOAA by a per-channel quantile mapping (engine.py:232-262). The fit uses L14 texels of the overlap, sea included.
- The NAIP-only south area (4.2 km of wind-tidal flats) comes out magenta-purple. The NAIP-only north strip does too (5 km shot, rows 218-245). NOAA next to it is grey-green.
- Per-channel quantile mapping shifts hue when the land-cover mix of the fitted area differs from where the map is applied. Here the overlap is half sea and the south area is all flats.
- Part of the difference is real: the flights were 20 months apart (Feb 2023 and Oct 2024), at different tides and wetness.

**The aerials do not match Landsat (VERIFIED).** In the 5 km and 20 km shots, Landsat is brighter and yellower than the aerial patch and much softer (L10 ≈ 46 × 42 m texels at OLM-A).

**A lighter band north of the aerial footprint (VERIFIED, cause confirmed by crop).**
- In the 5 km shot there is a band about 430 m tall with a straight top edge. It sits along the north edge of the patch.
- Cause: `CoverageFillSource` fills the transparent part of every L11+ page that touches the footprint from Landsat L10.
- Those texels are then drawn as level 13-14. So `detailKeep` (EarthStream.glsl, `smoothstep(blend.x, blend.y, sampledLevel)`, fade 11 → 14) removes the stock biome detail there. Just outside those pages, the same Landsat is drawn as L10 with full detail.
- The crop shows the stock dot texture missing inside the band and present above it. The band's top edge is a page-row edge.
- This is a structural flaw: the composite page has lost which texels are 30 m data.

**Gulf layer vs stock (VERIFIED).**
- In `01-houston-400km-nadir.png` the Landsat bounding box shows as a straight north edge (row 131, about 31°N) and a straight east edge.
- Mean sRGB just outside (stock) is (122, 130, 144); just inside (Landsat) it is (151, 151, 143). That is after lighting and atmosphere.
- Roughly 1.6× / 1.4× / 1.0× in linear R/G/B: Landsat's tone curve is warmer and brighter than `Earth_Diffuse` there.
- Landsat has no edge feather, and the shader's `colourMatch` is 0.

**The shader colour match is mis-scaled (VERIFIED by reading; not used yet).**
- `EsSampleVirtualTexture` divides `luma(stockColor)` by `luma(L6 page at mip 2)`.
- `stockColor` is the stock cubemap at the fragment's own LOD. So the ratio carries the stock texture's high-frequency pattern into the imagery.
- It is also luminance only, and the same everywhere rather than at the edge (overnight report §4.10).

**The Landsat coastline is a land-to-land seam under datum A (VERIFIED).** Landsat's nodata (all water) shows stock. East of the real coast that stock is KSA's tan dune biome, so the real beach meets stock dunes in a 1-2 texel line. It is natural-looking, but hard.

### 1.2 (b) Cyan sea on KSA land

**Cause (VERIFIED).**
- NOAA and NAIP have no water mask: sea texels have alpha 255. KSA's coast at Starbase is 3-5 km east of the real one (datum A), so the photographed Gulf (NOAA cyan, NAIP dark blue) is drawn on KSA dunes.
- Landsat avoids this because OLM marks all water as nodata (alpha 0). An L9 mosaic shows the sea, Laguna Madre, South Bay, the ship channel and many ponds as holes.
- In those holes the stock colour map shows. At Starbase it is a dark slate colour that reads as water (the 20 km shot), because `Earth_Diffuse` is built from real imagery at about 3 km/texel.

**What KSA does with real water (VERIFIED in research 02 §2.1).**
- The ocean is a separate sphere drawn after the terrain.
- Imagery land under KSA ocean is hidden, apart from shallow-water transparency.
- Imagery water on KSA land is never covered.

So only "imagery water on KSA land" needs handling, and with datum A that is the Gulf strip between the real and the KSA coast.

### 1.3 (d) 50 m softness

**LOD selection is not the cause (VERIFIED).**
- KSA's default vertical FOV is 50° (KSAsource.cs:69080). At 50 m above ground a pixel is 4.66 cm.
- I cut the baked NOAA L18 pages around OLM-A at that scale. They register with `06-olm-a-50m-nadir.png` feature for feature: tank ribs, the orange equipment, the sphere tanks.
- The screenshot shows L18 detail, so L18 is resident and sampled.
- A Python replay of `PageSelector` at 50 m, with the real pack indices, gives:
  - 1985 visits;
  - the 640-page budget relaxes the threshold to 2.5 px/texel;
  - 74 L18 pages under the camera are still kept.

**The source is what limits it (VERIFIED).**

| Item | Size at OLM-A |
|---|---|
| L18 texel | 0.18 × 0.16 m |
| NOAA source pixel | 0.25 m |
| At 50 m, one L18 texel | 3.5-3.8 screen pixels |
| At 50 m, one NOAA pixel | 5.4 screen pixels |

- The source is magnified past 1:1 below about 270 m.
- Hardware bilinear filtering of a 5× magnified image is a tent filter, which reads as blur.

**Two things make it look worse than the bake (VERIFIED).**
1. **A fine speckle "sandpaper" over everything.**
   - `ES_SUPPRESS_DETAIL` only removes the biome *colour*.
   - The biome normal maps (Planet.frag:233, 241, 245) and roughness/metal/AO (253-255) still apply at full `detailStrength`.
   - So sand-dune normal detail lights the photographed roofs.
2. **Lower contrast.** This comes from the stock lighting (roughness forced towards 0.95 and the AO texture). It is not imagery.

**Ruled out (VERIFIED by reading `EsSamplePool` and `EsWantedLevel`).**
- Pool max mip, level bias and anisotropic taps do not matter at nadir. lod clamps to 0 under magnification and taps = 1 for an isotropic footprint.
- They do matter for grazing views: footprints over 4:1 use major/4 and come out blurrier. That is a separate, smaller issue.

---

## 2. Coverage feathering (bake)

### 2.1 Principle

Alpha of layer X at a texel:

`alpha = coverage × feather(d_edge) × seaCut(s_shore) × cutouts`

- `coverage` is the source's valid fraction, as now.
- `d_edge` is the ground distance (m) from the texel to the layer's **footprint** edge, measured inward. The footprint is the union of the source tiles' valid masks, not the water.
- `s_shore` is the signed distance to the open-sea shoreline (positive on land). See §5.
- `feather(d) = filteredSmoothstep(0, W, d, t)` and `seaCut(s) = filteredSmoothstep(-Ws/2, Ws/2, s, t)`, where t is the texel's ground size.
  - The ramp is widened to at least one texel: `w' = max(w, t)`.
  - At L11 a 10 m cut therefore box-filters into coverage instead of aliasing.
  - The existing `cut_factor` is point-sampled at texel centres (engine.py:140-142). It should use the same filtered form.

**The distances come from global rasters, never per-page image operations.**
- They are computed once per layer into `D:\KSAData\work\baker\<layer>\`:
  - `edge_dist.tif`: float32 metres, in the source CRS, at 2 m for the aerials and 250 m for Landsat;
  - `shore_sdist.tif`: signed, 1 m.
- `scipy.ndimage.distance_transform_edt` is applied to the footprint and sea masks. The rasters are sampled bilinearly at each texel's lat/lon, through the same pyproj path the colour uses.
- So gutters and every level agree by construction.

### 2.2 Widths (defaults, in `layers.toml` as `feather_m`)

| Edge | W | Why |
|---|---|---|
| NOAA footprint (over NAIP, and over Landsat in the 210 m west strip) | 250 m | 8 Landsat pixels. Wide enough to hide a 30 m to 0.25 m resolution step. NAIP is colour-fitted to NOAA, so blending NOAA into NAIP over 250 m is benign. |
| NAIP footprint (over Landsat) | 250 m | Same |
| Landsat footprint (over stock) | 25 km | At 400 km a frame is about 373 km tall, so 25 km is about 7% of the frame: soft, not smeared. |
| NOAA cutouts (Pad B, Gigabay → NAIP) | 12 m (unchanged, now filtered) | Same imagery family, so a short blend is fine |

- The feather always runs **inward**: alpha is 0 at the data edge and 1 at W inside. Imagery is never extrapolated.
- Cost: an aerial loses 250 m of its rim to the blend. NOAA's north edge is about 650-700 m north of OLM-A (1500 m shot), so the full-strength NOAA area around the pads is unaffected.

### 2.3 Composite in linear light

- `LayerStack.CompositeUnder` and `CoverageFillSource.CompositeOver` blend sRGB bytes.
- With wide feathers, that darkens and shifts mid-blend colours by up to about 2-3 ΔE.
- Change both to decode through a 256-entry sRGB→linear table, blend straight alpha in linear (integer fixed point or float), and re-encode with a 4096-entry linear→sRGB table. This is about 2× the arithmetic on a path that is IO-bound.

---

## 3. Layer compositing: two classes, base in the shader

### 3.1 Classes

- **Base class:** albedo layers whose `minLevel` is the clip-stack minimum (`ES_TABLE_MIN_LEVEL` = 5). Today that is `gulf_landsat202507`.
  - `B` = their highest maxLevel, so 10.
  - mod.toml gets `baseMaxLevel = "auto"` (or an integer).
- **Detail class:** every other albedo layer (NOAA, NAIP).

### 3.2 IO side

- `LayerStack` keeps compositing every layer that has the page, highest priority first.
- `CoverageFillSource.FindFillAncestor` must not return an ancestor at level ≤ B. Within-class fills stay: NOAA L18's transparent texels still fill from the NOAA+NAIP L17 composite.
- A detail-class page therefore keeps alpha < 1 wherever only the base has data. That is the footprint feather, the area outside the footprint, and the sea cut.
- This removes the FillCache traffic for the Landsat fill. The fill was only there to hide the stock ring, which the shader now hides (3.3).

### 3.3 Shader (EarthStream.glsl, `EsSampleVirtualTexture`)

After the main lookup (entry level `Le`, sample `fine`), and **before** the fade-in blend:

```
if (Le > B && fine.a < 0.998):            // per-fragment branch; derivatives already taken
    lookup the table at level B → entry eB (finest resident ancestor ≤ B)
    base = EsSampleEntry(c, eB, B, ...)   // same explicit-LOD pool path, its own gradients scale
    a   = fine.a + base.a * (1 - fine.a)
    rgb = (fine.rgb * fine.a + base.rgb * base.a * (1 - fine.a)) / max(a, 1e-4)
    keep = 1 - fine.a * K(Le) - base.a * (1 - fine.a) * K(level(eB))
else:
    a = fine.a; rgb = fine.rgb; keep = 1 - fine.a * K(Le)
K(L) = smoothstep(detailFadeStartLevel, detailFadeEndLevel, L)
```

- **The fade-in blend is unchanged.** A fading detail page blends over its parent's *composited* result. For a first detail page (parent ≤ B), the parent sample *is* the base, so the branch is skipped.
- **Cost.** The extra table fetch and up to 4 taps run only in fragments in a feather band or just outside an aerial footprint. In all other fragments the branch is uniform-false. INFERRED: below 0.1 ms at 1080p, since the band is a few % of the screen at most.
- **Parameters.** These go in slot 14, `ES_SLOT_VT_BLEND2`:
  - x = B (-1 = off, which gives the old behaviour);
  - y = magnification filter (0 bilinear, 1 Catmull-Rom; §6);
  - z = material/normal suppression strength (0..1; §6);
  - w = the stock-match mip (§4.4).

  `ES_LAYOUT_VERSION` 2 → 3. Keep `ParamsLayout.cs` and the ShaderCheck define comparison in sync. Slots 14 and 15 are free today.

### 3.4 Why not composite everything in the shader?

- Same-class layers have the same detail policy, so per-texel provenance does not matter within the class.
- One sample per fragment keeps the common path cheap.
- The night layer (M9) and a future water layer are separate kinds and are not affected.

---

## 4. Colour matching (bake)

All maths is in **display-linear** albedo. That is the space the game decodes the sRGB pool and `Earth_Diffuse` into, before Planet.frag:127 divides by `meanDiffuseLuminosity`, which applies equally to both. For Landsat this means after `reflectance_tone`. The correction is applied in `engine.composite` / `render_page` before quantisation, at every level, as a function of lat/lon. So it is level- and gutter-consistent, like the feathers.

### 4.1 General two-scale form

For layer X over reference R (the composite beneath it):

```
rgb_out(x) = rgb(x) * Gt(x),   per channel
Gt(x)  = Gg * (1 - w(x)) + Gl(x) * w(x)
Gg     = robust per-channel gain (and small offset) from co-located land texels of X and R
Gl(x)  = clamp( LP_σ[R·m](x) / LP_σ[m](x)  ÷  LP_σ[X·m](x) / LP_σ[m](x), 0.5, 2 )
w(x)   = smoothstep(D, 0, d_edge(x))      full local match at X's edge, global only beyond D
m      = valid-land mask: both layers alpha > 0.9, NDWI < 0, not inside cutouts, and not "changed"
         (|log X - log R - median| < 3·MAD after the global fit)
```

- `LP_σ` is a masked Gaussian low-pass (normalised convolution).
- **The global fit replaces the quantile LUT.** It uses Theil-Sen or Huber regression of R on X per channel, on 8 × 8 m block means for the aerials and 1 km block means for Landsat vs stock. A gain/offset pair cannot invent hue shifts the way a per-channel quantile map does.
- The fit is written to `work\<layer>\colour_fit.json`. The field `Gl` is written as `work\<layer>\gain_<ref>.tif` on a lat/lon grid at σ/4 spacing.

### 4.2 The three pairs

| X → R | σ (low-pass) | D (taper) | Notes |
|---|---|---|---|
| NAIP → NOAA | 60 m | 300 m from the NOAA footprint and the cutout polygons | Keeps NAIP continuous with NOAA across NOAA's 250 m feather and the Pad B / Gigabay cutouts |
| NAIP → Landsat | 400 m | NAIP's outer edge, and every NAIP texel more than 1.5 km from NOAA | The 4.2 km NAIP-only south area follows Landsat at low frequency, not NOAA's colour stretched over flats it never saw |
| NOAA → Landsat | 400 m | 1.5 km from NOAA edges that border Landsat (the west strip) | NOAA stays the colour reference of the site: Gg = 1 by default (`global_match = false`) |
| Landsat → stock | 25 km | 150 km from the Landsat footprint edge | Gg = 1 by default, so the Gulf interior keeps Landsat's look; set `global_match = true` to pull the whole layer to stock |

**Order of fits:**
1. Landsat ← stock first, since every later reference composite contains Landsat.
2. Then NAIP ← NOAA (global).
3. Then the Landsat pulls of NAIP and NOAA, evaluated on the corrected Landsat.

The fits read low-resolution data (the baker's existing linear-light source mips, and the stock dump), so no pass needs baked pages. `bake.py fit <layer>` writes the json and tif files. `bake.py bake` reads them, and the fit inputs go into the bake hash so an incremental rebake notices a change.

### 4.3 Stock reference: `Earth_Diffuse.ktx2` (offline, read only)

- **Header (VERIFIED):** vkFormat 146 = `BC7_SRGB_BLOCK`, 4096² × 6 faces, 13 levels, Zstandard supercompression. The venv has no zstd module, but the game ships `Ktx.dll` (libktx). The DLL contains the names `ktxTexture2_CreateFromNamedFile`, `ktxTexture_GetData`, `ktxTexture_GetImageOffset` and `ktxTexture_Destroy`. That was found by a string scan; that they are real exports is INFERRED, so check it first. Loading with `KTX_TEXTURE_CREATE_LOAD_IMAGE_DATA_BIT` inflates the zstd levels.
- **Tool:** `tools\baker\esbaker\stock.py`.
  - It calls `Ktx.dll` through ctypes, takes mip 2 (1024² per face, about 12 km/texel at face centre) and mip 3, and decodes BC7 with Pillow's `bcn` decoder (mode 7; VERIFIED available in the venv, Pillow 13).
  - It writes `D:\KSAData\work\stock\earth_diffuse_m{2,3}_f{0..5}.png` in sRGB.
  - Nothing derived from it is shipped except through the gain field.
  - If `ktxTexture_GetImageOffset` turns out to be a vtable macro rather than a real export, compute offsets from the KTX2 level index after `ktxTexture_GetData`, since faces are packed per level.
- **Orientation check (must pass before use).**
  - KTX face order and Vulkan cube sampling must agree with format.md's `DirectionToCubemap` face/uv. The game samples the colour map by direction (Planet.frag:123), so this is likely, but it is not proven.
  - Test: for each of the 8 uv flip/swap variants, compute the IoU between "Landsat alpha > 0.5" and "stock land", where stock land is the coarse Landsat-trained luminance/blue threshold, or `Earth_Height` > 0 if decoded the same way.
  - Assert the identity variant wins by a clear margin over the Gulf. Keep this as a pytest using the dumped PNGs.
- **Stock's coastal water.** Exclude stock texels within 5 km of Landsat nodata from the mask, so stock's lagoon colours do not darken the ratio. Stock clouds are not an issue: `Earth_Diffuse` is cloud-free.

### 4.4 Shader-side match: keep as a live knob, fix the scale

`colourMatch` (0..1, default 0) stays for tuning without a rebake. Replace its maths:
- **Stock side:** `textureLod(samplerCube(globalTextureCubes[uboPlanet.colorMapId], linearRepeatSampler), sphereTextureNormal, M)` with M = slot 14.w (default 2, about 12 km), instead of `stockColor`.
- **Imagery side:** the L5 table entry at mip 3 (about 13 km per texel), instead of L6 at mip 2. The two scales then match.
- **Per channel:** ratio clamped to [0.5, 2] and mixed by `colourMatch × coarse.a`.

Its purpose is A/B checking the baked field in game, not shipping.

---

## 5. Water on KSA land

### 5.1 Policy (decision)

- **Open sea** is cut to alpha 0, feathered `Ws` = 10 m (aerials) or 45 m (Landsat) across the shoreline. Open sea means water connected to the Gulf on the seaward side of the barrier beach. Stock KSA ground shows there, which is what Landsat already does.
  - Under datum A that ground is KSA land, so this is the honest choice: photographed water on dry KSA dunes is wrong (doc 02, R2).
  - A partial "blend toward stock" makes no sense for sea texels, so the cut is total; only the waterline is soft.
- **Inland and enclosed water** stays as imagery by default in the aerials. This covers South Bay, Laguna Madre, the ship channel, ponds and wet flats. It is the real look of the site at a resolution stock cannot give, and datum B will make it real.
  - `water_cut = "all"` cuts it too, for an A/B test.
  - Landsat already cuts all water (OLM nodata). Its holes show stock, which at Starbase happens to be dark and water-like.
  - Where a lagoon crosses an aerial edge, the 250 m feather turns photo-water into stock water-ish colour gradually. INFERRED acceptable; judge it in the A/B.
- **Imagery land under KSA ocean** needs nothing: the ocean sphere covers it.

### 5.2 Mask construction (`bake.py seamask`, per aerial layer)

1. **Sea polygon (generated once, checked in as `tools\baker\config\sea_polygons.json`).** This follows the `naip_override_polygons.json` pattern, so a bake never depends on OSM.
   - Start from GLO-30 (`raw\elevation\copdem_glo30\*N25*`, `*N26*`): `h ≤ 0.3 m`, the 8-connected component that touches the open-Gulf edge of the tile pair.
   - Union it with the sea side of the 7 OSM `natural=coastline` ways in `raw\osm\starbase_osm_map_20261212.json`. Coastline ways have land on the left; close them against the extract's bounding box to get the sea side.
   - Keep only the part east of the barrier-island beach crest, then buffer it 40 m landward. It is a *region where sea may be*, not the waterline. Check it by eye in the viewer before committing.
2. **Waterline per layer and epoch.** NOAA 2023 and NAIP 2024 differ by tide and beach change, so each layer gets its own.
   - Read the NIR band (NOAA RGBN band 4, NAIP band 4; the colour path keeps dropping it).
   - `NDWI = (G - NIR) / (G + NIR)` in linear reflectance-ish DN, at 1 m, block-averaged from the source.
   - Water = `NDWI > τ` (τ = 0.05 by default; the fit picks it at the valley of the NDWI histogram inside the sea polygon).
   - Then: morphological closing with radius 3 m, to bridge white foam and breakers, which have high NIR and fail NDWI; fill holes; keep the component connected to the sea polygon's offshore edge; intersect with the sea polygon.
   - The result is `sea_1m.tif`. `shore_sdist.tif` = signed EDT (land positive).
3. **Fallback.** Where NIR is missing or saturated (glint), use the sea polygon alone. GLO-30 is too coarse (30 m) to draw the waterline, but it is a good guard.
4. **Landsat.** Its nodata already is the sea cut. Compute `shore_sdist` from the Landsat water mask at 30 m, then apply the same filtered smoothstep with Ws = 45 m. That softens today's 1-2 texel coast line.

### 5.3 Effects to expect

- The cyan and blue rectangles east of the beach disappear. KSA dunes run from the photographed beach to KSA's own coast, 3-5 km east. That is a stock-to-stock join, so there is no seam.
- The wet beach stays. The swash zone fades over about 10 m.
- Foam and breakers are inside the sea polygon and are cut. No frozen surf is drawn on land.

---

## 6. 50 m softness: what to change

1. **Catmull-Rom magnification in `EsSamplePool`.**
   - This applies when the chosen lod is 0 and fewer than about 0.6 texels land per pixel (magnification over 1.6×).
   - Replace the single bilinear tap with the standard 9-tap bicubic built from bilinear fetches (a published technique, written from the maths). Each tap is clamped like `EsPoolTap`.
   - Blend between bilinear and bicubic over magnification 1.2 → 2. That avoids a visible switch, and minification never pays.
   - Cost: 9 taps instead of 1 on near-ground fragments only. INFERRED: under 0.2 ms at 1080p.
   - It sharpens edges noticeably at 3-5× magnification. It cannot add detail that is not in the 25 cm source.
2. **Suppress stock material detail under imagery.** These are two new splice anchors, both verified as unique lines in the current Planet.frag:
   - after `vec3 detailWorldNormal = normalize(blendedNormal * mat3(pushConsts.textureMatrix));` (Planet.frag:241):
     `detailWorldNormal = EsSuppressNormal(detailWorldNormal, meshTextureNormal, esVt);`
     This gives `normalize(mix(normalize(meshTextureNormal * mat3(pushConsts.textureMatrix)), detail, keepN))`. It keeps the mesh (terrain-relief) normal and drops the biome normal map.
   - after `ao = mix(1.0f, ao, detailStrength);` (Planet.frag:255):
     `EsSuppressMaterial(roughness, metallic, ao, esVt);`
     This mixes each one towards the stock far-field defaults (0.95, 0.04, 1.0) by `1 - keepM`.
   - `keepN` = `keepM` = `mix(1, detailKeep, slot14.z)`, default slot14.z = 1.
   - ShaderCheck needs both anchors exactly once, compiled in all 4 variants. Passthrough defines them as identity.
3. **No LOD changes.** `levelBias`, `ES_POOL_MAX_LOD` and `ES_MAX_ANISO_TAPS` stay.
   - Separate, optional follow-up: raise `ES_MAX_ANISO_TAPS` to 8 for low oblique views, and measure first.
4. **Optional bake-time sharpening (off by default).** A mild unsharp mask on NOAA at L17/L18 only (σ = 1 source pixel, amount 0.3, luminance only, clamped to local min/max to avoid halos). Only try it if the A/B after 1 and 2 still looks soft.
5. **One diagnostic in the next run.** Take the `level` heat view at the 50 m pose, to put "L18 resident" on record from the game itself. The bake registration already shows it.

---

## 7. format.md changes (exact)

Nothing binary changes: pack layout, blob, keys, gutters, levels, `format` value and ESPK version 1 all stay. Replace the two bullets in §3 under the pack table:

> - **Alpha** = coverage weight, straight (not premultiplied) and linear (not sRGB-encoded): 255 means the layer fully covers the texel, 0 means it does not (the runtime shows the layers beneath, or stock). Values in between are blend weights. Footprint-edge feathers, cutouts and the open-sea cut are baked into alpha. Every alpha factor is a function of ground position only: it is evaluated per texel from lat/lon and prefiltered over the texel's ground size, so a point has the same alpha at every level and in every gutter. Never derive alpha from per-page image operations.
> - **Water:** open sea (water connected to the ocean, seaward of the shoreline) has alpha 0 in albedo layers, feathered across the waterline. Inland water stays as imagery unless the layer's `waterCut.mode` is `"all"`. A per-texel water class is still not stored; a later `water` layer holds it.

Add after the `layer.json` example:

> Optional keys, which readers may ignore: `feather` `{ "edgeM": 250 }`; `waterCut` `{ "mode": "sea"|"all"|"none", "featherM": 10, "source": "ndwi+polygon" }`; `colourFit` `{ "reference": "<layer>"|"stock", "global": [[g, o] x3], "localSigmaM": .., "taperM": .. }`.

Add to §4:

> - Albedo layers form two classes: **base** layers start at the clip-stack minimum level (L5); all others are **detail** layers. The IO workers composite each page within its class by priority (straight-alpha "over", in linear light) and fill only from ancestors of the same class. The shader composites the base class under the detail class per texel, so coverage and stock-detail suppression stay per contribution.

`layers.toml` gains per-layer `feather_m`, `water_cut`, `water_feather_m`, `colour_fit = { reference, sigma_m, taper_m, global_match }` and `nir_band`. `colour_match_to` and `colour_match_level` are retired, and their json is ignored.

---

## 8. Implementation order and effort

Order is biggest visible win first. Each step passes the offline gate.

| Step | What | Where | Effort |
|---|---|---|---|
| 1 | Sea cut: NIR read, sea polygon, NDWI waterline, signed-distance raster, filtered cut; Landsat coast softening | `esbaker\water.py` (new), `engine.composite`, `layers.toml`, `config\sea_polygons.json` | 1 day |
| 2 | Footprint feather (distance rasters, filtered smoothstep), filtered cutouts, linear-light composite on the IO side | `esbaker\coverage.py` (new), `LayerStack.cs`, `CoverageFillSource.cs` | 0.5 day |
| 3 | Two-class composite: fill stops at B, shader base lookup, per-contribution `detailKeep`, slot 14, layout v3 | `CoverageFillSource.cs`, `EarthStream.glsl`, `ParamsLayout.cs`, `ParamsBlock.cs`, `EarthStreamConfig.cs`, ShaderCheck | 0.5-1 day |
| 4 | Colour fits: NAIP → NOAA linear, aerial → Landsat fields | `esbaker\colourfit.py` (new), `bake.py fit` | 1 day |
| 5 | Stock dump, orientation test, Landsat → stock field; fix the shader `colourMatch` scale | `esbaker\stock.py` (new), `EarthStream.glsl` | 1 day |
| 6 | Catmull-Rom magnification and material/normal suppression (2 anchors) | `EarthStream.glsl`, `PlanetFragPatch.cs`, ShaderCheck | 0.5 day |
| 7 | Rebake NOAA, NAIP and Landsat (all pages: alpha and colour change everywhere) | `bake.py bake all` | Machine time; the baker is per-page incremental, but every page's hash changes |

---

## 9. Test plan

### 9.1 Offline (no game)

**pytest, `tools\baker\tests`:**
- `test_feather.py`:
  - The same lat/lon point gets the same alpha (±1/255) at L12, L15 and L18.
  - Gutter texels equal the neighbouring page's payload texels, across a feather and across a sea cut.
  - Alpha is monotonic across the ramp.
  - A ramp narrower than a texel integrates to the right coverage (filtered smoothstep against 16× supersampling).
- `test_water.py`:
  - On synthetic RGBN tiles (sea, foam stripes, beach, an inland pond): the pond survives under `sea` and is cut under `all`; the foam is bridged.
  - The shoreline signed distance has the right sign and stays within 1 m on a known straight line.
  - The sea-polygon json loads and every ring is closed.
- `test_colourfit.py`:
  - Identity when X == R.
  - It recovers a known per-channel gain/offset within 1%.
  - Changed-pixel rejection ignores a 10% patch of altered content.
  - The gain field is 1 beyond the taper when Gg = 1, and clamped to [0.5, 2].
  - It is level-consistent, like the feathers.
- `test_stock.py`: the dumped stock faces load; orientation IoU picks the identity variant with a margin over 0.1. This is skipped if the game folder is absent.

**`bake.py seamcheck` (new).**
- It renders the runtime composite offline: detail-class LayerStack, then base under it, then stock under that. Stock comes from the dump, with the per-contribution keep factors shown as a separate panel.
- It renders along transects across every edge: NOAA N/W, NAIP N/S/E, the cutouts, the Landsat N/E bounding box, and the coast at Starbase.
- It reports the CIE Lab ΔE of 200 m low-pass colour (20 km for Landsat-stock) on both sides, and the largest single-step ΔE between adjacent 10 m samples.
- **Pass:**
  - low-pass ΔE < 3 across every edge;
  - no single step > 2 ΔE that the source content does not explain (step measured in the same transect of the reference layer alone);
  - no texel with alpha > 0 inside the sea polygon seaward of the waterline.
- Output: `D:\KSAData\previews\blend\` contact sheets, before and after, at the 5 km, 20 km and 400 km equivalents.

**C#:**
- `tests/EarthStream.Core.Tests`: `LayerStack` linear-light over (against a float reference, ±1 LSB).
- `src/EarthStream.Driver/Tests`: `FindFillAncestor` never returns a level ≤ B.
- `tools/ShaderCheck selftest`:
  - the 2 new anchors are found once each;
  - all 4 variants compile;
  - an fp32 replay of the base composite against a C# reference on synthetic pages (alpha ramps, NaN-free at a = 0);
  - Catmull-Rom tap positions stay inside the page image (extend `PoolSamplingSelfTest`);
  - slot 14 defines match `ParamsLayout`.

### 9.2 In game (test profile only, via `deploy-test.ps1` / `run-windowed.ps1`, safeMode = false in the deployed copy)

1. `starbase-descent` and `gulf-overview`, unchanged poses. Compare against the 03:58 and 05:12 sheets.
2. A new scenario `starbase-edges`:
   - 5 km nadir centred on the NOAA north edge;
   - 3 km nadir over the NAIP-only south flats;
   - 2 km oblique looking east across the beach to KSA's coast;
   - 50 m nadir with debug `level`, then with debug off;
   - 300 m oblique at a 30° sun.
3. Config A/B in one run (window sliders, or two runs): `colourMatch` 0 vs 1; `baseMaxLevel` auto vs -1; slot14.y 0 vs 1; slot14.z 0 vs 1. Optionally a `water_cut = "all"` bake of NAIP/NOAA into a second pyramid folder, for a side-by-side.

**Visual acceptance, judged on the sheets and on full-resolution crops:**
- no straight line visible at sheet scale at 400 km, 20 km or 5 km;
- no cyan or blue photographed sea west of KSA's beach;
- no light band north of the patch;
- NAIP flats not magenta next to NOAA;
- the 50 m crop is free of sandpaper speckle, with edges at least as crisp as the offline bilinear L18 render at the same scale.

Report honestly where a soft edge is still visible: resolution steps (30 m against 0.25 m) never disappear completely.

---

## 10. Risks

1. **Future BC compression.**
   - The plan's BC1 pool for the global layer has only 1-bit alpha. Feathers and soft coasts need real alpha.
   - Use BC7 for pages with partial alpha (a per-page flag; most interior pages are opaque and can stay BC1), or add a BC4 alpha plane.
   - Decide this before `bc1-zstd` lands.
2. **The stock dump depends on game internals.** That means `Ktx.dll` exports and the texture's format and orientation. If the texture changes in a game update, the orientation test and a format assert catch it. The gain field only needs rebuilding when stock changes.
3. **NDWI failures.** Glint, turbid surf (NIR-bright), and wet sand near τ. The sea polygon bounds the damage to the seaward strip. Tune τ per layer from the histogram valley.
4. **Different eras inside feathers.** NOAA 2023 and NAIP 2024 can ghost structures that changed within the 250 m NOAA feather. No changed site is known within 250 m of a NOAA edge except the Pad B and Gigabay cutouts, which are already handled.
5. **The colour match imports stock's look near the Gulf box.** That includes stock's blue haze and 3 km blockiness at the 25 km low-pass scale. It is accepted at the edge only (taper); `global_match` stays off.
6. **Inland-water policy may look wrong in game.** Photographed lagoons sit next to stock water-ish holes in Landsat, joined by a feather. The `all` A/B exists to decide this.
7. **Rebake time and disk.** Every page of three layers is rebuilt. The pyramid size stays the same (alpha changes, page counts fall slightly where sea pages become empty).
8. **The shader branch in feather bands costs more at grazing views over a long coast.** Watch the frame time in the A/B. If it hurts, fall back to IO-side fill with a 2-bit "base fraction" stored in the 5 free page-entry bits (bits 26-30). That would be coarse, per page.

## 11. Questions for Oliver

1. Inland water default: keep the photographed lagoons (recommended) or cut all water like Landsat? The A/B is cheap.
2. Should the aerials be pulled to Landsat's colour only at their edges (recommended), or globally? Global matching would make NOAA look more like 30 m Landsat in hue.
3. Is decoding `Earth_Diffuse.ktx2` offline through the game's `Ktx.dll` OK? It is read only, and only a derived gain field is used.
