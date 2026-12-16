# Step 2 code review notes (C# baker and on-demand tier)

Written as each section of step 2 is built, so that review agents can be pointed at it later. Nothing here has been reviewed yet unless a section says so.

## How to use this file

- One heading per section, in build order. Each lists the commits, the files, what the code is meant to do, and what a reviewer should look at hardest.
- **Review targets** are the places most likely to be wrong: threading, numeric edge cases, format agreement with `docs/format.md`, failure paths.
- **Known issues** are bugs or gaps already seen (in game, in tests or in previews) and not yet fixed.
- **Probable bug sites** are places that have not shown a bug yet but are the likeliest to hide one, with the reason.
- **Known shortcuts** are things done on purpose to save time or usage. Don't report them as findings unless they are worse than described.
- **Checks run** says what was actually run (offline gate, in-game runs). Anything not listed there was not run.
- Reviewers: record findings under the section as `- [ ] finding (file:line)`, and tick them when fixed.

## Carried over from step 1 (heights and water)

Not reviewed: the review agent was cut off on 14 Dec and made no changes (see `docs/reports/2026-12-14-handoff.md`). Scope for a later deep review:

- `src/EarthStream.Core/Heights/` and its tests.
- `src/EarthStream/Heights/` (runtime, `HeightModifier`, ocean fixes, splices). Threading: `HeightModifier.Evaluate` runs on the main thread, the vehicle solver thread and others.
- The shader splices and `HeightSelfTest` (ShaderCheck).
- Baker stages `cudem` and `flatten` (`tools/baker`).
- Fail-safe paths never drilled: missing layer, corrupt page, failed splice.

Known issues:

