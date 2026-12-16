# Step 2: gap aerials (sharp photos at launch sites other than Starbase)

Built 15 Dec on branch `worktree-agent-a513ccd71704dce9c` (from `feature/streaming-engine` 816c562). Not reviewed yet. Same headings as `step2-code-review.md`.

## Files

- Catalogue, now data-driven:
  - `src/EarthStream.Bake/Layers/AerialCatalogue.cs`: `AerialProject` replaces `NoaaProject`. It is generic: root, URL template with `{x}` `{y}` `{s}`, EPSG, datum shift, epoch, tile size and the tile list as a string. It also adds `AerialBands`, plus per-file `Shift` and `Bands` on `AerialFile`.
  - `src/EarthStream.Bake/Layers/AerialCatalogueData.g.cs`: regenerated with 5 projects.
  - `tools/baker/aerial_catalogue.py`: rewritten for three kinds (`noaa-vrt`, `eri`, `linz`). It checks each project live while generating.
- Aerial layer: `src/EarthStream.Bake/Layers/AerialLayer.cs`.
  - Bands, shift and alpha are taken per file.
  - When a source has no NIR band, the NDWI pass is skipped and NDWI is set to -1 (land).
  - BakeVersion goes 2 to 3, and 1002 to 1003.
- Alpha band as the data mask:
  - `src/EarthStream.Bake/Bake/Sources.cs`: `RasterRequest.AlphaBand`.
  - `src/EarthStream.Bake/Bake/PageBaker.cs`: validates the band and uses it per sample.
- Geo:
  - `src/EarthStream.Bake/Geo/Crs.cs`: `TransverseMercatorCrs` and NZTM2000 (EPSG:2193), plus `GeodeticDatum.Nzgd2000`.
  - `src/EarthStream.Bake/Geo/Georef.cs`: `DatumShift.Itrf2014ToNzgd2000`.
  - `src/EarthStream.Bake/Geo/NzgdDeformation.cs`: bilinear table of displacement at 2020.0 plus velocity. Reverse is by iteration.
  - `src/EarthStream.Bake/Geo/NzgdDeformationData.g.cs`: a 0.25° grid over NZ, made by `tools/baker/nzgd_table.py` from PROJ's LINZ deformation model (`nz_linz_nzgd2000-20180701`).
- WebP for TIFF compression 50001:
  - `src/EarthStream.Bake/Tiff/WebP.cs`: the container (VP8 / VP8L / VP8X + ALPH) and the ALPH unfilters.
  - `src/EarthStream.Bake/Tiff/WebPLossless.cs`: VP8L, per RFC 9649.
  - `src/EarthStream.Bake/Tiff/Vp8.cs`: lossy key frames. It matches libwebp exactly.
  - `src/EarthStream.Bake/Tiff/Vp8Tables.g.cs`: the RFC 6386 reference decoder tables.
  - `src/EarthStream.Bake/Tiff/CogFile.cs`: accepts WebP.
- Tests:
  - `tests/EarthStream.Bake.Tests/GapAerialTests.cs` (new, 10 tests).
  - `tests/EarthStream.Bake.Tests/Fixtures/aerials/`: 4.5 MB, rebuilt by `make_aerial_fixtures.py`.
  - `tools/baker/tests/test_aerial_catalogue.py`.
  - Small edits to `GeoProjectionTests`, `SourcesTests`, `LayerHarness` and `LayerLiveTests` (the latter gains 12 launch-site preview areas).

## What it does

### Sources added

All are anonymous HTTPS range reads of COGs. Sources are sorted finest first, and between equals the newer wins.

