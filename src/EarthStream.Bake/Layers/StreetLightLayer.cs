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
/// within about 250 m, at least <see cref="Here"/>, B = 0, A = 255. The shader multiplies NASA's brightness by light / mean, so a neighbourhood gives off
/// the same light as from orbit, and a country road without any in NASA's map stays dark. No data = no lit road near.
/// <para>What keeps the streets from looking like strings of fairy lights: lamps stand at the kerb, on one side, in turn or
/// on both by the road's width; their pools are long along the road and run into each other, as real ones are laid out to
/// do; spacing and brightness vary from lamp to lamp and from neighbourhood to neighbourhood, and some are out; roads close
/// together share their lamps, so junctions do not clot. And streets are only about a third of a city's light seen from above
/// (Kuechly et al. 2012, Berlin): the larger part is spread over the yards and buildings beside them, which leaves parks and
/// rivers dark.</para>
/// </remarks>
public sealed class StreetLightLayer(string? mapRoot = null) : IOnDemandLayer
{
    public const string LayerName = "ondemand_streetlights";
    public const int Level = 13;

    private static readonly HashSet<string> Keep = ["class", "subclass", "subtype", "road_surface", "road_flags", "rail_flags"];

    /// <summary>Texels beyond the page image whose lamps still count: the mean reaches that far.</summary>
    private const int Reach = 64;
    private const int Cell = 8;                 // texels per cell of the mean
    private const double MeanCells = 3.5;       // its sigma, about 130 m
    private const int Pad = 32;                 // texels round the page image that are painted too, for the spread light
    private const double BesideM = 38;          // sigma of the spread light
    private const float StreetShare = 0.42f;
    /// <summary>Least G of a page: "the map is here, and this is a dark place", where 0 means no map.</summary>
    public const byte Here = 8;

    private readonly MapTiles _tiles = new("transportation", "segment", Keep, mapRoot);

    public string Name => LayerName;
    public string CacheGroup => MapTiles.CacheGroup; // the same archive as the roads
    public int MinLevel => Level;
    public int MaxLevel => Level;
    public int Priority => 0;
    public int BakeVersion => Recipe.Version(Recipe.StreetLights, 1);
    public int CodeVersion => Code;
    public static int Code => Recipe.StreetLights;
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

    /// <summary>A lamp: where on the page (texels of its payload), and how bright (1 = a motorway's).</summary>
    public readonly record struct Lamp(double X, double Y, float Light);

    /// <summary>The lamps that stand on a page, the very ones whose light is painted on it.</summary>
    public async Task<IReadOnlyList<Lamp>> LampsAsync(PageKey key, Func<string, IRangeSource> open, CancellationToken ct)
    {
        var lamps = new List<Lamp>();
        if (!MayCover(key)) return lamps;
        var tiles = await _tiles.TilesAsync(PageFootprint.LatLonBounds(key), open, ct);
        Paint(key, RoadLayer.Collect(key, tiles, Reach), lamps);
        return lamps;
    }

    // Each bake thread keeps its own: at 600 KB a piece, new ones for every page would bring on garbage collections.
    [ThreadStatic] private static float[]? _light, _beside, _half;

    private enum Side { One, InTurn, Both }

    /// <summary>Metres between lamps along the road, brightness, and pool width across, by road rank (<see cref="RoadLayer.StyleOf"/>); null = not lit.</summary>
    private static (double SpacingM, float Light, double AcrossM, Side Side)? LampsOf(RoadLayer.Style style) =>
        style.Surface != RoadLayer.Surface.Asphalt ? null : style.Rank switch
        {
            >= 11 => (42, 1f, 9, Side.Both),
            >= 9 => (36, 0.8f, 8, Side.InTurn),
            8 => (38, 0.6f, 7, Side.InTurn),
            7 => (44, 0.4f, 6, Side.One),
            6 => (70, 0.2f, 6, Side.One),
            _ => null,
        };

