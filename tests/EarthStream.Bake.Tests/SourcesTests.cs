using System.Buffers.Binary;
using System.IO.Compression;
using EarthStream.Bake.Baking;
using EarthStream.Bake.Geo;
using EarthStream.Bake.Heights;
using EarthStream.Bake.Layers;
using EarthStream.Core;
using EarthStream.Core.Heights;
using EarthStream.Core.Packs;

namespace EarthStream.Bake.Tests;

/// <summary>
/// Section 10.9, more on-demand sources: Earth Index Imagery V7 (an alternative 10 m Sentinel-2 source) and USGS 3DEP
/// 1 m heights. Offline: MGRS decoding against real tile transforms, the tile catalogue, the overlap blend on synthetic
/// tiles, the NAVD88 offset, the TNM parse, and the recorded scenarios (Fixtures/sources10_9/*.esrec, recorded with
/// ES_RECORD=sources) baked again bit for bit. ES_PREVIEW=sources writes previews to D:\KSAData\previews\sources10_9.
/// </summary>
public static class SourcesTests
{
    private static string Dir => Path.Combine(AppContext.BaseDirectory, "Fixtures", "sources10_9");
    private static string SourceDir => Path.Combine(LayerHarness.RepoRoot(), "tests", "EarthStream.Bake.Tests", "Fixtures", "sources10_9");
    public const string PreviewDir = @"D:\KSAData\previews\sources10_9";

    // ---- Earth Index: MGRS and the catalogue ----------------------------------------------------------------------

    /// <summary>(id, EPSG, ULX, ULY) read from the live TCI.tif files on 15 Dec 2026 (eitone/earthindex_catalogue.py --check).</summary>
    private static readonly (string Id, int Epsg, int Ulx, int Uly)[] RealTiles =
    [
        ("14RPP", 32614, 600000, 2900040), ("31TDF", 32631, 399960, 4600020), ("26EMC", 32726, 399960, 3800020),
        ("24FWF", 32724, 499980, 4100020), ("59GMJ", 32759, 399960, 4900000), ("19HGE", 32719, 699960, 6500020),
        ("50JKT", 32750, 199980, 7300000), ("53KPU", 32753, 600000, 7900000), ("19LBJ", 32719, 199980, 8900020),
        ("55MHU", 32755, 799980, 9900040), ("17NQA", 32617, 699960, 100020), ("44PKV", 32644, 199980, 1500000),
        ("31QGA", 32631, 699960, 2100000), ("46RDV", 32646, 399960, 3500040), ("30SVF", 32630, 399960, 4100040),
        ("18TVM", 32618, 399960, 4700040), ("50UMG", 32650, 399960, 6200040), ("41VMD", 32641, 399960, 6400020),
        ("56WMB", 32656, 399960, 7700040), ("31VEF", 32631, 499980, 6600000), ("31VEG", 32631, 499980, 6700020),
        ("31VEH", 32631, 499980, 6800040), ("31VEJ", 32631, 499980, 6900000), ("01GDM", 32701, 399960, 5200000),
        ("60WWV", 32660, 499980, 7500000),
    ];

    [Test]
    public static void EarthIndexMgrsDecodeMatchesRealTiles()
    {
        foreach (var (id, epsg, ulx, uly) in RealTiles)
        {
            var sq = Mgrs.Decode(id);
            Assert.Equal(epsg, sq.Epsg, id);
            Assert.AtMost(40, Math.Abs(ulx - sq.Easting), $"{id} easting");
            Assert.AtMost(40, Math.Abs(uly - (sq.Northing + 100_000)), $"{id} northing");
        }
    }

    [Test]
    public static void EarthIndexCatalogueFindsTiles()
    {
        var cat = EarthIndexCatalogue.Default;
        Assert.Equal(17849, cat.Count);
        Assert.True(cat.Contains("14RPP") && cat.Contains("14RPQ"));
        Assert.False(cat.Contains("14RQP"), "14RQP is open Gulf (404 live): not listed");
        foreach (var (id, epsg, ulx, uly) in RealTiles)
        {
            // The middle of the tile, as lat/lon, must find it.
            var (lat, lon) = Crs.FromEpsg(epsg).Inverse(ulx + 54_900, uly - 54_900);
            var tiles = cat.TilesFor(new LatLonBox(lat - 0.001, lat + 0.001, lon - 0.001, lon + 0.001));
            Assert.True(tiles.Any(t => t.Id == id), $"{id} found at its centre ({lat:F3}, {lon:F3}): {string.Join(",", tiles.Select(t => t.Id))}");
        }
        // In the 9.8 km overlap of 14RPP and 14RPQ both are found.
        var (la, lo) = Crs.FromEpsg(32614).Inverse(650_000, 2_895_000);
        var both = cat.TilesFor(new LatLonBox(la - 0.001, la + 0.001, lo - 0.001, lo + 0.001)).Select(t => t.Id).ToList();
        Assert.True(both.Contains("14RPP") && both.Contains("14RPQ"), string.Join(",", both));
        // Open sea far from land: nothing.
        Assert.Equal(0, cat.TilesFor(new LatLonBox(25.0, 25.05, -90.0, -89.95)).Count, "mid Gulf of Mexico");
    }

