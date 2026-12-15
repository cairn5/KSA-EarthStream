using EarthStream.Bake.Maps;
using EarthStream.Core;
using EarthStream.Core.Buildings;

namespace EarthStream.Bake.Tests;

public static class RoofPainterTests
{
    private const int X = 3800, Y = 6700, Size = 512;

    /// <summary>Photos whose red and green are a slow function of the place itself, so any shift shows.</summary>
    private sealed class Photos(Func<PageKey, bool> has) : IRoofPhotos
    {
        public int Reads;
        public int MaxLevel => 16;
        public int MinLevel => 13;
        public bool Has(PageKey key) => has(key);

        public bool Read(PageKey key, byte[] rgba)
        {
            Reads++;
            for (int y = 0; y < PageLayout.PageSize; y++)
                for (int x = 0; x < PageLayout.PageSize; x++)
                {
                    double n = key.PagesPerEdge, u = (key.X + (x + 0.5 - PageLayout.Gutter) / PageLayout.PayloadSize) / n, v = (key.Y + (y + 0.5 - PageLayout.Gutter) / PageLayout.PayloadSize) / n;
                    var (lat, lon) = CubeMap.DirectionToLatLon(CubeMap.FaceUvToDirection(key.Face, u, v));
                    var (r, g) = Colour(lat, lon);
                    int o = (y * PageLayout.PageSize + x) * 4;
                    (rgba[o], rgba[o + 1], rgba[o + 2], rgba[o + 3]) = (r, g, (byte)(key.Level * 10), 255);
                }
            return true;
        }
    }

    private static (byte R, byte G) Colour(double lat, double lon)
    {
        var (x, y) = CityGrid.Position(lat, lon);
        return ((byte)Math.Clamp(40 + 160 * (x - X), 0, 255), (byte)Math.Clamp(40 + 160 * (y - Y), 0, 255));
    }

    private static CityBuilding House(double x0, double y0, double x1, double y1) =>
        new("h", [[CityGrid.At(X + x0, Y + y0), CityGrid.At(X + x1, Y + y0), CityGrid.At(X + x1, Y + y1), CityGrid.At(X + x0, Y + y1)]], 6, WallStyle.House, false)
        {
            AreaM2 = 100, Centre = CityGrid.At(X + (x0 + x1) / 2, Y + (y0 + y1) / 2),
        };

    [Test]
    public static void ThePhotoLiesWhereTheRoofsLookForIt()
    {
        var photos = new Photos(_ => true);
        var painter = new RoofPainter();
        var rgba = painter.PaintRgba(X, Y, Size, [], _ => 0, photos).ToArray();
        for (int y = 3; y < Size; y += 37)
            for (int x = 3; x < Size; x += 37)
            {
                LatLon at = CityGrid.At(X - CityMesh.RoofMargin + (x + 0.5) / Size * (1 + 2 * CityMesh.RoofMargin), Y - CityMesh.RoofMargin + (y + 0.5) / Size * (1 + 2 * CityMesh.RoofMargin));
                var (u, v) = CityMesh.RoofTexture(at.Lat, at.Lon, X, Y);
                Assert.Near(x + 0.5, u * Size, 1e-6);
                Assert.Near(y + 0.5, v * Size, 1e-6);
                var (r, g) = Colour(at.Lat, at.Lon);
                Assert.Near(r, rgba[(y * Size + x) * 4], 2);
                Assert.Near(g, rgba[(y * Size + x) * 4 + 1], 2);
            }
        Assert.Near(1, RoofPainter.Coverage(X, Y, Size, photos), 1e-9);
        Assert.True(photos.Reads < 120, $"{photos.Reads} pages decoded: each once or little more");
    }

    [Test]
    public static void WithoutAPhotoARoofHasItsPaletteColour()
    {
        var none = new Photos(_ => false);
        var rgba = new RoofPainter().PaintRgba(X, Y, Size, [House(0.2, 0.2, 0.3, 0.3), House(0.6, 0.6, 0.62, 0.62)], b => b.Centre.Lat > CityGrid.At(X, Y + 0.5).Lat ? 8 : 24, none).ToArray();
        foreach (var (at, cell) in new[] { (0.25, 8), (0.61, 24) })
        {
            int t = (int)((at + CityMesh.RoofMargin) / (1 + 2 * CityMesh.RoofMargin) * Size), o = (t * Size + t) * 4;
            Assert.Equal((byte)CityGrid.Roofs[cell].R, rgba[o]);
            Assert.Equal((byte)CityGrid.Roofs[cell].B, rgba[o + 2]);
        }
        Assert.Near(0, RoofPainter.Coverage(X, Y, Size, none), 1e-9);
    }

    [Test]
    public static void CoarserPhotoFillsInAndCountsForLess()
    {
        int want = RoofPainter.WantedLevel(Y, 2048, new Photos(_ => true));
        Assert.True(want is 15 or 16, $"a near texture wants L{want}");
        var coarse = new Photos(k => k.Level == 13);
        double coverage = RoofPainter.Coverage(X, Y, 2048, coarse);
        Assert.Near(1.0 / (want - 12), coverage, 1e-9);
        var rgba = new RoofPainter().PaintRgba(X, Y, Size, [], _ => 0, coarse);
        Assert.Equal((byte)130, rgba[(Size / 2 * Size + Size / 2) * 4 + 2]);
    }
}
