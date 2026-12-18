# Handoff, 17 December 2026

## Ground at 50 cm (18 December 2026, morning)

Both plates drawn with `generate.py --tiles 3` (0.5 m a pixel, about 8 minutes a site for facility and relief). Starbase: concrete edges on the mapped line with a little sand drifted on, no roads inside the fence, no rubber on the concrete (only a faint dust haze), wheel ruts on the sand tracks. LC-39A: grass in broad sections of colour and length, no mowing stripes; its building set re-prepared so the mound takes the new albedo. Installed on the main profile at 0cf4d38: `D:/KSAData/sitegen/starbase`, `sitegen/lc39a`, `buildings/lc39a`; previous copies in `D:/KSAData/backups/before-0cf4d38-20261218`. No DLL change, no bake version change.

## Starbase in use, cars and fence (17 December 2026, night)

Later (23:00, 48338f4): the H of equipment frames left out and the triangle made a wedge; flown on the test profile and the building set installed on the main profile. Previous set: `D:/KSAData/backups/before-48338f4-20261217/buildings/starbase_merged2`.

Starbase was redone from a newer picture Oliver sent (lined up on the map; layout only, no pixels used): paving in the north, dirt in the south and the southern block, a sandy haul road round them, worn ground with stains and faint tracks drawn by the model (seed 61), cars on the roadside cars of the streamed photo, two car parks, 34 containers, and a chain-link fence with gates. Flown by day on the test profile (`D:/KSAData/screens/20261217-223715-smoke`), no errors. Not flown at night. **On the main profile since 22:42 (bf3e49a)**, at Oliver's yes: the mod and `sitegen/starbase`. To go back: `~/KSA-ModBackups/EarthStream-before-bf3e49a-20261217/EarthStream` as the mod folder and `D:/KSAData/backups/before-bf3e49a-20261217/sitegen/starbase` as `D:/KSAData/sitegen/starbase`. Starbase's levelled ground was not redone for the new east edge (up to 20 m wider there).

Also new: Mods > EarthStream in the game's menu, cache sliders in the on-demand window (saved in `<cacheRoot>/user-settings.json`), and a release README. Not yet seen in the game by eye: the menu entry (the log says it is added). Before release: a LICENSE file, and a newer city picture for the README (`docs/images/city.jpg` is from 15 Dec).

## Starbase, floodlights and the water tower (17 December 2026, late)

**Start here.** Starbase's launch site is made the way LC-39A was, with [the same steps](new-site.md). Flown on the test profile by day and night. **The main profile has it since 20:02 (90d270b)**, at Oliver's yes; no flight there yet.

### What is there

- **Starbase:** the fenced site of 2026, 600 by 450 m, finished. Two pads, each a plain concrete circle of 40 m radius. Concrete in the north and in the southern block, gravel in the expansion, a loop road inside the fence, links to both pads, the mapped runoff pond as real water.
- **Ground:** `level.py` levels the site to 1.95 m and the pads to 2.90 m, where Pad 1 already was. The survey of 2018 had a six metre heap under Pad 2 and ponds. `mod/Ground/starbase` is rebuilt from it.
- **Left out:** Pad 2's tower and half-built mount, and the trenches. The stock pad at "Starbase OLM A" is detached at run time (`PadPosePatch.Circles`). KSAStarship's four masts and their lights hang on that object, so they go with it. Oliver wants them gone.
- **Floodlights:** `sitegen/<site>/pads.json`, masts in `Landmark.cs`, light in `Night/PadLights.cs`. LC-39A uses its six mapped ones, Starbase 12 made up.
- **Water towers** of 60 m and more are a ball on six braced legs.

### Sources

Map of 12 December 2026 (OpenStreetMap). Sharp aerial of 14 October 2024 (NAIP, 60 cm), two years behind the site. Sentinel-2 of 1 December 2026 shows the whole fenced area filled, to the mapped fence. Ours, not the map's: the loop road, the links, the joints of the circles, Pad 2's exact centre (32 m from its tower, as at Pad 1), the split of concrete and gravel, all levels but Pad 1's, and Starbase's lights.

### Flights (19:35 to 19:51, test profile)

Night `D:/KSAData/screens/20261217-194440-smoke`, day `20261217-194740-smoke`. A rocket of about 30 m stood still on both pads, its lowest point on the ground within a centimetre. No error from EarthStream.

Not seen: a rocket of 120 m in the lights (the beam reaches it by its angles), the site from orbit, KSAStarship's own tower and mount on the new pad, an old save with a craft on the stock pad (it would load up to 2 m above the ground), the factory 3 km inland, which is as it was.

### The install

The DLL, `sitegen/lc39a`, `sitegen/starbase`, `buildings/lc39a`, `buildings/starbase_merged2` and `pyramid_h1/starbase_heights` belong together, and went in together. The live copies under `D:/KSAData` were compared file by file with `D:/KSAData/work/sites-next`. No bake version changed, so the page cache stays.

