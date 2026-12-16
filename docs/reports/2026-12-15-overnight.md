# Overnight 14-15 Dec: step 2 (design 10) built

All of design 10 is built, committed on `feature/streaming-engine` (not pushed) and tested in game on the test profile. Detail for review agents: `docs/reviews/step2-code-review.md`.

## What you'll see

Start the game anywhere on Earth: Sentinel-2 imagery fetches and bakes itself as you fly, coarse first, then sharper under you. Around Starbase the NOAA and NAIP aerials also load on demand and fade into Sentinel-2. Nothing big is shipped; it all goes to `D:\KSAData\cache`.

**Window:** Ctrl+Shift+E opens the EarthStream window and the new "EarthStream on-demand" window beside it. Per layer: cached level and wanted level under the camera, pages and MB on disk, queue counters, MB fetched. Buttons: **Delete Sentinel-2 cache**, **Delete aerial cache**, **Delete all caches** (click twice within 5 s). Offline checkbox.

**Main profile:** see "Deploy" below; it may still need your yes.

## Commits (in order)

| Commit | What |
|---|---|
| 8acce18 | 10.1-10.3: COG reader, HTTP range fetcher and caches, projections and datum shift |
| 0260b56 | 10.4: page bake with a Python twin (byte-identical on 6 pages) |
| 6cbffd1 | 10.5-10.6: page cache, Deferred loads, bake scheduler, mod wiring, on-demand window, driver scenarios |
| f1f1e89 | 10.7b: Sentinel-2 tone fitted to NOAA, sea fade, aerials on demand with ladder colour matching |
| 42f8c78 | Performance: coarser overviews, camera-first order with nadir focus, water cache, NAIP fallback, 4 bake threads |
| f93e51d | 10.7: `tools/EarthStream.Prefetch` (area, route, status, delete) for overnight fetching |
| d1431b9 | Keep the Gulf Landsat layer under Sentinel-2 for its sea-bed fill |
| e758c9f | 10.8: GLO-30 heights on demand (off: `onDemandHeights`) |
| 63c4260 | 10.9: Earth Index V7 imagery (`s2Source = "earthindex"`) and USGS 3DEP 1 m heights (`onDemandHeights3dep`), both off |

Gate at the end: build 0 warnings; Bake 145, Core 163, Driver 111, Predict 74; ShaderCheck; pytest 219.

## In game (test profile, all exit 0)

| Run | Result |
|---|---|
| ondemand-europe 01:16 (before the performance pass) | Works, 0 failed, but slow (L7 under the camera at 2 km). Shots hidden by clouds; test profile now has `clouds = false`. |
| ondemand-starbase 01:56 | Sentinel-2 L12 and aerials L13 at 5 km, 0 failed. 1 km oblique: NOAA detail blends into Sentinel-2. |
| ondemand-delete-cache 02:09 | Delete all, then the ground rebakes. |
| Control, onDemand=false 02:14 | Local packs alone: whole sea brown-green. On-demand is better nearshore. |
| heights-pad with onDemandHeights=true 02:26 | OLM-A terrain 2.71 m (unchanged), GLO-30 published 98, failed 0. |

Screens: `D:\KSAData\screens\20261215-*`.

## Known issues

- **Cold loading speed:** this machine's link sustains about 1.5 MB/s. Arriving cold somewhere new, L12 under the camera takes about 30-60 s; during a descent it keeps up (L12 0.6 s after reaching 1 km in the Geneva benchmark). Cached areas are fast. Use the prefetch tool before flights to new places: `dotnet run --project tools/EarthStream.Prefetch -- area --lat .. --lon .. --radius-km 50` (see `scripts/README.md`).
- **Far sea at Starbase:** brown sand-coloured sea beyond about 5 km offshore. Pre-existing (the control run shows it with local packs); not fixed.
- **Sea fade:** an olive band just offshore (real Sentinel-2 sea colour), blocky at L8.
- **Brightness step L8/L9** (120 m mosaic to WorldCover) in some places; one global gain can't remove it everywhere.
- **WorldCover is a 2021 median:** newer buildings missing at 10 m (aerials cover Starbase).
- **Delete all with GLO-30 heights on while landed:** ground can fall back. Heights on demand are off by default.
- Not run in game: Earth Index V7, 3DEP, the prefetch tool against the game's cache.

## Deploy

- Test profile (`C:\Users\Oliver\KSA-TexProfile`): the latest build minus 10.9, with `onDemandHeights=true` from the last run. Redeploy before using it.
- Main profile: backed up to `mods\backup-before-ondemand-20261215` (EarthStream folder and manifest). The copy of the new build was blocked by the permission check at the end of the night and needs your yes. What it does: copy the repo's `mod\` over `mods\EarthStream`, keeping your `safeMode = false`, `heights = true`, `hideGroundObjects = []`; new keys at their defaults (onDemand and aerials on, GLO-30 heights off). KSAStarship untouched.

## Decisions for you

1. Make Earth Index V7 (2025-26, fresher) the default instead of WorldCover 2021? Its TCI clips bright ground (45 % of Nile pixels white).
2. Turn on GLO-30 heights on demand by default after you've flown with it?
3. `delete` in the prefetch tool and the game under-report freed block bytes after a restart (cosmetic).
4. Push `feature/streaming-engine`?
