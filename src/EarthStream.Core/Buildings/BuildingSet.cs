using System.Globalization;
using System.Text.Json;

namespace EarthStream.Core.Buildings;

/// <summary>One LOD mesh of a building: the glTF mesh name (the MeshReference id) and the template key.</summary>
public sealed record BuildingMesh(int Lod, string Mesh, string Key, int Triangles, bool Shadow);

/// <summary>A point of a building's footprint or a terrain sample, in metres east and north of its anchor.</summary>
public readonly record struct EastNorth(double East, double North);

/// <summary>A latitude/longitude pair in degrees (KSA sphere, format.md §1).</summary>
public readonly record struct LatLon(double Lat, double Lon);

/// <summary>One building of a manifest v2 set (research 06 §2.4).</summary>
public sealed record BuildingInfo(
    string Osm,
    string Name,
    string Tile,
    string Source,
    LatLon Anchor,
    double HeightM,
    double RadiusM,
    IReadOnlyList<EastNorth> Footprint,
    IReadOnlyList<LatLon> TerrainSamples,
    IReadOnlyList<BuildingMesh> Meshes)
{
    // Pipe runs can leave a site without replacing any streamed buildings along their route.
    public bool Supplement { get; init; }
    public BuildingMesh? MeshFor(int lod) => Meshes.FirstOrDefault(m => m.Lod == lod);
}

/// <summary>One tile file of the set: which glb holds which buildings.</summary>
public sealed record BuildingTile(string Id, LatLon Anchor, double RadiusM, string File, IReadOnlyList<string> Buildings);

/// <summary>LOD and culling settings from the manifest (research 06 §3.8).</summary>
public sealed record BuildingLodSettings(double Lod0MaxM = 1500, double Hysteresis = 0.1, double MinPixels = 2.0, double MaxDistanceM = 40_000);

/// <summary>
/// A merged building set (format "earthstream-buildings", version 2), as written by tools/buildings/merge_buildings.py.
/// Parsing is tolerant: a malformed building or tile is dropped with a message and the rest is kept; only a wrong
/// format, a wrong version or unreadable JSON fail the whole set. Ids in the manifest's exclusion snapshot are dropped
/// again here (the run-time guard of research 06 §4.4).
/// </summary>
public sealed class BuildingSet
{
    public const string Format = "earthstream-buildings";
    public const int Version = 2;

    public bool KeepLandmarks { get; init; }
    public required string Set { get; init; }
    public required LatLon Origin { get; init; }
    public required double PlinthM { get; init; }
    public required string Material { get; init; }
    public required BuildingLodSettings Lod { get; init; }
    public required IReadOnlyList<BuildingTile> Tiles { get; init; }
    public required IReadOnlyList<BuildingInfo> Buildings { get; init; }
    public required IReadOnlySet<string> ExcludedIds { get; init; }
    public required IReadOnlyList<string> Attribution { get; init; }

    /// <summary>Every mesh name the set needs, in manifest order.</summary>
    public IEnumerable<string> MeshNames => Buildings.SelectMany(b => b.Meshes).Select(m => m.Mesh);

    public static BuildingSet? Load(string manifestPath, List<string> messages)
    {
        string text;
        try
        {
            text = File.ReadAllText(manifestPath);
        }
        catch (Exception ex)
        {
            messages.Add($"cannot read {manifestPath}: {ex.Message}");
            return null;
        }
        return Parse(text, messages);
    }

