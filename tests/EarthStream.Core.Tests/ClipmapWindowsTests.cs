using System.Text;
using EarthStream.Core.Heights;
using EarthStream.Core.Packs;
using static EarthStream.Core.Tests.HeightTestFixtures;

namespace EarthStream.Core.Tests;

public static class ClipmapWindowsTests
{
    /// <summary>uv box on face 3 of the Starbase region of design 09 §3.3 (lon -98..-96.95, lat 25..27).</summary>
    private static (double U0, double V0, double U1, double V1) RegionUv()
    {
        double u0 = 1, v0 = 1, u1 = 0, v1 = 0;
        for (int k = 0; k <= 400; k++)
        {
            double t = k / 400.0;
            foreach (var (lat, lon) in new[] { (25.0, -98 + 1.05 * t), (27.0, -98 + 1.05 * t), (25 + 2 * t, -98.0), (25 + 2 * t, -96.95) })
            {
                Assert.Equal(Face, CubeMap.DirectionToFaceUv(CubeMap.LatLonToDirection(lat, lon), out double u, out double v));
                u0 = Math.Min(u0, u); v0 = Math.Min(v0, v); u1 = Math.Max(u1, u); v1 = Math.Max(v1, v);
            }
        }
        return (u0, v0, u1, v1);
    }

