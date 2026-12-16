using EarthStream.Bake.Layers;
using EarthStream.Core;
using static EarthStream.Bake.Tests.LayerLiveTests;

namespace EarthStream.Bake.Tests;

/// <summary>Ladder colour matching (design 10 §1b): synthetic checks and level independence on the Starbase fixture.</summary>
public static class LadderTests
{
    private static (LadderGrid X, LadderGrid Below) Synthetic(int w, int h, Func<int, int, (float R, float G, float B)> x, float gain)
    {
        var gx = new LadderGrid(3, 1000, 1000, w, h);
        var gb = new LadderGrid(3, 1000, 1000, w, h);
        for (int j = 0; j < h; j++)
            for (int i = 0; i < w; i++)
            {
                int o = j * w + i;
                var (r, g, b) = x(i, j);
                gx.Rgb[o * 3] = r; gx.Rgb[o * 3 + 1] = g; gx.Rgb[o * 3 + 2] = b;
                gb.Rgb[o * 3] = r * gain; gb.Rgb[o * 3 + 1] = g * gain; gb.Rgb[o * 3 + 2] = b * gain;
                gx.Alpha[o] = gb.Alpha[o] = 1f;
                gx.Ndwi[o] = -0.3f;
            }
        return (gx, gb);
    }

    private static (float, float, float) Texture(int i, int j)
    {
        float v = 0.1f + 0.05f * MathF.Sin(i * 0.7f) * MathF.Cos(j * 0.45f);
        return (v * 1.1f, v, v * 0.8f);
    }

    [Test]
    public static void LadderRecoversConstantGain()
    {
        var (x, b) = Synthetic(80, 80, Texture, 0.8f);
        var f = LadderField.Build(x, b, 25);
        var (r, g, bl) = f.GainAt(1040, 1040);
        Assert.Near(0.8, g, 0.005);
        Assert.Near(0.8, r, 0.005);
        Assert.Near(0.8, bl, 0.005);
    }

    [Test]
    public static void LadderRejectsChangedGround()
    {
        // A 6 x 6 block of new buildings (3x brighter in the aerial than the satellite saw): the gain round it stays the
        // gain of the unchanged ground.
        var (x, b) = Synthetic(80, 80, Texture, 0.8f);
        for (int j = 37; j < 43; j++)
            for (int i = 37; i < 43; i++)
                for (int c = 0; c < 3; c++) x.Rgb[(j * 80 + i) * 3 + c] *= 3f;
        var f = LadderField.Build(x, b, 25);
        Assert.Near(0.8, f.GainAt(1040, 1040).G, 0.02, "changed ground pulled the gain");
        Assert.Near(0.8, f.GainAt(1048, 1040).G, 0.02);
    }

    [Test]
    public static void LadderGlintOnWaterGivesWay()
    {
        // The right half of the window is glint (white in the photo, dark below). Where the map says water the photo
        // loses its weight; the same brightness on land (new concrete) keeps it, and so does water without glint.
        var (x, b) = Synthetic(200, 80, Texture, 0.8f);
        for (int j = 0; j < 80; j++)
            for (int i = 0; i < 200; i++)
            {
                int o = j * 200 + i;
                if (j < 40) b.Water[o] = 1f;
                if (i >= 100) for (int c = 0; c < 3; c++) x.Rgb[o * 3 + c] = 0.6f;
            }
        Assert.True(LadderField.MayGlint(x, b));
        var f = LadderField.Build(x, b, 25);
        Assert.Near(0.0, f.Feather[20 * 200 + 150], 0.001, "glint kept");
        Assert.Near(1.0, f.Feather[60 * 200 + 150], 0.001, "bright land lost");
        Assert.Near(1.0, f.Feather[20 * 200 + 50], 0.001, "plain water lost");
        Assert.Near(0.8, f.GainAt(1050, 1020).G, 0.02, "glint pulled the gain");
    }

    [Test]
    public static void LadderFallsBackToOneWithoutSupport()
    {
        var (x, b) = Synthetic(80, 80, Texture, 0.6f);
        for (int o = 0; o < 80 * 80; o++) x.Ndwi[o] = 0.4f; // all water: nothing to match on
        var f = LadderField.Build(x, b, 25);
        Assert.Near(1.0, f.GainAt(1040, 1040).G, 1e-6);
    }

    [Test]
    public static void LadderChromaIsLimited()
    {
        // Below is much redder: the per-channel correction is capped at ChromaClamp round the luminance gain.
        var (x, b) = Synthetic(80, 80, Texture, 1f);
        for (int o = 0; o < 80 * 80; o++) b.Rgb[o * 3] *= 2f;
        var f = LadderField.Build(x, b, 25);
        var (r, g, _) = f.GainAt(1040, 1040);
        Assert.AtMost((1.0 + LadderField.ChromaClamp) / (1.0 - LadderField.ChromaClamp) + 1e-4, r / g);
        Assert.True(r / g > 1.05, "no chroma correction at all");
    }

