using EarthStream.Core.Clutter;
using EarthStream.Core.Packs;

namespace EarthStream.Clutter;

/// <summary>
/// One loaded mask with the layer it belongs to and its thinning strength (0..1). <paramref name="Window"/>: a hand-baked
/// site window (clutter.json "window"), kept above the on-demand canopy map in the directory.
/// </summary>
internal sealed record LoadedMask(string Layer, int Priority, string File, ClutterMask Mask, float Strength = 1f, bool Window = false);

/// <summary>
/// Finds and reads the clutter masks of every albedo layer under the pyramid folder (format.md §3b):
/// <c>&lt;pyramid&gt;\&lt;layer&gt;\*.esmk</c>. A corrupt or unreadable file is skipped with a warning; the rest still load.
/// Pure file work, run once on a background thread at mod load.
/// </summary>
internal static class ClutterMasks
{
    /// <summary>
    /// A mask's strength is its own clutter.json "masks" entry "strength" (window masks have one), else the layer's
    /// "strength", else 1. <paramref name="strengthOverrides"/> (mod.toml clutterLayerStrength, by layer name) win over
    /// both, for every mask of that layer.
    /// </summary>
    /// <param name="maxRegions">Most masks kept (the directory's slots, less one when the vegetation window needs one).</param>
    public static List<LoadedMask> Load(string pyramid, List<string> warnings, IReadOnlyDictionary<string, float>? strengthOverrides = null,
        int maxRegions = ClutterDirectory.MaxRegions)
    {
        var found = new List<LoadedMask>();
        if (!Directory.Exists(pyramid))
            return found; // no local pyramid (the usual case for players): no baked masks, the layer catalog logs it once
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
            float o = 1f;
            bool overridden = strengthOverrides != null
                && (strengthOverrides.TryGetValue(name, out o) || strengthOverrides.TryGetValue(Path.GetFileName(dir), out o));
            ClutterSidecar sidecar = ReadSidecar(Path.Combine(dir, ClutterSidecar.FileName), warnings);
            foreach (string file in Directory.EnumerateFiles(dir, "*" + ClutterMask.Extension).Order(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    string fileName = Path.GetFileName(file);
                    float strength = overridden ? o : sidecar.StrengthOf(fileName);
                    found.Add(new LoadedMask(name, info.Priority, fileName, ClutterMask.Read(file), strength, sidecar.IsWindow(fileName)));
                }
                catch (Exception ex)
                {
                    warnings.Add($"{file} skipped: {ex.Message}");
                }
            }
        }
        // Shader order (ClutterDirectory.Order): highest priority first, a layer's finer masks (windows) before its main
        // mask; the directory holds at most 8.
        found = found.OrderByDescending(m => m.Priority).ThenBy(m => m.Layer, StringComparer.Ordinal)
            .ThenByDescending(m => m.Mask.Level).ThenBy(m => m.File, StringComparer.Ordinal).ToList();
        maxRegions = Math.Clamp(maxRegions, 0, ClutterDirectory.MaxRegions);
        if (found.Count > maxRegions)
        {
            warnings.Add($"{found.Count} masks found; only the {maxRegions} highest-priority ones are used");
            found = found.Take(maxRegions).ToList();
        }
        return found;
    }

    /// <summary>A layer's clutter.json strengths (format.md §3b); defaults (1) when the file is missing or unreadable.</summary>
    public static ClutterSidecar ReadSidecar(string path, List<string> warnings)
    {
        if (!File.Exists(path))
            return ClutterSidecar.Default;
        try
        {
            return ClutterSidecar.Parse(File.ReadAllText(path), warnings, path);
        }
        catch (Exception ex)
        {
            warnings.Add($"{path}: {ex.Message}; strength 1");
            return ClutterSidecar.Default;
        }
    }
}
