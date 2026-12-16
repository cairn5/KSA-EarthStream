# 10 · The C# client baker and the on-demand tier: design

Status: draft, 14 Dec 2026, for Oliver to review. Step 2 of design 08 (F8, F9). Nothing is built yet.

Marks: [V] verified on a real file or live listing (range reads through GDAL, 14 Dec); [D] from the provider's own documentation; [I] inferred, to check during the build.

## Decisions taken with Oliver (14 Dec)

| # | Decision |
|---|---|
| D1 | Design first, then build section by section. Each section adds its notes to `docs/reviews/step2-code-review.md` for a later deep review. |
| D2 | **Nothing big is shipped.** The coarse world base is fetched on demand like everything else. Where nothing is fetched yet, the stock 5 km colour map shows. |
| D3 | **Sentinel-2 10 m is the first on-demand imagery source.** Aerials (NAIP) and 1 m elevation come later. |
| D4 | A **client outside the game** can request tiles ahead of time (for example overnight before flying somewhere new). It shares the baker and the cache with the mod. |

## The idea in one paragraph

A new albedo layer, `ondemand_s2`, is always registered at startup. When the streaming engine asks it for a page that is not in its disk cache, it answers "not yet", queues a bake and the parent page keeps showing. A baker thread fetches only the source blocks that page needs (HTTP range reads of cloud-optimised GeoTIFFs), reprojects them onto the cube-face page, tone-maps them, and writes the page to the cache. The engine is told the page now exists and loads it as usual. Hand-baked layers (Starbase, priority 100) still sit on top; the on-demand layer sits under them (priority 50) and over the old Gulf Landsat layer (10).

## 1. Sources

### Imagery

| Use | Source | Why |
|---|---|---|
| L9..L12 (about 104 m to 13 m texels) | **ESA WorldCover 2021 S2 RGBNIR composite** [V] | The only anonymous, global, 10 m, cloud-free, CC-BY 4.0 Sentinel-2 mosaic found. 1° x 1° tiles in EPSG:4326 (no projection maths), DEFLATE with predictor 2, 1024 px blocks, overviews 2/4/8/16. Yearly median, already cloud-masked. |
| L5..L8 (about 1.7 km to 207 m) | **Sentinel-2 L2A 120 m mosaic** (AWS, `sentinel-s2-l2a-mosaic-120`) [V] | Same mission, CC-BY 4.0. One file per UTM zone and latitude band per band (B04, B03, B02; no true-colour file), DEFLATE, 256 px blocks, overviews to /32. A whole L5 page from WorldCover would need about 16 tiles of overviews (tens of MB); from this mosaic, a few overview blocks. |

URL patterns [V]:

- WorldCover: `https://esa-worldcover-s2.s3.eu-central-1.amazonaws.com/rgbnir/2021/N30/ESA_WorldCover_10m_2021_v200_N30E000_S2RGBNIR.tif` (4 bands B04, B03, B02, B08, uint16, nodata 0, about 700 MB per tile, read by blocks only).
- 120 m mosaic: `https://sentinel-s2-l2a-mosaic-120.s3.amazonaws.com/2020/7/12/32T/B04.tif` (period start date without leading zeros; northern tiles from 12 July, southern from 11 January, as in the local copy).

Rejected, with reasons:

