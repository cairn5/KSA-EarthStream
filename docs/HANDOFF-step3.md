# Handoff: step 3, footprint buildings on demand (design 08 §7)

> **16 Dec, afternoon:** lidar ground, the mesh flicker and fades: `docs/HANDOFF-lidar-fades.md`.
>
> **16 Dec:** newer state, measurements and open decisions are in `docs/reports/2026-12-16-overnight.md`.

Written 15 Dec 2026, at the end of step 2. Branch `feature/streaming-engine`. Read this first, then `docs/research/08-fusion-terrain-design.md` (F3, F10, the tier table), `docs/research/06-buildings-ingame-design.md` (how buildings are drawn today) and `docs/research/10-ondemand-baker-design.md` (the on-demand machinery step 3 should reuse).

## Where things stand

| Design 08 step | State |
|---|---|
| 1. Heights and water at Starbase, KSAStarship branch | Built. KSAStarship `feature/earthstream-ground` is in `C:\Users\Oliver\Code\KSAStarship-earthstream-ground`, level with its `origin` branch, deployed to the main profile, not merged; waiting on Oliver's flight notes. |
| 2. C# baker and on-demand tier | Built (sections 10.1-10.9 plus the gaps below). Review notes: `docs/reviews/step2-code-review.md` and `docs/reviews/step2-gap-*.md`. No deep agent review has run yet. |
| 3. Footprint buildings on demand; image checks at hand-baked sites | **Not started. This handoff.** |
| 4. Props | Cars and tall landmarks drawn, on by default, tested on the test profile on 16 Dec (docs/research/13-props.md). |
| 5. Other launch sites as recipes | Not started (step 2 already gives LC-39A, SLC-40, SLC-4E and Mahia 0.2-0.3 m aerials and a tree mask). |

### Step 2, done on 15 Dec after the overnight build

- **Stutter:** the camera page selection cost ~48 ms a frame low down. Now best-first, no walk under no-data pages, aerial coverage memoised: 19 -> 75-82 fps at 300 m. `frameProbe = true` logs main-thread timing every 5 s.
- **Water:** lakes and offshore strips no longer brown (opaque water fill where stock has land or shallow sea; stock detail dropped where imagery reads as water). `onDemandStockSea`, on.
- **Tree mask:** Meta/WRI 1 m canopy height (CC BY 4.0) thins stock trees in a 15 km window round the camera. `onDemandVegetation`, on by default since the hitch work below.
- **More aerials:** NOAA Emergency Response Imagery at Cape Canaveral (Milton 2024, Ian 2022, 0.25 m) and Vandenberg (2023, 0.3 m); LINZ Hawke's Bay 0.2 m at Mahia (new WebP decoder, NZTM2000, NZGD2000 deformation). France, Netherlands, England, Switzerland, Austria: no usable COGs without a JPEG-in-TIFF decoder (NL/CH/AT) or at all (FR, England).

### In game, 15 Dec afternoon (test profile, tree mask on)

| Run | Result |
|---|---|
| `stutter-low` | 75-82 fps at 300 m (was 19). |
| `water-coast`, `water-lakes` | Lake Erie blue at 50 km; Cocoa and Canaveral offshore water; Starbase 20 km unchanged. |
| `sites-florida` | LC-39A and SLC-40 sharp (NOAA ERI); pads, roads and crawlerway clear of stock trees; trees kept in the scrub and hammocks. |
| `sites-vandenberg` | SLC-4E sharp (NOAA ERI 2023), colour fine, no trees on the pad. |
| `sites-mahia` | LC-1 sharp (LINZ 0.2 m). A hard curved edge in the sea about 1-2 km out where the water fill/aerial ends, and a sand-coloured stock shoal further out. |

Screens: `D:\KSAData\screens\20261215-14*`.

### Known issues carried into step 3

- Florida: stock waves and glint still start at the stock coast, ~2 km out (our water is opaque, the stock ocean surface is not ours).
- Rectangular steps where Sentinel-2 tiles meet the flat water fill (Lake Michigan, Canaveral), and a curved edge in the sea off Mahia.
- `Residency: nothing pinned` warning every session: L5 has ~6,100 pages against a 512-page pin budget, so pages with no resident ancestor show stock while baking. Pre-existing.
- Cold areas take 30-60 s to sharpen at ~1.5 MB/s; after a BakeVersion bump everything rebakes once.
- The low coastal scrub at LC-39A reads < 1 m canopy, so stock shrubs stay there.
- Earth Index V7: built, off by default, never flown by Oliver. Real ground (`onDemandHeights`) and the US lidar over it (`onDemandHeights3dep`) are on by default since 16 Dec.
- The game picks one mesh for the whole planet by the height over the ground straight below, with no margin, so the land flickered over canyon rims. `MeshHold` keeps the finer mesh up to twice its distance (at most 2 km more).
- New buildings and new plants dissolve in (`PartGlowPatch`, `ClutterFadePatch`), with the pattern the game uses between its plants' detail levels.

