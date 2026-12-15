using EarthStream.Bake.Baking;
using EarthStream.Bake.Layers;
using EarthStream.Core;
using static EarthStream.Bake.Tests.LayerLiveTests;

namespace EarthStream.Bake.Tests;

/// <summary>
/// <see cref="AerialLayer"/> offline (section 10.7b), on the Starbase fixture (<see cref="StarbaseFixture"/>): datum
/// alignment against the Python layer's pages, seams between neighbours and between levels, and override polygons.
/// </summary>
public static class AerialLayerTests
{
    private const int P = PageLayout.PageSize, G = PageLayout.Gutter, N = PageLayout.PayloadSize;

    /// <summary>
    /// The fixture crop is 650 x 440 m, so the 250 m footprint feather never reaches 1 on it: comparisons use texels
    /// with at least this alpha (of 255) rather than opaque ones. Transparent texels are excluded because their colour
    /// is the page-local bleed fill.
    /// </summary>
    private const int MinAlpha = 32;

    private static BakedPage Bake(AerialLayer layer, PageKey key, LayerTestContext ctx) =>
        layer.BakeAsync(key, ctx, default).GetAwaiter().GetResult() ?? throw new AssertionException($"{key}: no page");

    private static float Luma(byte[] rgba, int t) => 0.2126f * rgba[t * 4] + 0.7152f * rgba[t * 4 + 1] + 0.0722f * rgba[t * 4 + 2];

    /// <summary>
    /// The C# NOAA page at OLM-A against the Python layer's page (D:\KSAData\pyramid_h1, built offline from the full
    /// tiles with the same ITRF2014 to NAD83(2011) shift): the luminance structure must line up within one L16 texel
    /// (about 0.6 m). Colours differ (the Python layer has its own colour transfer; this one the ladder), so this is a
    /// normalised cross-correlation over shifts of up to 4 texels, compared on the payload where both are opaque.
    /// </summary>
    [Test]
    public static void AerialNoaaAlignsWithPythonPage()
    {
        var key = Scenario.Align16;
        var ours = Bake(StarbaseFixture.Layer(false), key, StarbaseFixture.Context()).Rgba;
        var pyBlob = File.ReadAllBytes(Path.Combine(LayerHarness.FixtureDir, $"py_noaa2022_f{key.Face}_L16_{key.X}_{key.Y}.espg"));
        var py = StarbaseFixture.PageFromBlob(key, pyBlob).Rgba;
        const int R = 4;
        double best = -2; int bx = 0, by = 0;
        var scores = new double[2 * R + 1, 2 * R + 1];
        for (int dy = -R; dy <= R; dy++)
            for (int dx = -R; dx <= R; dx++)
            {
                double sa = 0, sb = 0, saa = 0, sbb = 0, sab = 0; int n = 0;
                for (int y = G + R; y < G + N - R; y++)
                    for (int x = G + R; x < G + N - R; x++)
                    {
                        int t = y * P + x, u = (y + dy) * P + x + dx;
                        if (ours[t * 4 + 3] < MinAlpha || py[u * 4 + 3] < MinAlpha) continue;
                        double a = Luma(ours, t), b = Luma(py, u);
                        sa += a; sb += b; saa += a * a; sbb += b * b; sab += a * b; n++;
                    }
                if (n < 2000) { scores[dy + R, dx + R] = double.NaN; continue; }
                double cov = sab / n - sa / n * sb / n, va = saa / n - sa * sa / n / n, vb = sbb / n - sb * sb / n / n;
                double r = cov / Math.Sqrt(va * vb);
                scores[dy + R, dx + R] = r;
                if (r > best) { best = r; bx = dx; by = dy; }
            }
        // Sub-texel peak by a parabola through the neighbours.
        double Sub(double m, double c, double p) => (m - 2 * c + p) < 0 ? 0.5 * (m - p) / (m - 2 * c + p) : 0;
        double sx = bx, sy = by;
        if (Math.Abs(bx) < R && Math.Abs(by) < R)
        {
            sx += Sub(scores[by + R, bx + R - 1], best, scores[by + R, bx + R + 1]);
            sy += Sub(scores[by + R - 1, bx + R], best, scores[by + R + 1, bx + R]);
        }
        Console.WriteLine($"      best correlation {best:F3} at shift ({sx:F2}, {sy:F2}) texels (ours -> python); zero-shift {scores[R, R]:F3}");
        Assert.True(best > 0.8, $"structure does not match (r = {best:F3})");
        Assert.AtMost(1.0, Math.Sqrt(sx * sx + sy * sy), "C# NOAA page is offset from the Python page by more than one texel");
    }