To go back, with the game closed: put `~/KSA-ModBackups/EarthStream-before-90d270b-20261217/EarthStream` back as the mod folder, put the four folders in `D:/KSAData/backups/before-90d270b-20261217` back in their places, and take `D:/KSAData/sitegen/starbase` away.

The main profile has a newer KSAStarship (c9f8f03) than the test profile flew with, and its `pyramid_h1` also has the old local photo layers, which the test profile's did not.

## LC-39A finished, and a bake for any site (17 December 2026, night)

Asked by Oliver: no launch towers, no building site, pipes without steps, water and plants as on the rest of the map, colours that meet the terrain, and all of it general.

- **Towers:** both left out, with the shelter and cap on the newer one.
- **Building site:** drawn finished, as grass with pads under what the map shows. The map still tags the area as under construction (way 1218943724, edited 4 April 2026); its tanks, pipes and trench are mapped. This is a choice, not a survey.
- **Pipes:** one smooth climb each along the bare earth.
- **Water:** six mapped ponds are cut to 1.5 m below sea level in the embedded survey, so the game's water fills them. Nothing else in the survey moved.
- **Plants:** heights from the 2018 to 2019 lidar replace the streamed plant map within a kilometre of the plate. The streamed map reads almost nothing in the Cape's woods.
- **Mound, ramps and trench:** one hand-made model of flat faces that follows the lidar, after Oliver saw the trench "messy" and lidar's own edges "jagged". It is 1 cm off the survey in the median and under 30 cm for 94 % of it, walls left out. At the two west corners and the west shoulder it is up to about a metre off.
- **Roads:** pads and dead ends in the finished works are joined up. The links are ours, not the map's.
- **Colour:** the plate takes the streamed photo's colours class by class and ends softly at the compound. The mound takes the plate's.
- **Resolution:** 12.5 cm a texel (25 before) in BC7, for the same 171 MB on the GPU.
- **General:** `sitegen/sites/<name>.json` for the tools; the game draws the nearest `sitegen/*/site.esmat`.

The new assets are staged in `D:/KSAData/work/sites-next` (its `raw` is a junction to `D:/KSAData/raw`: never delete through it). They are live since 90d270b (above). This build needs the new `site.esmat` (version 3); without it LC-39A shows the streamed photo. **Install the DLL, the plate, the plants and the buildings together, after Oliver's yes.**

### The flights (18:16 to 18:57, test profile)

Pictures: `D:/KSAData/screens/20261217-182119-smoke` (pipes, ponds, woods, whole site) and the last `20261217-18*-smoke` (mound and trench). The capsule stood still at 14.10 m every time and the log has no error from EarthStream. Oliver watched them and said "this will do for now on 39a".

`deploy-test.ps1` takes `-ModDir .\mod` from the folder PowerShell was started in, not from the script's own or after `Set-Location`. Started elsewhere it installs another checkout's build without a word: give full paths, and compare the installed DLLs with the built ones.

Not looked at: the site by night, from orbit, with a whole rocket, or beyond the mask of plants.

## Bundled launch-site ground: built and flown on the test profile (17 December 2026, evening)

The ground of the Cape and Starbase now ships with the mod in `mod/Ground` (46 MB) and is in use from the arming frame, without a network. It flew on the test profile and the cliff at LC-39A is gone (see "The flight"). **The main profile has it since 17:18 (19d232a)**, at Oliver's yes; he has not reported a flight on it yet. Backup: `~/KSA-ModBackups/EarthStream-before-19d232a-20261217/EarthStream`. The page version numbers of both builds are the same.

### What was asked, and what is there

Oliver asked for 20 x 20 km at 5 m, and 1 m across the launch complexes, with nothing moving after a spawn.

| | Cape | Starbase |
|---|---|---|
| Source | USGS 1 m lidar, 30 m ground below it | the hand-made `starbase_heights`, cut out |
| Square | 20 x 20 km at L13: 5.5 m east-west, 4.9 m north-south | the same: 5.7 x 5.2 m where the layer has lidar |
| Fine | L15 (1.4 x 1.2 m) round LC-39A, LC-39B, SLC-41, SLC-40, SLC-37; LC-39A keeps its embedded 1.0 m survey on top | L15 round Pads A and B and the production site |
| Coarser parts | no lidar over open water (42 % of the square) | about 42 % of the square is at 11 or 23 m: the sea and Mexico |
| Layers | `ondemand_3dep` 440 pages, `ondemand_glo30` 52 | `starbase_heights` 338 pages, fading out 10.0 to 10.5 km from Pad A |

L15 is the finest level the height atlas has, so 1.0 m everywhere would need another grid like the survey's.

### How it works