    /// <summary>
    /// A Starbase-shaped height layer described by coverage.json alone: every page meeting the region at L5..L11,
    /// and a 4 km lidar box around the pad at L12..L15. No packs are needed to plan windows.
    /// </summary>
    private static HeightLayerSet StarbaseSet(string dir)
    {
        var (u0, v0, u1, v1) = RegionUv();
        var (su, sv) = StarbaseUv();
        const double lidar = 3e-4;
        var json = new StringBuilder("[");
        for (int l = 5; l <= 15; l++)
        {
            int n = 1 << l;
            var box = l <= 11 ? (u0, v0, u1, v1) : (su - lidar, sv - lidar, su + lidar, sv + lidar);
            json.Append(json.Length > 1 ? "," : "").Append(
                $"{{\"level\":{l},\"face\":{Face},\"x0\":{(int)Math.Floor(box.Item1 * n)},\"y0\":{(int)Math.Floor(box.Item2 * n)},\"x1\":{(int)Math.Floor(box.Item3 * n)},\"y1\":{(int)Math.Floor(box.Item4 * n)}}}");
        }
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, LayerInfo.FileName), Info("starbase_heights", 5, 15).ToJson());
        File.WriteAllText(Path.Combine(dir, HeightLayerSet.CoverageFileName), json.Append(']').ToString());
        return HeightLayerSet.Open([PackLayer.Open(dir)]);
    }

    [Test]
    public static void StarbaseAnchorsL5ToL7()
    {
        using var tmp = new TempDir();
        var set = StarbaseSet(tmp.Sub("sb"));
        var (u0, v0, u1, v1) = RegionUv();
        // The region in L5 texels is 72 x 172 (design 09 §4.1).
        Assert.Near(72, (u1 - u0) * HeightLevelMath.FaceTexels(5), 1.5);
        Assert.Near(172, (v1 - v0) * HeightLevelMath.FaceTexels(5), 1.5);

        var (su, sv) = StarbaseUv();
        var a = ClipmapWindows.Plan(set, Face, su, sv, null);
        var b = ClipmapWindows.Plan(set, 0, 0.5, 0.5, null);              // camera over another face
        var c = ClipmapWindows.Plan(set, Face, u0 + 0.001, v1 - 0.001, a); // elsewhere in the region
        Assert.Equal(Face, b.WindowFace);
        Assert.False(b.CameraOnWindowFace);
        for (int level = 5; level <= 15; level++)
        {
            var l = a.Levels[level - 5];
            Assert.Equal(level <= 7, l.Anchored, $"L{level} anchored");
            if (!l.Anchored) continue;
            Assert.Equal(l.OriginX, b.Levels[level - 5].OriginX);
            Assert.Equal(l.OriginY, b.Levels[level - 5].OriginY);
            Assert.Equal((l.OriginX, l.OriginY, true, false), c.Levels[level - 5]);
            Assert.Equal(0, l.OriginX % ClipmapWindows.Snap);
            Assert.Equal(0, l.OriginY % ClipmapWindows.Snap);
            // The whole region lies in the anchored window.
            Assert.True(HeightLevelMath.TexelIndex(u0, level) >= l.OriginX && HeightLevelMath.TexelIndex(u1, level) < l.OriginX + 1024, $"L{level} x");
            Assert.True(HeightLevelMath.TexelIndex(v0, level) >= l.OriginY && HeightLevelMath.TexelIndex(v1, level) < l.OriginY + 1024, $"L{level} y");
        }
        Assert.Equal(8, a.CoarsestCameraCentredLevel);
    }

    [Test]
    public static void CameraWindowsSnapRecomposeAndJump()
    {
        using var tmp = new TempDir();
        var set = StarbaseSet(tmp.Sub("sb"));
        var (su, sv) = StarbaseUv();
        var p0 = ClipmapWindows.Plan(set, Face, su, sv, null);
        Assert.True(p0.Jump, "first frame");
        Assert.True(p0.CameraOnWindowFace);
        for (int level = 8; level <= 15; level++)
        {
            var l = p0.Levels[level - 5];
            Assert.True(l.NeedsCompose);
            Assert.Equal(0, l.OriginX % 128);
            Assert.Equal(0, l.OriginY % 128);
            Assert.AtMost(64, Math.Abs(HeightLevelMath.TexelCoord(su, level) - (l.OriginX + 512)));
            Assert.AtMost(64, Math.Abs(HeightLevelMath.TexelCoord(sv, level) - (l.OriginY + 512)));
        }

        // Same place: nothing to do.
        var p1 = ClipmapWindows.Plan(set, Face, su, sv, p0);
        Assert.False(p1.Jump);
        Assert.True(p1.Levels.All(l => !l.NeedsCompose));

        // Move the camera to 127.5 L15 texels from the L15 window centre: kept; one more texel: recomposed.
        var w15 = p0.Levels[10];
        double centreU = (w15.OriginX + 512.0) / HeightLevelMath.FaceTexels(15);
        double at128 = centreU + 127.5 / HeightLevelMath.FaceTexels(15);
        var p2 = ClipmapWindows.Plan(set, Face, at128, sv, p1);
        Assert.False(p2.Levels[10].NeedsCompose);
        var p3 = ClipmapWindows.Plan(set, Face, at128 + 1.0 / HeightLevelMath.FaceTexels(15), sv, p2);
        Assert.True(p3.Levels[10].NeedsCompose);
        Assert.Equal(w15.OriginX + 128, p3.Levels[10].OriginX);
        Assert.False(p3.Jump);
        Assert.True(p3.Levels[0].Anchored && !p3.Levels[0].NeedsCompose);

        // More than 384 L8 texels from the L8 window centre: a jump; every camera-centred level is recomposed.
        var w8 = p3.Levels[3];
        double far = (w8.OriginX + 512.0 + 385) / HeightLevelMath.FaceTexels(8);
        var p4 = ClipmapWindows.Plan(set, Face, far, sv, p3);
        Assert.True(p4.Jump);
        for (int level = 5; level <= 15; level++)
            Assert.Equal(level >= 8, p4.Levels[level - 5].NeedsCompose, $"L{level} after a jump");
        double near = (w8.OriginX + 512.0 + 383) / HeightLevelMath.FaceTexels(8);
        Assert.False(ClipmapWindows.Plan(set, Face, near, sv, p3).Jump);

        // Camera leaves the window face: camera-centred levels invalid, anchored ones stay; coming back is a jump.
        var off = ClipmapWindows.Plan(set, 2, 0.5, 0.5, p3);
        Assert.Equal(Face, off.WindowFace);
        Assert.False(off.CameraOnWindowFace);
        Assert.False(off.Jump);
        Assert.True(off.Levels.All(l => !l.NeedsCompose));
        var back = ClipmapWindows.Plan(set, Face, su, sv, off);
        Assert.True(back.Jump);
        Assert.True(back.Levels.Skip(3).All(l => l.NeedsCompose));
    }

    [Test]
    public static void SnapOriginRoundsToTheNearestCentre()
    {
        Assert.Equal(0, ClipmapWindows.SnapOrigin(512));
        Assert.Equal(0, ClipmapWindows.SnapOrigin(575.9));
        Assert.Equal(128, ClipmapWindows.SnapOrigin(576.1));
        Assert.Equal(-128, ClipmapWindows.SnapOrigin(384 - 0.1));
        Assert.Equal(-512, ClipmapWindows.SnapOrigin(0));
    }
}
