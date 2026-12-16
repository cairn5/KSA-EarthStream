using System.IO.Compression;
using System.Text.Json;
using EarthStream.Bake;
using EarthStream.Bake.Cache;
using EarthStream.Bake.Layers;
using EarthStream.Bake.Tiff;
using EarthStream.Core;
using EarthStream.Core.Clutter;
using EarthStream.Core.Packs;

namespace EarthStream.Bake.Tests;

/// <summary>
/// The on-demand vegetation layer (canopy height map to clutter masks) offline, on the fixtures of
/// Fixtures/vegetation/make_vegetation_fixtures.py: crops of the real Meta/WRI map at LC-39A and SLC-4E, a synthetic crop,
/// and strip-reader patterns.
/// </summary>
public static class VegetationTests
{
    private static string Dir => Path.Combine(AppContext.BaseDirectory, "Fixtures", "vegetation");
    private static JsonElement Meta => JsonDocument.Parse(File.ReadAllText(Path.Combine(Dir, "vegetation_fixtures.json"))).RootElement;

    private static IRangeSource Open(string path) =>
        File.Exists(path) ? new LocalFileRangeSource(path) : throw new SourceUnavailableException(path, true, "no such file");

    private static PageKey Key(JsonElement site)
    {
        var k = site.GetProperty("key").EnumerateArray().Select(e => e.GetInt32()).ToArray();
        return new PageKey(k[0], k[1], k[2], k[3]);
    }

    private static (int X, int Y) Tile(JsonElement site)
    {
        var t = site.GetProperty("tile").EnumerateArray().Select(e => e.GetInt32()).ToArray();
        return (t[0], t[1]);
    }

    private static VegetationLayer Layer(JsonElement site, string name, bool mask = true) =>
        new(CanopyTileIndex.Of([Tile(site)]), (_, _) => (Path.Combine(Dir, $"chm_{name}.gtif"), mask ? Path.Combine(Dir, $"msk_{name}.gtif") : null), (_, _) => "no land cover");

    private static byte Cover(byte g) => (byte)(g >> 2);

    private static byte[] Bake(VegetationLayer layer, PageKey key, Func<string, IRangeSource>? open = null) =>
        layer.BakeRgbaAsync(key, open ?? Open).GetAwaiter().GetResult() ?? throw new AssertionException($"{key}: no data");

    [Test]
    public static void StripReaderMatchesThePattern()
    {
        static byte Expected(int c, int r) => (byte)((7 * c + 13 * r) % 41);
        foreach (string f in new[] { "pattern_p2.gtif", "pattern_rps7.gtif" })
        {
            using var src = new LocalFileRangeSource(Path.Combine(Dir, f));
            var cog = CogFile.OpenAsync(src).GetAwaiter().GetResult();
            Assert.False(cog.FullResolution.IsTiled, f);
            foreach (var (x0, y0, w, h) in new[] { (0, 0, 600, 500), (37, 251, 100, 90), (550, 480, 80, 40), (-5, -3, 12, 9), (300, 6, 1, 15) })
            {
                var win = CanopyHeight.ReadStripWindowAsync(cog, x0, y0, w, h).GetAwaiter().GetResult();
                for (int r = 0; r < h; r++)
                    for (int c = 0; c < w; c++)
                    {
                        int gc = x0 + c, gr = y0 + r;
                        byte want = gc >= 0 && gc < 600 && gr >= 0 && gr < 500 ? Expected(gc, gr) : (byte)0;
                        if (win[r * w + c] != want) Assert.Fail($"{f} window ({x0},{y0},{w},{h}) pixel ({gc},{gr}): {win[r * w + c]}, expected {want}");
                    }
            }
        }
    }

