# Handoff: step 3, footprint buildings on demand (design 08 §7)

Written 15 Dec 2026, at the end of step 2. Branch `feature/streaming-engine`. Read this first, then `docs/research/08-fusion-terrain-design.md` (F3, F10, the tier table), `docs/research/06-buildings-ingame-design.md` (how buildings are drawn today) and `docs/research/10-ondemand-baker-design.md` (the on-demand machinery step 3 should reuse).

## Where things stand

| Design 08 step | State |
|---|---|
| 1. Heights and water at Starbase, KSAStarship branch | Built. KSAStarship `feature/earthstream-ground` is local only (`C:\Users\Oliver\Code\KSAStarship-earthstream-ground`), deployed to the main profile, not merged; waiting on Oliver's flight notes. |
| 2. C# baker and on-demand tier | Built (sections 10.1-10.9 plus the gaps below). Review notes: `docs/reviews/step2-code-review.md` and `docs/reviews/step2-gap-*.md`. No deep agent review has run yet. |
| 3. Footprint buildings on demand; image checks at hand-baked sites | **Not started. This handoff.** |
| 4. Props | Not started. |
| 5. Other launch sites as recipes | Not started (step 2 already gives LC-39A, SLC-40, SLC-4E and Mahia 0.2-0.3 m aerials and a tree mask). |

### Step 2, done on 15 Dec after the overnight build

- **Stutter:** the camera page selection cost ~48 ms a frame low down. Now best-first, no walk under no-data pages, aerial coverage memoised: 19 -> 75-82 fps at 300 m. `frameProbe = true` logs main-thread timing every 5 s.
- **Water:** lakes and offshore strips no longer brown (opaque water fill where stock has land or shallow sea; stock detail dropped where imagery reads as water). `onDemandStockSea`, on.
- **Tree mask:** Meta/WRI 1 m canopy height (CC BY 4.0) thins stock trees in a 15 km window round the camera. `onDemandVegetation`, **off by default** (each window update rebuilds Earth clutter).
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
- Earth Index V7, 3DEP 1 m heights, GLO-30 heights: built, off by default, never flown by Oliver.

## First: hitches (Oliver, 15 Dec, after flying the deploy)

**Rule: the mod may only ever improve the experience. Slow loading is acceptable; hitches are not.** A page that arrives late shows its coarser parent; a frame that arrives late is a bug.

- **Seen:** hitches remain when spinning the camera at high altitude or zoomed far out. Possibly worse with `onDemandVegetation = true`.
- **Not yet measured.** The 15 Dec stutter work only covered 300 m flight (`stutter-low`). Do this before step 3 work:
  1. Add a camera-spin driver scenario (heading sweep at 400 km, 50 km and 5 km; also a fast zoom-out). The driver has no continuous motion today; it may need a "sweep" pose type (several headings within one pose, a few frames apart).
  2. Run it with `frameProbe = true`, vegetation off and on. Read the per-section times and the hitch attribution (gc / game / section).
  3. Suspects: page selection at high altitude (the whole disc is in view; every rotation changes the wanted set); upload bursts (16 pages x 256 KB a frame); residency churn and the clip-stack update; `CoverageFillSource` composites; the vegetation window regenerating all Earth clutter on each update (the vegetation agent flagged this; the old mask textures go to the retire queue every update); GC from bake allocations (large-object heap).
- **Then enforce a budget, not just fixes:** EarthStream's main-thread time per frame under ~1 ms steady and ~2 ms worst (p99), checked by a driver scenario that fails the gate when exceeded. Anything over budget gets time-sliced or moved to a worker: adaptive uploads per frame by measured cost, the clutter rebuild split across frames (or the mask updated in place instead of rebuilding Earth clutter), no main-thread work proportional to the number of visible pages.
- **`onDemandVegetation` must become on by default** (Oliver: it is necessary), so its hitch cost has to be removed first.

## Step 3 goal

