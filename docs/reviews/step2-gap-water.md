# Step 2 gap: on-demand water and coast colour (15 Dec)

Same conventions as `step2-code-review.md` (review targets, known issues, probable bug sites, shortcuts, checks run). Not reviewed yet. Nothing committed.

## What was wrong

Seen by Oliver on 15 Dec: the Great Lakes brown from orbit and lower; a sandy/brown sea a few km off Starbase; Florida's coast not lining up between the imagery and the stock sea.

Cause, confirmed in code and in a game run (`20261215-131615-water-lakes`, old rule):

- The water rule (`WaterRule`, 10.7b) faded Sentinel-2 (and the aerials) to alpha 0 over *open* water from 250 m to 3 km off land, on the assumption that KSA's ocean is drawn there. KSA's ocean is one sphere at sea level: below 10 km it shows where the drawn mesh is under it, above 20 km stock's `GetShoreFilterFade` removes it wherever `Earth_Height.ktx2` (2.4 km texels) is at or above 0 m. Where stock has land, the fade shows stock ground (colour map plus the Desert/Beach biome detail with its dunes), which is brown.
- **Great Lakes:** stock heights there are 160-170 m, so stock never draws water; the lakes are "open" by the openness test and faded. Run 1 shows brown dune texture over Erie, Huron, Michigan and Ontario at 400 km, 50 km and 5 km, with the real Sentinel-2 lake colour (dark blue, turquoise near shore) only in the 3 km band.
- **Starbase and Florida:** stock's coast (0 m in Earth_Height) lies about 2 km offshore of the real beach (Starbase: real beach -97.155, stock 0 m near -97.135; Cocoa Beach: real -80.607, stock -80.585). The stock colour map is brown/olive on stock land and in the bilinear texel next to it (Starbase -97.12: sRGB 70,67,49), and near-black navy (0,4,19) one texel further out. So from orbit a 2-8 km brown strip lies between the real coast and the opaque stock ocean (`20261215-015611-ondemand-starbase/01`), and at 5 km the photo fades into brown ground 3-6 km offshore (`.../03`). The "far brown sea with local packs too" is the same stock land: `gulf_landsat202507`'s sea fill paints sand there by design.
- **Second cause, found in game after the rule was fixed:** the stock biome detail. EarthStream keeps the stock detail tiling under imagery coarser than L11 (`detailFadeStartLevel` 11 .. `detailFadeEndLevel` 14), which is right for land, but the stock materials over the sea and the near-coast stock land are Beach/Desert, whose "absolute" colour *replaces* the base colour with sand and dunes wherever the detail is kept. So even with opaque water pages (checked by decoding the cached pages: alpha 255, fill colour 19,62,79) the sea drew as sand at 5 km (`20261215-135017-water-coast/04`) and in the strip at 50 km (`.../01`). With the detail fade forced to L4-L5 the same pages show as water (`20261215-135903-water-debug/01`). A level overlay run (`20261215-135745-water-debug/01`) showed imagery resident over the whole view.
- At every point checked on the Florida and Texas coasts (cape tip, LC-39A, SLC-40, Port Canaveral, Merritt Island, Banana/Indian River, Cocoa and Melbourne beaches, Boca Chica, South Padre) stock is land (5-16 m). The mismatch there is stock land on real sea, not the reverse.

## What changed

**Files:** `mod/Shaders/EarthStream.glsl` (`EsWaterLike`), `src/EarthStream.Bake/Layers/StockSea.cs` (new), `Layers/WaterRule.cs`, `Layers/Sentinel2Layer.cs`, `Layers/AerialLayer.cs` (bake version only), `Bake/PageBaker.cs` (new `Encode` overload), `Heights/Glo30Layer.cs` (rule version), `src/EarthStream/OnDemand/OnDemandRuntime.cs`, `src/EarthStream/Config/EarthStreamConfig.cs`, `mod/mod.toml` (`onDemandStockSea`), `scripts/scenarios.json` (`water-lakes`, `water-coast`); tests `tests/EarthStream.Bake.Tests/StockSeaTests.cs` (new), `WaterRuleTests.cs` (4 new).

**What it does.**

