using System.Diagnostics;
using System.Text.Json;
using EarthStream.Bake.Layers;
using EarthStream.Core;
using EarthStream.Core.Packs;

namespace EarthStream.Bake.Tests;

/// <summary>
/// Opt-in tests that touch the network (section 10.7b). Skipped unless their variable is set:
/// <list type="bullet">
/// <item>ES_RECORD=1: <see cref="LayerRecordFixtures"/> bakes the scenarios of the offline tests live and writes the bytes
/// they read (Fixtures/layers/*.esrec) and the Sentinel-2 L11 pages the ladder reads (*.espg) into the source tree.</item>
/// <item>ES_PREVIEW=1: <see cref="LayerPreviews"/> bakes the preview areas and writes raw pages under
/// D:\KSAData\previews\bake10_7b\raw for tools/baker/layer_previews.py to stitch.</item>
/// </list>
/// Both use one persistent fetcher cache (ES_CACHE, default D:\KSAData\cache\bake10_7b), so a rerun costs no network.
/// </summary>
public static class LayerLiveTests
{
    /// <summary>OLM-A at Starbase (the Python layers' reference point).</summary>
    public const double OlmLat = 25.99670, OlmLon = -97.15730;

    internal static PageKey PageAt(int level, double lat, double lon)
    {
        int face = CubeMap.DirectionToFaceUv(CubeMap.LatLonToDirection(lat, lon), out double u, out double v);
        int n = 1 << level;
        return new PageKey(face, level, Math.Clamp((int)Math.Floor(u * n), 0, n - 1), Math.Clamp((int)Math.Floor(v * n), 0, n - 1));
    }

    /// <summary>The scenario pages of the offline tests (keep in step with AerialTests / LadderTests / WaterTests).</summary>
    internal static class Scenario
    {
        public static PageKey Olm16 => PageAt(16, OlmLat, OlmLon);
        public static PageKey Olm16East => new(Olm16.Face, 16, Olm16.X + 1, Olm16.Y);
        /// <summary>The other child of <see cref="Olm15"/>.</summary>
        public static PageKey Olm16Sibling => new(Olm16.Face, 16, Olm16.X ^ 1, Olm16.Y);
        /// <summary>South-east of OLM-A, outside the Pad B override (where the Python NOAA page is whole).</summary>
        public static PageKey Align16 => new(Olm16.Face, 16, Olm16.X + 1, Olm16.Y + 1);
        public static PageKey Olm15 => Olm16.Parent;
        public static PageKey Olm14 => PageAt(14, OlmLat, OlmLon);
        public static PageKey Olm12 => PageAt(12, OlmLat, OlmLon);
        /// <summary>The coast south-east of Starbase across the missing WorldCover tile N25W097 (the straight -97.0 edge of review 10.4).</summary>
        public static PageKey Coast10 => new(3, 10, 448, 261);
        public static PageKey Coast9 => Coast10.Parent;
    }

    internal static AerialCatalogue NoaaOnly(bool overrides) =>
        new([AerialCatalogueData.Noaa14632], overrides ? AerialCatalogueData.Overrides : []);

    [Test]
    public static void LayerRecordFixtures()
    {
        if (Environment.GetEnvironmentVariable("ES_RECORD") != "1") { Console.WriteLine("      ES_RECORD is not 1: skipped"); return; }
        string outDir = Path.Combine(LayerHarness.RepoRoot(), "tests", "EarthStream.Bake.Tests", "Fixtures", "layers");
        using var fetcher = LayerLive.Fetcher();
        // Sentinel-2 L11 pages under the ladder window of the scenario pages (saved as pages, not as source bytes).
        var s2ctx = new LayerTestContext(fetcher.Open);
        var s2 = new Sentinel2Layer();
        var l11 = new HashSet<PageKey>();
        foreach (var k in new[] { Scenario.Olm16, Scenario.Olm16East, Scenario.Olm16Sibling, Scenario.Align16, Scenario.Olm15, Scenario.Olm14 })
        {
            var (i0, j0, w, h) = LadderGrid.WindowFor(k, LadderField.Margin);
            foreach (var pk in new LadderGrid(k.Face, i0, j0, w, h).Pages()) l11.Add(pk);
        }
        foreach (var pk in l11)
        {
            var page = s2.BakeAsync(pk, s2ctx, default).GetAwaiter().GetResult();
            if (page != null) File.WriteAllBytes(Path.Combine(outDir, $"ondemand_s2_f{pk.Face}_L{pk.Level}_{pk.X}_{pk.Y}.espg"), page.Blob);
        }
        // The water rule's reads (land cover map tiles and RGBNIR tile probes) for the scenario pages.
        var rec = new RangeRecorder();
        var water = new WaterRule();
        foreach (var k in new[] { Scenario.Olm16, Scenario.Olm16East, Scenario.Olm16Sibling, Scenario.Align16, Scenario.Olm15, Scenario.Olm14, Scenario.Olm12, Scenario.Coast10, Scenario.Coast9 })
            water.PageFactorAsync(k, u => rec.Wrap(u, fetcher.Open), default).GetAwaiter().GetResult();
        rec.Save(Path.Combine(outDir, "water_starbase.esrec"));
        // The Python NOAA page for the alignment test.
        var ak = Scenario.Align16;
        var py = PythonNoaaPage(ak);
        if (py != null) File.WriteAllBytes(Path.Combine(outDir, $"py_noaa2022_f{ak.Face}_L16_{ak.X}_{ak.Y}.espg"), PackFormat.EncodeRgba(py));
        Console.WriteLine($"      {l11.Count} Sentinel-2 L11 pages; water recorded {rec.Bytes / 1e6:F2} MB; fetcher upstream requests {fetcher.UpstreamRequests}");
        // The NOAA crop (noaa14632_684000e_2877000n_crop.gtif) is made from the local tile by tools/baker/layer_fixtures.py.
    }

