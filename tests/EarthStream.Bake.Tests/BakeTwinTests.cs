using System.Diagnostics;
using System.Text.Json;
using EarthStream.Bake.Baking;
using EarthStream.Bake.Geo;
using EarthStream.Bake.Net;
using EarthStream.Core;
using EarthStream.Core.Packs;

namespace EarthStream.Bake.Tests;

/// <summary>
/// The C# page bake against its Python twin (tools/baker/esbaker/twin.py) on the same pages and the same files.
/// <para>Fixtures/bake/ holds sparse copies of the live WorldCover and 120 m mosaic files (only the tiles the pages read)
/// and the twin's pages, made by Fixtures/bake/make_bake_fixtures.py. The live URLs map to those files, so no test here
/// touches the network except <see cref="BakeLiveWorldCoverStarbase"/>, which runs only with ES_LIVE=1.</para>
/// <para>ES_BAKE_DUMP=&lt;dir&gt; writes each C# page as &lt;name&gt;.cs.espg there, for previews (tools/baker/twin_page.py compare).</para>
/// </summary>
public static class BakeTwinTests
{
    private static string Dir => Path.Combine(AppContext.BaseDirectory, "Fixtures", "bake");

    /// <summary>Agreement limits, in 8-bit steps: float order and float32 pow/tanh differ slightly; anything systematic is far beyond these.</summary>
    private const int MaxChannelDiff = 3;
    private const double MaxFractionOver2 = 0.002;

