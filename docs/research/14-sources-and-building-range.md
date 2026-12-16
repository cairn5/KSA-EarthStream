# Research 14: photos and ground for the UK, Europe and New Zealand, and how far buildings are drawn

16 Dec 2026. Sections 1 and 2 are not built; section 3 is. "Tested" = a real tile was fetched and looked at. Licences: R = read at the source, S = seen only in a search summary; S must be read before use. None of these services was tried under the load of many players.

## 1. Photos

No key or account needed. Already in the mod: Netherlands, Switzerland, France, Spain, Austria, US, Mahia.

WMS rows need `{bbox}` in `AerialTiles`, and this suffix: `&SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&STYLES=&CRS=EPSG:3857&WIDTH=256&HEIGHT=256&FORMAT=image/jpeg&BBOX={bbox}`

| Place | Address | Detail | Licence | Work |
|---|---|---|---|---|
| New Zealand | `https://nz-imagery.s3.ap-southeast-2.amazonaws.com/` | 0.2-0.3 m regions, 0.04-0.1 m towns | CC BY 4.0 (R) | catalogue, below |
| Czechia | `https://ags.cuzk.gov.cz/arcgis1/rest/services/ORTOFOTO_WM/MapServer/tile/{z}/{y}/{x}` | 12.5 cm, 2024-25 | CC BY 4.0 (R) | table row |
| Luxembourg | `https://wmts.geoportail.lu/opendata/wmts/ortho_latest/GLOBAL_WEBMERCATOR_4_V3/{z}/{x}/{y}.jpeg` | 10 cm | CC0 (R) | table row |
| Poland | `https://mapy.geoportal.gov.pl/wss/service/PZGIK/ORTO/WMTS/StandardResolution?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0&LAYER=ORTOFOTOMAPA&STYLE=default&FORMAT=image/jpeg&tileMatrixSet=EPSG:3857&tileMatrix=EPSG:3857:{z}&tileRow={y}&tileCol={x}` | soft at z17 | any use (R), service rules not read | table row |
| Estonia | `https://tiles.maaamet.ee/tm/tms/1.0.0/foto@GMC/{z}/{x}/{-y}.jpg` | 20-25 cm | open data licence (R) | row, flipped y |
| Portugal | `https://geo.dgterritorio.gov.pt/wms/ortos2025?LAYERS=Ortos2025-RGB` | 25 cm, 2025 | CC BY 4.0 (R) | row, bbox |
| Flanders, Brussels | `https://geo.api.vlaanderen.be/OMWRGBMRVL/wms?LAYERS=Ortho` | 15 cm (S) | Flemish Open Data 1.2 (R) | row, bbox |
| Slovakia | `https://zbgisws.skgeodesy.sk/zbgis_ortofoto_wms/service.svc/get?LAYERS=1,2,3` | 25 cm (S), 2 s a tile | CC BY 4.0 (S) | row, bbox |
| Finland | `https://tiles.kartat.kapsi.fi/ortokuva?LAYERS=ortokuva` | a volunteer's mirror | CC BY 4.0, photos not named (R) | row, bbox |
| Japan | `https://cyberjapandata.gsi.go.jp/xyz/seamlessphoto/{z}/{x}/{y}.jpg` | varies | credit line (R) | table row |

### Germany: 15 state services, all WMS, mostly 20 cm. The federal service is closed (403).