    [Test]
    public static void EarthIndexLayerNamesAndTone()
    {
        Assert.Near(0.3, EarthIndexSource.TciScale * 255, 1e-12);
        var wc = new Sentinel2Layer();
        var ei = new Sentinel2Layer(S2Source.EarthIndex);
        Assert.Equal("ondemand_s2", wc.Name);
        Assert.Equal("ondemand_s2ei", ei.Name);
        Assert.Equal("worldcover", ei.CacheGroup);
        Assert.True(wc.BakeVersion != ei.BakeVersion, "the two sources are told apart");
        Assert.True(new AerialLayer(belowLayer: wc.Name).BakeVersion != new AerialLayer(belowLayer: ei.Name).BakeVersion, "and so are aerials over them");
        // L5..L8 stay the mosaic; L9..L12 Earth Index with its gain.
        var src = Sentinel2Layer.CatalogueWithEarthIndex(8);
        Assert.True(src.ForLevel(8) is Sentinel2MosaicSource);
        Assert.True(src.ForLevel(9) is EarthIndexSource e && e.Info.Tone == ReflectanceTone.EarthIndexV7);
        var r = EarthIndexSource.Request(EarthIndexCatalogue.Default.TilesFor(new LatLonBox(25.99, 26.0, -97.16, -97.15))[0]);
        Assert.True(r.NoDataAllChannels && r.IgnoreFileNoData && r.NoData == 0 && r.Encoding == SampleEncoding.Reflectance);
    }

    // ---- Earth Index: the overlap blend on synthetic tiles --------------------------------------------------------

    /// <summary>A constant-colour tile over a page: the control grid mapped through the tile's nominal transform.</summary>
    private static RasterResample Synthetic(PageKey key, EarthIndexTile t, float red)
    {
        var page = PageMapping.ForPage(key);
        var crs = Crs.FromEpsg(t.Square.Epsg);
        var (e0, _, _, n1) = t.Box;
        int n = page.Lat.Length;
        var col = new double[n];
        var row = new double[n];
        for (int i = 0; i < n; i++)
        {
            var (x, y) = crs.Forward(page.Lat[i], page.Lon[i]);
            col[i] = (x - e0) / 10.0;
            row[i] = (n1 - y) / 10.0;
        }
        var img = new float[PageLayout.PageSize * PageLayout.PageSize * 4];
        var (i0, f) = PageMapping.SampleIndex(1);
        var m = new RasterMapping(col, row);
        for (int ty = 0; ty < PageLayout.PageSize; ty++)
            for (int tx = 0; tx < PageLayout.PageSize; tx++)
            {
                double c = RasterMapping.Interpolate(col, i0[ty], f[ty], i0[tx], f[tx]), r = RasterMapping.Interpolate(row, i0[ty], f[ty], i0[tx], f[tx]);
                if (c < 0 || r < 0 || c >= 10980 || r >= 10980) continue;
                int o = (ty * PageLayout.PageSize + tx) * 4;
                img[o] = red; img[o + 1] = 0.1f; img[o + 2] = 0.1f; img[o + 3] = 1f;
            }
        var req = EarthIndexSource.Request(t);
        return new RasterResample(req, img, new RasterBakeInfo(req.Name, false, null, true), m, 10980, 10980);
    }