    /// <summary>A page of the Python NOAA layer in D:\KSAData\pyramid_h1 (null when absent).</summary>
    internal static byte[]? PythonNoaaPage(PageKey key)
    {
        string path = $@"D:\KSAData\pyramid_h1\starbase_noaa2022\f{key.Face}\L{key.Level}.pack";
        if (!File.Exists(path)) return null;
        using var pack = PackFile.Open(path, key.Face, key.Level);
        var rgba = new byte[PageLayout.PageBytes];
        return pack.TryLoad(key, rgba) ? rgba : null;
    }

    /// <summary>Serves another context's layer (so its reads are not recorded).</summary>
    internal sealed class ForwardLayer(string name, LayerTestContext inner) : IOnDemandLayer
    {
        public string Name => name;
        public string CacheGroup => "";
        public int MinLevel => 0;
        public int MaxLevel => 30;
        public int Priority => 0;
        public string Attribution => "";
        public int BakeVersion => 0;
        public bool MayCover(PageKey key) => true;
        public Task<BakedPage?> BakeAsync(PageKey key, IBakeContext context, CancellationToken ct) => inner.GetPageAsync(name, key, ct);
    }

    // ---- previews -------------------------------------------------------------------------------------------------

    private sealed record PreviewArea(string Name, string Layer, int Level, double Lat, double Lon, int Radius);

    // Radius 0 is one page: the network budget of the session (150 MB in all) did not allow 3 x 3 everywhere.
    private static readonly PreviewArea[] Areas =
    [
        new("s2_starbase_L8", "s2", 8, OlmLat, OlmLon, 1),
        new("s2_starbase_L10", "s2", 10, OlmLat, OlmLon, 1),
        new("s2_starbase_L12", "s2", 12, OlmLat, OlmLon, 0),
        new("aerial_olma_L12", "aerial", 12, OlmLat, OlmLon, 0),
        new("aerial_olma_L14", "aerial", 14, OlmLat, OlmLon, 1),
        new("aerial_olma_L16", "aerial", 16, OlmLat, OlmLon, 0),
        new("aerial_noaa_south_edge_L13", "aerial", 13, 25.950, -97.225, 0),
        new("s2_geneva_L10", "s2", 10, 46.45, 6.65, 0),
        new("s2_geneva_L12", "s2", 12, 46.50, 6.63, 0),
        new("s2_canaveral_L10", "s2", 10, 28.47, -80.56, 0),
    ];

