# Handoff, 17 December 2026

## Resume here

Oliver reports LC-39A appears sunken and the surrounding Cape looks raised and hilly. The latest screenshot shows a continuous steep wall near the edge of the facility. Treat below sea level as a visual report until absolute elevations are checked. Determine which side is wrong. Do not adjust the entire survey vertically or force terrain below the model.

The main profile under `~/Documents/My Games/Kitten Space Agency` was verified at **09f2098**. Check `mods/EarthStream/.deployed-from.txt`, mod.toml, DLL and shader hashes and the newest logs before assuming it is still installed. Prior backup is `~/KSA-ModBackups/EarthStream-before-09f2098-20261217/EarthStream`. The separate `~/KSA-TexProfile` had a different ci-release build and uses cache_test. Check the profile and branch before interpreting captures. No deployment or flight permission carries over.

## What changed

- 8d9e99e baseline included the Cape v3 custom structure and prepared Starbase assets. 4abce50 tried deck textures. 8eea005 expanded to the entire facility. 15d885e switched to July 2025 NAIP. e782de4 added cosmetic materials. 76fa8fa integrated them into the shader.
- 62c72de still cut a rectangular bed at 0.6 m. The 16:21 main flight showed a pit around the deck despite full CPU coverage and L14/15 GPU windows. Never reinstate that cut.
- 09f2098 removed the cut and synthetic mound and embedded the larger survey. Offline results were 221 core tests, 132 Python tests and ShaderCheck passing. The new in-game image supersedes that as evidence of a remaining seam. The datum at the launch marker is 3.44 m NAVD88 on the trench floor, 14.14 m at 18 m east and 1.44 m at 80 m east. The 14.1 m game support applies to a separate 16 by 32 m bridge. See `D:/KSAData/sitegen/lc39a/survey-section.png`.

## Latest diagnosis and next test

**f773bcb is pushed, offline tested and awaiting deployment.** The main profile still has 09f2098. The 16:31:18 flight (PID 5184) confirmed survey upload, 3.46 m bare earth and coverage 1.0 at launch. By 16:34:09 the elevation log showed 41.6 MB fetched, 451 3DEP pages published, 177 baked, 17 no-data, zero failed and 249 pending, all 249 held. No logged 403 or 429. This points to publication rather than a provider ban. Copies of the flight log, the screenshot and sampled ESPG files live outside Git in `D:/KSAData/sitegen/cape-evidence-wmiwiko0`. CRC-checked 3DEP L15 at 480, 495, 511, 530 and 750 m east measured 1.79, 2.61, 1.63, -0.30 and 0.21 game metres, all full coverage. A cached page need not be published at runtime.

The 2 km guard protects a resting or low vehicle. PublishBatch compared the winning layer priority against the maximum including itself. The embedded survey (61) could never exceed 61. Nearby 3DEP (60) and GLO-30 (50) pages could remain held while the local survey rendered, exposing the stock landscape around it. The fix checks for a completely published survey with the entire 100 m protection disc inside its unfeathered interior. Other vehicles, edges, incomplete surveys and the separate save/restore logic retain the old guards. No height or datum was changed. 222 core tests passed including PadGroundTests.CapeProtectsTheCraftWhileLowerPriorityPagesFillTheCoast.

Next, after fresh permission, compare the same view under the new revision. Check held counts and ground beneath the rocket before and after loading. A second low craft may legitimately hold other pages. If the cliff persists, trace per-key publish/coverage near the boundary and compare actual drawn height to the raw survey. The latest screenshot does not establish a negative absolute elevation. Do not claim an in-game fix from offline tests alone.

## Diagnose before changing terrain

1. Find the most recent main flight in `logs/KittenSpaceAgency*.log`. Check Heights armed, survey uploaded, GPU windows, held pages, failures, queued and published counts per provider, 3DEP attachment, exceptions, HTTP status, retries and disk-cache hits. A valid GPU window is not proof of a valid sample. Distinguish imagery counters from height counters. A zero failure count with zero requests cannot prove provider availability.
2. Inspect `src/EarthStream/Heights/OnDemandHeights.cs` layer planning, guard and publication, `HeightRuntime.cs`, `HeightGpu.cs`, `HeightModifier.cs`, `src/EarthStream.Core/Heights/CapeRelief.cs`, `ClipmapComposer.cs` and `mod/Shaders/EarthStreamHeight.glsl`. Compare surveyed heights, cached GLO-30/3DEP, CPU height with coverage, selected GPU texels and stock fallback on matching transects. Include local east offsets 0, 80, 450, 480, 495, 511, 530, 750 and 1500 m, and north/south offsets relative to the grid centre 64 m south of the marker.
3. The embedded terrain is offline. Tile 11 below the header holds the static grid. Flag 16 selects it when all survey pages are published. It blends across the outer 31 m of the square into ordinary clip windows, which can themselves include the survey layer. Check for missing or duplicated coverage, mismatched units, stock fallback, invalid or stale windows, and held pages for a low craft. Compare with raw areas outside the embedded grid in the larger local DEM. Check water masking separately.
4. Respect docs/HANDOFF.md provider constraints. Never run a test against the live cache or purge it. Read logs and inspect cache metadata read-only. Use isolated copies for decoding. Avoid retry loops and prohibited hosts. Keep the 3DEP provider, GLO-30, local survey and imagery sources distinct.
5. Once isolated, test shoreline and slope continuity, launch safety and save restoration. Show evidence before/after. Obtain separate approval for any fresh deploy and any game run.
