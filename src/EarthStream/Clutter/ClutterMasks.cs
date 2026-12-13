using System.Text.Json;
using EarthStream.Core.Clutter;
using EarthStream.Core.Packs;

namespace EarthStream.Clutter;

/// <summary>One loaded mask with the layer it belongs to and that layer's thinning strength (0..1).</summary>
internal sealed record LoadedMask(string Layer, int Priority, string File, ClutterMask Mask, float Strength = 1f);

/// <summary>
/// Finds and reads the clutter masks of every albedo layer under the pyramid folder (format.md §3b):
/// <c>&lt;pyramid&gt;\&lt;layer&gt;\*.esmk</c>. A corrupt or unreadable file is skipped with a warning; the rest still load.
/// Pure file work, run once on a background thread at mod load.
/// </summary>
internal static class ClutterMasks
{
    /// <summary>
    /// <paramref name="strengthOverrides"/> (mod.toml clutterLayerStrength, by layer name) win over the layer's
    /// clutter.json "strength"; a layer with neither thins at full strength.
    /// </summary>
    public static List<LoadedMask> Load(string pyramid, List<string> warnings, IReadOnlyDictionary<string, float>? strengthOverrides = null)
    {
        var found = new List<LoadedMask>();
        if (!Directory.Exists(pyramid))
        {
            warnings.Add($"pyramid folder {pyramid} does not exist");
            return found;
        }
        foreach (string dir in Directory.EnumerateDirectories(pyramid).Order(StringComparer.OrdinalIgnoreCase))
        {
            string json = Path.Combine(dir, LayerInfo.FileName);
            if (!File.Exists(json))
                continue;
            LayerInfo info;
            try
            {
                info = LayerInfo.Parse(File.ReadAllText(json));
            }
            catch (Exception ex)
            {
                warnings.Add($"{json}: {ex.Message}");
                continue;
            }
            if (info.Kind != "albedo")
                continue;
            string name = string.IsNullOrEmpty(info.Name) ? Path.GetFileName(dir) : info.Name;
            float strength = strengthOverrides != null && (strengthOverrides.TryGetValue(name, out float o) || strengthOverrides.TryGetValue(Path.GetFileName(dir), out o))
                ? o
                : ReadStrength(Path.Combine(dir, ClutterSidecar), warnings);
            foreach (string file in Directory.EnumerateFiles(dir, "*" + ClutterMask.Extension).Order(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    found.Add(new LoadedMask(name, info.Priority, Path.GetFileName(file), ClutterMask.Read(file), strength));
                }
                catch (Exception ex)
                {
                    warnings.Add($"{file} skipped: {ex.Message}");
                }
            }
        }
        // Shader order: highest priority first; the directory holds at most 8.
        found = found.OrderByDescending(m => m.Priority).ThenBy(m => m.Layer, StringComparer.Ordinal).ThenBy(m => m.File, StringComparer.Ordinal).ToList();
        if (found.Count > ClutterDirectory.MaxRegions)
        {
            warnings.Add($"{found.Count} masks found; only the {ClutterDirectory.MaxRegions} highest-priority ones are used");
            found = found.Take(ClutterDirectory.MaxRegions).ToList();
        }
        return found;
    }

    public const string ClutterSidecar = "clutter.json";

    /// <summary>The "strength" number of a layer's clutter.json (format.md §3b), 0..1; 1 when the file or key is missing.</summary>
    public static float ReadStrength(string path, List<string> warnings)
    {
        if (!File.Exists(path))
            return 1f;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("strength", out JsonElement e))
                return 1f;
            double s = e.GetDouble();
            if (double.IsFinite(s) && s >= 0 && s <= 1)
                return (float)s;
            warnings.Add($"{path}: strength {s} is outside 0..1; using 1");
        }
        catch (Exception ex)
        {
            warnings.Add($"{path}: {ex.Message}; strength 1");
        }
        return 1f;
    }
}
