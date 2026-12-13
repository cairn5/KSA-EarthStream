using EarthStream.Core.Clutter;
using EarthStream.Core.Packs;

namespace EarthStream.Clutter;

/// <summary>One loaded mask with the layer it belongs to.</summary>
internal sealed record LoadedMask(string Layer, int Priority, string File, ClutterMask Mask);

/// <summary>
/// Finds and reads the clutter masks of every albedo layer under the pyramid folder (format.md §3b):
/// <c>&lt;pyramid&gt;\&lt;layer&gt;\*.esmk</c>. A corrupt or unreadable file is skipped with a warning; the rest still load.
/// Pure file work, run once on a background thread at mod load.
/// </summary>
internal static class ClutterMasks
{
    public static List<LoadedMask> Load(string pyramid, List<string> warnings)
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
            foreach (string file in Directory.EnumerateFiles(dir, "*" + ClutterMask.Extension).Order(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    found.Add(new LoadedMask(name, info.Priority, Path.GetFileName(file), ClutterMask.Read(file)));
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
}
