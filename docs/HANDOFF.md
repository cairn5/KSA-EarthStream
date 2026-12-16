# EarthStream handoff, 14 December 2026

Read this first. Detail lives in `docs/reports/resume-state.md` (running log) and the two design documents named below.

## What EarthStream is

A KSA mod that streams real imagery, and now real terrain heights, onto the stock Earth. It is written from scratch (no code from any other project). Data lives outside the repo under `D:\KSAData`.

## The build plan (design 08, `docs/research/08-fusion-terrain-design.md`)

| Step | What | State |
|---|---|---|
| 1 | Real heights and water at Starbase, with a KSAStarship branch that drops its pad slab | Mostly built, see below |
| 2 | C# baker inside the mod and on-demand loading for any region | Not started. Source imagery for the whole world is downloaded |
| 3 | Buildings from public footprints anywhere | Not started |
| 4 | Generic props (cars, trucks, containers) | Cars and tall landmarks drawn, off by default, tested on the test profile on 16 Dec (docs/research/13-props.md) |
| 5 | The other five stock launch sites | Not started |

Decisions already taken: the ground belongs to EarthStream; two tiers only (on demand for everyone, hand-baked sites as extras); lidar only at hand-baked sites; no AI in the client; no save migration.

## Step 1 in detail (design 09, `docs/research/09-heights-water-design.md`)

How it works: the baker fuses 1 m lidar, 30 m Copernicus, NOAA sea-bed depths and a water outline into one height layer. The mod adds one entry to Earth's terrain modifiers, keeps a camera-centred stack of height windows in one texture for the GPU, and answers physics from the same pages on the CPU. A patch to the ocean shader keeps the real coast as sea from high up.

| Part | State |
|---|---|
| Design, Core, shaders, baker, mod runtime | Done, committed. Offline gate green (build 0 warnings, Core 150/150, pytest, ShaderCheck) |
| Real ground at Starbase | Seen in game on the test profile: pad 2.69 m, real beach and bay |
| Craft resting on the new ground | Seen in game: capsule at rest, situation Landed |
| Real sea-bed depths (NOAA CUDEM) | Baked and in the game data. Not looked at in game |
| Sea from 25 km to orbit | Seen in game: correct |
| Sea from 300 m to 15 km | Was brown sand with a teal rectangle. Fix baked and swapped into the game data on 14 Dec; judged only on the baker preview, not in game. A pale streak within 1 km of the beach remains |
| Pad A levelled at 2.90 m | Baked and in the game data. First outline is the old slab plus 10 m (`tools/baker/config/flatten_starbase.json`), for Oliver to redraw. Not looked at in game |
| KSAStarship branch `feature/earthstream-ground` | Built, 2234 checks pass. Worktree `C:\Users\Oliver\Code\KSAStarship-earthstream-ground`, local only. Masts and apron still at the old slab corners (Oliver's call) |
| KSAStarship on the new ground in game | Deployed to the main profile, never run by me. Oliver is the first test |
| Splashdown (craft floating) | Not shown. The only water drop destroyed the capsule; use a low drop like `heights-rest` |
| Fail-safe drills (missing layer, corrupt page, failed splice) | Not started |
| Code review of the heights build | Not done. The review agent was cut off and made no changes |
| `pad_a_base` building exclusion redraw | Not done |

Known issues: callers of the game's non-accurate height query still see stock ground (the test driver was switched to the accurate one); a straight step in the sea bed along the Rio Grande latitude and at CUDEM's east edge, both under deep water; the predictor ellipse is too tight (79% containment); Mega Bay wall moire.

## What is deployed where

- **Main game profile** (`Documents\My Games\Kitten Space Agency`), 14 Dec about 10:45: EarthStream with `safeMode = false`, `heights = true`, `hideGroundObjects = []`; KSAStarship from `feature/earthstream-ground`. The previous folders are in `mods\backup-before-earthstream-ground-deploy-20261214`. A craft saved at Starbase Pad A before this would hang about 62 m up: recover it first.
- **Test profile** (`C:\Users\Oliver\KSA-TexProfile`): EarthStream with heights on, the test driver, KSAStarship (old copy) disabled.

## Data on `D:\KSAData` (not in git)

- `pyramid_h1`: what the game reads with heights on. Height layer `starbase_heights` (CUDEM depths, Pad A levelled) and the imagery rebaked with the sea kept and the sea colour fix.
- `pyramid_blend3`: imagery used when heights are off.
- `raw\global\s2_mosaic120_2020`: Sentinel-2 120 m world mosaic, 611 tiles, 53 GB, CC-BY 4.0. Nothing bakes it yet.
- `raw\elevation\noaa_cudem`: two CUDEM tiles.
- `work\`: baker scratch (about 20 GB) and two backups of earlier height pages.
- D: is nearly full (about 26 GB free). A 104 m world bake is about 65 GB of pages and does not fit; a 207 m one (about 16 GB) does.

## Rules for whoever continues

- Ask Oliver before every game run and every deploy, saying what runs and how long. A yes covers one run.
- Never push anything but this repo's own branches; the KSAStarship branch is local and its remote is Oliver's.
- Offline gate before any commit that touches code: `dotnet build EarthStream.slnx -p:DeployToMods=false`; `dotnet run --project tools/ShaderCheck -p:DeployToMods=false -- selftest`; `dotnet run --project tests/EarthStream.Core.Tests`; `D:\KSAData\venv\Scripts\python.exe -m pytest tools/baker tools/buildings/tests tools/roofs/tests -q`.
- Game tests: `scripts\deploy-test.ps1` then `scripts\run-windowed.ps1 -Scenario <name>` on the test profile. Scenarios for heights: `heights-pad`, `heights-drop`, `heights-rest`, `heights-coast`, `heights-splash`.
- Oliver runs close to his plan's usage limits: check usage before large agent runs.

## Suggested next steps

1. Oliver's flight on the main profile: note what is wrong with KSAStarship on the new ground (spawn height, tower seat, lights, catches) and with the sea below 15 km.
2. Decide the mast and apron positions and the Pad A outline; rebake the flatten.
3. Splashdown test and the fail-safe drills.
4. Code review of the heights build.
5. Then step 2: bake the world mosaic at 207 m for all six cube faces, and start the in-mod baker.