- `StockSea` memory-maps the game's `Content/Core/Textures/Earth_Height.ktx2` (R16_UNORM cube, 4096 x 6, not supercompressed, -10.93..8.631 km as Astronomicals.xml), read only, from KSA.dll's folder. `LandFraction(lat, lon)` = bilinear weight of the four texels at or above 0 m (GPU texel centres), i.e. how much stock land colour shows there and roughly where the stock mesh stands above the sea. Checked against the Python reader (`heights.StockHeights`) at 8 points to 0.1 m.
- `WaterRule` version 3 (only when it has a stock map; 2 was an interim build tested once, see the runs): two fields on the same 1/750 degree grid, chunk cache and box filter.
  - photo weight `s2 = (1 - smoothstep(250, 3000, dLand) * sea * (1 - L)) * dataFeather`: version 1's factor where stock is sea (L = 0), 1 where stock has land.
  - water fill `fill = water * max(smoothstep(0, 0.25, L), 1 - smoothstep(40, 120, -H))` (H the stock height, bilinear): alpha of a plain water colour on water cells wherever stock would show its own ground: on stock land, and under stock sea shallower than the shelf edge. The depth term is needed because below 10 km KSA's ocean is nearly clear over shallow stock sea (5 km off Starbase, stock 12 m deep: brown Beach/Desert biome sand with dunes under the waves, run `20261215-132738-water-coast/04`), and from orbit the stock mask is read at a coarse mip, so stock land reaches several km past the full-resolution coast (the 5-10 km brown strip off Canaveral, `.../01`).
  - L and H are evaluated every 4th global cell (600 m) and interpolated, so the fields still depend on ground position only.
  - `RuleVersion` 3 with a stock map, 1 without; with deep stock sea everywhere (or no map) the photo weight is version 1's texel for texel and there is no fill.
- `Sentinel2Layer`: photo over fill, "over" per texel (`PageBaker.Encode(acc, tone, photo, fill, fillReflectance)`): `S = coverage x photo`, `alpha = S + (1 - S) fill`. The fill colour is `WaterRule.FillReflectance` (0.024, 0.040, 0.048) through the layer's tone: a dark green-blue between Sentinel-2's open Gulf and Lake Erie. Fill-only pages (photo weight 0, e.g. stock false land beyond the Sentinel-2 swath or over a missing RGBNIR tile) read no imagery. BakeVersion 3 -> 5 (Earth Index 1 -> 3; 4 / 2 were the interim build).
- `AerialLayer` uses the photo weight as before (so aerials now stay over water on stock land); BakeVersion 2 -> 4 (1002 -> 1004).
- GLO-30 / 3DEP height coverage uses the photo weight too (`WaterCoverageRule.Version` = rule version, so their bake versions move 101 -> 103): water over stock land keeps coverage 1, so with `onDemandHeights` the carved water (-0.3 m) reaches the real coast and KSA's ocean is drawn there at low altitude, and the lakes get GLO-30's flat lake surface instead of stock's.
- `mod/Shaders/EarthStream.glsl`: `EsWaterLike(colour)` = smoothstep(1.3, 1.8, blue / red) x (1 - smoothstep(0.25, 0.4, luma)) on the drawn (linear) imagery colour; `detailKeep = min(detailKeep, 1 - waterLike x alpha)`, and material suppression follows. So stock biome detail (sand, dunes, ripple normals) is dropped under imagery that reads as water at every level, and kept as before on land.
- `onDemandStockSea` (default true) switches it; false = exactly the old rule and old bake versions (cached pages reused).

## Review targets

