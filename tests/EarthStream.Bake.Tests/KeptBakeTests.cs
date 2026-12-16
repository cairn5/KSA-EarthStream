using EarthStream.Bake.Cache;
using EarthStream.Bake.Baking;
using EarthStream.Bake.Layers;
using EarthStream.Bake.Maps;
using EarthStream.Core;
using EarthStream.Core.Buildings;

namespace EarthStream.Bake.Tests;

/// <summary>What is kept between visits, and when it is thrown away.</summary>
public static class KeptBakeTests
{
    private static string Folder() => Path.Combine(Path.GetTempPath(), "es-kept-" + Guid.NewGuid().ToString("N"));

    [Test]
    public static void BuildingsComeBackFromDiskUnlessDamagedOrOld()
    {
        string dir = Folder(), path = Path.Combine(dir, "1_2.esct");
        var random = new Random(5);
        LatLon At() => new(-33 + random.NextDouble() * 0.02, -179.99 + random.NextDouble() * 0.02);
        CityBuilding[] all = [.. Enumerable.Range(0, 300).Select(i => new CityBuilding("b" + i,
            [.. Enumerable.Range(0, 1 + i % 3).Select(_ => (IReadOnlyList<LatLon>)[At(), At(), At(), At()])], 3 + i * 0.37, (WallStyle)(i % 3), i % 2 == 0)
            { AreaM2 = 10.5 + i, Centre = At() })];
        try
        {
            Assert.True(CityFile.Read(path, 7) == null, "not there");
            CityFile.Write(path, 7, all);
            var back = CityFile.Read(path, 7)!;
            Assert.Equal(all.Length, back.Count);
            for (int i = 0; i < all.Length; i++)
            {
                CityBuilding a = all[i], b = back[i];
                Assert.True(a.Id == b.Id && a.HeightM == b.HeightM && a.AreaM2 == b.AreaM2 && a.Wall == b.Wall && a.Gable == b.Gable && a.Rings.Length == b.Rings.Length);
                foreach (var (p, q) in a.Rings.SelectMany(r => r).Append(a.Centre).Zip(b.Rings.SelectMany(r => r).Append(b.Centre)))
                {
                    Assert.Near(p.Lat, q.Lat, 1e-7);
                    Assert.Near(p.Lon, q.Lon, 1e-7);
                }
            }
            Assert.True(CityFile.Read(path, 8) == null, "made by other code");
            Assert.Equal(1, Directory.GetFiles(dir).Length, "no half-written file stays");

            byte[] good = File.ReadAllBytes(path);
            File.WriteAllBytes(path, good[..(good.Length / 2)]);
            Assert.True(CityFile.Read(path, 7) == null, "cut short");
            for (int k = 0; k < 40; k++)
            {
                byte[] bad = [.. good];
                bad[8 + random.Next(bad.Length - 8)] ^= 0x55;
                File.WriteAllBytes(path, bad);
                var read = CityFile.Read(path, 7); // must not throw
                Assert.True(read == null || read.Count == all.Length);
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Test]
    public static void RecentTilesKeepTheLastUsedAndRetryFailures()
    {
        var tiles = new RecentTiles<string>(3);
        int loads = 0;
        string Get(int x) => tiles.Get(x, 0, () => { loads++; return Task.FromResult("t" + x); }, default).GetAwaiter().GetResult();
        for (int x = 0; x < 3; x++) Get(x);
        Get(0);
        Get(3); // 1 was used longest ago
        Assert.Equal(4, loads);
        Assert.Equal("t0", Get(0));
        Get(2);
        Assert.Equal(4, loads, "still there");
        Get(1);
        Assert.Equal(5, loads, "gone, loaded again");

        int tries = 0;
        Task<string> Fails() => ++tries == 1 ? Task.FromException<string>(new IOException()) : Task.FromResult("ok");
        Assert.Throws<IOException>(() => tiles.Get(9, 9, Fails, default).GetAwaiter().GetResult());
        Assert.Equal("ok", tiles.Get(9, 9, Fails, default).GetAwaiter().GetResult());
    }

    [Test]
    public static void PagesOfOtherCodeAreClearedOthersStay()
    {
        string root = Folder(), old = Path.Combine(root, "pages", "a"), page = Path.Combine(old, "x");
        OnDemandCache Open(int a) => OnDemandCache.Open(new OnDemandCacheOptions { Root = root, OtherLayers = [new CacheLayer("b", "g", 1)] }, [new CacheLayer("a", "g", a)]);
        try
        {
            using (Open(1)) { }
            foreach (string l in new[] { "a", "b" })
            {
                Directory.CreateDirectory(Path.Combine(root, "pages", l));
                File.WriteAllText(Path.Combine(root, "pages", l, "x"), "");
            }
            using (Open(1)) Assert.True(File.Exists(page), "same code: kept");
            using (Open(2))
            {
                Assert.False(File.Exists(page), "other code: gone");
                Assert.True(File.Exists(Path.Combine(root, "pages", "b", "x")), "the other layer stays");
            }
        }
        finally
        {
            PageCache.DeleteTree(root);
        }
    }

    [Test]
    public static void FingerprintsFollowTheirOwnFiles()
    {
        Assert.Throws<ArgumentException>(() => Recipe.Of("Bake/NoSuchFile"));
        Assert.Equal(Recipe.Of("Bake/Maps/PmTiles", "Core/CubeMap"), Recipe.Of("Core/CubeMap", "Bake/Maps/PmTiles"));
        int[] all = [Recipe.Sentinel2, Recipe.Aerial, Recipe.Roads, Recipe.StreetLights, Recipe.TownLights, Recipe.Vegetation, Recipe.Heights, Recipe.Lidar, Recipe.Cities];
        Assert.Equal(all.Length, all.Distinct().Count());
        Assert.True(all.All(v => v >= 0 && Recipe.Version(v, 1) != Recipe.Version(v, 2) && Recipe.Version(v, 1) >= 0));
    }

    [Test]
    public static void TownLightsKeepTheirMeanAndDrawATileOnlyOnce()
    {
        var key = new PageKey(4, TownLightLayer.Level, 500, 510);
        var box = PageFootprint.LatLonBounds(key);
        // A grid of streets over every map tile in reach; each line runs past the tile's edges, as real ones do.
        int n = 1 << TownLightLayer.MapZoom;
        int X(double lon) => (int)Math.Floor((lon + 180) / 360 * n);
        int Y(double lat) => (int)Math.Floor((1 - Math.Asinh(Math.Tan(lat * Math.PI / 180)) / Math.PI) / 2 * n);
        var features = new List<MapFeature>();
        for (int at = 64; at < 4096; at += 128)
        {
            features.Add(Street((at, -80), (at, 4176)));
            features.Add(Street((-80, at), (4176, at)));
        }
        var tiles = new List<MapTile>();
        for (int y = Y(box.LatMax) - 1; y <= Y(box.LatMin) + 1; y++)
            for (int x = X(box.LonMin) - 1; x <= X(box.LonMax) + 1; x++) tiles.Add(new MapTile(TownLightLayer.MapZoom, x, y, 4096, features));
        byte[] rgba = TownLightLayer.Paint(key, tiles)!;
        double ratio = 0, low = 255, high = 0;
        for (int i = 0; i < rgba.Length; i += 4)
        {
            ratio += Math.Pow(rgba[i] / (double)rgba[i + 1], 2);
            (low, high) = (Math.Min(low, rgba[i + 1]), Math.Max(high, rgba[i + 1]));
        }
        Assert.Near(1, ratio / (rgba.Length / 4), 0.08);
        Assert.True(high / low < 1.25, $"an even grid has an even mean, also where map tiles meet ({low}..{high})");
        Assert.True(TownLightLayer.Paint(key, []) == null);

        static MapFeature Street(params (int X, int Y)[] line) => new(MapGeometry.Line, MapParts.Of(line), MapProperties.Of(("class", "residential")));
    }

    [Test]
    public static void TheFrontLaneGoesFirstAndStaysOnTheBakeThreads()
    {
        var threads = new Schedule.BakeThreads(1);
        using var gate = new ManualResetEventSlim();
        var order = new List<string>();
        Task first = threads.Run(() => { gate.Wait(); return 0; });
        Task[] slow = [.. Enumerable.Range(0, 5).Select(i => threads.Run(() => { lock (order) order.Add("page"); return i; }))];
        Task quick = threads.Front.Run(async () =>
        {
            string on = Thread.CurrentThread.Name!;
            await Task.Yield();
            lock (order) order.Add(Thread.CurrentThread.Name == on ? "building" : "wrong thread");
        });
        gate.Set();
        Task.WhenAll([first, quick, .. slow]).GetAwaiter().GetResult();
        Assert.Equal("building", order[0]);
        Assert.Equal(6, order.Count);
    }
}
