using System.Globalization;

namespace EarthStream.Prefetch;

/// <summary>A command line the tool cannot use; the message is shown to the user as is.</summary>
public sealed class UsageException(string message) : Exception(message);

public enum CommandKind { Area, Route, Status, Delete }

/// <summary>A layer the tool can prefetch.</summary>
public enum LayerChoice { S2, Aerial, Vegetation, Roads, Buildings }

/// <summary>Everything a command line says (<see cref="Parser"/>); defaults that depend on the layer are applied later.</summary>
public sealed record PrefetchArgs
{
    public CommandKind Command { get; init; }

    /// <summary>Area: one point. Route: two or more (a single point is allowed and means the same as an area).</summary>
    public IReadOnlyList<(double Lat, double Lon)> Points { get; init; } = [];

    /// <summary>Area radius or route corridor half-width, km.</summary>
    public double RadiusKm { get; init; }

    public int MinLevel { get; init; } = 5;
    public int MaxLevel { get; init; } = 12;

    /// <summary>True when <c>--max-level</c> was given: the aerial layer then stops at it instead of at its default of 16.</summary>
    public bool MaxLevelGiven { get; init; }

    public IReadOnlyList<LayerChoice> Layers { get; init; } = [LayerChoice.S2];
    public string? CacheRoot { get; init; }
    public string? ModToml { get; init; }

    /// <summary>The game's folder, for its height map; null = the usual install folder.</summary>
    public string? GameDir { get; init; }
    public bool DryRun { get; init; }

    /// <summary>Delete: "worldcover", "aerials", "vegetation", "maps" or "all".</summary>
    public string? Group { get; init; }

    public double? CacheMaxGB { get; init; }
    public int? Threads { get; init; }
}

public static class Parser
{
    public const string Usage = """
        prefetch area   --lat <deg> --lon <deg> --radius-km <km> [--min-level 5] [--max-level 12] [--layers s2,aerial]
                        [--cache-root <dir>] [--mod-toml <file>] [--dry-run]
        prefetch route  --points "lat,lon;lat,lon;..." --corridor-km <km> [same options as area]
        prefetch status [--cache-root <dir>] [--mod-toml <file>]
        prefetch delete --group worldcover|aerials|vegetation|maps|all [--cache-root <dir>] [--mod-toml <file>]
        prefetch bundle --site cape|starbase --out <mod>\Ground ... (the launch-site ground that ships with the mod; run it bare for its options)
        Other options: --cache-max-gb <n> (page cache cap, default from mod.toml or 30), --threads <n> (bake threads, default 4),
        --game-dir <dir> (the game's folder: its height map decides where open water shows, and the game only uses pages baked with it).
        Layers: s2 = Sentinel-2 (L5..L12, the default), aerial = NOAA/NAIP aerials (L11..L18; up to L16 unless --max-level is given),
        vegetation = the tree mask from the Meta/WRI canopy height map (L13 only; baked whatever the level options),
        roads = roads from map data where no aerial shows them (L13..L17, so give --max-level),
        buildings = the map tiles the game makes its buildings from (no pages: the game builds them as it flies).
        Exit codes: 0 done, 1 bad command line, 2 cache in use by another process, 3 cache cap reached, 4 some pages failed, 130 stopped.
        """;

    private static readonly HashSet<string> ValueOptions = new(StringComparer.Ordinal)
    {
        "--lat", "--lon", "--radius-km", "--points", "--corridor-km", "--min-level", "--max-level", "--layers",
        "--cache-root", "--mod-toml", "--group", "--cache-max-gb", "--threads", "--game-dir",
    };

