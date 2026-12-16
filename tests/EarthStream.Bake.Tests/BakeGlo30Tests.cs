using System.Diagnostics;
using System.Text.Json;
using EarthStream.Bake.Heights;
using EarthStream.Bake.Layers;
using EarthStream.Core;
using EarthStream.Core.Heights;
using EarthStream.Core.Packs;

namespace EarthStream.Bake.Tests;

/// <summary>
/// Elevation on demand (section 10.8): the GLO-30 height page bake against an independent numpy reference on the same
/// sparse fixtures (Fixtures/heights/make_glo30_fixtures.py), and the texel rules. No network: the live tile URLs map to
/// the fixtures, any other tile is a 404 (all sea).
/// </summary>
public static class BakeGlo30Tests
{
    private static string Dir => Path.Combine(AppContext.BaseDirectory, "Fixtures", "heights");

    [Test]
    public static void Glo30PagesMatchPythonReference()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Dir, "glo30_fixtures.json")));
        var map = doc.RootElement.GetProperty("files").EnumerateObject().ToDictionary(p => p.Name, p => Path.Combine(Dir, p.Value.GetString()!));
        var ctx = new LayerTestContext(url => map.TryGetValue(url, out var path)
            ? new LocalFileRangeSource(path)
            : throw new SourceUnavailableException(url, true, "no fixture (as a 404)"));
        var layer = new Glo30Layer(new FullCoverageRule()) { BareEarth = false };
        int pages = 0;
        foreach (var page in doc.RootElement.GetProperty("pages").EnumerateArray())
        {
            string name = page.GetProperty("name").GetString()!;
            var key = new PageKey(page.GetProperty("face").GetInt32(), page.GetProperty("level").GetInt32(), page.GetProperty("x").GetInt32(), page.GetProperty("y").GetInt32());
            var sw = Stopwatch.StartNew();
            var baked = layer.BakeAsync(key, ctx, CancellationToken.None).GetAwaiter().GetResult();
            long ms = sw.ElapsedMilliseconds;
            Assert.True(baked != null, $"{name}: baked a page");
            var want = new byte[PageLayout.PageBytes];
            PackFormat.DecodeBlob(File.ReadAllBytes(Path.Combine(Dir, page.GetProperty("ref").GetString()!)), page.GetProperty("constant").GetBoolean(), want);
            var round = new byte[PageLayout.PageBytes];
            PackFormat.DecodeBlob(baked!.Blob, baked.IsConstant, round);
            Assert.True(round.AsSpan().SequenceEqual(baked.Rgba), $"{name}: the blob decodes to the page");

            int n = PageLayout.PageSize * PageLayout.PageSize, covOff = 0, heightOff = 0, worstCov = 0;
            long worstHeight = 0;
            for (int t = 0; t < n; t++)
            {
                uint a = HeightCodec.Read(round.AsSpan(t * 4, 4)), b = HeightCodec.Read(want.AsSpan(t * 4, 4));
                int dc = Math.Abs(HeightCodec.CoverageCode(a) - HeightCodec.CoverageCode(b));
                long dh = Math.Abs((long)(a & HeightCodec.HeightMask) - (b & HeightCodec.HeightMask));
                worstCov = Math.Max(worstCov, dc);
                if (dc > 1) covOff++;
                if (HeightCodec.CoverageCode(b) == 0 && HeightCodec.CoverageCode(a) == 0) continue;
                worstHeight = Math.Max(worstHeight, dh);
                if (dh > 1) heightOff++;
            }
            Console.WriteLine($"      {name} {key}: {ms} ms, worst coverage step {worstCov}, worst height step {worstHeight} ({worstHeight * HeightCodec.StepM:F3} m), "
                              + $"{heightOff} texels over 1 step");
            Assert.True(covOff == 0, $"{name}: coverage within 1 step of the reference everywhere ({covOff} texels off)");
            // float32 sums in another order flip a code now and then; a land/water flip at lambda = 0.5 would be far bigger.
            Assert.True(heightOff <= n / 1000, $"{name}: height within 1 step (5 mm) of the reference on all but 0.1 % of texels ({heightOff} off)");
            Assert.True(worstHeight <= 20, $"{name}: no texel off by more than 10 cm (worst {worstHeight} steps)");
            pages++;
        }
        Assert.Equal(7, pages);
    }

    [Test]
    public static void Glo30TileNamesAndUrls()
    {
        Assert.Equal("Copernicus_DSM_COG_10_N25_00_W098_00_DEM", Glo30PageBaker.TileName(25, -98));
        Assert.Equal("Copernicus_DSM_COG_10_S01_00_E000_00_DEM", Glo30PageBaker.TileName(-1, 0));
        Assert.Equal("Copernicus_DSM_COG_10_N00_00_W180_00_DEM", Glo30PageBaker.TileName(0, 180));
        Assert.Equal("https://copernicus-dem-30m.s3.amazonaws.com/Copernicus_DSM_COG_10_N61_00_E008_00_DEM/Copernicus_DSM_COG_10_N61_00_E008_00_DEM.tif",
            Glo30PageBaker.TileUrl(61, 8));
        // OLM-A's L11 page straddles 26 N: both Starbase tiles, nothing else.
        var olma = PageKey.FromDirection(CubeMap.LatLonToDirection(25.9967, -97.1544), 11);
        var tiles = Glo30PageBaker.TilesFor(olma);
        Assert.True(tiles.Count == 2 && tiles.Contains((25, -98)) && tiles.Contains((26, -98)), $"OLM-A L11 tiles: {string.Join(", ", tiles)}");
    }

    [Test]
    public static void Glo30TexelRules()
    {
        int n = PageLayout.PageSize * PageLayout.PageSize;
        var acc = new float[n * 3];
        void Set(int t, float hl, float l, float d) { acc[t * 3] = hl; acc[t * 3 + 1] = l; acc[t * 3 + 2] = d; }
        Set(0, 12.5f, 1f, 1f);          // land: its height
        Set(1, 0.05f, 1f, 1f);          // low land: lifted to 0.15 m
        Set(2, -4f, 1f, 1f);            // land below sea level (a polder): lifted too
        Set(3, 0.4f, 0.4f, 1f);         // mostly sea: water at -0.3 m
        Set(4, 3f, 0.5f, 0.5f);         // half the texel has no data (absent tile), the rest land: land, coverage 0.5
        Set(5, 0f, 0f, 0f);             // no data at all: coverage 0
        var factor = Enumerable.Repeat(1f, n).ToArray();
        factor[0] = 0.25f;
        var rgba = Glo30PageBaker.Encode(acc, factor)!;
        uint Code(int t) => HeightCodec.Read(rgba.AsSpan(t * 4, 4));
        Assert.Equal(HeightCodec.Encode(12.5, 0.25), Code(0));
        Assert.Equal(HeightCodec.Encode(0.15f, 1), Code(1));
        Assert.Equal(HeightCodec.Encode(0.15f, 1), Code(2));
        Assert.Equal(HeightCodec.Encode(-0.3f, 1), Code(3));
        Assert.Equal(HeightCodec.Encode(6.0, 0.5), Code(4));
        Assert.Equal(0, HeightCodec.CoverageCode(Code(5)));
        Assert.True(Glo30PageBaker.Encode(new float[n * 3], null) == null, "a page with no data anywhere is no page");
    }

    [Test]
    public static void Glo30OpenSeaReadsNoTile()
    {
        // The coverage rule says open sea everywhere: no GLO-30 file is opened and the page has no data (a marker).
        var layer = new Glo30Layer(new NoCoverage()) { BareEarth = false };
        var ctx = new LayerTestContext(url => throw new InvalidOperationException($"opened {url}"));
        var page = layer.BakeAsync(new PageKey(3, 9, 224, 130), ctx, CancellationToken.None).GetAwaiter().GetResult();
        Assert.True(page == null, "no page over open sea");
        Assert.True(!layer.MayCover(new PageKey(3, 12, 0, 0)) && !layer.MayCover(new PageKey(3, 4, 0, 0)) && layer.MayCover(new PageKey(3, 11, 0, 0)),
            "levels L5..L11 only");
        Assert.True(layer.Attribution.Contains("Copernicus") && layer.CacheGroup == "elevation" && layer.Priority < 100, "attribution, group, under Starbase");
    }

    /// <summary>A coarse page by a pole lies over too many tiles: no page, rather than "no tile, so sea" (which would drown Greenland's north).</summary>
    [Test]
    public static void Glo30PageOverTooManyTilesIsNoPage()
    {
        var key = PageKey.FromDirection(CubeMap.LatLonToDirection(84.5, -40), 5);
        Assert.True(Glo30PageBaker.TilesFor(key).Count > Glo30PageBaker.MaxTilesPerPage && WaterRule.Reaches(Baking.PageFootprint.LatLonBounds(key)), $"{key} is such a page");
        var ctx = new LayerTestContext(url => throw new InvalidOperationException($"opened {url}"));
        Assert.True(new Glo30Layer().BakeAsync(key, ctx, CancellationToken.None).GetAwaiter().GetResult() == null, "no page");
    }

    private sealed class NoCoverage : IHeightCoverageRule
    {
        public int Version => 0;
        public Task<float[]?> PageFactorAsync(PageKey key, Func<string, IRangeSource> open, CancellationToken ct) => Task.FromResult<float[]?>(null);
    }
}