    /// <summary>The page's texels, or null without a lamp in reach.</summary>
    /// <param name="lamps">Set: gets the lamps, and nothing is painted.</param>
    internal static byte[]? Paint(PageKey key, IReadOnlyList<RoadLayer.Line> lines, List<Lamp>? lamps = null)
    {
        const int size = PageLayout.PageSize, cells = (size + 2 * Reach) / Cell;
        double n = key.PagesPerEdge, texel = CubeMap.TexelSize(key.Level, (key.X + 0.5) / n, (key.Y + 0.5) / n);
        const int wide = size + 2 * Pad;
        float[] light = _light ??= new float[wide * wide], beside = _beside ??= new float[wide * wide];
        Array.Clear(light);
        var sum = new float[cells * cells];
        var taken = new Dictionary<(int, int), List<(double X, double Y, double Keep)>>(); // lamps by 8-texel square
        bool any = false;
        // Main roads first: a lamp of a lesser road too near one that stands is left out. Nothing here may depend on the
        // page, or its neighbour would set other lamps along the shared edge: hence the line's own point count and lamp
        // number as the seed, and noise over the whole face.
        foreach (var line in lines.OrderByDescending(l => l.Style.Rank).ThenBy(l => l.Points.Length))
        {
            if (LampsOf(line.Style) is not { } plan) continue;
            bool both = plan.Side == Side.Both;
            double step = plan.SpacingM / texel, next = step / 2, kerb = line.Style.WidthM / 4 / texel; // the arm reaches over the road
            double gone = 0, whole = 0;
            for (int i = 1; i < line.Points.Length; i++)
                whole += Math.Sqrt(Math.Pow(line.Points[i].X - line.Points[i - 1].X, 2) + Math.Pow(line.Points[i].Y - line.Points[i - 1].Y, 2));
            int lamp = 0;
            for (int i = 1; i < line.Points.Length; i++)
            {
                var (a, b) = (line.Points[i - 1], line.Points[i]);
                double dx = b.X - a.X, dy = b.Y - a.Y, length = Math.Sqrt(dx * dx + dy * dy);
                for (; next < length; lamp++)
                {
                    uint roll = Hash((uint)line.Points.Length * 31 + (uint)line.Style.Rank, (uint)lamp);
                    double ux = dx / length, uy = dy / length, at = next;
                    next += step * (0.85 + 0.3 * Unit(roll));
                    double x = a.X + ux * at, y = a.Y + uy * at;
                    float street = Neighbourhood(x, y);
                    if (Unit(roll * 2654435761u) < 0.05) continue; // out
                    float own = plan.Light * street * (0.7f + 0.6f * (float)Unit(roll * 40503u + 7));
                    for (int side = plan.Side == Side.InTurn && lamp % 2 == 1 ? -1 : 1; ; side = -1)
                    {
                        double lx = x - uy * kerb * side, ly = y + ux * kerb * side;
                        // A pool does not reach past the end of its road.
                        double pool = Math.Min(0.42 * step, 0.5 * Math.Min(gone + at, whole - gone - at) + plan.AcrossM / texel);
                        if (Stand(lx, ly, step * 0.45)) Shine(lx, ly, ux, uy, pool, plan.AcrossM / texel, both ? own / 2 : own);
                        if (!both || side < 0) break;
                    }
                }
                next -= length;
                gone += length;
            }
        }
        if (!any || lamps != null) return null;

        Blur(sum, cells, MeanCells);
        light.CopyTo(beside, 0);
        Blur(beside, wide, BesideM / texel);
        var rgba = new byte[PageLayout.PageBytes];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                int p = (y * size + x) * 4;
                int at = (y + Pad) * wide + x + Pad;
                rgba[p] = Root(StreetShare * light[at] + (1 - StreetShare) * beside[at]);
                rgba[p + 1] = Math.Max(Here, Root(Mean(x, y)));
                rgba[p + 3] = 255;
            }
        return rgba;

        // 0.45 to 1.45, changing over some 300 m: a district relit last year next to one that was not.
        float Neighbourhood(double x, double y)
        {
            double gx = (key.X * (double)PageLayout.PayloadSize + x) / 64, gy = (key.Y * (double)PageLayout.PayloadSize + y) / 64;
            double fx = Math.Floor(gx), fy = Math.Floor(gy), tx = gx - fx, ty = gy - fy;
            (tx, ty) = (tx * tx * (3 - 2 * tx), ty * ty * (3 - 2 * ty));
            double At(int i, int j) => Unit(Hash((uint)(int)(fx + i), (uint)(int)(fy + j) + (uint)key.Face * 7919));
            return (float)(0.45 + (At(0, 0) * (1 - tx) + At(1, 0) * tx) * (1 - ty) + (At(0, 1) * (1 - tx) + At(1, 1) * tx) * ty);
        }

        bool Stand(double x, double y, double keep)
        {
            var square = ((int)Math.Floor(x / 8), (int)Math.Floor(y / 8));
            for (int j = -1; j <= 1; j++)
                for (int i = -1; i <= 1; i++)
                    if (taken.TryGetValue((square.Item1 + i, square.Item2 + j), out var there))
                        foreach (var t in there)
                        {
                            // The lamp across the same road is as far off as the road is wide: closer than lamps of two roads may be.
                            double d = Math.Min(Math.Min(keep, t.Keep), 7.9);
                            if ((t.X - x) * (t.X - x) + (t.Y - y) * (t.Y - y) < d * d * (Math.Abs(t.Keep - keep) < 1e-9 ? 0.2 : 1)) return false;
                        }
            if (!taken.TryGetValue(square, out var list)) taken[square] = list = [];
            list.Add((x, y, keep));
            return true;
        }

