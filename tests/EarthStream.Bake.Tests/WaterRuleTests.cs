using EarthStream.Bake.Baking;
using EarthStream.Bake.Layers;
using EarthStream.Core;
using static EarthStream.Bake.Tests.LayerLiveTests;

namespace EarthStream.Bake.Tests;

/// <summary>
/// The open-sea rule (<see cref="WaterRule"/>) offline, on the recorded Starbase reads: the coast south-east of
/// Starbase, where review 10.4 saw the straight edge of the missing Sentinel-2 tile N25W097 at -97.0.
/// </summary>
public static class WaterRuleTests
{
    private const int P = PageLayout.PageSize;

    private static float[] Factor(PageKey key)
    {
        var replay = new RangeReplay(Path.Combine(LayerHarness.FixtureDir, "water_starbase.esrec"));
        var f = new WaterRule().PageFactorAsync(key, replay.Open, default).GetAwaiter().GetResult();
        Assert.True(replay.Misses.IsEmpty, "unrecorded reads: " + string.Join(", ", replay.Misses.Take(3)));
        return f ?? new float[P * P];
    }

    [Test]
    public static void WaterFadeHasNoStepsOrTileEdges()
    {
        CheckNoSteps(Scenario.Coast9, true, true);
        CheckNoSteps(Scenario.Coast10, false, false);
    }

    private static void CheckNoSteps(PageKey key, bool nearCoast, bool crossesMeridian)
    {
        var f = Factor(key);
        var (lat, lon) = GroundFields.LatLon(key, 1);
        float jump = 0, min = 1, max = 0;
        int nearMeridian = 0;
        for (int y = 0; y < P; y++)
            for (int x = 0; x < P; x++)
            {
                int t = y * P + x;
                min = Math.Min(min, f[t]); max = Math.Max(max, f[t]);
                if (x + 1 < P) jump = Math.Max(jump, Math.Abs(f[t + 1] - f[t]));
                if (y + 1 < P) jump = Math.Max(jump, Math.Abs(f[t + P] - f[t]));
                if (Math.Abs(lon[t] + 97.0) < 0.002 && f[t] > 0.02f && f[t] < 0.98f) nearMeridian++;
            }
        double texel = CubeMap.TexelSize(key.Level, (key.X + 0.5) / key.PagesPerEdge, (key.Y + 0.5) / key.PagesPerEdge);
        Console.WriteLine($"      {key}: lon {lon.Min():F3}..{lon.Max():F3}, factor {min:F2}..{max:F2}, largest step between texels {jump:F3} ({texel:F0} m texels); {nearMeridian} partial texels on -97.0");
        if (crossesMeridian) Assert.True(lon.Min() < -97.0 && lon.Max() > -97.0, "page does not cross -97.0");
        Assert.Equal(0, nearMeridian, "the fade shows the missing Sentinel-2 tile's edge at -97.0");
        Assert.Equal(0f, min, "far sea should fade out completely");
        if (nearCoast) Assert.True(max > 0.3f, "water near the coast should stay visible");
        // The steepest ramp allowed is the 1500 m data feather: 1.5 / 1500 per metre of smoothstep slope.
        Assert.AtMost(1.5 / WaterRule.DataFeatherM * texel * 1.6, jump, "a step in the water fade");
    }

    /// <summary>The rule depends on position only: the L9 parent and the L10 page agree after a 2 x 2 box.</summary>
    [Test]
    public static void WaterFadeAgreesAcrossLevels()
    {
        var child = Scenario.Coast10;
        var parent = Scenario.Coast9;
        var fc = Factor(child);
        var fp = Factor(parent);
        int n = PageLayout.PayloadSize, g = PageLayout.Gutter;
        int ox = (child.X & 1) * n / 2, oy = (child.Y & 1) * n / 2;
        double sum = 0, worst = 0;
        for (int y = 0; y < n / 2; y++)
            for (int x = 0; x < n / 2; x++)
            {
                double c = 0;
                for (int j = 0; j < 2; j++)
                    for (int i = 0; i < 2; i++) c += fc[(g + 2 * y + j) * P + g + 2 * x + i] / 4.0;
                double d = Math.Abs(c - fp[(g + oy + y) * P + g + ox + x]);
                sum += d; worst = Math.Max(worst, d);
            }
        double mean = sum / (n / 2 * n / 2);
        Console.WriteLine($"      L10 vs L9: mean |d| {mean:F4}, max {worst:F3}");
        Assert.AtMost(0.01, mean);
        Assert.AtMost(0.15, worst);
    }

