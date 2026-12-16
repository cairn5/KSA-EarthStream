"""Generate the aerial source catalogue data compiled into the C# client (design 10 §1b "Finding sources", section 10.7b;
more sources added 15 Dec 2026, docs/reviews/step2-gap-aerials.md).

    python tools/baker/aerial_catalogue.py                 # writes src/EarthStream.Bake/Layers/AerialCatalogueData.g.cs
    python tools/baker/aerial_catalogue.py --list-noaa     # the NOAA projects NOAA's own STAC catalogue lists

Every project becomes one C# `AerialProject`: a URL root, a file-name template, a CRS and datum shift, a band map and
the list of its tiles (north-west corner in the project CRS, plus the file-name stem when the name is not made from
the corner). The client needs no listing at run time. Adding a project is one entry in PROJECTS and a rerun; the
three kinds of entry are:

* "noaa-vrt": a NOAA Digital Coast project folder on https://coastalimagery.blob.core.windows.net/digitalcoast/.
  The folder's VRT lists every tile with its pixel extent (read once; about 1 MB). NOAA's machine-readable list (checked
  15 Dec 2026): the container listing is anonymous (`?restype=container&comp=list&delimiter=/`, 1203 folders, names
  only); 1034 folders have a `stac/collection.json` with a bbox, but the bboxes are coarse. None of them covers LC-39A,
  SLC-40 or SLC-4E with a recent sharp ortho (Port Canaveral 2019 0.5 m stops 15 km south of SLC-40; the FEMA
  post-storm projects cover the Gulf coast and Volusia, not Brevard; Channel Islands / Ventura stop 60 km short of
  Vandenberg).
* "eri": NOAA NGS Emergency Response Imagery on AWS open data (s3://noaa-eri-pds, anonymous), one folder per flight,
  tiles of 45 arc-seconds named by the NW corner in degrees-minutes-seconds (`<flight>C0803600w283645n.tif`), WGS 84
  geographic, RGBA (alpha mask), LZW, 512 px blocks, overviews to /16. Each tile is the 45" cell padded by 0.0001
  degrees on every side (checked on four tiles). The S3 listing of the flight folder is the tile list; an optional box
  keeps only the tiles near a launch site (ERI is post-storm imagery, sharper than NAIP but not better everywhere).
* "linz": a LINZ aerial collection on AWS open data (s3://nz-imagery, anonymous, CC BY 4.0): the STAC collection's item
  links name the tiles on the NZ Topo50 sheet grid in NZTM2000 (EPSG:2193), e.g. BJ42_5000_0510; the NW corner comes
  from the name (topo50_corner) and is checked against three items' bboxes. RGBA, WebP lossless, 512 px blocks.

The override polygons (tools/baker/config/naip_override_polygons.json, OSM-derived, ODbL) are copied as data too:
inside them NAIP 2024 wins over NOAA 2022-23 (Pad B tower, Gigabay).
"""
from __future__ import annotations

import argparse
import json
import os
import re
import urllib.parse
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.abspath(os.path.join(HERE, "..", ".."))
OUT = os.path.join(ROOT, "src", "EarthStream.Bake", "Layers", "AerialCatalogueData.g.cs")
NOAA_ROOT = "https://coastalimagery.blob.core.windows.net/digitalcoast/"
ERI_ROOT = "https://noaa-eri-pds.s3.amazonaws.com/"
LINZ_ROOT = "https://nz-imagery.s3-ap-southeast-2.amazonaws.com/"
UA = {"User-Agent": "earthstream-baker/0.1"}

ERI_ATTRIBUTION = "NOAA National Geodetic Survey: Emergency Response Imagery"
LINZ_ATTRIBUTION = "Sourced from the LINZ Data Service and licensed for reuse under CC BY 4.0: Hawke's Bay 0.2m Rural Aerial Photos (2025-2026), Hawke's Bay Regional Council / Woolpert"

