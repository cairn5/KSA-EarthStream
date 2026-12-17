using EarthStream.Core.Heights;

namespace EarthStream.Core.Tests;

public static class PadGroundTests
{
    [Test]
    public static void CapeMoundWorksBeforeStreamingAndCanBeWithheldForOldSaves()
    {
        var dir = PadGround.CapeDirection;
        var mound = PadGround.CapeMound(59);
        var keys = mound.PublishedKeys().Select(PageKey.FromValue).ToArray();
        var key = PageKey.FromDirection(dir, 14);
        var page = Flat(1.6, 1);
        PadGround.Apply([PadGround.At(dir, 108.3)], key, page);
        var lidar = new DynamicHeightLayer("lidar", 14, 14, 60, _ => page);
        var set = HeightLayerSet.Open([], [lidar, mound]);
        var field = new HeightField(set, new HeightPageStore(set)) { Active = true };
        var east = Vec3d.Cross(new Vec3d(0, 0, 1), dir).Normalized();
        Vec3d Offset(double m) => (dir + east * (m / CubeMap.EarthRadiusMeters)).Normalized();
        foreach (int m in new[] { -108, 0, 108 })
        {
            Assert.True(field.TrySample(Offset(m), out float h, out float c));
            Assert.Near(14.1, h, .01);
            Assert.Near(1, c, .01);
        }
        Assert.True(field.TrySample(Offset(142), out _, out float edge));
        Assert.Near(.5, edge, .05);
        field.TrySample(Offset(200), out _, out float outside);
        Assert.Near(0, outside, 1e-6);
        int face = CubeMap.DirectionToFaceUv(dir, out double u, out double v);
        var tile = new byte[ClipmapLayout.TileBytes];
        var composer = new ClipmapComposer(set, new HeightPageStore(set));
        for (int level = 13; level <= 15; level++)
        {
            int x = (int)HeightLevelMath.TexelCoord(u, level);
            int y = (int)HeightLevelMath.TexelCoord(v, level);
            int ox = ClipmapWindows.SnapOrigin(x), oy = ClipmapWindows.SnapOrigin(y);
            Assert.True(composer.ComposeTile(level, face, ox, oy, tile, false));
            uint code = HeightCodec.Read(tile.AsSpan(((y-oy)*ClipmapLayout.TileSize + x-ox)*4, 4));
            Assert.Near(14.1, HeightCodec.DecodeHeight(code), .01);
            Assert.Near(1, HeightCodec.DecodeCoverage(code), .01);
        }
        mound.Replace(keys, []);
        Assert.True(!field.TrySample(dir, out _, out _));
        mound.Publish(keys);
        lidar.Publish([key]);
        Assert.True(field.TrySample(dir, out float streamed, out _));
        Assert.Near(14.1, streamed, .01);
    }

    [Test]
    public static void CapeDeckLeavesTwoOpenTrenchMouthsAtEveryRenderedLevel()
    {
        var layer = CapeRelief.Create(61, 0);
        var dir = PadGround.CapeDirection;
        var east = Vec3d.Cross(new Vec3d(0, 0, 1), dir).Normalized();
        var north = Vec3d.Cross(dir, east);
        for (int level = 13; level <= 15; level++)
        {
            double Sample(double e, double n)
            {
                var point = (dir+(east*e+north*n)/CubeMap.EarthRadiusMeters).Normalized();
                var key = PageKey.FromDirection(point, level);
                Assert.True(layer.IsPublished(key));
                var (height, cover) = At(layer.Loader(key)!, key, point);
                Assert.Near(1, cover, .001);
                return height;
            }
            foreach (int x in new[] { -14, 0, 14 })
            foreach (int y in new[] { -10, 0, 10 })
                Assert.Near(14.1, Sample(x, y), .02);
            foreach (int y in new[] { -35, 36 })
            {
                Assert.True(Sample(0, y) < 2.5);
                Assert.True(Sample(-20, y) > 12);
                Assert.True(Sample(20, y) > 12);
            }
            Assert.True(Sample(100, 0) < 5);
        }
    }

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
