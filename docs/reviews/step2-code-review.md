# Step 2 code review notes (C# baker and on-demand tier)

Written as each section of step 2 is built, so that review agents can be pointed at it later. Nothing here has been reviewed yet unless a section says so.

## How to use this file

- One heading per section, in build order. Each lists the commits, the files, what the code is meant to do, and what a reviewer should look at hardest.
- **Review targets** are the places most likely to be wrong: threading, numeric edge cases, format agreement with `docs/format.md`, failure paths.
- **Known issues** are bugs or gaps already seen (in game, in tests or in previews) and not yet fixed.
- **Probable bug sites** are places that have not shown a bug yet but are the likeliest to hide one, with the reason.
- **Known shortcuts** are things done on purpose to save time or usage. Don't report them as findings unless they are worse than described.
- **Checks run** says what was actually run (offline gate, in-game runs). Anything not listed there was not run.
- Reviewers: record findings under the section as `- [ ] finding (file:line)`, and tick them when fixed.

## Carried over from step 1 (heights and water)

Not reviewed: the review agent was cut off on 14 Dec and made no changes (see `docs/HANDOFF.md`). Scope for a later deep review:

- `src/EarthStream.Core/Heights/` and its tests.
- `src/EarthStream/Heights/` (runtime, `HeightModifier`, ocean fixes, splices). Threading: `HeightModifier.Evaluate` runs on the main thread, the vehicle solver thread and others.
- The shader splices and `HeightSelfTest` (ShaderCheck).
- Baker stages `cudem` and `flatten` (`tools/baker`).
- Fail-safe paths never drilled: missing layer, corrupt page, failed splice.

Known issues:

