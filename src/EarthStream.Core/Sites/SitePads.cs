using System.Text.Json;
using EarthStream.Core.Buildings;
using EarthStream.Core.Props;

namespace EarthStream.Core.Sites;

/// <summary>A launch pad of a site. With a circle it is a plain round of concrete on the ground itself, and the game's own pad is not there.</summary>
public sealed record SitePad(LatLon At, double? CircleM);

/// <summary>A floodlight of a launch site: its mast, and the point over the pad it looks at.</summary>
public sealed record SiteLight(LatLon At, double HeightM, LatLon Pad, double AimM)
{
    /// <summary>Radians anticlockwise from east: the way it faces.</summary>
    public double Heading => Math.Atan2(Pad.Lat - At.Lat, (Pad.Lon - At.Lon) * Math.Cos(At.Lat * Math.PI / 180));
}

/// <summary>The pads of a launch site and the floodlights round them (tools/buildings/sitegen/lights.py).</summary>
/// <param name="Parks">Where cars stand: on the cars of the ground photo, or by chance where the site's own ground covers it.</param>
/// <param name="Props">Containers and vehicles the settings put in place.</param>
/// <param name="Fences">Chain-link fences, as lines of points.</param>
public sealed record SitePads(IReadOnlyList<SitePad> Pads, IReadOnlyList<SiteLight> Lights, IReadOnlyList<CarPark> Parks, IReadOnlyList<PlacedProp> Props, IReadOnlyList<IReadOnlyList<LatLon>> Fences)
{
    public IReadOnlyList<Landmark> WaterTowers { get; init; } = [];

    public const string FileName = "pads.json";
    private const int Version = 1;

    /// <summary>Those of every site under the data root. A file that cannot be read is reported and left out.</summary>
    public static IReadOnlyList<SitePads> Find(string dataRoot, Action<string>? warn = null) => Find([dataRoot], warn);

    /// <summary>Those of every site under the roots, earlier roots first (<see cref="ModPaths.SiteRoots"/>).</summary>
    public static IReadOnlyList<SitePads> Find(IEnumerable<string> roots, Action<string>? warn = null)
    {
        var sites = new List<SitePads>();
        foreach (string path in ModPaths.SiteFiles(roots, FileName))
        {
            try
            {
                sites.Add(Read(File.ReadAllBytes(path)));
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException or FormatException)
            {
                warn?.Invoke($"{path}: {ex.Message}");
            }
        }
        return sites;
    }

    public static SitePads Read(byte[] json)
    {
        using var document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (root.GetProperty("version").GetInt32() != Version) throw new InvalidDataException("not a list of pads of this version");
        SitePad[] pads = [.. root.GetProperty("pads").EnumerateArray().Select(p => new SitePad(Place(p), p.TryGetProperty("circleM", out JsonElement r) ? r.GetDouble() : null))];
        var lights = new List<SiteLight>();
        foreach (JsonElement l in root.GetProperty("lights").EnumerateArray())
        {
            int pad = l.GetProperty("pad").GetInt32();
            double height = l.GetProperty("heightM").GetDouble(), aim = l.GetProperty("aimM").GetDouble();
            if (pad < 0 || pad >= pads.Length || height is not (> 2 and < 200) || aim is not (>= 0 and < 300)) throw new InvalidDataException("a light out of bounds");
            lights.Add(new SiteLight(Place(l), height, pads[pad].At, aim));
        }
        var parks = new List<CarPark>();
        if (root.TryGetProperty("parks", out JsonElement ps))
            foreach (JsonElement p in ps.EnumerateArray())
            {
                LatLon[] ring = [.. p.GetProperty("ring").EnumerateArray().Select(Place)];
                if (ring.Length < 3 || ring.Length > 400) throw new InvalidDataException("a car park of too few or too many corners");
                var centre = new LatLon(ring.Average(q => q.Lat), ring.Average(q => q.Lon));
                parks.Add(new CarPark((uint)(parks.Count * 7919 + 17), [ring], centre, p.GetProperty("photo").GetBoolean()));
            }
        var props = new List<PlacedProp>();
        if (root.TryGetProperty("props", out JsonElement qs))
            foreach (JsonElement q in qs.EnumerateArray())
            {
                PropKind kind = q.GetProperty("kind").GetString() switch
                {
                    "car" => PropKind.Car, "van" => PropKind.Van, "container20" => PropKind.Container20, "container40" => PropKind.Container40,
                    var other => throw new InvalidDataException($"no prop of the kind {other}"),
                };
                int colour = q.GetProperty("colour").GetInt32();
                if (colour < 0 || colour >= CityGrid.Roofs.Length || props.Count >= 5000) throw new InvalidDataException("a prop out of bounds");
                props.Add(new PlacedProp(kind, Place(q), q.GetProperty("headingDeg").GetDouble() * Math.PI / 180, colour));
            }
        var fences = new List<IReadOnlyList<LatLon>>();
        if (root.TryGetProperty("fences", out JsonElement fs))
            foreach (JsonElement f in fs.EnumerateArray())
            {
                LatLon[] line = [.. f.GetProperty("line").EnumerateArray().Select(Place)];
                if (line.Length < 2 || line.Length > 2000) throw new InvalidDataException("a fence of too few or too many points");
                fences.Add(line);
            }
        var towers = new List<Landmark>();
        if (root.TryGetProperty("waterTowers", out JsonElement ts))
            foreach (JsonElement t in ts.EnumerateArray())
            {
                double height = t.GetProperty("heightM").GetDouble(), width = t.GetProperty("widthM").GetDouble();
                if (height is not (> 0 and <= 300) || width is not (> 0 and <= 60))
                    throw new InvalidDataException("a water tower out of bounds");
                towers.Add(new Landmark(LandmarkKind.WaterTower, Place(t), height, width, 0, 0));
            }
        return new SitePads(pads, lights, parks, props, fences) { WaterTowers = towers };

        static LatLon Place(JsonElement e)
        {
            double lat = e.GetProperty("lat").GetDouble(), lon = e.GetProperty("lon").GetDouble();
            return Math.Abs(lat) <= 90 && Math.Abs(lon) <= 180 ? new(lat, lon) : throw new InvalidDataException("a place off the globe");
        }
    }
}