| State | Address up to the suffix | Licence |
|---|---|---|
| Baden-Württemberg | `https://owsproxy.lgl-bw.de/owsproxy/ows/WMS_LGL-BW_ATKIS_DOP_20_C?LAYERS=IMAGES_DOP_20_RGB` | dl-de/by-2-0 (R) |
| Bavaria | `https://geoservices.bayern.de/od/wms/dop/v1/dop20?LAYERS=by_dop20c` | CC BY (R) |
| Berlin, Brandenburg | `https://isk.geobasis-bb.de/mapproxy/dop20c/service/wms?LAYERS=bebb_dop20c` | dl-de/by-2-0 (R) |
| Bremen | `https://geodienste.bremen.de/wms_dop20_2023?LAYERS=DOP20_2023_HB` | CC BY (R) |
| Hamburg | `https://geodienste.hamburg.de/wms_dop_zeitreihe_unbelaubt?LAYERS=dop_zeitreihe_unbelaubt` | dl-de/by-2-0 (R); the text also names a closed Maxar licence |
| Hesse | `https://www.gds-srv.hessen.de/cgi-bin/lika-services/ogc-free-images.ows?LAYERS=he_dop20_rgb` | any use (R) |
| Lower Saxony | `https://opendata.lgln.niedersachsen.de/doorman/noauth/dop_wms?LAYERS=ni_dop20` | CC BY (R) |
| Mecklenburg-Vorpommern | `https://www.geodaten-mv.de/dienste/adv_dop?LAYERS=mv_dop` | CC BY (R); watermark seen |
| North Rhine-Westphalia | `https://www.wms.nrw.de/geobasis/wms_nw_dop?LAYERS=nw_dop_rgb` | dl-de/zero (R) |
| Rhineland-Palatinate | `https://geo4.service24.rlp.de/wms/rp_dop20.fcgi?LAYERS=rp_dop20` | dl-de/by-2-0 (R) |
| Saarland | `https://geoportal.saarland.de/freewms/truedop?LAYERS=sl_dop20_rgb` | dl-de/by-2-0 (S) |
| Saxony | `https://geodienste.sachsen.de/wms_geosn_dop-rgb/guest?LAYERS=sn_dop_020` | unresolved; 20 s a tile |
| Saxony-Anhalt | `https://www.geodatenportal.sachsen-anhalt.de/wss/service/ST_LVermGeo_DOP_WMS_OpenData/guest?LAYERS=lsa_lvermgeo_dop20_2` | dl-de/by-2-0 (S) |
| Schleswig-Holstein | `https://dienste.gdi-sh.de/WMS_SH_DOP20col_OpenGBD?LAYERS=sh_dop20_rgb` | CC BY (R) |
| Thuringia | `https://www.geoproxy.geoportal-th.de/geoproxy/services/DOP?LAYERS=th_dop` | CC BY (R) |

### United Kingdom: nothing to read live

- **London:** the only open photo found is the Environment Agency's: 40 cm, flown August 2007 to October 2008, OGL v3, as ECW in zips. It would need converting and hosting. Heathrow, Wembley and Croydon are not in it.
- **Newer photos** of Great Britain (APGB, Bluesky, OS) are licensed or for the public sector only (S).
- **Northern Ireland:** the coast only, 2021, false colour.
- Permission to trace in OpenStreetMap is not permission to show.
- **Worth watching:** Mapterhorn Imagery (`https://tiles.mapterhorn.com/imagery/{z}/{x}/{y}.webp`) gathers open photos. High detail in Switzerland only so far; London is the 10 m satellite.

### New Zealand: how to find the right file

Files are WebP COGs in EPSG:2193, which the mod reads already for Mahia. There are 910 surveys. Computing file names worked in 3 of 5 tries, so ship a small index instead: survey, outline (`capture-area.geojson`), grid. LINZ's own drawing order is in `linz/basemaps-config`, `config/tileset/aerial.json`. LINZ Basemaps itself needs a key.

### Left out

Norway's mainland, Sweden and Denmark (official services need a login), Lithuania (asks to be mailed first), Ireland (licensed, S), Italy (terms unclear), Latvia (no answer). Wallonia, Slovenia, Australia and Canada: tiles work in places, licences not settled.

## 2. Ground heights