    public static BuildingSet? Parse(string json, List<string> messages)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (JsonException ex)
        {
            messages.Add($"manifest is not JSON: {ex.Message}");
            return null;
        }
        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                messages.Add("manifest is not a JSON object");
                return null;
            }
            if (Str(root, "format") != Format)
            {
                messages.Add($"format is '{Str(root, "format")}', expected '{Format}'");
                return null;
            }
            if (Num(root, "version") is not double v || (int)v != Version)
            {
                messages.Add($"version {Num(root, "version")?.ToString(CultureInfo.InvariantCulture) ?? "missing"} is not {Version}");
                return null;
            }

            LatLon origin = default;
            if (root.TryGetProperty("site", out JsonElement site) && site.TryGetProperty("origin", out JsonElement o) && ReadLatLon(o) is LatLon oll)
                origin = oll;
            else
                messages.Add("site.origin missing; using 0,0");

            double plinth = Num(root, "plinthM") ?? 8.0;
            if (!(plinth >= 0 && plinth <= 50))
            {
                messages.Add($"plinthM {plinth} out of range; using 8");
                plinth = 8.0;
            }

            var lod = new BuildingLodSettings();
            if (root.TryGetProperty("lod", out JsonElement l) && l.ValueKind == JsonValueKind.Object)
            {
                lod = new BuildingLodSettings(
                    Num(l, "lod0MaxM") ?? lod.Lod0MaxM, Num(l, "hysteresis") ?? lod.Hysteresis,
                    Num(l, "minPixels") ?? lod.MinPixels, Num(l, "maxDistanceM") ?? lod.MaxDistanceM);
            }

            var excluded = new HashSet<string>(StringComparer.Ordinal);
            if (root.TryGetProperty("exclusions", out JsonElement ex) && ex.TryGetProperty("ids", out JsonElement ids) && ids.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement id in ids.EnumerateArray())
                    if (id.ValueKind == JsonValueKind.String)
                        excluded.Add(id.GetString()!);
            }

            var tiles = new List<BuildingTile>();
            if (root.TryGetProperty("tiles", out JsonElement ts) && ts.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement t in ts.EnumerateArray())
                {
                    string? id = Str(t, "id");
                    string? file = Str(t, "file");
                    LatLon? anchor = t.TryGetProperty("anchor", out JsonElement a) ? ReadLatLon(a) : null;
                    if (id == null || file == null || anchor == null || !IsSafeRelativePath(file))
                    {
                        messages.Add($"tile '{id ?? "?"}' has no id, anchor or a usable file; skipped");
                        continue;
                    }
                    var members = new List<string>();
                    if (t.TryGetProperty("buildings", out JsonElement bs) && bs.ValueKind == JsonValueKind.Array)
                        members.AddRange(bs.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!));
                    tiles.Add(new BuildingTile(id, anchor.Value, Num(t, "radiusM") ?? 0, file, members));
                }
            }
            var tileIds = tiles.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);

            var buildings = new List<BuildingInfo>();
            var meshNames = new HashSet<string>(StringComparer.Ordinal);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            if (root.TryGetProperty("buildings", out JsonElement bl) && bl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement b in bl.EnumerateArray())
                {
                    BuildingInfo? info = ReadBuilding(b, messages);
                    if (info == null)
                        continue;
                    if (excluded.Contains(info.Osm))
                    {
                        messages.Add($"{info.Osm} is in the exclusion snapshot; skipped");
                        continue;
                    }
                    if (!tileIds.Contains(info.Tile))
                    {
                        messages.Add($"{info.Osm} names tile '{info.Tile}', which the manifest does not list; skipped");
                        continue;
                    }
                    if (info.Meshes.Any(m => !meshNames.Add(m.Mesh) || !keys.Add(m.Key)))
                    {
                        messages.Add($"{info.Osm} repeats a mesh name or key of another building; skipped");
                        continue;
                    }
                    buildings.Add(info);
                }
            }

            var attribution = new List<string>();
            if (root.TryGetProperty("attribution", out JsonElement at) && at.ValueKind == JsonValueKind.Array)
                attribution.AddRange(at.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!));

            return new BuildingSet
            {
                KeepLandmarks = root.TryGetProperty("keepLandmarks", out var keep) && keep.ValueKind == JsonValueKind.True,
                Set = Str(root, "set") ?? "unnamed",
                Origin = origin,
                PlinthM = plinth,
                Material = Str(root, "material") ?? "EarthStream_Buildings",
                Lod = lod,
                Tiles = tiles,
                Buildings = buildings,
                ExcludedIds = excluded,
                Attribution = attribution,
            };
        }
    }

    private static BuildingInfo? ReadBuilding(JsonElement b, List<string> messages)
    {
        string? osm = Str(b, "osm");
        string? tile = Str(b, "tile");
        LatLon? anchor = b.TryGetProperty("anchor", out JsonElement a) ? ReadLatLon(a) : null;
        if (osm == null || tile == null || anchor == null)
        {
            messages.Add($"building '{osm ?? "?"}' has no osm id, tile or anchor; skipped");
            return null;
        }
        var meshes = new List<BuildingMesh>();
        if (b.TryGetProperty("meshes", out JsonElement ms) && ms.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement m in ms.EnumerateArray())
            {
                string? name = Str(m, "mesh");
                string? key = Str(m, "key");
                double? lod = Num(m, "lod");
                if (name == null || key == null || lod is not (0 or 1) || name.StartsWith("_Col", StringComparison.Ordinal))
                {
                    messages.Add($"{osm}: a mesh entry has no usable name, key or lod; ignored");
                    continue;
                }
                bool shadow = !m.TryGetProperty("shadow", out JsonElement sh) || sh.ValueKind != JsonValueKind.False;
                meshes.Add(new BuildingMesh((int)lod, name, key, (int)(Num(m, "triangles") ?? 0), shadow));
            }
        }
        if (meshes.All(m => m.Lod != 0))
        {
            messages.Add($"{osm} has no LOD0 mesh; skipped");
            return null;
        }
        var samples = new List<LatLon>();
        if (b.TryGetProperty("terrainSamples", out JsonElement ss) && ss.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement s in ss.EnumerateArray())
                if (ReadPair(s) is (double la, double lo) && Math.Abs(la) <= 90 && Math.Abs(lo) <= 360)
                    samples.Add(new LatLon(la, lo));
        }
        if (samples.Count == 0)
            samples.Add(anchor.Value);
        var footprint = new List<EastNorth>();
        if (b.TryGetProperty("footprint", out JsonElement fs) && fs.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement f in fs.EnumerateArray())
                if (ReadPair(f) is (double e, double n))
                    footprint.Add(new EastNorth(e, n));
        }
        double radius = Num(b, "radiusM") ?? 0;
        if (!(radius > 0) || radius > 5000)
        {
            messages.Add($"{osm}: radiusM {radius} is not usable; skipped");
            return null;
        }
        return new BuildingInfo(osm, Str(b, "name") ?? "", tile, Str(b, "source") ?? "", anchor.Value, Num(b, "heightM") ?? 0, radius,
            footprint, samples, meshes)
        {
            Supplement = b.TryGetProperty("supplement", out var supplement) && supplement.ValueKind == JsonValueKind.True,
        };
    }

    /// <summary>A manifest-relative path that stays inside the set's folder.</summary>
    public static bool IsSafeRelativePath(string path) =>
        path.Length > 0 && !Path.IsPathRooted(path) && !path.Split('/', '\\').Any(p => p == ".." || p.Length == 0);

    private static LatLon? ReadLatLon(JsonElement e) =>
        Num(e, "lat") is double lat && Num(e, "lon") is double lon && Math.Abs(lat) <= 90 && Math.Abs(lon) <= 360 ? new LatLon(lat, lon) : null;

    private static (double, double)? ReadPair(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() != 2)
            return null;
        JsonElement x = e[0], y = e[1];
        if (x.ValueKind != JsonValueKind.Number || y.ValueKind != JsonValueKind.Number)
            return null;
        double a = x.GetDouble(), b = y.GetDouble();
        return double.IsFinite(a) && double.IsFinite(b) ? (a, b) : null;
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? Num(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number && double.IsFinite(v.GetDouble())
            ? v.GetDouble() : null;
}