    /// <summary>Laguna Madre and the bays at Starbase are enclosed water: the photo stays (only open sea fades).</summary>
    [Test]
    public static void WaterKeepsEnclosedWater()
    {
        var f = Factor(Scenario.Olm14);
        Assert.True(f.Min() > 0.99f, $"enclosed water faded (min {f.Min():F3})");
    }

    /// <summary>A page too wide for one grid is sampled in parts: the same fields as from one grid.</summary>
    [Test]
    public static void WaterInPartsIsTheWhole()
    {
        var key = Scenario.Coast9;
        WaterRule.PageFields Of(WaterRule rule)
        {
            var replay = new RangeReplay(Path.Combine(LayerHarness.FixtureDir, "water_starbase.esrec"));
            return rule.PageFieldsAsync(key, replay.Open, default).GetAwaiter().GetResult();
        }
        var stock = new SplitStock(-97.0);
        var whole = Of(new WaterRule { Stock = stock });
        var parts = Of(new WaterRule { Stock = stock, MaxGridCells = 20_000 });
        float worst = 0;
        for (int t = 0; t < P * P; t++)
            worst = Math.Max(worst, Math.Max(Math.Abs(whole.Photo![t] - parts.Photo![t]), Math.Abs(whole.Fill![t] - parts.Fill![t])));
        Console.WriteLine($"      {key}: photo {whole.Photo!.Min():F2}..{whole.Photo!.Max():F2}, fill {whole.Fill!.Min():F2}..{whole.Fill!.Max():F2}, parts off by {worst:G3} at most");
        Assert.True(whole.Photo!.Max() - whole.Photo!.Min() > 0.5f && whole.Fill!.Max() - whole.Fill!.Min() > 0.5f, "the page has a coast and fill");
        Assert.AtMost(1e-4, worst, "parts against the whole");
    }

    /// <summary>Far north: a page 13 degrees wide and 5 high, too much for one grid; all water, over stock land east of 39 E.</summary>
    [Test]
    public static void WaterOfAWidePageFarNorth()
    {
        var key = new PageKey(4, 5, 21, 11);
        var f = new WaterRule { Stock = new SplitStock(39) }.PageFieldsAsync(key, url => throw new SourceUnavailableException(url, true, "404"), default).GetAwaiter().GetResult();
        var (_, lon) = GroundFields.LatLon(key, 1);
        Assert.True(lon.Min() < 34 && lon.Max() > 44, "39 E runs through the page");
        Assert.True(f.Photo == null && f.Fill != null, "no photos there, fill where the stock map has land");
        for (int t = 0; t < P * P; t++)
            if (Math.Abs(lon[t] - 39) > 0.3) Assert.Near(lon[t] > 39 ? 1 : 0, f.Fill![t], 1e-5, $"texel {t} at {lon[t]:F2} E");
    }

    // ---- water rule version 2: stock land (review step2-gap-water) ----

    /// <summary>Stock land (10 m) or stock sea of the given depth everywhere.</summary>
    private sealed class ConstStock(float land, float seaDepthM = 1000f) : IStockLand
    {
        public float LandFraction(double latDeg, double lonDeg) => land;
        public float HeightAt(double latDeg, double lonDeg) => land > 0f ? 10f : -seaDepthM;
    }