# Order matters only between projects of the same pixel size (the C# catalogue sorts finest first, stably): newer first.
PROJECTS = [
    dict(kind="noaa-vrt", name="Noaa14632", folder="BrownsvilleTX_RGBN_2022_14632", vrt="BrownsvilleTX_RGBN_2022_m14632_EPSG-6343.vrt",
         template="2022_{x}e_{y}n_orthomosaic.tif", epsg=6343, epoch=2023.0, date="2022-12-05", gsd=0.25,
         attribution="NOAA Office for Coastal Management / NGS: 2022-23 Brownsville to Corpus Christi, TX RGBN orthoimagery (project 14632)"),
    # Cape Canaveral: Hurricane Milton, 13 Oct 2024 (LC-39A, LC-39B, SLC-40, SLC-41, VAB), then Hurricane Ian,
    # 1 Oct 2022 (the same plus SLC-37 and LZ-1, south to Port Canaveral). 2.248e-6 degrees: 0.25 m north-south.
    dict(kind="eri", name="EriMilton20241013d", event="2024_Hurricane_Milton", flight="20241013d", gsd=0.25,
         box=(28.40, 28.80, -80.80, -80.50), title="Hurricane Milton, 13 Oct 2024"),
    dict(kind="eri", name="EriIan20221001c", event="2022_Hurricane_Ian", flight="20221001c", gsd=0.25,
         box=(28.40, 28.80, -80.80, -80.50), title="Hurricane Ian, 1 Oct 2022"),
    # Vandenberg: California storms, 27 Jan 2023 (SLC-4E, SLC-6, SLC-2, SLC-3, SLC-576E). 2.698e-6 degrees: 0.30 m.
    dict(kind="eri", name="EriCalifornia20230127a", event="2023_California", flight="20230127a", gsd=0.30,
         box=(34.50, 34.85, -120.75, -120.40), title="California storms, 27 Jan 2023"),
    # Mahia LC-1 (and the rest of Hawke's Bay): LINZ 0.2 m, Nov 2025 - Apr 2026.
    dict(kind="linz", name="LinzHawkesBay2025", path="hawkes-bay/hawkes-bay_2025-2026_0.2m/rgb/2193/", epoch=2026.0,
         date="2025-11-19", gsd=0.2, attribution=LINZ_ATTRIBUTION),
]


def fetch(url: str) -> bytes:
    with urllib.request.urlopen(urllib.request.Request(url, headers=UA), timeout=120) as r:
        return r.read()


# ---- NOAA Digital Coast (VRT) -------------------------------------------------------------------------------------

def vrt_tiles(text: str):
    """(file name, NW x, NW y, width, height) in CRS units for every source of a VRT."""
    gt = [float(v) for v in re.search(r"<GeoTransform>([^<]+)</GeoTransform>", text).group(1).split(",")]
    out = {}
    for name, xo, yo, xs, ys in re.findall(r'<SourceFilename relativeToVRT="1">([^<]+)</SourceFilename>.*?'
                                           r'<DstRect xOff="([\d.]+)" yOff="([\d.]+)" xSize="([\d.]+)" ySize="([\d.]+)"', text, re.S):
        x0, y0 = gt[0] + float(xo) * gt[1], gt[3] + float(yo) * gt[5]
        out[name] = (name, x0, y0, float(xs) * gt[1], -float(ys) * gt[5])
    return sorted(out.values())


def render(template: str, x: float, y: float, stem: str = "") -> str:
    return template.replace("{x}", f"{round(x):d}").replace("{y}", f"{round(y):d}").replace("{s}", stem)


def noaa_vrt(p):
    tiles = vrt_tiles(fetch(NOAA_ROOT + p["folder"] + "/" + p["vrt"]).decode("utf-8"))
    sizes = {(round(w, 6), round(h, 6)) for _, _, _, w, h in tiles}
    if len(sizes) != 1:
        raise ValueError(f"{p['name']}: tiles of several sizes {sizes}")
    w, h = sizes.pop()
    rows = []
    for name, x, y, _, _ in tiles:
        if render(p["template"], x, y) != name:
            raise ValueError(f"{p['name']}: {name} is not {p['template']} of its NW corner ({x}, {y})")
        rows.append((x, y, None))
    return dict(root=NOAA_ROOT + p["folder"] + "/", template=p["template"], epsg=p["epsg"], shift="Itrf2014ToNad83_2011",
                epoch=p["epoch"], date=p["date"], gsd=p["gsd"], w=w, h=h, bands="Rgbn", attribution=p["attribution"],
                tiles=rows, kind="noaa", note=f"{p['folder']}: {len(rows)} tiles of {w:g} m (EPSG:{p['epsg']})")


# ---- NOAA ERI -----------------------------------------------------------------------------------------------------

ERI_CELL = 45 / 3600
ERI_PAD = 0.0001


def dms(s: str) -> float:
    """'0803600' -> 80.6 (degrees, minutes, seconds; the last two of each are minutes and seconds)."""
    return int(s[:-4]) + int(s[-4:-2]) / 60 + int(s[-2:]) / 3600


def eri_corner(stem: str):
    """'0803600w283645n' -> NW corner (lon, lat) of the nominal 45" cell."""
    m = re.fullmatch(r"(\d{7})([we])(\d{6})([ns])", stem)
    if not m:
        raise ValueError(f"not an ERI tile stem: {stem}")
    lon = dms(m.group(1)) * (-1 if m.group(2) == "w" else 1)
    lat = dms(m.group(3)) * (1 if m.group(4) == "n" else -1)
    return lon, lat