    [Test]
    public static void EarthIndexBlendCrossFadesOverlap()
    {
        var cat = EarthIndexCatalogue.Default;
        var byId = cat.TilesFor(new LatLonBox(26.0, 26.4, -97.7, -97.3)).ToDictionary(t => t.Id);
        var pp = byId["14RPP"];
        var pq = byId["14RPQ"];
        var byUrl = new Dictionary<string, EarthIndexTile> { [pp.Url] = pp, [pq.Url] = pq };
        // A page in the overlap (N 2,890,240 .. 2,900,040): PP 0.1, PQ 0.3.
        var (la, lo) = Crs.FromEpsg(32614).Inverse(650_000, 2_895_000);
        var key = LayerLiveTests.PageAt(12, la, lo);
        var acc = EarthIndexBlend.Combine(key, [Synthetic(key, pp, 0.1f), Synthetic(key, pq, 0.3f)], byUrl)!;
        var (lat, _) = GroundFields.LatLon(key, 1);
        // Red against northing: within [0.1, 0.3], increasing to the north (PQ's weight grows away from its south edge).
        var pts = Enumerable.Range(0, lat.Length).Select(t => (Lat: lat[t], Red: acc[t * 4] / acc[t * 4 + 3])).OrderBy(p => p.Lat).ToList();
        Assert.True(pts.All(p => p.Red >= 0.0999f && p.Red <= 0.3001f));
        double south = pts.Take(2000).Average(p => p.Red), north = pts.TakeLast(2000).Average(p => p.Red);
        Console.WriteLine($"      overlap page {key}: red south {south:F4}, north {north:F4}");
        Assert.True(north > south + 0.01, "cross-fade towards the north tile");
        Assert.True(acc.Where((_, i) => i % 4 == 3).All(a => a == 1f), "alpha 1 where both tiles have data");

        // Across a UTM zone boundary (6 E near Geneva): 31TGM reaches east to about 7.0 E, 32TLR west to about 6.4 E. At
        // 6.75 E, more than 5 km inside zone 32, the zone-32 tile alone shows.
        var gen = cat.TilesFor(new LatLonBox(46.25, 46.27, 6.74, 6.76));
        var z31 = gen.FirstOrDefault(t => t.Square.Zone == 31);
        var z32 = gen.FirstOrDefault(t => t.Square.Zone == 32);
        Assert.True(z31 != null && z32 != null, "a zone-31 and a zone-32 tile at 6.75 E: " + string.Join(",", gen.Select(t => t.Id)));
        var gkey = LayerLiveTests.PageAt(12, 46.26, 6.75);
        var gacc = EarthIndexBlend.Combine(gkey, [Synthetic(gkey, z31!, 0.1f), Synthetic(gkey, z32!, 0.3f)],
            new Dictionary<string, EarthIndexTile> { [z31!.Url] = z31, [z32!.Url] = z32 })!;
        double worst = 0;
        for (int t = 0; t < gacc.Length / 4; t++)
            if (gacc[t * 4 + 3] > 0) worst = Math.Max(worst, 0.3 - gacc[t * 4] / gacc[t * 4 + 3]);
        Console.WriteLine($"      zone page {gkey} ({z31.Id}, {z32.Id}): worst shortfall from the zone-32 colour {worst:F5}");
        Assert.AtMost(0.001, worst, "the other zone's tile is faded out more than 5 km outside its zone");
    }

    // ---- 3DEP -------------------------------------------------------------------------------------------------------

    [Test]
    public static void Usgs3depDatumOffset()
    {
        double olm = NavdToKsa.OffsetM(LayerLiveTests.OlmLat, LayerLiveTests.OlmLon);
        Console.WriteLine($"      KSA - NAVD88 at OLM-A {olm:F3} m; D there {NavdToKsa.NavdMinusEgmM(LayerLiveTests.OlmLat, LayerLiveTests.OlmLon):F3} m (pyproj exact {NavdEgmData.StarbaseM:F3})");
        Assert.Near(0.02, olm, 1e-9, "the Starbase hand bake's NAVD88 + 0.02 m at Starbase");
        // Seattle: D about +1.23 m (pyproj), so KSA = NAVD88 + 0.02 - (1.23 - 0.11).
        Assert.Near(0.02 - (1.231 - NavdEgmData.StarbaseM), NavdToKsa.OffsetM(47.6, -122.33), 0.05, "Seattle");
        Assert.Near(0.02 - (-0.030 - NavdEgmData.StarbaseM), NavdToKsa.OffsetM(25.76, -80.19), 0.05, "Miami");
    }

    [Test]
    public static void Usgs3depFlatSeaWaterRule()
    {
        // 6 x 6 window: a flattened 4 x 4 block at 0.1 m (sea-level water) in the middle of land at 2 m; one lake at 50 m.
        const int w = 6, h = 6;
        var v = new float[w * h];
        for (int i = 0; i < v.Length; i++) v[i] = 2f + 0.01f * i;
        for (int y = 1; y <= 4; y++) for (int x = 1; x <= 4; x++) v[y * w + x] = 0.1f;
        var plan = new BakePlan(1, 0, FilterKernel.Bilinear, 1, 0, 0, h, 0, w);
        var ch = Usgs3depPageBaker.Channels(v, w, h, 0, 0, plan, 0.02f)!;
        bool Land(int x, int y) => ch[(y * w + x) * 3 + 1] == 1f;
        Assert.False(Land(2, 2), "flattened at sea level: water");
        Assert.True(Land(1, 1), "the block's edge pixel has a land neighbour: not flat, kept as land");
        Assert.True(Land(0, 0), "land");
        for (int y = 1; y <= 4; y++) for (int x = 1; x <= 4; x++) v[y * w + x] = 50f;
        ch = Usgs3depPageBaker.Channels(v, w, h, 0, 0, plan, 0.02f)!;
        Assert.True(ch[(2 * w + 2) * 3 + 1] == 1f && ch[(2 * w + 2) * 3] == 50f, "a flattened lake above sea level stays land at its surface");
        v[0] = -999999f;
        ch = Usgs3depPageBaker.Channels(v, w, h, 0, 0, plan, 0.02f)!;
        Assert.True(ch[2] == 0f, "nodata");
    }