    [Test]
    public static void QuadkeysAndTheTileIndex()
    {
        Assert.Equal("032021303", CanopyHeight.Quadkey(141, 213));
        Assert.Equal("023012122", CanopyHeight.Quadkey(84, 203));
        var index = CanopyTileIndex.Default;
        Assert.Equal(56145, index.Count);
        Assert.True(index.Contains(141, 213), "Kennedy");
        Assert.True(index.Contains(84, 203), "Vandenberg");
        Assert.True(index.Contains(117, 217), "Starbase");
        var (gx, gy) = CanopyHeight.GlobalPixel(0, -140); // mid-Pacific
        Assert.False(index.Contains((int)(gx / CanopyHeight.TilePixels), (int)(gy / CanopyHeight.TilePixels)), "open ocean has no tile");
        // The crop's own transform is the tile's grid: the LC-39A crop origin is a whole number of pixels into tile 141.
        var t = Meta.GetProperty("sites").GetProperty("lc39a").GetProperty("transform").EnumerateArray().Select(e => e.GetDouble()).ToArray();
        double col = (t[0] + CanopyHeight.HalfExtent) / (2 * CanopyHeight.HalfExtent / CanopyHeight.WorldPixels) - 141 * 65536.0;
        Assert.Near(Math.Round(col), col, 1e-6);
    }

    /// <summary>The synthetic crop: 20 m canopy left of column 1280, none right of it, 2 m in rows 300..599, a cloud box.</summary>
    [Test]
    public static void SyntheticCanopyGivesTheDensityRule()
    {
        var site = Meta.GetProperty("sites").GetProperty("lc39a");
        var synth = Meta.GetProperty("synth");
        var key = Key(site);
        var rgba = Bake(Layer(site, "synth"), key);
        var t = synth.GetProperty("transform").EnumerateArray().Select(e => e.GetDouble()).ToArray();
        int checkedTree = 0, checkedBare = 0, checkedLow = 0, checkedCloud = 0;
        const double Margin = 6; // texel ~4.2 px, samples within +-2.2 px of the centre, plus the control-grid interpolation
        for (int j = 0; j < PageLayout.PageSize; j++)
            for (int i = 0; i < PageLayout.PageSize; i++)
            {
                double n = key.PagesPerEdge;
                double u = (key.X + (i + 0.5 - PageLayout.Gutter) / PageLayout.PayloadSize) / n;
                double v = (key.Y + (j + 0.5 - PageLayout.Gutter) / PageLayout.PayloadSize) / n;
                var (lat, lon) = CubeMap.DirectionToLatLon(CubeMap.FaceUvToCubePoint(key.Face, u, v));
                var (gx, gy) = CanopyHeight.GlobalPixel(lat, lon);
                var (mx, my) = CanopyHeight.GlobalPixelToMercator(gx, gy);
                double col = (mx - t[0]) / t[1], row = (my - t[2]) / t[3];
                byte r = rgba[(j * 256 + i) * 4], g = rgba[(j * 256 + i) * 4 + 1];
                bool inCloud = row > 1700 + Margin && row < 2000 - Margin && col > 1500 + Margin && col < 1900 - Margin;
                bool nearCloud = row > 1700 - Margin && row < 2000 + Margin && col > 1500 - Margin && col < 1900 + Margin;
                bool low = row > 300 + Margin && row < 600 - Margin;
                bool nearLow = row > 300 - Margin && row < 600 + Margin;
                if (inCloud)
                {
                    Assert.Equal((byte)0, Cover(g), $"texel ({i},{j}) under cloud has coverage");
                    checkedCloud++;
                    continue;
                }
                if (nearCloud || nearLow && !low) continue;
                Assert.Equal((byte)63, Cover(g), $"texel ({i},{j}) col {col:F1} row {row:F1}");
                if (low) { Assert.Equal((byte)76, r, $"2 m texel ({i},{j})"); checkedLow++; }        // 0.6 x ramp(2, 1, 3) = 0.3 = 76.5/255, to even
                else if (col < 1280 - Margin) { Assert.Equal((byte)255, r, $"forest texel ({i},{j})"); checkedTree++; }
                else if (col > 1280 + Margin) { Assert.Equal((byte)0, r, $"bare texel ({i},{j})"); checkedBare++; }
            }
        Assert.True(checkedTree > 10000 && checkedBare > 10000 && checkedLow > 2000 && checkedCloud > 100,
            $"tree {checkedTree} bare {checkedBare} low {checkedLow} cloud {checkedCloud}");

        // Without the cloud mask the cloud box is covered.
        var noMask = Bake(Layer(site, "synth", mask: false), key);
        int covered = 0;
        for (int p = 1; p < noMask.Length; p += 4) if (Cover(noMask[p]) == 63) covered++;
        Assert.Equal(256 * 256, covered);
    }