**Mapterhorn** (`https://tiles.mapterhorn.com/{z}/{x}/{y}.webp`) has the open national lidar in one set of tiles. No key; caching and app use allowed, no rate limit "currently" ([FAQ](https://mapterhorn.com/faq)). Terrarium heights in lossless WebP, 512 px. The mod's own WebP reader decodes them in 7 to 33 ms, with the same range as Python's.

| Place | In it | Seen |
|---|---|---|
| England, Wales, parts of Scotland | 1 m, OGL | London, Scafell, Snowdon, Edinburgh |
| New Zealand, where flown | 1 m, CC BY 4.0 | Wellington, Mahia, Mt Cook; **not** Milford Sound |
| France | 0.5 to 5 m | Paris |
| Germany, all states | 1 m | Berlin |
| Switzerland, Austria, Denmark, Norway, Sweden, Finland, Poland, Portugal, Belgium | 0.4 to 2 m, Poland in part 5 m | Zermatt, Lauterbrunnen, Andøya |
| Netherlands, Czechia, Italy, Spain | 0.5 to 10 m, mixed | |
| Ireland, Northern Ireland, Ben Nevis, Kourou | **no real detail** | all four |

Sources and licences: `https://download.mapterhorn.com/attribution.json`.

**What to mind**
1. **A fine zoom is no proof of lidar.** Where there is none, the tiles are smoothed 30 m data with trees and roofs in it, worse than ours. `coverage-index.pmtiles` (1.6 MB) says which sources each z12 tile has, not which part of the tile.
2. **Sea level differs by country.** Each needs an offset to our heights, as the US has. Not measured.
3. **Rounding:** 0.5 m at z12, 0.125 m at z14, 0.03 m at z16. Use z14 and finer close up.
4. **One small project hosts it.** There is a mirror on source.coop. They log IP addresses for up to 30 days.

**Direct sources** that also work: Wales (one 48.6 GB COG with overviews), England (WCS, 1 m, no account), Netherlands 0.5 m (PDOK), Scotland's new national survey (`srsp-open-data`, flown until July 2027). New Zealand's own files are LERC, which the mod cannot read.

## 3. How far buildings are drawn

**Built the same day.**
- Small buildings 2.5 to 8 km, large 4.5 to 10 km, the biggest 8 to 20 km, all three growing together as memory allows (`CityReach`).
- From 2.2 to 2.7 km on, a tile's small buildings are one block (`CityGrid.SmallTile`) of boxes (`CityMesh.BuildBoxes`): 25 m2 and up, beyond 4 to 4.6 km 60 m2 and up.
- A block that changes shape dissolves in over the old one, which then dissolves; one that leaves range dissolves. Only a block that has to make room goes at once.
- Roofs go back to plain colours from 8.8 km, before their photo is given up. Before, a tower that had been seen near by lost its roof there (read in the code, not seen in the game).

Flown over Houston and Miami, old build against new (`scripts/scenarios-reach.json`). From 4 km up, houses are there to 5.8 and 5.1 km; the old build had none. Low pass over the centre, typical frame and worst 1 %: Houston 13.5 / 20.2 ms before, 13.5 / 19.4 after; Miami 14.0 / 19.5 and 13.9 / 18.9. Single flights. The change from one shape to the other, and the fading out, were not looked at in motion.

### What it was before, and the measurements

`CityReach`: small buildings (under 400 m2 and under 20 m high) 2 to 3 km, large 4 to 8 km, the biggest 40 a km2 8 to 20 km. The distance is from the camera and includes its height, so above about 3 km no house is drawn. A quarter of a map tile (about 750 m in London) comes and goes as one, and goes without a fade. Ranges have 12 % of play.

The 3 km is a fixed cap, also where memory is free. Memory for the small buildings, from real tiles (the arena is 96 MB, big buildings come on top):

| Place | To 3 km today | To 5 km | To 8 km | Boxes to 5 km | Boxes to 8 km |
|---|---|---|---|---|---|
| London, City | 36 MB | 97 | 307 | 33 | 105 |
| London, suburb | 35 | 112 | 297 | 38 | 98 |
| Paris | 67 | 149 | 315 | 39 | 81 |
| Houston, suburb | 17 | 47 | 123 | 18 | 47 |
| Wellington | 36 | 74 | 96 | 19 | 25 |
| Titusville | 8 | 15 | 22 | 6 | 10 |
| Oxfordshire | 3 | 14 | 30 | 4 | 9 |

"Boxes" = an estimate: one box of 12 corners (504 bytes) for each building of 50 m2 or more. Today's plain version saves little on houses (Titusville 1 %, London 8 %, Paris 20 to 27 %), since they are simple already.

**The proposal**
1. Let the range of small buildings grow to 8 km where memory allows.
2. Full shape near, boxes from about 2 km.
3. Leave out by size on the screen: sheds first, then houses.
4. Fade out too, with the pattern that fades them in.

To watch: 512 draw slots (beyond some distance use one block per tile instead of four), and building time when many blocks change at once.
