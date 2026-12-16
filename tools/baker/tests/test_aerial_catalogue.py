"""The aerial catalogue generator's pure helpers (tools/baker/aerial_catalogue.py; docs/reviews/step2-gap-aerials.md).

No network: the tile-name grids are checked against corners worked out from LINZ's and NOAA's own geotransforms.
"""
import os
import re

import pytest

import aerial_catalogue as ac

HERE = os.path.dirname(os.path.abspath(__file__))
GENERATED = os.path.join(HERE, "..", "..", "..", "src", "EarthStream.Bake", "Layers", "AerialCatalogueData.g.cs")


def test_topo50_corner_matches_the_linz_geotransform():
    # BJ42_5000_0510 (hawkes-bay_2025-2026_0.2m): GeoTIFF origin (2017600, 5643600), 12000 x 18000 px at 0.2 m.
    assert ac.topo50_corner("BJ42_5000_0510") == (2017600.0, 5643600.0, 2400.0, 3600.0)
    # The sheet's first tile sits at the sheet's NW corner.
    x, y, w, h = ac.topo50_corner("BJ42_5000_0101")
    assert (x, y) == (988000 + 42 * 24000, 6234000 - (ac.TOPO50_LETTERS.index("B") * 24 + ac.TOPO50_LETTERS.index("J") - ac.TOPO50_LETTERS.index("S")) * 36000)
    assert (w, h) == (2400.0, 3600.0)


def test_topo50_corner_skips_i_and_o():
    # Rows: ... BH, BJ (no BI) ...; so BJ is one row below BH.
    bh = ac.topo50_corner("BH42_5000_0101")
    bj = ac.topo50_corner("BJ42_5000_0101")
    assert bh[1] - bj[1] == 36000


def test_topo50_rejects_other_names():
    with pytest.raises(ValueError):
        ac.topo50_corner("BJ42_0510")


def test_dms_and_eri_corner():
    assert ac.dms("0803600") == pytest.approx(80.6)
    assert ac.dms("283645") == pytest.approx(28 + 36 / 60 + 45 / 3600)
    lon, lat = ac.eri_corner("0803645w283645n")
    assert lon == pytest.approx(-(80 + 36 / 60 + 45 / 3600))
    assert lat == pytest.approx(28 + 36 / 60 + 45 / 3600)
    lon, lat = ac.eri_corner("1774500e391500s")
    assert lon > 0 and lat < 0
    with pytest.raises(ValueError):
        ac.eri_corner("0803645w2836n")


def test_render_and_tiles_text():
    assert ac.render("2022_{x}e_{y}n_orthomosaic.tif", 684000.0000001, 2876999.9999999) == "2022_684000e_2877000n_orthomosaic.tif"
    assert ac.render("20241013dC{s}.tif", 0, 0, "0803645w283645n") == "20241013dC0803645w283645n.tif"
    assert ac.num(-0.0000001) == "0"
    assert ac.num(2017600.0) == "2017600"
    assert ac.num(-80.612601) == "-80.612601"
    assert ac.tiles_text([(684000.0, 2877000.0, None), (-80.6126, 28.6126, "0803645w283645n")]) == \
        "684000,2877000;-80.6126,28.6126,0803645w283645n"


def test_vrt_tiles():
    vrt = """<VRTDataset rasterXSize="24000" rasterYSize="12000">
  <GeoTransform> 6.8100000000000000e+05, 2.5000000000000000e-01, 0, 2.8800000000000000e+06, 0, -2.5000000000000000e-01</GeoTransform>
  <VRTRasterBand dataType="Byte" band="1">
    <SimpleSource>
      <SourceFilename relativeToVRT="1">2022_681000e_2880000n_orthomosaic.tif</SourceFilename>
      <SrcRect xOff="0" yOff="0" xSize="12000" ySize="12000" />
      <DstRect xOff="0" yOff="0" xSize="12000" ySize="12000" />
    </SimpleSource>
    <SimpleSource>
      <SourceFilename relativeToVRT="1">2022_684000e_2880000n_orthomosaic.tif</SourceFilename>
      <SrcRect xOff="0" yOff="0" xSize="12000" ySize="12000" />
      <DstRect xOff="12000" yOff="0" xSize="12000" ySize="12000" />
    </SimpleSource>
  </VRTRasterBand>
</VRTDataset>"""
    tiles = ac.vrt_tiles(vrt)
    assert tiles == [("2022_681000e_2880000n_orthomosaic.tif", 681000.0, 2880000.0, 3000.0, 3000.0),
                     ("2022_684000e_2880000n_orthomosaic.tif", 684000.0, 2880000.0, 3000.0, 3000.0)]
    for name, x, y, _, _ in tiles:
        assert ac.render("2022_{x}e_{y}n_orthomosaic.tif", x, y) == name


def test_generated_catalogue_lists_every_project():
    text = open(GENERATED, encoding="utf-8").read()
    names = re.findall(r"public static readonly AerialProject (\w+) = new", text)
    assert names == [p["name"] for p in ac.PROJECTS]
    listed = re.search(r"AerialProject\[\] Projects = \[([^\]]*)\]", text).group(1)
    assert [n.strip() for n in listed.split(",") if n.strip()] == names
    # Starbase's project keeps its tile at the OLM-A pad.
    assert "684000,2877000" in text
