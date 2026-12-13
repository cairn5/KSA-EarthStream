# EarthStream integration report, 2026-12-13

Branch `feature/streaming-engine` (local only, not pushed). Commits today, on top of `079d803`:

| Commit | Stage |
|---|---|
| `c61b6c5` | M-blend: soft layer edges, colour matching, sea cut, two-class composite (research 04) |
| `0689c13` | M-clutter: thin stock trees, shrubs and grass under imagery (research 05). Research docs 06 and 07 for the next two stages were swept into this commit by mistake. |
| `6e16043` | M-buildings: merged LoD1/LoD2 Starbase set and the in-game building loader (research 06) |
| `378ac30` | M-predict: trajectory prefetch wiring (M5b) and multi-face clip stacks (research 07) |
| `517a5ad` | M-fixes: per-layer clutter strength and the review fixes (this report) |
| (next) | This report and resume-state |

## The headline: none of today's four milestones has been seen in the game

The last in-game evidence is from this morning, before any of the four milestones: starbase-descent at 03:58 and gulf-overview at 05:12. Every builder, every reviewer and this final stage held all deploys and runs. The approval ("Approved for all of today ... You may run the game") reached the subagents only as text written by the workflow script. Oliver's CLAUDE.md asks for his direct yes before every run and every deploy, and quoted script text is not that, so nothing ran. The test profile still has the 03:56 DLLs.

So everything below marked "after" is an **offline** render, replay or measurement. The in-game regression (step 2 of the final stage) has **not** been done, and there are no contact sheets for it. The exact commands are under "Run plan".

## What works now

