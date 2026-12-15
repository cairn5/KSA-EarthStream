using EarthStream.Bake.Baking;
using EarthStream.Bake.Maps;
using EarthStream.Core;

namespace EarthStream.Bake.Layers;

/// <summary>
/// Street lamps along the roads of the map (design 11 §5), at L13 (about 4.6 m texels): not imagery, but where the light of
/// NASA's 500 m night map belongs close up.
/// </summary>
/// <remarks>
/// Page format: R = square root of the lamp light on the ground (1 = under a motorway lamp), G = square root of its mean
/// within about 250 m, B = 0, A = 255. The shader multiplies NASA's brightness by light / mean, so a neighbourhood gives off
/// the same light as from orbit, and a country road without any in NASA's map stays dark. No data = no lit road near.
/// </remarks>
public sealed class StreetLightLayer(string? mapRoot = null) : IOnDemandLayer
{
    public const string LayerName = "ondemand_streetlights";
    public const int Level = 13;

    private static readonly HashSet<string> Keep = ["class", "subclass", "subtype", "road_surface", "road_flags", "rail_flags"];

    /// <summary>Texels beyond the page image whose lamps still count: the mean reaches that far.</summary>
    private const int Reach = 64;
    private const double LampTexels = 2.0;      // sigma of one lamp's pool of light, about 9 m
    private const int Cell = 8;                 // texels per cell of the mean
    private const double MeanCells = 3.5;       // its sigma, about 130 m

    private readonly MapTiles _tiles = new("transportation", "segment", Keep, mapRoot);

    public string Name => LayerName;
    public string CacheGroup => MapTiles.CacheGroup; // the same archive as the roads
    public int MinLevel => Level;
    public int MaxLevel => Level;
    public int Priority => 0;
    public int BakeVersion => 1;
    public string Attribution => "Street lights: " + MapTiles.Attribution;

    public bool MayCover(PageKey key)
    {
        if (key.Level != Level) return false;
        double n = key.PagesPerEdge;
        return Math.Abs(CubeMap.FaceUvToDirection(key.Face, (key.X + 0.5) / n, (key.Y + 0.5) / n).Z) < 0.996; // Web Mercator ends at 85 degrees
    }

    public async Task<BakedPage?> BakeAsync(PageKey key, IBakeContext context, CancellationToken ct)
    {
        if (!MayCover(key)) return null;
        var box = PageFootprint.LatLonBounds(key);
        double lat = 0.004, lon = 0.004 / Math.Max(0.08, Math.Cos(Math.Max(Math.Abs(box.LatMin), Math.Abs(box.LatMax)) * Math.PI / 180));
        var wide = new LatLonBox(box.LatMin - lat, box.LatMax + lat, box.LonMin - lon, box.LonMax + lon);
        var tiles = await _tiles.TilesAsync(wide, context.Open, ct);
        ct.ThrowIfCancellationRequested();
        var rgba = Paint(key, RoadLayer.Collect(key, tiles, Reach));
        if (rgba == null) return null;
        var (blob, constant) = PageBaker.Blob(rgba);
        return new BakedPage(key, rgba, blob, constant);
    }

    /// <summary>Lamp spacing in metres and brightness by road rank (<see cref="RoadLayer.StyleOf"/>); null = not lit.</summary>
    internal static (double SpacingM, float Light)? LampsOf(RoadLayer.Style style) =>
        style.Surface != RoadLayer.Surface.Asphalt ? null : style.Rank switch
        {
            >= 11 => (45, 1f),
            >= 9 => (38, 0.85f),
            8 => (38, 0.65f),
            7 => (42, 0.45f),
            6 => (60, 0.25f),
            _ => null,
        };

    /// <summary>The page's texels, or null without a lamp in reach.</summary>
    internal static byte[]? Paint(PageKey key, IReadOnlyList<RoadLayer.Line> lines)
    {
        const int size = PageLayout.PageSize, cells = (size + 2 * Reach) / Cell;
        double n = key.PagesPerEdge, texel = CubeMap.TexelSize(key.Level, (key.X + 0.5) / n, (key.Y + 0.5) / n);
        var light = new float[size * size];
        var sum = new float[cells * cells];
        bool any = false;
        foreach (var line in lines)
        {
            if (LampsOf(line.Style) is not { } lamps) continue;
            double step = lamps.SpacingM / texel, next = step / 2;
            for (int i = 1; i < line.Points.Length; i++)
            {
                var (a, b) = (line.Points[i - 1], line.Points[i]);
                double dx = b.X - a.X, dy = b.Y - a.Y, length = Math.Sqrt(dx * dx + dy * dy);
                for (; next < length; next += step)
                {
                    double t = next / length;
                    Lamp(a.X + dx * t, a.Y + dy * t, lamps.Light);
                }
                next -= length;
            }
        }
        if (!any) return null;

        Blur(sum, cells);
        var rgba = new byte[PageLayout.PageBytes];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                int p = (y * size + x) * 4;
                rgba[p] = Root(light[y * size + x]);
                rgba[p + 1] = Root(Mean(x, y));
                rgba[p + 3] = 255;
            }
        return rgba;

        void Lamp(double x, double y, float strength)
        {
            int cx = (int)Math.Floor((x + Reach) / Cell), cy = (int)Math.Floor((y + Reach) / Cell);
            if ((uint)cx >= cells || (uint)cy >= cells) return;
            any = true;
            sum[cy * cells + cx] += (float)(strength * 2 * Math.PI * LampTexels * LampTexels / (Cell * Cell)); // its light over the cell
            const double far = 3 * LampTexels;
            int x0 = Math.Max(0, (int)Math.Ceiling(x - far)), x1 = Math.Min(size - 1, (int)Math.Floor(x + far));
            int y0 = Math.Max(0, (int)Math.Ceiling(y - far)), y1 = Math.Min(size - 1, (int)Math.Floor(y + far));
            for (int j = y0; j <= y1; j++)
                for (int i = x0; i <= x1; i++)
                    light[j * size + i] += (float)(strength * Math.Exp(-((i - x) * (i - x) + (j - y) * (j - y)) / (2 * LampTexels * LampTexels)));
        }

        float Mean(int x, int y)
        {
            double gx = (x + Reach + 0.5) / Cell - 0.5, gy = (y + Reach + 0.5) / Cell - 0.5;
            return GroundFields.Bilinear(sum, cells, cells, gx, gy);
        }
    }

    private static byte Root(float x) => (byte)Math.Round(Math.Sqrt(Math.Clamp(x, 0f, 1f)) * 255);

    /// <summary>Gaussian blur, both ways; nothing comes in from outside.</summary>
    private static void Blur(float[] field, int n)
    {
        int r = (int)Math.Ceiling(2.5 * MeanCells);
        var w = new float[2 * r + 1];
        for (int i = -r; i <= r; i++) w[i + r] = (float)Math.Exp(-i * i / (2 * MeanCells * MeanCells));
        float total = w.Sum();
        var half = new float[n * n];
        for (int pass = 0; pass < 2; pass++)
        {
            var (from, to) = pass == 0 ? (field, half) : (half, field);
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    float s = 0;
                    for (int i = -r; i <= r; i++)
                    {
                        int sx = pass == 0 ? x + i : x, sy = pass == 0 ? y : y + i;
                        if ((uint)sx < n && (uint)sy < n) s += w[i + r] * from[sy * n + sx];
                    }
                    to[y * n + x] = s / total;
                }
        }
    }
}