    /// <summary>C# against the numpy twin (exact lat/lon per sample) on the real crops at both pads.</summary>
    [Test]
    public static void RealCropsMatchTheTwin()
    {
        foreach (string name in new[] { "lc39a", "slc4e" })
        {
            var site = Meta.GetProperty("sites").GetProperty(name);
            var key = Key(site);
            var rgba = Bake(Layer(site, name), key);
            byte[] reference;
            using (var z = new ZLibStream(File.OpenRead(Path.Combine(Dir, $"ref_{name}.bin")), CompressionMode.Decompress))
            {
                reference = new byte[256 * 256 * 2];
                z.ReadExactly(reference);
            }
            double sumR = 0, sumG = 0;
            int bigR = 0, bigG = 0;
            for (int t = 0; t < 256 * 256; t++)
            {
                int dr = Math.Abs(rgba[t * 4] - reference[t * 2]), dg = (int)Math.Abs(Cover(rgba[t * 4 + 1]) * 255 / 63.0 - reference[t * 2 + 1]);
                sumR += dr; sumG += dg;
                if (dr > 16) bigR++;
                if (dg > 16) bigG++;
            }
            double n = 256 * 256;
            Console.WriteLine($"  {name} {key}: mean |dR| {sumR / n:F3}/255, |dG| {sumG / n:F3}/255, texels off by > 16: R {bigR}, G {bigG}");
            Assert.AtMost(1.0, sumR / n, $"{name} mean |dR|");
            Assert.AtMost(0.5, sumG / n, $"{name} mean |dG|");
            Assert.AtMost(0.01 * n, bigR, $"{name} R outliers");

            // The pad itself is bare concrete: no trees in the texel under the pad's coordinates.
            var uv = site.GetProperty("padUv").EnumerateArray().Select(e => e.GetDouble()).ToArray();
            int pi = (int)Math.Floor((uv[0] * key.PagesPerEdge - key.X) * PageLayout.PayloadSize) + PageLayout.Gutter;
            int pj = (int)Math.Floor((uv[1] * key.PagesPerEdge - key.Y) * PageLayout.PayloadSize) + PageLayout.Gutter;
            Assert.Equal((byte)63, Cover(rgba[(pj * 256 + pi) * 4 + 1]), $"{name} pad coverage");
            Assert.AtMost(10, rgba[(pj * 256 + pi) * 4], $"{name} pad density");
        }
    }

    [Test]
    public static void NoTileIsBareGroundWithoutFetching()
    {
        var site = Meta.GetProperty("sites").GetProperty("lc39a");
        var layer = new VegetationLayer(CanopyTileIndex.Of([]), (_, _) => throw new AssertionException("no file should be asked for"));
        var rgba = Bake(layer, Key(site), _ => throw new AssertionException("nothing should be opened"));
        for (int p = 0; p < rgba.Length; p += 4)
            if (rgba[p] != 0 || rgba[p + 1] != 252 || rgba[p + 3] != 255) Assert.Fail($"texel {p / 4}: {rgba[p]},{rgba[p + 1]}");
        var page = layer.BakeAsync(Key(site), new LayerTestContext(_ => throw new AssertionException("no open")), CancellationToken.None).GetAwaiter().GetResult();
        Assert.True(page is { IsConstant: true }, "a sea page is one constant blob");
    }

    [Test]
    public static void MissingFileIsNoData()
    {
        var site = Meta.GetProperty("sites").GetProperty("lc39a");
        var layer = new VegetationLayer(CanopyTileIndex.Of([Tile(site)]), (_, _) => (Path.Combine(Dir, "absent.gtif"), null));
        Assert.True(layer.BakeRgbaAsync(Key(site), Open).GetAwaiter().GetResult() == null, "a listed tile that is missing gives no coverage");
        // A transient failure propagates, so the scheduler retries.
        Assert.Throws<SourceUnavailableException>(() => layer.BakeRgbaAsync(Key(site), p => throw new SourceUnavailableException(p, false, "down")).GetAwaiter().GetResult());
    }

