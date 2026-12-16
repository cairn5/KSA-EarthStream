using EarthStream.Bake.Heights;
using EarthStream.Core;
using EarthStream.Core.Heights;

namespace EarthStream.Bake.Tests;

public static class BareGroundTests
{
    private const int W = 220, H = 200, Reach = 24;

    private static float[] Field(Func<int, int, double> f)
    {
        var a = new float[W * H];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++) a[y * W + x] = (float)f(x, y);
        return a;
    }

    private static readonly float[] City = Field((_, _) => 1), Country = Field((_, _) => 0);

    [Test]
    public static void ACityCentreIsCutDownToItsGround()
    {
        // 40 cells (1.2 km) of towers 50 m high on ground that rises 1 m in 100.
        double Ground(int x) => 12 + 0.3 * x;
        var a = Field((x, y) => Ground(x) + (x is > 90 and < 130 && y is > 80 and < 120 ? 50 : 0));
        BareGround.Flatten(a, City, W, H, Reach);
        double worst = 0;
        for (int y = 60; y < 140; y++)
            for (int x = 60; x < 160; x++) worst = Math.Max(worst, Math.Abs(a[y * W + x] - Ground(x)));
        Assert.True(worst < 16, $"within a storey or two of the ground, got {worst:0.0} m");
    }

    [Test]
    public static void ShallowSeaStaysUnderWater()
    {
        int n = PageLayout.PageSize * PageLayout.PageSize;
        var acc = new float[n * 3];
        for (int t = 0; t < n; t++) acc[t * 3 + 2] = 1f; // water everywhere
        float[] factor = new float[n], bed = new float[n];
        (factor[0], bed[0]) = (1f, -30f);   // by the shore
        (factor[1], bed[1]) = (0f, 12f);    // far out, where stock has land
        (factor[2], bed[2]) = (0f, -30f);   // far out over a shallow bed
        (factor[3], bed[3]) = (0f, -900f);  // the deep
        var page = Glo30PageBaker.Encode(acc, factor, bed)!;
        (float H, float C) At(int t) { uint c = HeightCodec.Read(page.AsSpan(t * 4, 4)); return (HeightCodec.DecodeHeight(c), HeightCodec.DecodeCoverage(c)); }
        Assert.True(Math.Abs(At(0).H + 0.3) < 0.02 && At(0).C == 1, "flat by the shore");
        Assert.True(At(1).H < 0 && At(1).C == 1, "stock land under real sea is sunk");
        Assert.True(Math.Abs(At(2).H + 30) < 0.02 && At(2).C == 1, "the stock depth, without its bumps");
        Assert.Equal(0f, At(3).C, "the deep is left to the game");
    }

    [Test]
    public static void SlopesHillsAndOpenCountryStay()
    {
        var slope = Field((x, _) => 100 + 0.5 * x);
        var before = (float[])slope.Clone();
        BareGround.Flatten(slope, City, W, H, Reach);
        for (int y = 60; y < 140; y++)
            for (int x = 60; x < 160; x++) Assert.True(Math.Abs(slope[y * W + x] - before[y * W + x]) < 0.01f, "an even slope is left alone");

        var tower = Field((x, y) => x == 110 && y == 100 ? 90 : 10);
        var same = (float[])tower.Clone();
        BareGround.Flatten(tower, Country, W, H, Reach);
        Assert.True(tower.AsSpan().SequenceEqual(same), "nothing is cut where nothing is built");

        // A waterfront: the quarter by the sea keeps its few metres.
        var quay = Field((x, _) => x < 110 ? 0 : 4);
        BareGround.Flatten(quay, City, W, H, Reach);
        Assert.True(quay[100 * W + 112] > 3.9f && quay[100 * W + 100] == 0, "land by the water stays land");

        // A steep town: 300 m of mountain within the reach.
        var alp = Field((x, y) => 500 + 300 * Math.Exp(-((x - 110) * (x - 110) + (y - 100) * (y - 100)) / 200.0) + 8 * Math.Abs(x - 110));
        var peak = alp[100 * W + 110];
        BareGround.Flatten(alp, City, W, H, Reach);
        Assert.True(alp[100 * W + 110] > peak - 5, "steep places stay");
    }
}