- `accurate: false` height callers (impact finder, markers, explosion shapes) still see the stock base map: 8.5 m at Pad A against 2.9 m real. By design for now (design 09, "Not covered"); the stock impact marker is about 6 m off near the pad.
- Sea bed: a straight step along the Rio Grande latitude (CUDEM's own data changes at the border) and another at CUDEM's east edge near lon -97.0 (about 22 m to the 15 m cap). Both under deep water.
- Sea colour: a pale streak within 1 km of the beach remains after the 14 Dec fix. The 300 m to 15 km sea has only been judged on the baker preview, not in game.
- Predictor ellipse too tight in the high-q phase (79 % containment).
- Mega Bay wall moire.
- Splashdown never shown: the only water drop (100 m) destroyed the capsule.
- `mod/mod.toml`: the comment on `heightsOceanMaskDepthM` says `[1.5, 4.0]` but the value is `[0.15, 0.8]`.
- Craft saved at Pad A before the heights deploy hang about 62 m up (no save migration, F7).

Probable bug sites:

- Pad height agreement. KSAStarship never queries terrain; it hard-codes `PadAboveSeaM = 2.9`. The drawn ground reads one level coarser (`heightsLevelBias = -0.5`) than physics, and the flatten blends over 15 m, so the drawn and physical ground may differ near the mount and apron edges.
- `HeightModifier.Evaluate` (`src/EarthStream/Heights/HeightModifier.cs:63`): called from several threads at once (main, vehicle solver and others). Check that page lookups and the window stack are safe against the main thread moving the windows mid-read.
- Arming once or never (`HeightRuntime`): any partial failure after some splices succeed. Is the state left consistent, or is the ground half real and half stock?
- `BuildingRuntime.SampleTerrain`: samples once. If it runs before the heights arm, buildings sit on stock ground (design 09 table, about line 511). Check the ordering in practice.
- Ocean fixes (`heightsOceanContactFix`, `heightsOceanQueryFix`, `heightsUnderwaterFix`): each changes a stock answer at the land/water boundary. Look at craft exactly on the waterline and in the 0.15-0.8 m mask band.
- Baker `flatten` stage: the outline is the old slab plus 10 m, never seen in game, and its preview was never viewed by the lead.

## Sections

Each section below uses the same headings: Commits, Files, What it does, Review targets, Known issues, Probable bug sites, Known shortcuts, Checks run.

### 10.0 Design 10

Draft written: `docs/research/10-ondemand-baker-design.md`. No code yet. Awaiting Oliver's review.

Hook points found in the existing code (the code survey, 14 Dec), which later sections change or rely on:

- `src/EarthStream/Streaming/LayerCatalog.cs:22-48`: layers are discovered once at startup; no rescan.
- `src/EarthStream.Core/Packs/LayerStack.cs:51-86`: CPU compositing by priority, linear light, stops at opaque.
- `src/EarthStream/Streaming/CoverageFillSource.cs:47-80`: fills transparent texels from coarser ancestors of lower layers.
- `src/EarthStream.Core/Residency/ResidencyManager.cs:358-363, 606, 611`: `HasPage` false and Missing/Failed loads go into a negative cache forever; `ClearMissing` has no caller outside tests.
- `src/EarthStream.Core/Streaming/PageLoader.cs:59-96`: 2 IO threads, bounded priority queue (1024). `IPageSource.Load` must be thread-safe.
- `src/EarthStream.Core/Packs/PackFile.cs`: index read once, immutable; `PackWriter` writes whole packs only (test fixtures).
- `src/EarthStream/Prediction/PrefetchBridge.cs:39-64`, `src/EarthStream.Core/Residency/PrefetchSet.cs:91`: predictor look-ahead pages with need times.
- `LayerCatalog.AutoBaseMaxLevel` (`LayerCatalog.cs:80-86`): the base class depends on layers' min and max levels; a new layer starting at L5 changes which layers count as base.

Probable bug sites (for the sections that touch them):

- Adding `Deferred` to the load contract: every place that switches on the load result (residency, `LayerStack`, `CoverageFillSource`) must handle it. A `Deferred` from one layer inside `LayerStack` must not produce a composited page that is then cached as final.
- `AutoBaseMaxLevel` with an L5..L12 global layer: may change the base class for the Starbase and Gulf layers, so pages that used to be base could become detail (alpha below 1) or the reverse.
- `CoverageFillSource` filling from a coarser ancestor of a layer whose ancestor is itself `Deferred`.
- Point-registered sources (Copernicus DEM, AREA_OR_POINT=Point): half-pixel offset errors.
- WorldCover in EPSG:4326 oversamples longitude at high latitude: the box filter footprint must use the true ground size, not the pixel count.
- The 120 m mosaic is split by UTM zone and latitude band: pages that straddle a zone edge need two files, each in its own projection.

Probable bug sites for aerials on demand and ladder matching (design 10 §1b):

- Datum: NOAA is EPSG:6343 (NAD83(2011)), NAIP says EPSG:26914 (plain NAD83) but is really NAD83(2011). The C# shift must match `esbaker/datum.py` sign and epoch (2023.0 NOAA, 2024.8 NAIP); a sign error is about 2 m and still looks plausible in game.
- Block sizes and predictors differ per source: NOAA 256 px blocks, no predictor; NAIP 512 px, predictor 2; WorldCover 1024 px, predictor 2 on uint16. Easy to apply the wrong predictor and get a smeared but valid-looking image.
- Ladder gain G: both low-passes must come from the same coarse level for every page of a rung, or pages at different levels get different G and the level change shows as a step. Check the code picks the low-pass level from the rung's scale, never from the page's own level.
- Ladder ordering: a fine page's G reads coarse pages of the layer below. If one of those is still Deferred, the bake must wait (Deferred) rather than use G = 1 or a stock fallback and cache the result as final.
- Changed-ground rejection in the low-pass: a threshold that is too loose drags colour at new buildings; too tight leaves G undefined over large changed areas (fall back to the global tone, not to 1 x garbage).
- Footprint feather: distance must be ground metres from the source's coverage at a fixed coarse level, not degrees or pixels, and not from the page's own nodata (which would differ per level).
- The open-sea fill and the pull to the aerials move off the Landsat layer: if Landsat stays in the stack, it must not apply them as well.

Ideas carried into the design:

- A client that runs outside the game, so a player can request tiles ahead of time (for example overnight). Design 10 §7. (Oliver, 14 Dec.)