    [Test]
    public static void LayerCoversOnlyItsLevel()
    {
        var layer = new VegetationLayer();
        Assert.Equal(VegetationLayer.Level, layer.MinLevel);
        Assert.Equal(VegetationLayer.Level, layer.MaxLevel);
        var key = Key(Meta.GetProperty("sites").GetProperty("slc4e"));
        Assert.True(layer.MayCover(key));
        Assert.False(layer.MayCover(key.Parent));
        Assert.False(layer.MayCover(PageKey.FromDirection(new Vec3d(0, 0, 1), VegetationLayer.Level)), "the pole is outside Web Mercator");
        Assert.Equal("vegetation", layer.CacheGroup);
    }

    /// <summary>Open ground from the real land cover round LC-39A: every texel against the map read directly.</summary>
    [Test]
    public static void LandCoverSaysWhereScrubMayGrow()
    {
        var site = Meta.GetProperty("sites").GetProperty("lc39a");
        var key = Key(site);
        string file = Path.Combine(Dir, "ground_lc39a.gtif");
        var layer = new VegetationLayer(CanopyTileIndex.Of([Tile(site)]), (_, _) => (Path.Combine(Dir, "chm_lc39a.gtif"), null),
            (la, lo) => la == 27 && lo == -81 ? file : throw new AssertionException($"asked for the tile at {la}, {lo}"));
        var rgba = Bake(layer, key);
        using var src = new LocalFileRangeSource(file);
        var map = CogFile.OpenAsync(src).GetAwaiter().GetResult();
        var t = map.FullResolution.Transform!.Value;
        var all = map.ReadWindowAsync(0, 0, 0, map.FullResolution.Width, map.FullResolution.Height).GetAwaiter().GetResult();
        var seen = new int[4];
        int off = 0, edge = 0;
        for (int j = 0; j < PageLayout.PageSize; j++)
            for (int i = 0; i < PageLayout.PageSize; i++)
            {
                double n = key.PagesPerEdge;
                var (lat, lon) = CubeMap.DirectionToLatLon(CubeMap.FaceUvToCubePoint(key.Face,
                    (key.X + (i + 0.5 - PageLayout.Gutter) / PageLayout.PayloadSize) / n, (key.Y + (j + 0.5 - PageLayout.Gutter) / PageLayout.PayloadSize) / n));
                int col = (int)Math.Floor((lon - t.C) / t.A), row = (int)Math.Floor((lat - t.F) / t.E);
                int kind = rgba[(j * 256 + i) * 4 + 1] & 3;
                seen[kind]++;
                int there = CanopyGround.KindOf((int)all.Data[row * map.FullResolution.Width + col]);
                if (kind != there) { if (kind == 0) edge++; else off++; }
            }
        Console.WriteLine($"  LC-39A: nothing {seen[0]}, scrub {seen[1]}, mangrove {seen[2]}, {edge} texels of scrub left bare beside sand, road or water, {off} wrong");
        Assert.True(seen[0] > 1000 && seen[1] > 1000 && edge is > 100 and < 4000, "water and concrete, marsh, and margins");
        Assert.AtMost(100, off, "scrub where the map has none");
    }

