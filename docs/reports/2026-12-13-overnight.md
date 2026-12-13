# EarthStream overnight report, 2026-12-13

Branch `feature/streaming-engine`, worktree `C:\Users\Oliver\Code\KSA-EarthStream\.claude\worktrees\streaming-engine`. Nothing is committed yet; the orchestrator commits.

**Bottom line:** the streaming runtime (M0, M1, M3 and M4 wiring) builds and passes every offline check. **It has not run in the game.** No deploy and no game launch happened overnight. The game-test step stopped because the approval for the runs reached it only through script-computed text, and your CLAUDE.md requires your direct yes. See section 5.

## 1. What works now (offline evidence only)

| Check | Result |
|---|---|
| `dotnet build EarthStream.slnx -p:DeployToMods=false` (8 projects: Core, mod, Predict, Driver, 3 test projects, ShaderCheck) | 0 warnings, 0 errors |
| `dotnet run --project tests/EarthStream.Core.Tests` | 77/77 pass (Debug and Release) |
| `dotnet test src/EarthStream.Driver/Tests` | 64/64 pass |
| `dotnet run --project tools/ShaderCheck -- selftest` | 36 self-checks pass. All 4 Planet.frag variants (stock, passthrough, overlays, vt) compile through the game's own shaderc, with ray queries off and on |

What the ShaderCheck self-test covers:
- All 5 splice anchors are found exactly once, in order, in the real Core `Planet.frag`.
- The hook targets match the installed KSA.dll by reflection: the `PlanetRenderer` ctor, `ShaderReference.DoLoad`, `UpdateUvOffsets` and `OnPreRender`.
- Anchored checker maths replayed in fp32 near Starbase: worst error 0.17 cm within 5 km, 0.0014 cells on the 1 m checker.
- VT page addressing replayed in fp32: worst 0.005 texel at L18, 0 wrong pages.
- Clip stack against a from-scratch rebuild: 0 mismatches in 6000 lookups.
- **Full engine on the real `D:\KSAData\pyramid`**, camera descending 10 km to 100 m over Starbase:
  - 72 frames, 972 uploads, 98 edge fills;
  - L18 under the camera at 100 m;
  - 0 holes out of 1764 probe points.

What each component delivers:
- **Mod (`src\EarthStream`).**
  - Splices `Planet.frag` at runtime. If an anchor is missing, the compile fails, or another mod owns PlanetFrag, it logs and keeps the stock shader.
  - Passes parameters through the spare tail of the UVOffsets buffer (rows 112..127).
  - Debug views: anchored checker (1/10/100 m), face-uv and page grid, level heat, residency.
  - ImGui window with the injection status, view buttons, sliders and streaming stats.
  - VT runtime: a Harmony prefix on `PlanetRenderer.OnPreRender` streams pages into a bindless sRGB page pool (256 px pages with 4 mips) and a 14-level clip stack of page tables (L5..L18).
  - The shader blends the imagery over the colour map and fades out the biome detail tiling under it.
