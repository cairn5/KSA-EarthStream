using System.Globalization;
using EarthStream.Core.Buildings;

namespace EarthStream.Bake.Maps;

/// <summary>
/// The buildings of one zoom 14 map tile (design 11 §3), each building in exactly one tile, with a height and a wall
/// style for every one.
/// </summary>
/// <remarks>
/// Tiles carry a margin of 1/64 round their edge, so a building across an edge is in both. The tile that holds the
/// middle of its box takes it, if it is whole there. One too long to be whole in either tile is cut at the edge, and each
/// tile draws its part.
/// </remarks>
/// <param name="folder">Where worked-out tiles are kept, so that coming back to a place (or starting the game again) does
/// not decode the map once more; null = nowhere.</param>
public sealed class CityTiles(string? mapRoot = null, string? folder = null)
{
    private static readonly HashSet<string> Keep = ["id", "height", "num_floors", "class", "subtype", "roof_shape", "is_underground"];

    private readonly MapTiles _tiles = new("buildings", "building", Keep, mapRoot, keepTiles: 16);
    /// <summary>Of each tile, the buildings on its edge that are whole there: all its neighbours ask of it.</summary>
    private readonly RecentTiles<HashSet<string>> _edges = new(1024);
    /// <summary>As many as a view has within the reach of the small buildings (about 60 at 30 degrees): with fewer, a camera that
    /// goes round reads the same ones again and again, and the game stands still while the collector moves them. 1 to 2 MB each in a city.</summary>
    private readonly RecentTiles<IReadOnlyList<CityBuilding>> _done = new(80);

    public Task<IReadOnlyList<CityBuilding>> BuildingsAsync(int x, int y, Func<string, IRangeSource> open, CancellationToken ct) =>
        _done.Get(x, y, () => SavedOrMadeAsync(x, y, open), ct);

    private async Task<IReadOnlyList<CityBuilding>> SavedOrMadeAsync(int x, int y, Func<string, IRangeSource> open)
    {
        string? path = folder == null ? null : Path.Combine(folder, $"{x}_{y}.esct");
        if (path != null && CityFile.Read(path, Recipe.Cities) is { } saved) return saved;
        var made = await MakeAsync(x, y, open, CancellationToken.None);
        if (path != null) CityFile.Write(path, Recipe.Cities, made);
        return made;
    }

