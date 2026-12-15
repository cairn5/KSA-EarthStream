namespace EarthStream.Core.Night;

/// <summary>
/// One level of NASA's night map round the camera: 4 x 4 tiles of 512 px, kept in a 2048 px image that is addressed
/// round and round, so moving on by a tile replaces one row or column and nothing else moves.
/// </summary>
/// <remarks>
/// The map is NASA GIBS' EPSG:4326 pyramid ("500m"): pixels of 0.5625 / 2^z degrees from 180 W, 90 N. Tile columns here are
/// unwrapped (they run on past 180 degrees), so the window has no seam at the date line. Level 2 is 5 tiles round the
/// world, the coarsest whose tiles close the circle. Same constants in mod/Shaders/EarthStream.glsl.
/// </remarks>
public readonly record struct NightWindow(int Level, int TileX0, int TileY0)
{
    public const int MinLevel = 2, MaxLevel = 7, Levels = MaxLevel - MinLevel + 1;
    public const int TileSize = 512, TilesPerEdge = 4, Size = TileSize * TilesPerEdge;

    /// <summary>Tiles from the window's edge to the camera before the window moves (it is 2 +- 0.5 right after).</summary>
    private const double Slack = 1.25;

    public static int TilesRound(int level) => 5 << (level - 2);
    public static double PixelsPerDegree(int level) => (640 << level) / 360.0;

    /// <summary>Position on the map, pixels: x from 180 W, y from the north pole.</summary>
    public static (double X, double Y) Pixel(int level, double lat, double lon)
    {
        double p = PixelsPerDegree(level);
        return ((lon + 180) * p, (90 - lat) * p);
    }

    /// <summary>The window for a camera, <paramref name="current"/> itself while the camera is well inside it.</summary>
    public static NightWindow Plan(int level, double lat, double lon, NightWindow? current)
    {
        var (x, y) = Pixel(level, lat, lon);
        double tx = x / TileSize, ty = y / TileSize;
        if (current is { } c)
        {
            double round = TilesRound(level);
            tx += Math.Round((c.TileX0 + TilesPerEdge / 2.0 - tx) / round) * round;
            double rx = tx - c.TileX0, ry = ty - c.TileY0;
            if (rx >= Slack && rx <= TilesPerEdge - Slack && ry >= Slack && ry <= TilesPerEdge - Slack) return c;
        }
        return new NightWindow(level, (int)Math.Floor(tx - 1.5), (int)Math.Floor(ty - 1.5));
    }

    /// <summary>The camera's position in the window, pixels from its top left corner.</summary>
    public (double X, double Y) Local(double lat, double lon)
    {
        var (x, y) = Pixel(Level, lat, lon);
        double round = TilesRound(Level) * TileSize;
        x += Math.Round(((TileX0 + TilesPerEdge / 2.0) * TileSize - x) / round) * round;
        return (x - TileX0 * TileSize, y - TileY0 * TileSize);
    }

    public bool Contains(int tileX, int tileY) =>
        tileX >= TileX0 && tileX < TileX0 + TilesPerEdge && tileY >= TileY0 && tileY < TileY0 + TilesPerEdge;

    public IEnumerable<(int X, int Y)> Tiles()
    {
        for (int y = 0; y < TilesPerEdge; y++)
            for (int x = 0; x < TilesPerEdge; x++)
                yield return (TileX0 + x, TileY0 + y);
    }

    /// <summary>Where a tile lies in the image, in tiles.</summary>
    public static (int X, int Y) Place(int tileX, int tileY) => (tileX & (TilesPerEdge - 1), tileY & (TilesPerEdge - 1));

    /// <summary>The image tile holding the window's top left corner, as one number for the shader: x + 4 y.</summary>
    public int Corner
    {
        get
        {
            var (x, y) = Place(TileX0, TileY0);
            return x + TilesPerEdge * y;
        }
    }
}
