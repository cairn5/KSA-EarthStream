using System.Runtime.CompilerServices;
using EarthStream.Core.Clutter;

namespace EarthStream.Core.Tests;

/// <summary>The shipped biome map and table (mod/Biomes), and the plant the placement shader picks from them (its C# twin).</summary>
public static class PlantBiomesTests
{
    private static readonly PlantBiomes Plants = PlantBiomes.Load(Path.Combine(Folder(), "..", "..", "mod", "Biomes"));
    private static string Folder([CallerFilePath] string file = "") => Path.GetDirectoryName(file)!;

    [Test]
    public static void TheMapKnowsPlaces()
    {
        Assert.Equal(8, Plants.At(28.6, -80.75), "Merritt Island");
        Assert.Equal(11, Plants.At(25.95, -97.35), "Boca Chica");
        Assert.Equal(1, Plants.At(51.5, -0.2), "London");
        Assert.Equal(7, Plants.At(24, 12), "Sahara");
        Assert.Equal(5, Plants.At(-4, -63), "Amazon");
        Assert.Equal(0, Plants.At(-85, 10), "Antarctica");
        Assert.Equal(Plants.At(10, 179.99), Plants.At(10, -180.01), "longitude wraps");
        Plants.At(90, 180);
        Plants.At(-90, -180);
    }

    private static (float Share, Dictionary<string, int> Count) Grow(double lat, double lon, ClutterFill fill, byte density, int kind, int photo = -1)
    {
        var dir = CubeMap.LatLonToDirection(lat, lon);
        int face = ClutterReplay.DirectionToCubemap((float)dir.X, (float)dir.Y, (float)dir.Z, out float u, out float v);
        int n = 240 << 13, w = 14 * 240, x0 = (int)(u * n) - w / 2, y0 = (int)(v * n) - w / 2;
        ClutterMask Full(byte r, byte g)
        {
            var data = new byte[w * w * 2];
            for (int i = 0; i < data.Length; i += 2) (data[i], data[i + 1]) = (r, g);
            return new ClutterMask(face, 13, x0, y0, w, w, data);
        }
        var regions = new List<ClutterRegion> { new(face, 13, x0, y0, w, w, 1, 1000, "veg", 1f, true) };
        var masks = new List<ClutterMask> { Full(density, ClutterRegion.PackCoverage(1, kind)) };
        if (photo >= 0)
        {
            regions.Add(new ClutterRegion(face, 13, x0, y0, w, w, 2, 100, "photo"));
            masks.Add(Full((byte)photo, 255));
        }
        float[] directory = ClutterDirectory.Build(regions, Plants);
        var names = fill == ClutterFill.Scrub ? Plants.Scrub : Plants.Forest;
        var count = new Dictionary<string, int>();
        double grown = 0;
        const int N = 20000;
        for (uint i = 0; i < N; i++)
        {
            float share = ClutterReplay.Fill(regions, masks, (float)dir.X, (float)dir.Y, (float)dir.Z, fill, directory, i * 7919, i * 104729, out int plant);
            grown += share;
            if (share > 0) count[names[plant]] = count.GetValueOrDefault(names[plant]) + 1;
        }
        return ((float)(grown / N), count.ToDictionary(c => c.Key, c => c.Value * 100 / N));
    }

    [Test]
    public static void EachBiomeGetsItsShares()
    {
        var (share, tall) = Grow(28.6, -80.75, ClutterFill.Forest, 250, 0);
        Assert.Near(1, share, 1e-4, "closed forest");
        Console.WriteLine("  Florida, tall trees %: " + string.Join(", ", tall.Select(t => $"{t.Key} {t.Value}")));
        Assert.True(tall.GetValueOrDefault("palm") is > 5 and <= 21, "palms are there, and at most a fifth");
        Assert.False(tall.ContainsKey("conifer_tree"), "no spruces in Florida");
        Assert.True(tall.Values.Sum() is >= 96 and <= 100);

        var (scrub, low) = Grow(25.95, -97.35, ClutterFill.Scrub, 0, 1);
        Assert.True(scrub is > 0.1f and < 0.4f, $"open salt ground at Boca Chica carries some scrub ({scrub})");
        Assert.True(low.ContainsKey("marsh_shrub") && !low.ContainsKey("palmetto"), "its own plants");
        Assert.Near(0, Grow(25.95, -97.35, ClutterFill.Scrub, 0, 0).Share, 1e-6, "none on sand, water or concrete");
        Assert.Near(0, Grow(25.95, -97.35, ClutterFill.Forest, 0, 1).Share, 1e-6, "and no trees");
        Assert.True(Grow(28.6, -80.75, ClutterFill.Forest, 180, 2).Count.Keys.SequenceEqual(["mangrove"]), "mangroves where the land cover says so");
        Assert.Near(0, Grow(-80, 10, ClutterFill.Forest, 250, 0).Share, 1e-6, "nothing grows on ice");
    }

    [Test]
    public static void ANewerPhotoClearsPlants()
    {
        Assert.Near(0, Grow(25.95, -97.35, ClutterFill.Scrub, 120, 1, photo: 0).Share, 1e-5, "concrete since the canopy map was made");
        Assert.Near(1, Grow(25.95, -97.35, ClutterFill.Scrub, 120, 1, photo: 120).Share, 0.05, "still green");
    }
}
