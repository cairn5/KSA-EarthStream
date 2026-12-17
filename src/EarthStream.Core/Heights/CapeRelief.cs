using System.Buffers.Binary;
using System.IO.Compression;

namespace EarthStream.Core.Heights;

/// <summary>The Cape launch surface is part of the terrain. Keep the surveyed trench open north and south
/// of the launch point. A height field can only describe the upper surface underneath the level deck.</summary>
public static class CapeRelief
{
    private const int Half = 240, Width = 2 * Half + 1;
    public const double DeckHeight = 14.1;
    private static readonly Vec3d Up = PadGround.CapeDirection;
    private static readonly Vec3d East = Vec3d.Cross(new Vec3d(0, 0, 1), Up).Normalized();
    private static readonly Vec3d North = Vec3d.Cross(Up, East);

    public static DynamicHeightLayer Create(int priority, double datumOffset)
    {
        using var source = typeof(CapeRelief).Assembly.GetManifestResourceStream("CapeNavd88")
            ?? throw new InvalidDataException("Missing LC-39A survey");
        using var stream = new GZipStream(source, CompressionMode.Decompress);
        byte[] grid = new byte[Width * Width * 2];
        stream.ReadExactly(grid);
        double Metres(int i) => BinaryPrimitives.ReadInt16LittleEndian(grid.AsSpan(i * 2, 2)) * .01 + datumOffset;
        double Surface(double east, double north)
        {
            double x = Half + east, y = Half - north;
            int i = (int)y * Width + (int)x;
            double dx = x - (int)x, dy = y - (int)y;
            double h = (Metres(i)*(1-dx) + Metres(i+1)*dx)*(1-dy)
                     + (Metres(i+Width)*(1-dx) + Metres(i+Width+1)*dx)*dy;

            // Regularise the two mouths where survey interpolation bridges the cut.
            // North lip flares as it reaches grade. South outlet climbs back to the apron.
            double width = 8 + Math.Clamp((north-50)*.45, 0, 10);
            double cut = Fade(Math.Abs(east), width, width+2) * Fade(-north, 43, 71) * Fade(north, 70, 85);
            h += (Math.Min(h, 1.45 + datumOffset)-h)*cut;
            double deck = Fade(Math.Max(Math.Abs(east)-4, Math.Abs(north)), 16, 19);
            return h + (DeckHeight-h)*deck;
        }

        var pages = new Dictionary<PageKey, byte[]>();
        const int first = 13, last = 15;
        for (int level = first; level <= last; level++)
        {
            var centre = PageKey.FromDirection(Up, level);
            int n = centre.PagesPerEdge;
            // The smallest page here spans >250 m. Include extra neighbours for gutters.
            for (int j = centre.Y-2; j <= centre.Y+2; j++)
            for (int i = centre.X-2; i <= centre.X+2; i++)
            {
                var dir = CubeMap.FaceUvToDirection(centre.Face, (i+.5)/n, (j+.5)/n);
                if ((dir-Up).Length * CubeMap.EarthRadiusMeters > 239 + 1.6*CubeMap.EarthRadiusMeters/n) continue;
                byte[]? page = null;
                for (int y = 0; y < PageLayout.PageSize; y++)
                for (int x = 0; x < PageLayout.PageSize; x++)
                {
                    double u = (i + (x-PageLayout.Gutter+.5)/PageLayout.PayloadSize)/n;
                    double v = (j + (y-PageLayout.Gutter+.5)/PageLayout.PayloadSize)/n;
                    var p = (CubeMap.FaceUvToDirection(centre.Face, u, v)-Up)*CubeMap.EarthRadiusMeters;
                    double coverage = Fade(p.Length, 180, 239);
                    if (coverage <= 0) continue;
                    page ??= new byte[PageLayout.PageBytes];
                    double h = Surface(Vec3d.Dot(p, East), Vec3d.Dot(p, North));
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