## First: hitches (Oliver, 15 Dec, after flying the deploy)

**Rule: the mod may only ever improve the experience. Slow loading is acceptable; hitches are not.** A page that arrives late shows its coarser parent; a frame that arrives late is a bug.

**Done 15 Dec (commit 1239eef, deployed to the main profile the same day). Details, causes and numbers: `docs/reviews/step3-code-review.md`.**

- **Budget:** EarthStream's main-thread time per frame, p50 1 ms, p99 2 ms, maximum 12 ms (room for a GC pause). The sweeps in `hitch-sweep` (55 s) and `hitch-vegetation` (50 s once its pages are cached) fail the run when over. Both need `-Set frameProbe=true`.
- **Now:** p50 at most 0.35 ms, p99 at most 1.7 ms, maximum 6 ms. Before: up to 32 hitches per sweep, 504 ms the longest.
- **`onDemandVegetation` is on by default.** A window update costs the main thread at most 0.3 ms (was 23 ms).
- **Rules that keep it so:** bakes run on `BakeThreads` (lowest priority), never the .NET pool, and no `ConfigureAwait(false)` in EarthStream.Bake outside `RangeFetcher`. The main thread never waits for a lock a bake thread takes: use `Post*`, `TryState`, `TryContains`, or read on a pool thread.
- **Open:** one frame of 27-40 ms in the first `hitch-vegetation` sweep, with the tree mask on or off (stock: 26 ms, one run); one of 119 ms in one `hitch-sweep` run. The main thread and the processor were idle in both, so it looks like the GPU or the presentation; not explained.
- **Fixed since:** the pale Indian River lagoon was sun glint in the aerial photos.

## Progress on design 11 (from 15 Dec)

Design: `docs/research/11-ondemand-buildings-design.md`. Notes: `docs/reviews/step3-code-review.md`.

| Step | State |
|---|---|
| Mesh arena, map reader, roads | Built and flown on the test profile. |
| Buildings | Built, flown on the test profile. Open: the first visit to a dense city stutters. |
| Dense plants | Built, flown on the test profile. Open: trees appear at once instead of fading in. |
| Night lights | Built on NASA's 2016 map, flown on the test profile. |
| Photo roofs | Built, flown on the test profile. |
| Building lights (walls, roof lights, real lamps) | Built, flown at night over London and Houston. Hitches not measured yet (review, section 10). |
| AI model | After that: first judge from flights whether it is needed. |

**Where to test** (Oliver, 15 Dec): the game's own launch sites (LC-39A, Vandenberg, Starbase, Kourou, Mahia, Baikonur), London for a dense city, Houston for a spread-out one.

**Before a test flight, fill the cache** with `tools/EarthStream.Prefetch` (`--layers s2,aerial,roads,vegetation,buildings`), then wait 6 s a pose: half the run time. The game must be closed.

## Step 3 goal

Every place gets buildings from maps others already made (F10, relaxed 15 Dec: a small model may refine them), the way every place gets imagery: fetched on demand, baked, cached. At hand-baked sites (Starbase today) our own buildings (lidar roofs, photo materials) win, as the Starbase aerials win over Sentinel-2.

**Design 08's words:** on demand, "existing footprints, generic heights"; F3 "the image wins over OSM... on demand, the image means the existing AI-traced footprints (Overture: OSM plus Microsoft and Google)"; "our own image checks run only at hand-baked sites".

## Oliver's direction for step 3 (15 Dec)

### Vegetation: from the images, fused with the canopy map