Every place gets buildings from maps others already made (F10: no AI in the client), the way every place gets imagery: fetched on demand, baked, cached. At hand-baked sites (Starbase today) our own buildings (lidar roofs, photo materials) win, as the Starbase aerials win over Sentinel-2.

**Design 08's words:** on demand, "existing footprints, generic heights"; F3 "the image wins over OSM... on demand, the image means the existing AI-traced footprints (Overture: OSM plus Microsoft and Google)"; "our own image checks run only at hand-baked sites".

## Oliver's direction for step 3 (15 Dec)

### Vegetation: from the images, fused with the canopy map

- Today's tree mask (Meta/WRI canopy height, one threshold) is the floor. Step 3 should add scrub and trees **from the imagery** so they match the ground under them, with Meta's canopy height giving the height class.
- **Height classes from Meta** (its low values are real information, not noise): e.g. 0.3-1 m low scrub, 1-3 m shrub, 3-8 m small trees, > 8 m trees. Each class maps to a different stock clutter type or density now, and to our own models in step 4.
- **Placement from the image:** per-texel vegetation from the aerial or Sentinel-2 page (greenness/NDVI where there is NIR, texture, shadow) decides *where* within a canopy cell plants stand; Meta decides *how tall*. A fusion is fine; **Meta alone is the fallback** if the image pass is too slow.
- F10 ("no AI in the client") still holds: this is signal processing in the baker (index, texture, thresholds), not a model. If a model ever proves necessary, it runs offline at hand-baked sites (F10) or needs Oliver's decision to relax F10.

### Buildings: footprints from maps far away, from images close up, with mesh LODs

- **Low detail (far, everywhere):** OSM/Overture footprints, generic heights (design 08), if faster.
- **High detail (close, where aerials exist):** built from the images: the roof outline and colour from the aerial page, the height from 3DEP lidar nDSM where it exists (US) or from tags/area rules. Same F10 caveat: classical image processing in the client; detection models only offline.
- **Mesh and texture LODs:** far = a solid block with one colour sampled from the imagery under the roof; middle = generic wall atlas by class; near = the roof textured straight from the aerial photo (the photo is already in the cache, so the roof matches the ground imagery exactly).

### Night lights: in step 3, at two levels

Research 03 (`docs/research/03-night-lights-design.md`) already has the shader side: KSA has no surface emissive term, so we add one in our Planet.frag splice, dimmed by atmosphere and cloud for free (they composite after), targets ~0.02-0.3 linear for towns and up to ~1-1.5 for cores and pads, under the bloom threshold.