def s3_keys(root: str, prefix: str):
    out, token = [], None
    while True:
        url = root + "?list-type=2&prefix=" + urllib.parse.quote(prefix) + (f"&continuation-token={urllib.parse.quote(token)}" if token else "")
        t = fetch(url).decode("utf-8")
        out += re.findall(r"<Key>([^<]+)</Key>", t)
        m = re.search(r"<NextContinuationToken>([^<]+)</NextContinuationToken>", t)
        if not m:
            return out
        token = m.group(1)


def eri(p):
    folder = f"{p['event']}/{p['flight']}_RGB/"
    la0, la1, lo0, lo1 = p["box"]
    rows = []
    for k in s3_keys(ERI_ROOT, folder):
        m = re.fullmatch(re.escape(folder + p["flight"]) + r"C(\w+)\.tif", k)
        if not m:
            continue
        lon, lat = eri_corner(m.group(1))
        if lon + ERI_CELL < lo0 or lon > lo1 or lat < la0 or lat - ERI_CELL > la1:
            continue
        rows.append((round(lon - ERI_PAD, 6), round(lat + ERI_PAD, 6), m.group(1)))
    rows.sort()
    f = p["flight"]
    date = f"{f[:4]}-{f[4:6]}-{f[6:8]}"
    y, mo, d = int(f[:4]), int(f[4:6]), int(f[6:8])
    import datetime
    doy = datetime.date(y, mo, d).timetuple().tm_yday
    epoch = round(y + (doy - 0.5) / (366 if y % 4 == 0 else 365), 4)
    return dict(root=ERI_ROOT + folder, template=f + "C{s}.tif", epsg=4326, shift="None", epoch=epoch, date=date, gsd=p["gsd"],
                w=round(ERI_CELL + 2 * ERI_PAD, 7), h=round(ERI_CELL + 2 * ERI_PAD, 7), bands="RgbAlpha",
                attribution=f"{ERI_ATTRIBUTION} ({p['title']})", tiles=rows, kind="noaa-eri",
                note=f"{folder}: {len(rows)} tiles of 45\" (+0.0001 degree overlap) inside {p['box']} (EPSG:4326)")


# ---- LINZ ---------------------------------------------------------------------------------------------------------

TOPO50_LETTERS = "ABCDEFGHJKLMNPQRSTUVWXYZ"
TOPO50_LEFT, TOPO50_TOP, SHEET_W, SHEET_H = 988000, 6234000, 24000, 36000
TOPO50_SPLIT = {10000: 5, 5000: 10, 2000: 25, 1000: 50, 500: 100}


def topo50_corner(name: str):
    """'BJ42_5000_0510' -> (NW x, NW y, width, height) in NZTM2000 metres. Sheet rows are letter pairs from 'AS'
    (row 0 at northing 6 234 000), columns the sheet number (column 0 at easting 988 000); a sheet is 24 x 36 km, cut
    into scale-dependent tiles numbered row then column from 1 (LINZ topo-imagery convention)."""
    m = re.fullmatch(r"([A-Z]{2})(\d{2})_(\d+)_(\d{2,3})(\d{2,3})", name)
    if not m:
        raise ValueError(f"not a Topo50 tile name: {name}")
    sheet, col, scale = m.group(1), int(m.group(2)), int(m.group(3))
    n = TOPO50_SPLIT[scale]
    digits = 2 if n <= 99 else 3
    rc = name.split("_")[2]
    trow, tcol = int(rc[:digits]), int(rc[digits:])
    row = TOPO50_LETTERS.index(sheet[0]) * 24 + TOPO50_LETTERS.index(sheet[1]) - TOPO50_LETTERS.index("S")
    w, h = SHEET_W / n, SHEET_H / n
    x = TOPO50_LEFT + col * SHEET_W + (tcol - 1) * w
    y = TOPO50_TOP - row * SHEET_H - (trow - 1) * h
    return x, y, w, h


