# EarthStream: project handoff, 16 December 2026

Start here. It sets everything built so far against the original plan ([00-plan.md](00-plan.md), 12 Dec) and its revision ([design 08](research/08-fusion-terrain-design.md), 13 Dec). The earlier handoff of 14 Dec is [in the reports](reports/2026-12-14-handoff.md).

## In short

EarthStream is a mod for Kitten Space Agency. It replaces the look and the shape of the stock Earth with real data, fetched, prepared and cached while you fly: photos, ground heights, sea, buildings, roads, plants, parked cars and night lights. It works anywhere on Earth, and Starbase has extra hand-made data on top.

- **Built:** all the streaming, for the whole globe. Steps 1 to 4 of the revised plan are in the game and on by default, with the gaps listed below.
- **Not built:** the four sites after LC-39A (step 5), own hosting of data, sharper night lights, and what a public release needs.
- **The rule above all others** (Oliver): the mod may only ever improve the experience. Slow loading is fine, hitches are not.

## How the plan changed

| Plan of 12 Dec | What happened |
|---|---|
| Bake data offline in Python, ship large packs for the Gulf or the globe | The mod bakes its own pages in C# from public files and keeps them in a cache (20 GB by default). Python is only for hand-made sites. |
| Heights only at Starbase, through the game's decals | Real heights everywhere: own height pages, read by the terrain shaders and by physics. |
| Buildings only at Starbase, made offline | Also made in the game, anywhere, from map data. |
| Starbase first, the globe later | One rule for every place. Hand-made sites only add extras. |
| No AI in the client | Relaxed on 15 Dec, but not built. Advice after the flights: not needed. |

## The original milestones

| # | Milestone | State |
|---|---|---|
| M0 | Project, test profile, test driver, shader checker | Done |
| M1 | Own code in the planet shader | Done. If the game's shader changed, or another mod supplies it, the stock shader stays |
| M2 | Baker, first version | Done, then rewritten in C# (`EarthStream.Bake`) |
| M3 | Streaming core: page pool, cache, selection | Done |
| M4 | Blending | Done: levels blend by distance, pages fade in over 1 s. Some colour steps left |
| M5 | Global imagery | Done on demand instead of as a 60 m download |
| M5b | Loading ahead along the flight path | Done: own predictor, and a corridor along the orbit. The plan to read AFC's published flight plan is not built |
| M6 | Starbase heights | Done, and extended to the globe |
| M7 | Buildings | Done, and extended to the globe |
| M8 | Plants | Done: thinned where they do not belong, filled in where there is forest, 19 plants by biome |
| M9 | Night lights (the first research listed building collision here) | Built on NASA's 2016 map. The 2025 map is not used yet. Buildings have no collision |
| M10 | True global 60 m | Replaced by on-demand loading at 10 m or better |

## The revised steps

| Step | State |
|---|---|
| 1. Real ground and sea at Starbase, with a KSAStarship branch | Built and in the game. The branch `feature/earthstream-ground` in the KSAStarship repo is still not merged |
| 2. C# baker and on-demand loading | Built and in the game |
| 3. Buildings, roads, plants and night lights on demand | Built and in the game. Open: the first visit to a dense city, plants placed from the photo |
| 4. Props | Cars on car parks and tall landmarks built. Trucks, containers and cabins are not in the game |
| 5. The other five launch sites | [LC-39A baked and checked offline](research/14-lc39a.md). Four sites remain. |

## What each part does now

| Part | Source | Notes | Detail |
|---|---|---|---|
| Base imagery | Sentinel-2 world mosaic (120 m), WorldCover 2021 (10 m) | 84 N to 60 S | [design 10](research/10-ondemand-baker-design.md) |
| Aerial photos | US (NAIP, NOAA), Mahia (LINZ), France, Spain, Switzerland, Austria, Netherlands | Not London, Kourou or Germany | [step 2 gaps](reviews/step2-gap-aerials.md) |
| Ground | 30 m worldwide (GEDTM30, GLO-30), 1 m US lidar, hand-made Starbase | All on by default since 16 Dec | [design 09](research/09-heights-water-design.md), [lidar and fades](HANDOFF-lidar-fades.md) |
| Sea and coasts | WorldCover water, sea-bed depths at Starbase | With real ground on, the game's own sea reaches the real coast | [water gaps](reviews/step2-gap-water.md) |
| Buildings | Overture map tiles (OpenStreetMap, Microsoft, Google) | Towers to 8-20 km and houses to 2.5-8 km by memory, photo on the roof, lit at night | [design 11](research/11-ondemand-buildings-design.md), [research 14](research/14-sources-and-building-range.md) |
| Roads | The same maps | Not drawn over aerial photos, which already show them | design 11 |
| Plants | Meta/WRI canopy height, RESOLVE biomes | Florida has palms and pines | [research 12](research/12-biome-plants.md) |
| Cars and landmarks | Aerial photo, map data | No collision | [research 13](research/13-props.md) |
| Night lights | NASA 2016, shared out along roads | Real lamps close up | [research 03](research/03-night-lights-design.md) |
| Saves | | A save loads onto the ground it was made on | commit `747b3a5` |

## What is left, in suggested order

