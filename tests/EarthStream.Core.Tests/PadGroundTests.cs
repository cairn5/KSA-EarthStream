using EarthStream.Core.Heights;

namespace EarthStream.Core.Tests;

public static class PadGroundTests
{
    [Test]
    public static void CapeSurveyCanBeWithheldForOldSaves()
    {
        var survey = CapeRelief.Create(61, 0);
        var keys = survey.PublishedKeys().Select(PageKey.FromValue).ToArray();
        var set = HeightLayerSet.Open([], [survey]);
        var field = new HeightField(set, new HeightPageStore(set)) { Active = true };
        Assert.True(field.TrySample(PadGround.CapeDirection, out float h, out float c));
        Assert.Near(3.44, h, .45);
        Assert.Near(1,c,.001);
        survey.Replace(keys, []);
        Assert.True(!field.TrySample(PadGround.CapeDirection, out _, out _));
        survey.Publish(keys);
        Assert.True(field.TrySample(PadGround.CapeDirection, out float restored, out _));
        Assert.Near(h, restored, .001);
    }

    [Test]
    public static void CapeProtectsTheCraftWhileLowerPriorityPagesFillTheCoast()
    {
        var dir = PadGround.CapeDirection;
        var east = Vec3d.Cross(new Vec3d(0,0,1),dir).Normalized();
        var north = Vec3d.Cross(dir,east);
        Vec3d Offset(double e, double n) => (dir+(east*e+north*n)/CubeMap.EarthRadiusMeters).Normalized();
        var survey = CapeRelief.Create(61, 0);
        var coast = new DynamicHeightLayer("coast",15,15,60,_ => Flat(1.75,1));
        var set = HeightLayerSet.Open([], [survey,coast]);
        var field = new HeightField(set, new HeightPageStore(set)) { Active = true };
        Assert.True(!field.FullyCoveredAbove(dir,61));
        Assert.True(field.FullyCoveredAbove(dir,60));
        Assert.True(field.ShieldedAbove(dir,60,100));
        Assert.True(!field.ShieldedAbove(dir,61,100));
        Assert.True(!field.ShieldedAbove(Offset(400,0),60,100));
        Assert.True(!field.ShieldedAbove(Offset(0,340),60,100));
        Assert.True(!field.ShieldedAbove(Offset(0,-465),60,100));
        Assert.True(!field.ShieldedAbove(dir * -1,60,100));
        var outside = Offset(530,0);
        Assert.True(!field.TrySample(outside,out _,out float c) || c == 0);
        Assert.True(field.TrySample(dir,out float before,out _));
        coast.Publish([PageKey.FromDirection(dir,15),PageKey.FromDirection(outside,15)]);
        Assert.True(field.TrySample(dir,out float after,out _));
        Assert.Near(before,after,.001);
        Assert.True(field.TrySample(outside,out float h,out float coverage));
        Assert.Near(1.75,h,.001);
        Assert.Near(1,coverage,.001);
    }

    [Test]
    public static void SurveyNeverIncludesBridgeOrArtificialExcavation()
    {
        var layer = CapeRelief.Create(61, 0);
        var dir = PadGround.CapeDirection;
        var east = Vec3d.Cross(new Vec3d(0, 0, 1), dir).Normalized();
        var north = Vec3d.Cross(dir, east);
        Vec3d AtOffset(int e, int n) => (dir+(east*e+north*n)/CubeMap.EarthRadiusMeters).Normalized();
        Assert.True(CapeRelief.OnBridge(dir));
        Assert.True(CapeRelief.OnBridge(AtOffset(7,15)));
        Assert.True(!CapeRelief.OnBridge(AtOffset(9,0)));
        Assert.True(!CapeRelief.OnBridge(AtOffset(0,17)));
        Assert.True(!CapeRelief.TryInterior(new Vec3d(double.NaN,double.NaN,double.NaN),out _));
        Assert.Near(3.4, CapeRelief.Survey(0,0), .1);
        Assert.Near(14.1, CapeRelief.Survey(18,0), .1);
        Assert.Near(1.5, CapeRelief.Survey(80,0), .15);
        var gpu = new byte[CapeRelief.Width*CapeRelief.Width*4];
        CapeRelief.WriteSurvey(gpu,.125);
        Assert.True(CapeRelief.Width+1 <= ClipmapLayout.TileSize);
        for (int y=0; y<CapeRelief.Width; y++)
        for (int x=0; x<CapeRelief.Width; x++)
        {
            var sample = HeightCodec.Read(gpu.AsSpan((y*CapeRelief.Width+x)*4,4));
            // Drawn as measured, but for the ground under the model of the mound: lower there, never higher.
            double under = CapeRelief.Survey(x-511,447-y)+.125 - HeightCodec.DecodeHeight(sample);
            bool mound = x-511 is > -171 and < 77 && 447-y is > -390 and < 170;
            Assert.True(under > -.003 && (mound || under < .003));
            if (x == 511+30 && y == 447) Assert.True(under is > .6 and < 1.2);
        }
        foreach (var (e,n) in new[] { (0,0),(0,35),(0,-35),(-90,0),(80,0),(0,-490),(300,0),(-460,10) })
        {
            var point = AtOffset(e,n);
            Assert.True(CapeRelief.TryInterior(point, out double direct));
            Assert.Near(CapeRelief.Survey(e,n),direct,.001);
            var key = PageKey.FromDirection(point,15);
            Assert.True(layer.IsPublished(key));
            var (height, cover) = At(layer.Loader(key)!, key, point);
            Assert.Near(1, cover, .001);
            Assert.Near(CapeRelief.Survey(e,n),height,.45);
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
    public static void CapeKeepsSurveyedGradeAtEveryLevel()
    {
        var dir = CubeMap.LatLonToDirection(28.60829876577433, -80.60412690984597);
        PadGround pad = PadGround.At(dir, 108.3);
        Assert.True(pad.LevelM == null);
        var east = Vec3d.Cross(new Vec3d(0, 0, 1), dir).Normalized();
        for (int level = 13; level <= 15; level++)
        {
            foreach (double m in new[] { 0.0, 60, 100 })
            {
                var at = (dir + east * (m / CubeMap.EarthRadiusMeters)).Normalized();
                var key = PageKey.FromDirection(at, level);
                byte[] page = Flat(1.6, 1);
                PadGround.Apply([pad], key, page);
                Assert.Near(1.6, At(page, key, at).Height, 0.01, $"L{level}, {m} m out");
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