    /// <summary>Two neighbouring pages agree where one's gutter covers the other's payload (the same ground positions).</summary>
    [Test]
    public static void AerialNeighbourGuttersAgree()
    {
        var ctx = StarbaseFixture.Context();
        var layer = StarbaseFixture.Layer(false);
        var a = Bake(layer, Scenario.Olm16, ctx).Rgba;
        var b = Bake(layer, Scenario.Olm16East, ctx).Rgba;
        int worst = 0;
        long sum = 0, n = 0;
        for (int y = G; y < G + N; y++)
            for (int k = 0; k < G; k++)
            {
                // a's right gutter column G + N + k sits on b's payload column G + k; b's left gutter column G - 1 - k on a's column G + N - 1 - k.
                foreach (var (ta, tb) in new[] { (y * P + G + N + k, y * P + G + k), (y * P + G + N - 1 - k, y * P + G - 1 - k) })
                    for (int c = 0; c < 4; c++)
                    {
                        if (a[ta * 4 + 3] < MinAlpha || b[tb * 4 + 3] < MinAlpha) continue;
                        int d = Math.Abs(a[ta * 4 + c] - b[tb * 4 + c]);
                        worst = Math.Max(worst, d); sum += d; n++;
                    }
            }
        Console.WriteLine($"      gutter difference: max {worst}, mean {(double)sum / n:F3} (of 255)");
        Assert.AtMost(2, worst, "neighbour gutters disagree");
    }

    /// <summary>
    /// A page and its parent agree after a 2 x 2 box down-sample of the child (premultiplied), on the parent texels the
    /// two children cover. Both are resampled from the same source with level-dependent filters, so this allows the
    /// difference of a sharper and a softer image, not a shift or a colour step.
    /// </summary>
    [Test]
    public static void AerialPageMatchesParentAfterDownsample()
    {
        var ctx = StarbaseFixture.Context();
        var layer = StarbaseFixture.Layer(false);
        var parent = Bake(layer, Scenario.Olm15, ctx).Rgba;
        double sum = 0, sumSigned = 0; int n = 0;
        foreach (var child in new[] { Scenario.Olm16, Scenario.Olm16Sibling })
        {
            var c = Bake(layer, child, ctx).Rgba;
            int ox = (child.X & 1) * N / 2, oy = (child.Y & 1) * N / 2;
            for (int y = 0; y < N / 2; y++)
                for (int x = 0; x < N / 2; x++)
                {
                    int tp = (G + oy + y) * P + G + ox + x;
                    if (parent[tp * 4 + 3] < MinAlpha) continue;
                    double a = 0, l = 0;
                    for (int j = 0; j < 2; j++)
                        for (int i = 0; i < 2; i++)
                        {
                            int tc = (G + 2 * y + j) * P + G + 2 * x + i;
                            a += c[tc * 4 + 3] / 4.0;
                            l += Luma(c, tc) / 4.0;
                        }
                    if (a < MinAlpha) continue;
                    double d = l - Luma(parent, tp);
                    sum += Math.Abs(d); sumSigned += d; n++;
                }
        }
        Console.WriteLine($"      child (2x2 box) vs parent luminance: mean |d| {sum / n:F2}, mean d {sumSigned / n:F2} over {n} texels");
        Assert.True(n > 5000, "too little overlap");
        Assert.AtMost(1.0, Math.Abs(sumSigned / n), "colour step between levels");
        Assert.AtMost(8.0, sum / n, "page and parent differ by more than resampling");
    }