    /// <exception cref="UsageException">The arguments are wrong.</exception>
    public static PrefetchArgs Parse(IReadOnlyList<string> args)
    {
        if (args.Count == 0) throw new UsageException("no command given");
        CommandKind command = args[0].ToLowerInvariant() switch
        {
            "area" => CommandKind.Area,
            "route" => CommandKind.Route,
            "status" => CommandKind.Status,
            "delete" => CommandKind.Delete,
            _ => throw new UsageException($"unknown command '{args[0]}' (area, route, status or delete)"),
        };

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        bool dryRun = false;
        for (int i = 1; i < args.Count; i++)
        {
            string a = args[i];
            string? inline = null;
            int eq = a.IndexOf('=');
            if (a.StartsWith("--", StringComparison.Ordinal) && eq > 0) { inline = a[(eq + 1)..]; a = a[..eq]; }
            if (a == "--dry-run")
            {
                if (inline != null) throw new UsageException("--dry-run takes no value");
                dryRun = true;
                continue;
            }
            if (!ValueOptions.Contains(a)) throw new UsageException($"unknown option '{a}'");
            string value;
            if (inline != null) value = inline;
            else
            {
                if (i + 1 >= args.Count) throw new UsageException($"{a} needs a value");
                value = args[++i];
            }
            if (!values.TryAdd(a, value)) throw new UsageException($"{a} given twice");
        }

        var result = new PrefetchArgs
        {
            Command = command,
            DryRun = dryRun,
            CacheRoot = values.GetValueOrDefault("--cache-root"),
            ModToml = values.GetValueOrDefault("--mod-toml"),
            GameDir = values.GetValueOrDefault("--game-dir"),
        };
        if (result.CacheRoot is { } cr && string.IsNullOrWhiteSpace(cr)) throw new UsageException("--cache-root is empty");

        switch (command)
        {
            case CommandKind.Status:
                Reject(values, "status", "--lat", "--lon", "--radius-km", "--points", "--corridor-km", "--min-level", "--max-level", "--layers", "--group");
                if (dryRun) throw new UsageException("--dry-run does not apply to status");
                return result;
            case CommandKind.Delete:
                Reject(values, "delete", "--lat", "--lon", "--radius-km", "--points", "--corridor-km", "--min-level", "--max-level", "--layers");
                if (dryRun) throw new UsageException("--dry-run does not apply to delete");
                string group = (values.GetValueOrDefault("--group") ?? throw new UsageException("delete needs --group worldcover|aerials|vegetation|maps|all")).ToLowerInvariant();
                if (group is not ("worldcover" or "aerials" or "vegetation" or "maps" or "all"))
                    throw new UsageException($"unknown group '{group}' (worldcover, aerials, vegetation, maps or all)");
                return result with { Group = group };
        }

        // area and route
        int min = values.TryGetValue("--min-level", out string? sMin) ? ParseInt("--min-level", sMin, 0, 20) : 5;
        bool maxGiven = values.TryGetValue("--max-level", out string? sMax);
        int max = maxGiven ? ParseInt("--max-level", sMax!, 0, 20) : 12;
        if (min > max) throw new UsageException($"--min-level {min} is above --max-level {max}");
        var layers = ParseLayers(values.GetValueOrDefault("--layers") ?? "s2");
        double? capGb = values.TryGetValue("--cache-max-gb", out string? sCap) ? ParseDouble("--cache-max-gb", sCap, 0.001, 100000) : null;
        int? threads = values.TryGetValue("--threads", out string? sThr) ? ParseInt("--threads", sThr, 1, 16) : null;

        IReadOnlyList<(double, double)> points;
        double radius;
        if (command == CommandKind.Area)
        {
            Reject(values, "area", "--points", "--corridor-km", "--group");
            double lat = ParseDouble("--lat", values.GetValueOrDefault("--lat") ?? throw new UsageException("area needs --lat"), -90, 90);
            double lon = ParseLon(values.GetValueOrDefault("--lon") ?? throw new UsageException("area needs --lon"), "--lon");
            radius = ParseDouble("--radius-km", values.GetValueOrDefault("--radius-km") ?? throw new UsageException("area needs --radius-km"), 0.001, 5000);
            points = [(lat, lon)];
        }
        else
        {
            Reject(values, "route", "--lat", "--lon", "--radius-km", "--group");
            points = ParsePoints(values.GetValueOrDefault("--points") ?? throw new UsageException("route needs --points \"lat,lon;lat,lon;...\""));
            radius = ParseDouble("--corridor-km", values.GetValueOrDefault("--corridor-km") ?? throw new UsageException("route needs --corridor-km"), 0.001, 5000);
        }
        return result with
        {
            Points = points,
            RadiusKm = radius,
            MinLevel = min,
            MaxLevel = max,
            MaxLevelGiven = maxGiven,
            Layers = layers,
            CacheMaxGB = capGb,
            Threads = threads,
        };
    }

    public static IReadOnlyList<(double Lat, double Lon)> ParsePoints(string text)
    {
        var list = new List<(double, double)>();
        foreach (string part in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] ll = part.Split(',', StringSplitOptions.TrimEntries);
            if (ll.Length != 2) throw new UsageException($"point '{part}' is not lat,lon");
            list.Add((ParseDouble("--points latitude", ll[0], -90, 90), ParseLon(ll[1], "--points longitude")));
        }
        if (list.Count == 0) throw new UsageException("--points has no points");
        if (list.Count > 10000) throw new UsageException("--points has more than 10000 points");
        return list;
    }

    private static IReadOnlyList<LayerChoice> ParseLayers(string text)
    {
        var list = new List<LayerChoice>();
        foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            LayerChoice l = part.ToLowerInvariant() switch
            {
                "s2" or "sentinel2" or "sentinel-2" => LayerChoice.S2,
                "aerial" or "aerials" => LayerChoice.Aerial,
                "vegetation" or "trees" or "canopy" => LayerChoice.Vegetation,
                "roads" or "road" => LayerChoice.Roads,
                "buildings" or "building" => LayerChoice.Buildings,
                _ => throw new UsageException($"unknown layer '{part}' (s2, aerial, vegetation, roads or buildings)"),
            };
            if (!list.Contains(l)) list.Add(l);
        }
        if (list.Count == 0) throw new UsageException("--layers is empty");
        return list;
    }

    private static void Reject(Dictionary<string, string> values, string command, params string[] options)
    {
        foreach (string o in options)
            if (values.ContainsKey(o)) throw new UsageException($"{o} does not apply to {command}");
    }

    private static double ParseLon(string text, string name)
    {
        double lon = ParseDouble(name, text, -360, 360);
        if (lon > 180) lon -= 360;
        return lon;
    }

    private static double ParseDouble(string name, string text, double min, double max)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || !double.IsFinite(v))
            throw new UsageException($"{name}: '{text}' is not a number");
        if (v < min || v > max) throw new UsageException($"{name}: {text} is outside {min.ToString(CultureInfo.InvariantCulture)}..{max.ToString(CultureInfo.InvariantCulture)}");
        return v;
    }

    private static int ParseInt(string name, string text, int min, int max)
    {
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
            throw new UsageException($"{name}: '{text}' is not a whole number");
        if (v < min || v > max) throw new UsageException($"{name}: {v} is outside {min}..{max}");
        return v;
    }
}