def linz(p):
    coll = json.loads(fetch(LINZ_ROOT + p["path"] + "collection.json"))
    if coll.get("license") != "CC-BY-4.0":
        raise ValueError(f"{p['name']}: licence {coll.get('license')}")
    names = sorted(l["href"][2:-5] for l in coll["links"] if l["rel"] == "item")
    rows, sizes = [], set()
    for nm in names:
        x, y, w, h = topo50_corner(nm)
        sizes.add((w, h))
        rows.append((x, y, nm))
    if len(sizes) != 1:
        raise ValueError(f"{p['name']}: tiles of several scales")
    w, h = sizes.pop()
    # Check the grid against three items' lat/lon bboxes (the NW corner, shifted 1 m inside, must fall in its bbox).
    from pyproj import Transformer
    inv = Transformer.from_crs(2193, 4326, always_xy=True)
    for nm in (names[0], names[len(names) // 2], names[-1]):
        bb = json.loads(fetch(LINZ_ROOT + p["path"] + nm + ".json"))["bbox"]
        x, y, _, _ = topo50_corner(nm)
        for cx, cy in ((x + 1, y - 1), (x + w - 1, y - h + 1)):
            lo, la = inv.transform(cx, cy)
            if not (bb[0] - 1e-6 <= lo <= bb[2] + 1e-6 and bb[1] - 1e-6 <= la <= bb[3] + 1e-6):
                raise ValueError(f"{nm}: corner ({cx}, {cy}) -> ({lo}, {la}) outside the item bbox {bb}")
    return dict(root=LINZ_ROOT + p["path"], template="{s}.tiff", epsg=2193, shift="Itrf2014ToNzgd2000", epoch=p["epoch"], date=p["date"],
                gsd=p["gsd"], w=w, h=h, bands="RgbAlpha", attribution=p["attribution"], tiles=rows, kind="linz",
                note=f"{p['path']}: {len(rows)} Topo50 tiles of {w:g} x {h:g} m (EPSG:2193), {coll['title']}")


# ---- output ---------------------------------------------------------------------------------------------------------

def num(v: float) -> str:
    s = f"{v:.6f}".rstrip("0").rstrip(".")
    return s if s not in ("-0", "") else "0"


def tiles_text(rows) -> str:
    return ";".join(f"{num(x)},{num(y)}" + (f",{s}" if s else "") for x, y, s in rows)


def cs_project(name: str, d) -> list[str]:
    y, m, dd = (int(v) for v in d["date"].split("-"))
    return [
        f"    /// <summary>{d['note']}.</summary>",
        f"    public static readonly AerialProject {name} = new(\"{name}\", \"{d['kind']}\",",
        f"        \"{d['root']}\", \"{d['template']}\",",
        f"        {d['epsg']}, Geo.DatumShift.{d['shift']}, {d['epoch']}, new System.DateTime({y}, {m}, {dd}), {d['gsd']}, {num(d['w'])}, {num(d['h'])}, AerialBands.{d['bands']},",
        f"        \"{d['attribution']}\",",
        f"        \"{tiles_text(d['tiles'])}\");",
        "",
    ]


def list_noaa_stac():
    cat = json.loads(fetch(NOAA_ROOT + "stac/catalog.json"))
    for link in cat["links"]:
        if link["rel"] == "child":
            print(link.get("title"), link["href"])


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--list-noaa", action="store_true")
    args = ap.parse_args()
    if args.list_noaa:
        list_noaa_stac()
        return
    lines = [
        "// <auto-generated> by tools/baker/aerial_catalogue.py; do not edit by hand. </auto-generated>",
        "namespace EarthStream.Bake.Layers;",
        "",
        "/// <summary>Aerial catalogue data: the tiled projects (NOAA Digital Coast, NOAA ERI, LINZ) and the override polygons.</summary>",
        "internal static class AerialCatalogueData",
        "{",
    ]
    names = []
    for p in PROJECTS:
        d = {"noaa-vrt": noaa_vrt, "eri": eri, "linz": linz}[p["kind"]](p)
        print(f"{p['name']}: {d['note']}")
        lines += cs_project(p["name"], d)
        names.append(p["name"])
    lines += [
        "    /// <summary>Every project, in catalogue order (newer first among equal pixel sizes).</summary>",
        f"    public static readonly AerialProject[] Projects = [{', '.join(names)}];",
        "",
    ]
    with open(os.path.join(HERE, "config", "naip_override_polygons.json")) as f:
        poly = json.load(f)
    lines.append("    /// <summary>tools/baker/config/naip_override_polygons.json (OSM-derived, ODbL): NAIP 2024 wins over NOAA 2022-23 inside.</summary>")
    lines.append("    public static readonly OverridePolygon[] Overrides =")
    lines.append("    [")
    for p in poly["polygons"]:
        ring = p["ring_lonlat"]
        lon = ", ".join(f"{x:.7f}" for x, _ in ring)
        lat = ", ".join(f"{y:.7f}" for _, y in ring)
        lines.append(f"        new(\"{p['name']}\", \"naip\", \"noaa\", [{lon}],")
        lines.append(f"            [{lat}]),")
    lines += ["    ];", "}", ""]
    with open(OUT, "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(lines))
    print("wrote", OUT)


if __name__ == "__main__":
    main()