    private async Task<IReadOnlyList<CityBuilding>> MakeAsync(int x, int y, Func<string, IRangeSource> open, CancellationToken ct)
    {
        MapTile tile = await _tiles.TileAsync(x, y, open, ct);
        int n = 1 << tile.Zoom;
        var shapes = new List<(MapFeature Feature, List<(double X, double Y)[]> Rings)>();
        foreach (var f in tile.Features)
        {
            if (f.Type != MapGeometry.Polygon || Text(f, "is_underground") == "true") continue;
            var (x0, y0, x1, y1) = Box(f);
            bool whole = Whole((x0, y0, x1, y1), tile.Extent);
            if (whole)
            {
                double cx = (x0 + x1) / 2.0, cy = (y0 + y1) / 2.0;
                if (cx < 0 || cy < 0 || cx >= tile.Extent || cy >= tile.Extent) continue;
            }
            else
            {
                bool elsewhere = false;
                foreach (int dx in Sides(x0, x1))
                    foreach (int dy in Sides(y0, y1))
                    {
                        if ((dx == 0 && dy == 0) || elsewhere || y + dy < 0 || y + dy >= n) continue;
                        elsewhere = (await EdgeAsync((x + dx + n) % n, y + dy, open, ct)).Contains(Text(f, "id"));
                    }
                if (elsewhere) continue;
            }
            // A feature may hold several outlines, each followed by its holes; on a y-down grid an outline's area is positive.
            List<(double X, double Y)[]>? rings = null;
            foreach (var part in f.Parts)
            {
                var ring = new (double X, double Y)[part.Length];
                for (int i = 0; i < ring.Length; i++) ring[i] = (part[i].X, part[i].Y);
                bool outline = ring.Length >= 3 && Polygons.SignedArea(ring) > 0;
                if (!whole) ring = Polygons.Clip(ring, 0, tile.Extent);
                if (outline) shapes.Add((f, rings = []));
                if (ring.Length < 3)
                {
                    if (outline) rings = null;
                    continue;
                }
                rings?.Add(ring);
            }
        }
        ct.ThrowIfCancellationRequested();

        double metres = MetresPerUnit(tile);
        var sized = shapes.Where(s => s.Rings.Count > 0)
            .Select(s => (s.Feature, s.Rings, Area: s.Rings.Select(r => Math.Abs(Polygons.SignedArea(r))).Aggregate((a, hole) => a - hole) * metres * metres))
            .Where(s => s.Area >= 8).ToList();
        // What the mapped heights of this tile say about the others of their size.
        var known = sized.Select(s => (Size: SizeClass(s.Area), Height: MappedHeight(s.Feature))).Where(k => k.Height > 0)
            .GroupBy(k => k.Size).Where(g => g.Count() >= 20).ToDictionary(g => g.Key, g => Median([.. g.Select(k => k.Height)]));
        var result = new List<CityBuilding>(sized.Count);
        foreach (var (f, rings, area) in sized)
        {
            uint roll = Hash(Text(f, "id"));
            double height = MappedHeight(f);
            if (height <= 0)
            {
                height = ClassHeight(f) ?? (known.TryGetValue(SizeClass(area), out double usual) ? usual : AreaHeight(area));
                height *= 0.88 + 0.24 * (roll % 1000 / 1000.0);
            }
            height = Math.Clamp(height, 2.2, 850);
            var outline = rings[0];
            double mx = (outline.Min(p => p.X) + outline.Max(p => p.X)) / 2, my = (outline.Min(p => p.Y) + outline.Max(p => p.Y)) / 2;
            var (lat, lon) = tile.LatLon(mx, my);
            result.Add(new CityBuilding(Text(f, "id"), [.. rings.Select(r => (IReadOnlyList<LatLon>)[.. r.Select(p => At(p.X, p.Y))])],
                height, Wall(f, area, height, roll >> 10), HasGable(f, area, height, lat, lon)) { AreaM2 = area, Centre = new LatLon(lat, lon) });
        }
        return result;

        LatLon At(double px, double py)
        {
            var (lat, lon) = tile.LatLon(px, py);
            return new LatLon(lat, lon);
        }
        IEnumerable<int> Sides(int lo, int hi)
        {
            yield return 0;
            if (lo < 0) yield return -1;
            if (hi >= tile.Extent) yield return 1;
        }
    }

    private static bool Whole((int X0, int Y0, int X1, int Y1) b, int extent)
    {
        int margin = extent / 64;
        return b.X0 > -margin && b.Y0 > -margin && b.X1 < extent + margin && b.Y1 < extent + margin;
    }

    private Task<HashSet<string>> EdgeAsync(int x, int y, Func<string, IRangeSource> open, CancellationToken ct) => _edges.Get(x, y, async () =>
    {
        MapTile tile = await _tiles.TileAsync(x, y, open, CancellationToken.None);
        var ids = new HashSet<string>();
        foreach (var f in tile.Features)
        {
            var box = Box(f);
            bool inside = box.X0 >= 0 && box.Y0 >= 0 && box.X1 < tile.Extent && box.Y1 < tile.Extent;
            if (!inside && Whole(box, tile.Extent)) ids.Add(Text(f, "id"));
        }
        return ids;
    }, ct);

    /// <summary>Ground size of one tile unit at the tile's middle.</summary>
    public static double MetresPerUnit(MapTile tile) =>
        2 * Math.PI * Core.CubeMap.EarthRadiusMeters * Math.Cos(tile.LatLon(tile.Extent / 2.0, tile.Extent / 2.0).Lat * Math.PI / 180) / (1 << tile.Zoom) / tile.Extent;

    private static string Text(MapFeature f, string key) => f.Properties.TryGetValue(key, out string? v) ? v : "";

