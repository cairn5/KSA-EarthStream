namespace EarthStream.Core.Tests;

public static class CubeMapTests
{
    /// <summary>format.md §1 test vector: Starbase OLM-A is on face 3 at about (0.437, 0.254).</summary>
    [Test]
    public static void StarbaseTestVector()
    {
        foreach (var (lat, lon) in new[] { (25.9967, -97.1544), (25.996143841726674, -97.15441574026951) })
        {
            var dir = CubeMap.LatLonToDirection(lat, lon);
            int face = CubeMap.DirectionToFaceUv(dir, out double u, out double v);
            Assert.Equal(3, face);
            Assert.Near(0.437, u, 0.001);
            Assert.Near(0.254, v, 0.001);
        }
    }

    /// <summary>
    /// One hand-worked vector per face, straight from the game's branch table (KSAsource.cs:16419-16460):
    /// e.g. face 0 is +X with uv = (-z, -y)/|x| · 0.5 + 0.5.
    /// </summary>
    [Test]
    public static void FaceAxesMatchGameTable()
    {
        var cases = new (Vec3d Dir, int Face, double U, double V)[]
        {
            (new(1, 0.2, -0.4), 0, 0.7, 0.4),
            (new(-1, 0.2, -0.4), 1, 0.3, 0.4),
            (new(0.2, 1, -0.4), 2, 0.6, 0.3),
            (new(0.2, -1, -0.4), 3, 0.6, 0.7),
            (new(0.2, -0.4, 1), 4, 0.6, 0.7),
            (new(0.2, -0.4, -1), 5, 0.4, 0.7),
        };
        foreach (var c in cases)
        {
            foreach (double scale in new[] { 1.0, 3.5, 1e-3 }) // only the dominant axis matters, not the length
            {
                int face = CubeMap.DirectionToFaceUv(c.Dir * scale, out double u, out double v);
                Assert.Equal(c.Face, face, $"face of {c.Dir}");
                Assert.Near(c.U, u, 1e-15, $"u of {c.Dir}");
                Assert.Near(c.V, v, 1e-15, $"v of {c.Dir}");
            }
            // And the inverse lands on the same cube point.
            var p = CubeMap.FaceUvToCubePoint(c.Face, c.U, c.V);
            Assert.AtMost(1e-15, Vec3d.AngleBetween(p, c.Dir));
        }
    }

    /// <summary>The game resolves ties with &gt;= in X, Y, Z order.</summary>
    [Test]
    public static void TiesResolveLikeTheGame()
    {
        Assert.Equal(0, CubeMap.DirectionToFaceUv(new Vec3d(1, 1, 0), out _, out _));
        Assert.Equal(1, CubeMap.DirectionToFaceUv(new Vec3d(-1, 0, 1), out _, out _));
        Assert.Equal(2, CubeMap.DirectionToFaceUv(new Vec3d(0, 1, 1), out _, out _));
        Assert.Equal(3, CubeMap.DirectionToFaceUv(new Vec3d(0, -1, -1), out _, out _));
        Assert.Equal(0, CubeMap.DirectionToFaceUv(new Vec3d(1, 1, 1), out _, out _));
    }

    [Test]
    public static void RandomRoundTrips()
    {
        var rng = new Random(12345);
        double worst = 0;
        for (int i = 0; i < 10_000; i++)
        {
            var dir = RandomDirection(rng);
            int face = CubeMap.DirectionToFaceUv(dir, out double u, out double v);
            Assert.True(u >= 0 && u <= 1 && v >= 0 && v <= 1, $"uv out of range for {dir}");
            var back = CubeMap.FaceUvToDirection(face, u, v);
            worst = Math.Max(worst, Vec3d.AngleBetween(dir, back));

            // face/uv → dir → face/uv must also return to the same face and uv.
            int face2 = CubeMap.DirectionToFaceUv(back, out double u2, out double v2);
            if (u > 1e-9 && u < 1 - 1e-9 && v > 1e-9 && v < 1 - 1e-9)
            {
                Assert.Equal(face, face2);
                Assert.Near(u, u2, 1e-14);
                Assert.Near(v, v2, 1e-14);
            }
        }
        Assert.AtMost(1e-12, worst, "worst round-trip angle (rad)");
    }