- **No new format and no early sampling hook.** The Cape's pages are the very ones the game bakes for itself, under the same layer names, published in `OnDemandHeights.Configure`. Streaming finds them there and adds only finer ones beside them. `BundledGround` (Core) opens the folder; its pages win over the page cache for good.
- **Why no hook before arming:** all 12 logs that reached arming show exactly one height call between the load and arming, and a spawn makes at least four. Craft are placed after arming. If a game update changes that, the arming line in the log says so ("N more before arming").
- **Starbase** is a layer of its own (priority 100). It is left out when `heightsPyramid` has the full `starbase_heights`, as on Oliver's PC, so nothing changes there for him. Without a pyramid folder the heights now install all the same.
- **Guards are per layer now.** A craft holds back a page only if that page's layer can change the ground it stands on (`HeightField.ShieldedAbove`). This replaces the Cape exception of f773bcb, and 30 m pages no longer wait for a craft on lidar.
- **Saves:** a note still names every page near the craft. A load restores the layers from the top down, so a craft on the LC-39A survey no longer has the coast round it taken away. Shipped pages that an old save takes back return once the craft has gone.
- Setting `bundledGround` (on). Needs `onDemand`, `onDemandHeights`, and `onDemandHeights3dep` for the Cape's lidar.

### Evidence

- All 5 page files kept from the 16:31 flight are identical to the shipped pages, so the page numbers in players' caches are unchanged.
- 2108 random land points at the Cape against the raw lidar: median +0.03 m (the datum step), 5th to 95th percentile -0.10 to +0.17 m.
- Pad A reads 2.90 m. The crop equals the full layer at the same level everywhere inside the square.
- Four corners from a cold start: under 1 ms. Only the page indexes stay in memory (16 bytes a page).
- Core 230, Bake 220, Predict 74, Driver 121, Python 284 and ShaderCheck pass. `BundledGroundTests` reads the shipped files.

### Rebuild

