namespace EarthStream.Core.Buildings;

/// <summary>Which building belongs to which block, on the zoom 14 Web Mercator grid of the map tiles.</summary>
public static class CityGrid
{
    public const int Zoom = 14;

    /// <summary>Blocks that are not a quarter of a tile.</summary>
    public const int Landmarks = -2, Large = -1;

    /// <summary>All the small buildings of a tile at once, to be seen from afar.</summary>
    public const int SmallTile = -5;

    /// <summary>Position in tiles: x from 180 W, y down from 85 N.</summary>
    public static (double X, double Y) Position(double lat, double lon)
    {
        const int n = 1 << Zoom;
        return ((lon + 180) / 360 * n, (1 - Math.Asinh(Math.Tan(lat * Math.PI / 180)) / Math.PI) / 2 * n);
    }

    public static LatLon At(double x, double y)
    {
        const int n = 1 << Zoom;
        return new LatLon(Math.Atan(Math.Sinh(Math.PI * (1 - 2 * y / n))) * 180 / Math.PI, x / n * 360 - 180);
    }

    /// <summary>
    /// The buildings of one block of a tile. <see cref="Landmarks"/>: the biggest of the large ones, at most
    /// <paramref name="landmarksPerKm2"/> a square kilometre. <see cref="Large"/>: the large ones after those, up to
    /// <paramref name="largePerKm2"/>. Quarter 0..3 (right = 1, lower = 2): every other one with its middle there.
    /// <see cref="SmallTile"/>: those of all four.
    /// </summary>
    public static List<CityBuilding> Select(IReadOnlyList<CityBuilding> tile, int x, int y, int quarter, int landmarksPerKm2 = 40, int largePerKm2 = 160)
    {
        double side = 2 * Math.PI * CubeMap.EarthRadiusMeters / 1000 * Math.Cos(At(x, y + 0.5).Lat * Math.PI / 180) / (1 << Zoom);
        int first = (int)Math.Ceiling(side * side * landmarksPerKm2), most = (int)Math.Ceiling(side * side * largePerKm2);
        List<CityBuilding> large = [.. tile.Where(b => b.Large).OrderByDescending(b => b.AreaM2 * b.HeightM).ThenBy(b => b.Id, StringComparer.Ordinal).Take(most)];
        if (quarter == Landmarks) return [.. large.Take(first)];
        if (quarter == Large) return [.. large.Skip(first)];
        var drawn = new HashSet<CityBuilding>(large, ReferenceEqualityComparer.Instance);
        return [.. tile.Where(b => !drawn.Contains(b) && (quarter == SmallTile || QuarterOf(b) == quarter))];

        int QuarterOf(CityBuilding b)
        {
            var (px, py) = Position(b.Centre.Lat, b.Centre.Lon);
            return (px - x >= 0.5 ? 1 : 0) + (py - y >= 0.5 ? 2 : 0);
        }
    }

    /// <summary>Roof colours in the order of the texture's cells (tools/buildings/make_city_atlas.py, ROOFS), sRGB.</summary>
    public static readonly (int R, int G, int B)[] Roofs =
    [
        (58, 58, 60), (78, 78, 80), (98, 98, 99), (118, 117, 116), (138, 137, 135), (158, 156, 153), (180, 178, 174), (204, 203, 200),
        (112, 62, 48), (132, 74, 56), (150, 88, 66), (166, 104, 80), (182, 124, 98), (196, 146, 120), (124, 84, 70), (146, 108, 92),
        (78, 64, 52), (98, 82, 66), (118, 100, 82), (140, 122, 100), (162, 144, 120), (184, 168, 144), (204, 190, 166), (222, 212, 192),
        (62, 74, 88), (84, 98, 114), (112, 126, 140), (70, 86, 70), (96, 112, 94), (150, 60, 52), (228, 228, 226), (240, 240, 238),
    ];

    public static int NearestRoof(int r, int g, int b)
    {
        int best = 0, least = int.MaxValue;
        for (int i = 0; i < Roofs.Length; i++)
        {
            int dr = Roofs[i].R - r, dg = Roofs[i].G - g, db = Roofs[i].B - b, d = dr * dr + dg * dg + db * db;
            if (d < least) (best, least) = (i, d);
        }
        return best;
    }
}