    /// <summary>Stock land east of a meridian, deep stock sea west of it (a stock coast that is not the real one).</summary>
    private sealed class SplitStock(double lon) : IStockLand
    {
        public float LandFraction(double latDeg, double lonDeg) => lonDeg > lon ? 1f : 0f;
        public float HeightAt(double latDeg, double lonDeg) => lonDeg > lon ? 10f : -1000f;
    }

    private static WaterRule.PageFields Fields(PageKey key, IStockLand? stock)
    {
        var replay = new RangeReplay(Path.Combine(LayerHarness.FixtureDir, "water_starbase.esrec"));
        var f = new WaterRule { Stock = stock }.PageFieldsAsync(key, replay.Open, default).GetAwaiter().GetResult();
        Assert.True(replay.Misses.IsEmpty, "unrecorded reads: " + string.Join(", ", replay.Misses.Take(3)));
        return f;
    }

    /// <summary>All deep stock sea: the same photo weight as version 1, texel for texel, and no fill.</summary>
    [Test]
    public static void StockSeaEverywhereIsVersionOne()
    {
        foreach (var key in new[] { Scenario.Coast9, Scenario.Coast10 })
        {
            var v1 = Factor(key);
            var v2 = Fields(key, new ConstStock(0f));
            Assert.True(v2.Fill == null, "fill where stock draws sea");
            var photo = v2.Photo ?? new float[P * P];
            for (int t = 0; t < v1.Length; t++) Assert.Equal(v1[t], photo[t], $"texel {t}");
        }
        Assert.Equal(WaterRule.Version, new WaterRule().RuleVersion);
        Assert.Equal(WaterRule.StockVersion, new WaterRule { Stock = new ConstStock(0f) }.RuleVersion);
    }

    /// <summary>
    /// All stock land (an inland lake, or the strip inside stock's coast): nothing fades to stock. The photo keeps weight
    /// 1 except at the missing Sentinel-2 tile, where the fill takes over, so photo-over-fill is opaque on every texel.
    /// </summary>
    [Test]
    public static void StockLandKeepsWaterOpaque()
    {
        foreach (var key in new[] { Scenario.Coast9, Scenario.Coast10 })
        {
            var f = Fields(key, new ConstStock(1f));
            Assert.True(f.Photo != null && f.Fill != null, "photo and fill expected");
            float minA = 1f;
            for (int t = 0; t < P * P; t++)
            {
                float s = f.Photo![t], a = s + (1f - s) * f.Fill![t];
                minA = Math.Min(minA, a);
            }
            Console.WriteLine($"      {key}: photo {f.Photo!.Min():F2}..{f.Photo!.Max():F2}, fill {f.Fill!.Min():F2}..{f.Fill!.Max():F2}, min photo-over-fill alpha {minA:F3}");
            Assert.True(minA > 0.99f, $"water over stock land shows stock (alpha {minA:F3})");
        }
        // Coast9 lies partly on the missing tile N25W097 (east of -97.0): there the photo weight still falls to 0.
        Assert.Equal(0f, Fields(Scenario.Coast9, new ConstStock(1f)).Photo!.Min(), "photo over the missing tile");
    }

