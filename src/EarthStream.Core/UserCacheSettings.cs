using System.Globalization;
using System.Text.Json;

namespace EarthStream.Core;

/// <summary>
/// The player's cache sizes, kept in a small JSON file apart from mod.toml (which ships with the mod and holds
/// comments, so it is never rewritten). A value in this file wins over mod.toml's cacheMaxGB / blockCacheMaxGB.
/// Reading never throws: a missing or damaged file means "no choice made".
/// </summary>
public sealed record UserCacheSettings(double? CacheMaxGB, double? BlockCacheMaxGB)
{
    public const string FileName = "user-settings.json";
    public const double MinPageGB = 1, MaxPageGB = 200;
    public const double MinBlockGB = 0.5, MaxBlockGB = 50;

    public static double ClampPage(double gb) => double.IsNaN(gb) ? MinPageGB : Math.Round(Math.Clamp(gb, MinPageGB, MaxPageGB), 1);

    public static double ClampBlock(double gb) => double.IsNaN(gb) ? MinBlockGB : Math.Round(Math.Clamp(gb, MinBlockGB, MaxBlockGB), 1);

    public static UserCacheSettings Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new(null, null);
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return new(null, null);
            return new(Read(doc.RootElement, "cacheMaxGB", ClampPage), Read(doc.RootElement, "blockCacheMaxGB", ClampBlock));
        }
        catch (JsonException)
        {
            return new(null, null);
        }
    }

    private static double? Read(JsonElement obj, string name, Func<double, double> clamp) =>
        obj.TryGetProperty(name, out JsonElement e) && e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out double v) && double.IsFinite(v)
            ? clamp(v)
            : null;

    public string ToJson() => string.Create(CultureInfo.InvariantCulture,
        $"{{\n  \"cacheMaxGB\": {(CacheMaxGB is { } p ? ClampPage(p) : ClampPage(20)):0.#},\n  \"blockCacheMaxGB\": {(BlockCacheMaxGB is { } b ? ClampBlock(b) : ClampBlock(2)):0.#}\n}}\n");

    /// <summary>Loads <paramref name="path"/>; no file or a bad one gives no choice.</summary>
    public static UserCacheSettings Load(string path)
    {
        try { return File.Exists(path) ? Parse(File.ReadAllText(path)) : new(null, null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(null, null); }
    }

    /// <summary>Writes through a temporary file so a crash cannot leave half a file. False if the folder is not writable.</summary>
    public bool TrySave(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, ToJson());
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