    [Test]
    public static void WindowComposesCachedPayloads()
    {
        string root = Path.Combine(Path.GetTempPath(), "es-veg-" + Guid.NewGuid().ToString("N"));
        try
        {
            var site = Meta.GetProperty("sites").GetProperty("lc39a");
            var key = Key(site);
            var cache = new PageCache(root, 1L << 30);
            var layer = Layer(site, "synth");
            var page = layer.BakeAsync(key, new LayerTestContext(Open), CancellationToken.None).GetAwaiter().GetResult()!;
            cache.Put(layer.Name, key, layer.BakeVersion, page.Blob, page.IsConstant);

            double u = (key.X + 0.3) / key.PagesPerEdge, v = (key.Y + 0.6) / key.PagesPerEdge;
            var plan = VegetationWindow.Plan(key.Face, u, v, 4);
            Assert.True(plan.Contains(key));
            Assert.Equal(4, plan.Pages);
            var (mask, present) = VegetationWindow.Compose(cache, plan);
            Assert.Equal(1, present.Count);
            Assert.Equal(plan.PageX0 * 240, mask.X0);
            Assert.Equal(4 * 240, mask.Width);
            int ox = (key.X - plan.PageX0) * 240, oy = (key.Y - plan.PageY0) * 240;
            for (int j = 0; j < 240; j += 7)
                for (int i = 0; i < 240; i += 5)
                {
                    int s = ((j + 8) * 256 + i + 8) * 4;
                    var (r, g) = mask.Texel(ox + i, oy + j);
                    Assert.Equal(page.Rgba[s], (byte)Math.Round(r * 255));
                    Assert.Equal(page.Rgba[s + 1], (byte)Math.Round(g * 255));
                }
            // Another page of the window was never baked: coverage 0, so stock clutter there.
            int ex = ox == 0 ? 240 : 0;
            Assert.Equal(0f, mask.Texel(ex + 10, oy + 10).G);
            // Unless it is still on its way: then nothing grows there, and what was baked stays as it is.
            var (waiting, same) = VegetationWindow.Compose(cache, plan, bare: k => k.Y == key.Y);
            Assert.Equal(1, same.Count);
            Assert.Equal((0f, 252 / 255f), waiting.Texel(ex + 10, oy + 10)); // all covered, and no scrub either
            Assert.Equal(mask.Texel(ox + 20, oy + 10), waiting.Texel(ox + 20, oy + 10));
            Assert.Equal(0f, waiting.Texel(ex + 10, oy == 0 ? 240 : 0).G);

            // Through the shader replay with a vegetation region: forest keeps the stock trees, bare ground loses them.
            var region = new ClutterRegion(mask.Face, mask.Level, mask.X0, mask.Y0, mask.Width, mask.Height, 0, 50, layer.Name, 1f, Vegetation: true);
            var tree = ClutterPolicy.Unpack(new ClutterPolicy(0.62f, 0.95f, 0.30f, true, 1f).Pack());
            var grass = ClutterPolicy.Unpack(new ClutterPolicy(0.15f, 0.45f, 1f, true, -1f).Pack());
            int forestKeep = 0, bareKeep = 0, grassStock = 0, nForest = 0, nBare = 0;
            for (int j = 20; j < 220; j += 9)
                for (int i = 20; i < 220; i += 9)
                {
                    var (r, g) = mask.Texel(ox + i, oy + j);
                    if (g < 0.98f) continue;
                    double tu = (mask.X0 + ox + i + 0.5) / (240.0 * (1 << mask.Level)), tv = (mask.Y0 + oy + j + 0.5) / (240.0 * (1 << mask.Level));
                    var d = CubeMap.FaceUvToDirection(mask.Face, tu, tv);
                    float kt = ClutterReplay.Keep([region], [mask], (float)d.X, (float)d.Y, (float)d.Z, tree);
                    float kg = ClutterReplay.Keep([region], [mask], (float)d.X, (float)d.Y, (float)d.Z, grass);
                    if (kg > 0.999f) grassStock++;
                    if (r > 0.99f) { nForest++; if (kt > 0.99f) forestKeep++; }
                    if (r < 0.01f) { nBare++; if (kt < 0.01f) bareKeep++; }
                }
            Assert.True(nForest > 50 && nBare > 50, $"forest {nForest} bare {nBare}");
            Assert.True(forestKeep > 0.9 * nForest, $"forest keeps the stock trees under the canopy cap 1 ({forestKeep}/{nForest})");
            Assert.True(bareKeep > 0.9 * nBare, $"bare ground loses them ({bareKeep}/{nBare})");
            Assert.True(grassStock > 0, "grass skips the canopy map: stock");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    [Test]
    public static void WindowPlanStaysOnTheFace()
    {
        var p = VegetationWindow.Plan(2, 0.0001, 0.9999, 14);
        Assert.Equal(0, p.PageX0);
        Assert.Equal((1 << VegetationLayer.Level) - 14, p.PageY0);
        var q = VegetationWindow.Plan(2, 0.5, 0.5, 14);
        Assert.Equal(4096 - 7, q.PageX0);
        Assert.Equal(0, q.Distance(q));
        Assert.Equal(int.MaxValue, q.Distance(q with { Face = 3 }));
        Assert.Equal(196, q.Keys().Count());
    }
}