    // ---- recorded scenarios ---------------------------------------------------------------------------------------

    internal static class Scenario
    {
        /// <summary>Earth Index: two L12 pages in the 14RPP/14RPQ overlap (N 2,895 km, E 650 km, north of Los Fresnos).</summary>
        public static PageKey EiOverlap12
        {
            get
            {
                var (la, lo) = Crs.FromEpsg(32614).Inverse(650_000, 2_895_000);
                return LayerLiveTests.PageAt(12, la, lo);
            }
        }
        public static PageKey EiOverlap12East => new(EiOverlap12.Face, 12, EiOverlap12.X + 1, EiOverlap12.Y);
        /// <summary>Earth Index: an L11 page east of Geneva in the overlap of 31TGM and zone 32's 32TLR (6.4..7.0 E),
        /// 5 km inside zone 32 where the cross-zone fade ends.</summary>
        public static PageKey EiZone11 => LayerLiveTests.PageAt(11, 46.26, 6.62);
        /// <summary>3DEP at OLM-A.</summary>
        public static PageKey Dep13 => LayerLiveTests.PageAt(13, LayerLiveTests.OlmLat, LayerLiveTests.OlmLon);
        public static PageKey Dep14 => LayerLiveTests.PageAt(14, LayerLiveTests.OlmLat, LayerLiveTests.OlmLon);
    }

    private static (LayerTestContext Ctx, RangeReplay Replay) ReplayContext(string file)
    {
        var replay = new RangeReplay(Path.Combine(Dir, file));
        return (new LayerTestContext(replay.Open), replay);
    }

    [Test]
    public static void EarthIndexRecordedPagesBakeAgain()
    {
        var (ctx, replay) = ReplayContext("earthindex.esrec");
        var layer = new Sentinel2Layer(S2Source.EarthIndex);
        var pages = new Dictionary<PageKey, BakedPage>();
        foreach (var key in new[] { Scenario.EiOverlap12, Scenario.EiOverlap12East })
        {
            var p = layer.BakeAsync(key, ctx, default).GetAwaiter().GetResult();
            Assert.True(p != null, $"{key}: a page");
            string refPath = Path.Combine(Dir, $"ref_ei_f{key.Face}_L{key.Level}_{key.X}_{key.Y}.espg");
            Assert.True(p!.Blob.AsSpan().SequenceEqual(File.ReadAllBytes(refPath)), $"{key}: identical to the recorded bake");
            pages[key] = p;
        }
        Assert.Equal(0, replay.Misses.Count, string.Join("; ", replay.Misses.Take(3)));
        // The two overlap pages share their gutters: A's columns 240..255 are B's 0..15.
        var a = pages[Scenario.EiOverlap12].Rgba;
        var b = pages[Scenario.EiOverlap12East].Rgba;
        double sum = 0;
        int n = 0, worst = 0;
        for (int y = 8; y < 248; y++)
            for (int x = 0; x < 16; x++)
                for (int c = 0; c < 3; c++)
                {
                    int d = Math.Abs(a[(y * 256 + 240 + x) * 4 + c] - b[(y * 256 + x) * 4 + c]);
                    sum += d; n++; worst = Math.Max(worst, d);
                }
        Console.WriteLine($"      overlap pages' shared gutter: mean |d| {sum / n:F3}, worst {worst}");
        Assert.AtMost(1.0, sum / n, "neighbours agree in their shared texels");
    }

    [Test]
    public static void Usgs3depRecordedPagesBakeAgain()
    {
        var replay = new RangeReplay(Path.Combine(Dir, "usgs3dep.esrec"));
        var ctx = new LayerTestContext(replay.Open);
        var layer = new Usgs3depLayer();
        foreach (var key in new[] { Scenario.Dep13, Scenario.Dep14 })
        {
            var p = layer.BakeAsync(key, ctx, default).GetAwaiter().GetResult();
            Assert.True(p != null, $"{key}: a page");
            string refPath = Path.Combine(Dir, $"ref_3dep_f{key.Face}_L{key.Level}_{key.X}_{key.Y}.espg");
            Assert.True(p!.Blob.AsSpan().SequenceEqual(File.ReadAllBytes(refPath)), $"{key}: identical to the recorded bake");
            var (land, water, cov) = HeightStats(p.Rgba);
            Console.WriteLine($"      3DEP {key}: land median {land:F2} m, water texels {water}, coverage>0 {cov}");
            Assert.True(land is > 0.15 and < 20, "Starbase land heights are a few metres");
        }
        Assert.Equal(0, replay.Misses.Count, string.Join("; ", replay.Misses.Take(3)));
    }

