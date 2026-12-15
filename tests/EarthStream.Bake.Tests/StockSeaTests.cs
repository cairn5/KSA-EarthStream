using EarthStream.Bake.Layers;

namespace EarthStream.Bake.Tests;

/// <summary>
/// The game's Earth_Height.ktx2 read in place (<see cref="StockSea"/>), against the values tools/baker's
/// <c>heights.StockHeights</c> (numpy, the same file) gives at the same points. Skipped where the game is not installed.
/// </summary>
public static class StockSeaTests
{
    public const string GameDir = @"C:\Program Files\Ahwoo\Games\Kitten Space Agency";

    [Test]
    public static void StockHeightsMatchThePythonReader()
    {
        string path = Path.Combine(Environment.GetEnvironmentVariable("ES_KSA_DIR") ?? GameDir, StockSea.RelativePath);
        if (!File.Exists(path))
        {
            Console.WriteLine($"      skipped: {path} not found (set ES_KSA_DIR)");
            return;
        }
        using var stock = StockSea.TryOpen(path, out string? error);
        Assert.True(stock != null, error);
        // (lat, lon, metres from heights.StockHeights().metres, bilinear)
        (double Lat, double Lon, double M)[] points =
        [
            (25.9967, -97.16, 10.8), (25.9967, -97.08, -13.7), (25.9967, -96.80, -30.5),   // Starbase, out to sea
            (28.32, -80.62, 11.6), (28.32, -80.58, -0.9), (28.32, -80.50, -4.1),           // Cocoa Beach
            (42.0, -81.5, 163.1),                                                           // Lake Erie: stock land
            (25.5, -94.0, -3506.9),                                                         // Gulf, deep
        ];
        foreach (var (lat, lon, m) in points)
        {
            float h = stock!.HeightAt(lat, lon);
            Console.WriteLine($"      {lat:F4}, {lon:F3}: {h:F1} m (python {m:F1})");
            Assert.Near(m, h, 0.15, $"stock height at {lat}, {lon}");
        }
        Assert.Equal(1f, stock!.LandFraction(42.0, -81.5), "Lake Erie is stock land");
        Assert.Equal(0f, stock.LandFraction(25.5, -94.0), "the deep Gulf is stock sea");
        float coast = stock.LandFraction(25.9967, -97.12);
        Assert.True(coast > 0f && coast < 1f, $"Starbase's stock coast should be partly land 4 km offshore ({coast:F2})");
    }

    [Test]
    public static void MissingFileIsNoStock()
    {
        Assert.True(StockSea.TryOpen(Path.Combine(Path.GetTempPath(), "no-such-earth-height.ktx2"), out string? error) == null);
        Assert.True(error != null && error.Contains("not found"));
    }
}
