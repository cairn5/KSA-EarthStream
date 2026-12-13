# 08 · Data fusion, terrain and site props: design

Status: design only, nothing built. Agreed with Oliver on 13 Dec 2026.

## The idea in one paragraph

Every place on Earth gets the same ladder of detail. Each stage fills in from the best source available for that spot, and falls back to the coarser stage where nothing better exists. Starbase gets no special treatment in the engine. Hand-tuned extras (lidar trees, lidar roofs, cleaned-up imagery) are limited to a few manually baked sites, because that's where players spend their time.

## Decisions

| # | Decision |
|---|---|
| F1 | **Ground belongs to EarthStream.** KSAStarship stops shipping ground (the slab, and the 65 m assumption). Until that branch merges, EarthStream hides the slab (`hideGroundObjects`, done 13 Dec). |
| F2 | **Lidar only at manually baked sites** for now: the six stock launch sites. Everywhere else uses imagery, AI maps and global elevation. |
| F3 | **When sources disagree, the image wins over OSM.** OSM is the fallback where the image says nothing. When two sources disagree, the newer one wins. |
| F4 | **Heights are streamed into the stock mesh** ("idea 2"). The planet mesh is only replaced later, if this proves not good enough. |
| F5 | **Heights and water land together.** Carving the real coast without fixing the sea mask would leave holes, and vice versa. |
| F6 | **Props** (cars, trucks, containers) are our own low-poly models in a few colours. They're placed where the image shows them, else from OSM parking areas. |
| F7 | **KSAStarship work goes on its own branch** in that repo, `feature/earthstream-ground`, merged only when EarthStream's heights are ready. |

## 1. The detail ladder (every area)

| Stage | Imagery | Heights | Buildings | Vegetation |
|---|---|---|---|---|
| Stock | KSA colour map, about 5 km | KSA heightmap, about 2.4 km | none | stock random |
| Shipped base | Landsat or Sentinel-2 composite, 30-50 m | Copernicus 30 m | none | land cover 10 m |
| On demand | Sentinel-2, 10 m | 3DEP 1 m in the US, else 30 m | footprints (image, else OSM), generic heights | canopy height map, about 1 m |
| Hand-baked site | aerials, 0.25-0.6 m, cleaned | lidar ground, 0.5-1 m | lidar roofs, photo materials, props | lidar trees |

"On demand" means the user's client fetches and bakes an area as the camera or the trajectory prediction approaches it, then keeps it on disk. Hand-baked sites are built from a **recipe** (sources, colour fits, fix-up polygons), and the client runs it.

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

**Model.** A segmentation model with a permissive licence (Segment Anything 2, Apache-2.0), run offline at bake time and never in the game. No AGPL detectors (e.g. YOLO) and no non-commercial models, so a free release stays possible.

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
- Migrate saves with craft at Starbase OLM A, or document that they need recovering first.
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

1. Heights and water at Starbase, with the KSAStarship branch (F4, F5, F7).
2. Sentinel-2 on-demand base layer and the client-side baker.
3. Image recognition for buildings and changes (F3).
4. Props (F6).
5. The other five launch sites as recipes.

## What Oliver needs to download by hand

**Nothing right now.** Every source above is public without an account:
- Sentinel-2 and New Zealand's imagery and elevation are on AWS open data.
- USGS, NOAA and NAIP are direct downloads.

Later:
- **Night lights** (NASA Black Marble) need a free NASA Earthdata account. Only you can create it.
- **Image recognition** needs PyTorch and the SAM 2 weights, about 3-4 GB, in `D:\KSAData\venv`. I'll ask before downloading.

## Other launch sites (to confirm when each recipe is written)

| Site | Aerials | Lidar |
|---|---|---|
| Kennedy LC-39A | NAIP | USGS 3DEP |
| Vandenberg SLC-4E | NAIP | USGS 3DEP |
| Mahia LC-1 | LINZ 0.3 m (CC BY) | LINZ Hawke's Bay (CC BY) |
| Kourou ELA-4 | IGN orthophoto (to check) | unknown |
| Baikonur | Sentinel-2 only | none (Copernicus 30 m) |

## Open questions for Oliver

1. **Client-side baker:** rewrite it in C# inside the mod, so users need no Python (recommended), or ship the Python tools?
2. **KSAStarship saves at OLM A:** write a migration, or tell players to recover craft first?
