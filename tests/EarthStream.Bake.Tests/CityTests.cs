using EarthStream.Bake.Baking;
using EarthStream.Bake.Maps;
using EarthStream.Core.Buildings;

namespace EarthStream.Bake.Tests;

/// <summary>
/// Buildings out of map tiles. Fixtures/maps/buildings.pmtiles holds two real neighbouring Overture tiles near Mahia
/// (14/16288/10127 and the one east of it; release 2026-11-18.0, ODbL) with one building in both.
/// </summary>
public static class CityTests
{
    private const int X = 16288, Y = 10127;

    private static IRangeSource Open(string url) =>
        new LocalFileRangeSource(Path.Combine(AppContext.BaseDirectory, "Fixtures", "maps", "buildings.pmtiles"));

    private static IReadOnlyList<CityBuilding> Tile(int x) =>
        new CityTiles("maps").BuildingsAsync(x, Y, Open, CancellationToken.None).GetAwaiter().GetResult();

    [Test]
    public static void ABuildingAcrossAnEdgeIsInOneTileOnly()
    {
        var west = Tile(X);
        var east = Tile(X + 1);
        Assert.True(west.Count > 20 && east.Count > 150, $"{west.Count} and {east.Count} buildings");
        Assert.Equal(0, west.Select(b => b.Id).Intersect(east.Select(b => b.Id)).Count());
        // 220 features, one of them in both tiles; the smallest sheds are dropped.
        Assert.True(west.Count + east.Count is > 190 and <= 219, $"{west.Count + east.Count} in all");
    }

    [Test]
    public static void EveryBuildingHasASensibleSizeAndLiesInItsTile()
    {
        foreach (var b in Tile(X + 1))
        {
            Assert.True(b.HeightM is >= 2.2 and < 60, $"{b.Id} is {b.HeightM} m high");
            Assert.True(b.AreaM2 is >= 8 and < 20000, $"{b.Id} covers {b.AreaM2} m2");
            var (x, y) = CityGrid.Position(b.Centre.Lat, b.Centre.Lon);
            Assert.True((int)x == X + 1 && (int)y == Y, $"{b.Id} has its middle in the tile");
        }
    }

    [Test]
    public static void TheSameOnEveryRun()
    {
        var a = Tile(X + 1);
        var b = Tile(X + 1);
        for (int i = 0; i < a.Count; i++)
            Assert.True(a[i].Id == b[i].Id && a[i].HeightM == b[i].HeightM && a[i].Wall == b[i].Wall);
    }
}