- `WaterRule.WindowFactorAsync` / `StockLandField`: the cell-centre lat/lon of the coarse stock grid, the stride and its bilinear (same scheme as `Openness`); fill only on non-land cells.
- `WaterRule.PageFieldsAsync`: `GroundFields.BoxDown` returns its input when `sub` is 1, so the fill needs its own array (this was a bug in the first draft, caught by `StockCoastSplitsTheFade`).
- Chunk cache: chunks now carry two fields; the FIFO now records each chunk's own byte count (0, 1 or 2 fields of 2.25 MB).
- `PageBaker.Encode` five-argument overload: null `photoFactor` means *no photo* there (unlike the three-argument overload where null = 1). `Sentinel2Layer` passes `acc = null` for fill-only pages.
- `StockSea.TryOpen` header parsing (KTX2 level index at byte 80) and concurrent `MemoryMappedViewAccessor` reads from bake threads.
- The game-folder lookup in `OnDemandRuntime.OpenStockSea` (KSA.dll's folder, then the process folder).

## Known issues

- Lake Erie at 400 km (`20261215-140208-water-lakes/01`) still shows sandy blotches in the western/central basin. The run's on-demand baker was still busy (468 queued) when the shot was taken, so part may be pages not baked yet; the rest is S2 sediment water (olive/brown, so `EsWaterLike` does not match it and the stock Beach/Desert detail is kept). Not chased further.
- Visible rectangular seams where S2 tiles (or the photo region) meet the water fill: Lake Michigan stripes at 400 km, a step in the Canaveral 50 km shot (x ~1220) and at Cocoa 5 km (x ~1500). The fill colour is one constant (`FillReflectance`) and does not match S2 water, which varies with turbidity and sun glint. A per-region tone match would hide this.
- Stock ocean waves/sun glint still start where the stock coast is (about 2 km off the real coast in Florida and Texas); the imagery between the two coasts is flat. Issue 3 (Florida coast not lining up) is softened, not fixed: our pages are opaque water there now, so the shape seen is ours, but the stock ocean shader's glint/waves edge still follows the stock coast.
- The near-shore turquoise/olive band at Starbase keeps some stock sand detail (by design of `EsWaterLike`).
- Starbase 20 km oblique is unchanged (it was already stock ocean, no regression).

## Probable bug sites

- `EsWaterLike` is a colour test: dark blue-ish land (deep shadows, some roofs, dark blue tarps or pools) loses its stock detail too; olive or brown sediment water and pale turquoise shallows keep the sand detail (the Starbase near-shore band, Mississippi plume). Thresholds not tuned beyond the runs below.

- `StockSea.Texels` clamps at face edges instead of crossing to the neighbouring face as the GPU does: within one stock texel (2.4 km) of a cube face edge L can differ slightly from the drawn stock. Harmless unless a coast lies on a face edge.
- Rule version 2 makes many more pages non-empty (lakes, near-shore stock land): page counts and bake time per region go up; not measured beyond the runs below.
- `LandFraction` thresholds at 0 m. Below 10 km the drawn stock coast also depends on BeachProfile and the Dunes modifier, which move heights near the sea; a few hundred metres of difference at the stock coast would show as fill under thin water or stock ground at the edge of the fill.

## Shortcuts

- One constant fill colour for every lake and sea (no per-region water colour, no depth tint).
- No fix for real land under stock sea when heights are off (stock's opaque ocean from orbit covers it). Not seen at the places checked; with `onDemandHeights` the heights' ocean mask covers it inside height coverage.
- The fill ends at the stock shelf edge (40-120 m stock depth). Beyond it the stock sea bed still shows through KSA's ocean at low altitude over deep stock water, if at all; not looked at.
- The fill depth ramp uses stock depth, not the real bathymetry: real shallows over deep stock water get no fill, and vice versa.

## Checks run

- `dotnet build EarthStream.slnx -p:DeployToMods=false`: 0 warnings, 0 errors.
- Bake tests 153/153, Core tests 165/165, Driver `dotnet test` 111 passed, Predict `dotnet test` 74 passed, ShaderCheck `--selftest` all checks passed. No Python touched.
- Game runs (test profile only; screens under `D:\KSAData\screens\`):
  - Before (old rule): `20261215-131615-water-lakes` (Great Lakes brown dunes at 400/50/5 km), `20261215-132738-water-coast` (onDemandStockSea=false: Canaveral brown strip, Starbase brown dunes offshore).
  - Bake-only fix (rule v3, no shader change): `20261215-133941-water-coast`, `20261215-135017-water-coast`: unchanged in game, which led to the detail finding.
  - Diagnosis: `20261215-135745-water-debug` (debugMode=level: imagery resident everywhere), `20261215-135903-water-debug` (detail fade forced to L4-L5: water shows).
  - After (rule v3 + `EsWaterLike`): `20261215-140108-water-coast` (Canaveral strip and Starbase offshore now water), `20261215-140208-water-lakes` (Erie 50 km and 5 km blue; 400 km mostly blue, see known issues).
- The test profile's mod.toml was redeployed with defaults (no debug or fade overrides) before the after runs.
