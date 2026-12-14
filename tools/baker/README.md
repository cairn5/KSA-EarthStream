# EarthStream page baker

Offline Python tool that reprojects source rasters onto cube-face pages in the format defined in `docs/format.md`, and writes `D:\KSAData\pyramid\<layer>\{layer.json, coverage.json, f<face>\L<level>.pack}`.

Run it with the project venv: `D:\KSAData\venv\Scripts\python.exe` (it needs rasterio, pyproj, numpy, pillow and scipy; pytest for the tests).

```
python tools/baker/bake.py list                          # layers and the complete source files found
python tools/baker/bake.py bake all                      # NOAA, NAIP, Landsat, night, in that order
python tools/baker/bake.py bake starbase_noaa2022 --levels 11-15 --workers 14
python tools/baker/bake.py bake gulf_landsat202507       # incremental: only pages near new tiles are rebaked
python tools/baker/bake.py validate                      # test vector, orientation, reprojection checks
python tools/baker/bake.py preview starbase_noaa2022     # contact sheet, level mosaic, seam crop
python tools/baker/bake.py info starbase_noaa2022        # page counts and sizes per pack
python tools/baker/bake.py osm-polygons                  # regenerate config/naip_override_polygons.json
python -m pytest tools/baker/tests
```

Layers, levels, priorities, tone curves and paths live in `config/layers.toml`. You can override the paths with `--raw/--pyramid/--work/--previews`. Files ending in `.part` are never read.

## How a page is made

