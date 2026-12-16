using EarthStream.Bake.Heights;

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
