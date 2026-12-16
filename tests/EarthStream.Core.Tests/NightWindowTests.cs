using EarthStream.Core.Night;

namespace EarthStream.Core.Tests;

public static class NightWindowTests
{
    /// <summary>What the shader does: from the camera's place in the window and an angle to an image pixel.</summary>
    private static (double X, double Y) Image(NightWindow w, double lat0, double lon0, double lat, double lon)
    {
        var (x, y) = w.Local(lat0, lon0);
        double d = lon - lon0;
        d -= 360 * Math.Round(d / 360);
        double px = x + d * NightWindow.PixelsPerDegree(w.Level), py = y + (lat0 - lat) * NightWindow.PixelsPerDegree(w.Level);
        Assert.True(px >= 0 && px < NightWindow.Size && py >= 0 && py < NightWindow.Size, "in the window");
        return ((px + (w.Corner & 3) * NightWindow.TileSize) % NightWindow.Size, (py + (w.Corner >> 2) * NightWindow.TileSize) % NightWindow.Size);
    }

    [Test]
    public static void EveryPlaceIsReadFromItsOwnTile()
    {
        var random = new Random(5);
        for (int i = 0; i < 4000; i++)
        {
            int level = random.Next(NightWindow.MinLevel, NightWindow.MaxLevel + 1);
            double lat0 = random.NextDouble() * 170 - 85, lon0 = random.NextDouble() * 360 - 180;
            double reach = 600 / NightWindow.PixelsPerDegree(level);
            double lat = lat0 + (random.NextDouble() * 2 - 1) * reach, lon = lon0 + (random.NextDouble() * 2 - 1) * reach;
            if (Math.Abs(lat) > 90) continue;
            if (lon > 180) lon -= 360;
            if (lon < -180) lon += 360;
            NightWindow w = NightWindow.Plan(level, lat0, lon0, null);
            var (ix, iy) = Image(w, lat0, lon0, lat, lon);
            // The tile GIBS would serve for that place, and the pixel in it.
            var (mx, my) = NightWindow.Pixel(level, lat, lon);
            int round = NightWindow.TilesRound(level);
            var tile = w.Tiles().Single(t => ((t.X % round + round) % round, t.Y) == (Math.Min((int)(mx / 512), round - 1), (int)(my / 512)));
            var (px, py) = NightWindow.Place(tile.X, tile.Y);
            Assert.Near(px * 512 + mx % 512, ix, 1e-3);
            Assert.Near(py * 512 + my % 512, iy, 1e-3);
        }
    }

    [Test]
    public static void TheWindowFollowsAndDoesNotJumpAtTheDateLine()
    {
        NightWindow w = NightWindow.Plan(7, 10, 179.0, null);
        int moves = 0, before = w.TileX0;
        for (double lon = 179.0; lon < 190; lon += 0.05)
        {
            NightWindow next = NightWindow.Plan(7, 10, lon > 180 ? lon - 360 : lon, w);
            if (next == w) continue;
            Assert.Equal(1, next.TileX0 - w.TileX0); // a column at a time
            w = next;
            moves++;
        }
        Assert.True(moves is >= 4 and <= 6, $"{moves} moves in 11 degrees of 2.25 degree tiles");
        Assert.Equal(before + moves, w.TileX0);
        Assert.True(NightWindow.Plan(7, 10, -170.2, w) == w, "and stays put while the camera does");
    }
}