- **EOX Sentinel-2 cloudless:** 2018 onwards is CC-BY-NC-SA (non-commercial, share-alike). No anonymous bucket [D, V].
- **Copernicus Data Space quarterly mosaics:** need credentials [D]. Not usable from a client.
- **Per-scene Sentinel-2 L2A (Element84 earth-search):** current (scenes from 1 Dec 2026 seen [V]), but needs scene search, cloud masking and a many-scene median per area. That is a baker's job, not a client's.
- **Earth Genome Earth Index V7** (CC-BY 4.0, Aug 2025 to Aug 2026, cloud-masked, UTM per MGRS tile [V]): fresher than WorldCover (2021). **Built in 10.9 as an option** (`s2Source = "earthindex"`, off by default). Licence read in full (the source.coop README, 15 Dec 2026): CC-BY 4.0, "only requires attribution", derived from Copernicus Sentinel-2 data; no other terms. Layout [V]: `https://data.source.coop/earthgenome/earthindeximagery-v7/{MGRS}_2025-08-16_2026-08-16/TCI.tif`, 17,849 tiles (listed into `EarthIndexCatalogueData.g.cs` by `tools/baker/earthindex_catalogue.py`), 10980 px of 10 m, EPSG 326xx/327xx, 512 px blocks, DEFLATE without predictor, overviews /2 /4 /8, nodata 0. **TCI is linear, not sRGB:** TCI = clamp((DN - 1000) / 3000 x 255), reflectance 0.3 = 255 (checked on 14RPP against B04: binned means within 1/255). It clips above reflectance 0.3 (8.6 % of red pixels at Starbase, 45 % on the Nile at /8). Tiles overlap by 9.8 km east and south, and overlapping tiles are independent medoids (14RPP against 14RPQ mean |d| 18/255), so they are cross-faded per texel by ground position (`EarthIndexBlend`). Its own gain against WorldCover, (1.025, 0.942, 0.933), the median of six places by `tools/baker/eitone.py` (spread 0.62..1.77).

Known weakness: WorldCover is a 2021 median. New structures (Starbase since 2021) are missing at 10 m; hand-baked layers cover the places where that matters.

The two sources differ in year (2020 against 2021) and processing. Both are surface reflectance, so one tone curve should be close for both [I]. A global per-band gain between them is fitted once offline and shipped as constants (section 4). The switch is at L8/L9 only, which is a level change, not an edge on screen.

**As built (10.7b):** `tools/baker/s2tone.py` fitted the gain mosaic to WorldCover per place on the /16 overviews (median log ratio, 3-MAD rejection): Starbase (0.85, 0.87, 0.89), Frankfurt (0.89, 0.90, 0.87), Alps (1.15, 1.00, 1.09), Nile (0.98, 0.99, 0.98), Paris (0.73, 0.81, 0.79), Manaus (1.25, 1.20, 1.29). The shipped gain is the median, (0.937, 0.943, 0.932) (`ReflectanceTone.Sentinel2Mosaic`). The place-to-place spread is about ±20% (the mosaic is a July 2020 scene choice, WorldCover a 2021 median), so a global gain cannot remove the L8/L9 step everywhere; a coarser ladder rung would (open).

### Water

WorldCover also publishes its 10 m land-cover map, where class 80 is permanent water. That gives a sea and lake mask on demand with no polygons, which the water cut needs (section 4). The 120 m mosaic has no water class; at L5..L8 the stock ocean mask is good enough.

**Verified (10.7b):** the map is in the `esa-worldcover` bucket (not `esa-worldcover-s2`): `https://esa-worldcover.s3.eu-central-1.amazonaws.com/v200/2021/map/ESA_WorldCover_10m_2021_v200_N24W099_Map.tif`, anonymous [V]. 3 x 3 degree tiles named by the south-west corner (multiples of 3), 36000 px square, uint8, EPSG:4326, DEFLATE without predictor, 1024 px blocks, overviews /2 to /64, nodata 0. Ocean inside a land tile is class 80; a tile with no land does not exist (404), which the rule reads as water. Near Starbase the map's water and the RGBNIR NDWI agree on 83% of /16 cells; the map is cleaner and is the one used.

