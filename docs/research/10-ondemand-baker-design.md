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
- **Earth Genome Earth Index V7** (CC-BY 4.0, Aug 2025 to Aug 2026, cloud-masked, UTM per MGRS tile [V]): fresher than WorldCover (2021). Kept as the first upgrade (section 10.9). The tiles overlap and are in UTM, and the licence rests on a third-party page that should be read in full first.

Known weakness: WorldCover is a 2021 median. New structures (Starbase since 2021) are missing at 10 m; hand-baked layers cover the places where that matters.

The two sources differ in year (2020 against 2021) and processing. Both are surface reflectance, so one tone curve should be close for both [I]. A global per-band gain between them is fitted once offline and shipped as constants (section 4). The switch is at L8/L9 only, which is a level change, not an edge on screen.

### Water

WorldCover also publishes its 10 m land-cover map in the same bucket, where class 80 is permanent water [I: check the `v200/2021/map/` prefix and its compression]. That gives a sea and lake mask on demand with no polygons, which the water cut needs (section 4). The 120 m mosaic has no water class; at L5..L8 the stock ocean mask is good enough.

### Elevation (section 10.8)

| Use | Source |
|---|---|
| Everywhere on land | **Copernicus DEM GLO-30** on AWS [V]: 1° tiles, EPSG:4326, float32, DEFLATE with predictor 3, 1024 px blocks, overviews 2/4/8, point-registered (bounds shifted half a pixel). Ocean tiles do not exist (absent = sea). |
| Later, US | USGS 3DEP 1 m [V]: UTM per project, float32, **LZW** with predictor 3, nodata -999999. Not seamless across projects; the newer S1M product is to check. |

Licence note: the Copernicus DEM licence allows free use with attribution [D]. Whether *redistributing* baked heights is allowed was not confirmed. On-demand fetching by each client avoids the question; shipping baked height pages does not.

### Later imagery

NAIP 0.6 m from Microsoft Planetary Computer: anonymous range reads worked on four files [V] although the docs say a SAS token is needed [D]; a free token endpoint answered [V]. DEFLATE with predictor 2, UTM (NAD83). The AWS NAIP buckets are requester-pays [V] and are not used.

## 1b. Hand-baked sites fetched on demand (Starbase aerials)

Oliver, 14 Dec: the client must also fetch the aerials used at Starbase itself, and blend them smoothly into the coarser layers. Today they are baked offline from files on D: and shipped as packs.

### The two Starbase aerials

| | NOAA 2022-23 (`starbase_noaa2022`) | NAIP 2024 (`starbase_naip2024`) |
|---|---|---|
| URL | `https://coastalimagery.blob.core.windows.net/digitalcoast/BrownsvilleTX_RGBN_2022_14632/2022_<E>e_<N>n_orthomosaic.tif` [V] | `https://naipeuwest.blob.core.windows.net/naip/v002/tx/2024/tx_060cm_2024/<quad5>/m_<id>_<ne\|nw\|se\|sw>_14_060_<date>.tif` [V] |
| Access | Anonymous Azure blob, listing works [V] | Anonymous range reads worked; token endpoint as fallback (§1) [V] |
| Tiling | 3 x 3 km tiles named by the NW corner in UTM metres; the folder also has a **VRT listing every tile with its extent**, a tile-index shapefile and a URL list [V] | Quarter-quads (about 6.8 x 7.4 km), found by listing or through the Planetary Computer STAC [V] |
| Format | COG, 12000 px, 0.25 m, 4 bands RGBN uint8, pixel-interleaved, **DEFLATE with no predictor**, 256 px blocks, overviews to /64 [V] | COG, 0.6 m, 4 bands RGBN uint8, pixel-interleaved, **DEFLATE with predictor 2**, 512 px blocks, overviews to /32 [V] |
| CRS | EPSG:6343, NAD83(2011) / UTM 14N [V] | EPSG:26914 (NAD83 / UTM 14N; really NAD83(2011)) [V] |
| Licence | CC0 | Public domain |

Nothing new is needed to decode them: both are within §2. Two things are new for the client:

- **A real datum shift.** At Starbase, NAD83(2011) is about 1.1 m from WGS84 (ITRF2014 at epoch 2023). That is 4 pixels of NOAA, and the heights, buildings and pad flatten are all baked with the shift. So the client must port `esbaker/datum.py` (99 lines, a time-dependent Helmert transform); treating NAD83 as WGS84 (the shortcut in §2 for later NAIP elsewhere) is not good enough here.
- **Volume.** At L18 (about 0.2 m) a 10 x 10 km area is of the order of 3-4 GB of fetched source. That is what the out-of-game client (§7) is for. In flight, the camera only ever needs a small part of it.

### Why the blend cannot simply move into the per-page bake

Today's smooth blend (research 04, `esbaker/colourfit.py`) is built from fields computed over the whole site:

