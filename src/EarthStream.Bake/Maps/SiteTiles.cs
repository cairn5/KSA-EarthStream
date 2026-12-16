using System.Globalization;
using System.Text.Json;
using EarthStream.Core.Buildings;
using EarthStream.Core.Props;

namespace EarthStream.Bake.Maps;

/// <summary>What stands about in one map tile besides its buildings.</summary>
public sealed record SiteTile(IReadOnlyList<CarPark> Parks, IReadOnlyList<Landmark> Landmarks)
{
    public static readonly SiteTile Nothing = new([], []);
}

/// <summary>
/// Car parks, pylons, wind turbines, masts and water towers of a place, from Overture's base theme (mapped in OpenStreetMap).
/// Given for the zoom 14 tiles the buildings use, though the theme's archive ends at zoom 13.
/// </summary>
/// <remarks>
/// Each landmark is in one tile. A car park goes to the tile of its middle; one across a zoom 13 edge is cut there.
/// Sizes come from the map where it has them (a turbine's rotor or power, a line's voltage), else they are the usual ones.
/// </remarks>
public sealed class SiteTiles(string? mapRoot = null)
{
    public const int SourceZoom = 13;
    private static readonly HashSet<string> Keep = ["id", "class", "height", "level", "source_tags"];

    private readonly MapTiles _tiles = new("base", "infrastructure", Keep, mapRoot, keepTiles: 2, zoom: SourceZoom);
    private readonly RecentTiles<SiteTile> _done = new(96);

    /// <param name="x">Column and row at zoom 14 (<see cref="CityGrid.Zoom"/>).</param>
    public async Task<SiteTile> SitesAsync(int x, int y, Func<string, IRangeSource> open, CancellationToken ct)
    {
        SiteTile all = await _done.Get(x >> 1, y >> 1, async () => Make(await _tiles.TileAsync(x >> 1, y >> 1, open, CancellationToken.None)), ct);
        return new SiteTile([.. all.Parks.Where(p => Here(p.Centre))], [.. all.Landmarks.Where(l => Here(l.At))]);

        bool Here(LatLon at)
        {
            var (px, py) = CityGrid.Position(at.Lat, at.Lon);
            return (int)px == x && (int)py == y;
        }
    }

