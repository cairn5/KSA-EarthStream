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
}