    /// <summary>
    /// A stock coast offshore of the real one: on the stock land side water stays opaque, on the stock sea side the
    /// version 1 fade applies, and the change between them follows the stock land fraction, with no step.
    /// </summary>
    [Test]
    public static void StockCoastSplitsTheFade()
    {
        var key = Scenario.Coast10;
        var (lat, lon) = GroundFields.LatLon(key, 1);
        double split = (lon.Min() + lon.Max()) / 2;
        var v1 = Factor(key);
        var f = Fields(key, new SplitStock(split));
        double texel = CubeMap.TexelSize(key.Level, (key.X + 0.5) / key.PagesPerEdge, (key.Y + 0.5) / key.PagesPerEdge);
        double cell = GroundFields.MetresPerDegree / WaterRule.CellsPerDegree;
        int checkedLand = 0, checkedSea = 0;
        for (int t = 0; t < P * P; t++)
        {
            float s = f.Photo?[t] ?? 0f, fill = f.Fill?[t] ?? 0f, a = s + (1f - s) * fill;
            double dLon = (lon[t] - split) * GroundFields.MetresPerDegree * Math.Cos(lat[t] * Math.PI / 180);
            // Away from the split by more than the stock stride's interpolation (4 cells) and a texel.
            if (dLon > WaterRule.StockStride * cell + texel && lon[t] < -97.01) { Assert.True(a > 0.99f, $"stock land side texel {t}: alpha {a:F3}"); checkedLand++; }
            if (dLon < -(WaterRule.StockStride * cell + texel)) { Assert.Near(v1[t], s, 1e-6, $"stock sea side texel {t}"); Assert.Equal(0f, fill); checkedSea++; }
        }
        Console.WriteLine($"      {key}: split at {split:F3}, checked {checkedLand} stock-land and {checkedSea} stock-sea texels");
        Assert.True(checkedLand > 1000 && checkedSea > 1000, "too few texels checked");
    }

    /// <summary>
    /// Photo over fill: a null fill is the version 1 encode byte for byte; a fill-only page is the toned fill colour at
    /// the fill's alpha; under a half-weighted photo the fill takes the other half.
    /// </summary>
    [Test]
    public static void FillEncodesUnderThePhoto()
    {
        const int n = P * P;
        var tone = ReflectanceTone.Sentinel2;
        var acc = new float[n * 4];
        for (int t = 0; t < n; t++) { acc[t * 4] = 0.10f; acc[t * 4 + 1] = 0.12f; acc[t * 4 + 2] = 0.08f; acc[t * 4 + 3] = 1f; }
        var half = Enumerable.Repeat(0.5f, n).ToArray();
        var ones = Enumerable.Repeat(1f, n).ToArray();
        Assert.True(PageBaker.Encode(acc, tone, half)!.AsSpan().SequenceEqual(PageBaker.Encode(acc, tone, half, null, WaterRule.FillReflectance)), "null fill changed the encode");

        var only = PageBaker.Encode(null, tone, null, ones, WaterRule.FillReflectance)!;
        for (int c = 0; c < 3; c++)
            Assert.Equal(ColourMath.Quantise8(ColourMath.LinearToSrgb(tone.Apply(WaterRule.FillReflectance[c], c))), only[c], $"fill channel {c}");
        Assert.Equal((byte)255, only[3]);
        Assert.True(only[2] > only[0], "the fill should read as water (blue over red)");

        var mixed = PageBaker.Encode(acc, tone, half, ones, WaterRule.FillReflectance)!;
        Assert.Equal((byte)255, mixed[3]);
        float photoR = tone.Apply(0.10f, 0), fillR = tone.Apply(WaterRule.FillReflectance[0], 0);
        Assert.Equal(ColourMath.Quantise8(ColourMath.LinearToSrgb(0.5f * photoR + 0.5f * fillR)), mixed[0]);
    }

    /// <summary>
    /// Shallow stock sea (12 m, as 5 km off Starbase): the photo fades as in version 1 (KSA's ocean is drawn there),
    /// but the fill takes over under it, so the clear stock water shows the fill, not the stock sea bed's sand; at the
    /// shelf edge (80 m, half way through the depth ramp) the fill is half.
    /// </summary>
    [Test]
    public static void ShallowStockSeaGetsTheFill()
    {
        var key = Scenario.Coast10;
        var v1 = Factor(key);
        var shallow = Fields(key, new ConstStock(0f, 12f));
        var shelf = Fields(key, new ConstStock(0f, 80f));
        for (int t = 0; t < P * P; t++) Assert.Equal(v1[t], shallow.Photo?[t] ?? 0f, $"photo texel {t}");
        Assert.True(shallow.Fill != null && shallow.Fill.Min() > 0.999f, "shallow stock sea without fill");
        Assert.Near(0.5, shelf.Fill!.Max(), 0.01, "fill at 80 m");
    }
}