- Today's tree mask (Meta/WRI canopy height, one threshold) is the floor. Step 3 should add scrub and trees **from the imagery** so they match the ground under them, with Meta's canopy height giving the height class.
- **Height classes from Meta** (its low values are real information, not noise): e.g. 0.3-1 m low scrub, 1-3 m shrub, 3-8 m small trees, > 8 m trees. Each class maps to a different stock clutter type or density now, and to our own models in step 4.
- **Placement from the image:** per-texel vegetation from the aerial or Sentinel-2 page (greenness/NDVI where there is NIR, texture, shadow) decides *where* within a canopy cell plants stand; Meta decides *how tall*. A fusion is fine; **Meta alone is the fallback** if the image pass is too slow.
- F10 ("no AI in the client") was relaxed on 15 Dec: a small, permissively licensed model may run in the baker. Signal processing (index, texture, thresholds) stays the base and the fallback.

### Buildings: footprints from maps far away, from images close up, with mesh LODs

- **Low detail (far, everywhere):** OSM/Overture footprints, generic heights (design 08), if faster.
- **High detail (close, where aerials exist):** built from the images: the roof outline and colour from the aerial page, the height from 3DEP lidar nDSM where it exists (US) or from tags/area rules. F10 is relaxed: a small detection model may run in the client, with classical image processing and Overture as the fallback.
- **Mesh and texture LODs:** far = a solid block with one colour sampled from the imagery under the roof; middle = generic wall atlas by class; near = the roof textured straight from the aerial photo (the photo is already in the cache, so the roof matches the ground imagery exactly).

### Roads: from OpenStreetMap (Oliver, 15 Dec evening)

- **Wanted in step 3, simple to start, same LOD logic as buildings:** by distance and altitude, everywhere, no hardcoded sites; none high up or far away.
- **Proposed source (for design 11 to confirm):** the OSM road network through Overture's transportation theme, so it shares the buildings' reader, tiling, cache and bake lanes. OSM data is ODbL: same credit and share-alike terms as the footprints. Not overpass-api.de.
- **Proposed first version:** class and width only (major roads first, minor ones closer in), drawn flat on the terrain. Where the aerial already shows the road, it must not be painted over badly: the image wins (F3). How to draw it (baked into the imagery pages, or as a mask in the shader) is for design 11.
- The high-level night lights need the same road data (street lights by class), so build the road layer first.

### Night lights: in step 3, at two levels

Research 03 (`docs/research/03-night-lights-design.md`) already has the shader side: KSA has no surface emissive term, so we add one in our Planet.frag splice, dimmed by atmosphere and cloud for free (they composite after), targets ~0.02-0.3 linear for towns and up to ~1-1.5 for cores and pads, under the bloom threshold.

- **Low level (orbit to ~20 km): NASA Black Marble VNP46A4** (yearly, 15 arc-seconds, about 500 m). Licence: NASA open data, no restriction on redistribution; cite DOI 10.5067/VIIRS/VNP46A4.002.
- **High level (below ~20 km): synthesised from OSM / step 3 data:** street lights along roads by class, lit windows on generated buildings (emissive in the building material, which needs the StaticObject.frag emissive patch research 03 notes), pads and car parks. Scale the synthesised light so each 500 m cell sums to Black Marble's radiance there (radiance-conserving downscale), so the two levels agree when they blend.
- **Distribution to players (no account for them):**
  1. Black Marble needs a free NASA Earthdata login to *download*, but not to redistribute. Oliver creates the account once (only he can); a tool in `tools/` downloads the 2025 VNP46A4 tiles that contain lit land, converts radiance to a log-encoded single-band COG (most of the planet is dark, so it compresses very well; estimate a few hundred MB for the world), with overviews.
  2. Host that one COG publicly and let the client range-read it like Sentinel-2 (cache group `night`, delete button, prefetch tool). Hosting options, all free for open data: **source.coop** (where Earth Index V7 already lives; made for this), AWS Open Data Sponsorship, a GitHub release (2 GB per file limit) or Cloudflare R2 (free egress). Oliver chose source.coop (15 Dec); sign-up is open, but publishing needs beta approval first (docs.source.coop/create-an-account).
  3. Prototype first on NASA GIBS `VIIRS_Night_Lights` (no login, public tiles, but 2016 and tone-mapped, and Starbase reads 0), to build the shader and blending before the real data is hosted.
- Open for Oliver: create the Earthdata account; pick the host; the year to ship (2025) and how often to refresh.

### Step 4 (props) note

Step 4 will need several vegetation types and roof/material types **by biome** (from WorldCover classes, latitude and a climate map such as Köppen-Geiger), not one global set: palms vs pines, desert scrub vs heath, terracotta vs metal roofs.

## The hard constraint (read research 06 §3.1 and the `Bind` notes)