    /// <summary>Inside an override polygon that names NOAA the loser, NOAA is cut; outside it is untouched.</summary>
    [Test]
    public static void AerialOverridePolygonCutsLoser()
    {
        var ctx = StarbaseFixture.Context();
        var with = new AerialLayer(new AerialCatalogue([StarbaseFixture.Noaa()], AerialCatalogueData.Overrides));
        var r = with.BakeDetailedAsync(Scenario.Olm16, ctx, default).GetAwaiter().GetResult()!;
        var alpha = r.Sources.Single().Alpha;
        var (lat, lon) = Baking.GroundFields.LatLon(Scenario.Olm16, 1);
        var padB = AerialCatalogueData.Overrides.Single(p => p.Name == "pad_b");
        int inside = 0, outside = 0; double maxInside = 0, minOutside = 1;
        for (int t = 0; t < alpha.Length; t++)
        {
            double sd = padB.SignedDistance(lat[t], lon[t]);
            if (sd > 7) { inside++; maxInside = Math.Max(maxInside, alpha[t]); }
            else if (sd < -7) { outside++; }
        }
        var without = StarbaseFixture.Layer(false).BakeDetailedAsync(Scenario.Olm16, StarbaseFixture.Context(), default).GetAwaiter().GetResult()!;
        var a0 = without.Sources.Single().Alpha;
        for (int t = 0; t < alpha.Length; t++)
            if (padB.SignedDistance(lat[t], lon[t]) < -7) minOutside = Math.Min(minOutside, alpha[t] - a0[t] + 1);
        Console.WriteLine($"      pad_b: {inside} texels inside (max NOAA alpha {maxInside:F3}), {outside} outside (alpha unchanged: min ratio {minOutside:F3})");
        Assert.True(inside > 100, "pad_b not on the test page");
        Assert.AtMost(0.01, maxInside, "NOAA shows inside the override polygon");
        Assert.True(minOutside > 0.995, "override changed NOAA outside its polygon");
    }

    /// <summary>A page with no aerial file under it is no page (and reads nothing else).</summary>
    [Test]
    public static void AerialNoFileNoPage()
    {
        var ctx = StarbaseFixture.Context();
        var far = PageAt(16, 26.4, -97.3); // inside project 14632, but not the fixture's tile
        Assert.True(StarbaseFixture.Layer(false).BakeAsync(far, ctx, default).GetAwaiter().GetResult() == null);
        Assert.False(StarbaseFixture.Layer(false).MayCover(PageAt(16, 48.0, 2.0)));
    }

    /// <summary>A NAIP-like source whose file lookup always fails transiently (the STAC search down).</summary>
    private sealed class FailingSource : IAerialSource
    {
        public string Kind => "naip";
        public string Name => "naipdown";
        public double PixelMetres => 0.6;
        public string Attribution => "test";
        public bool MayCover(LatLonBox box) => true;
        public Task<IReadOnlyList<AerialFile>> FilesAsync(LatLonBox box, CancellationToken ct) =>
            throw new SourceUnavailableException("stac://test", false, "NAIP STAC search failed: 502");
    }

    /// <summary>
    /// A failing source below NOAA (performance pass, 15 Dec): the page is not failed when NOAA covers every kept texel,
    /// and is retried (transient) when it does not; with nothing else to show the failure is the page's.
    /// </summary>
    [Test]
    public static void AerialFailingLowerSourceFallsBack()
    {
        // The rule itself: transmission left by the sources above, on texels the water rule keeps.
        int n = P * P;
        var full = Enumerable.Repeat(1f, n).ToArray();
        var half = Enumerable.Repeat(0.5f, n).ToArray();
        var water = Enumerable.Repeat(1f, n).ToArray();
        Assert.True(AerialLayer.CoveredAbove(1, [(0, full)], water), "an opaque source above covers it");
        Assert.False(AerialLayer.CoveredAbove(1, [(0, half)], water), "a half-transparent source above does not");
        Assert.True(AerialLayer.CoveredAbove(0, [(1, half)], new float[n]), "open water everywhere: nothing to cover");
        Assert.False(AerialLayer.CoveredAbove(0, [(1, full)], water), "only sources above count");

        // On the fixture: NOAA's crop is too small to be opaque anywhere, so the failure surfaces as transient.
        var ctx = StarbaseFixture.Context();
        var layer = new AerialLayer(new AerialCatalogue([StarbaseFixture.Noaa(), new FailingSource()], []));
        var e = Assert.Throws<SourceUnavailableException>(() => layer.BakeAsync(Scenario.Olm16, ctx, default).GetAwaiter().GetResult());
        Assert.False(e.Permanent, "retried later, not remembered as no data");
        // Only the failing source: nothing to show yet, the failure is the page's.
        var alone = new AerialLayer(new AerialCatalogue([new FailingSource()], []));
        Assert.Throws<SourceUnavailableException>(() => alone.BakeAsync(Scenario.Olm16, ctx, default).GetAwaiter().GetResult());
    }
}
