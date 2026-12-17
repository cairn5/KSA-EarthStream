using System.Text.Json;
using EarthStream.Core.Buildings;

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
public sealed record SitePads(IReadOnlyList<SitePad> Pads, IReadOnlyList<SiteLight> Lights)
{
    public const string FileName = "pads.json";
    private const int Version = 1;

    /// <summary>Those of every site under the data root. A file that cannot be read is reported and left out.</summary>
    public static IReadOnlyList<SitePads> Find(string dataRoot, Action<string>? warn = null)
    {
        var sites = new List<SitePads>();
        string root = SitePlate.Root(dataRoot);
        if (!Directory.Exists(root)) return sites;
        foreach (string folder in Directory.EnumerateDirectories(root).Order(StringComparer.OrdinalIgnoreCase))
        {
            string path = Path.Combine(folder, FileName);
            if (!File.Exists(path)) continue;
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
        return new SitePads(pads, lights);

        static LatLon Place(JsonElement e)
        {
            double lat = e.GetProperty("lat").GetDouble(), lon = e.GetProperty("lon").GetDouble();
            return Math.Abs(lat) <= 90 && Math.Abs(lon) <= 180 ? new(lat, lon) : throw new InvalidDataException("a place off the globe");
        }
    }
}
