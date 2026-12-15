# 08 · Data fusion, terrain and site props: design

Status: design, agreed with Oliver on 13 Dec 2026. Revised the same day: two tiers instead of three, a C# baker in the client, no AI in the client, no save migration. Step 1 (heights and water) is designed in `09-heights-water-design.md`.

## The idea in one paragraph

Every place on Earth gets the same treatment: the client fetches the best public source for each spot on demand, bakes it, and keeps it on disk. Where nothing better exists, the coarser level shows. Starbase gets no special treatment in the engine. A few hand-baked sites add extras on top of the same base (lidar roofs and trees, cleaned photos, props), because that's where players spend their time.

## Decisions

| # | Decision |
|---|---|
| F1 | **Ground belongs to EarthStream.** KSAStarship stops shipping ground (the slab, and the 65 m assumption). Until that branch merges, EarthStream hides the slab (`hideGroundObjects`, done 13 Dec). |
| F2 | **Lidar only at manually baked sites** for now: the six stock launch sites. Everywhere else uses imagery, existing AI-made maps and published elevation. |
| F3 | **When sources disagree, the image wins over OSM**, and the newer source wins. On demand, "the image" means the existing AI-traced footprints (Overture: OSM plus Microsoft and Google). Our own image checks run only at hand-baked sites. |
| F4 | **Heights are streamed into the stock mesh** ("idea 2"). The planet mesh is only replaced later, if this proves not good enough. |
| F5 | **Heights and water land together.** Carving the real coast without fixing the sea mask would leave holes, and vice versa. |
| F6 | **Props** (cars, trucks, containers) are our own low-poly models in a few colours. They're placed where the image shows them, else from OSM parking areas. |
| F7 | **KSAStarship work goes on its own branch** in that repo, `feature/earthstream-ground`, merged only when EarthStream's heights are ready. No save migration (it's an alpha): recover craft at Pad A first. |
| F8 | **Two tiers, not three.** On demand is the top tier for everyone: the best public source per spot, as sharp as an average connection can stream. Hand-baked sites are that same base plus extras, colour-fitted to it, so there is no island of sharpness. |
| F9 | **The client baker is C#, inside the mod.** Players need no Python. Python stays as the tool for hand-baked sites. |
| F10 | **Relaxed 15 Dec 2026 (Oliver): the client may ship a small AI model** for buildings and vegetation, under a permissive licence, off the main thread and inside the frame budget. Signal processing and existing maps stay the base and the fallback. The original decision was: **No AI in the client.** Imagery, heights, colour and water are signal processing; vegetation and footprints come from maps others already made with AI. Our own models, if any, run offline at hand-baked sites, and can start as hand-drawn polygons. |

## 1. The two tiers (F8)

| | Imagery | Heights | Buildings | Vegetation |
|---|---|---|---|---|
| **Fallback** (always there) | KSA colour map, about 5 km; shipped 30-50 m base | KSA heightmap, about 2.4 km; Copernicus 30 m | none | stock random, thinned by land cover |
| **On demand** (everyone, everywhere) | national aerials where published (US NAIP 0.6 m, England, France, Netherlands, NZ ...), else Sentinel-2 10 m | 1 m elevation where published (US 3DEP ...), else 30 m | existing footprints, generic heights | canopy height map, about 1 m |
| **Hand-baked extras** (a few sites) | sharper aerials (0.25 m), stale objects painted out | lidar ground, sea-bed depths | lidar roofs, photo materials, props | lidar trees |

- The client fetches and bakes an area as the camera or the trajectory prediction approaches, then keeps it on disk. Players revisit the same places, so the cache pays for itself.
- A hand-bake is fitted in colour to the on-demand layer under it and feathered at its edge. Most of its difference is 3D content.
- Some sharp steps stay, because data stops at borders: at Starbase the US side has 0.6 m aerials and Mexico only 10 m.
- Streaming budget (estimates): 0.6 m aerials at 300 m altitude and 250 m/s need roughly 0.5-1 MB/s. A 10 x 10 km landing zone is about 50 MB. A 50 x 50 km home area is 1-2 GB on disk; the default cache is 20-50 GB.

### The C# baker (F9)

About 3,800 lines of the Python baker need porting (reprojection, resampling, colour fit, water, clutter masks); the pack writer is already C#. New pieces, all written ourselves: a reader for cloud-optimised GeoTIFFs with a JPEG decoder, the map projections and datum shifts, and a range-request downloader with a cache. Roughly 6-8k lines of C#. Every C# page is checked against the Python bake.

## 2. When sources disagree (F3)

There are three kinds of mismatch:

