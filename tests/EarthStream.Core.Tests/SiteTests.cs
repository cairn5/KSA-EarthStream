using EarthStream.Core.Clutter;
using EarthStream.Core.Sites;

namespace EarthStream.Core.Tests;

public static class SiteTests
{
    [Test]
    public static void LocalTowerUsesSiteDimensions()
    {
        var site = SitePads.Read("""{"version":1,"pads":[],"lights":[],"waterTowers":[{"lat":28.6093627,"lon":-80.6030844,"heightM":80.5,"widthM":24}]}"""u8.ToArray());
        var tower = site.WaterTowers.Single();
        Assert.True(tower.Kind == EarthStream.Core.Props.LandmarkKind.WaterTower && tower.Far);
        Assert.Near(80.5, tower.HeightM, 1e-6);
        Assert.Near(24, tower.WidthM, 1e-6);
        Assert.True(SitePads.Read("""{"version":1,"pads":[],"lights":[]}"""u8.ToArray()).WaterTowers.Count == 0);
    }

    [Test]
    public static void FloodlightsFaceTheirPad()
    {
        var site = EarthStream.Core.Sites.SitePads.Read(System.Text.Encoding.UTF8.GetBytes(
            """{"version":1,"pads":[{"lat":28.6,"lon":-80.6,"circleM":40}],"parks":[{"photo":false,"ring":[{"lat":28.6,"lon":-80.6},{"lat":28.6001,"lon":-80.6},{"lat":28.6001,"lon":-80.6001}]}],"props":[{"kind":"container40","lat":28.6,"lon":-80.6,"headingDeg":90,"colour":29}],"fences":[{"line":[{"lat":28.6,"lon":-80.6},{"lat":28.6003,"lon":-80.6}]}],"lights":[{"lat":28.599,"lon":-80.6,"heightM":30,"pad":0,"aimM":60}]}"""));
        Assert.True(site.Pads.Single().CircleM == 40);
        Assert.True(!site.Parks.Single().Photo && site.Props.Single().Kind == EarthStream.Core.Props.PropKind.Container40);
        Assert.Near(Math.PI / 2, site.Props.Single().Heading, 1e-9);
        Assert.Equal(2, site.Fences.Single().Count);
        Assert.Near(Math.PI / 2, site.Lights.Single().Heading, 1e-6, "north of it");
        bool thrown = false;
        try { EarthStream.Core.Sites.SitePads.Read(System.Text.Encoding.UTF8.GetBytes("""{"version":1,"pads":[],"lights":[{"lat":28.599,"lon":-80.6,"heightM":30,"pad":0,"aimM":60}]}""")); }
        catch (InvalidDataException) { thrown = true; }
        Assert.True(thrown, "a light without a pad");
    }

    private static byte[] Plate(int side, double lat, double lon, float west, float south, float east, float north, int version = SitePlate.Version)
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write("ESMT"u8);
        w.Write(version);
        w.Write(side);
        w.Write(SitePlate.Layers);
        w.Write(lat);
        w.Write(lon);
        foreach (float f in (float[])[west, south, east, north]) w.Write(f);
        w.Write(new byte[SitePlate.HeaderBytes - (int)stream.Length]);
        // Blocks of 4 x 4 texels: 1 + 1 + 1 for a side of 4, 4 + 1 + 1 + 1 for 8.
        w.Write(new byte[SitePlate.Layers * 16 * (side == 4 ? 3 : 7) + SitePlate.DigestBytes]);
        return stream.ToArray();
    }

    [Test]
    public static void PlatesAreFoundWhereverTheyLie()
    {
        string root = Path.Combine(Path.GetTempPath(), "es-sites-" + Guid.NewGuid().ToString("N"));
        try
        {
            void Put(string site, byte[] data)
            {
                Directory.CreateDirectory(Path.Combine(root, "sitegen", site));
                File.WriteAllBytes(Path.Combine(root, "sitegen", site, SitePlate.FileName), data);
            }
            Put("a", Plate(4, 28.6, -80.6, -512, -576, 512, 448));
            Put("b", Plate(8, 26, -97.15, -600, -600, 600, 600));
            Put("old", Plate(4, 28.6, -80.6, -512, -576, 512, 448, version: 1));
            Put("cut", Plate(4, 28.6, -80.6, -512, -576, 512, 448)[..^3]);
            Put("odd", Plate(4, 28.6, -80.6, -512, -576, 512, 440));
            var warnings = new List<string>();
            var plates = SitePlate.Find(root, warnings.Add);
            Assert.True(plates.Select(p => p.Name).SequenceEqual(["a", "b"]));
            Assert.True(warnings.Count == 3);
            Assert.True(plates[0].Size == 1024 && plates[0].Mips == 3 && plates[1].Mips == 4);
            // The marker's own axes: right-handed, north towards the pole.
            foreach (var p in plates)
            {
                Assert.Near(0, Vec3d.Dot(p.Up, p.EastAxis), 1e-12);
                Assert.Near(0, Vec3d.Dot(p.Up, p.NorthAxis), 1e-12);
                Assert.True(p.NorthAxis.Z > 0 && Math.Abs(p.EastAxis.Z) < 1e-12);
            }
            Assert.True(SitePlate.Find(Path.Combine(root, "nothing")).Count == 0);
        }
        finally { Directory.Delete(root, true); }
    }

    [Test]
    public static void SitePlantsReplaceOnlyWhatHasArrived()
    {
        const int Page = PageLayout.PayloadSize;
        byte streamed = ClutterRegion.PackCoverage(1f, 2);
        var data = new byte[2 * Page * Page * 2];
        for (int i = 0; i < data.Length; i += 2) (data[i], data[i + 1]) = (100, streamed);
        var window = new ClutterMask(3, 13, 10 * Page, 20 * Page, 2 * Page, Page, data);
        // Four texels across the border of two pages: leave, clear, grow, grow; the second page is not there yet.
        var site = new ClutterMask(3, 13, 11 * Page - 3, 20 * Page, 4, 1, [9, SitePlants.Leave, 200, SitePlants.Clear, 200, SitePlants.Grow, 200, SitePlants.Grow]);
        Assert.True(SitePlants.Lay(window, site, (x, _) => x == 10) == 2);
        (byte, byte) At(int x) => (data[x * 2], data[x * 2 + 1]);
        Assert.True(At(Page - 3) == (100, streamed));
        Assert.True(At(Page - 2) == (0, ClutterRegion.PackCoverage(1f, 0)));
        Assert.True(At(Page - 1) == (200, streamed));
        Assert.True(At(Page) == (100, streamed));
        Assert.True(SitePlants.Lay(window, new ClutterMask(2, 13, 0, 0, 1, 1, [1, SitePlants.Grow]), (_, _) => true) == 0);
    }
}
