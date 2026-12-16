# EarthStream data viewer

A local web map for looking at the downloaded raw data and the baked pyramids side by side,
plus a script that writes static preview PNGs.

## Run the server

```
D:\KSAData\venv\Scripts\python.exe tools\viewer\serve.py
```

Then open http://127.0.0.1:8765/. Options: `--port`, `--host`, `--data <root>` (default
`D:\KSAData`, or set `EARTHSTREAM_DATA`), `--workers <n>` (parallel tile renders).
`--pyramids <dir>` (repeatable) adds another folder of baked layers besides `<data>\pyramid`,
for example the baker's test output:

```
D:\KSAData\venv\Scripts\python.exe tools\viewer\serve.py --pyramids D:\KSAData\work\baker\_validation\pyramid
```

The baker's `test_orientation` layer is a quick sanity check of the page maths: at OLM-A it
should show an upright blue "F" (stem north, arms east), with red rising east and green rising north.

- Leaflet comes from the unpkg CDN. There is no basemap, so the map makes no requests to
  public tile servers.
- The layer list shows every source. Sources that are still downloading are greyed out.
  Press **rescan** after a download finishes. The server re-indexes on its own every 15 s.
- **Compare**: pick layer A and layer B. Tick *swipe* to show B only to the right of the
  draggable bar, or use the B opacity slider.
- **Click** anywhere to probe that point. You get the DEM, MSH, nDSM and Copernicus height,
  plus the point's cube face, u/v, and page and texel at L5/10/11/14/17/18 (format.md maths).
- **Page level** pins the level used by baked layers and the page-grid overlay (0 to 27;
  larger values are clamped). Leave it empty for automatic, which picks roughly one page
  per screen tile.
- Layer titles and OSM tags are shown as text, never as HTML.

## Layers

| id | source (under `D:\KSAData\raw`) | rendering |
|---|---|---|
| noaa | `imagery/noaa_14632/*.tif` | bands 1-3 true colour |
| naip | `imagery/naip_2024/*.tif` | bands 1-3 true colour |
| dem | `elevation/usgs_1m/*.tif`, `elevation/usgs_opr*/*.tif` | colour ramp x hillshade (z x4) |
| msh | `elevation/usgs_msh/*.tif` | colour ramp x hillshade (z x2) |
| ndsm | msh minus dem | heat ramp, sqrt scale 0-60 m; cells under 1 m are transparent |
| copdem | `elevation/copdem_glo30/*.tif` | hillshade with a light tint |
| landsat | `global/olm_landsat_v2_202507/<tile>/{red,green,blue}.tif` | one 1-99 % stretch for the whole layer, so tiles join without seams |
| night | `night/gibs_viirs_2016_l7/<row>_<col>.png` | brightness doubles as alpha (overlay) |
| pages | (computed) | cube-face page outlines, coloured by face |
| baked_* | `D:\KSAData\pyramid\<layer>\` | pages sampled bilinearly, falling back to coarser ancestors |
| OSM | `osm/starbase_osm_map_20261212.json` | GeoJSON vector: buildings, tanks, pads, structures, water, coastline |

- Ramp ranges for the elevation layers come from percentiles of a decimated sample of their
  files, rounded out to whole metres. The legend shows the numbers in use.
- The lidar layers (dem, msh, ndsm) render only from z11, in the page and on the server, as
  one low-zoom tile would open hundreds of small files.

### Datum

NOAA, NAIP and the USGS lidar are in NAD83(2011), about 1.1 m from the WGS84/ITRF2014 frame
of the pages, the game and OSM. The viewer maps every output pixel through the baker's own
`esbaker.datum.Georef`, with the shift and epoch read per source from
`tools/baker/config/layers.toml` (NOAA @2023.0, NAIP @2024.8). The lidar has no baker
layer yet, so `viewerlib/datum.py` gives it the same shift @2022.5. The layer status line
shows the policy in use. Measured over the pads at z19, raw NOAA and baked
`starbase_noaa2022` now register to 0.0 px (with GDAL's default null shift they were
1.06 m E-W and 0.38 m N-S apart). If `esbaker` cannot be imported, the status line says
"datum shift UNAVAILABLE" and raw layers fall back to the null shift.

### Cache

Tiles are cached under
`D:\KSAData\work\viewer_cache\tiles\<layer>\<folder signature>\<z>\<x>\<y>[_level<N>][~<tile signature>].png`.

- The folder signature covers layer-wide styling: style version, datum policy, ramp range
  or Landsat stretch, or for baked layers the whole pyramid. When it changes, older folders
  are deleted.
- The tile signature covers only the raw files under that tile (Landsat: all three bands).
  So a file that finishes downloading re-renders just the tiles it touches, not the
  whole layer.
- Baked layers are re-statted every 2 s (size and nanosecond mtime of every pack,
  `layer.json` and `coverage.json`). A rebake swaps in a fresh reader, so no old pack
  index, decoded page, coverage or `layer.json` survives it. A tile is only cached if its
  inputs did not change while it was rendering.
- The whole cache folder is safe to delete.

## Previews

```
D:\KSAData\venv\Scripts\python.exe tools\viewer\render_previews.py [--views starbase,pads,gulf] [--layers noaa,ndsm]
```

This writes 1600x1000 PNGs to `D:\KSAData\previews\viewer\<view>_<layer>.png`. Each one
has a title, attribution, scale bar and legend burned in. Layers with no files yet are
skipped and noted in the log. A baked layer is added to a view only if it covers at least
5 % of it and its finest texel is at most 8 view pixels wide. So the Starbase bakes are
not posted as specks on the Gulf view, and the Gulf bakes are not posted as blur over the
pads.

## Tests

```
cd tools\viewer
D:\KSAData\venv\Scripts\python.exe -m unittest discover -s tests -v
```

The tests build a small synthetic data root in a temp folder, so they never need the real
downloads.
