"""Makes src/EarthStream.Bake/Heights/lidar_tiles.txt.gz: every USGS 3DEP 1 m tile, from the bucket's own listing.

    python tools/baker/lidar_catalogue.py [--keep FOLDER]

About 10 minutes, all from prd-tnm.s3.amazonaws.com. Most names say the UTM zone; for those that do not, the file's header does
(some 37,000 small reads; --keep remembers them). Afterwards set LidarTiles.Listed to the day, so that the lidar pages are baked again.
One line a set: project, name style (M USGS_1M_<zone>_, o USGS_one_meter_, m USGS_1m_), zone, year, then x,y of every 10 km square.
"""
import argparse, collections, gzip, html, json, pathlib, re, struct, time, urllib.parse, urllib.request
from concurrent.futures import ThreadPoolExecutor

HOST = "https://prd-tnm.s3.amazonaws.com/"
ROOT = "StagedProducts/Elevation/1m/Projects/"
OUT = pathlib.Path(__file__).resolve().parents[2] / "src/EarthStream.Bake/Heights/lidar_tiles.txt.gz"
NAME = re.compile(r"USGS_(1M|one_meter|1m)_(?:(\d+)_)?x(\d+)y(\d+)_(.+)\.tif")


def fetch(url, headers={}):
    for i in range(6):
        try:
            return urllib.request.urlopen(urllib.request.Request(url, headers=headers), timeout=60).read()
        except Exception as e:
            error = e
            time.sleep(1 + 2 * i)
    raise error


def listing(**query):
    query["list-type"] = 2
    while True:
        page = fetch(HOST + "?" + urllib.parse.urlencode(query)).decode()
        yield page
        more = re.search("<NextContinuationToken>([^<]+)", page)
        if not more:
            return
        query["continuation-token"] = html.unescape(more[1])


def tiles():
    projects = [html.unescape(p) for page in listing(prefix=ROOT, delimiter="/") for p in re.findall("<CommonPrefixes><Prefix>([^<]+)", page)]
    with ThreadPoolExecutor(10) as pool:
        found = pool.map(lambda p: [html.unescape(k) for page in listing(prefix=p + "TIFF/") for k in re.findall("<Key>([^<]+)</Key>", page)], projects)
    return [k for keys in found for k in keys if k.endswith(".tif")]


def epsg(key):
    """ProjectedCSTypeGeoKey of a (Big)TIFF, from its first bytes or where its directory is."""
    def read(at, n):
        return fetch(HOST + urllib.parse.quote(key), {"Range": f"bytes={at}-{at + n - 1}"})
    head = read(0, 4096)
    e = "<" if head[:2] == b"II" else ">"
    big = struct.unpack(e + "H", head[2:4])[0] == 43
    at = struct.unpack(e + ("Q" if big else "I"), head[8:16] if big else head[4:8])[0]
    count, entry, word = (8, 20, "Q") if big else (2, 12, "I")
    part = lambda a, n: head[a:a + n] if a + n <= len(head) else read(a, n)
    directory = part(at, count + entry * 40)
    for i in range(struct.unpack(e + ("Q" if big else "H"), directory[:count])[0]):
        tag = directory[count + i * entry:count + (i + 1) * entry]
        if struct.unpack(e + "H", tag[:2])[0] == 34735:
            n, where = struct.unpack(e + word * 2, tag[4:])
            keys = struct.unpack(e + f"{n}H", part(where, n * 2))
            for j in range(4, n, 4):
                if keys[j] == 3072:
                    return keys[j + 3]
    return 0


def year(project):
    """The latest year a project's name gives (2018, or D22 for an order of 2022); 0 = none."""
    found = [int(y) for y in re.findall(r"(?<!\d)(20[012]\d)(?!\d)", project)]
    return max(found + [2000 + int(y) for y in re.findall(r"(?:_|^)[A-D](\d\d)(?=_|$)", project)], default=0)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--keep", type=pathlib.Path)
    keep = parser.parse_args().keep
    keys = tiles()
    known = json.loads((keep / "lidar_zones.json").read_text()) if keep and (keep / "lidar_zones.json").exists() else {}
    ask = [k for k in keys if not NAME.fullmatch(k.rsplit("/", 1)[1])[2] and k not in known]
    with ThreadPoolExecutor(64) as pool:
        known.update(zip(ask, pool.map(epsg, ask)))
    if keep:
        (keep / "lidar_zones.json").write_text(json.dumps(known))
    sets, left_out = collections.defaultdict(set), collections.Counter()
    for k in keys:
        project, name = k[len(ROOT):].split("/TIFF/")
        style, zone, x, y, tail = NAME.fullmatch(name).groups()
        zone = int(zone) if zone else known[k] - 26900 if 26901 <= known[k] <= 26923 else known[k] - 6329 if 6330 <= known[k] <= 6348 else 0
        if not zone or tail != project or name[name.index('_x') + 1:] != f"x{int(x):02}y{int(y):02}_{project}.tif":
            left_out[k if zone else known.get(k)] += 1
            continue
        sets[project, {"1M": "M", "one_meter": "o", "1m": "m"}[style], zone].add((int(x), int(y)))
    lines = [f"{p}\t{s}\t{z}\t{year(p)}\t{' '.join(f'{x},{y}' for x, y in sorted(at))}" for (p, s, z), at in sorted(sets.items())]
    OUT.write_bytes(gzip.compress("\n".join(lines).encode(), 9, mtime=0))
    print(f"{sum(map(len, sets.values()))} tiles of {len(keys)} in {len(sets)} sets, {OUT.stat().st_size / 1024:.0f} KB; left out: {left_out.most_common(10)}")


if __name__ == "__main__":
    main()