- `accurate: false` height callers (impact finder, markers, explosion shapes) still see the stock base map: 8.5 m at Pad A against 2.9 m real. By design for now (design 09, "Not covered"); the stock impact marker is about 6 m off near the pad.
- Sea bed: a straight step along the Rio Grande latitude (CUDEM's own data changes at the border) and another at CUDEM's east edge near lon -97.0 (about 22 m to the 15 m cap). Both under deep water.
- Sea colour: a pale streak within 1 km of the beach remains after the 14 Dec fix. The 300 m to 15 km sea has only been judged on the baker preview, not in game.
- Predictor ellipse too tight in the high-q phase (79 % containment).
- Mega Bay wall moire.
- Splashdown never shown: the only water drop (100 m) destroyed the capsule.
- `mod/mod.toml`: the comment on `heightsOceanMaskDepthM` says `[1.5, 4.0]` but the value is `[0.15, 0.8]`.
- Craft saved at Pad A before the heights deploy hang about 62 m up (no save migration, F7).

Probable bug sites:

- Pad height agreement. KSAStarship never queries terrain; it hard-codes `PadAboveSeaM = 2.9`. The drawn ground reads one level coarser (`heightsLevelBias = -0.5`) than physics, and the flatten blends over 15 m, so the drawn and physical ground may differ near the mount and apron edges.
- `HeightModifier.Evaluate` (`src/EarthStream/Heights/HeightModifier.cs:63`): called from several threads at once (main, vehicle solver and others). Check that page lookups and the window stack are safe against the main thread moving the windows mid-read.
- Arming once or never (`HeightRuntime`): any partial failure after some splices succeed. Is the state left consistent, or is the ground half real and half stock?
- `BuildingRuntime.SampleTerrain`: samples once. If it runs before the heights arm, buildings sit on stock ground (design 09 table, about line 511). Check the ordering in practice.
- Ocean fixes (`heightsOceanContactFix`, `heightsOceanQueryFix`, `heightsUnderwaterFix`): each changes a stock answer at the land/water boundary. Look at craft exactly on the waterline and in the 0.15-0.8 m mask band.
- Baker `flatten` stage: the outline is the old slab plus 10 m, never seen in game, and its preview was never viewed by the lead.

## Sections

Each section below uses the same headings: Commits, Files, What it does, Review targets, Known issues, Probable bug sites, Known shortcuts, Checks run.

### 10.0 Design 10

Draft written: `docs/research/10-ondemand-baker-design.md`. No code yet. Awaiting Oliver's review.

Hook points found in the existing code (the code survey, 14 Dec), which later sections change or rely on:

- `src/EarthStream/Streaming/LayerCatalog.cs:22-48`: layers are discovered once at startup; no rescan.
- `src/EarthStream.Core/Packs/LayerStack.cs:51-86`: CPU compositing by priority, linear light, stops at opaque.
- `src/EarthStream/Streaming/CoverageFillSource.cs:47-80`: fills transparent texels from coarser ancestors of lower layers.
- `src/EarthStream.Core/Residency/ResidencyManager.cs:358-363, 606, 611`: `HasPage` false and Missing/Failed loads go into a negative cache forever; `ClearMissing` has no caller outside tests.
- `src/EarthStream.Core/Streaming/PageLoader.cs:59-96`: 2 IO threads, bounded priority queue (1024). `IPageSource.Load` must be thread-safe.
- `src/EarthStream.Core/Packs/PackFile.cs`: index read once, immutable; `PackWriter` writes whole packs only (test fixtures).
- `src/EarthStream/Prediction/PrefetchBridge.cs:39-64`, `src/EarthStream.Core/Residency/PrefetchSet.cs:91`: predictor look-ahead pages with need times.
- `LayerCatalog.AutoBaseMaxLevel` (`LayerCatalog.cs:80-86`): the base class depends on layers' min and max levels; a new layer starting at L5 changes which layers count as base.

Probable bug sites (for the sections that touch them):

- Adding `Deferred` to the load contract: every place that switches on the load result (residency, `LayerStack`, `CoverageFillSource`) must handle it. A `Deferred` from one layer inside `LayerStack` must not produce a composited page that is then cached as final.
- `AutoBaseMaxLevel` with an L5..L12 global layer: may change the base class for the Starbase and Gulf layers, so pages that used to be base could become detail (alpha below 1) or the reverse.
- `CoverageFillSource` filling from a coarser ancestor of a layer whose ancestor is itself `Deferred`.
- Point-registered sources (Copernicus DEM, AREA_OR_POINT=Point): half-pixel offset errors.
- WorldCover in EPSG:4326 oversamples longitude at high latitude: the box filter footprint must use the true ground size, not the pixel count.
- The 120 m mosaic is split by UTM zone and latitude band: pages that straddle a zone edge need two files, each in its own projection.

Probable bug sites for aerials on demand and ladder matching (design 10 §1b):

- Datum: NOAA is EPSG:6343 (NAD83(2011)), NAIP says EPSG:26914 (plain NAD83) but is really NAD83(2011). The C# shift must match `esbaker/datum.py` sign and epoch (2023.0 NOAA, 2024.8 NAIP); a sign error is about 2 m and still looks plausible in game.
- Block sizes and predictors differ per source: NOAA 256 px blocks, no predictor; NAIP 512 px, predictor 2; WorldCover 1024 px, predictor 2 on uint16. Easy to apply the wrong predictor and get a smeared but valid-looking image.
- Ladder gain G: both low-passes must come from the same coarse level for every page of a rung, or pages at different levels get different G and the level change shows as a step. Check the code picks the low-pass level from the rung's scale, never from the page's own level.
- Ladder ordering: a fine page's G reads coarse pages of the layer below. If one of those is still Deferred, the bake must wait (Deferred) rather than use G = 1 or a stock fallback and cache the result as final.
- Changed-ground rejection in the low-pass: a threshold that is too loose drags colour at new buildings; too tight leaves G undefined over large changed areas (fall back to the global tone, not to 1 x garbage).
- Footprint feather: distance must be ground metres from the source's coverage at a fixed coarse level, not degrees or pixels, and not from the page's own nodata (which would differ per level).
- The open-sea fill and the pull to the aerials move off the Landsat layer: if Landsat stays in the stack, it must not apply them as well.

Ideas carried into the design:

- A client that runs outside the game, so a player can request tiles ahead of time (for example overnight). Design 10 §7. (Oliver, 14 Dec.)

### 10.2 HTTP range fetcher and caches

**Commits:** in the 10.1-10.4 commit (see git log).

**Files:** `src/EarthStream.Bake/Net/` (RangeFetcher.cs, RangeFetcherOptions.cs, HttpRangeSource.cs, DiskBlockCache.cs, MemoryLru.cs, HeaderCache.cs, CacheRootLock.cs, CacheStorage.cs); tests `tests/EarthStream.Bake.Tests/NetTests.cs`.

**What it does:** `RangeFetcher` owns one HttpClient, a global concurrency cap (6), timeouts and retries with backoff and jitter (5xx, 408, 429 with Retry-After; no retry on other 4xx). 404, 403 and 410 are permanent and remembered for the session. Concurrent identical reads are coalesced into one request. Cache granularity is the exact requested range (url, offset, length), in memory (256 MB LRU) and on disk (2 GB LRU, files with magic, length and CRC32, written atomically). `HeaderCache` keeps opaque per-file blobs on disk. `CacheRootLock` stops two processes sharing a cache root. Offline mode still serves cache hits and fails only misses (a deliberate choice: cached pages keep showing).

Disk layout: `<root>/cache.lock`, `<root>/net/<h2>/<hash>/<offset>-<length>.blk`, `<root>/hdr/<h2>/<hash>/<kind>.bin`, hash = first 32 hex of SHA-256 of the URL.

**Review targets:** `RangeFetcher.ReadAsync` and `LoadAsync` (coalescing, removal from the in-flight map inside the lock); `FetchWithRetriesAsync` (retry classification); `ReadPartialAsync` (206 validation, Content-Range check); `DiskBlockCache` LRU and eviction.

**Known issues:**
- `Length` is learned only from a 206, 200 or 416 response and is not persisted; a disk hit alone does not set it.
- The header cache has no cap and no versioning of its own: callers must put a version in their blobs.

**Probable bug sites:**
- Cancellation: a coalesced fetch runs on the fetcher's own shutdown token, so cancelling one caller only abandons its wait. Check no waiter can be left hanging and that an all-cancelled fetch cannot surface an exception later.
- Dispose leaves the semaphore and shutdown source undisposed on purpose (background loads may still touch them). Check for use after dispose.
- Eviction races: reads open with `FileShare.Delete` and treat vanished files as misses; a failed delete drops the entry from the index and leaves an orphan file uncounted until the next restart's scan, so the disk cap can be exceeded.
- Disk recency is mirrored to file mtime on hits, best effort; the order after a restart comes from mtime.
- A server that answers 200 to a range request: only the wanted slice is read, up to 32 MB, then a permanent error. Check the slice offset maths on the streamed body.

**Known shortcuts:** ranges that overlap but are not identical do not share cache entries; one extra byte[] copy per hit; synchronous disk IO inside `Task.Run`; no per-host limit; no proxy handling; callers must not mutate returned memory (the memory cache stores the arrays).

**Checks run:** build 0 warnings; 28/28 Net tests (in-process HttpMessageHandler; ranges, 206 validation, 404 remembered, 503 then success, 429 Retry-After, timeout, coalescing, memory and disk hits, cap eviction, corrupt file refetch, offline, lock refusal, truncated body, mismatched Content-Range, 200 ignoring Range, cancellation). One live read of 16 KB from the Copernicus DEM bucket (TIFF magic OK). Not verified: a real stalled socket, stale lock after a real process kill, non-S3 servers, non-Windows.

### 10.3 Projections and datum shift

**Commits:** in the 10.1-10.4 commit (see git log).

**Files:** `src/EarthStream.Bake/Geo/` (Ellipsoid.cs, TransverseMercator.cs, Crs.cs, Helmert.cs, Georef.cs); tests `tests/EarthStream.Bake.Tests/GeoFixtures.cs`, `GeoProjectionTests.cs`, `GeoDatumTests.cs`; fixtures `tests/EarthStream.Bake.Tests/Fixtures/geo/make_geo_fixtures.py` and `geo_fixtures.json` (pyproj 3.8.0 / PROJ 9.8.1, and `esbaker.datum.Georef` itself).

**What it does:** `Crs.FromEpsg` gives EPSG:4326, WGS84 UTM (32601-32660, 32701-32760), NAD83 UTM (26901-26923) and NAD83(2011) UTM (6330-6348 for zones 1N-19N, 6328 and 6329 for 59N and 60N). Transverse Mercator uses the Krüger series to 6th order. `Georef(epsg, shift, epoch)` mirrors `datum.py`: with `Itrf2014ToNad83_2011`, lat/lon at height 0 on GRS80 go to geocentric, through the 14-parameter time-dependent Helmert at the epoch, back to geodetic (height dropped), then the CRS's own projection; the inverse reverses each step. x is always easting or longitude.

**Review targets:**
- `Helmert.cs`: coordinate-frame convention, linearised rotation matrix `[[1,rz,-ry],[-rz,1,rx],[ry,-rx,1]]`, rotations in arc-seconds, scale in ppm, rates as `p + dp*(epoch - 2010)`, reverse as `R^T (X - T) / scale`.
- Inverse geocentric: a 10-step iteration (PROJ uses a closed form).

**Known issues:** none seen.

**Probable bug sites:**
- The Helmert convention is only checked at epochs 2023.0 and 2024.8. A rate-sign error would hide if both epochs happened to agree; check one far epoch (for example 2010.0 and 2030.0) against pyproj.
- A shift applied with a non-NAD83 code (4326, 326xx) is allowed. Only the 4326 case was checked against PROJ; 32614 with a shift was reasoned, not tested. The page bake should only ever use the shift with NAD83 sources, so consider refusing it elsewhere.
- Longitude wrap to [-180, 180) in UTM forward and inverse: zones 1 and 60 across the antimeridian are tested; check sources that straddle it.

**Known shortcuts:** no state plane, no Albers (6350), no geographic NAD83 (4269, 6318), no UPS (polar).

**Checks run:** build 0 warnings; 14 Geo tests: UTM against pyproj, worst 3.8e-9 m over 1210 points out to 3.5° off the central meridian; Georef with the shift against datum.py, worst 3.3e-9 m (82 points); round trips 4e-14° (UTM) and 3.6e-12° (Georef); Starbase shift at 2023.0 is +1.057 m east, -0.380 m north (1.123 m), at 2024.8 1.142 m; Krüger coefficient order check; FromEpsg on all 165 codes and 13 rejected.

### 10.1 TIFF and COG reader

**Commits:** in the 10.1-10.3 commit (see git log).

**Files:** `src/EarthStream.Bake/Tiff/` (TiffTypes.cs, TiffParser.cs, GeoReference.cs, Codecs.cs, RasterBuffer.cs, CogLevel.cs, CogFile.cs); tests `tests/EarthStream.Bake.Tests/TiffTests.cs`, `TiffRealFileTests.cs`; fixtures `tests/EarthStream.Bake.Tests/Fixtures/make_fixtures.py`, `tiff/*.gtif` (17 files; `.gtif` because `.gitignore` ignores `*.tif`), `tiff/expected.json`, `real_files.json`.

**What it does:** `CogFile.OpenAsync(IRangeSource)` reads the first 64 KB (then 16 KB chunks only if needed), parses classic TIFF and BigTIFF in both byte orders, follows the overview chain (mask IFDs skipped), and reads GeoTIFF keys into a GDAL-convention affine (`RasterTransform`, pixel corners, PixelIsPoint shifted half a pixel as GDAL does). Tile offset and byte-count arrays are read whole once per level, on first use, under a lock. `ReadTileAsync` decodes one padded tile; `ReadWindowAsync` assembles a window from concurrent tile reads, filling outside the image with NoData (or 0). Decode order: decompress (none, DEFLATE, LZW), then for predictor 3 the floating-point un-shuffle (no byte swap needed), otherwise a byte swap for big-endian files and then predictor 2. Output is always pixel-interleaved and little-endian. Unsupported compression throws `NotSupportedException` at tile read, so metadata stays readable.

**Review targets:** `Lzw.Decode` (early-change width rule `next + 1 >= 1 << width`, the KwKwK overlap copy, truncation when output fills); `Predictors.UndoFloatingPoint` (plane order MSB first); `GeoKeys.Transform` PixelIsPoint with a ModelTransformation (follows GDAL; no fixture combines them); `ReadWindowAsync` offset maths for very large windows (int spans); `CogLevel` table loading under a lock, retried after a fault.

**Known issues:**
- Assumes a little-endian host (checked; throws otherwise).
- A decoded tile shorter than its valid rows throws rather than padding.

**Probable bug sites:**
- HTTP sources whose `Length` is null until the first response: the header read of 64 KB on a file smaller than that, and any code that uses `Length` to clamp. Only local files (Length known) were tested.
- Sparse tiles (byte count 0): the path exists, no fixture has one. WorldCover and Copernicus may have sparse tiles over the sea.
- `ReadWindowAsync` for windows large enough to overflow int byte counts (a 12000 px 4-band uint16 level is 1.15 GB): callers must keep windows small; nothing enforces it.

**Known shortcuts:** tile arrays fetched whole, not sliced (a 12000 px file at 256 px blocks has 2209 tiles, so about 35 KB of arrays: fine); no range coalescing across tiles; separate-plane tiles interleaved per pixel (slow, correct); a new byte[] per tile; strip images assume a short last strip; SubIFDs ignored; old-style LZW and bit depths below 8 not supported.

**Checks run:** build 0 warnings; 14 Tiff tests. Every level of 16 fixtures byte-exact (SHA-256) against rasterio: uint8, uint16, int16, int32, float32, float64; predictors 1, 2, 3; none, DEFLATE, LZW; BigTIFF; big-endian classic and BigTIFF; separate planes; strips; an internal mask; a rotated ModelTransformation; PixelIsPoint. Transforms, EPSG, raster type and NoData match rasterio to 1e-9. 16-way parallel reads match sequential. Real local files byte-exact on several levels: NOAA 14632, NAIP 2024 (predictor 2), Copernicus N25W098 (predictor 3, PixelIsPoint), USGS 1 m (LZW, predictor 3); these tests skip when the files are absent. Mutation checks: flipping the float plane order or the LZW early-change rule fails several tests.

### 10.4 Page bake and Python twin

**Commits:** in the 10.4 commit (see git log).

**Files:** `src/EarthStream.Bake/Bake/` (Colour.cs, Sources.cs, PageMapping.cs, Resampler.cs, PageBaker.cs; namespace `EarthStream.Bake.Baking`); tests `tests/EarthStream.Bake.Tests/BakeTests.cs`, `BakeTwinTests.cs`; fixtures `tests/EarthStream.Bake.Tests/Fixtures/bake/` (make_bake_fixtures.py, bake_fixtures.json, 12 sparse `.gtif` cut from the live sources, 6 reference pages `ref_*.espg`); Python twin `tools/baker/esbaker/twin.py`, CLI `tools/baker/twin_page.py` (render, compare), `tools/baker/tests/test_twin.py`.

**What it does:** `SourceCatalogue.Default` picks the source by level: L5..L8 the Sentinel-2 120 m mosaic, L9..L12 WorldCover 2021. Each `IImagerySource` lists the rasters (files, bands, CRS, datum shift) a page needs; `SingleCogSource` covers any one COG (NOAA, NAIP, tests). `PageBaker.BakeAsync` maps the page's 65 x 65 control grid into each raster, plans the overview and window as `resample.py` does, reads by range, resamples in premultiplied linear RGBA (Catmull-Rom or bilinear on mip 0 when f <= 1, S x S sub-samples on an overview when f > 1, S <= 4), takes a coverage-weighted mean across files, applies `ReflectanceTone`, sRGB-encodes with straight alpha, bleeds colour into transparent texels, and encodes the pack blob with `PackFormat.EncodeRgba`.

Verified live on 14 Dec: WorldCover folders are one per degree of latitude (`rgbnir/2021/N25/...N25W098...`), south uses `S01`, missing tiles 404; reflectance scale 0.0001 from the files' own band metadata. The 120 m mosaic has periods `2020/7/12` and `2020/1/11`, 648 zone-band folders each, `<zone><band>/B04.tif`; its scale is not stated anywhere (x 10000 inferred). Its overviews are floor-sized (5021 to 2510 px), so the true overview pixel is the size ratio: both C# and Python scale per axis by it.

**Review targets:** `Resampler.Plan` and `LevelForMip` (nominal decimation rounding); `PageBaker.ReadWindowAsync` (nodata per channel); `MapToRaster` (the EPSG:4326 longitude unwrap is C# only, untested across the antimeridian); `OpenFileAsync` caching (404 remembered as no data, transient failures retried).

**Known issues:**
- WorldCover has data over the sea, ending in straight 1° edges next to missing tiles (seen at Starbase L10: a hard edge at -97.0°). The water cut (10.7b) has to fix this.
- The 120 m mosaic is about 1.5x brighter than WorldCover on the same Starbase page (medians 0.169/0.157/0.126 against 0.114/0.112/0.082): a visible step at the L8/L9 switch until a per-source gain is added.
- The default tone is Landsat's from `layers.toml`, which makes Sentinel-2 muted and hazy next to NOAA. A Sentinel-2 tone fit is still to do.
- The Geneva page straddles zones 31T and 32T, but 32T has no data in that window, so the zone straddle is only half exercised.

**Probable bug sites:**
- Byte-exact agreement with the twin proves the port follows the rule, not that the rule is right. Independent checks: the twin equals `resample.reproject` on mip 0, the overview model was checked against live data, WorldCover lines up with NOAA within about 1 texel at L12.
- Pages containing a pole (longitude range and the 1° tile listing).
- The `MaxWindowPixels` guard (2048 x 2048): what happens to a page that needs more.
- The opened-file cache in `PageBaker` is unbounded.

**Known shortcuts:** no water cut, footprint feather or ladder colour matching (10.7b); no page cache or persistent headers (10.5); NAIP internal masks not used; no per-source gain; NIR zeroed in the fixtures and pixels outside the read windows are 0; scalar resampler, 100-300 ms per page.

**Checks run:** solution build 0 warnings; Bake tests 71/71; Core 150/150; ShaderCheck selftest; pytest (baker, buildings, roofs) 218 passed. C# against the Python twin byte-identical (max and mean difference 0) on 6 pages: WorldCover Starbase L12 (two tiles) and L10 (overview), WorldCover Jorat L11 (46.5 N), mosaic Starbase L8 and Geneva L8 (two zones), NOAA OLM-A L16 with the datum shift. Mutation checks: a half-pixel offset gives max difference 55; dropping the datum shift moves the NOAA window by 4 px. Live bake once (`ES_LIVE=1`): f3/L10/448,261 in 1.27 s, 2 reads, 1.53 MB, identical to the fixture bake. Previews in `D:\KSAData\previews\bake10_4\`, looked at by the agent and the lead. Network for fixtures: about 15-25 MB.

### 10.5 Page cache, Deferred loads and mod wiring

**Commits:** 6cbffd1.

**Files:** Core: `Streaming/IPageSource.cs` (Deferred), `Streaming/PageLoader.cs` (`CurrentLoadPriority`), `Residency/ResidencyManager.cs` (deferred set, `NotifyReady`, `Flush`, `DeferredRetryFrames` = 600), `Packs/LayerStack.cs`; mod: `Streaming/CoverageFillSource.cs` (`ClearCache`, generation counter), `Streaming/LayerCatalog.cs`, `Streaming/StreamingEngine.cs` (`WantedLevelAt`), `Gpu/VtRuntime.cs`, `OnDemand/OnDemandRuntime.cs`, `OnDemand/OnDemandPageSource.cs`, `Config/EarthStreamConfig.cs`, `EarthStream.csproj`, `EarthStreamMod.cs`; Bake: `Cache/PageCache.cs`, `Cache/OnDemandCache.cs`; tests `Core.Tests/DeferredTests.cs`, `Bake.Tests/CacheTests.cs`.

**What it does:** a cache miss queues a bake and returns Deferred; the parent stays on screen; ready events go through `Pump` to `NotifyReady` before `Tick`. Page cache `<cacheRoot>\pages\<layer>\f<face>\L<level>\<y>\<x>.espg` with version header, atomic writes, persisted no-data markers, LRU cap; one RangeFetcher per cache group at `<cacheRoot>\net\<group>`; one lock for the whole root. `onDemandReplacesLocal` drops gulf_landsat202507, starbase_noaa2022 and starbase_naip2024 from the stack. The aerial layer is found by reflection. Base-class rule is now "detail if any MaxLevel > B" (B = 10 with local packs only, 12 with the on-demand layers). Safe mode forces `onDemand` off. Config keys: onDemand, onDemandReplacesLocal, onDemandAerials, cacheRoot, cacheMaxGB 20, blockCacheMaxGB 2 per group, fetchConcurrency 6, bakeThreads 2, fetchOffline.

**Review targets:** `ResidencyManager.DrainLoads` Deferred branch with `_issuedFrame` and `_recentReady` (a ready event that arrives while the load is in flight); `OnDemandRuntime.Fail` (disposes the scheduler on a pool task but keeps `_scheduler` set for the window's counters); `RequestDelete` (pause group, wait up to 30 s for idle, delete, resume, flush next frame; queued keys still bake after resume).

**Known issues:**
- With `onDemandReplacesLocal = true` and no network on a first run, the Gulf falls back to the stock map once retries run out (local Landsat is out of the stack).
- `Flush` reloads all albedo, not only the deleted group.
- Keys that failed in a session stay failed after a delete.
- Residency pins nothing at L5 with a global layer (6144 pages exceeds the pin budget).

**Probable bug sites:** the base-class rule change has build coverage only, no unit test; delete while bakes are in flight (pause/idle wait/resume ordering); eviction of a cached page that is resident on the GPU.

**Checks run:** build 0 warnings; Core 158 (8 new Deferred tests), Bake 86 at the time, Driver 111, Predict 74, ShaderCheck, pytest 218. In game 15 Dec 01:16, `ondemand-europe` on the test profile: 525 pages baked, 0 failed, 134 no-data; see the in-game section below.

### 10.6 Bake scheduler and driver scenarios

**Files:** `src/EarthStream.Bake/Schedule/BakeScheduler.cs`, `tests/EarthStream.Bake.Tests/ScheduleTests.cs`; driver `Core/Scenario.cs`, `ScenarioLoader.cs`, `ScenarioRunner.cs`, `IGameHost.cs`, `Game/KsaGameHost.cs` (`EarthStreamCommand` by reflection into `OnDemandRuntime.DriverCommand`), `Tests/*`; `scripts/scenarios.json` (ondemand-starbase, ondemand-europe, ondemand-delete-cache), `scripts/README.md`.

**What it does:** bounded priority queue with lanes (camera, look-ahead from the predictor, external); coarse levels first; de-duplication; worker pool below normal priority; `IBakeContext.GetPageAsync` bakes dependencies first with cycle protection; transient failures retried with backoff; no-data recorded. Driver can wait for on-demand idle and send `delete:` commands through the same path as the window's buttons.

**Known issues:** see "In game" below: coarse-first over the whole wanted set starves the pages under the camera.

**Probable bug sites:** idle detection (3 idle answers 30 frames apart); dependency cycles between layers (aerial asks S2); cancellation of queued bakes on delete. Two driver tests were changed to match earlier commits (sun range above 40° N; minimum drop 4 m since e1ee3bf allows 5).

### On-demand window

**Files:** `src/EarthStream/Gui/OnDemandWindow.cs`, `Gui/DebugWindow.cs`. Opens with the main window (`showWindow = true`, Ctrl+Shift+E); own close button; "On-demand window" checkbox in the main window. Per layer: on/off, level range, cached and wanted level under the camera, pages and MB on disk, counters, MB fetched, block cache MB; offline checkbox; delete Sentinel-2 / aerial / all with a second click within 5 s; attribution.

**Review targets:** ImGui IDs (`##group`); "cached level" comes from the cache's disk index, not GPU residency ("resident L" is on the camera line).

### 10.7b Aerials, ladder colour and water

**Commits:** f1f1e89.

**Files:** `Bake/{Colour,PageBaker,Sources}.cs` (changed), `Bake/GroundFields.cs`, `Layers/{Sentinel2Layer,WaterRule,AerialCatalogue,AerialCatalogueData.g,Ladder,AerialLayer}.cs`; tests `AerialLayerTests`, `LadderTests`, `WaterRuleTests`, `LayerHarness`, `LayerLiveTests` (opt-in `ES_RECORD`, `ES_PREVIEW`), fixtures `Fixtures/layers` (2.2 MB); tools `tools/baker/{s2tone,aerial_catalogue,layer_fixtures,layer_previews}.py`.

**What it does:**
- Sentinel-2 tone (`ReflectanceTone.Sentinel2`): gain 2.425, black (0.0200, 0.0152, 0.0089), gamma 1.08, knee 0.55, a quantile match of WorldCover to NOAA over 713 land cells at Starbase (luminance ratio 1.02 against NOAA; the Landsat tone gave 0.62). About 1.6x brighter than the stock map at Starbase and Frankfurt, 0.85x in the Alps. Mosaic-to-WorldCover gain (0.937, 0.943, 0.932), median of six places; per place it ranges 0.73 (Paris) to 1.29 (Manaus), so the L8/L9 step remains in places. BakeVersion 2.
- Water (`WaterRule`, both layers): WorldCover 2021 map (`esa-worldcover` bucket, `v200/2021/map/`, anonymous, 3° tiles, DEFLATE, 1024 px blocks; missing tile = water). On a fixed 1/750° grid (about 150 m), alpha fades from 250 m to 3 km off land on open water only ("open" = 25-40 % of 16 rays run 15 km without land), so lagoons and bays keep the photo. 1500 m feather at the edge of missing Sentinel-2 tiles.
- Aerials (`ondemand_aerial`, L11-L18, priority 100): NOAA over NAIP (finer on top); NOAA cut inside the Pad B and Gigabay override polygons. NOAA tiles from each project's VRT, generated into `AerialCatalogueData.g.cs` by `aerial_catalogue.py` (NOAA has no machine-readable project list with extents; root STAC lists 7 projects, not 14632). NAIP from the Planetary Computer STAC per 1/8° cell (plain GET; STAC returns 502 with a Range header, so it bypasses the range fetcher); SAS token on 403. Ladder G on a fixed L11 grid, about 100 m low-pass, changed-ground rejection, chroma ±8 %. Alpha = coverage x 250 m feather x water x override. Datum shift at the flight epoch.

**Review targets:** `AerialLayer.BakeDetailedAsync` compositing; `LadderField.Build` mask and confidence; `WaterRule.Openness`; `PageBaker.Encode` refactor (meant byte-identical; twin tests pass).

**Known issues:**
- A cube-face edge inside the ladder window is not handled.
- If the NAIP STAC lookup fails, the whole aerial page throws even where NOAA alone would do.
- The water grid (a window of 15 km or more plus ray casting) is recomputed for every page: likely slow at L16-L18.
- The Python twin does not model the mosaic band gain.
- An olive/brown band in the sea fade just offshore (real Sentinel-2 sea colour), blocky at L8.

**Probable bug sites:** `RangeReplay` short end-of-file reads; `PlanetaryComputerSigning` detects 403 by message text; the L11 raw memo is cleared wholesale at 512 entries and ignores cancellation; `OverridePolygon.SignedDistance` uses a local equirectangular approximation.

**Known shortcuts:** fixture crop is 1 m with a small footprint, so the feather never reaches 1 (tests compare texels with alpha >= 32); no deliberately-wrong-datum check of the alignment test; no preview of a real NOAA footprint edge; no Europe land preview (the chosen pages were on Lake Geneva).

**Checks run:** build 0 warnings; Bake 100/100, Core 158/158, pytest 218. NOAA against Sentinel-2 alignment correlation 0.988 at zero shift; gutters identical; child against parent mean |d| 1.7/255; G identical across L14-L16; median G at Starbase 1.000 at L14 (p10 0.85, p90 1.26), 1.005 at L12. Network about 145 MB.

### In game, 15 Dec 01:16 (`ondemand-europe`, test profile, 10.5/10.6 build with a mid-10.7b Bake DLL)

- Works end to end: 525 pages baked, 0 failed, 134 no-data, in about 700 s.
- Too slow and in the wrong order: 792 MB fetched for 525 pages (about 1.5 MB per page) at about 1.1 MB/s; at 2 km altitude the cache under the camera had only reached L7 (wanted L12), with 800+ bakes queued. Causes: the overview choice reads 2-4x finer than the texel; coarse-first ordering over the whole wanted set, not only the camera's ancestor chain.
- Shots were mostly cloud: the test profile now has `clouds = false` in settings.toml.

### Performance pass (15 Dec)

Ordering, water cache, NAIP fallback and cold-cache measurements. The overview rule (item 1a/1b of the brief: `Resampler.ChooseFilterCoarse`, mosaic at L9 rejected, Sentinel-2 BakeVersion 3, aerial BakeVersion 2, twin fixtures, `LayerFilterTests`, `LayerBytesPerPage`) was done by another agent in the same working tree and is not repeated here.

**Files:** `src/EarthStream.Bake/Schedule/BakeScheduler.cs` (camera order, ancestor chain, `SetCameraWants`, focus, `CameraGrace`); `src/EarthStream.Core/Residency/ResidencyManager.cs` (`CollectWaitingOnBakes`); `src/EarthStream/OnDemand/OnDemandPageSource.cs` (screen error into the request), `OnDemandRuntime.cs` (camera wants every 6 frames with the nadir as focus); `src/EarthStream.Bake/Layers/WaterRule.cs` (1 x 1 degree chunk cache); `src/EarthStream.Bake/Layers/AerialLayer.cs` (`CoveredAbove`, failing lower source); tests `Bake.Tests/ScheduleTests.cs` (3 new, 3 changed), `AerialLayerTests.cs` (1 new), `Core.Tests/DeferredTests.cs` (1 new), `Bake.Tests/PerfBenchTests.cs` (opt-in benchmark and offline previews), `LayerLiveTests.cs` (`ES_RECORD=water`); fixture `Fixtures/layers/water_starbase.esrec` re-recorded (chunk windows read more of the map: 112 KB to 584 KB).

**What changed:**
- Camera lane order: due time (0.5 s buckets), then screen error, largest first, then level. A camera request also queues the page's own uncached ancestors in that layer with the same error, so the chain bakes coarse to fine; nothing else is forced coarse-first. Look-ahead and external lanes keep the old order (level, then need).
- `SetCameraWants` (main thread, every 6 frames, from `ResidencyManager.CollectWaitingOnBakes`: deferred pages still wanted, with their priorities): the camera lane becomes exactly those pages, clipped to each layer's levels, plus uncached ancestors; waiting camera bakes not in the list and older than 1 s are dropped (counted as Dropped); look-ahead bakes of wanted pages move up; pages due later are left to `SetLookahead`. A dropped page that is wanted again comes back through the next list, so dropping is safe while the residency holds the key as deferred.
- Focus: wanted pages containing the camera's nadir (`VtRuntime.Nadir`, last frame) bake before everything else, coarse to fine. This goes beyond "PagePriority order": by screen error alone about ten pages per level around the camera rank above the page under it, and at the measured link speed that ring is most of a minute (numbers below).
- Water: the factor field is computed per 1 x 1 degree chunk (750 x 750 cells) from a window of the chunk plus the full reach (fade, 15 km rays, stride, feather), cached (uniform chunks as one value, mixed ones up to 96 MB, FIFO), and pages sample a grid assembled from chunks. The values are those of the old per-page windows (the field depends on ground position only; distances are exact EDT); the cross-level test gives mean |d| 0.0000. Finer pages read no map bytes once their chunk exists.
- Aerials: a transient failure of one source (NAIP STAC down) no longer fails the page when the sources above it leave under half an 8-bit step of transmission on every texel the water rule keeps; otherwise it is rethrown (transient, retried) rather than baked with a hole. With no source readable the failure is the page's.

**Measurements** (`PerfBenchTests.PerfDescentLive`, ES_LIVE=1: real selector, residency, loader, scheduler, layers, fetchers and page cache in a temp root, 60 Hz wall clock, 640 camera pages, 60° FOV, 1440 px; Geneva 46.25 N 6.15 E; bytes = first read of each exact range per bake):

| run (cold unless noted) | nadir reached L12 | pages/s | MB/page | MB fetched |
|---|---|---|---|---|
| before (HEAD), descent 50 to 1 km in 60 s | not after 171 s: stuck at L5 (all 61 bakes were L5) | 0.37 | 2.46 | 150 |
| after, no focus, same descent | L5 8 s, L8 20 s, L10 39 s, L12 60.6 s (0.6 s after reaching 1 km) | 1.10 | 1.41 | 102 |
| after, no focus, arrive at 2 km | 54.9 s | 1.32 | 1.37 | 103 |
| after, no focus, arrive at 2 km, 4 threads, fetch 8 | not by 51 s (cap): same 1.8 MB/s | 1.23 | 1.43 | 90 |
| after, focus, arrive at 2 km | L5 9.9, L6 12.2, L7 14.5, L8 15.8, L10 25.9 s; cap hit before L11 | | 5.2 (first page per level) | 36 |
| warm blocks, no network, 2 / 4 / 8 threads, no focus | 11.7 / 6.9 / 4.9 s | 4.8 / 6.9 / 10.6 | | |

Per level after (arrive at 2 km, no focus): L5 2.1 MB/bake (1.3 of it water map), L6-L8 0.6, L9 1.7, L10 2.6, L11 1.2, L12 1.25-1.85. With focus the first page of each level pays whole blocks alone: L5 3.8, L6 2.2, L7 2.3, L8 0.7, L9 7.8 (the page straddles four WorldCover tiles at 46 N 6 E), L10 4.5.

CPU against network: cold runs used 36-72 % of the bake threads; the same bakes from blocks on disk run 3.6x faster with 2 threads. More threads or fetch slots did not help cold (1.77 MB/s with 4 threads and 8 fetches, 1.8 MB/s with 2 and 6). curl from this machine: one 4 MB range 0.74 MB/s, three in parallel 1.05 MB/s together; one later run saw 6.6 MB/s. So a cold start is bandwidth-bound on this link: time to L12 is roughly the bytes ahead of it divided by 1-2 MB/s. Estimated cold arrival with focus: 30-35 s (36 MB to L10, then about 5-10 MB for L11 and L12), against 55 s without focus and never (in practice) before. Starbase was not measured cold: the network budget (about 560 MB used in all, including 150 MB for the before run) ran out.

**Previews:** `D:\KSAData\previews\perf\` (`s2_geneva_L10_3x3.png`, `s2_geneva_L12_3x3.png`, centre pages x2), baked offline from the benchmark's fetched blocks (`PerfPreviewsOffline`). Looked at: no aliasing or moiré at L10 with the coarse overview (runway edges, field boundaries, shoreline clean), seams continuous, L12 unchanged by the rule (f <= 1 there).

**Review targets:** `BakeScheduler.SetCameraWants` (the chain walk's early `break` relies on wants sorted by error, largest first; promotion of queued jobs removes and re-adds them in the sorted set); `RequestLocked`'s "better" rule now also upgrades on a larger error; `JobOrder` for the camera lane; `WaterRule.GridAsync` chunk assembly (column wrap with `cc mod 360`, rows clamped at the poles) and `ComputeChunkAsync` margins; `AerialLayer.CoveredAbove` (sources ordered finest first, NAIP below NOAA).

**Known issues:**
- Cold arrival with focus is about 30-35 s on this link, not 10-20 s. The rest is bytes: the first page per level reads whole 1024 px blocks (L9 7.8 MB at a tile corner). Options for the lead: let the focus chain skip L9-L11 and go from L8 to the wanted level (ancestors after), allow an overview up to about 1.25x the texel (m = floor(log2(1.25 f)), 4x fewer bytes where f is just below a power of two), or water for L5-L7 from a coarser map level (1.3 MB per L5 page now).
- The look-ahead lane is still coarse-first over its whole set, so the predictor's landing-site plan can starve its own fine pages the same way.
- `bakeThreads` default 2 (`Config/EarthStreamConfig.cs`, outside this pass): no gain cold on this link, 1.4x to 2.2x warm with 4 to 8. Suggest 4.
- Uniform water chunks are never evicted (one float each); mixed ones are evicted first in, first out, not least recently used.

**Probable bug sites:**
- `OnDemandRuntime.Pump` reads the WantedSet that `StreamingEngine.Tick` reuses: it sees last frame's set only because Pump runs before Tick. If the order changes, the list comes out empty and every camera bake older than 1 s is dropped (self-healing, but it would show as stalls).
- The 1 s `CameraGrace`: a Load's request racing the list relies on it. With a slow main thread (long frames) a fresh request can still be dropped once and come back 6 frames later.
- Focus uses `VtRuntime.Nadir` from the previous frame and the composite key's level; a nadir on a cube-face edge chooses one face.
- Water chunks near the poles still hit the 6000 x 6000 guard (as before, a failed bake); chunk windows across the antimeridian rely on `FillLandAsync`'s wrap.
- `AerialLayer`: a failing source is skipped only when covered, and the covered path is unit-tested on synthetic alphas only (the NOAA fixture crop is never opaque), not end to end on a page.

**Known shortcuts:** the benchmark's page source composites nothing (a page counts as ready when every covering layer is cached), its camera looks straight down with no frustum (the selector has none either), and there is no predictor input. Bytes per page per level come from first reads of exact ranges, attributed through an AsyncLocal set by a metering layer wrapper, so a block shared by two bakes in flight goes to whichever read it first. No cold Starbase or aerial run.

**Checks run:** `dotnet build EarthStream.slnx -p:DeployToMods=false` 0 warnings; Bake 109/109, Core 159/159, Driver 111/111, Predict 74/74 (the last two with `dotnet test`); ShaderCheck selftest passed; pytest (baker, buildings, roofs) 219 passed. Water fixture re-recorded with `ES_RECORD=water`. Network: about 560 MB.

### 10.7 Out-of-game prefetch client

**Files:** `tools/EarthStream.Prefetch/{EarthStream.Prefetch.csproj, Program.cs, Cli.cs, Args.cs, Corridor.cs, PagePlan.cs, Estimate.cs, ModToml.cs, CacheInspector.cs}`; tests `tests/EarthStream.Bake.Tests/PrefetchTests.cs` (21 tests; the test project gained a ProjectReference to the tool, and the tool has InternalsVisibleTo for it); `EarthStream.slnx` (under /tools/); `scripts/README.md` (usage section). No change in `src/`.

**What it does:** `prefetch area|route|status|delete` (usage in `scripts/README.md`). Area and route share one planner: `PagePlan.Build` descends the cube-face quadtree from the six faces and keeps a page when a leg of the polyline (a single point for an area) comes within the radius of the page's spherical quadrilateral (exact: page edges are great-circle arcs; inside test, arc crossing, point-to-arc distance), pruning by the layers' own `MayCover` (monotone: a parent covers if any child does). Entries sort by level, then layer (Sentinel-2 before aerial), then km from the centre or along the route. The run opens `OnDemandCache` (this takes the root lock; a held lock gives exit 2 and a message before any planning), builds a `BakeScheduler` the way `OnDemandRuntime.Start` does (same layers, same `cache.OpenSource`), skips cached and no-data pages, and feeds the rest to the external lane through `Request(layer, key, BakeLane.External, km)` in a 128-page window (the queue is bounded at 4096 and drops the least urgent on overflow, so work cannot be dumped). Completion is tracked from `DrainReady` events plus `IsPending`; progress every 5 s. Ctrl+C cancels the token, disposes the scheduler (running bakes cancel, writes are atomic) and exits 130; a rerun skips what is cached. Cap: before the run the dry-run table warns when estimated new bytes plus current bytes exceed `cacheMaxGB`; during it, feeding stops once cache bytes plus in-flight pages (mean page size so far, else 1.5 x the estimate) would pass the cap, exit 3, so the LRU never evicts what the run just baked. `delete` calls `OnDemandCache.DeleteGroup` / `DeleteAll`, the calls behind the in-game buttons. `status` and `--dry-run` read the folder without taking the lock (`CacheInspector`).

**Game side of the lock (checked by reading, not by running the game):** `OnDemandRuntime.Start` calls `OnDemandCache.Open`; a `CacheLockedException` is caught, the tier stays off for the session (`Status = "off (cache folder in use by another EarthStream process)"`, one warning in the log), local and stock imagery stay, nothing throws. It does not retry or tell the player in the window beyond the status text. Tool side when the game holds the root: exit 2, "in use by another process ... close the other EarthStream process or use a different cache folder".

**Review targets:** `Cli.RunBakesAsync` window loop (snapshot of pending keys taken before `DrainReady`, relying on the scheduler queueing a ready event before it removes the job; `IsPending` is the only way to see a transient give-up); `Corridor`/`PageQuad` geometry (arc crossing with the `1e-14` degenerate thresholds, `NearestOnArc` at arcs near 180 degrees); `PagePlan.Descend` pruning; the cap headroom rule; `ModSettings.Parse` against Tomlet's real behaviour.

**Known issues:**
- Fetch estimates are per-page figures from the 3 x 3 Geneva runs. Large areas cost less (shared blocks); a small cold request costs more: the live check (2 km, L5-L11, 10 pages) fetched 28.7 MB against 10.4 MB estimated, because the first page at each level reads whole blocks (as the performance pass noted).
- Aerial MB and disk figures are placeholders (1.0 MB fetched, 200 KB on disk per page); no cold aerial run was timed. S2 disk per page is 150 KB (game cache means: L5 117 KB, L8 175 KB, L9 140 KB, L10 190 KB).
- A plan is held in memory (16 bytes per page): an aerial route through CONUS at L16 can be millions of pages and takes seconds to minutes to plan; `--dry-run` shows the count first.
- Pages of a dependency bake (aerial asks for the Sentinel-2 L11 page) are baked and cached by the aerial job; the Sentinel-2 plan entry for the same key then counts as already cached when it comes up.
- `delete` reports the pages freed as the cache indexes them, so it prints the fetched-block size from a disk walk separately (a fresh process has no fetcher yet, and `DeleteGroup` only counts a live fetcher's size). The in-game delete has the same blind spot after a restart.
- Dry-run "cached" counts page files only (by the documented path layout), not no-data markers.

**Probable bug sites:**
- Pages across a cube corner or edge: geometry is tested by brute-force sampling at L6 around a corner and by route points across face edges and the antimeridian, not on a pole at deep levels.
- `ModSettings.Parse` is a line parser, not TOML: a multi-line string or inline-table value for the five keys it reads would be misread (the shipped `mod.toml` is fine).
- The give-up detector (24 consecutive pages that stop pending with no ready event) also fires if the scheduler refuses or drops queued work for another reason (queue overflow cannot happen at a 128 window; a paused group cannot happen here).
- Ctrl+C during `scheduler.Dispose` waits up to 5 s per worker for bakes that ignore cancellation (a long synchronous resample).
- Footprints are the page bounds without the 8-texel gutter, so a page just outside the circle that a listed neighbour needs for its gutter is not listed; it is baked later if the game asks for it.

**Known shortcuts:** `--layers` knows only `s2` and `aerial`; the aerial max defaults to 16 (design wants it capped by the layer's L18 and by size); no bandwidth limit option; no per-layer progress; no saved flight-plan input; no test of the real Sentinel-2 or aerial layers inside the tool's run (tests use fake layers; the real one was run once live); no `--yes` prompt for big requests (the dry-run is the guard).

**Checks run:** `dotnet build EarthStream.slnx -p:DeployToMods=false` 0 warnings, 0 errors; Bake tests 130/130 (21 new), Core 159/159. Live: `area --lat 46.25 --lon 6.15 --radius-km 2 --max-level 11 --layers s2` into a temporary cache root: 10 pages (L5 to L10 one each, L11 four), 22 s, 28.7 MB fetched (28.7 MB of blocks on disk), 1.5 MB of pages, exit 0; a rerun found all 10 cached and fetched nothing; `status` and `delete --group worldcover` worked on it; the temporary folder was removed. The game was not run and nothing was deployed.

### 10.8 Elevation on demand (GLO-30)

**Files:** new `src/EarthStream.Bake/Heights/{Glo30PageBaker.cs, Glo30Layer.cs}`, `src/EarthStream.Core/Heights/DynamicHeightLayer.cs`, `src/EarthStream/Heights/OnDemandHeights.cs`; changed `src/EarthStream.Core/Heights/{HeightLayerSet.cs, HeightField.cs, HeightPageStore.cs, ClipmapComposer.cs}`, `src/EarthStream/Heights/HeightRuntime.cs` (five marked hooks), `src/EarthStream/Config/EarthStreamConfig.cs` and `mod/mod.toml` (three keys: `onDemandHeights = false`, `onDemandHeightsGuardM = 2000`, `onDemandHeightsGuardAltitudeM = 1000`). Tests: `tests/EarthStream.Bake.Tests/BakeGlo30Tests.cs` (4), `tests/EarthStream.Core.Tests/DynamicHeightTests.cs` (4), fixtures `tests/EarthStream.Bake.Tests/Fixtures/heights/` (7 sparse GLO-30 tiles, 6 reference pages, 3.1 MB, made by `make_glo30_fixtures.py`). Nothing in `src/EarthStream/OnDemand` changed: the height side reads `OnDemandRuntime.Cache` and `Active` only.

**What it does.** *Bake:* `Glo30Layer` (`ondemand_glo30`, group `elevation`, L5..L11, priority 50, bake version 101) bakes h22c10 height pages from the 1° GLO-30 COGs (`Copernicus_DSM_COG_10_<N|S>yy_00_<E|W>xxx_00_DEM`; absent tile = all sea). Per tile: the control-grid mapping and on-demand level rule of the imagery bake (`Resampler.Plan`), always bilinear, on three premultiplied channels (height x land, land, data; land = data and value != 0, the sea in GLO-30 is exactly 0). Tiles are summed. Texel: land when land/data >= 0.5, height = mean land height lifted to at least +0.15 m; else water at -0.3 m (the Starbase sea band; no invented depth). Coverage = data fraction x the imagery's water rule (`WaterRule`, WorldCover through the `worldcover` group's fetcher): land and near-shore water 1, open sea fading to 0 by 3 km, so the stock sea bed and ocean stay offshore. Open-sea pages read no GLO tile and become no-data markers. Datum offset 0 (EGM2008 = KSA sea level). GLO-30 is a DSM: canopy and buildings are in it; no correction. *Core:* `DynamicHeightLayer` is a height layer whose pages exist only once published (immutable hash set, volatile swap, never unpublished; loader reads the page cache on disk). `HeightLayerSet.Open(packs, dynamics)` with no dynamic layer is the old set (`HasDynamic = false`, every reader takes its old path). With one: every reader composites the layers top-down by priority, premultiplied "over"; where the first contributing layer has coverage 1 its answer is returned unchanged (CPU: the same floats; composer: the texel code copied), so inside Starbase's full coverage the pad is bit for bit today's 2.90 m; in Starbase's 25 km feather GLO-30 fills the remainder (no cliff to stock). The dynamic layer covers every face, so no clipmap level is anchored and the window face is always the camera's. Unpublished pages are never requested (the store caches failures for the session). *Mod:* `OnDemandHeights` (only with `heights`, `onDemand` and `onDemandHeights` true) creates the empty layer at install, attaches to the imagery's page cache once `OnDemandRuntime` has started, runs its own `BakeScheduler` (2 workers) and every 15 frames sends camera wants: levels whose texel is at least altitude/2000 in a disc of 1.5 pages + min(altitude, 2 pages) round the camera's ground point, nadir chain first, plus L11 round every craft with a physics bubble and the predicted impact. Cached pages go straight to publishing. Every 30 frames it publishes pending pages, except those whose footprint is within `onDemandHeightsGuardM` of a craft that is landed, rolling, floating, sailing, dragging, bottomed or below `onDemandHeightsGuardAltitudeM` radar altitude, unless that craft (and four points 100 m round it) sits in full hand-baked coverage. Held pages publish once the craft leaves. After a publish: windows at that level and finer are composed again (publish epoch per level, so a tile composed before the publish never counts as done), and moving craft near the new pages get their physics terrain tiles flushed (the arming code's `TerrainGrid.Invalidate`). Status in the log every 60 s (`Heights: elevation on demand ...`).

**Review targets:** `HeightField.SampleComposite` / `SampleLayer` and `ClipmapComposer.ComposeBlockComposite` (the exactness rule, the "never ask for an unpublished page" checks); `DynamicHeightLayer.FinestPublished`/`FinestPublishedAncestor`; the epoch logic in `HeightRuntime` (`Tile.Epoch`, `StaleEpoch`, `MarkLevelsDirty`, jump tiles get -1 when on); `OnDemandHeights.PublishBatch` (guard geometry: angle from page centre to payload corners plus the guard radius; the shield rule); `Glo30PageBaker.Channels`/`Encode`.

**Known issues:**
- A published page that later disappears from disk ("Delete all" in the on-demand window, or the 20 GB LRU) reads as a cached failure once it leaves the store's 256-page LRU, and that point falls back to a coarser published page or stock: the ground can move. Pages under a resting craft stay in the LRU while physics samples them. Do not press "Delete all" while landed with this on.
- A bake-version change: `PageCache.Contains` is version-blind, so a stale page is published, then fails to load (as above). Only after a version bump.
- Land below sea level is lifted to +0.15 m (Caspian shore, Dead Sea, polders flat). Lakes are land at their surface height (GLO-30 flattens them).
- GLO-30 tiles withheld from the public release (Armenia, Azerbaijan) are absent, so stock there. More than 256 tiles under a page (L5/L6 round the poles) gives no data, so stock.
- CPU and GPU blend the feather differently (CPU blends per-layer bilinears, GPU blends texels then interpolates): up to centimetres in the feather only; exact where Starbase coverage is full.
- With the layer on, Starbase's coarse levels follow the camera instead of being anchored: from another cube face Starbase is not drawn (GLO-30 of the camera's face is).
- If the on-demand imagery tier fails or never starts (cache locked by the prefetch tool), elevation stops too; published pages stay. "Delete" of a single group does not pause the elevation bakes (their fetches retry).
- No EarthStream-window line yet (log only); no ShaderCheck config check of the three new keys (that file is outside this section; `mod.toml` still parses with zero warnings in the selftest).

**Probable bug sites:**
- `OnDemandHeights.Shielded` and `FullyCoveredAbove` decide that a resting craft does not guard; if Starbase's full-coverage edge runs within 100 m of a craft, a GLO page could still change the ground a few metres past the probes (craft larger than 100 m, or a long `TerrainGrid`).
- `IsAtRestOrLow`: `GetRadarAltitude` reads the composite field itself; a craft hovering low over stock ground just above 1000 m then descending gets pages published while above, before it lands (intended), and relies on the tile flush for its terrain cache.
- `MarkLevelsDirty` recomposes every window from the new level down after each batch (up to 11 tiles every 30 frames while pages stream in): composer load, possible window lag.
- `HeightPageStore.Read` counts a dynamic page that vanished as a failure and caches it; the prewarm thread may be the first to hit it.
- `Glo30PageBaker.TilesFor` and `MapToTile` across the antimeridian (longitude unwrapped round each tile's centre; not tested off face 3/4).

**Known shortcuts:** one fixed level range (L5..L11) and priority; no anchored levels when on; no live (network) test in the suite; guard and wants are radius rules, not frustum or footprint-of-craft rules; the wants list does not include the far horizon at low altitude (coarse levels only reach about 1.5 pages + 2 pages round the camera).

**Checks run:** `dotnet build EarthStream.slnx -p:DeployToMods=false` 0 warnings; Bake 134/134 (4 new; the six reference pages match the numpy reference bit for bit: worst height and coverage step 0), Core 163/163 (4 new), Driver 111/111 and Predict 74/74 (`dotnet test`); ShaderCheck selftest passed; pytest (baker, buildings, roofs) 219 passed. Fixtures: the Starbase tiles from `D:\KSAData\raw\elevation\copdem_glo30`, five windows from the live bucket (about 3 MB). The game was not run and nothing was deployed.

**In-game test for the lead (ask Oliver first; about 35 s boot plus the scenario each):**
1. Deploy to the test profile: `powershell -ExecutionPolicy Bypass -File scripts\deploy-test.ps1 -ModDir .\mod, .\driver-mod -SafeMode false -Set "heights=true,heightsDebugMarkers=true,heightsOceanMask=false,onDemandHeights=true"` (onDemand is already true).
2. `run-windowed.ps1 -Scenario heights-pad -TimeoutSec 400`: driver-result.json terrain height at OLM-A 2.6-3.0 m as before (the pad must not change); markers half-sunk; every pose looks as in the last heights-pad run (all poses are inside Starbase's full coverage, so nothing there may change); log lines `Heights: elevation on demand attached ...` and, after a minute, a status line with `published` > 0 and `failed 0`.
3. `-Scenario heights-coast -TimeoutSec 600`: `inland-80km-3km` crosses the edge of Starbase's coverage (about 97.95 W): the ground must run smoothly from Starbase's heights into GLO-30 with no step or wall at the feather; `far-400km-horizon` shows no holes or flicker at the coverage edge.
4. `-Scenario heights-drop -TimeoutSec 300`: the capsule lands at OLM-A, Situation Landed, radar altitude near 0, and it does not jump or sink after landing (log: no `published` batch should move it; the pad is shielded).
5. Optional, outside Starbase: `-Scenario gulf-overview` (Houston 50 km nadir): real relief and coastline heights after baking; check the log for `held` counts and no exceptions.
Oliver's flight build stays on `onDemandHeights = false` (shipped default), which leaves the heights exactly as today.

### 10.9 More sources

**Files:** new `src/EarthStream.Bake/Layers/EarthIndex.cs` (MGRS decode, `EarthIndexCatalogue`, `EarthIndexSource`, `EarthIndexBlend`), `src/EarthStream.Bake/Layers/EarthIndexCatalogueData.g.cs` (generated, 17,849 tile ids, 99 KB), `src/EarthStream.Bake/Heights/Usgs3dep.cs` (`NavdToKsa`, `TnmCatalogue`, `DemDataFeather`, `Usgs3depPageBaker`, `Usgs3depLayer`), `src/EarthStream.Bake/Heights/NavdEgmData.g.cs` (generated NAVD88 - EGM2008 table, CONUS, 0.5 degree, cm); tools `tools/baker/{earthindex_catalogue.py, eitone.py, geoid_table.py}`. Changed: `Bake/PageBaker.cs` (`RasterResample`, `ResampleEachAsync`; `ResampleAsync` now sums its results), `Bake/Colour.cs` (`ReflectanceTone.EarthIndexV7`), `Layers/Sentinel2Layer.cs` (`S2Source`, name `ondemand_s2ei`), `Layers/AerialLayer.cs` (bake version 1002 over Earth Index), `src/EarthStream/Config/EarthStreamConfig.cs` (`s2Source`, `onDemandHeights3dep`, enum `Sentinel2Source` kept in the config file because ShaderCheck compiles it without Bake), `OnDemand/OnDemandRuntime.cs`, `Heights/OnDemandHeights.cs` (several dynamic layers), `Heights/HeightRuntime.cs` (one line: `Layers`), `tools/EarthStream.Prefetch/{Cli.cs, ModToml.cs}`, `tools/ShaderCheck/SelfTest.cs` (one check), `mod/mod.toml` (two keys, both default/off). Tests: `tests/EarthStream.Bake.Tests/SourcesTests.cs` (11, two opt-in), fixtures `Fixtures/sources10_9/` (two `.esrec` recordings of the live reads, 11 MB, and four reference pages).

**What it does.** *Earth Index* (`s2Source = "earthindex"`): L9..L12 come from Earth Index TCI instead of the WorldCover composite; L5..L8 mosaic and the water rule unchanged. Licence (source.coop README, read in full): CC-BY 4.0, attribution only, derived from Copernicus Sentinel-2; nothing against a free mod. Tiles for a page: MGRS squares of the zone(s) under the page ±1, from 9 x 9 projected samples with a 500 m margin, looked up in the generated list (no network listing). TCI is linear: scale 0.3/255 to reflectance, then the Sentinel-2 tone with its own gain (1.025, 0.942, 0.933): the median of six places (Starbase 0.86-0.91, Frankfurt 0.86-0.96, Alps 1.35-1.77, Nile 0.90-1.22 red clipped, Paris 0.62-0.73, Manaus 1.27-1.55). Overlaps: each tile is resampled on its own (`ResampleEachAsync`), then weighted per texel by edge ramp (smoothstep 0..9.5 km from its edge) x home-zone factor (1 in its UTM zone, to 0 by 5 km outside), floor 1e-3; colour = weighted mean, alpha = max. Weights depend on ground position only, so neighbouring pages agree (recorded pair: shared gutter identical). Own layer name `ondemand_s2ei` (version 1), so caches never mix; the aerial layer keeps its name but bakes version 1002 over Earth Index (its ladder colour reads the layer below). *3DEP* (`onDemandHeights3dep = true` with `onDemandHeights`): layer `ondemand_3dep`, group `elevation`, L11..L15, priority 60 (GLO-30 50, Starbase 100 still wins inside its coverage), contiguous US only. Tiles from the TNM Access API per 0.1 degree cell (memoised); an older tile 98 % inside a newer one's bbox is dropped. Per tile as GLO-30 (on-demand overview rule, bilinear on height x land, land, data; tiles summed), ITRF2014 to NAD83(2011) at the publication date. Water: a pixel equal to its four neighbours (hydro-flattened) and below 0.6 m KSA becomes water at -0.3 m. Heights: NAVD88 + 0.02 - (D - D_Starbase) per texel (design 1, elevation). Coverage = data x edge feather (250 m smoothstep inside the lidar's data, on a fixed 1/2400 degree grid from each tile's 32 m overview) x the water rule. `OnDemandHeights` now carries a list of dynamic layers: one scheduler, a loader and publish per layer, wants to the finest level of each.

**Review targets:** `EarthIndexBlend.Combine` (weights, alpha max, the floor); `EarthIndexCatalogue.TilesFor` (zone list, margin, the 6 degree guard); `Mgrs.Decode` (northing cycle by band, Norway/Svalbard zones); `PageBaker.ResampleAsync` refactor (meant byte-identical: all older Bake tests still match their references); `Usgs3depPageBaker.Channels` (flat test) and `AccumulateAsync` (offset x land added after the sum); `DemDataFeather.ComputeChunkAsync` (margin 8 cells = 370 m against a 250 m ramp); `OnDemandHeights.UpdateWants`/`PublishBatch` with two layers.

**Known issues:**
- TCI clips at reflectance 0.3: bright sand, salt flats, snow and roofs are flat white-ish (45 % of Nile pixels at /8). The fix is the B04/B03/B02 bands (about 1.8x the bytes); not done.
- One global gain; place-to-place spread 0.62..1.77, so Earth Index sits brighter or darker than WorldCover and the L8/L9 step is larger in places (Alps, Manaus, Paris).
- Starbase in Earth Index shows a small white plume west of the launch site in the L12 preview (a medoid kept a cloud or smoke); the hand-baked aerials cover it.
- Switching `s2Source` rebakes the aerial pages (version 1002 against 2), and the other source's pages stay on disk until the LRU removes them.
- 3DEP: unflattened ground near sea level (tidal flats at Boca Chica, 0.0-0.2 m) stays land flush with the sea. The hand bake calls it water through NDWI and OSM; inside Starbase the hand bake wins, elsewhere it shows.
- 3DEP is bare earth, GLO-30 a DSM: at the lidar edge (250 m feather) trees and buildings fade out; the border preview shows 3DEP 0.5 m below the hand bake at L11 (median, p10 -1.6, p90 +0.4), probably the hand bake's GLO-30 and 2018 lidar mix; not chased.
- The 0.13 m constant step between 3DEP and GLO-30 conventions (design rule), and the 0.5 degree NAVD table is up to about 1-2 cm off between nodes (exact at Starbase by construction).
- Fixtures are `.esrec` recordings of live reads, not `.gtif` files made by a Python twin as the brief asked (the twin would have been a second blend and datum implementation); 11 MB.

**Probable bug sites:**
- `Mgrs.Decode` near the 80/84 degree band edges and zone 31V/32V/X exceptions (25 real transforms checked, none in X).
- `EarthIndexCatalogue.TilesFor` across the antimeridian (zones 60/1 via modulo; not tested with a page spanning 180).
- `DemDataFeather`: masks are judged at tile bbox ±0.001 degree and the overview's pixel; a lidar edge inside a coarse overview pixel can move by 32 m; the cache evicts chunks by insertion order, not use.
- `TnmCatalogue.Supersede` compares bboxes in degrees; two projects with different tile grids both stay and are averaged (seams where their surfaces differ by survey year).
- `OnDemandHeights` Pending keyed by (layer, key): a page baked by both layers publishes in one batch per layer; epochs are per level, so fine, but untested in game.

**Known shortcuts:** no STAC use (the bucket list is baked in, refreshed by the script); no Earth Index in the prefetch tool's `--layers` beyond what `s2Source` in `mod.toml` selects; no 3DEP in the prefetch tool; no S1M; lakes above 0.6 m stay land at their surface; no EarthStream-window line for either source.

**Checks run:** `dotnet build EarthStream.slnx -p:DeployToMods=false` 0 warnings, 0 errors; Bake 145/145 (11 new; the four recorded pages bake again bit for bit), Core 163/163, Driver 111/111 and Predict 74/74 (`dotnet test`); ShaderCheck selftest passed (with a new check of the two keys; `mod.toml` parses with zero warnings). **pytest was not run**: pytest is not installed in any Python on this machine now (3.13, 3.14, miniconda); the three new scripts byte-compile, and no existing Python module was changed. Previews in `D:\KSAData\previews\sources10_9\` (looked at): Earth Index against WorldCover at Starbase, in the 14RPP/14RPQ overlap (no seam), across the 6 E zone line and at Geneva; 3DEP against the hand bake at OLM-A L13 (land median difference 0.000 m, median |d| 0.010 m over 158k texels) and GLO-30, and at the Rio Grande lidar edge with its coverage ramp. Network: roughly 90-100 MB in all (estimate, not metered; under the 120 MB allowed). The game was not run, nothing was deployed, nothing committed.

### Stutter fix (15 Dec, after the overnight build)

**Commits:** b063273, 67a0e21, 802dd76.

**Files:** `src/EarthStream/FrameProbe.cs` (new), `src/EarthStream.Core/Residency/PageSelector.cs`, `src/EarthStream/Streaming/StreamingEngine.cs`, `src/EarthStream/Gpu/VtRuntime.cs`, `src/EarthStream.Bake/Cache/PageCache.cs` (`IsNoDataAtOrAbove`), `src/EarthStream/OnDemand/OnDemandPageSource.cs` (`MayHaveData`), `src/EarthStream.Bake/Layers/AerialLayer.cs` (`MayCover` memo), hooks timed in Heights/Buildings/Clutter, `frameProbe` key, scenario `stutter-low`.

**What was wrong:** at 300 m the camera page selection took ~48 ms on the main thread every frame (19 fps). Measured with `frameProbe = true`: GC pauses 1-3 ms, uploads < 0.1 ms, fetch and bake already off the main thread.
1. The selection walked every node inside the horizon down to L18, then cut to the 640-page budget. Now best-first by PathMin, stopping at the budget: identical set and threshold (test against the old walk, 720 cases). 48 -> 22 ms.
2. No-data pages don't count toward the budget, so the walk still descended under them. `MayHaveData` is now false under a no-data marker; the walk is capped at 32x the budget in pops. 22 -> 19.6 ms.
3. The remaining cost was ~3,900 coverage calls at ~5 us in `AerialLayer.MayCover` (68-point trig footprint). Memoised per key. 19.6 -> ~2.1 ms.

**Result:** stutter-low (300 m, Starbase warm, LC-39A cold): 75-82 fps, EarthStream main thread ~2.3 ms a frame, 1-3 frames over 25 ms per 5 s.

**Review targets:**
- Best-first equivalence argument: child PathMin <= parent PathMin; the (MaxPages+1)th popped data node's PathMin is the cut.
- `IsNoDataAtOrAbove` assumes a no-data page has no data anywhere below it. True for "no source covers the page" and "all open water" (water grid shared by all levels). Possibly false for `EncodeDisplay` returning null on a page whose alpha rounds to 0 everywhere, while a child's feathered edge reaches 1/255 (a faint edge lost).
- The work cap (32x budget) can make the selection coarser than the budget allows if a source's `MayHaveData` is true where `HasPage` is false over large areas.

**Probable bug sites:**
- `AerialLayer._mayCover`: a ConcurrentDictionary cleared at 2^18 entries. A clear while bake threads read is safe, but the memory is unbounded between clears (fine at 2^18 x ~40 B).
- `PageSelector.Last*` diagnostics are `[ThreadStatic]`: read from the main thread only.

**Known shortcuts:** `frameProbe` stays in the code (off by default). The remaining ~1 ms of geometry per frame (`GetBounds` per pop) is not optimised.