    [Test]
    public static void TheLidarListFindsTilesByTheirSquares()
    {
        var tiles = new LidarTiles(new StringReader("CA_New_D23\tM\t10\t2023\t71,384 72,384\nCA_Old_2013\to\t10\t2013\t71,384\nNV_West\tm\t11\t0\t5,384"));
        Assert.Equal(4, tiles.Count);
        var here = tiles.Files(new LatLonBox(34.62, 34.63, -120.62, -120.61));
        Assert.Equal(2, here.Count);
        Assert.Equal(LidarTiles.Root + "CA_New_D23/TIFF/USGS_1M_10_x71y384_CA_New_D23.tif", here[0].Url, "the newest first");
        Assert.Equal(LidarTiles.Root + "CA_Old_2013/TIFF/USGS_one_meter_x71y384_CA_Old_2013.tif", here[1].Url);
        Assert.True(here[0].Box.LatMin < 34.62 && here[0].Box.LatMax > 34.63, "its box holds the place");
        Assert.False(tiles.Any(new LatLonBox(35.5, 35.6, -120.62, -120.61)), "nothing a degree north");
        Assert.False(tiles.Any(new LatLonBox(-34.63, -34.62, -120.62, -120.61)), "nothing in the south");
        Assert.False(tiles.Any(new LatLonBox(-60, 60, 100, 120)), "nothing in Asia");
        // Every place in the mod's own list is found from its own middle.
        Assert.True(LidarTiles.Shipped.Count > 100_000, "the list is in the build");
        foreach (var (lat, lon) in new[] { (28.6083, -80.6041), (25.9967, -97.1573), (34.63, -120.61), (39.99, -105.30), (44.5, -70.0), (47.6, -122.3) })
            Assert.True(LidarTiles.Shipped.Any(new LatLonBox(lat, lat + 1e-4, lon, lon + 1e-4)), $"{lat},{lon}");
        Assert.False(LidarTiles.Shipped.Any(new LatLonBox(51.4, 51.5, -0.2, -0.1)), "not London");
    }