    [Test]
    public static void LadderFeatherFollowsCoverage()
    {
        var (x, b) = Synthetic(80, 80, Texture, 1f);
        for (int j = 0; j < 80; j++)
            for (int i = 0; i < 40; i++) x.Alpha[j * 80 + i] = 0f; // aerial covers i >= 40
        var f = LadderField.Build(x, b, 25);
        Assert.Equal(0f, f.Feather[40 * 80 + 39]);
        Assert.True(f.Feather[40 * 80 + 41] < 0.1f);
        Assert.Near(1.0, f.Feather[40 * 80 + 52], 1e-6); // 12 texels = 300 m > 250 m
    }

    /// <summary>
    /// G is a function of ground position only: the fields built for an L16, an L15 and an L14 page (different windows of
    /// the L11 grid) agree on every L11 texel the windows share away from their edges, and the L16 page's sampled gain
    /// matches the L14 field at the same points. Also prints the median gain at OLM-A (reported in section 10.7b).
    /// </summary>
    [Test]
    public static void LadderGainIsLevelIndependent()
    {
        var ctx = StarbaseFixture.Context();
        var layer = StarbaseFixture.Layer(false);
        var src = layer.Catalogue.Sources.Single();
        var fields = new[] { Scenario.Olm16, Scenario.Olm15, Scenario.Olm14 }
            .Select(k => layer.FieldAsync(src, k, ctx, default).GetAwaiter().GetResult()).ToArray();
        var f0 = fields[0].Grid;
        int edge = 2 * LadderField.Radius;
        double worst = 0; int n = 0;
        var gains = new List<float>();
        foreach (var other in fields.Skip(1))
        {
            var g = other.Grid;
            int i0 = Math.Max(f0.I0, g.I0) + edge, i1 = Math.Min(f0.I0 + f0.Width, g.I0 + g.Width) - edge;
            int j0 = Math.Max(f0.J0, g.J0) + edge, j1 = Math.Min(f0.J0 + f0.Height, g.J0 + g.Height) - edge;
            for (int j = j0; j < j1; j++)
                for (int i = i0; i < i1; i++)
                {
                    var a = fields[0].GainAt(i, j);
                    var b = other.GainAt(i, j);
                    worst = Math.Max(worst, Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B))));
                    n++;
                }
        }
        for (int j = f0.J0 + edge; j < f0.J0 + f0.Height - edge; j++)
            for (int i = f0.I0 + edge; i < f0.I0 + f0.Width - edge; i++)
            {
                var c = fields[0].GainAt(i, j);
                if (fields[0].Confidence[(j - f0.J0) * f0.Width + i - f0.I0] > 0.5f) gains.Add(0.2126f * c.R + 0.7152f * c.G + 0.0722f * c.B);
            }
        gains.Sort();
        Console.WriteLine($"      {n} shared L11 texels, worst gain difference {worst:E2}; median luminance gain at OLM-A {(gains.Count > 0 ? gains[gains.Count / 2] : float.NaN):F3} over {gains.Count} confident texels");
        Assert.True(n > 50, "windows do not overlap");
        Assert.AtMost(1e-4, worst, "gain depends on the page that asked");
        // Sampled on the pages: the L16 page's gain at its centre texel equals the L14 field there.
        var (g16, _) = fields[0].ForPage(Scenario.Olm16);
        var (g14, _) = fields[2].ForPage(Scenario.Olm14);
        int tc = 128 * PageLayout.PageSize + 128;
        var (_, _, cu, cv) = CentreUv(Scenario.Olm16, 128, 128);
        int x14 = (int)Math.Floor((cu * (1 << 14) - Scenario.Olm14.X) * PageLayout.PayloadSize + PageLayout.Gutter);
        int y14 = (int)Math.Floor((cv * (1 << 14) - Scenario.Olm14.Y) * PageLayout.PayloadSize + PageLayout.Gutter);
        // L14 texels are 4 L16 texels; compare with the nearest L14 texel: G varies slowly (100 m), so within 1%.
        Assert.Near(g14[(y14 * PageLayout.PageSize + x14) * 3 + 1], g16[tc * 3 + 1], 0.01);
    }

    private static (int, int, double U, double V) CentreUv(PageKey k, int x, int y)
    {
        int n = 1 << k.Level;
        return (x, y, (k.X + (x + 0.5 - PageLayout.Gutter) / PageLayout.PayloadSize) / n, (k.Y + (y + 0.5 - PageLayout.Gutter) / PageLayout.PayloadSize) / n);
    }
}