| Project | Covers | GSD | Format | CRS / datum | Licence |
|---|---|---|---|---|---|
| `EriMilton20241013d` (NOAA ERI, Hurricane Milton, 13 Oct 2024) | KSC: LC-39A, 39B, SLC-40, 41, the VAB | 0.25 m | LZW RGBA (alpha mask), 512 blocks | EPSG:4326 (WGS 84, no shift) | US public domain (NOAA) |
| `EriIan20221001c` (NOAA ERI, Hurricane Ian, 1 Oct 2022) | Cape: as above, plus SLC-37 and LZ-1, filling under Milton | 0.25 m | same | same | same |
| `EriCalifornia20230127a` (NOAA ERI, California storms, 27 Jan 2023) | Vandenberg: SLC-4E, SLC-6, 2W, 3E, 576 | 0.30 m | same | same | same |
| `LinzHawkesBay2025` (LINZ Hawke's Bay 0.2 m Rural Aerial Photos 2025-26) | Mahia LC-1 and all of Hawke's Bay | 0.2 m | WebP RGBA: lossless at full resolution, lossy overviews | EPSG:2193 NZTM2000, NZGD2000 through the deformation model at 2026.0 | CC BY 4.0 |

Notes on the table:

- ERI tiles are cropped to boxes round the launch sites: 28.40-28.80 N, 80.80-80.50 W; and 34.50-34.85 N, 120.75-120.40 W. They are post-storm flights, so they are not used as general cover.
- NOAA 14632 (Starbase) and NAIP are unchanged. The generated catalogue keeps 14632's 691 tile URLs.

### Attribution strings

These are in the catalogue and shown through `AerialLayer.Attribution`:

- "NOAA National Geodetic Survey: Emergency Response Imagery (Hurricane Milton, 13 Oct 2024)". Same pattern for Ian and California.
- "Sourced from the LINZ Data Service and licensed for reuse under CC BY 4.0: Hawke's Bay 0.2m Rural Aerial Photos (2025-2026), Hawke's Bay Regional Council / Woolpert"

### Why ERI rather than Digital Coast

I swept the coastalimagery container: 1203 projects, 1034 of them with STAC. None covers 39A, SLC-40 or SLC-4E with a recent sharp ortho.

- PortCanaveralFL 2019 is 0.5 m and stops at 28.48 N.
- The post-storm Florida projects lie elsewhere.
- Channel Islands and Ventura stop short of Vandenberg.

ERI comes from the same NOAA NGS, is public domain, and is on AWS Open Data (`noaa-eri-pds`).

### Ladder

The ladder is unchanged (no per-site recipe). The one rule change: a source without NIR (ERI, LINZ) cannot compute NDWI, so its opaque texels count as land in the ladder mask. Open sea is still kept out by the water fade of the layer below.

### Overviews

LINZ overviews are lossy VP8 in every tile I checked (two vintages, levels 1-6). Lossless-only WebP would therefore have read only level 0. That is why `Vp8.cs` exists.

### Infeasible (report only)

- **France IGN BD ORTHO**, including D973 French Guiana at 20 cm (Kourou). Only 7z/JP2 downloads and WMTS JPEG exist; there are no COGs. Licence Etalab 2.0, attribution "IGN – BD ORTHO®".
- **Netherlands PDOK**. COG mirrors exist: TU Delft geotiles `Luchtfoto_{year}/RGB_{sheet}.tiff` (25 cm, EPSG:28992) and Source Cooperative. They are JPEG-in-TIFF (compression 7, YCbCr). We have no JPEG decoder, and RD New needs an oblique stereographic projection plus the RDNAPTRANS grid. Licence CC BY 4.0, "Beeldmateriaal Nederland".
- **England EA Vertical Aerial Photography**: ECW inside zips, EPSG:27700. OGL v3.
- **Switzerland SWISSIMAGE 10 cm** and **Austria BEV DOP**: COG/STAC is available, but JPEG.
- **Summary**: a baseline JPEG-in-TIFF decoder would unlock NL, CH and AT. WebP does not help with any of them.

## Review targets

- `Vp8.cs`. It is byte-exact against libwebp on 15 Pillow lossy images and GDAL's lossy overviews (3 COGs). Areas the fixtures do not reach:
  - the simple loop filter (libwebp's encoder never picks it by default);
  - more than one token partition;
  - segment maps with `update_data` but without `update_map`;
  - quantiser deltas;
  - `sharpness > 0`.
- `Vp8.cs:Decode`: the above-right of 4x4 blocks. libwebp replicates the last pixel of the above row at the right edge, and uses 127 on the first row. The code writes that into the spare plane columns.
- `NzgdDeformation`. The table is a 0.25° grid, against LINZ's model, which is finer near faults. It agrees with PROJ to within 10.9 mm at 61 points and 4 epochs. It is clamped outside NZ (Chathams and sub-Antarctic islands are off the grid).
- `AerialProject.Files`:
  - the page box goes through the CRS by its edge points (9 per edge), then the tile rectangles are scanned linearly;
  - LINZ has 1843 tiles, a linear scan per page;
  - the ERI boxes are computed in degrees, with tile padding of 0.0001°.
- `PageBaker.ReadWindowAsync`: `AlphaBand` makes validity a per-sample test on the alpha byte (> 0). Partial alpha counts as fully valid and is not used as coverage.

## Known issues

- SLC-4E's ladder gain is about 1.7. The California ERI flight is dark against Sentinel-2 there (mid-winter, low sun). The L16-L18 previews look natural, not washed out. Watch for a visible step where ERI ends at the box edge onto NAIP.
- ERI imagery is post-storm. Debris or standing water may show at the Cape (Milton, Ian).
- The ERI datum is labelled WGS 84. Its true realisation is not stated. Against NAIP's NAD83 with the Helmert shift, a 1-2 m offset at the ERI/NAIP seam is possible. I did not view any seam: one page per site, for the network budget.
- No NIR at ERI and LINZ sites, so lagoon water (the Banana River next to 39A) counts as land for the ladder fit.

## Probable bug sites

- `WebP.DecodeAlpha`, gradient filter: `left` starts at `prev[0]` as libwebp does. Only Pillow's default filter choice was exercised.
- `AerialProject` parsing of template stems: `{s}` together with `{x}`/`{y}` in one template is untested.
- `NzgdDeformation.Displacement` across the 180° meridian: longitude is wrapped to 0-360 only for negative longitudes. The Chathams would sit at -176.

## Known shortcuts

- ERI is cropped to two hand-picked boxes, rather than a rule over every flight.
- There are no per-source level caps. MaxLevel stays 18, since 0.2-0.3 m sources match L18's roughly 0.2 m texels.
- The NZGD2000 table is stored as int16 mm values (60 KB of source).
- The C# preview list bakes one page per site and level.

## Checks run

- `dotnet build EarthStream.slnx -p:DeployToMods=false`: 0 warnings, 0 errors.
- Tests:
  - Bake tests: 155/155.
  - Core tests: 165/165.
  - Driver tests: 111/111.
  - Predict: exit 0.
  - `ShaderCheck selftest`: passed.
  - `pytest tools/baker`: 102 passed.
- `GapAerialTests`:
  - WebP lossless and lossy decode is byte-exact against Pillow/libwebp (29 images) and against GDAL COG levels, including the real LINZ crop's lossy overviews.
  - NZTM against pyproj: under 0.001 mm at 300 points.
  - The NZGD2000 shift against PROJ: 10.9 mm worst.
  - Alignment against Python/pyproj reference pages, at L17:
    - Mahia: 0.002 m; dropping the shift moves it 0.61 m, so the test can see the datum.
    - LC-39A: 0.001 m.
  - The catalogue finds the right tile at all 5 sites.
- Starbase is unchanged. `aerial_olma_L12`, `L14` (9 pages) and `L16` were rebaked with an unmodified HEAD build from the same cache, and are byte-identical to this branch. The BakeVersion bump is for the new sites only.
- Previews were viewed. They are in `D:\KSAData\previews\aerials_more\`: LC-39A, SLC-40, SLC-4E and Mahia at L16-L18, one page each. All are sharp, with plausible colour and no holes. About 127 MB was fetched for the previews, and a few MB more for the fixtures and the format checks.
- Not run: the game, any deploy, any headless harness.