    [Test]
    public static void BakeFixturePagesMatchPythonTwin()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Dir, "bake_fixtures.json")));
        var map = doc.RootElement.GetProperty("files").EnumerateObject().ToDictionary(p => p.Name, p => Path.Combine(Dir, p.Value.GetString()!));
        using var baker = new PageBaker(url => map.TryGetValue(url, out var path)
            ? new LocalFileRangeSource(path)
            : throw new SourceUnavailableException(url, true, "no fixture (as a 404)"));
        int pages = 0;
        foreach (var page in doc.RootElement.GetProperty("pages").EnumerateArray())
        {
            string source = page.GetProperty("source").GetString()!;
            if (source == "cog") continue;
            IImagerySource src = source == "worldcover" ? new WorldCoverSource() : new Sentinel2MosaicSource();
            var key = new PageKey(page.GetProperty("face").GetInt32(), page.GetProperty("level").GetInt32(), page.GetProperty("x").GetInt32(), page.GetProperty("y").GetInt32());
            var sw = Stopwatch.StartNew();
            var res = baker.BakeAsync(key, src).GetAwaiter().GetResult();
            CheckAgainstTwin(page, res, sw.ElapsedMilliseconds);
            pages++;
        }
        Assert.Equal(5, pages);
    }

    /// <summary>A 0.25 m NOAA aerial page at OLM-A from the local file (EPSG:6343, datum shift at 2023.0). Skipped without the file.</summary>
    [Test]
    public static void BakeNoaaPageMatchesPythonTwin()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Dir, "bake_fixtures.json")));
        var page = doc.RootElement.GetProperty("pages").EnumerateArray().FirstOrDefault(p => p.GetProperty("source").GetString() == "cog");
        if (page.ValueKind == JsonValueKind.Undefined) { Console.WriteLine("      no NOAA reference page in the fixtures: skipped"); return; }
        string path = page.GetProperty("path").GetString()!;
        if (!File.Exists(path)) { Console.WriteLine($"      {path} absent: skipped"); return; }
        var info = new SourceInfo("noaa14632", 11, 18, 100, "NOAA OCM / NGS 2022-23 Brownsville TX (14632)", "CC0");
        var raster = new RasterRequest("noaa_14632", [path], [0, 1, 2], SampleEncoding.Srgb8)
        {
            Epsg = 6343, Shift = DatumShift.Itrf2014ToNad83_2011, Epoch = 2023.0,
        };
        using var baker = new PageBaker(p => new LocalFileRangeSource(p));
        var key = new PageKey(page.GetProperty("face").GetInt32(), page.GetProperty("level").GetInt32(), page.GetProperty("x").GetInt32(), page.GetProperty("y").GetInt32());
        var sw = Stopwatch.StartNew();
        var res = baker.BakeAsync(key, new SingleCogSource(info, raster)).GetAwaiter().GetResult();
        CheckAgainstTwin(page, res, sw.ElapsedMilliseconds);
    }

    /// <summary>
    /// ES_LIVE=1 only: one L10 WorldCover page near Starbase from the real bucket through <see cref="RangeFetcher"/> (fresh
    /// cache), then the same page from the fixtures: they must be identical.
    /// </summary>
    [Test]
    public static void BakeLiveWorldCoverStarbase()
    {
        if (Environment.GetEnvironmentVariable("ES_LIVE") != "1") { Console.WriteLine("      ES_LIVE is not 1: skipped"); return; }
        string root = Path.Combine(Path.GetTempPath(), $"es-bake-live-{Guid.NewGuid():N}");
        try
        {
            var key = new PageKey(3, 10, 448, 261);
            long bytes = 0, reads = 0;
            PageBakeResult live;
            var sw = Stopwatch.StartNew();
            using (var fetcher = new RangeFetcher(new RangeFetcherOptions { CacheRoot = root }))
            using (var baker = new PageBaker(url => new CountingRangeSource(fetcher.Open(url), n => { Interlocked.Add(ref bytes, n); Interlocked.Increment(ref reads); })))
            {
                live = baker.BakeAsync(key, new WorldCoverSource()).GetAwaiter().GetResult();
                Console.WriteLine($"      live {key}: {sw.ElapsedMilliseconds} ms, {reads} reads, {bytes / 1e6:F2} MB, {fetcher.UpstreamRequests} upstream requests; " +
                    string.Join("; ", live.Rasters.Select(r => $"{Path.GetFileName(r.Name)} missing={r.Missing} level={r.Plan?.Level} sub={r.Plan?.Sub}")));
            }
            Assert.True(live.HasData);
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Dir, "bake_fixtures.json")));
            var map = doc.RootElement.GetProperty("files").EnumerateObject().ToDictionary(p => p.Name, p => Path.Combine(Dir, p.Value.GetString()!));
            using var fb = new PageBaker(url => map.TryGetValue(url, out var path) ? new LocalFileRangeSource(path) : throw new SourceUnavailableException(url, true, "404"));
            var fixtureRes = fb.BakeAsync(key, new WorldCoverSource()).GetAwaiter().GetResult();
            Assert.True(live.Rgba!.AsSpan().SequenceEqual(fixtureRes.Rgba), "live and fixture bakes differ");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private static void CheckAgainstTwin(JsonElement page, PageBakeResult res, long ms)
    {
        string name = page.GetProperty("name").GetString()!;
        Assert.True(res.HasData, $"{name}: C# page empty");
        var want = new byte[PageLayout.PageBytes];
        PackFormat.DecodeBlob(File.ReadAllBytes(Path.Combine(Dir, page.GetProperty("ref").GetString()!)), page.GetProperty("constant").GetBoolean(), want);

        // The blob is the page.
        var round = new byte[PageLayout.PageBytes];
        PackFormat.DecodeBlob(res.Blob, res.IsConstant, round);
        Assert.True(round.AsSpan().SequenceEqual(res.Rgba), $"{name}: blob does not decode to the page");

        // Same rasters, levels, filters and windows as the twin.
        var plans = page.GetProperty("plans").EnumerateArray().ToList();
        Assert.Equal(plans.Count, res.Rasters.Count, $"{name} raster count");
        for (int i = 0; i < plans.Count; i++)
        {
            var pj = plans[i];
            var got = res.Rasters[i];
            Assert.Equal(pj.GetProperty("raster").GetString(), got.Name, $"{name} raster {i}");
            if (!pj.TryGetProperty("level", out var lv)) { Assert.Equal(null, got.Plan, $"{name} {got.Name} plan"); continue; }
            var p = got.Plan ?? throw new AssertionException($"{name} {got.Name}: no C# plan");
            string kernel = p.Kernel == FilterKernel.CatmullRom ? "cubic" : "linear";
            Assert.Equal((lv.GetInt32(), pj.GetProperty("sub").GetInt32(), pj.GetProperty("mip").GetInt32(), pj.GetProperty("kernel").GetString()),
                (p.Level, p.Sub, p.Mip, kernel), $"{name} {got.Name} filter");
            Assert.Equal((pj.GetProperty("c_lo").GetInt32(), pj.GetProperty("c_hi").GetInt32(), pj.GetProperty("r_lo").GetInt32(), pj.GetProperty("r_hi").GetInt32()),
                (p.ColLo, p.ColHi, p.RowLo, p.RowHi), $"{name} {got.Name} window");
            Assert.Near(pj.GetProperty("footprint").GetDouble(), p.Footprint, 1e-6, $"{name} footprint");
        }

        var s = Compare(res.Rgba!, want);
        Console.WriteLine($"      {name} {res.Key}: {ms} ms; |C# - Python| max R {s.Max[0]} G {s.Max[1]} B {s.Max[2]} A {s.Max[3]}, " +
            $"mean {s.Mean[0]:F4} {s.Mean[1]:F4} {s.Mean[2]:F4} {s.Mean[3]:F4}; texels > 2: {s.FracOver2:P3}; alpha > 0: {s.Covered:P1}");
        string? dump = Environment.GetEnvironmentVariable("ES_BAKE_DUMP");
        if (!string.IsNullOrEmpty(dump))
        {
            Directory.CreateDirectory(dump);
            File.WriteAllBytes(Path.Combine(dump, $"{name}.cs.espg"), PackFormat.EncodeRgba(res.Rgba));
        }
        for (int c = 0; c < 4; c++) Assert.AtMost(MaxChannelDiff, s.Max[c], $"{name} channel {c} max diff");
        Assert.AtMost(MaxFractionOver2, s.FracOver2, $"{name} fraction of texels differing by more than 2");
    }

    internal sealed record DiffStats(int[] Max, double[] Mean, double FracOver2, double Covered);

    internal static DiffStats Compare(byte[] a, byte[] b)
    {
        var max = new int[4];
        var sum = new double[4];
        int over = 0, covered = 0, n = a.Length / 4;
        for (int t = 0; t < n; t++)
        {
            bool big = false;
            for (int c = 0; c < 4; c++)
            {
                int d = Math.Abs(a[t * 4 + c] - b[t * 4 + c]);
                max[c] = Math.Max(max[c], d);
                sum[c] += d;
                big |= d > 2;
            }
            if (big) over++;
            if (a[t * 4 + 3] > 0) covered++;
        }
        return new DiffStats(max, sum.Select(x => x / n).ToArray(), (double)over / n, (double)covered / n);
    }

    /// <summary>Counts bytes returned by an inner source (the live test's transfer).</summary>
    internal sealed class CountingRangeSource(IRangeSource inner, Action<int> onRead) : IRangeSource
    {
        public string Id => inner.Id;
        public long? Length => inner.Length;

        public async ValueTask<ReadOnlyMemory<byte>> ReadAsync(long offset, int length, CancellationToken ct = default)
        {
            var m = await inner.ReadAsync(offset, length, ct).ConfigureAwait(false);
            onRead(m.Length);
            return m;
        }
    }
}