1. **A longer flight by Oliver on this build.** Not flown yet: a landing on lidar ground, fades at night, old saves where lidar now is.
2. **KSAStarship's ground branch.** Needs Oliver's notes: spawn height, tower, masts and apron (still at the old slab's corners), catches. Then merge.
3. **Ground ready before the craft at a launch site.** Built for the Cape and Starbase, whose ground ships in `mod/Ground`, and not flown yet: [handoff](skills/earthstream-launch-sites/references/handoff.md). The other sites still wait for streaming.
4. **Step 5, LC-39A first.** Check the [prepared imagery at both sites](research/site-photo-cleanup.md), placement and timing in flight. The [LC-39A plate](research/14-lc39a.md#lc-39a-visual-model) replaces the stock disc. Verify vessel spawn and clearance on the level deck.
5. **First visits.** A dense city is slow to come and stutters (less since the swinging-camera work, [step 3 notes](HANDOFF-step3.md)). Coarse ground in the far north is slow too.
6. **Night lights, 2025 data.** Needs Oliver's NASA Earthdata account, then hosting.
7. **Hosting on source.coop:** map tiles, night lights, perhaps England's photos. Needs Oliver's account and approval there. Today every player would read straight from the public sources, and some are services with their own terms.
8. **Before a public release:**
   - The plan says MIT, but the repo has no LICENSE file.
   - The README has no credits. The game windows show them. Copy the exact lines from each source, above all for the map data (ODbL).
   - The README still describes the first plan.
   - `dataRoot` in `mod.toml` is `D:\KSAData`, and the hand-made Starbase data is not packaged.
   - Check the terms of each photo service for many users.
   - A deep code review: the notes in `docs/reviews` were written for one, and I found no record that it ran.

## Known faults

- **Canyon walls** look smeared close up, because photos are taken from above.
- **Colour steps** at some borders between sources (120 m to 10 m imagery, flat water fill, off Mahia).
- **Lakes above sea level** have no game water, only colour.
- **Ground detail** still changes in one step, and plants vanish at once when they leave range.
- **A frame of 30 to 50 ms now and then** (about one in three camera sweeps) is the game handing its picture to Windows: it comes as often with the mod off.
- **Open towers** such as the Eiffel Tower are solid blocks.
- **Predictor ellipse** was too tight when last measured (79 % containment, 13 Dec).
- **Splashdown** on the new sea and the **fail-safe drills** (missing layer, corrupt page) have no recorded pass.

## Working on it

**Branches.** Work goes on `feature/streaming-engine` and reaches `main` by pull request. The fix for real ground on coarse pages north of about 49 N, made on its own branch, is in.

**Code**

| Folder | What |
|---|---|
| `src/EarthStream` | The mod: hooks, graphics, windows |
| `src/EarthStream.Bake` | Fetching, baking, cache. No game code |
| `src/EarthStream.Core` | Shared maths, page formats, height rules |
| `src/EarthStream.Predict` | Flight path predictor |
| `src/EarthStream.Driver`, `driver-mod` | Test driver for scripted flights |
| `mod` | What gets installed. `mod.toml` holds every setting, with a comment each |
| `tools` | Offline checks, prefetch, the Python baker for hand-made sites |

**Checks before every commit** (about 3 minutes, no game needed)

```powershell
dotnet build EarthStream.slnx -p:DeployToMods=false
dotnet run --project tests/EarthStream.Bake.Tests
dotnet run --project tests/EarthStream.Core.Tests
dotnet test tests/EarthStream.Predict.Tests
dotnet test src/EarthStream.Driver/Tests
dotnet run --project tools/ShaderCheck -- --selftest
D:\KSAData\venv\Scripts\python.exe -m pytest tools/baker tools/buildings/tests tools/roofs/tests tools/biomes
```

**Test flights** use `scripts/deploy-test.ps1` and `scripts/run-windowed.ps1`, see [scripts/README.md](../scripts/README.md).

**Rules**

- Main-profile installs need Oliver's yes every time, with a backup first. Flights on the test profile (`C:\Users\Oliver\KSA-TexProfile`) do not. Never fly while a game is running that you did not start.
- Never test on `D:\KSAData\cache`. Test deploys use `cache_test`.
- **Page versions.** `Recipe.cs` gives each kind of page a number made from the code behind it. Change that code and every player's pages of that kind are thrown away and made again. If the pages come out the same, prove it by comparing them, then add the number to `SameAs`.
- No retry loops against public servers. `overpass-api.de` has banned this machine, and `rockyweb.usgs.gov` is not to be used.
- Push only this repo's branches. Ask before pushing KSAStarship.
- Finished and tested features are on by default.
- Read the game's shaders from `C:\Program Files\Ahwoo\Games\Kitten Space Agency`; the other folder is an older copy.
- Disk space is short: about 7 GB free on C: and 36 GB on D:.

## Where the detail is

| For | Read |
|---|---|
| Lidar, the canyon flicker, fades | [HANDOFF-lidar-fades.md](HANDOFF-lidar-fades.md) |
| Steps 2 and 3 in detail, Oliver's answers | [HANDOFF-step3.md](HANDOFF-step3.md) |
| The night of 15-16 Dec, measurements | [report](reports/2026-12-16-overnight.md), [its plan](PLAN-night-20261215.md) |
| Photo and height sources for the UK, Europe and New Zealand; how far buildings are drawn | [research 14](research/14-sources-and-building-range.md) |
| Why things are as they are | `docs/research/01` to `14` |
| Notes for reviewers | `docs/reviews` |
| Running log up to 15 Dec | [resume-state.md](reports/resume-state.md) |