    internal static SiteTile Make(MapTile tile)
    {
        double metres = CityTiles.MetresPerUnit(tile);
        var parks = new List<CarPark>();
        var found = new List<Landmark>();
        var lines = new List<((int X, int Y) A, (int X, int Y) B, double Volts)>();
        foreach (var f in tile.Features)
            if (Text(f, "class") == "power_line" && f.Type == MapGeometry.Line)
            {
                double volts = Volts(Tags(f));
                foreach (var part in f.Parts)
                    for (int i = 1; i < part.Length; i++) lines.Add((part[i - 1], part[i], volts));
            }

        foreach (var f in tile.Features)
        {
            string kind = Text(f, "class");
            if (kind is not ("parking" or "power_tower" or "power_pole" or "generator" or "communication_tower" or "mobile_phone_tower" or "water_tower" or "lightning_protection" or "lighting")
                || f.Parts.Count == 0 || f.Parts[0].Length == 0) continue;
            uint seed = CityTiles.Hash(Text(f, "id"));
            if (kind == "parking")
            {
                if (f.Type == MapGeometry.Polygon && !(Number(Text(f, "level")) < 0)) AddParks(f, seed);
                continue;
            }
            // The margin round a tile repeats its neighbours.
            var (x0, y0, x1, y1) = (int.MaxValue, int.MaxValue, int.MinValue, int.MinValue);
            foreach (var (px, py) in f.Parts[0]) (x0, y0, x1, y1) = (Math.Min(x0, px), Math.Min(y0, py), Math.Max(x1, px), Math.Max(y1, py));
            double x = (x0 + x1) / 2.0, y = (y0 + y1) / 2.0;
            if (x < 0 || y < 0 || x >= tile.Extent || y >= tile.Extent) continue;
            var (lat, lon) = tile.LatLon(x, y);
            double across = f.Type == MapGeometry.Polygon ? (x1 - x0) * metres : 0;
            if (Landmark(kind, Tags(f), Metres(Text(f, "height")), across, x, y, new LatLon(lat, lon), seed) is { } made) found.Add(made);
        }
        // One thing mapped twice (a mast and its tower, a tank's outline and its middle): the taller one stays.
        var kept = new List<Landmark>();
        foreach (var l in found.OrderByDescending(l => l.TopM).ThenBy(l => l.Seed))
            if (!kept.Exists(k => Near(k.At, l.At, 8))) kept.Add(l);
        return new SiteTile(parks, kept);

        void AddParks(MapFeature f, uint seed)
        {
            string how = Tags(f).GetValueOrDefault("parking", "surface");
            if (how != "surface") return; // storeys, streets, roofs, sheds
            List<(double X, double Y)[]>? rings = null;
            var outlines = new List<List<(double X, double Y)[]>>();
            foreach (var part in f.Parts)
            {
                var ring = new (double X, double Y)[part.Length];
                for (int i = 0; i < ring.Length; i++) ring[i] = (part[i].X, part[i].Y);
                bool outline = part.Length >= 3 && Polygons.SignedArea(ring) > 0;
                ring = Polygons.Clip(ring, 0, tile.Extent);
                if (outline) rings = null;
                if (ring.Length < 3) continue;
                if (outline) outlines.Add(rings = []);
                rings?.Add(ring);
            }
            foreach (var o in outlines)
            {
                if (Math.Abs(Polygons.SignedArea(o[0])) * metres * metres < 150) continue;
                parks.Add(new CarPark(seed++, [.. o.Select(r => (IReadOnlyList<LatLon>)[.. r.Select(p => At(p.X, p.Y))])],
                    At((o[0].Min(p => p.X) + o[0].Max(p => p.X)) / 2, (o[0].Min(p => p.Y) + o[0].Max(p => p.Y)) / 2)));
            }
        }

        LatLon At(double px, double py)
        {
            var (lat, lon) = tile.LatLon(px, py);
            return new LatLon(lat, lon);
        }

        Landmark? Landmark(string kind, Dictionary<string, string> tags, double mapped, double across, double x, double y, LatLon at, uint seed)
        {
            // Heights of centimetres are in the map too (a lamp at LC-39A "0.2").
            if (!(mapped >= 4 && mapped <= 700)) mapped = Metres(tags.GetValueOrDefault("height", ""));
            double? known = mapped is >= 4 and <= 700 ? mapped : null;
            switch (kind)
            {
                case "power_tower":
                case "power_pole":
                {
                    var (heading, volts) = LineAt(x, y);
                    bool pole = kind == "power_pole" || tags.GetValueOrDefault("material") == "wood" || tags.GetValueOrDefault("structure") == "tubular";
                    if (kind == "power_pole" && volts < 60_000) return null; // the poles along a street are too thin to see
                    double usual = volts switch { >= 450_000 => 52, >= 300_000 => 45, >= 200_000 => 38, >= 100_000 => 30, > 0 => 22, _ => 30 };
                    return pole ? new(LandmarkKind.PowerPole, at, known ?? Math.Min(usual, 26), 0, heading, seed) : new(LandmarkKind.Pylon, at, known ?? usual, 0, heading, seed);
                }
                case "generator":
                {
                    if (tags.GetValueOrDefault("generator:method") != "wind_turbine" && tags.GetValueOrDefault("generator:source") != "wind") return null;
                    if (tags.GetValueOrDefault("generator:type") == "vertical_axis") return null;
                    double rotor = Metres(tags.GetValueOrDefault("rotor:diameter", "")), power = Megawatts(tags.GetValueOrDefault("generator:output:electricity", ""));
                    if (!(rotor >= 5 && rotor <= 300)) rotor = power > 0 ? Math.Clamp(62 * Math.Sqrt(power), 5, 250) : 80;
                    if (rotor < 15) return null; // a farmyard's own
                    double hub = Metres(tags.GetValueOrDefault("height:hub", ""));
                    if (!(hub > rotor / 2)) hub = known is { } h && h > rotor / 2 + 5 ? h : 0.62 * rotor + 24;
                    // Into the wind that mostly blows: the westerlies, the trade winds in the tropics.
                    return new(LandmarkKind.WindTurbine, at, hub, rotor, Math.Abs(at.Lat) < 28 ? 0 : Math.PI, seed);
                }
                case "communication_tower":
                case "mobile_phone_tower":
                {
                    string build = tags.GetValueOrDefault("tower:construction", "");
                    bool lattice = build.Contains("lattice") || build.StartsWith("guyed") || (build.Length == 0 && kind == "communication_tower");
                    return new(lattice ? LandmarkKind.LatticeMast : LandmarkKind.Monopole, at, known ?? (kind == "mobile_phone_tower" ? 35 : 45), 0, 0, seed);
                }
                case "lightning_protection": return new(LandmarkKind.LightningTower, at, known ?? 90, 0, 0, seed);
                case "lighting": return new(LandmarkKind.LightMast, at, known ?? 24, 0, 0, seed);
                case "water_tower":
                {
                    double height = known ?? 38;
                    return new(LandmarkKind.WaterTower, at, height, across is >= 4 and <= 60 ? across : Math.Clamp(0.4 * height, 6, 24), 0, seed);
                }
            }
            return null;
        }

        // The power line a tower stands under: the way it runs and the highest voltage there.
        (double Heading, double Volts) LineAt(double x, double y)
        {
            double heading = 0, most = 0, nearest = 8 / metres;
            foreach (var (a, b, volts) in lines)
            {
                if (x < Math.Min(a.X, b.X) - 8 || x > Math.Max(a.X, b.X) + 8 || y < Math.Min(a.Y, b.Y) - 8 || y > Math.Max(a.Y, b.Y) + 8) continue;
                double dx = b.X - a.X, dy = b.Y - a.Y, t = Math.Clamp(((x - a.X) * dx + (y - a.Y) * dy) / Math.Max(1e-9, dx * dx + dy * dy), 0, 1);
                double off = Math.Sqrt(Math.Pow(a.X + t * dx - x, 2) + Math.Pow(a.Y + t * dy - y, 2));
                if (off > 8 / metres) continue;
                most = Math.Max(most, volts);
                if (off <= nearest) (nearest, heading) = (off, Math.Atan2(-dy, dx));
            }
            return (heading, most);
        }
    }