1. **Photo vs OSM (buildings).** Run building detection on the newest photo, then match it against OSM:
   - In both: use OSM's outline and tags, and check them against the image.
   - Image only: build it from the image outline.
   - OSM only:
     - keep it if OSM was edited after the photo was taken (it's new, like the Gigabay);
     - drop it if the photo is newer and shows empty ground there (it's demolished).
2. **Photo vs the 3D world.** The photo shows things that are no longer there, such as the old vertical tanks under today's tank farm, or the tower's shadow and lean painted on the ground. At bake time, we mark those pixels and repaint them with nearby ground texture.
3. **Photo vs photo** (NOAA 2023 vs NAIP 2024). Detect the changes between the two, and let the newer photo win there. This replaces the hand-drawn override polygons we use today.

**Where this runs.** Only offline, at hand-baked sites (F10). It can start as hand-drawn polygons, as today. If we add a model later: a permissive licence only (Segment Anything 2, Apache-2.0), no AGPL detectors and no non-commercial models, so a free release stays possible.

## 3. Newer Starbase aerials

There's nothing public newer than **NAIP, October 2024**, which we have (only one of its two tiles downloaded; I'll retry the second).

- **USGS 2023 Lower Rio Grande ortho:** exists, but it was flown with the lidar in early 2023, the same age as our NOAA photo.
- **NAIP 2026:** Texas is on a two-year cycle, so it has probably been flown this year. It would likely be public early 2027. Unconfirmed.
- **Sentinel-2, 10 m, every few days:** too coarse for buildings, but fine for spotting new large structures and fresh concrete. We'd use it as the change detector between aerial flights.

## 4. Heights and water (F4, F5)

- **Where heights go:**
  1. A height page pool sits next to the imagery pool.
  2. We patch the stock terrain compute shaders to read it.
  3. We patch the game's CPU height function, so physics matches what you see.
  4. The hard part: those shaders have no bindless textures today, so we patch their binding setup.
- **Starbase sources:**
  - lidar ground model, 1 m;
  - NOAA CUDEM topo-bathy, about 3 m, for the lagoon and channel depths, since lidar can't see under water.
- **Water:**
  - Carve below 0 m where the real water is, so KSA's ocean shows.
  - Keep a small gap around sea level so marsh and ocean don't flicker.
  - Patch the game's high-altitude land mask so it doesn't hide the carved water.
- **Estuaries and marshes:** these come from the same data, using the photo's water outline plus CUDEM depth. Below about 1 km altitude the mesh is fine enough. Above that, narrow channels come from the imagery alone.
- **Side effect:** stock trees don't grow below 7 m altitude, so most fake pines at Starbase disappear by themselves.

## 5. KSAStarship branch (F7)

Branch `feature/earthstream-ground` in the KSAStarship repo:

- Remove the slab from the launch site. The mount stands on EarthStream's ground.
- Drop the 65 m assumption (ocean checks, site contact, spawn heights).
- No save migration: document that craft at Starbase OLM A must be recovered first.
- Merge only together with EarthStream's height release.

## 6. Props (F6)

**First set**, modelled from scratch in Blender, low-poly, one shared texture atlas, two detail levels:

| Prop | Colours |
|---|---|
| Car (sedan, pickup, SUV) | white, silver, black, red, blue |
| Box truck, semi with trailer | white, plus 2 liveries |
| Shipping container | 4 colours |
| Portable office cabin | white |

**Placement:**
- **Hand-baked sites:** detect vehicles in the 25 cm photo, place a 3D model with the nearest palette colour, and repaint the flat car out of the photo.
- **Elsewhere:** fill OSM parking areas at a plausible density.
- **Rules:** visual only, no collisions, and none drawn beyond about 1.5 km.

## 7. Order of work

1. Heights and water at Starbase, with the KSAStarship branch (F4, F5, F7). Design 09.
2. The C# client baker and the on-demand tier: aerials and Sentinel-2, then elevation (F8, F9).
3. Footprint buildings on demand; image checks at hand-baked sites (F3).
4. Props (F6).
5. The other five launch sites as recipes.

## What Oliver needs to download by hand

**Nothing right now.** Every source above is public without an account:
- Sentinel-2 and New Zealand's imagery and elevation are on AWS open data.
- USGS, NOAA and NAIP are direct downloads.

Later:
- **Night lights** (NASA Black Marble) need a free NASA Earthdata account. Only you can create it.
- **Image recognition**, only if we add a model for hand-baked sites: PyTorch and the SAM 2 weights, about 3-4 GB. I'll ask before downloading.

## Other launch sites (to confirm when each recipe is written)

| Site | Aerials | Lidar |
|---|---|---|
| Kennedy LC-39A | NAIP | USGS 3DEP |
| Vandenberg SLC-4E | NAIP | USGS 3DEP |
| Mahia LC-1 | LINZ 0.3 m (CC BY) | LINZ Hawke's Bay (CC BY) |
| Kourou ELA-4 | IGN orthophoto (to check) | unknown |
| Baikonur | Sentinel-2 only | none (Copernicus 30 m) |

## Answered on 13 Dec

1. **Client-side baker:** C#, inside the mod (F9).
2. **KSAStarship saves at OLM A:** no migration (F7).
