using System.Buffers.Binary;
using System.IO.Compression;

namespace EarthStream.Core.Heights;

/// <summary>North-up metre grid centred 64 m south of the marker. The bridge is a
/// separate support for vehicles and is never rasterized into the terrain.</summary>
public static class CapeRelief
{
    public const int Half = 511, Width = 2 * Half + 1, SouthOffset = 64;
    public const double DeckHeight = 14.1;
    private static readonly byte[] Grid = Load("CapeNavd88");
    private static readonly Vec3d Up = PadGround.CapeDirection;
    private static readonly Vec3d East = Vec3d.Cross(new Vec3d(0, 0, 1), Up).Normalized();
    private static readonly Vec3d North = Vec3d.Cross(Up, East);

    private static byte[] Load(string name)
    {
        using var source = typeof(CapeRelief).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException("Missing LC-39A survey");
        using var stream = new GZipStream(source, CompressionMode.Decompress);
        byte[] grid = new byte[Width * Width * 2];
        stream.ReadExactly(grid);
        return grid;
    }

    private static double Metres(int i) => Metres(Grid, i);
    private static double Metres(byte[] grid, int i) => BinaryPrimitives.ReadInt16LittleEndian(grid.AsSpan(i * 2, 2)) * .01;

    public static double Survey(double east, double north)
    {
        double x = Half + east, y = Half - SouthOffset - north;
        if (!(x >= 0 && x <= Width-1 && y >= 0 && y <= Width-1))
            throw new ArgumentOutOfRangeException(nameof(east));
        int col = Math.Min((int)x, Width-2), row = Math.Min((int)y, Width-2);
        int i = row * Width + col;
        double dx = x-col, dy = y-row;
        return (Metres(i)*(1-dx) + Metres(i+1)*dx)*(1-dy)
             + (Metres(i+Width)*(1-dx) + Metres(i+Width+1)*dx)*dy;
    }

    /// <summary>The survey as the terrain mesh shows it, for one header tile below its metadata row; no dependence on movable clip windows.
    /// Under the model of the mound (tools/buildings/esbuildings/cape_plate.py) it lies lower, so that the two never show through each
    /// other. Everything that stands or collides uses <see cref="Survey"/>, which is the measured ground.</summary>
    public static void WriteSurvey(Span<byte> rgba, double datumOffset)
    {
        byte[] drawn = Load("CapeDrawn");
        for (int i = 0; i < Width*Width; i++)
            HeightCodec.Write(rgba.Slice(i*4,4), HeightCodec.Encode(Metres(drawn, i)+datumOffset,1));
    }

    private static double InteriorMargin(Vec3d direction)
    {
        var delta = (direction - Up)*CubeMap.EarthRadiusMeters;
        if (Vec3d.Dot(delta,delta) > 750*750) return double.NegativeInfinity;
        double east = Vec3d.Dot(delta, East), north = Vec3d.Dot(delta, North);
        return 480 - Math.Max(Math.Abs(east),Math.Abs(north+SouthOffset));
    }

    public static bool TryInterior(Vec3d direction, out double height)
    {
        height = 0;
        // Not "< 0": while a save loads, the game asks about a craft that has no position yet (NaN).
        if (!(InteriorMargin(direction) >= 0)) return false;
        var delta = (direction - Up)*CubeMap.EarthRadiusMeters;
        height = Survey(Vec3d.Dot(delta,East),Vec3d.Dot(delta,North));
        return true;
    }

    public static bool OnBridge(Vec3d direction)
    {
        var delta = (direction - Up)*CubeMap.EarthRadiusMeters;
        return Vec3d.Dot(delta,delta) <= 320 && Math.Abs(Vec3d.Dot(delta,East)) <= 8
            && Math.Abs(Vec3d.Dot(delta,North)) <= 16;
    }

    public static DynamicHeightLayer Create(int priority, double datumOffset)
    {
        var pages = new Dictionary<PageKey, byte[]>();
        const int first = 13, last = 15;
        for (int level = first; level <= last; level++)
        {
            var centre = PageKey.FromDirection(Up, level);
            int n = centre.PagesPerEdge;
            // The smallest page here spans >250 m. Include extra neighbours for gutters.
            for (int j = centre.Y-4; j <= centre.Y+4; j++)
            for (int i = centre.X-4; i <= centre.X+4; i++)
            {
                var dir = CubeMap.FaceUvToDirection(centre.Face, (i+.5)/n, (j+.5)/n);
                if ((dir-Up).Length * CubeMap.EarthRadiusMeters > 775 + 1.6*CubeMap.EarthRadiusMeters/n) continue;
                byte[]? page = null;
                for (int y = 0; y < PageLayout.PageSize; y++)
                for (int x = 0; x < PageLayout.PageSize; x++)
                {
                    double u = (i + (x-PageLayout.Gutter+.5)/PageLayout.PayloadSize)/n;
                    double v = (j + (y-PageLayout.Gutter+.5)/PageLayout.PayloadSize)/n;
                    var p = (CubeMap.FaceUvToDirection(centre.Face, u, v)-Up)*CubeMap.EarthRadiusMeters;
                    double east = Vec3d.Dot(p, East), north = Vec3d.Dot(p, North);
                    double coverage = Fade(Math.Max(Math.Abs(east), Math.Abs(north+SouthOffset)), 480, Half);
                    if (coverage <= 0) continue;
                    page ??= new byte[PageLayout.PageBytes];
                    double h = Survey(east,north) + datumOffset;
                    HeightCodec.Write(page.AsSpan((y*PageLayout.PageSize+x)*4, 4), HeightCodec.Encode(h, coverage));
                }
                if (page != null) pages.Add(new PageKey(centre.Face, level, i, j), page);
            }
        }
        var layer = new DynamicHeightLayer("lc39a_relief", first, last, priority, key => pages.GetValueOrDefault(key));
        layer.Publish(pages.Keys);
        return layer;
    }

    private static double Fade(double value, double start, double end)
    {
        double t = Math.Clamp((value-start)/(end-start), 0, 1);
        return 1 - t*t*(3-2*t);
    }
}