    /// <summary>Two faults of the real tiles (Vandenberg and Boulder came out empty): see make_lidar_fixtures.py.</summary>
    [Test]
    public static void AnOlderSurveyFillsWhatTheNewestLeavesOpen()
    {
        var files = new Dictionary<string, byte[]>();
        foreach (string name in new[] { "new", "old" })
        {
            using var gz = new System.IO.Compression.GZipStream(File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "lidar", name + ".gtif.gz")), System.IO.Compression.CompressionMode.Decompress);
            using var all = new MemoryStream();
            gz.CopyTo(all);
            files[name] = all.ToArray();
        }
        var ctx = new LayerTestContext(url => new Bytes(url, files[url.Contains("CA_New", StringComparison.Ordinal) ? "new" : "old"]));
        Usgs3depLayer Layer(string list) => new(new LidarTiles(new StringReader(list)), new FullCoverageRule());
        const string New = "CA_New_D23\tM\t10\t2023\t71,384", Old = "CA_Old_2013\to\t10\t2013\t71,384";
        var utm = Crs.FromEpsg(26910);
        byte[] Page(Usgs3depLayer layer, double x, double y)
        {
            var (lat, lon) = utm.Inverse(x, y);
            var page = layer.BakeAsync(LayerLiveTests.PageAt(15, lat, lon), ctx, default).GetAwaiter().GetResult();
            Assert.True(page != null, $"a page at {x:F0}, {y:F0}");
            return page!.Rgba;
        }
        void Is(byte[] rgba, float height, string what)
        {
            var (land, _, _) = HeightStats(rgba);
            Assert.Near(height, land, 0.8, what); // the datum moves it by some decimetres
            for (int t = 0; t < 256 * 256; t++)
                if (HeightCodec.DecodeCoverage(HeightCodec.Read(rgba.AsSpan(t * 4, 4))) < 0.999) throw new InvalidOperationException($"{what}: not covered at {t}");
        }
        var both = Layer(New + "\n" + Old);
        Is(Page(both, 712_000, 3_835_000), 50, "the newest where it has data");
        Is(Page(both, 718_000, 3_835_000), 100, "the older one elsewhere");
        Is(Page(Layer(Old), 712_000, 3_835_000), 100, "a tile whose smallest overview is empty");
        // Across the newest survey's edge there is no hole.
        var edge = Page(both, 715_000, 3_835_000);
        for (int t = 0; t < 256 * 256; t++)
            Assert.True(HeightCodec.DecodeCoverage(HeightCodec.Read(edge.AsSpan(t * 4, 4))) > 0.999);
    }

    private sealed class Bytes(string id, byte[] data) : IRangeSource
    {
        public string Id => id;
        public long? Length => data.Length;
        public ValueTask<ReadOnlyMemory<byte>> ReadAsync(long offset, int length, CancellationToken ct = default) =>
            ValueTask.FromResult<ReadOnlyMemory<byte>>(data.AsMemory((int)offset, (int)Math.Min(length, data.Length - offset)));
    }

    private static (double LandMedian, int Water, int Covered) HeightStats(byte[] rgba)
    {
        var land = new List<float>();
        int water = 0, cov = 0;
        for (int t = 0; t < 256 * 256; t++)
        {
            uint code = HeightCodec.Read(rgba.AsSpan(t * 4, 4));
            if (HeightCodec.CoverageCode(code) == 0) continue;
            cov++;
            float h = HeightCodec.DecodeHeight(code);
            if (h < 0) water++; else land.Add(h);
        }
        land.Sort();
        return (land.Count == 0 ? double.NaN : land[land.Count / 2], water, cov);
    }

    // ---- recording and previews (opt-in, network) --------------------------------------------------------------------

    [Test]
    public static void SourcesRecordFixtures()
    {
        string? what = Environment.GetEnvironmentVariable("ES_RECORD"); // lidar: only those
        if (what is not ("sources" or "lidar")) { Console.WriteLine("      ES_RECORD is not sources: skipped"); return; }
        Directory.CreateDirectory(SourceDir);
        using var fetcher = LayerLive.Fetcher();
        if (what == "sources")
        {
            var rec = new RangeRecorder();
            var ctx = new LayerTestContext(u => rec.Wrap(u, fetcher.Open));
            var layer = new Sentinel2Layer(S2Source.EarthIndex);
            foreach (var key in new[] { Scenario.EiOverlap12, Scenario.EiOverlap12East })
            {
                var p = layer.BakeAsync(key, ctx, default).GetAwaiter().GetResult() ?? throw new InvalidOperationException($"{key}: no page");
                File.WriteAllBytes(Path.Combine(SourceDir, $"ref_ei_f{key.Face}_L{key.Level}_{key.X}_{key.Y}.espg"), p.Blob);
            }
            rec.Save(Path.Combine(SourceDir, "earthindex.esrec"));
            Console.WriteLine($"      Earth Index recorded {rec.Bytes / 1e6:F2} MB");
        }
        {
            var rec = new RangeRecorder();
            var ctx = new LayerTestContext(u => rec.Wrap(u, fetcher.Open));
            var layer = new Usgs3depLayer();
            foreach (var key in new[] { Scenario.Dep13, Scenario.Dep14 })
            {
                var p = layer.BakeAsync(key, ctx, default).GetAwaiter().GetResult() ?? throw new InvalidOperationException($"{key}: no page");
                File.WriteAllBytes(Path.Combine(SourceDir, $"ref_3dep_f{key.Face}_L{key.Level}_{key.X}_{key.Y}.espg"), p.Blob);
            }
            rec.Save(Path.Combine(SourceDir, "usgs3dep.esrec"));
            Console.WriteLine($"      3DEP recorded {rec.Bytes / 1e6:F2} MB");
        }
    }

    /// <summary>
    /// ES_PREVIEW=sources: 3 x 3 page mosaics (payload only) into <see cref="PreviewDir"/>: Earth Index against WorldCover
    /// at Starbase (L12) and across the 6 E zone boundary (L10), and 3DEP against GLO-30 (and the Starbase hand bake
    /// where it exists) as hillshades at OLM-A (L13) and on the Rio Grande border west of Brownsville (L11, the lidar's
    /// edge into Mexico).
    /// </summary>
    [Test]
    public static void SourcesPreviews()
    {
        if (Environment.GetEnvironmentVariable("ES_PREVIEW") != "sources") { Console.WriteLine("      ES_PREVIEW is not sources: skipped"); return; }
        Directory.CreateDirectory(PreviewDir);
        using var fetcher = LayerLive.Fetcher();
        var ctx = new LayerTestContext(fetcher.Open);
        var wc = new Sentinel2Layer();
        var ei = new Sentinel2Layer(S2Source.EarthIndex);
        foreach (var (name, key) in new[]
                 {
                     ("starbase_L12", LayerLiveTests.PageAt(12, LayerLiveTests.OlmLat, LayerLiveTests.OlmLon)),
                     ("overlap_L12", Scenario.EiOverlap12),
                     ("zone6E_L11", Scenario.EiZone11),
                     ("geneva_L11", LayerLiveTests.PageAt(11, 46.25, 6.15)),
                 })
        {
            WritePng(Path.Combine(PreviewDir, $"wc_{name}.png"), Mosaic(key, k => wc.BakeAsync(k, ctx, default).GetAwaiter().GetResult()?.Rgba, null));
            WritePng(Path.Combine(PreviewDir, $"ei_{name}.png"), Mosaic(key, k => ei.BakeAsync(k, ctx, default).GetAwaiter().GetResult()?.Rgba, null));
            Console.WriteLine($"      {name} {key}");
        }
        var glo = new Glo30Layer { BareEarth = false };
        var dep = new Usgs3depLayer();
        foreach (var (name, key) in new[]
                 {
                     ("olma_L13", Scenario.Dep13),
                     ("border_L11", LayerLiveTests.PageAt(11, 25.90, -97.52)),
                 })
        {
            var hd = Mosaic(key, k => dep.BakeAsync(k, ctx, default).GetAwaiter().GetResult()?.Rgba, null);
            var hg = Mosaic(key, k => glo.BakeAsync(k, ctx, default).GetAwaiter().GetResult()?.Rgba, null);
            WritePng(Path.Combine(PreviewDir, $"3dep_{name}.png"), Hillshade(hd, key.Level));
            WritePng(Path.Combine(PreviewDir, $"glo30_{name}.png"), Hillshade(hg, key.Level));
            WritePng(Path.Combine(PreviewDir, $"3dep_coverage_{name}.png"), CoverageImage(hd));
            var hb = Mosaic(key, k => HandBake(k), null);
            if (hb.Rgba.Any(b => b != 0)) WritePng(Path.Combine(PreviewDir, $"handbake_{name}.png"), Hillshade(hb, key.Level));
            CompareHeights(name, hd, hb);
            Console.WriteLine($"      {name} {key}");
        }
    }

    private static byte[]? HandBake(PageKey key)
    {
        string path = $@"D:\KSAData\pyramid_h1\starbase_heights\f{key.Face}\L{key.Level}.pack";
        if (!File.Exists(path)) return null;
        using var pack = PackFile.Open(path, key.Face, key.Level);
        var rgba = new byte[PageLayout.PageBytes];
        return pack.TryLoad(key, rgba) ? rgba : null;
    }

    private static void CompareHeights(string name, Image dep, Image hand)
    {
        var d = new List<double>();
        for (int i = 0; i < dep.Width * dep.Height; i++)
        {
            uint a = BinaryPrimitives.ReadUInt32LittleEndian(dep.Rgba.AsSpan(i * 4)), b = BinaryPrimitives.ReadUInt32LittleEndian(hand.Rgba.AsSpan(i * 4));
            if (HeightCodec.DecodeCoverage(a) < 0.99 || HeightCodec.DecodeCoverage(b) < 0.99) continue;
            float ha = HeightCodec.DecodeHeight(a), hb = HeightCodec.DecodeHeight(b);
            if (ha < 0.5 || hb < 0.5) continue;   // land only
            d.Add(ha - hb);
        }
        // Where the hand bake has water and 3DEP land: how high 3DEP puts it (a flattened surface above SeaFlatMaxM).
        var wet = new List<float>();
        for (int i = 0; i < dep.Width * dep.Height; i++)
        {
            uint a = BinaryPrimitives.ReadUInt32LittleEndian(dep.Rgba.AsSpan(i * 4)), b = BinaryPrimitives.ReadUInt32LittleEndian(hand.Rgba.AsSpan(i * 4));
            if (HeightCodec.DecodeCoverage(a) < 0.99 || HeightCodec.DecodeCoverage(b) < 0.99) continue;
            if (HeightCodec.DecodeHeight(b) < 0 && HeightCodec.DecodeHeight(a) >= 0) wet.Add(HeightCodec.DecodeHeight(a));
        }
        wet.Sort();
        if (wet.Count > 0)
            Console.WriteLine($"      {name}: {wet.Count} texels water in the hand bake, land in 3DEP: heights p10 {wet[wet.Count / 10]:F2} median {wet[wet.Count / 2]:F2} p90 {wet[wet.Count * 9 / 10]:F2} m");
        if (d.Count == 0) { Console.WriteLine($"      {name}: no texels where both 3DEP and the hand bake are full land"); return; }
        d.Sort();
        var abs = d.Select(Math.Abs).OrderBy(x => x).ToList();
        Console.WriteLine($"      {name}: 3DEP - hand bake on {d.Count} land texels: median {d[d.Count / 2]:F3} m, p10 {d[d.Count / 10]:F3}, p90 {d[d.Count * 9 / 10]:F3}, median |d| {abs[abs.Count / 2]:F3}");
    }

    // ---- small image helpers --------------------------------------------------------------------------------------

    internal sealed record Image(int Width, int Height, byte[] Rgba);

    /// <summary>The payloads of the 3 x 3 pages round <paramref name="centre"/>, north up (rows by decreasing v).</summary>
    private static Image Mosaic(PageKey centre, Func<PageKey, byte[]?> page, object? _)
    {
        const int p = PageLayout.PayloadSize, g = PageLayout.Gutter;
        int w = 3 * p;
        var outp = new byte[w * w * 4];
        for (int j = -1; j <= 1; j++)
            for (int i = -1; i <= 1; i++)
            {
                var k = new PageKey(centre.Face, centre.Level, centre.X + i, centre.Y + j);
                var rgba = page(k);
                if (rgba == null) continue;
                for (int y = 0; y < p; y++)
                    Array.Copy(rgba, ((y + g) * PageLayout.PageSize + g) * 4, outp, (((j + 1) * p + y) * w + (i + 1) * p) * 4, p * 4);
            }
        return new Image(w, w, outp);
    }

    private static Image Hillshade(Image h, int level)
    {
        double texel = CubeMap.TexelSizeAtFaceCentre(level, 6_371_000);
        int w = h.Width;
        var z = new float[w * w];
        var cov = new float[w * w];
        for (int i = 0; i < z.Length; i++)
        {
            uint c = BinaryPrimitives.ReadUInt32LittleEndian(h.Rgba.AsSpan(i * 4));
            z[i] = HeightCodec.DecodeHeight(c);
            cov[i] = HeightCodec.DecodeCoverage(c);
        }
        var outp = new byte[w * w * 4];
        for (int y = 1; y < w - 1; y++)
            for (int x = 1; x < w - 1; x++)
            {
                int i = y * w + x;
                double dx = (z[i + 1] - z[i - 1]) / (2 * texel) * 3, dy = (z[i - w] - z[i + w]) / (2 * texel) * 3;
                double shade = Math.Clamp((1 - dx + dy) / Math.Sqrt(2 + dx * dx + dy * dy) * Math.Sqrt(2) * 0.5 + 0.35, 0, 1);
                double tint = Math.Clamp(z[i] / 30.0, 0, 1);
                byte v = (byte)(255 * shade);
                if (cov[i] <= 0) { outp[i * 4] = 40; outp[i * 4 + 1] = 40; outp[i * 4 + 2] = 90; }
                else if (z[i] < 0) { outp[i * 4] = 30; outp[i * 4 + 1] = 70; outp[i * 4 + 2] = 160; }
                else { outp[i * 4] = (byte)(v * (0.7 + 0.3 * tint)); outp[i * 4 + 1] = (byte)(v * 0.85); outp[i * 4 + 2] = (byte)(v * (1 - 0.3 * tint)); }
                outp[i * 4 + 3] = 255;
            }
        return new Image(w, w, outp);
    }

    private static Image CoverageImage(Image h)
    {
        var outp = new byte[h.Width * h.Height * 4];
        for (int i = 0; i < h.Width * h.Height; i++)
        {
            byte v = (byte)(255 * HeightCodec.DecodeCoverage(BinaryPrimitives.ReadUInt32LittleEndian(h.Rgba.AsSpan(i * 4))));
            outp[i * 4] = v; outp[i * 4 + 1] = v; outp[i * 4 + 2] = v; outp[i * 4 + 3] = 255;
        }
        return new Image(h.Width, h.Height, outp);
    }

    /// <summary>An RGBA8 PNG (rows written top to bottom; page rows go from small v, so flip to put north up).</summary>
    internal static void WritePng(string path, Image img)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, img.Width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), img.Height);
        ihdr[8] = 8; ihdr[9] = 6;
        Chunk(ms, "IHDR", ihdr);
        using (var raw = new MemoryStream())
        {
            using (var z = new ZLibStream(raw, CompressionLevel.Fastest, leaveOpen: true))
                for (int y = img.Height - 1; y >= 0; y--)
                {
                    z.WriteByte(0);
                    z.Write(img.Rgba, y * img.Width * 4, img.Width * 4);
                }
            Chunk(ms, "IDAT", raw.ToArray());
        }
        Chunk(ms, "IEND", []);
        File.WriteAllBytes(path, ms.ToArray());
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);
        var td = new byte[4 + data.Length];
        System.Text.Encoding.ASCII.GetBytes(type, td);
        data.CopyTo(td, 4);
        s.Write(td);
        BinaryPrimitives.WriteUInt32BigEndian(len, Crc(td));
        s.Write(len);
    }

    private static uint Crc(byte[] d)
    {
        uint c = 0xFFFFFFFF;
        foreach (byte b in d)
        {
            c ^= b;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        }
        return c ^ 0xFFFFFFFF;
    }
}