        void Shine(double x, double y, double ux, double uy, double along, double across, float strength)
        {
            if (lamps != null)
            {
                double px = x - PageLayout.Gutter + 0.5, py = y - PageLayout.Gutter + 0.5;
                if (px >= 0 && py >= 0 && px < PageLayout.PayloadSize && py < PageLayout.PayloadSize) lamps.Add(new Lamp(px, py, strength));
                return;
            }
            int cx = (int)Math.Floor((x + Reach) / Cell), cy = (int)Math.Floor((y + Reach) / Cell);
            if ((uint)cx >= cells || (uint)cy >= cells) return;
            any = true;
            sum[cy * cells + cx] += (float)(strength * 2 * Math.PI * along * across / (Cell * Cell)); // its light over the cell
            double far = 3 * Math.Max(along, across);
            int x0 = Math.Max(-Pad, (int)Math.Ceiling(x - far)), x1 = Math.Min(size + Pad - 1, (int)Math.Floor(x + far));
            int y0 = Math.Max(-Pad, (int)Math.Ceiling(y - far)), y1 = Math.Min(size + Pad - 1, (int)Math.Floor(y + far));
            for (int j = y0; j <= y1; j++)
                for (int i = x0; i <= x1; i++)
                {
                    double p = ((i - x) * ux + (j - y) * uy) / along, q = ((j - y) * ux - (i - x) * uy) / across;
                    light[(j + Pad) * wide + i + Pad] += (float)(strength * Math.Exp(-0.5 * (p * p + q * q)));
                }
        }

        float Mean(int x, int y)
        {
            double gx = (x + Reach + 0.5) / Cell - 0.5, gy = (y + Reach + 0.5) / Cell - 0.5;
            return GroundFields.Bilinear(sum, cells, cells, gx, gy);
        }
    }

    /// <summary>Full scale: pools of one road run into each other, and roads into roads.</summary>
    private const float Full = 2f;

    private static byte Root(float x) => (byte)Math.Round(Math.Sqrt(Math.Clamp(x / Full, 0f, 1f)) * 255);

    private static uint Hash(uint a, uint b)
    {
        uint h = unchecked((a * 0x9E3779B1u) ^ (b * 0x85EBCA77u));
        h = unchecked((h ^ (h >> 15)) * 0xC2B2AE3Du);
        return h ^ (h >> 13);
    }

    private static double Unit(uint hash) => (hash >> 8) / 16777216.0;

    /// <summary>
    /// Fades a window's lamps out towards the edge of every page it does not have, over <paramref name="texels"/>: the shader
    /// goes over to NASA's map where the mean goes to nothing, so a missing page is no hard edge.
    /// </summary>
    public static void Feather(byte[] rg, VegetationWindowPlan plan, IReadOnlySet<PageKey> present, int texels = PageLayout.PayloadSize)
    {
        const int payload = PageLayout.PayloadSize;
        int w = plan.Pages * payload;
        foreach (PageKey key in present)
        {
            int px = key.X - plan.PageX0, py = key.Y - plan.PageY0;
            var missing = new List<(int X, int Y)>();
            for (int j = -1; j <= 1; j++)
                for (int i = -1; i <= 1; i++)
                    if ((i != 0 || j != 0) && px + i >= 0 && py + j >= 0 && px + i < plan.Pages && py + j < plan.Pages
                        && !present.Contains(new PageKey(key.Face, key.Level, key.X + i, key.Y + j))) missing.Add((i, j));
            if (missing.Count == 0) continue;
            for (int y = 0; y < payload; y++)
                for (int x = 0; x < payload; x++)
                {
                    float nearest = texels;
                    foreach (var (i, j) in missing)
                    {
                        float dx = i < 0 ? x + 0.5f : i > 0 ? payload - x - 0.5f : 0, dy = j < 0 ? y + 0.5f : j > 0 ? payload - y - 0.5f : 0;
                        nearest = Math.Min(nearest, MathF.Sqrt(dx * dx + dy * dy));
                    }
                    if (nearest >= texels) continue;
                    float t = nearest / texels, fade = t * t * (3 - 2 * t);
                    int at = ((py * payload + y) * w + px * payload + x) * 2;
                    (rg[at], rg[at + 1]) = ((byte)(rg[at] * fade), (byte)(rg[at + 1] * fade));
                }
        }
    }

    /// <summary>Gaussian blur, both ways; nothing comes in from outside.</summary>
    internal static void Blur(float[] field, int n, double sigma)
    {
        int r = (int)Math.Ceiling(2.5 * sigma);
        var w = new float[2 * r + 1];
        for (int i = -r; i <= r; i++) w[i + r] = (float)Math.Exp(-i * i / (2 * sigma * sigma));
        float total = w.Sum();
        if (_half == null || _half.Length < n * n) _half = new float[Math.Max(n * n, (PageLayout.PageSize + 2 * Pad) * (PageLayout.PageSize + 2 * Pad))];
        float[] half = _half;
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