- **Core (`src\EarthStream.Core`).** Page selection, residency with a pool-aware budget and admission, an incremental page-table updater (0.81 ms/frame against 2.62 ms for a full rebuild in a Release probe), pack and layer reading, and fallback past a corrupt layer.
- **Test infra (`scripts\`, `src\EarthStream.Driver`).**
  - Scripts that create the windowed `KSA-TexProfile`, deploy into it, and run it. Each refuses Documents paths and refuses to start if the game is already running.
  - A driver mod that flies scripted camera poses and takes screenshots.
  - 3 scenarios: `starbase-checker`, `starbase-descent`, `gulf-overview`.
  - Checked end to end against a fake StarMap.exe only.
- **Pyramid layers baked** (all on face 3): `gulf_landsat202507` (L5..L10), `starbase_naip2024` (to L17), `starbase_noaa2022` (to L18, about 0.2 m texels), `night_gibs2016`. The night layer is opened but not streamed yet; night lights are M9.

## 2. Screenshots and previews

There are no in-game screenshots; `D:\KSAData\screens\` does not exist yet.

Offline previews:
- Baker contact sheets, mosaics and seam checks: `D:\KSAData\previews\baker\`
  - `starbase_noaa2022_seams_f3_L18.png`, `starbase_naip2024_mosaic_f3_L14.png`, `gulf_landsat202507_mosaic_f3_L7.png`
  - alignment and orientation: `validation_alignment_starbase_noaa2022.png`, `validation_osm_starbase_noaa2022_L17.png`, `validation_orientation.png`
- Viewer stills, raw sources against baked layers: `D:\KSAData\previews\viewer\`. For example, `pads_noaa.png` against `pads_baked_starbase_noaa2022.png`, and `gulf_landsat.png` against `gulf_baked_gulf_landsat202507.png`.
- Buildings, LoD1 prisms: `D:\KSAData\previews\buildings\` (`oblique_launch_site_lod0.png`, `top_overview_lod0.png`). Output is in `D:\KSAData\buildings\starbase\`.
- LoD2 roofs from lidar: `D:\KSAData\previews\roofs\` (`site_oblique.png`, `megabays_a.png`, `tankfarm_1.png`). Output is in `D:\KSAData\buildings\starbase_lod2\`. These are not yet merged into the buildings generator.
- Point cloud: `D:\KSAData\previews\pointcloud\pada_tower_truecolour.jpg`
- Quick looks: `D:\KSAData\previews\quick\` (`starbase_pad_truecolour_vs_lidar.png`)

## 3. How to look at the data

Run these from the worktree root.

```powershell
# Map viewer: raw sources, baked pyramids, swipe compare, click to probe (face/uv/page per level)
D:\KSAData\venv\Scripts\python.exe tools\viewer\serve.py          # http://127.0.0.1:8765/

# Lidar point cloud (three.js), coloured from the NOAA ortho
cd tools\pointcloud; D:\KSAData\venv\Scripts\python.exe serve.py  # http://127.0.0.1:8766/

# Regenerate the static viewer previews
D:\KSAData\venv\Scripts\python.exe tools\viewer\render_previews.py
```

The map viewer loads Leaflet from unpkg and requests no basemap tiles.

## 4. Not done / known bugs, ranked

1. **Nothing has run in the game.** These are compiled but never exercised:
   - Vulkan: image creation, barriers, mip blits, the R32_UINT bindless alias;
   - the runtime shader splice;
   - Harmony patching `OnPreRender`, which has a `ReadOnlySpan<IViewport>` parameter;
   - the driver's assumptions: how `screenshot 1 warm=N` is parsed, whether free-camera poses stick, the terrain-height query, and time-warp convergence.
2. **Page-gutter overrun can cause seams.** The pool is sampled with the planet's REPEAT, aniso-8 sampler, and the gutter is 8 >> mip texels. In distant views at the L5 clamp, or with a positive `levelBias`, samples wrap to the opposite page edge. Expect a grid at page borders, for example on the Gulf L5 pages from orbit. Fix: a clamp-to-edge sampler, an earlier distance fade, or capping the LOD and bias.
3. **ImGui crash risk.** In `DebugWindow`, `ImGui.End` is skipped if the stats code throws. An unbalanced window stack can hit a native assert, which would crash the game. Fix: call `End` in a `finally`.
4. **The VT runtime ignores `PlanetShaderSwap.IsActive`.** It keeps streaming, about 350 MiB of VRAM plus IO, even when the stock shader is back. It also allocates on the first frame even if the camera never reaches Earth.
5. **Leaks on failure paths.**
   - A partly built `VtGpu` leaks its pool and tables.
   - The layer catalog is not disposed in `Fail()`, or when `Shutdown` races `OpenLayers`.
   - In a niche reload case, `PlanetShaderSwap` leaks two shader modules.
6. **One cube face at a time**, the camera's nadir face. That is fine for Starbase and the Gulf, which are both on face 3; near a face edge the other face draws stock.
7. **The global layer cannot be pinned.** format.md promises L0..L4 pinned, but the global layer starts at L5 (6144 pages). Core pins the coarsest level a layer has, which works for regional layers. See decision 2.
8. **The predictor (`src\EarthStream.Predict`) builds but is not wired in.** Pages are picked for the main camera around the nadir only, so low grazing views get coarser levels at the horizon.
9. **Driver issues.**
   - The sun-angle overshoot is accepted by hour angle (up to 1 h). A 45° target can come out near 57°, and this is not recorded in the result notes.
   - `driver-result.json` is written only at the end, so a timeout loses the per-shot data.
   - `run-windowed.ps1` does not sync stray `mods\` folders into the manifest, so the ConfirmMods dialog can block a run.
10. **Minor.**
    - The deploy guard is a substring test, so 8.3 names or junctions bypass it.
    - The debug window cannot be reopened after its X is clicked.
    - The colour-match comment says "coverage edge" but the match is global; it is off by default.
    - The negative face index truncates wrongly in the shader; this cannot trigger today.
    - `driver-mod\` is not gitignored.
11. **Scale limits for global coverage.** The pack index costs about 130 MiB for full L5..L10 and about 400 MiB more for L11, so a memory-mapped index or an existence bitmask is needed. Not yet built: frustum culling, a RAM page cache, BC compression and zstd.
12. **Rule 1 hygiene.** One comment in `EarthStream.csproj` (the CopyToModFolder note) is a close paraphrase of the KSAStarship csproj. It should be reworded; nothing functional changes.

## 5. Decisions needed from Oliver

1. **Approve the in-game test, and say when.**
   - `docs\reports\resume-state.md` records approval for the night of 12 Dec. The game-test agent did not act on it, because it reached that agent only through script-computed text.
   - Proposed: create and deploy into `C:\Users\Oliver\KSA-TexProfile` (not Documents), then 3 windowed runs of about 5-7 min each, about 20 min in total.
   - Two StarMap processes not started by us (pids 14132 and 29320, started 01:31-01:32) were still running and block `run-windowed.ps1` (exit 4). Close them first, or tell us they are yours to keep.
   - Commands:
     ```
     powershell -ExecutionPolicy Bypass -File scripts\new-test-profile.ps1 -Mods .\driver-mod
     scripts\deploy-test.ps1 -ModDir .\mod, .\driver-mod
     scripts\run-windowed.ps1 -Scenario starbase-checker -TimeoutSec 400   # set debugMode = "checker" in the deployed mod.toml
     scripts\run-windowed.ps1 -Scenario starbase-descent
     scripts\run-windowed.ps1 -Scenario gulf-overview
     ```
2. **Change to `format.md`:** should the global baker also write L0..L4 (2046 small pages, downsampled from L5) so the "never a hole" promise holds?
3. **VRAM budget for the page pool.** The mod default is 1024 pages, about 350 MiB with mips; the Core default is 2048 slots, 512 MiB at rgba8. Which ceiling do you want?
4. **Sun targets in `scenarios.json`.** 45° at Starbase and 40° at Houston cannot be reached in northern winter, so those runs fall back to local noon. Switch them to 30-35°, or keep noon as the expected fallback?

## 6. Suggested next steps

1. With your yes, run the 3 scenarios. Read the log and the validation layers first, then check that the checker squares stay locked to the ground at 300 m and 30 m while panning (the M1 gate).
2. Fix bugs 2-5 (gutter sampler, ImGui `finally`, the `IsActive` gate with lazy allocation, the failure-path leaks), then run the offline gate again.
3. Driver: partial result writes, overshoot measured in elevation, manifest sync before launch.
4. Commit the worktree, add `driver-mod/` to `.gitignore`, and reword the csproj comment.
5. Wire `EarthStream.Predict` into `StreamingEngine.Tick` (M5b), then multi-face clip stacks.
6. Merge the LoD2 roofs into `tools\buildings` (M7), then the global layer L0..L4 once decision 2 is made (M5).