### Shown in game (this morning, before the integration builds)
- The Planet.frag splice works, and the anchored checker stays on the ground from 1500 m down to 30 m: `D:\KSAData\screens\20261213-035743-starbase-checker\sheet.jpg`.
- Imagery streams with no errors, using Landsat, NAIP and NOAA 25 cm: `D:\KSAData\screens\20261213-035845-starbase-descent\sheet.jpg` (100 km to 50 m), `D:\KSAData\screens\20261213-051202-gulf-overview\` (Houston and the Gulf at 400 km and 50 km).

### Built and checked offline only (offline gate green at `517a5ad`)
- **Gate:** build 0 warnings and 0 errors. Core 121/121, Driver 90/90, Predict 74/74, ShaderCheck selftest all passed (8 Planet.frag variants and 6 clutter compute variants compile through the game's shaderc). pytest: baker 50, clutter 11, prefetch_report 8.
- **Blending (M-blend).** Layer edges fade over about 250 m. Colours are fitted (Landsat to stock, NAIP to NOAA, both aerials towards Landsat near their edges). Layers composite in linear light. The open sea in the photos is cut at the wet-sand line. Detail and base layers form two classes, with the base composited in the shader. Close-up imagery uses Catmull-Rom magnification, and the stock normal, roughness and AO detail are suppressed under imagery. The new pyramid is `D:\KSAData\pyramid_blend`; the old `D:\KSAData\pyramid` is untouched.
  - Renders: `D:\KSAData\previews\blend\seamcheck_sheet.jpg` (old on the left, new on the right, 400 km to 2 km).
- **Clutter (M-clutter + M-fixes).** Baked vegetation masks plus a kill test spliced into the game's two placement shaders thin the stock clutter under imagery. After the fix, each layer also has a strength (see below).
  - Previews (imagery | density | Grass keep | Tree keep, white = stock kept): `D:\KSAData\previews\clutter\pyramid_blend_starbase_noaa2022_clutter_L14.jpg`, `...\pyramid_blend_starbase_naip2024_clutter_L14.jpg`, `...\pyramid_blend_gulf_landsat202507_clutter_L7.jpg`.
- **Buildings (M-buildings).** 501 Starbase buildings (147 LoD2 roofs, 354 LoD1 prisms), 868 meshes in 20 tiles at `D:\KSAData\buildings\starbase_merged`. All 868 load through the game's own glTF loader offline. They are placed on the game's terrain. **They now ship off** (`buildings = false`) until one windowed run has passed.
  - Previews: `D:\KSAData\previews\buildings\oblique_build_site_merged_lod0.png`, `...\top_launch_site_merged_lod0.png`.
- **Prediction and prefetch (M-predict).** The vehicle's path and impact are predicted from the accelerometer, and pages are prefetched along that path. The clip stack has three sticky face slots, and the shader picks the cube face per fragment.
  - Offline engine replay: 100 % of the L11-L18 impact pages are resident at T-10 s, against 0 % without the predictor. That is a straight vertical drop with a perfect model, so it proves the plumbing, not prediction accuracy.

## Before / after for the morning's visible problems

"Before" is the in-game 05:15 state. "After" is offline only.

| Problem | Before (in game) | After (offline) | Confidence |
|---|---|---|---|
| (a) Hard rectangular edges and colour jumps between NAIP, NOAA and Landsat | `...\035845-starbase-descent\03-olm-a-5km-nadir.png`, `04-...1500m` show the NOAA/NAIP rectangles and a purple NAIP marsh | `D:\KSAData\previews\blend\5km-starbase_new.png`, `1500m-starbase_new.png`, `3km-south-flats_new.png`: the rectangles are gone, edges fade over ~250 m, the marsh is a natural green | Good offline. The shader half (base composite, colourMatch) is not seen in game. |
| (a) Straight north/east edge of the Gulf Landsat box at 400 km | `...\051202-gulf-overview\01-houston-400km-nadir.png` | `D:\KSAData\previews\blend\400km-houston_new.png`: the box fades into the stock map | Good offline. Near its edges Landsat is pulled down by a gain of about 0.45 and may look dull. |
| (b) Cyan/teal photo sea drawn on KSA land | descent 03/04 (teal band east of the beach) | `D:\KSAData\previews\blend\starbase_noaa2022_seacut.jpg`, `5km-starbase_new.png`: the photo sea is cut at the wet sand | **Partial.** Under the cut, the offline render shows stock **land** colour (beige) for about 6 km offshore, because KSA's coast is 3-5 km east of the real one (datum A). The beach is now a long, straight, sharp line against flat stock. Whether the game's ocean surface covers that is unknown. |
| (c) Dense stock pines over the tidal flats and the industrial site | descent 04/05 (1500 m, 300 m) | Clutter masks: under NOAA and NAIP, trees keep 6 % and grass 25-28 % of stock on average (ShaderCheck measures this on the real masks) | Offline only. The kill-test pipeline, the bindless fetch and regeneration have never run in the game. |
| (c') Clutter stripped across all of South Texas (review major, new in M-clutter) | n/a | Fixed in `517a5ad`: Landsat strength 0.4, so trees keep 63 % and grass 78 % under Landsat (was 7 % and 45 %). Compare the Tree panel in `...\pyramid_blend_gulf_landsat202507_clutter_L7.jpg`. | Measured offline. The step in clutter density at the Landsat edge is now at most 40 %. |
| (d) The 50 m shot looks soft | descent 06 (50 m) | Catmull-Rom magnification at the finest level, replayed offline to 1.1e-5 against the 16-tap form | Not seen in game. |
| (e) Stock circular launch pad over the real site | descent 05/06 | Left alone (game content) | As decided |

## What M-fixes changed (`517a5ad`)

1. **Per-layer clutter strength (the review major).** The shipped Tree policy (cap 0.30, density 0.55-0.95) would have removed about 93 % of the trees across the whole 800 km Landsat footprint, because Landsat's mean density there is 0.36.
   - **Formula:** each layer now has a strength s. Under full coverage the mod keeps `1 - s·(1 - cap·smoothstep(lo, hi, R))` of the stock clutter.
   - **Where s lives:** it is carried in directory texel 2r+1 .w (GLSL and C# replay), written by `tools\clutter` into `clutter.json`, and can be overridden in mod.toml with `clutterLayerStrength = { layer = s }`.
   - **Values:** aerials 1, Landsat 0.4. Landsat was re-baked into both pyramids, and the stale preview was regenerated.
   - **Docs:** format.md §3b and tools/clutter/README updated.
2. **Smaller clutter fixes:**
   - A null spliced pipeline now falls back to stock.
   - A mask load that times out or fails is remembered, so later placements no longer each wait 20 s on the render thread. It logs once.
3. **deploy-test.ps1:**
   - `-SafeMode False` used to write `safeMode = False`. That is invalid TOML, so the mod fell back to defaults: the old pyramid, and every `-Set` key dropped. The value is now lower-cased.
   - `-Set` passes `{...}` and `[...]` values through as written.
4. **Buildings ship off** until a windowed buildings run passes. Their meshes join the game's shared mesh buffer at boot, and a failure there is outside the mod's fail-soft.
5. **Predictor:**
   - A cancelled run is no longer reported as an error.
   - Impact coverage uses the body radius.
   - Telemetry is never written into the mod folder.
6. **Shader:** the bilinear tap is skipped when the Catmull-Rom weight is 1.
7. **Licence:** `sea_polygons.json` carries the ODbL / OpenStreetMap credit.

The predictor review's "major" was the missing in-game test of the multi-face shader. A code change cannot fix that; it needs the run plan below.

## Still wrong, ranked

1. **No in-game evidence for any of today's milestones.** M-predict changed how every fragment is addressed: per-fragment face choice, whole-face L5/L6 tables, an L12 cap on unanchored faces. It could break the imagery that worked at 05:15. Until starbase-descent and gulf-overview are re-run, the safe working state is `079d803`.
2. **Datum A coastline.** With the photo sea cut away, 3-6 km of KSA land east of the real beach shows stock land colour, behind a sharp, straight beach line. The game's ocean may or may not draw over it. The proper fix is datum B (moving KSA's coast), which is not scheduled.
3. **Clutter is tuned offline only.**
   - The Tree cap of 0.30 under the aerials means even dense real vegetation keeps at most 30 % of the stock trees.
   - Landsat 0.4 is a judgement call.
   - The masks load once per session, so a re-bake needs a restart.
4. **Aerial coverage ends about 500 m north of OLM-A** (26.00 N). North of that the 250 m feather fades into soft Landsat L10. This is the extent of the data, not a blending bug.
5. **Landsat near the box edges is darkened** (stock gain of about 0.45), and NOAA at Starbase is now warmer and lighter. Both are matters of taste, and neither has been seen in game.
6. **Performance is unmeasured.**
   - Imagery: up to about 40 pool taps and 4 table walks per fragment.
   - Clutter: the kill test in placement.
   - Buildings: 8,704 terrain samples at 300 per frame.
7. **Buildings are unverified in game.**
   - Axis order and the default-texture fallback are unconfirmed (they could come out flat white).
   - The Starfactory LoD2 roof is jagged.
   - Two prisms overlap at Pad 2.
   - The horizon test is not conservative beyond the 40 km cap.
   - The tank-farm pose frames Pad 2's tanks.
8. **Predictor evidence covers the plumbing only** (vertical drop, perfect model). Known small bugs are left as they are:
   - the rails-gravity gate has the wrong sign;
   - the flowBody sign does not match its documentation;
   - switching vehicles in flight logs a false "impact".
9. **The seamcheck `max_step_L` metric is dominated by the coastline** and does not measure seams. Judge the seams by eye.
10. **Review minors still open:**
    - The engine replay does not run over `pyramid_blend` with B = auto.
    - The Landsat borrowed waterline can step where the aerial grid ends.
    - Design test-plan items: ΔE transects, a level-consistency test, waterCut "all".
    - Building terrain sampling has no time budget.

## Decisions needed from Oliver

1. **A direct yes for the in-game regression**, in the chat of the session that will run it. Roughly 50-60 minutes of game time, one game at a time, test profile only. Plan below.
2. **Which pyramid ships.** After a good in-game pass, point the shipped `pyramid` at `D:\KSAData\pyramid_blend` (or replace `pyramid`). It still points at the old bake.
3. **Datum B.** Should moving KSA's Starbase coastline be scheduled? It is the only real fix for the stock-land strip and the straight beach line (problem b).
4. **Taste calls:**
   - Landsat clutter strength 0.4.
   - The Tree cap of 0.30 under the aerials.
   - The NAIP fit: a brightness-balanced gain with no offset, which deviates from the design. The design's gain+offset turned the marsh purple.
   - The warmer NOAA.
5. **Data:** more NAIP or NOAA coverage north of 26.00 N, so the aerials don't end just past OLM-A.
6. **Buildings:**
   - Force LoD1 for the Starfactory if its roof looks bad in game.
   - When to do M7b (the site texture atlas).
7. **Face-edge test:** bake a synthetic face-edge layer (research 07, Q3), or accept the debug-view check.

## Run plan (held; each line needs Oliver's yes)

From the worktree root. Only `scripts\deploy-test.ps1` and `scripts\run-windowed.ps1`, into `C:\Users\Oliver\KSA-TexProfile`. If run-windowed exits 4 because StarMap or KSA is running, wait and check again every 60 s, for up to 30 minutes.

| # | Command | Time | Check |
|---|---|---|---|
| 1 | `deploy-test.ps1 -ModDir .\mod, .\driver-mod -SafeMode true` | ~1 min | |
| 2 | `run-windowed.ps1 -Scenario smoke -TimeoutSec 180` | ~3 min | boots, splice active |
| 3 | `run-windowed.ps1 -Scenario starbase-checker -TimeoutSec 400` | ~5-7 min | checker still locked, 1500 m to 30 m, with the two new Planet.frag anchors |
| 4 | `deploy-test.ps1 -ModDir .\mod, .\driver-mod -SafeMode false -Set "pyramid=D:\KSAData\pyramid_blend"` | ~1 min | |
| 5 | `run-windowed.ps1 -Scenario starbase-descent` | ~6-7 min | no box edges; sea = game ocean (not photo, not beige); NOAA/NAIP continuous; sharp at 50 m; no pine forest on the flats; frame time |
| 6 | `run-windowed.ps1 -Scenario gulf-overview` | ~5 min | Landsat box fades, not dull; clutter at the Landsat edge; multi-face shader has not regressed |
| 7 | step 4 with `-Set "pyramid=D:\KSAData\pyramid_blend,clutterMask=false"`, then starbase-descent | ~8 min | clutter A/B |
| 8 | step 4 with `-Set "pyramid=D:\KSAData\pyramid_blend,buildings=true"`, then `-Scenario starbase-buildings` | ~7 min | buildings drawn, upright, on the ground and on their footprints |
| 9 | step 4 with `-Set "pyramid=D:\KSAData\pyramid_blend,predictTelemetry=true"`, then `-Scenario prefetch-drop`; then `predict=false` and `-Scenario prefetch-drop-control` | ~12 min | impact pages resident before arrival; `tools\prefetch_report` A/B |
| 10 | `-Scenario face-edge` (with `debugMode=faceuv` set) | ~4 min | imagery or debug view continuous across the cube edge |

After each run: make a downscaled contact sheet per scenario and look at it. Compare 5 and 6 with the 03:58 and 05:12 sheets.

## Next steps

1. Get the yes and run the plan. Fix what it shows, starting with any regression from the multi-face shader.
2. Tune clutter (cap, Landsat strength) and the Landsat edge gain from the in-game shots. Measure frame time with the debug-window toggles (bicubic, base composite, clutter).
3. Decide on datum B. Until then, consider extending the stock ocean colour into the sea-cut region, so the beige strip does not show.
4. Buildings: first run, then M7b.
5. Predictor: a replay with horizontal velocity and a mismatched model; fix the three small predictor bugs listed above.
