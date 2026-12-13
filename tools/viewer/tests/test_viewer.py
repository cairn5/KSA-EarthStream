"""Viewer tests. Run from tools\\viewer:
    D:\\KSAData\\venv\\Scripts\\python.exe -m unittest discover -s tests -v
"""

import json
import math
import os
import shutil
import sys
import tempfile
import threading
import unittest
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))
sys.path.insert(0, HERE)

import numpy as np  # noqa: E402

import rasterio  # noqa: E402
import rasterio.warp  # noqa: E402
from rasterio.transform import from_origin  # noqa: E402

import fixtures  # noqa: E402
from viewerlib import cube, datum, osm, pyramid, sources, style, webmerc  # noqa: E402
from viewerlib.sources import Catalogue  # noqa: E402
from viewerlib.tiles import TileService, decode_png, folder_name  # noqa: E402

OLM_A = fixtures.OLM_A


def tile_of(lon, lat, z):
    x, y = webmerc.world_pixel(lon, lat, z)
    return int(x // 256), int(y // 256)


class CubeTests(unittest.TestCase):
    def test_starbase_vector(self):
        face, u, v = cube.dir_to_face_uv(*cube.lonlat_to_dir(-97.1544, 25.9967))
        self.assertEqual(int(face), 3)
        self.assertAlmostEqual(float(u), 0.437, places=3)
        self.assertAlmostEqual(float(v), 0.254, places=3)

    def test_round_trip(self):
        rng = np.random.default_rng(1)
        d = rng.normal(size=(3, 10000))
        d /= np.linalg.norm(d, axis=0)
        face, u, v = cube.dir_to_face_uv(*d)
        back = np.array(cube.face_uv_to_dir(face, u, v))
        err = np.arccos(np.clip((d * back).sum(axis=0), -1, 1))
        # arccos loses precision near 1; use the chord length for the 1e-12 rad check.
        chord = np.linalg.norm(d - back, axis=0)
        self.assertLess(chord.max(), 1e-12)
        self.assertLess(err.max(), 1e-7)
        self.assertTrue(((u >= 0) & (u <= 1) & (v >= 0) & (v <= 1)).all())

    def test_every_face_reached(self):
        dirs = [(1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0), (0, 0, 1), (0, 0, -1)]
        self.assertEqual([int(cube.dir_to_face_uv(*d)[0]) for d in dirs], [0, 1, 2, 3, 4, 5])

    def test_page_key_layout(self):
        key = int(cube.page_key(3, 18, 12345, 67890))
        self.assertEqual(key, (3 << 61) | (18 << 56) | (12345 << 28) | 67890)
        self.assertEqual(cube.split_key(key), (3, 18, 12345, 67890))

    def test_page_coords_texel_centres(self):
        # u at the centre of payload texel 0 of page 0 maps to image column 8 exactly.
        px, py, col, row = cube.page_coords(0.5 / 240 / 4, 0.5 / 240 / 4, 2)
        self.assertEqual((int(px), int(py)), (0, 0))
        self.assertAlmostEqual(float(col), 8.0)
        self.assertAlmostEqual(float(row), 8.0)

    def test_level_choice(self):
        self.assertEqual(cube.level_for_resolution(cube.texel_size_m(15), 0, 27), 15)
        self.assertEqual(cube.level_for_resolution(cube.texel_size_m(15) * 0.9, 0, 27), 16)
        self.assertEqual(cube.level_for_resolution(1e-3, 11, 18), 18)


class PyramidTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp(prefix="esview_")

    def tearDown(self):
        shutil.rmtree(self.tmp, ignore_errors=True)

    def test_pack_round_trip_and_constant(self):
        img = np.random.default_rng(2).integers(0, 255, (256, 256, 4), dtype=np.uint8)
        k1, k2 = int(cube.page_key(3, 11, 5, 7)), int(cube.page_key(3, 11, 5, 8))
        p = os.path.join(self.tmp, "f3", "L11.pack")
        pyramid.write_pack(p, {k2: np.array([1, 2, 3, 4], np.uint8), k1: img})
        pf = pyramid.PackFile(p)
        self.assertEqual(len(pf), 2)
        np.testing.assert_array_equal(pf.read_page(k1), img)
        self.assertEqual(pf.read_page(k2)[100, 100].tolist(), [1, 2, 3, 4])
        self.assertIsNone(pf.read_page(int(cube.page_key(3, 11, 0, 0))))

    def test_blob_relative_offsets_are_detected(self):
        k = int(cube.page_key(1, 5, 0, 0))
        p = os.path.join(self.tmp, "rel.pack")
        pyramid.write_pack(p, {k: np.array([9, 8, 7, 6], np.uint8)})
        with open(p, "rb") as f:
            raw = bytearray(f.read())
        idx = np.frombuffer(raw, pyramid.INDEX_DTYPE, 1, 16).copy()
        idx["offset"] -= 16 + pyramid.INDEX_DTYPE.itemsize       # rewrite as blob-relative
        raw[16:16 + idx.nbytes] = idx.tobytes()
        with open(p, "wb") as f:
            f.write(bytes(raw))
        self.assertEqual(pyramid.PackFile(p).read_page(k)[0, 0].tolist(), [9, 8, 7, 6])

    def test_sampler_finest_and_fallback(self):
        fixtures.build(self.tmp)
        pyr = pyramid.Pyramid(os.path.join(self.tmp, "pyramid", "test_layer"))
        lon = np.array([[OLM_A[0]]])
        lat = np.array([[OLM_A[1]]])
        self.assertEqual(pyr.sample(lon, lat, 14)[0, 0].tolist(), [255, 0, 0, 255])
        # Asking for L13 (absent) falls back to the L12 ancestor.
        self.assertEqual(pyr.sample(lon, lat, 13)[0, 0].tolist(), [0, 0, 255, 255])
        # Far away nothing is resident: transparent.
        self.assertEqual(pyr.sample(np.array([[10.0]]), np.array([[50.0]]), 14)[0, 0, 3], 0)


class StyleTests(unittest.TestCase):
    def test_hillshade_lights_north_west_slopes(self):
        rows = np.arange(10, dtype=np.float32)[:, None] * np.ones((1, 10), np.float32)
        faces_north = style.hillshade(rows, 1, 1).mean()
        faces_south = style.hillshade(-rows, 1, 1).mean()
        self.assertGreater(faces_north, faces_south)

    def test_over(self):
        dst = np.zeros((1, 1, 4), np.uint8)
        dst[:] = (0, 0, 0, 255)
        src = np.array([[[255, 255, 255, 128]]], np.uint8)
        self.assertEqual(style.over(dst, src)[0, 0].tolist(), [128, 128, 128, 255])


class OsmTests(unittest.TestCase):
    def test_stitch_reversed_pieces(self):
        rings = osm.stitch_rings([[1, 2, 3], [1, 4, 3]])
        self.assertEqual(len(rings), 1)
        self.assertEqual(rings[0][0], rings[0][-1])
        self.assertEqual(sorted(set(rings[0])), [1, 2, 3, 4])

    def test_unclosable_dropped(self):
        self.assertEqual(osm.stitch_rings([[1, 2, 3]]), [])

    def test_geojson_from_fixture(self):
        tmp = tempfile.mkdtemp(prefix="esview_")
        try:
            fixtures.build(tmp)
            gj = osm.load(os.path.join(tmp, "raw/osm/starbase_osm_map_20261212.json"))
            cats = sorted(f["properties"]["category"] for f in gj["features"])
            self.assertEqual(cats, ["building", "coastline", "launchpad"])
            pad = next(f for f in gj["features"] if f["properties"]["category"] == "launchpad")
            self.assertEqual(pad["geometry"]["type"], "Polygon")
            self.assertEqual(len(pad["geometry"]["coordinates"]), 2)      # outer + hole
        finally:
            shutil.rmtree(tmp, ignore_errors=True)


class RenderTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.mkdtemp(prefix="esview_")
        fixtures.build(cls.tmp)
        cls.cat = Catalogue(cls.tmp)
        cls.tiles = TileService(cls.cat)

    @classmethod
    def tearDownClass(cls):
        shutil.rmtree(cls.tmp, ignore_errors=True)

    def tile(self, layer, z, lon=OLM_A[0], lat=OLM_A[1]):
        x, y = tile_of(lon, lat, z)
        return self.tiles.tile_rgba(layer, z, x, y)

    def test_all_layers_available(self):
        avail = {layer.id: layer.available() for layer in self.cat.layers()}
        for lid in ("noaa", "dem", "msh", "ndsm", "landsat", "night", "pages", "baked_test_layer"):
            self.assertTrue(avail[lid], lid)
        self.assertFalse(avail["naip"])
        self.assertFalse(avail["copdem"])

    def test_noaa_tile_matches_source_gradient(self):
        t = self.tile("noaa", 17)
        self.assertIsNotNone(t)
        self.assertTrue((t[..., 3] == 255).any())
        opaque = t[t[..., 3] == 255]
        self.assertTrue((np.abs(opaque[:, 2].astype(int) - 128) <= 1).all())   # constant blue band

    def test_missing_layer_tile_is_empty(self):
        self.assertIsNone(self.tile("naip", 15))
        self.assertIsNone(self.tile("noaa", 15, lon=10.0, lat=50.0))

    def test_dem_sea_is_transparent(self):
        t = self.tile("dem", 15)       # the tile spans past the fixture's west "sea" strip
        self.assertIsNotNone(t)
        self.assertTrue((t[..., 3] == 0).any() and (t[..., 3] == 255).any())

    def test_ndsm_shows_building_only(self):
        h = self.cat.ndsm.value_at(*OLM_A)
        self.assertAlmostEqual(h, 25.0, places=3)
        t = self.tile("ndsm", 17)
        alpha = t[..., 3]
        self.assertGreater((alpha > 200).sum(), 100)
        self.assertLess((alpha > 0).mean(), 0.5)

    def test_landsat_night_baked_pages(self):
        for lid, z in (("landsat", 9), ("night", 8), ("baked_test_layer", 15), ("pages", 12)):
            self.assertIsNotNone(self.tile(lid, z), lid)
        t = self.tile("baked_test_layer", 15)
        px, py = webmerc.world_pixel(*OLM_A, 15)
        self.assertEqual(t[int(py) % 256, int(px) % 256].tolist(), [255, 0, 0, 255])

    def test_cache_written_and_reused(self):
        x, y = tile_of(*OLM_A, 16)
        first = self.tiles.tile_png("noaa", 16, x, y)
        layer = self.cat.get("noaa")
        folder, tile_sig = layer.cache_key(webmerc.tile_bounds(16, x, y))
        path = os.path.join(self.tiles.root, "noaa", folder_name(folder), "16", str(x), f"{y}~{tile_sig}.png")
        self.assertTrue(os.path.exists(path))
        self.assertEqual(self.tiles.tile_png("noaa", 16, x, y), first)

    def test_lidar_min_zoom_enforced_server_side(self):
        x, y = tile_of(*OLM_A, 9)
        self.assertIsNone(self.tiles.tile_png("dem", 9, x, y))
        self.assertIsNone(self.tiles.tile_png("ndsm", 10, *tile_of(*OLM_A, 10)))
        self.assertIsNotNone(self.tiles.tile_png("dem", 15, *tile_of(*OLM_A, 15)))

    def test_level_zero_can_be_pinned(self):
        self.assertEqual(sources.pinned_level({"level": 0}), 0)
        self.assertIsNone(sources.pinned_level({}))
        self.assertEqual(sources.pinned_level({"level": 99}), sources.MAX_LEVEL)
        x, y = tile_of(*OLM_A, 12)
        auto = self.tiles.tile_rgba("pages", 12, x, y)
        pinned = self.tiles.tile_rgba("pages", 12, x, y, {"level": 0})
        # Auto (about L12) draws page outlines here; at L0 a whole face is one page, no lines.
        self.assertTrue(auto[..., 3].any())
        self.assertIsNone(pinned)
        cached = [n for _, _, fs in os.walk(os.path.join(self.tiles.root, "pages")) for n in fs]
        self.assertIn(f"{y}_level0.png", cached)

    def test_cache_store_survives_locked_target(self):
        target = os.path.join(self.tmp, "locked", "1.png")
        os.makedirs(os.path.dirname(target))
        with open(target, "wb") as f:
            f.write(b"old")
        with open(target, "rb"):
            TileService._store(target, b"new", "1")           # must not raise on Windows
        self.assertEqual(os.listdir(os.path.dirname(target)), ["1.png"])  # no tmp left over

    def test_probe(self):
        p = self.cat.probe(*OLM_A)
        self.assertEqual(p["face"], 3)
        self.assertAlmostEqual(p["values"]["ndsm"], 25.0, places=2)
        self.assertIsNone(p["values"]["copdem"])

    def test_mosaic_is_centred(self):
        m, _ = self.tiles.mosaic("baked_test_layer", OLM_A[0], OLM_A[1], 15, 300, 200)
        self.assertEqual(m[100, 150].tolist(), [255, 0, 0, 255])

    def test_ground_res(self):
        self.assertAlmostEqual(webmerc.ground_res(0, 0), 2 * math.pi * 6378137 / 256, places=3)


class DownloadInProgressTests(unittest.TestCase):
    """Files that finish downloading while the server runs must not stay cached as empty."""

    def setUp(self):
        self.tmp = tempfile.mkdtemp(prefix="esview_dl_")
        fixtures.build(self.tmp)

    def tearDown(self):
        shutil.rmtree(self.tmp, ignore_errors=True)

    def test_landsat_band_arriving_late_invalidates_cache(self):
        folder = os.path.join(self.tmp, "raw/global/olm_landsat_v2_202507/098W_25N")
        green = os.path.join(folder, "green.tif")
        os.rename(green, green + ".part")             # as if green were still downloading
        cat = Catalogue(self.tmp)
        tiles = TileService(cat)
        x, y = tile_of(*OLM_A, 9)
        self.assertIsNone(tiles.tile_png("landsat", 9, x, y))
        old_sig = cat.landsat.signature()

        os.rename(green + ".part", green)              # download completes
        # The per-tile key notices at once, without waiting for the layer-wide rescan.
        self.assertIsNotNone(tiles.tile_png("landsat", 9, x, y))
        cat.landsat.index._scanned = 0.0               # skip the rescan wait
        cat.landsat._band_sig_time = 0.0
        self.assertNotEqual(cat.landsat.signature(), old_sig)

    def test_new_file_only_rerenders_tiles_it_touches(self):
        cat = Catalogue(self.tmp)
        tiles = TileService(cat)
        far = tile_of(10.0, 50.0, 15)
        near = tile_of(*OLM_A, 15)
        folder_before = cat.noaa.cache_key(webmerc.tile_bounds(15, *near))[0]
        key_far = cat.noaa.cache_key(webmerc.tile_bounds(15, *far))
        tiles.tile_png("noaa", 15, *near)
        # A second NOAA file lands elsewhere (Europe): Starbase's tile keeps its cache entry.
        ex, ny = rasterio.warp.transform("EPSG:4326", "EPSG:32632", [10.0], [50.0])
        t = from_origin(ex[0] - 250, ny[0] + 250, 10, 10)
        fixtures.write_tif(os.path.join(self.tmp, "raw/imagery/noaa_14632/far.tif"),
                           np.full((3, 50, 50), 99, np.uint8), "EPSG:32632", t)
        cat.noaa.index._scanned = 0.0
        self.assertEqual(cat.noaa.cache_key(webmerc.tile_bounds(15, *near))[0], folder_before)
        self.assertTrue(os.path.isdir(os.path.join(tiles.root, "noaa", folder_name(folder_before))))
        self.assertNotEqual(cat.noaa.cache_key(webmerc.tile_bounds(15, *far)), key_far)


class RebakeTests(unittest.TestCase):
    """A rebake while the viewer runs must show the new pages, never the cached old ones."""

    def setUp(self):
        self.tmp = tempfile.mkdtemp(prefix="esview_rb_")
        self.root = os.path.join(self.tmp, "pyramid", "rebake")
        face, u, v = cube.dir_to_face_uv(*cube.lonlat_to_dir(*OLM_A))
        self.face, self.level = int(face), 14
        px, py, _, _ = cube.page_coords(u, v, self.level)
        self.px, self.py = int(px), int(py)
        with open(os.path.join(self.tmp, "layer.json"), "w", encoding="utf-8") as f:
            json.dump({"name": "rebake", "kind": "albedo", "minLevel": 11, "maxLevel": 14}, f)
        os.makedirs(self.root)
        shutil.copy(os.path.join(self.tmp, "layer.json"), os.path.join(self.root, "layer.json"))

    def tearDown(self):
        shutil.rmtree(self.tmp, ignore_errors=True)

    def bake(self, colour, extra=0, constant=False):
        """Write the pack holding OLM-A's page; `extra` pages sorting first move its offset."""
        page = np.array(colour, np.uint8) if constant else np.full((256, 256, 4), colour, np.uint8)
        pages = {int(cube.page_key(self.face, self.level, self.py, self.px)): page}
        rng = np.random.default_rng(extra)
        for i in range(extra):
            noise = rng.integers(0, 255, (256, 256, 4), dtype=np.uint8)
            pages[int(cube.page_key(self.face, self.level, 0, i))] = noise
        path = os.path.join(self.root, f"f{self.face}", f"L{self.level}.pack")
        tmp = path + ".tmp"
        os.makedirs(os.path.dirname(path), exist_ok=True)
        pyramid.write_pack(tmp, pages)
        os.replace(tmp, path)            # like the baker: atomic replace

    def centre_pixel(self, tiles):
        x, y = tile_of(*OLM_A, 15)
        t = tiles.tile_rgba("baked_rebake", 15, x, y)
        px, py = webmerc.world_pixel(*OLM_A, 15)
        return t[int(py) % 256, int(px) % 256].tolist()

    def test_rebake_with_moved_offsets_shows_new_colour(self):
        self.bake((255, 0, 0, 255))
        cat = Catalogue(self.tmp)
        tiles = TileService(cat)
        self.assertEqual(self.centre_pixel(tiles), [255, 0, 0, 255])
        self.bake((0, 255, 0, 255), extra=3)
        cat.get("baked_rebake")._checked = 0.0          # skip the 2 s re-check wait
        self.assertEqual(self.centre_pixel(tiles), [0, 255, 0, 255])
        # And a restart (fresh catalogue, same on-disk cache) also shows green.
        self.assertEqual(self.centre_pixel(TileService(Catalogue(self.tmp))), [0, 255, 0, 255])

    def test_same_size_rebake_within_a_second_is_noticed(self):
        self.bake((255, 0, 0, 255), constant=True)
        tiles = TileService(Catalogue(self.tmp))
        size = os.path.getsize(os.path.join(self.root, f"f{self.face}", f"L{self.level}.pack"))
        self.assertEqual(self.centre_pixel(tiles), [255, 0, 0, 255])
        self.bake((0, 0, 255, 255), constant=True)
        self.assertEqual(os.path.getsize(os.path.join(self.root, f"f{self.face}", f"L{self.level}.pack")), size)
        tiles.cat.get("baked_rebake")._checked = 0.0
        self.assertEqual(self.centre_pixel(tiles), [0, 0, 255, 255])

    def test_rescan_keeps_layer_and_sees_rebake(self):
        self.bake((255, 0, 0, 255))
        cat = Catalogue(self.tmp)
        tiles = TileService(cat)
        first = cat.get("baked_rebake")
        self.assertEqual(self.centre_pixel(tiles), [255, 0, 0, 255])
        self.bake((0, 255, 0, 255), extra=2)
        cat._baked_time = 0.0                           # force the 15 s folder rescan
        self.assertIs(cat.get("baked_rebake"), first)
        first._checked = 0.0
        self.assertEqual(self.centre_pixel(tiles), [0, 255, 0, 255])

    def test_new_level_appears_after_rebake(self):
        self.bake((255, 0, 0, 255))
        layer = Catalogue(self.tmp).get("baked_rebake")
        lon, lat = np.array([[OLM_A[0]]]), np.array([[OLM_A[1]]])
        self.assertEqual(layer.current().sample(lon, lat, 15)[0, 0].tolist(), [255, 0, 0, 255])
        face, u, v = cube.dir_to_face_uv(*cube.lonlat_to_dir(*OLM_A))
        px, py, _, _ = cube.page_coords(u, v, 15)
        pyramid.write_pack(os.path.join(self.root, f"f{self.face}", "L15.pack"),
                           {int(cube.page_key(self.face, 15, int(py), int(px))): np.array([1, 2, 3, 255], np.uint8)})
        layer._checked = 0.0
        self.assertEqual(layer.current().sample(lon, lat, 15)[0, 0].tolist(), [1, 2, 3, 255])

    def test_stale_index_is_not_read_as_garbage(self):
        self.bake((255, 0, 0, 255))
        path = os.path.join(self.root, f"f{self.face}", f"L{self.level}.pack")
        old = pyramid.PackFile(path)
        self.bake((0, 255, 0, 255), extra=3)
        key = int(cube.page_key(self.face, self.level, self.py, self.px))
        with self.assertRaises(pyramid.StalePack):
            old.read_page(key)


class DatumTests(unittest.TestCase):
    """Raw NAD83(2011) layers go through the baker's Helmert, like the baked pages."""

    def test_policy_matches_baker_config(self):
        baker = datum.baker_policy()
        self.assertTrue(baker, "tools/baker/config/layers.toml not readable")
        for glob_ in ("raw/imagery/noaa_14632/*.tif", "raw/imagery/naip_2024/*.tif"):
            self.assertEqual(datum.DEFAULT_POLICY[glob_], baker[glob_], glob_)
        cat = Catalogue(tempfile.gettempdir())
        self.assertEqual(cat.noaa.policy, ("itrf2014_to_nad83_2011", 2023.0))
        self.assertEqual(cat.copdem.policy, datum.NONE)
        self.assertTrue(datum.active(cat.noaa.policy))

    def test_warp_applies_helmert(self):
        tmp = tempfile.mkdtemp(prefix="esview_dt_")
        try:
            # A raster whose value is its own easting (minus x0, so float32 keeps mm): sampling
            # it returns the source x each output pixel was mapped to (bilinear is exact on a
            # linear field).
            x0, y0 = fixtures._utm_origin(400.0)
            n, res = 200, 2.0
            xs = (np.arange(n) + 0.5) * res
            data = np.repeat(xs[None, :], n, axis=0).astype(np.float64)
            p = os.path.join(tmp, "easting.tif")
            fixtures.write_tif(p, data, "EPSG:6343", from_origin(x0, y0, res, res))
            z = 18
            bounds = webmerc.tile_bounds(z, *tile_of(*OLM_A, z))
            policy = ("itrf2014_to_nad83_2011", 2023.0)
            with rasterio.open(p) as ds:
                got = sources.warp_file(ds, (1,), bounds, 256, 256, policy)[0]
                plain = sources.warp_file(ds, (1,), bounds, 256, 256, datum.NONE)[0]
            lon, lat = webmerc.pixel_lonlat_grid(bounds, 256, 256)
            want, _ = datum.georef(datum.horizontal_wkt("EPSG:6343"), policy).forward(lon, lat)
            self.assertLess(np.nanmax(np.abs(got.astype(np.float64) + x0 - want)), 0.01)
            shift = float(np.nanmean(got - plain))
            self.assertTrue(0.9 < shift < 1.25, shift)       # ~1.06 m east at Starbase
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

    def test_bilinear_nan_edges(self):
        a = np.array([[[1.0, 2.0, np.nan], [3.0, 4.0, np.nan]]], np.float32)
        out = sources.sample_bilinear(a, np.array([0.5, 1.2, 1.8, 5.0]), np.array([0.5, 0.0, 0.0, 0.0]))
        self.assertAlmostEqual(float(out[0, 0]), 2.5, places=5)
        self.assertAlmostEqual(float(out[0, 1]), 2.0, places=5)    # NaN neighbour has 20 % weight
        self.assertTrue(np.isnan(out[0, 2]))                       # mostly NaN
        self.assertTrue(np.isnan(out[0, 3]))                       # outside


class ServerTests(unittest.TestCase):
    def test_endpoints(self):
        import serve
        from http.server import ThreadingHTTPServer
        tmp = tempfile.mkdtemp(prefix="esview_")
        fixtures.build(tmp)
        app = serve.App(tmp, 2)
        srv = ThreadingHTTPServer(("127.0.0.1", 0), serve.make_handler(app))
        th = threading.Thread(target=srv.serve_forever, daemon=True)
        th.start()
        base = f"http://127.0.0.1:{srv.server_address[1]}"
        try:
            get = lambda p: urllib.request.urlopen(base + p, timeout=60)  # noqa: E731
            self.assertIn(b"leaflet.js", get("/").read())
            layers = json.loads(get("/api/layers").read())
            self.assertIn("noaa", [layer["id"] for layer in layers])
            x, y = tile_of(*OLM_A, 17)
            r = get(f"/tiles/noaa/17/{x}/{y}.png")
            self.assertEqual(r.headers["Content-Type"], "image/png")
            self.assertTrue(decode_png(r.read())[..., 3].any())
            gj = json.loads(get("/osm.geojson").read())
            self.assertEqual(len(gj["features"]), 3)
            p = json.loads(get(f"/api/probe?lat={OLM_A[1]}&lon={OLM_A[0]}").read())
            self.assertEqual(p["face"], 3)
            for bad in ("/api/probe?lat=abc&lon=1", "/api/probe?lat=1", "/api/probe?lat=nan&lon=1"):
                with self.assertRaises(urllib.error.HTTPError) as cm:
                    get(bad)
                self.assertEqual(cm.exception.code, 400, bad)
                cm.exception.close()
            r = get(f"/tiles/pages/12/{tile_of(*OLM_A, 12)[0]}/{tile_of(*OLM_A, 12)[1]}.png?level=0")
            self.assertEqual(r.status, 200)
            r.close()
            with self.assertRaises(urllib.error.HTTPError):
                get("/tiles/nope/1/0/0.png")
        finally:
            srv.shutdown()
            srv.server_close()
            shutil.rmtree(tmp, ignore_errors=True)


class PreviewTests(unittest.TestCase):
    def test_baked_layers_only_where_they_cover_the_view(self):
        import render_previews as rp
        starbase_box = [-97.20, 25.95, -97.12, 26.03]
        self.assertGreater(rp.cover_fraction(starbase_box, "starbase"), 0.5)
        self.assertLess(rp.cover_fraction(starbase_box, "gulf"), rp.MIN_BAKED_COVER)
        self.assertEqual(rp.cover_fraction(None, "gulf"), 0.0)


if __name__ == "__main__":
    unittest.main()
