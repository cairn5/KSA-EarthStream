using System.Text.Json;

namespace EarthStream.Core.Clutter;

/// <summary>
/// The thinning strengths in a layer's <c>clutter.json</c> (format.md §3b): the layer's <c>"strength"</c>, and a mask's own
/// <c>"strength"</c> in its <c>"masks"</c> entry (window masks carry one), which replaces the layer's for that file.
/// Every value is 0..1; a missing or invalid value falls back to the layer's, and the layer's to 1.
/// <paramref name="WindowFiles"/> are the masks whose entry names a <c>"window"</c>: a hand-baked site window (Starbase's
/// Landsat window), which the clutter directory keeps above the on-demand canopy map.
/// </summary>
public sealed record ClutterSidecar(float LayerStrength, IReadOnlyDictionary<string, float> MaskStrengths, IReadOnlySet<string>? WindowFiles = null)
{
    public const string FileName = "clutter.json";

    public static ClutterSidecar Default { get; } = new(1f, new Dictionary<string, float>());

    /// <summary>The strength of one mask file (by file name, case-insensitive).</summary>
    public float StrengthOf(string file) => MaskStrengths.TryGetValue(file, out float s) ? s : LayerStrength;

    /// <summary>True when the mask's clutter.json entry names a site window (case-insensitive file name).</summary>
    public bool IsWindow(string file) => WindowFiles?.Contains(file) == true;

    public static ClutterSidecar Parse(string json, List<string> warnings, string source = FileName)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        float layer = 1f;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("strength", out JsonElement e))
            layer = Read(e, 1f, $"{source}: strength", warnings);
        var masks = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        var windows = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("masks", out JsonElement list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement m in list.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.Object || !m.TryGetProperty("file", out JsonElement f) || f.ValueKind != JsonValueKind.String)
                    continue;
                if (m.TryGetProperty("strength", out JsonElement ms))
                    masks[f.GetString()!] = Read(ms, layer, $"{source}: {f.GetString()} strength", warnings);
                if (m.TryGetProperty("window", out JsonElement w) && w.ValueKind == JsonValueKind.String && w.GetString()!.Length > 0)
                    windows.Add(f.GetString()!);
            }
        }
        return new ClutterSidecar(layer, masks, windows);
    }

    private static float Read(JsonElement e, float fallback, string what, List<string> warnings)
    {
        if (e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out double s) && double.IsFinite(s) && s >= 0 && s <= 1)
            return (float)s;
        warnings.Add($"{what} {e} is not a number in 0..1; using {fallback}");
        return fallback;
    }
}
