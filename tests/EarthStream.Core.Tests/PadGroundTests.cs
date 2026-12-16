using EarthStream.Core.Heights;

namespace EarthStream.Core.Tests;

public static class PadGroundTests
{
    private static byte[] Flat(double height, double cover)
    {
        var rgba = new byte[PageLayout.PageBytes];
        for (int t = 0; t < rgba.Length; t += 4) HeightCodec.Write(rgba.AsSpan(t, 4), HeightCodec.Encode(height, cover));
        return rgba;
    }

    private static (double Height, double Cover) At(byte[] rgba, PageKey key, Vec3d dir)
    {
        CubeMap.DirectionToFaceUv(dir, out double u, out double v);
        HeightSampling.Bilinear(rgba, HeightSampling.ImageCoord(u, key.Level, key.X), HeightSampling.ImageCoord(v, key.Level, key.Y), out float h, out float c);
        return (h, c);
    }

    [Test]
    public static void ThePadOfLc39AStandsOnItsMoundAtEveryLevel()
    {
        var dir = CubeMap.LatLonToDirection(28.60829876577433, -80.60412690984597);
        PadGround pad = PadGround.At(dir, 108.3);
        Assert.Near(14.1, pad.LevelM!.Value, 1e-9);
        var east = Vec3d.Cross(new Vec3d(0, 0, 1), dir).Normalized();
        for (int level = 13; level <= 15; level++)
        {
            foreach (double m in new[] { 0.0, 60, 100 })
            {
                var at = (dir + east * (m / CubeMap.EarthRadiusMeters)).Normalized();
                var key = PageKey.FromDirection(at, level);
                byte[] page = Flat(1.6, 1);
                PadGround.Apply([pad], key, page);
                Assert.Near(14.1, At(page, key, at).Height, 0.3, $"L{level}, {m} m out");
            }
            var far = (dir + east * (190 / CubeMap.EarthRadiusMeters)).Normalized();
            var farKey = PageKey.FromDirection(far, level);
            byte[] outside = Flat(1.6, 1);
            PadGround.Apply([pad], farKey, outside);
            Assert.Near(1.6, At(outside, farKey, far).Height, 0.01, "the real ground beyond");
        }
    }

    [Test]
    public static void APadOfUnknownLevelKeepsTheCoarserGround()
    {
        var dir = CubeMap.LatLonToDirection(40, -100);
        PadGround pad = PadGround.At(dir, 100);
        Assert.True(pad.LevelM == null);
        var key = PageKey.FromDirection(dir, 14);
        byte[] page = Flat(700, 1);
        PadGround.Apply([pad], key, page);
        Assert.Near(0, At(page, key, dir).Cover, 1e-6, "no lidar under the pad");
        byte[] same = Flat(700, 1);
        PadGround.Apply([pad], PageKey.FromDirection(CubeMap.LatLonToDirection(40.2, -100), 14), same);
        Assert.True(same.AsSpan().SequenceEqual(Flat(700, 1)), "a page elsewhere is left alone");
    }
}
