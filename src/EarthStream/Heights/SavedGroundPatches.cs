using System.Reflection;
using EarthStream.Core;
using EarthStream.Core.Heights;
using HarmonyLib;
using KSA;

namespace EarthStream.Heights;

/// <summary>
/// A save's craft load onto the ground they were saved on: postfixes on UncompressedSave.Write (a note of the on-demand
/// height pages under the craft at rest goes beside the save) and ApplyLoaded (those pages, and no others, are put back
/// before the first step). A save without a note was made without real ground there. Fail-soft: a save or a load never fails.
/// </summary>
internal static class SavedGroundPatches
{
    /// <summary>With on-demand heights only. False: the targets are gone and nothing is patched.</summary>
    public static bool Install(Harmony harmony)
    {
        MethodInfo? write = AccessTools.DeclaredMethod(typeof(UncompressedSave), nameof(UncompressedSave.Write), Type.EmptyTypes);
        MethodInfo? loaded = AccessTools.DeclaredMethod(typeof(UncompressedSave), "ApplyLoaded", Type.EmptyTypes);
        if (write == null || write.ReturnType != typeof(bool) || loaded == null)
        {
            Log.Warning("Heights: the save hooks were not found (game changed); craft in a loaded save may stand above or below real ground.");
            return false;
        }
        harmony.Patch(write, postfix: new HarmonyMethod(typeof(SavedGroundPatches), nameof(WritePostfix)));
        harmony.Patch(loaded, postfix: new HarmonyMethod(typeof(SavedGroundPatches), nameof(LoadedPostfix)));
        return true;
    }

    private static void WritePostfix(UncompressedSave __instance, bool __result)
    {
        if (!__result || !HeightRuntime.Armed || HeightRuntime.Field is not { } field || HeightRuntime.Body is not { } body)
            return;
        try
        {
            string path = Path.Combine(__instance.Directory.FullName, SavedGround.FileName);
            var pages = OnDemandHeights.GroundUnderCraft(field, body);
            if (pages.Count > 0)
                File.WriteAllText(path, SavedGround.Format(pages));
            else if (File.Exists(path))
                File.Delete(path);
            Log.Info($"Heights: save '{__instance.Id}': {pages.Count} real-ground pages under its craft noted.");
        }
        catch (Exception ex)
        {
            Log.Warning($"Heights: the ground under save '{__instance.Id}' could not be noted: {ex.Message}");
        }
    }

    private static void LoadedPostfix(UncompressedSave __instance)
    {
        if (HeightRuntime.Field is not { } field || HeightRuntime.Body is not { } body || Universe.CurrentSystem == null)
            return;
        try
        {
            string path = Path.Combine(__instance.Directory.FullName, SavedGround.FileName);
            IReadOnlyList<(string, PageKey)> saved = [];
            try
            {
                if (File.Exists(path))
                    saved = SavedGround.Parse(File.ReadAllText(path));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                Log.Warning($"Heights: {path} could not be read, so the save gets ground without real pages: {ex.Message}");
            }
            Log.Info($"Heights: save '{__instance.Id}' loaded: {OnDemandHeights.RestoreGround(field, body, saved)}.");
        }
        catch (Exception ex)
        {
            Log.Warning($"Heights: the ground for save '{__instance.Id}' could not be put back: {ex.Message}");
        }
    }
}