    private static (int X0, int Y0, int X1, int Y1) Box(MapFeature f)
    {
        int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
        foreach (var part in f.Parts)
            foreach (var (x, y) in part) (x0, y0, x1, y1) = (Math.Min(x0, x), Math.Min(y0, y), Math.Max(x1, x), Math.Max(y1, y));
        return (x0, y0, x1, y1);
    }

    // ---- heights ----

    private static double MappedHeight(MapFeature f)
    {
        if (double.TryParse(Text(f, "height"), NumberStyles.Float, CultureInfo.InvariantCulture, out double h) && h > 1) return h;
        return double.TryParse(Text(f, "num_floors"), NumberStyles.Float, CultureInfo.InvariantCulture, out double floors) && floors >= 1 ? floors * CityMesh.StoreyM : 0;
    }

    private static double? ClassHeight(MapFeature f) => Text(f, "class") switch
    {
        "garage" or "garages" or "carport" or "shed" or "kiosk" or "hut" or "shelter" or "toilets" or "guardhouse" or "static_caravan" => 2.8,
        "roof" or "greenhouse" or "bungalow" or "cabin" => 4,
        "house" or "detached" or "semidetached_house" or "terrace" or "farm" => 6,
        "hangar" or "warehouse" or "industrial" or "factory" => 10,
        "church" or "cathedral" or "mosque" or "temple" => 14,
        "grandstand" or "stadium" => 18,
        _ => null,
    };

    private static double AreaHeight(double area) => area switch { < 60 => 3, < 130 => 5, < 350 => 6, < 1500 => 7.5, _ => 9 };

    private static int SizeClass(double area) => area switch { < 60 => 0, < 300 => 1, < 1500 => 2, _ => 3 };

    private static double Median(List<double> v)
    {
        v.Sort();
        return v[v.Count / 2];
    }

    // ---- looks ----

    private static WallStyle Wall(MapFeature f, double area, double height, uint roll)
    {
        switch (Text(f, "class"))
        {
            case "garage" or "garages" or "carport" or "shed" or "hangar" or "warehouse" or "industrial" or "factory" or "barn" or "greenhouse" or "roof" or "silo" or "storage_tank":
                return WallStyle.Metal;
            case "house" or "detached" or "bungalow" or "cabin" or "farm": return roll % 4 == 0 ? WallStyle.Brick : WallStyle.House;
            case "office" or "commercial": return height > 25 && roll % 2 == 0 ? WallStyle.Glass : WallStyle.Concrete;
        }
        if (Text(f, "subtype") == "industrial" || (area > 1500 && height <= 12 && Text(f, "class").Length == 0)) return WallStyle.Metal;
        if (height > 60) return roll % 2 == 0 ? WallStyle.Glass : WallStyle.Concrete;
        if (area < 300 && height < 8) return roll % 5 == 0 ? WallStyle.Brick : roll % 5 == 1 ? WallStyle.PlasterLight : WallStyle.House;
        return (roll % 8) switch { < 3 => WallStyle.PlasterLight, < 5 => WallStyle.PlasterWarm, < 6 => WallStyle.Brick, _ => WallStyle.Concrete };
    }

    private static bool HasGable(MapFeature f, double area, double height, double lat, double lon)
    {
        string shape = Text(f, "roof_shape");
        if (shape.Length > 0) return shape is "gabled" or "hipped" or "gambrel" or "mansard" or "saltbox" or "half_hipped";
        // Unmapped: small houses have pitched roofs outside the dry subtropics, and in all of the United States.
        bool pitched = Math.Abs(lat) > 34 || (lat > 24.5 && lon is > -125 and < -66);
        return area is > 45 and < 330 && height < 9 && (pitched || Text(f, "class") is "house" or "detached");
    }

    /// <summary>The same on every run (FNV-1a).</summary>
    public static uint Hash(string s)
    {
        uint h = 2166136261;
        foreach (char c in s) h = (h ^ c) * 16777619;
        return h ^ h >> 15;
    }
}
