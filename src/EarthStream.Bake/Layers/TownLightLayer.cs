using EarthStream.Bake.Baking;
using EarthStream.Bake.Maps;
using EarthStream.Core;

namespace EarthStream.Bake.Layers;

/// <summary>
/// The pattern of towns at night, at L10 (about 37 m texels): the level between NASA's map, whose pixels are 500 m, and the
/// street lamps (<see cref="StreetLightLayer"/>), which need far too much map for a view from 20 km up.
/// </summary>
/// <remarks>
/// Same page format and meaning as the street lamps: R = square root of the light, G = square root of its mean within
/// about 1 km, at least <see cref="StreetLightLayer.Here"/>. Read from the zoom 11 road map, which has most roads but leaves
/// out what kind most of them are; their pattern is dense in towns and thin in fields, and that is what is wanted.
/// </remarks>
public sealed class TownLightLayer(string? mapRoot = null, bool region = false) : IOnDemandLayer
{
    public const string LayerName = "ondemand_townlights";
    public const int Level = 10, MapZoom = 11;
    /// <summary>The same for whole countries (about 150 m texels), from a coarser map still: what orbit and the far distance see.</summary>
    public const string RegionName = "ondemand_regionlights";
    public const int RegionLevel = 8, RegionZoom = 9;

    private readonly int _level = region ? RegionLevel : Level;

    private static readonly HashSet<string> Keep = ["class", "subtype", "road_flags"];
    private const int Reach = 96, Cell = 8, Pad = 16;
    private const double MeanCells = 3.5, CoreTexels = 0.7, BesideTexels = 3.2;
    private const float CoreShare = 0.4f;

    private readonly MapTiles _tiles = new("transportation", "segment", Keep, mapRoot, keepTiles: 24, zoom: region ? RegionZoom : MapZoom);

    // Each bake thread keeps its own.
    [ThreadStatic] private static float[]? _core, _beside, _sum;

    public string Name => region ? RegionName : LayerName;
    public string CacheGroup => MapTiles.CacheGroup;
    public int MinLevel => _level;
    public int MaxLevel => _level;
    public int Priority => 0;
    public int BakeVersion => Recipe.Version(Recipe.TownLights, 1);
    public int CodeVersion => Code;
    public static int Code => Recipe.TownLights;
    public string Attribution => "Town lights: " + MapTiles.Attribution;

    public bool MayCover(PageKey key)
    {
        if (key.Level != _level) return false;
        double n = key.PagesPerEdge;
        return Math.Abs(CubeMap.FaceUvToDirection(key.Face, (key.X + 0.5) / n, (key.Y + 0.5) / n).Z) < 0.99;
    }

    public async Task<BakedPage?> BakeAsync(PageKey key, IBakeContext context, CancellationToken ct)
    {
        if (!MayCover(key)) return null;
        var box = PageFootprint.LatLonBounds(key);
        double lat = region ? 0.144 : 0.036, lon = lat / Math.Max(0.08, Math.Cos(Math.Max(Math.Abs(box.LatMin), Math.Abs(box.LatMax)) * Math.PI / 180));
        var tiles = await _tiles.TilesAsync(new LatLonBox(box.LatMin - lat, box.LatMax + lat, box.LonMin - lon, box.LonMax + lon), context.Open, ct);
        ct.ThrowIfCancellationRequested();
        if (Paint(key, tiles) is not { } rgba) return null;
        var (blob, constant) = PageBaker.Blob(rgba);
        return new BakedPage(key, rgba, blob, constant);
    }

    /// <summary>How much light a metre of road gives off; 0 = none.</summary>
    private static float Weight(MapFeature f)
    {
        if (f.Type != MapGeometry.Line) return 0;
        f.Properties.TryGetValue("subtype", out string? subtype);
        if (subtype is "rail" or "water") return 0;
        if (f.Properties.TryGetValue("road_flags", out string? flags) && flags.Contains("is_tunnel", StringComparison.Ordinal)) return 0;
        f.Properties.TryGetValue("class", out string? kind);
        return kind switch
        {
            "motorway" or "trunk" => 1.3f,
            "primary" or "secondary" => 1.1f,
            "track" or "path" or "footway" or "cycleway" or "steps" or "bridleway" => 0,
            "standard_gauge" or "subway" or "light_rail" or "tram" or "narrow_gauge" or "monorail" or "funicular" => 0,
            _ => 0.6f,
        };
    }