- NAIP gets a robust global colour fit to NOAA, plus a 60 m low-pass gain field near NOAA's edge and the cutouts.
- The coarse layer (Landsat) is pulled to the aerials at low frequency (luminance 400 m, falling back to 3 km, limited chroma), extrapolated outwards and faded over 20 km. The aerials are never pulled to the coarse layer: when they were, the site came out 1.2x brighter and warmer than NOAA.
- Alpha is coverage x a 250 m footprint feather x the open-sea cut x the NAIP cutouts. The sea cut uses the aerials' own near-infrared waterline plus `sea_polygons.json`.
- The open-sea sand fill along the beach lives in the coarse layer, from its own field (`[sea_fill]` in `layers.toml`).

Each of these needs pixels from far outside the page being baked (a 3 km low-pass, a 20 km taper, the distance to the footprint edge). A client that bakes one page at a time from fetched blocks cannot compute them.

### Design: a site recipe plus fetched pixels

Split a hand-baked site in two:

1. **The recipe**, made offline by the Python tools (F9: Python stays the tool for hand-baked sites) and shipped with the mod. It holds everything that needs the whole area, and it is small:
   - source list: URL patterns or the tile index (from NOAA's VRT, NAIP's STAC), CRS, datum and epoch, bands, levels, priority, attribution;
   - colour: the global fit coefficients, and the low-pass gain fields as small coarse grids (they are smooth by construction: 60 m, 400 m and 3 km sigmas), in ground coordinates;
   - alpha: the footprint as polygons (the feather is a distance to them, cheap per texel), the cutout polygons, the sea polygons and the waterline threshold;
   - the gain field that pulls the **on-demand Sentinel-2 layer** to the aerials around the site, with its 20 km fade, and the open-sea fill field. Both are what Landsat carries today; they move to the S2 layer.
2. **The pixels**, fetched by the client page by page, exactly like the S2 layer. The page bake applies the recipe: datum shift, resample, global fit, gain fields sampled at each texel's ground position, alpha from polygons and the page's own near-infrared waterline.

Because every field is a function of ground position (as `colourfit.py` already requires), the same texel gets the same answer in any page, at any level and in the gutter. So pages baked on different days join without seams, which is the property the smooth blend depends on.

The layer stack stays as it is: NOAA (100) over NAIP (90) over S2 (50), composited on the CPU, with the S2 layer as the base class and the aerials as detail class in the shader (research 04 §3). Their levels overlap at L11 and L12, where the feather and the gain fields do the blending.

### What the recipe does not change

Heights (lidar, CUDEM, flatten), buildings and clutter masks stay hand-baked files for now. The same recipe-plus-pixels split could later cover the lidar ground (3DEP 1 m is a COG too), but the fusion stages (`heightbuild.py`, 623 lines) are a bigger port.

### Checks

- C# pages from recipe plus fetched blocks against today's Python pages in `pyramid_h1` for the same keys (the Python baker gets a "recipe" export path, so both start from one set of fields).
- The datum shift checked against `datum.py` on a grid of points.
- One known seam test: two neighbouring pages baked in separate runs, gutters compared.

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
4. **Tone.** Reflectance to display colour: per-band gain, a fixed tone curve, then sRGB. One global curve, fitted once offline against the stock colour map and the existing Gulf Landsat layer, stored in the layer config. No per-area fitting, because per-area fits make seams between areas baked on different days.
5. **Alpha and water.** Nodata gives alpha 0, so lower layers or the stock map show. At L9..L12, water from the WorldCover map follows the existing sea cut (`esbaker/water.py`: open sea is cut so KSA's ocean shows; lakes and lagoons keep the photo). At L5..L8, no cut.
6. **Encode** as a pack blob (`PackFormat.EncodeRgba`, rgba8-deflate) and write it to the cache.

The Python baker gets a twin of this path for checking (`tools/baker`, a `worldcover` source): every C# page in the tests is compared with the Python page for the same key, as design 08 asks.

Not ported in the first build: per-layer colour fit (`colourfit.py`), coverage feathering (the layer is global, so it has no edge), clutter masks (`tools/clutter`; stock clutter stays as it is outside the hand-baked sites). Each is listed as a known shortcut in the review file.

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
| 10.7b | Site recipes: Python export of the Starbase recipe, C# datum shift, recipe-driven aerial bake (NOAA, NAIP), S2 pulled to the aerials | C# against today's Python pages; datum against `datum.py`; cross-run seam test |
| 10.8 | Elevation on demand (GLO-30) into the height layer | Against the Python GLO-30 path |
| 10.9 | More sources: Earth Index V7, NAIP, 3DEP | Per source |

Sections 10.1 to 10.4 are offline and need no game. 10.5 is the first that needs an in-game run.

## 10. Open questions for Oliver

1. WorldCover 2021 (older, simplest) first, or go straight to Earth Index V7 (2025-26, needs UTM, overlapping tiles)? This design says WorldCover first.
2. Cache defaults: 20 GB pages, 2 GB blocks. Fine?
3. The local 53 GB 120 m mosaic on D: is no longer needed for the bake (the client fetches the same mosaic). Keep it as an offline reference, or delete it to free D: (now 30 GB free)?
4. Network fetching on by default for players, or opt-in on first start?
5. Site recipes (§1b): keep the aerials as the colour reference and pull the S2 layer to them near the site (today's choice with Landsat), rather than design 08's "hand-bakes fitted to the base under them"?
6. Once the Starbase aerials are fetched on demand, stop shipping their packs, or keep the packs as an offline fallback?