**The rule (`WaterRule`, both layers):** on a fixed global grid of 1/750 degree (about 150 m, the map's /16 overview), `factor = (1 - smoothstep(250 m, 3000 m, dLand) * sea) * smoothstep(0, 1500 m, dNoData)`. dLand is the exact ground distance to the nearest land cell (Felzenszwalb transform, metres per row), dNoData the distance to the nearest 1 degree cell with no Sentinel-2 RGBNIR tile. `sea` is openness: the fraction of 16 rays from the cell that run 15 km over water without meeting land, ramped 0.25..0.4, evaluated every 4th global cell and interpolated. Open sea off a coast sees about half its rays free; Laguna Madre and bays see 2-3 of 16, so enclosed water keeps the photo however far it is from the shore (without openness the middle of Laguna Madre faded, seen in the first L10 preview). The fade replaces the straight edges the review saw: the RGBNIR data ends in a curved swath about 15 km offshore and at straight 1 degree tile edges, both of which now sit where the fade is already 0.

### Elevation (section 10.8)

| Use | Source |
|---|---|
| Everywhere on land | **Copernicus DEM GLO-30** on AWS [V]: 1° tiles, EPSG:4326, float32, DEFLATE with predictor 3, 1024 px blocks, overviews 2/4/8, point-registered (bounds shifted half a pixel). Ocean tiles do not exist (absent = sea). |
| US, option (10.9) | USGS 3DEP 1 m [V]: UTM per project (NAD83, EPSG 269xx), float32, **LZW** with predictor 3 (newer, 512 px COGs) or none (older, 256 px tiles), nodata -999999 or -3.4e38, 10 km tiles with 6 m overlap. Found in our own list of every tile (`lidar_tiles.txt.gz`, made by `tools/baker/lidar_catalogue.py`): the TNM Access API answered 3 of 9 calls on 16 Dec. The seamless S1M product (Albers, 10 km tiles) was checked and not used: partial coverage (none at Starbase or Houston). Built as `onDemandHeights3dep` (on since 16 Dec), L11..L15, priority 60. |

**Vertical datum (10.9).** 3DEP heights are NAVD88; GLO-30 is EGM2008; the Starbase hand bake sets KSA 0 m = NAVD88 + 0.02 m. D = H_NAVD88 - H_EGM2008 is +0.11 m at Starbase and -0.26..+1.36 m over CONUS (Seattle +1.23, Denver +0.71, Miami -0.03; pyproj GEOID18 and EGM2008, `tools/baker/geoid_table.py`, 0.5 degree table). Rule: KSA = NAVD88 + 0.02 - (D - D_Starbase), so 3DEP matches the hand bake exactly at Starbase and sits a constant 0.13 m (D_Starbase + 0.02) above the same surface in GLO-30's convention elsewhere.

Licence note: the Copernicus DEM licence allows free use with attribution [D]. Whether *redistributing* baked heights is allowed was not confirmed. On-demand fetching by each client avoids the question; shipping baked height pages does not.

### Later imagery

NAIP 0.6 m from Microsoft Planetary Computer: anonymous range reads worked on four files [V] although the docs say a SAS token is needed [D]; a free token endpoint answered [V]. DEFLATE with predictor 2, UTM (NAD83). The AWS NAIP buckets are requester-pays [V] and are not used.

## 1b. Aerial photos on demand, and blending them in

Oliver, 14 Dec: the client must also fetch aerial photos like the ones used at Starbase, and blend them smoothly into the coarser layers, and Starbase must not be privileged.

### The ladder of detail

Each level doubles the detail of the one before. Pages run from L5 (about 1.7 km per texel) to L18 (about 0.2 m). Where each source sits:

| Levels | Texel | Source | Where |
|---|---|---|---|
| (none) | about 5 km | stock KSA colour map | everywhere, always |
| L5..L8 | 1.7 km to 207 m | Sentinel-2 120 m mosaic | everywhere |
| L9..L12 | 104 m to 13 m | Sentinel-2 10 m (WorldCover) | everywhere |
| L11..L17 | 26 m to 0.4 m | national aerials (NAIP 0.6 m) | where published |
| L11..L18 | 26 m to 0.2 m | sharper aerials (NOAA 0.25 m) | where published |

So we go up the ladder in steps: coarse satellite, then fine satellite, then aerials. We never jump from the 120 m mosaic straight to aerials, because the 10 m layer is global and always sits under them. The overlap at L11 and L12 is where the aerials fade in.

Today (14 Dec) only the Gulf has a satellite layer (Landsat 30 m, L5..L10), and the aerials exist only at Starbase.

### Colour matching: the same rule everywhere

Oliver, 14 Dec: Starbase is not privileged. Any place gets the same treatment once we have its sources, so nothing about matching may need a per-site file.

**Rule:** each source is matched to the layer directly below it on the ladder, at a coarse scale only. Its own fine detail is kept.

For a texel of source X at ground position p, with B the composite of the layers below X:

    out(p) = X(p) * G(p),     G(p) = clamp( LP_s[B](p) / LP_s[X](p), gmin, gmax )

- LP_s is a low-pass (blur) of scale s in ground metres, computed in linear light, per channel on luminance with a limited chroma correction, as `colourfit.py` does today.
- s is set per rung: about 2 km for the 120 m mosaic over the stock map, about 500 m for the 10 m layer over the 120 m mosaic, about 100 m for aerials over the 10 m layer.
- Both low-passes are computed from **coarser pages**, not from the page being baked: LP at 100 m only needs texels of about 25 m, which is L11 for both X and B. So a page bake reads a few coarse pages of its own source and of the layer below. Those exist first, because coarse levels are baked before fine.
- G is therefore a function of ground position and of data that is the same every time. Pages baked in different runs, at different levels, and in the gutters get the same G, so they meet without seams.
- Changed ground (new buildings since the satellite image, a newer aerial than the one below) must not drag the colour. The low-pass ignores texels where X and B disagree by more than a threshold, as the robust fit does today, and G is clamped.
- One global tone setting per source (reflectance to display colour, §4) carries most of the match. G only fixes what is left locally. If G is often far from 1, the tone setting is wrong, not G.

**Consequence:** the satellite layer is the colour reference everywhere, Starbase included. In December, pulling the aerials towards Landsat made the site 1.2x brighter and warmer than NOAA. That came mostly from Landsat's tone, so the test is whether the Sentinel-2 tone setting gets Starbase close to NOAA's look before G is applied.

**As built (10.7b, `Layers/Ladder.cs`):** G lives on the fixed L11 texel grid of the face (about 26 m). For a page, the L11 window round it (plus 2 x 12 + 4 texels) is filled from the layer below's L11 pages (`IBakeContext.GetPageAsync("ondemand_s2", ...)`) and from the aerial's own L11 resample (memoised). Low-pass: Gaussian sigma 4 texels (about 100 m), radius 12, masked to texels where both are opaque, the aerial's NDWI says land, and (second pass) the texel's ratio is within 1.5x of the first-pass gain (changed ground). G = clamp(luminance ratio, 0.5, 2) times a chroma term (ratio^0.35, clamped to ±8%), pulled to 1 where the mask's support is under 0.3. The footprint feather (250 m) is the ground distance inside the aerial's L11 coverage on the same grid. Every page samples both bilinearly, so G and the feather do not depend on the level that asked (`LadderGainIsLevelIndependent`: identical to 1e-4 on shared texels). At OLM-A the median luminance G of NOAA over Sentinel-2 is 1.00 on the L14 3 x 3 pages (p10 0.85, p90 1.26), 1.005 at L12, 0.96 on the offline fixture: the tone setting carries the match, as intended.

### Alpha (fading in)

Also with no per-site file:

- **Footprint feather:** alpha rises from 0 at the edge of the source's data to 1 at about 250 m inside it. The edge is where the source has no data (nodata, outside every tile), measured in ground metres from the source's own coverage at a coarse level, so it is a function of ground position too.
- **Open sea:** the same `WaterRule` as Sentinel-2 (§1, Water), not `sea_polygons.json`. The aerial's own near-infrared is used only to keep water out of the colour match (below), not for the cut.
- **Between aerials (as built):** finer on top (NOAA 0.25 m over NAIP 0.6 m), composited in linear light, and NOAA is cut inside the override polygons of `tools/baker/config/naip_override_polygons.json` (Pad B, Gigabay: NAIP 2024 wins there, 12 m ramp). This replaces "newer wins" for now because newer-wins would put NAIP 2024 (0.6 m) over NOAA 2022-23 (0.25 m) everywhere they overlap, which is the whole of Starbase: the sharper photo would only show where NAIP has no data. Newer is only better where the ground changed, which is what the polygons mark. A general rule (newer wins where the two differ, finer wins where they agree) is open.

### What stays site-specific

Only the extras that design 08 already allows hand-baked sites:

- hand-drawn overrides where the generic rule picks the wrong photo (today's `naip_override_polygons.json`);
- heights from lidar and sea-bed depths, the pad flatten, buildings with lidar roofs, clutter masks.

These are optional files that sit on top. Without them a place still gets the full ladder.

### Finding sources

A source catalogue lists each source with its coverage, levels, priority and how to find its tiles:

- Sentinel-2 120 m and WorldCover: global, tile names computed from latitude and longitude.
- NOAA Digital Coast imagery: US coasts, one project per area, found from NOAA's project list; each project folder has a VRT listing its tiles with extents [V for project 14632].

**NOAA discovery (10.7b):** there is no complete machine-readable list with extents. The container listing (`?restype=container&comp=list&delimiter=/`) is anonymous and lists every project folder (paginated, names only). Each project folder holds the VRT (1.2 MB for 14632, 691 tiles), a tile-index zip, a URL list, metadata XML and a `stac/` folder with `collection.json` (bbox and dates) and per-tile items. The root `stac/catalog.json` lists only 7 projects (not 14632). So the catalogue is generated offline: `tools/baker/aerial_catalogue.py` reads a project's VRT, checks tile names against their NW corners, and writes `Layers/AerialCatalogueData.g.cs` (tile grid in km, EPSG, epoch, date) plus the override polygons. Adding a project is one more entry in the script.

**NAIP (as built):** the Planetary Computer STAC search is queried per 1/8 degree cell (GET, memoised); the newest item per quarter-quad wins; the epoch is the flight date. The STAC API answers 502 to a request with a Range header, so it goes through a plain `HttpClient`, not the range fetcher. Blob reads are anonymous; on 403 the layer gets a SAS token from `/api/sas/v1/token/naipeuwest/naip` and retries.
- NAIP: contiguous US, found through the Planetary Computer STAC [V].

The catalogue is shipped with the mod and is the same for everyone. Starbase is simply the first place where NOAA and NAIP both cover the ground.

### The two aerials at Starbase

| | NOAA 2022-23 (project 14632) | NAIP 2024 |
|---|---|---|
| URL | `https://coastalimagery.blob.core.windows.net/digitalcoast/BrownsvilleTX_RGBN_2022_14632/2022_<E>e_<N>n_orthomosaic.tif` [V] | `https://naipeuwest.blob.core.windows.net/naip/v002/tx/2024/tx_060cm_2024/<quad5>/m_<id>_<ne\|nw\|se\|sw>_14_060_<date>.tif` [V] |
| Access | Anonymous Azure blob, listing works [V] | Anonymous range reads worked; token endpoint as fallback (§1) [V] |
| Tiling | 3 x 3 km tiles named by the NW corner in UTM metres; VRT, tile-index shapefile and URL list in the folder [V] | Quarter-quads (about 6.8 x 7.4 km) [V] |
| Format | COG, 12000 px, 0.25 m, RGBN uint8, pixel-interleaved, DEFLATE, no predictor, 256 px blocks, overviews to /64 [V] | COG, 0.6 m, RGBN uint8, pixel-interleaved, DEFLATE with predictor 2, 512 px blocks, overviews to /32 [V] |
| CRS | EPSG:6343, NAD83(2011) / UTM 14N [V] | EPSG:26914 (really NAD83(2011)) [V] |
| Licence | CC0 | Public domain |

Two things are new for the client:

- **A real datum shift.** NAD83(2011) is about 1.1 m from WGS84 at Starbase (4 NOAA pixels), and the heights, buildings and pad flatten are baked with the shift. So the client ports `esbaker/datum.py` (99 lines, a time-dependent Helmert transform) and applies it to every NAD83 source, not only at Starbase. As built: epoch 2023.0 for NOAA 14632, the item date for NAIP. The C# L16 page south-east of OLM-A matches the Python page structurally at zero shift (correlation 0.988, peak within 0.01 texel; `AerialNoaaAlignsWithPythonPage`).
- **Volume.** At L18 a 10 x 10 km area is of the order of 3-4 GB of fetched source. That is what the out-of-game client (§7) is for; in flight the camera needs only a small part of it.

### Checks

- C# aerial pages against today's Python pages in `pyramid_h1` for the same keys. They will differ in colour (different reference), so compare structure and alignment exactly and colour only within a tolerance.
- The datum shift against `datum.py` on a grid of points.
- Seam test: neighbouring pages baked in separate runs, gutters compared; and a page against its parent at the next level down.
- Look in game at Starbase: does it keep NOAA's look closely enough with Sentinel-2 as the reference?

## 2. What the client must be able to decode

All of the first build is **DEFLATE** (in the .NET library) plus the TIFF **horizontal predictor 2** (uint8 and uint16) and **floating-point predictor 3** (byte-plane shuffle, then differencing). 3DEP adds **LZW**. No JPEG, ZSTD, LERC or WebP is needed. NAIP on AWS's visualization bucket would need JPEG; it is not used.

The reader must handle:

- classic TIFF and BigTIFF, both byte orders;
- tile offset and byte-count arrays read lazily by range (they are large on 12000 px files);
- the overview IFD chain;
- pixel-interleaved (WorldCover, NAIP) and band-per-file (120 m mosaic) layouts;
- GeoTIFF keys enough to confirm the CRS and the pixel grid (ModelTiepoint, ModelPixelScale, GeoKeyDirectory: EPSG code, PixelIsArea or PixelIsPoint).

Projections: EPSG:4326 (trivial) and UTM on WGS84 (EPSG:326xx and 327xx) for the 120 m mosaic. UTM uses the Krüger series to 6th order (Karney 2011), good to well under a millimetre inside a zone. NAD83 UTM (269xx) is treated as WGS84 for now (about 1 m apart in North America); a datum shift is a later refinement.

## 3. Where the baker plugs in

From the code survey (file and line references are in the review file, section 10.0):

- The layer set is fixed at startup (`LayerCatalog.Open`). The on-demand layer is therefore **always registered**, even with an empty cache, so nothing needs to rescan.
- Albedo layers are composited on the CPU in `LayerStack.Load` by priority, and `CoverageFillSource` fills transparent texels from coarser pages of lower layers. A new layer with `kind = albedo` and priority 50 slots in with no shader change.
- Today a page the source says it lacks goes into the residency's negative cache and is never asked for again (`ResidencyManager.MarkMissing`; `ClearMissing` has no caller).

Changes:

1. **A new load result, `Deferred`**, in Core's `IPageSource` contract: "not available yet, ask again later". The residency keeps the parent page showing and does not put the key into the negative cache. Pages come back into the candidate list when the baker reports them ready (an event drained on the main thread), not by polling.
2. **`OnDemandLayer : IPageSource`.** `HasPage` and `MayHaveData` answer from coverage (land or water tile exists at all, inside L5..L12), not from the cache. `Load` reads the cache; on a miss it queues a bake and returns `Deferred`. It never blocks an IO thread on the network.
3. **Loading the baked page** goes through the existing path (`PageLoader` IO threads, `LayerStack` compositing, upload). Nothing new on the main thread except draining "page ready" events.

## 4. The bake of one page

For page key (face, L, x, y):

1. **Footprint.** Compute the lat/lon bounds of the 256 x 256 texels including the gutter (`docs/format.md` §2). Pick the source by level (table in §1) and the source overview whose pixel is closest to, and no coarser than, the page texel.
2. **Blocks.** List the source tiles and blocks under the footprint. Fetch the missing ones (section 5), decode, apply the predictor.
3. **Resample.** For each texel centre: direction, then lat/lon, then source pixel (EPSG:4326 directly; UTM through the forward projection). Box filter when the source is finer than the texel, Catmull-Rom when it is about the same, as the Python baker does (`esbaker/resample.py`). Work in linear reflectance.
4. **Tone.** Reflectance to display colour: per-band gain, a fixed tone curve, then sRGB. One global curve, fitted once offline against the stock colour map and the existing Gulf Landsat layer, stored in the layer config. As built (10.7b, `tools/baker/s2tone.py`): quantile matching of WorldCover luminance to NOAA at Starbase (713 land cells at about 150 m), gain 2.425, black (0.0200, 0.0152, 0.0089), gamma 1.08, knee 0.55 (`ReflectanceTone.Sentinel2`). The Landsat tone left Sentinel-2 1.6x too bright against NOAA (NOAA/S2 luminance 0.62); the fitted one gives 1.02 (per channel 0.98, 1.05, 0.99). Sentinel-2 keeps slightly less contrast than NOAA (darkest quartile 0.75-0.84, brightest 1.13-1.21). Against the stock map (which is darker and more saturated) the fitted tone is 1.6x brighter at Starbase and Frankfurt, 0.85x in the Alps; the Nile has 2.9% of cells above the knee. A regression fit was tried first and flattened contrast (noise in the predictor); a free black level crushed Manaus. No per-area fitting, because per-area fits make seams between areas baked on different days.
5. **Alpha and water.** Nodata gives alpha 0, so lower layers or the stock map show. At L9..L12, water from the WorldCover map follows the existing sea cut (`esbaker/water.py`: open sea is cut so KSA's ocean shows; lakes and lagoons keep the photo). At L5..L8, no cut.
6. **Encode** as a pack blob (`PackFormat.EncodeRgba`, rgba8-deflate) and write it to the cache.

The Python baker gets a twin of this path for checking (`tools/baker`, a `worldcover` source): every C# page in the tests is compared with the Python page for the same key, as design 08 asks.

Not ported in the first build: per-layer colour fit (`colourfit.py`), coverage feathering (the layer is global, so it has no edge), clutter masks (`tools/clutter`; stock clutter stays as it is outside the hand-baked sites). Each is listed as a known shortcut in the review file.

**Overview choice (as built, after the first in-game run fetched about 1.5 MB per page):** the on-demand bake does not use the offline rule (S = min(ceil f, 4) sub-samples on the level that makes their spacing at most a pixel, which reads a level 2-4x finer than the texel). It takes the coarsest overview whose pixel is at most the texel, m = floor(log2 f), with S = ceil(f / 2^m) (1 or 2) bilinear sub-samples (`Resampler.ChooseFilterCoarse`, twin `choose_filter_coarse`). Previews at L10 and L11 north of Lake Geneva are slightly softer with no visible aliasing. Imagery bytes per page, 3 x 3 pages there, each range counted once: L9 2.96 -> 1.45 MB, L10 3.45 -> 1.43, L11 1.85 -> 0.92, L8 and L12 unchanged (0.54, 1.22; f < 2 there). The 120 m mosaic at L9 would cost 0.30 MB but looks clearly worse (soft, another season, straight-edged artefacts on the lake), so WorldCover stays from L9. WorldCover blocks are 1024 px at every overview, so a block serves many neighbouring pages; per-page cost over a whole area is lower than these 3 x 3 figures.

## 5. Fetching and caching

- **HTTP.** One shared `HttpClient`, HTTP/1.1 range requests, a concurrency cap (default 6), timeouts, retries with backoff on 5xx and network errors, no retry on 4xx. Generic User-Agent naming the mod, nothing about the player. A missing 1° tile (404) is recorded as "no data" for the session.
- **Block cache** (raw fetched bytes, as received): bounded, default 2 GB, least-recently-used. It saves refetching when neighbouring pages share a block (a 1024 px WorldCover block covers about 10 x 10 km, roughly 10 L12 pages).
- **Header cache:** each source file's IFDs and offset arrays, kept on disk, since they are needed for every page of that file.
- **Page cache** (the persistent one): one file per page, `<cacheRoot>\ondemand_s2\f<face>\L<level>\<y>\<x>.espg`, holding a pack blob plus a small header (format version, source versions, tone-curve version, bake time). Written to a temporary name then renamed, so a crash never leaves half a page. Default cap 20 GB, least-recently-used. A version mismatch means the page is rebaked on the next request.
- **Default cache root:** `<dataRoot>\cache` for Oliver; a player's default goes under the game's own user folder [I: pick the folder when the mod is packaged].
- **Offline:** if the network is down, every miss stays `Deferred`, the parent pages and the stock map show, and nothing blocks. A setting turns fetching off entirely.

Budget [I]: a 10 x 10 km landing zone at L12 is 1 to 4 WorldCover blocks of about 4 to 6 MB each (four uint16 bands; the near-infrared band is fetched and thrown away). The whole L5..L8 coarse set for one continent is some tens of MB from the 120 m mosaic overviews.

## 6. Scheduling

- **Sources of work, highest first:** pages the camera wants now (they arrive as `Deferred` loads), then the predictor's look-ahead pages (`PrefetchSet.Entries`, by need time), then the out-of-game client's list.
- **Order inside each:** coarse levels before fine (so the parent exists first), then by need time.
- **Threads:** one baker coordinator plus a small worker pool (default 2, below normal priority), separate from the IO threads, so baking never starves page loads from disk.
- **Back-pressure:** the queue is bounded; on overflow the oldest low-priority bakes are dropped (they will be requested again if still needed).

## 7. The out-of-game client (D4)

A small console tool, `tools/EarthStream.Prefetch`, using the same library and cache:

- `prefetch area --lat 25.99 --lon -97.15 --radius-km 50 --max-level 12`
- `prefetch route` from a list of points (a later version could read a saved flight plan).
- It honours the same caps and can be left running overnight. It exits cleanly and resumes from what is cached.
- It must not run at the same time as the game on the same cache, or both must lock it. First build: a lock file; the second one refuses to start.

## 8. Code layout

- **`src/EarthStream.Bake`** (new, no game references, no NuGet packages): TIFF and COG reader, decoders and predictors, projections, HTTP range fetcher, caches, page bake, scheduler core. Testable without the game, used by both the mod and the prefetch tool.
- **`src/EarthStream.Core`**: only the `Deferred` result and the residency change. Core stays free of network code.
- **`src/EarthStream`**: registers `OnDemandLayer`, wires the scheduler to the predictor, adds settings to `mod.toml`, attribution text in the settings window. The post-build copy and the assembly resolver gain `EarthStream.Bake.dll`.
- **Tests:** `tests/EarthStream.Bake.Tests`, with small fixture TIFFs made by rasterio (each compression and predictor, BigTIFF, both byte orders), plus a few recorded real blocks for an offline test of the whole bake. No test touches the network; one optional "live" check does, run by hand.

## 9. Build order (sections)

| Section | What | Checked by |
|---|---|---|
| 10.1 | TIFF and COG reader, DEFLATE, predictors 2 and 3, LZW | Fixture files from rasterio, byte-exact |
| 10.2 | HTTP range fetcher, header and block caches | Local test server in the tests; one live check by hand |
| 10.3 | Projections: EPSG:4326, UTM | Round trips; published test points |
| 10.4 | Page bake (footprint, resample, tone, alpha, water) plus its Python twin | C# against Python on the same pages |
| 10.5 | Page cache, `Deferred`, `OnDemandLayer` in the mod | Core tests; in game (ask Oliver) |
| 10.6 | Scheduler with camera and predictor work | Core tests; in game (ask Oliver) |
| 10.7 | Out-of-game prefetch client | Offline run against the live sources (asks first if large) |
| 10.7b | Aerials on demand: source catalogue, C# datum shift, NOAA and NAIP bake, ladder colour matching and feathering | C# against today's Python pages; datum against `datum.py`; seam tests; in game at Starbase (ask Oliver) |
| 10.8 | Elevation on demand (GLO-30) into the height layer | Against the Python GLO-30 path |
| 10.9 | More sources: Earth Index V7, NAIP, 3DEP (all off by default) | Offline: MGRS against 25 real tiles, synthetic overlap and zone blends, recorded live pages baked again bit for bit, NAVD88 offset, previews |

Sections 10.1 to 10.4 are offline and need no game. 10.5 is the first that needs an in-game run.

## 10. Open questions for Oliver

1. WorldCover 2021 (older, simplest) first, or go straight to Earth Index V7 (2025-26, needs UTM, overlapping tiles)? This design says WorldCover first. (10.9: both exist; WorldCover is the default, Earth Index is `s2Source = "earthindex"`.)
2. Cache defaults: 20 GB pages, 2 GB blocks. Fine?
3. The local 53 GB 120 m mosaic on D: is no longer needed for the bake (the client fetches the same mosaic). Keep it as an offline reference, or delete it to free D: (now 30 GB free)?
4. Network fetching on by default for players, or opt-in on first start?
5. §1b makes Sentinel-2 the colour reference everywhere, Starbase included. If Starbase then drifts too far from NOAA's look, is a better global Sentinel-2 tone setting the fix (this design's view), rather than a Starbase exception?
6. Once the Starbase aerials are fetched on demand, stop shipping their packs, or keep the packs as an offline fallback?