- **Low level (orbit to ~20 km): NASA Black Marble VNP46A4** (yearly, 15 arc-seconds, about 500 m). Licence: NASA open data, no restriction on redistribution; cite DOI 10.5067/VIIRS/VNP46A4.002.
- **High level (below ~20 km): synthesised from OSM / step 3 data:** street lights along roads by class, lit windows on generated buildings (emissive in the building material, which needs the StaticObject.frag emissive patch research 03 notes), pads and car parks. Scale the synthesised light so each 500 m cell sums to Black Marble's radiance there (radiance-conserving downscale), so the two levels agree when they blend.
- **Distribution to players (no account for them):**
  1. Black Marble needs a free NASA Earthdata login to *download*, but not to redistribute. Oliver creates the account once (only he can); a tool in `tools/` downloads the 2025 VNP46A4 tiles that contain lit land, converts radiance to a log-encoded single-band COG (most of the planet is dark, so it compresses very well; estimate a few hundred MB for the world), with overviews.
  2. Host that one COG publicly and let the client range-read it like Sentinel-2 (cache group `night`, delete button, prefetch tool). Hosting options, all free for open data: **source.coop** (where Earth Index V7 already lives; made for this), AWS Open Data Sponsorship, a GitHub release (2 GB per file limit) or Cloudflare R2 (free egress). Recommend source.coop.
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
1. **Design 11** (`docs/research/11-ondemand-buildings-design.md`): buildings (source, tiling, mesh LODs, draw path, budgets), vegetation from images fused with Meta height classes, and night lights at both levels (data, hosting, shader). Agree it with Oliver before code.
2. **Source:** Overture Maps buildings theme (GeoParquet on S3/Azure, ODbL for OSM-derived rows, CDLA-Permissive-2.0 for Microsoft/Google rows: check the current release's licence text and the attribution it requires). Needs a reader for GeoParquet by HTTP range (row groups by bbox; Overture partitions spatially). Alternatives: OSM vector tiles, Microsoft Global ML Building Footprints (per-quadkey CSV/GeoJSON), Google Open Buildings (CC BY 4.0 / ODbL). Pick per licence and range-request access; no account.
3. **Heights:** Overture `height`/`num_floors` where present, else a generic rule by class and footprint area (design 08: "generic heights"). Optional later: 3DEP lidar nDSM in the US (we already read 3DEP 1 m for terrain in 10.9).
4. **Bake:** footprints -> LoD1 extrusions (flat roofs; simple gables for small residential if cheap), per page (L15-L16 tiles?), into the cache like imagery pages, with the same scheduler lanes (camera, look-ahead, external) and the prefetch tool.
5. **Draw:** the chosen path; base height from the terrain under each footprint (research 06 §4: datum A), re-sampled when on-demand heights publish.
6. **Precedence:** hand-baked site sets win inside their coverage polygons (exclusions as `tools/buildings/exclusions.json` does for KSAStarship's own objects).
7. **Materials:** one generic atlas (walls by class, roofs by colour sampled from the imagery page under the footprint?).
8. **Window:** "Delete buildings cache" button, counts and levels in the on-demand window; `delete --group buildings` in the prefetch tool.
9. **Image checks at hand-baked sites (F3):** offline only, in `tools/buildings`; can stay hand-drawn polygons for now.

## How to work here

- **Gate (offline, no asking needed):** `dotnet build EarthStream.slnx -p:DeployToMods=false` (0 warnings, TreatWarningsAsErrors), Bake, Core, Driver (`src/EarthStream.Driver/Tests`), Predict tests (`dotnet run --project ...`), `dotnet run --project tools/ShaderCheck -- --selftest`, pytest (`D:\KSAData\venv\Scripts\python.exe -m pytest tools/baker tools/buildings/tests tools/roofs/tests`).
- **Game runs:** test profile only (`C:\Users\Oliver\KSA-TexProfile`): `& .\scripts\deploy-test.ps1 -ModDir .\mod, .\driver-mod -SafeMode false [-Set "k=v,..."]` then `& .\scripts\run-windowed.ps1 -Scenario <name> -TimeoutSec 900` in PowerShell. Oliver said on 15 Dec that test-profile runs don't need asking each time; stop if he says he needs the GPU. **Main-profile deploys always need his yes**, with a backup of `mods\EarthStream` first.
- **Review notes:** one section per build step in `docs/reviews/step3-code-review.md` (files, what it does, review targets, known issues, probable bug sites, shortcuts, checks run), so agents can deep-review later.
- **Never** push anything but this repo's own branches; KSAStarship's branch is local. Don't use overpass-api.de or rockyweb.usgs.gov.
- Usage: Oliver asked to wrap up at 85 % weekly usage during long unattended runs.

## Open questions for Oliver

1. Buildings on by default everywhere, or only within N km of launch sites at first?
2. Arena budget: how many triangles / MB of the shared buffer is acceptable?
3. Overture (bigger, mixed licences) or OSM only (ODbL, sparser outside Europe/US)?
4. Merge KSAStarship `feature/earthstream-ground` before step 3, after his flight notes?
5. `onDemandVegetation` on by default once it is hitch-free (Oliver: it is necessary).
6. Night lights: create the NASA Earthdata account; choose the public host (source.coop recommended).
7. If image-based detection proves too weak with classical methods, relax F10 for a small permissive model in the client, or keep models offline at hand-baked sites?
