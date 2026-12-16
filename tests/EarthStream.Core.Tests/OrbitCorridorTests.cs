using EarthStream.Core;
using EarthStream.Core.Residency;

namespace EarthStream.Core.Tests;

public static class OrbitCorridorTests
{
    private const double R = 6_371_000, Mu = 3.986e14, Omega = 7.292e-5;

    /// <summary>A circular orbit, going east over the equator at longitude 0 unless inclined.</summary>
    private static CraftMotion Orbit(double altitude, double inclinationDeg = 0, double warp = 1)
    {
        double r = R + altitude, v = Math.Sqrt(Mu / r), i = inclinationDeg * Math.PI / 180;
        return new CraftMotion(new Vec3d(r, 0, 0), new Vec3d(0, v * Math.Cos(i) - Omega * r, v * Math.Sin(i)), Mu, Omega, R, warp);
    }

    private static PageKey At(double lat, double lon, int level)
    {
        int face = CubeMap.DirectionToFaceUv(CubeMap.LatLonToDirection(lat, lon), out double u, out double v);
        return PageKey.FromFaceUv(face, u, v, level);
    }

    [Test]
    public static void CorridorFollowsTheOrbitAheadBehindAndToTheSides()
    {
        var craft = Orbit(100_000);
        var plan = OrbitCorridor.Plan(craft, OrbitCorridor.Bands(craft.Altitude, R, 1)).ToDictionary(p => p.Key, p => p.NeedSeconds);
        Console.WriteLine("      " + string.Join(", ", plan.GroupBy(p => p.Key.Level).OrderBy(g => g.Key).Select(g => $"L{g.Key} {g.Count()}")));
        Assert.Equal(0.0, Math.Floor(plan[At(0, 0, 8)]), "under the craft: now");
        // Eastward it passes about 0.065 degrees a second over the turning ground.
        double soon = plan[At(0, 10, 8)], later = plan[At(0, 18, 8)];
        Assert.True(later > soon + 60 && later < 300, $"further on is needed later: {soon:0}, {later:0}");
        Assert.True(plan.ContainsKey(At(0, 60, 5)), "coarse ground far ahead");
        Assert.False(plan.ContainsKey(At(0, 60, 8)), "no fine ground far ahead");
        Assert.True(plan.ContainsKey(At(9, 5, 6)) && plan.ContainsKey(At(-9, 5, 6)), "both sides out towards the horizon");
        Assert.True(plan[At(0, -8, 7)] > 1.9, "behind, after what is in view");
        Assert.True(plan.Count < 6000, $"{plan.Count} pages");
    }

    [Test]
    public static void CorridorStaysOnAnInclinedTrack()
    {
        // A quarter of an orbit later an orbit of 50 degrees is at 50 north, 90 east less the Earth's turn.
        var craft = Orbit(200_000, 50);
        double quarter = Math.PI / 2 * Math.Sqrt(Math.Pow(R + 200_000, 3) / Mu);
        var plan = OrbitCorridor.Plan(craft, [new OrbitCorridor.Band(8, 50_000, quarter + 60, 0)]);
        double lon = 90 - Omega * quarter * 180 / Math.PI;
        Assert.True(plan.Any(p => p.Key == At(50, lon, 8)), $"passes 50 N, {lon:0.0} E");
    }

    [Test]
    public static void CorridorIsEmptyLowSlowOrBroken()
    {
        var bands = OrbitCorridor.Bands(100_000, R, 1);
        Assert.Equal(0, OrbitCorridor.Plan(Orbit(5_000), bands).Count);
        Assert.Equal(0, OrbitCorridor.Plan(Orbit(100_000) with { Velocity = new Vec3d(0, 100, 0) }, bands).Count);
        Assert.Equal(0, OrbitCorridor.Plan(Orbit(100_000) with { Velocity = new Vec3d(double.NaN, 0, 0) }, bands).Count);
        Assert.True(OrbitCorridor.Bands(100_000, R, 100).All(b => b.Level <= 6), "high warp: coarse ground only");
    }
}