Only when the lidar or 30 m bake changes (compare `builderVersion` in `layer.json` with the cache's) or the sites in `tools/EarthStream.Prefetch/Bundle.cs` do. About 70 s for the Cape and 6 s for Starbase. Never give it the game's cache folder.

```powershell
$tool = 'tools/EarthStream.Prefetch'
dotnet run --project $tool -- bundle --site starbase --out mod/Ground --layer D:/KSAData/pyramid_h1/starbase_heights
dotnet run --project $tool -- bundle --site cape --out mod/Ground --cache-root D:/KSAData/work/ground-bundle/cache --local D:/KSAData/raw/launch-surveys --local USGS_1M_17_x53y317_FL_Peninsular_FDEM_2018_D19_DRRA.tif=D:/KSAData/raw/lc39a/dem/ground.tif
```

### The flight (17:10, test profile, empty page cache, network on)

Pictures and log: `D:/KSAData/screens/20261217-171039-smoke`. Flown with the driver's save tour (`EARTHSTREAM_SAVE_TOUR`, see `SaveTour.cs`), which can now make a craft, hold a tilted camera and take pictures.

- LC-39A from the view of the cliff screenshot, 4 s after a capsule was put on the pad with the game's own placing code: flat ground beyond the fence, no wall. The same after a minute. No pages were held.
- The capsule did not move by a centimetre in 85 s at LC-39A (14.10 m) and 68 s at SLC-40 (6.67 m) while about 200 MB of height data came in.
- At SLC-40 39 finer pages waited for the capsule and went in once it had left. A save made there loaded at the same height.
- One error: the height function threw while the save loaded, for a craft without a position yet (NaN). It came from the survey of 09f2098, was caught, and is fixed since, with a test. The fix has not flown.

### Not seen in the game yet

1. The network off. The lidar was in place before any of it was fetched, so nothing suggests a problem.
2. Starbase's shipped ground: this PC uses the full layer. Point `heightsPyramid` at a folder that does not exist to see it. The tour's move to Starbase did nothing after the load, so no craft stood there.
3. An old save at LC-39A from before this build.
4. A whole rocket instead of a capsule.

## Previous incident and deployed baseline

Oliver reports LC-39A appears sunken and the surrounding Cape looks raised and hilly. The latest screenshot shows a continuous steep wall near the edge of the facility. Treat below sea level as a visual report until absolute elevations are checked. Determine which side is wrong. Do not adjust the entire survey vertically or force terrain below the model.

*Before the install above:* the main profile under `~/Documents/My Games/Kitten Space Agency` was verified at **09f2098**. Check `mods/EarthStream/.deployed-from.txt`, mod.toml, DLL and shader hashes and the newest logs before assuming it is still installed. Prior backup is `~/KSA-ModBackups/EarthStream-before-09f2098-20261217/EarthStream`. The separate `~/KSA-TexProfile` had a different ci-release build and uses cache_test. Check the profile and branch before interpreting captures. No deployment or flight permission carries over.

## What changed

- 8d9e99e baseline included the Cape v3 custom structure and prepared Starbase assets. 4abce50 tried deck textures. 8eea005 expanded to the entire facility. 15d885e switched to July 2025 NAIP. e782de4 added cosmetic materials. 76fa8fa integrated them into the shader.
- 62c72de still cut a rectangular bed at 0.6 m. The 16:21 main flight showed a pit around the deck despite full CPU coverage and L14/15 GPU windows. Never reinstate that cut.
- 09f2098 removed the cut and synthetic mound and embedded the larger survey. Offline results were 221 core tests, 132 Python tests and ShaderCheck passing. The new in-game image supersedes that as evidence of a remaining seam. The datum at the launch marker is 3.44 m NAVD88 on the trench floor, 14.14 m at 18 m east and 1.44 m at 80 m east. The 14.1 m game support applies to a separate 16 by 32 m bridge. See `D:/KSAData/sitegen/lc39a/survey-section.png`.

## Latest diagnosis and next test

*Written before the bundled ground. Its guard exception is now the general rule above.*

**f773bcb is pushed, offline tested and awaiting deployment.** The main profile still has 09f2098. The 16:31:18 flight (PID 5184) confirmed survey upload, 3.46 m bare earth and coverage 1.0 at launch. By 16:34:09 the elevation log showed 41.6 MB fetched, 451 3DEP pages published, 177 baked, 17 no-data, zero failed and 249 pending, all 249 held. No logged 403 or 429. This points to publication rather than a provider ban. Copies of the flight log, the screenshot and sampled ESPG files live outside Git in `D:/KSAData/sitegen/cape-evidence-wmiwiko0`. CRC-checked 3DEP L15 at 480, 495, 511, 530 and 750 m east measured 1.79, 2.61, 1.63, -0.30 and 0.21 game metres, all full coverage. A cached page need not be published at runtime.

The 2 km guard protects a resting or low vehicle. PublishBatch compared the winning layer priority against the maximum including itself. The embedded survey (61) could never exceed 61. Nearby 3DEP (60) and GLO-30 (50) pages could remain held while the local survey rendered, exposing the stock landscape around it. The fix checks for a completely published survey with the entire 100 m protection disc inside its unfeathered interior. Other vehicles, edges, incomplete surveys and the separate save/restore logic retain the old guards. No height or datum was changed. 222 core tests passed including PadGroundTests.CapeProtectsTheCraftWhileLowerPriorityPagesFillTheCoast.

Next, after fresh permission, compare the same view under the new revision. Check held counts and ground beneath the rocket before and after loading. A second low craft may legitimately hold other pages. If the cliff persists, trace per-key publish/coverage near the boundary and compare actual drawn height to the raw survey. The latest screenshot does not establish a negative absolute elevation. Do not claim an in-game fix from offline tests alone.

## Diagnose before changing terrain

1. Find the most recent main flight in `logs/KittenSpaceAgency*.log`. Check Heights armed, survey uploaded, GPU windows, held pages, failures, queued and published counts per provider, 3DEP attachment, exceptions, HTTP status, retries and disk-cache hits. A valid GPU window is not proof of a valid sample. Distinguish imagery counters from height counters. A zero failure count with zero requests cannot prove provider availability.
2. Inspect `src/EarthStream/Heights/OnDemandHeights.cs` layer planning, guard and publication, `HeightRuntime.cs`, `HeightGpu.cs`, `HeightModifier.cs`, `src/EarthStream.Core/Heights/CapeRelief.cs`, `ClipmapComposer.cs` and `mod/Shaders/EarthStreamHeight.glsl`. Compare surveyed heights, cached GLO-30/3DEP, CPU height with coverage, selected GPU texels and stock fallback on matching transects. Include local east offsets 0, 80, 450, 480, 495, 511, 530, 750 and 1500 m, and north/south offsets relative to the grid centre 64 m south of the marker.
3. The embedded terrain is offline. Tile 11 below the header holds the static grid. Flag 16 selects it when all survey pages are published. It blends across the outer 31 m of the square into ordinary clip windows, which can themselves include the survey layer. Check for missing or duplicated coverage, mismatched units, stock fallback, invalid or stale windows, and held pages for a low craft. Compare with raw areas outside the embedded grid in the larger local DEM. Check water masking separately.
4. Respect docs/HANDOFF.md provider constraints. Never run a test against the live cache or purge it. Read logs and inspect cache metadata read-only. Use isolated copies for decoding. Avoid retry loops and prohibited hosts. Keep the 3DEP provider, GLO-30, local survey and imagery sources distinct.
5. Once isolated, test shoreline and slope continuity, launch safety and save restoration. Show evidence before/after. Obtain separate approval for any fresh deploy and any game run.
