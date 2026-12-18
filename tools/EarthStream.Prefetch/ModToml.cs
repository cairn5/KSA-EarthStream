using System.Globalization;

namespace EarthStream.Prefetch;

/// <summary>The few mod.toml keys the tool needs, read with a small line parser (the tool must not reference the mod or Tomlet).</summary>
public sealed record ModSettings
{
    public const string DefaultDataRoot = @"D:\KSAData";

    public string DataRoot { get; init; } = DefaultDataRoot;
    public string CacheRoot { get; init; } = "";
    public double CacheMaxGB { get; init; } = 30;
    public double BlockCacheMaxGB { get; init; } = 2;
    public int FetchConcurrency { get; init; } = 6;
    public int BakeThreads { get; init; } = 4;

    /// <summary>mod.toml <c>onDemandStockSea</c>: bake with the game's own height map, as the mod does.</summary>
    public bool StockSea { get; init; } = true;

    /// <summary>Where the map archives are; "" = Overture's newest release.</summary>
    public string MapRoot { get; init; } = "";

    /// <summary>mod.toml <c>s2Source</c> (section 10.9): which Sentinel-2 10 m layer to fill. Unknown values keep WorldCover, as the mod does.</summary>
    public EarthStream.Bake.Layers.S2Source S2Source { get; init; } = EarthStream.Bake.Layers.S2Source.WorldCover;

    private string ModDir { get; init; } = "";
    public string CacheRootPath => EarthStream.Core.ModPaths.CacheRoot(ModDir, CacheRoot);

    /// <summary>Reads <c>key = value</c> lines (any table): strings in '...' or "...", numbers, comments after #. Unknown keys are ignored.</summary>
    public static ModSettings Parse(string text)
    {
        var s = new ModSettings();
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#' || line[0] == '[') continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string key = line[..eq].Trim();
            string value = StripComment(line[(eq + 1)..].Trim());
            switch (key)
            {
                case "dataRoot": s = s with { DataRoot = Unquote(value) }; break;
                case "onDemandStockSea": s = s with { StockSea = !value.Equals("false", StringComparison.OrdinalIgnoreCase) }; break;
                case "mapRoot": s = s with { MapRoot = Unquote(value) }; break;
                case "cacheRoot": s = s with { CacheRoot = Unquote(value) }; break;
                case "cacheMaxGB" when TryDouble(value, out double a): s = s with { CacheMaxGB = a }; break;
                case "blockCacheMaxGB" when TryDouble(value, out double b): s = s with { BlockCacheMaxGB = b }; break;
                case "fetchConcurrency" when TryDouble(value, out double c): s = s with { FetchConcurrency = (int)Math.Clamp(c, 1, 32) }; break;
                case "bakeThreads" when TryDouble(value, out double d): s = s with { BakeThreads = (int)Math.Clamp(d, 1, 8) }; break;
                case "s2Source":
                    string src = Unquote(value).Trim().ToLowerInvariant();
                    if (src is "earthindex" or "earthindexv7" or "earth-index") s = s with { S2Source = EarthStream.Bake.Layers.S2Source.EarthIndex };
                    else if (src is "worldcover" or "worldcover2021") s = s with { S2Source = EarthStream.Bake.Layers.S2Source.WorldCover };
                    break;
            }
        }
        return s;
    }

    public static ModSettings Load(string? path)
    {
        if (path == null) return new ModSettings();
        string dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        string text = File.ReadAllText(path);
        string local = Path.Combine(dir, EarthStream.Core.ModPaths.LocalConfigFileName);
        if (Path.GetFileName(path).Equals(EarthStream.Core.ModPaths.ConfigFileName, StringComparison.OrdinalIgnoreCase) && File.Exists(local))
            text += "\n" + File.ReadAllText(local);
        return Parse(text) with { ModDir = dir };
    }

    private static bool TryDouble(string v, out double d) => double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d);

    private static string StripComment(string v)
    {
        if (v.Length > 0 && (v[0] == '\'' || v[0] == '"'))
        {
            char q = v[0];
            for (int i = 1; i < v.Length; i++)
            {
                if (q == '"' && v[i] == '\\') { i++; continue; }
                if (v[i] == q) return v[..(i + 1)];
            }
            return v;
        }
        int hash = v.IndexOf('#');
        return (hash >= 0 ? v[..hash] : v).Trim();
    }

    private static string Unquote(string v)
    {
        if (v.Length >= 2 && v[0] == '\'' && v[^1] == '\'') return v[1..^1]; // literal string: backslashes as they are
        if (v.Length >= 2 && v[0] == '"' && v[^1] == '"')
            return v[1..^1].Replace("\\\\", "\u0001").Replace("\\\"", "\"").Replace("\u0001", "\\");
        return v;
    }
}