Today's buildings are loaded **before `ModLibrary.Bind(Renderer)`** into the game's shared interleaved vertex and index buffer. That buffer is sized once by the first binder; adding meshes after `Bind` would overrun it (device lost). Research 06 says run-time generation needs either:
1. **An arena reserved before `Bind`:** a large empty mesh in the shared buffer, rewritten at run time (we own its contents; needs a safe write point, e.g. a staging copy at a device-idle or fenced moment). Bounded triangle budget.
2. **Grow and copy** (`Shared.Rebuild` at a device-idle point): heavier, touches game internals.
3. **`GenericMeshRenderer` (80009)** with our own buffers: draws from other buffers but casts no CSM shadows.

Choosing between these is the first decision of step 3, with evidence from the game's decompiled code (ilspycmd is installed) and a small in-game spike. Recommendation to test first: option 1 (arena), because it keeps the game's own `PartModel` path, shadows and materials that Starbase already uses.

## Suggested build order (draft design 11 first, as design 10 was)

0. **Hitches first** (section above): spin scenario, measurements, a per-frame budget enforced by the gate, vegetation hitch-free and on by default.
1. **Design 11** (`docs/research/11-ondemand-buildings-design.md`; drafted 15 Dec, waiting for Oliver's answers to its Q1-Q5): buildings (source, tiling, mesh LODs, draw path, budgets), vegetation from images fused with Meta height classes, and night lights at both levels (data, hosting, shader). Agree it with Oliver before code.
2. **Source:** Overture Maps buildings theme (GeoParquet on S3/Azure; the buildings theme is ODbL as a whole, with Google and Esri rows CC BY 4.0: check the per-source credit lines on docs.overturemaps.org/attribution before release). Needs a reader for GeoParquet by HTTP range (row groups by bbox; Overture partitions spatially). Alternatives: OSM vector tiles, Microsoft Global ML Building Footprints (per-quadkey CSV/GeoJSON), Google Open Buildings (CC BY 4.0 / ODbL). Pick per licence and range-request access; no account.
3. **Heights:** Overture `height`/`num_floors` where present, else a generic rule by class and footprint area (design 08: "generic heights"). Optional later: 3DEP lidar nDSM in the US (we already read 3DEP 1 m for terrain in 10.9).
4. **Bake:** footprints -> LoD1 extrusions (flat roofs; simple gables for small residential if cheap), per page (L15-L16 tiles?), into the cache like imagery pages, with the same scheduler lanes (camera, look-ahead, external) and the prefetch tool.
5. **Draw:** the chosen path; base height from the terrain under each footprint (research 06 §4: datum A), re-sampled when on-demand heights publish.
6. **Precedence:** hand-baked site sets win inside their coverage polygons (exclusions as `tools/buildings/exclusions.json` does for KSAStarship's own objects).
7. **Materials:** one generic atlas (walls by class, roofs by colour sampled from the imagery page under the footprint?).
8. **Window:** "Delete buildings cache" button, counts and levels in the on-demand window; `delete --group buildings` in the prefetch tool.
9. **Image checks at hand-baked sites (F3):** offline only, in `tools/buildings`; can stay hand-drawn polygons for now.

## Stutter while baking (16 Dec)

Every pause of 8 ms or more was .NET's collector, set off by the bakes: with the mod idle on the same route there were none.
Measured on tonight-sweep with an empty cache; single flights vary by several ms in p99, so compare the pause counts.

- **Work arrays** are borrowed (`Scratch`), not made new: 1 to 2 GB a second fell to 20 to 430 MB, and the collector no longer spends half its pause handing memory back to Windows.
- **Short collections** (`GcPacer`, `gcPaceMs = 200`): 31 pauses of 8 ms or more a flight became 3 to 7, the longest 24.7 ms became 13 to 16. They are about 3 ms each, five a second, so the total time goes up (0.7 to 1.1 s in two minutes).
- **No use:** normal priority for the bake threads, keeping memory committed (`GCRetainVM`), a bigger budget (`GCgen0size`: fewer pauses, of 60 to 80 ms).
- **Left:** frames over 25 ms that the probe puts down to the game and not to the collector. Not looked into.
- If it has to be zero: bake in a process of its own.
- `frameProbe` with `predictTelemetry` logs what is being made, by type and size, and the stages of long pauses.

## Stutter while the camera swings (16 Dec)

Scenario `spin` (`scripts/scenarios-spin.json`): the map view spun round the Earth, then fast circles round a point in Houston from 200 m, 2 km and 20 km. Map view is new in the test driver (`"map": true`), and so is circling a point (`"orbit": metres`).

| | Mod off | Before | After |
|---|---|---|---|
| Map view, slowest frame | 22 ms | 322 ms, a third of the frames over 25 ms | 22 to 25 ms |
| Circle at 20 km, slowest 1 % | 14 ms | 25 ms | 20 to 23 ms |
| Circle at 20 km, collector's pauses in 6 s | | 600 ms | 115 ms |

- **Map view.** Each time the ground under the camera jumped, the height windows were filled in on the main thread, 100 to 160 ms a tile. The composer thread does it now. After a jump on the same cube face the old windows stay until the new ones come. Above 2,000 km they do not follow the camera at all, so the ground round the craft is still there when the map closes.
- **Collector.** Objects made for nothing: `Landmark.Is` made one for every building against every mast (what a lambda captures is made when its method begins, not where the lambda is), the car finder one per cell, the datum shift three arrays per texel.
- **City tiles.** Only 16 were kept, while the reach since the houses go out to 8 km needs about 60: the same ones were read again and again. Now 80.
- **Blocks the camera races past** are not begun (`RacesPast`): it would cross their whole range in 2 s, or it is faster than 1.5 km/s and the block only changes shape.
- **Locks.** The main thread no longer waits for the composer or the page selection; it takes its turn a frame later.
- **To see what a slow frame did:** start the game with `KSA_PROFILE_SPIKE_MS=16`, `KSA_PROFILE_SPIKE_MAX=3000` and `KSA_PROFILE_SPIKE_OUT=<folder>` (`run-windowed.ps1 -EnvVars`). The game then writes a table of its own zones for every frame slower than that. A pause of the collector shows as a few ms in a zone that is different every time.

## How to work here

- **Gate (offline, no asking needed):** `dotnet build EarthStream.slnx -p:DeployToMods=false` (0 warnings, TreatWarningsAsErrors), Bake, Core, Driver (`src/EarthStream.Driver/Tests`), Predict tests (`dotnet run --project ...`), `dotnet run --project tools/ShaderCheck -- --selftest`, pytest (`D:\KSAData\venv\Scripts\python.exe -m pytest tools/baker tools/buildings/tests tools/roofs/tests`).
- **Game runs:** test profile only (`C:\Users\Oliver\KSA-TexProfile`): `& .\scripts\deploy-test.ps1 -ModDir .\mod, .\driver-mod -SafeMode false [-Set "k=v,..."]` then `& .\scripts\run-windowed.ps1 -Scenario <name> -TimeoutSec 900` in PowerShell. Oliver said on 15 Dec that test-profile runs don't need asking each time; stop if he says he needs the GPU. **Main-profile deploys always need his yes**, with a backup of `mods\EarthStream` first.
- **Review notes:** one section per build step in `docs/reviews/step3-code-review.md` (files, what it does, review targets, known issues, probable bug sites, shortcuts, checks run), so agents can deep-review later.
- **Never** push anything but this repo's own branches; don't push KSAStarship without asking. Don't use overpass-api.de or rockyweb.usgs.gov.
- Usage: Oliver asked to wrap up at 85 % weekly usage during long unattended runs.

## Oliver's answers (15 Dec)

1. **Where buildings and vegetation appear:** decided by LOD (distance and altitude), everywhere. No hardcoded launch sites; none drawn when high up or far away.
2. **Arena budget:** no view. Measure it in the draw-path spike and propose a number in design 11.
3. **Source:** Overture, provided the mod can ship under MIT. It can: the code stays MIT, the data stays ODbL. Credit Overture, OpenStreetMap and the per-source names in game and README. If we ever host baked or adapted footprint data, that data must be offered under ODbL.
4. **KSAStarship `feature/earthstream-ground`:** merge before step 3, after his flight notes.
5. **`onDemandVegetation`:** on by default once it is hitch-free.
6. **Night lights:** Oliver creates the Earthdata account (urs.earthdata.nasa.gov/users/new); host is source.coop.
7. **F10 relaxed:** shipping a small AI model in the client is allowed and wanted. Design 11 picks the model, its licence, size and runtime; it must never cost main-thread time or cause hitches.
8. **Roads:** from OSM as well; can be simple to start, same LOD logic as buildings.

Still open:

- Night lights: the year to ship (2025 suggested) and how often to refresh.
