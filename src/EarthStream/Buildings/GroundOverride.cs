using System.Collections;
using System.Reflection;
using EarthStream.Config;
using HarmonyLib;
using KSA;

namespace EarthStream.Buildings;

/// <summary>
/// Ground that EarthStream takes over from another mod: the listed static sub-objects (by default the concrete slab
/// KSAStarship puts at "Starbase OLM A") are not drawn, so the imagery is the ground there.
/// </summary>
/// <remarks>
/// One hook, resolved by reflection: a prefix on <c>StaticObject.ResolveAll()</c>, which <c>ModLibrary.RunPostLoad</c>
/// calls once after every mod's XML is loaded. It empties the <c>Models</c> list of each listed
/// <c>StaticSubObjectTemplate</c> before the game turns the templates into drawn models. Nothing else is touched:
/// the owning static object keeps its colliders, its pad height (SurfaceHeight), its footprint radius and its other
/// sub-objects (KSAStarship's floodlight masts), so craft stand and spawn exactly as before, and nothing is written
/// to saves or to the other mod's files. If the hook or the game's collection is missing, nothing is hidden.
/// This is a stop-gap until the other mod drops its own ground (Oliver, 13 Dec 2026).
/// </remarks>
internal static class GroundOverride
{
    private const string HarmonyId = "earthstream.groundoverride";

    private static Harmony? _harmony;
    private static HashSet<string> _ids = new(StringComparer.Ordinal);
    private static bool _applied;

    public static string Status { get; private set; } = "not installed";

    /// <summary>Call before the game's ModLibrary.RunPostLoad (EarthStream's load is early enough).</summary>
    public static void Install(EarthStreamConfig config)
    {
        if (config.SafeMode)
        {
            Status = "off (safe mode)";
            return;
        }
        if (config.HideGroundObjects.Count == 0)
        {
            Status = "off (hideGroundObjects = [])";
            return;
        }
        if (!config.ShaderInjection || !config.Streaming || config.Variant != Shader.ShaderVariant.Streaming)
        {
            // Without the imagery the hidden slab would leave stock grass under the launch mount.
            Status = "off (the imagery is off, so the other mod's ground stays)";
            Log.Info($"Ground override: {Status}.");
            return;
        }

        MethodInfo? resolveAll = AccessTools.DeclaredMethod(typeof(StaticObject), nameof(StaticObject.ResolveAll));
        if (resolveAll == null || !resolveAll.IsStatic || resolveAll.GetParameters().Length != 0)
        {
            Status = "off (game changed: StaticObject.ResolveAll not found)";
            Log.Warning($"Ground override: {Status}.");
            return;
        }

        _ids = new HashSet<string>(config.HideGroundObjects, StringComparer.Ordinal);
        _harmony = new Harmony(HarmonyId);
        _harmony.Patch(resolveAll, prefix: new HarmonyMethod(typeof(GroundOverride), nameof(ResolveAllPrefix)));
        Status = $"waiting for the game's static objects ({_ids.Count} id(s))";
    }

    public static void Shutdown()
    {
        try
        {
            _harmony?.UnpatchAll(HarmonyId);
        }
        catch (Exception ex)
        {
            Log.Warning($"Ground override: unpatching failed: {ex.Message}");
        }
        _harmony = null;
    }

    private static void ResolveAllPrefix()
    {
        if (_applied)
            return;
        _applied = true;
        try
        {
            Apply();
        }
        catch (Exception ex)
        {
            Status = $"off after an error ({ex.GetType().Name}); see the log";
            Log.Error($"Ground override: failed, nothing more is hidden; everything else carries on. {ex}");
        }
    }

    private static void Apply()
    {
        // ModLibrary.AllStaticSubObjects is internal: SerializedCollection<StaticSubObjectTemplate> with a public GetList().
        object? collection = AccessTools.Field(typeof(ModLibrary), "AllStaticSubObjects")?.GetValue(null);
        MethodInfo? getList = collection == null ? null : AccessTools.Method(collection.GetType(), "GetList", Type.EmptyTypes);
        if (getList?.Invoke(collection, null) is not IEnumerable templates)
        {
            Status = "off (game changed: ModLibrary.AllStaticSubObjects not found)";
            Log.Warning($"Ground override: {Status}.");
            return;
        }

        var hidden = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (object? item in templates)
        {
            if (item is not StaticSubObjectTemplate template || !_ids.Contains(template.Id))
                continue;
            seen.Add(template.Id);
            int models = template.Models.Count;
            template.Models.Clear();
            hidden.Add($"{template.Id} ({models} model(s))");
        }

        List<string> missing = _ids.Where(id => !seen.Contains(id)).OrderBy(id => id, StringComparer.Ordinal).ToList();
        if (hidden.Count == 0)
        {
            Status = "nothing to hide (none of the listed objects is installed)";
            Log.Info($"Ground override: {Status}: {string.Join(", ", missing)}.");
            return;
        }
        Status = $"{hidden.Count} object(s) hidden";
        Log.Info($"Ground override: not drawing {string.Join(", ", hidden)}; colliders and pad heights are unchanged."
                 + (missing.Count > 0 ? $" Not installed: {string.Join(", ", missing)}." : ""));
    }
}