1. **Geometry.** Each texel centre (gutters included) goes face uv → direction → lat/lon (`esbaker/cubemap.py`, the game's `DirectionToCubemap` and its inverse). Gutter texels outside [0, 1] go through the extended face plane, which lands on the neighbouring face. Lat/lon then goes to the source CRS with pyproj. That mapping is evaluated exactly on a control grid every 4 texels and interpolated in between; the tests bound the error below 1e-3 texel.
2. **Filtering.** All filtering is done in linear light on premultiplied RGBA, so alpha (coverage) is filtered with the colour.
   - Upsampling (texel smaller than a source pixel): one Catmull-Rom tap per texel.
   - Downsampling: S×S sub-samples per texel (S ≤ 4), each a bilinear tap on the source mip level whose pixels are at most as large as the sub-sample spacing, then averaged. This is a box over the texel footprint: alias-free and slightly soft.
3. **Coarser levels are resampled from the source per level, not box-filtered from finer pages.** The source gets its own linear-light 2×2 box mip chain (`.npy` memmaps under `work\`, built once per source file), so the 2×2 averaging still happens in linear light, on the source's own aligned pixel grid. Every page is then independent:
   - gutters and face edges come out right without fetching neighbour pages;
   - layers can start or stop at any level (NAIP stops at L17, Landsat starts at L5);
   - nothing is re-quantised to 8 bits between levels;
   - an incremental rebake is per page.
4. **Mosaic.** A layer's tiles are combined as a coverage-weighted mean: premultiplied colours and alphas are summed, colour = sum / alpha, alpha = min(1, sum). That is exact across abutting tiles (alphas add to 1 over a seam) and blends where tiles overlap.
5. **Encoding.** Straight alpha, 8 bits.
   - Albedo layers are sRGB-encoded. Landsat reflectance goes through a true-colour tone curve first: black offset per band, gain, mild gamma, soft shoulder above 0.8 so bright sand and concrete keep their detail. It is configurable in `layers.toml`.
   - The night layer stores one brightness value in R=G=B, sRGB-encoded (decode as sRGB to get linear brightness). It is filtered in linear light.
   - Transparent texels get colour bled in from their neighbours, so runtime bilinear filtering does not darken coastlines.
   - Uniform pages are stored as 4-byte constants. Empty pages are not stored.

## Blending (research 04)

Before a blended bake, `bake.py fields all` (footprint edge and open-sea shore distance fields) and `bake.py fit` (colour fields) write their results under `work\<layer>\fields`; every page bake reads them, and their digests are part of each page's signature, so a refit re-bakes what it touches. `fit` runs, in order:

1. Landsat <- stock Earth_Diffuse near the Landsat box edge (25 km low-pass, 150 km taper).
2. NAIP <- NOAA: a global per-channel gain plus a 60 m low-pass field near NOAA's edge and cutouts.
3. Landsat <- aerials (`aerial_match` in layers.toml): under the NOAA/NAIP footprint Landsat's luminance is pulled to the aerial composite's at 400 m low-pass, so the L10 -> L11 change and the feathers match; outside, the ratio is extrapolated from the nearest aerial land and fades to 1 over 20 km. Chroma is matched only partly (`chroma` 0.35 of the smooth 3 km per-channel ratio, clamped to +-`chroma_clamp` 8 %): a full per-channel match carried the aerials' blue cast (median gain 0.47, 0.53, 0.79) into Landsat and turned the ground round the site grey-lavender; it is now about 0.50, 0.53, 0.57. The aerials are never pulled to Landsat. (Until 2026-12-13 they were, within 1.5 km of their edge, which covers the launch site: NOAA came out about x1.5 red, x1.4 green, x1.1 blue in linear light, clipping sand and concrete. That was the washed-out site in the 08:28 starbase-descent run.)
4. The open-sea fill field (`gulf_landsat202507\fields\sea_fill.npz`, `water.sea_fill_field`, `[sea_fill]` in layers.toml): along the whole open-sea coastline of sea_polygons.json, the signed distance to the waterline, the beach colour next to it (aerials 5-40 m inland, NOAA first; Landsat beyond them), the stock colour (Earth_Diffuse mip 0, see `stock.py`) and an along-shore end taper. Under the open-sea cut Landsat paints it: the stock colour brightened halfway towards the beach's luminance at the waterline, back to plain stock over ~1.1 km, coverage 1 to 0 between 500 m and 1.6 km out, both ramps bent by band-limited ground noise and faded out over 4 km towards the chain's ends. It is base class, so the stock biome detail (ripples, texture) carries on through it and the beach dissolves into KSA's stock land (datum A) instead of ending in a line. Only Landsat has it: the 2026-12-13 blend2 fill in the aerial (detail-class) pages came out flat and pale under the detail suppression, a strip with a straight edge and square ends.

## Layer specifics

- **starbase_noaa2022.** L11..L18, priority 100. Uses RGB from the RGBN COGs, with coverage from the GDAL mask. Inside `config/naip_override_polygons.json` (Pad B and the Gigabay, buffered hulls of OSM features), alpha fades to 0 over 12 m so the runtime shows NAIP 2024 there.
- **starbase_naip2024.** L11..L17, priority 90. Full footprint. A per-channel quantile mapping in linear light (fitted at L14 over the overlap with NOAA, away from the override polygons) matches its colour to NOAA. The fit is stored in `work\starbase_naip2024\colour_match.json`.
- **gulf_landsat202507.** L5..L10, priority 10. OLM Landsat ARD v2 tiles (uint16, reflectance × 40000, nodata 65000 = water → alpha 0). The 2-px tile overlaps are cropped by snapping each tile to its 1° cell. A tile counts only once its red, green and blue files have all landed. Re-running bakes only the pages that can see new tiles.
- **night_gibs2016.** L5..L9. GIBS 500m TileMatrixSet level-7 PNGs. Tile (row, col) spans lon −180 + 2.25·col and lat 90 − 2.25·row. GIBS styles VIIRS_Night_Lights as an overlay: grey R=G=B plus an alpha, both rising with radiance (R ≈ 255·(A/255)^1.8), alpha 0 where it is dark. So alpha is brightness, not coverage. The baker takes the tile composited over black (R·A/255²) as the display value and gives every texel full coverage; dark pages become constant pages.

**Datum.** Page lat/lon are WGS84, whose current realisation matches ITRF2014 to a few cm. NOAA (EPSG:6343, NAD83(2011)) and NAIP (EPSG:26914, labelled NAD83 but in NAD83(2011) coordinates) are plate-fixed, about 1.1 m from ITRF2014 at Starbase. That is ~3 texels at L17. PROJ's default EPSG:4326 → NAD83 operation is a null shift, so the baker applies the 14-parameter time-dependent Helmert "ITRF2014 to NAD83(2011)" at the imagery epoch (`datum_shift`, `datum_epoch` in `layers.toml`; `esbaker/datum.py`), then the source's map projection. Landsat and GIBS are EPSG:4326 and need no shift.

`coverage.json` rectangles use inclusive `x1`/`y1`. `layer.json` carries a few extra keys beyond format.md v0 (`pageCounts`, `colourEncoding`, `alpha`, `coverageBounds`, `cutouts`, `colourMatch`); readers may ignore them.

## Height layer (`bake_heights.py`, design 09)

`starbase_heights`, kind `height`, L5..L15, face 3, texel code `h22c10` (esbaker/heightcodec.py; golden vectors in the tests), written into `D:\KSAData\pyramid_h1\starbase_heights`. Nothing is downloaded; the inputs are the 1 m USGS lidar, Copernicus GLO-30, the NOAA aerial's NIR band and the OSM coast, all under `D:\KSAData\raw`.

```
python tools/baker/bake_heights.py prepare      # ground stack under D:\KSAData\work\heights\stack (about 5 min)
python tools/baker/bake_heights.py bake         # pages (about 15 min on 14 workers, 240 MB)
python tools/baker/bake_heights.py validate     # stock false land, level-availability residual, determinism and gutters
python tools/baker/bake_heights.py preview      # hillshade + water mask PNGs under paths.previews
```

- **Ground stack** (esbaker/heightbuild.py). Three fields on power-of-two cells (1 m .. 1024 m, UTM 14N, the lidar's own grid, ITRF2014 -> NAD83(2011) shift as for the imagery): land height `hl`, water height `hw`, water fraction `wf`. The lidar box is built at 1 m in 2048 m tiles: the lidar's exactly-flat regions (hydro-flattened water, below +0.6 m), NDWI water on lidar ground below +0.5 m, lidar returns below -0.15 m, and GLO-30's exact zeros where there is no lidar; lidar land feathers into GLO-30 (90 m opening, 45 m Gaussian) over 250 m. Heights are NAVD88 + 0.02 m. Water takes `-(0.3 + min(k d, cap))` with `d` the distance from the bank and `(k, cap)` per kind (flats 0.075/1 m, Rio Grande 0.10/3 m, open Gulf 0.01/15 m, blended smoothly); land is at least +0.15 m, lifted at the bank and ramped over 3 m. Each coarser level is the 2 x 2 area average of the one below, premultiplied by class (waterclass.downsample2).
- **Pages** (esbaker/heights.py). A texel's height is a pure function of its face-grid position and level: tap the three fields at its level's cell size (float32 Catmull-Rom, NaN-aware; not the colour path), average 2 x 2 sub-samples (levels below 15), then re-carve: water fraction 0.5 or more takes `min(hw, -0.3)`, else `max(hl, +0.15)`. So nothing falls in (-0.3, +0.15) m at any level and the shoreline does not move with level. Coverage is `CoveragePlan`: 25 km smoothstep ramp over land on the north, south and west sides (bent by ground noise), offshore 1 out to 10 km from the real coast and from stock false land, then 0 over 10 km (`offshore.npz`, from the stock `Earth_Height.ktx2` read directly). Quantisation is dithered by a hash of (face, level, face-grid texel), so gutters equal the neighbour's payload and a page baked alone equals one baked in a batch.
- **Pages written.** Up to L11 every page touching the region with coverage above 0; L12..L15 only where the lidar feather weight is above 0, plus one page more.
- **Flatten.** `config/flatten_starbase.json` is a stub: Pad A at 2.90 m is M3.
- **Imagery with the sea kept.** `config/layers_h1.toml` rebakes NOAA, NAIP and Landsat into `pyramid_h1` with `water_cut = "none"` and Landsat's fill in `mode = "seabed"` (layers.py: coverage follows the height layer's offshore ramp, colour is the beach colour fading to a dark neutral with water distance from land). `bake.py --config tools/baker/config/layers_h1.toml bake <layers> --dry-run` plans and estimates without writing.