    private static bool Near(LatLon a, LatLon b, double metres)
    {
        double dy = (a.Lat - b.Lat) * 111_000, dx = (a.Lon - b.Lon) * 111_000 * Math.Cos(a.Lat * Math.PI / 180);
        return dx * dx + dy * dy < metres * metres;
    }

    private static string Text(MapFeature f, string key) => f.Properties.TryGetValue(key, out string? v) ? v : "";

    private static Dictionary<string, string> Tags(MapFeature f)
    {
        var tags = new Dictionary<string, string>();
        try
        {
            using var doc = JsonDocument.Parse(Text(f, "source_tags") is { Length: > 0 } text ? text : "{}");
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                foreach (var p in doc.RootElement.EnumerateObject())
                    tags[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : p.Value.ToString();
        }
        catch (JsonException) { }
        return tags;
    }

    private static double Number(string s)
    {
        int n = 0;
        s = s.Trim();
        while (n < s.Length && (char.IsAsciiDigit(s[n]) || s[n] == '.' || (n == 0 && s[n] == '-'))) n++;
        return double.TryParse(s[..n], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : double.NaN;
    }

    /// <summary>"102", "102 m" or "335 ft"; NaN when it is none of those.</summary>
    internal static double Metres(string s) => Number(s) * (s.Contains("ft") || s.Contains('\'') ? 0.3048 : 1);

    /// <summary>"2.3 MW" or "850 kW"; NaN for "yes".</summary>
    internal static double Megawatts(string s) => Number(s) * (s.Contains("kW", StringComparison.OrdinalIgnoreCase) ? 1e-3 : s.Contains("MW", StringComparison.OrdinalIgnoreCase) ? 1 : 1e-6);

    /// <summary>The highest of "345000;138000"; 0 when unknown.</summary>
    private static double Volts(Dictionary<string, string> tags) =>
        tags.GetValueOrDefault("voltage", "").Split(';').Select(Number).Where(double.IsFinite).DefaultIfEmpty(0).Max();
}