    /// <summary>The page's texels, or null without a road in reach.</summary>
    internal static byte[]? Paint(PageKey key, IReadOnlyList<MapTile> tiles)
    {
        const int size = PageLayout.PageSize, wide = size + 2 * Pad, cells = (size + 2 * Reach) / Cell;
        float[] core = _core ??= new float[wide * wide], beside = _beside ??= new float[wide * wide], sum = _sum ??= new float[cells * cells];
        Array.Clear(core);
        Array.Clear(sum);
        double n = key.PagesPerEdge;
        float full = key.Level == RegionLevel ? RegionFull : Full;
        bool any = false;
        foreach (MapTile tile in tiles)
            foreach (MapFeature f in tile.Features)
            {
                float weight = Weight(f);
                if (weight <= 0) continue;
                foreach (var part in f.Parts)
                    for (int i = 1; i < part.Length; i++) Segment(tile, part[i - 1], part[i], weight);
            }
        if (!any) return null;

        StreetLightLayer.Blur(sum, cells, MeanCells);
        Array.Copy(core, beside, core.Length);
        StreetLightLayer.Blur(core, wide, CoreTexels);
        StreetLightLayer.Blur(beside, wide, BesideTexels);
        var rgba = new byte[PageLayout.PageBytes];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                int p = (y * size + x) * 4, at = (y + Pad) * wide + x + Pad;
                double gx = (x + Reach + 0.5) / Cell - 0.5, gy = (y + Reach + 0.5) / Cell - 0.5;
                rgba[p] = Root((CoreShare * core[at] + (1 - CoreShare) * beside[at]) / full);
                rgba[p + 1] = Math.Max(StreetLightLayer.Here, Root(GroundFields.Bilinear(sum, cells, cells, gx, gy) / full));
                rgba[p + 3] = 255;
            }
        return rgba;

        void Segment(MapTile tile, (int X, int Y) a, (int X, int Y) b, float weight)
        {
            if (!At(tile, a, out double ax, out double ay) || !At(tile, b, out double bx, out double by)) return;
            if (Math.Max(ax, bx) < -Reach || Math.Max(ay, by) < -Reach || Math.Min(ax, bx) > size + Reach || Math.Min(ay, by) > size + Reach) return;
            double length = Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
            int steps = Math.Max(1, (int)Math.Ceiling(length * 1.5));
            float each = (float)(weight * length / steps);
            for (int s = 0; s < steps; s++)
            {
                double t = (s + 0.5) / steps, mx = a.X + (b.X - a.X) * t, my = a.Y + (b.Y - a.Y) * t;
                // Tiles overlap a little: each draws only what is its own, or their edges would shine twice as bright.
                if (mx < 0 || my < 0 || mx >= tile.Extent || my >= tile.Extent) continue;
                double x = ax + (bx - ax) * t, y = ay + (by - ay) * t;
                int cx = (int)Math.Floor((x + Reach) / Cell), cy = (int)Math.Floor((y + Reach) / Cell);
                if ((uint)cx < cells && (uint)cy < cells)
                {
                    sum[cy * cells + cx] += each / (Cell * Cell);
                    any = true;
                }
                int ix = (int)Math.Floor(x), iy = (int)Math.Floor(y);
                if (ix < -Pad || iy < -Pad || ix + 1 >= size + Pad || iy + 1 >= size + Pad) continue;
                float fx = (float)(x - ix), fy = (float)(y - iy);
                int o = (iy + Pad) * wide + ix + Pad;
                core[o] += each * (1 - fx) * (1 - fy);
                core[o + 1] += each * fx * (1 - fy);
                core[o + wide] += each * (1 - fx) * fy;
                core[o + wide + 1] += each * fx * fy;
            }
        }

        bool At(MapTile tile, (int X, int Y) p, out double x, out double y)
        {
            var (lat, lon) = tile.LatLon(p.X, p.Y);
            bool front = CubeMap.DirectionToUvOnFace(CubeMap.LatLonToDirection(lat, lon), key.Face, out double u, out double v);
            x = (u * n - key.X) * PageLayout.PayloadSize + PageLayout.Gutter - 0.5;
            y = (v * n - key.Y) * PageLayout.PayloadSize + PageLayout.Gutter - 0.5;
            return front;
        }
    }

    /// <summary>Full scale, in road lengths (texels) a texel: the densest streets of a centre.</summary>
    private const float Full = 1.5f, RegionFull = 2.5f;

    private static byte Root(float x) => (byte)Math.Round(Math.Sqrt(Math.Clamp(x, 0f, 1f)) * 255);
}