    [Test]
    public static void LatLonRoundTrips()
    {
        var rng = new Random(7);
        for (int i = 0; i < 2000; i++)
        {
            double lat = rng.NextDouble() * 179.9 - 89.95;
            double lon = rng.NextDouble() * 359.9 - 179.95;
            var (lat2, lon2) = CubeMap.DirectionToLatLon(CubeMap.LatLonToDirection(lat, lon));
            Assert.Near(lat, lat2, 1e-10);
            Assert.Near(lon, lon2, 1e-10);
        }
        var east = CubeMap.LatLonToDirection(0, 90);
        Assert.Near(1, east.Y, 1e-15, "lon 90 E is +Y");
        Assert.Near(1, CubeMap.LatLonToDirection(90, 0).Z, 1e-15, "north pole is +Z");
    }

    [Test]
    public static void TexelSizes()
    {
        Assert.Near(51.85, CubeMap.TexelSizeAtFaceCentre(10), 0.01, "L10 centre");
        Assert.Near(0.405, CubeMap.TexelSizeAtFaceCentre(17), 0.001, "L17 centre");
        Assert.Near(0.2025, CubeMap.TexelSizeAtFaceCentre(18), 0.0005, "L18 centre");

        // At Starbase the gnomonic stretch shrinks texels to roughly 0.8-0.9 of the centre value.
        var dir = CubeMap.LatLonToDirection(25.9967, -97.1544);
        CubeMap.DirectionToFaceUv(dir, out double u, out double v);
        var (su, sv) = CubeMap.GnomonicStretch(u, v);
        Assert.True(su is > 0.8 and < 0.9 && sv is > 0.78 and < 0.9, $"stretch at Starbase ({su}, {sv})");

        // Corners: √2/3.
        var (cu, cv) = CubeMap.GnomonicStretch(1, 1);
        Assert.Near(Math.Sqrt(2) / 3, cu, 1e-15);
        Assert.Near(Math.Sqrt(2) / 3, cv, 1e-15);
    }

    /// <summary>The analytic stretch agrees with a finite difference of the actual mapping.</summary>
    [Test]
    public static void StretchMatchesFiniteDifference()
    {
        var rng = new Random(99);
        for (int i = 0; i < 500; i++)
        {
            int face = rng.Next(6);
            double u = 0.01 + 0.98 * rng.NextDouble(), v = 0.01 + 0.98 * rng.NextDouble();
            const double h = 1e-7;
            double du = Vec3d.AngleBetween(CubeMap.FaceUvToDirection(face, u - h, v), CubeMap.FaceUvToDirection(face, u + h, v)) / (2 * h);
            double dv = Vec3d.AngleBetween(CubeMap.FaceUvToDirection(face, u, v - h), CubeMap.FaceUvToDirection(face, u, v + h)) / (2 * h);
            var (su, sv) = CubeMap.GnomonicStretch(u, v);
            // d(angle)/du at the centre is 2 (u spans a = -1..1), so divide by 2 to compare with the stretch.
            Assert.Near(su, du / 2, 1e-6);
            Assert.Near(sv, dv / 2, 1e-6);
        }
    }

    [Test]
    public static void LevelForTexelSizeIsTight()
    {
        var rng = new Random(3);
        for (int i = 0; i < 1000; i++)
        {
            double u = rng.NextDouble(), v = rng.NextDouble();
            double required = Math.Pow(10, rng.NextDouble() * 5 - 1); // 0.1 m .. 10 km
            int level = CubeMap.LevelForTexelSize(required, u, v, 0, 27);
            Assert.AtMost(required * (1 + 1e-9), CubeMap.TexelSize(level, u, v), "chosen level meets the requirement");
            if (level > 0) Assert.True(CubeMap.TexelSize(level - 1, u, v) > required, "one level coarser would not");
        }
        Assert.Equal(10, CubeMap.LevelForTexelSize(CubeMap.TexelSizeAtFaceCentre(10), 0.5, 0.5, 0, 27));
    }

    internal static Vec3d RandomDirection(Random rng)
    {
        while (true)
        {
            var d = new Vec3d(Gaussian(rng), Gaussian(rng), Gaussian(rng));
            if (d.LengthSquared > 1e-6) return d.Normalized();
        }
    }

    private static double Gaussian(Random rng) =>
        Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble());
}