    [Test]
    public static void LayerPreviews()
    {
        if (Environment.GetEnvironmentVariable("ES_PREVIEW") != "1") { Console.WriteLine("      ES_PREVIEW is not 1: skipped"); return; }
        string only = Environment.GetEnvironmentVariable("ES_PREVIEW_ONLY") ?? "";
        string root = Environment.GetEnvironmentVariable("ES_PREVIEW_DIR") ?? @"D:\KSAData\previews\bake10_7b\raw";
        using var fetcher = LayerLive.Fetcher();
        var ctx = new LayerTestContext(fetcher.Open);
        var s2 = new Sentinel2Layer();
        var aerial = new AerialLayer();
        ctx.Layers[s2.Name] = s2;
        ctx.Layers[aerial.Name] = aerial;
        long disk0 = fetcher.DiskCacheBytesUsed;
        foreach (var area in Areas)
        {
            if (only.Length > 0 && !area.Name.Contains(only, StringComparison.Ordinal)) continue;
            var c = PageAt(area.Level, area.Lat, area.Lon);
            string dir = Path.Combine(root, area.Name);
            Directory.CreateDirectory(dir);
            var manifest = new List<object>();
            var sw = Stopwatch.StartNew();
            var gains = new List<float>();
            var srcAlpha = new Dictionary<string, (double Sum, int N)>();
            for (int dy = -area.Radius; dy <= area.Radius; dy++)
                for (int dx = -area.Radius; dx <= area.Radius; dx++)
                {
                    var k = new PageKey(c.Face, c.Level, c.X + dx, c.Y + dy);
                    byte[]? top = null;
                    if (area.Layer == "aerial")
                    {
                        var r = aerial.BakeDetailedAsync(k, ctx, default).GetAwaiter().GetResult();
                        top = r?.Page.Rgba;
                        if (r != null)
                            foreach (var s in r.Sources)
                            {
                                var (sum, cnt) = srcAlpha.GetValueOrDefault(s.Source);
                                srcAlpha[s.Source] = (sum + s.Alpha.Sum(), cnt + s.Alpha.Length);
                                File.WriteAllBytes(Path.Combine(dir, $"alpha_{s.Source}_{k.X}_{k.Y}.f32"), System.Runtime.InteropServices.MemoryMarshal.AsBytes(s.Alpha.AsSpan()).ToArray());
                            }
                            foreach (var s in r?.Sources ?? [])
                                for (int t = 0; t < s.Alpha.Length; t++)
                                    if (s.Alpha[t] > 0.5f && s.Source.StartsWith("Noaa", StringComparison.Ordinal)) gains.Add(0.2126f * s.Gain[t * 3] + 0.7152f * s.Gain[t * 3 + 1] + 0.0722f * s.Gain[t * 3 + 2]);
                    }
                    else top = ctx.GetPageAsync(s2.Name, k, default).GetAwaiter().GetResult()?.Rgba;
                    // Sentinel-2 under the page: its own page, or its L12 ancestor resampled to these texels.
                    var under = UnderS2(ctx, k);
                    if (top != null) File.WriteAllBytes(Path.Combine(dir, $"top_{k.X}_{k.Y}.rgba"), top);
                    if (under != null) File.WriteAllBytes(Path.Combine(dir, $"under_{k.X}_{k.Y}.rgba"), under);
                    manifest.Add(new { face = k.Face, level = k.Level, x = k.X, y = k.Y, top = top != null, under = under != null });
                }
            string gainText = gains.Count > 0 ? $"NOAA median luminance gain {Median(gains):F3} (p10 {Pct(gains, 0.1):F3}, p90 {Pct(gains, 0.9):F3}) over {gains.Count} texels" : "";
            gainText += string.Concat(srcAlpha.Select(kv => $"; mean alpha {kv.Key} {kv.Value.Sum / kv.Value.N:F3}"));
            File.WriteAllText(Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(new { area.Name, area.Layer, area.Level, area.Lat, area.Lon, pages = manifest, gain = gainText }));
            Console.WriteLine($"      {area.Name}: {sw.ElapsedMilliseconds} ms; fetched so far {(fetcher.DiskCacheBytesUsed - disk0) / 1e6:F1} MB new in the cache; {gainText}");
        }
    }

    private static float Median(List<float> a) => Pct(a, 0.5);

    private static float Pct(List<float> a, double q)
    {
        var s = a.Order().ToList();
        return s[(int)Math.Clamp(q * (s.Count - 1), 0, s.Count - 1)];
    }

    private static byte[]? UnderS2(LayerTestContext ctx, PageKey k)
    {
        int lv = Math.Min(k.Level, 12);
        var anc = k.AncestorAt(lv);
        var p = ctx.GetPageAsync(Sentinel2Layer.LayerName, anc, default).GetAwaiter().GetResult();
        if (p == null) return null;
        if (lv == k.Level) return p.Rgba;
        // Bilinear from the ancestor at each texel centre's position.
        const int size = PageLayout.PageSize;
        var outp = new byte[PageLayout.PageBytes];
        double s = Math.Pow(2.0, lv - k.Level);
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                double gx = ((k.X + (x + 0.5 - PageLayout.Gutter) / PageLayout.PayloadSize) * s - anc.X) * PageLayout.PayloadSize + PageLayout.Gutter - 0.5;
                double gy = ((k.Y + (y + 0.5 - PageLayout.Gutter) / PageLayout.PayloadSize) * s - anc.Y) * PageLayout.PayloadSize + PageLayout.Gutter - 0.5;
                int x0 = Math.Clamp((int)Math.Floor(gx), 0, size - 2), y0 = Math.Clamp((int)Math.Floor(gy), 0, size - 2);
                float fx = (float)Math.Clamp(gx - x0, 0, 1), fy = (float)Math.Clamp(gy - y0, 0, 1);
                for (int c = 0; c < 4; c++)
                {
                    float a = p.Rgba[(y0 * size + x0) * 4 + c] * (1 - fx) + p.Rgba[(y0 * size + x0 + 1) * 4 + c] * fx;
                    float b = p.Rgba[((y0 + 1) * size + x0) * 4 + c] * (1 - fx) + p.Rgba[((y0 + 1) * size + x0 + 1) * 4 + c] * fx;
                    outp[(y * size + x) * 4 + c] = (byte)Math.Clamp(Math.Round(a * (1 - fy) + b * fy), 0, 255);
                }
            }
        return outp;
    }
}
