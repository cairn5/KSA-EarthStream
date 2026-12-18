using System.Reflection;
using Brutal.ImGuiApi;
using HarmonyLib;
using KSA;

namespace EarthStream.Gui;

/// <summary>
/// EarthStream's entry in the menu bar's "Mods" menu, the way KSAStarship and ModernUI do it: the stock game has no
/// Mods menu, so each mod opens a menu labelled exactly "Mods" from a postfix on Program.DrawProgramMenusHook, and
/// ImGui appends every menu with that id to the first one. Mods > EarthStream > "EarthStream window" shows or hides
/// the windows, as the hotkey does. Fail-soft: if the hook is missing this logs a warning and the hotkey still works.
/// </summary>
internal static class ModsMenu
{
    private const string ModsLabel = "Mods";
    private const string Label = "EarthStream###EarthStreamMenu";
    private const string HarmonyId = "earthstream.menu";

    private static Harmony? _harmony;
    private static bool _failureLogged;

    public static void Install()
    {
        try
        {
            MethodInfo target = AccessTools.Method(typeof(Program), nameof(Program.DrawProgramMenusHook), Type.EmptyTypes)
                ?? throw new MissingMethodException("Program.DrawProgramMenusHook()");
            _harmony = new Harmony(HarmonyId);
            _harmony.Patch(target, postfix: new HarmonyMethod(typeof(ModsMenu), nameof(Postfix)));
            Log.Info("Mods menu: Mods > EarthStream added.");
        }
        catch (Exception ex)
        {
            try { _harmony?.UnpatchAll(HarmonyId); } catch { /* nothing left to undo */ }
            _harmony = null;
            Log.Warning($"Mods menu entry not installed ({ex.Message}); the window hotkey still works.");
        }
    }

    public static void Shutdown()
    {
        try { _harmony?.UnpatchAll(HarmonyId); } catch { /* shutting down */ }
        _harmony = null;
    }

    /// <summary>Harmony postfix on Program.DrawProgramMenusHook(), inside the menu bar. Every BeginMenu has its EndMenu.</summary>
    private static void Postfix()
    {
        try
        {
            if (!ImGui.BeginMenu(ModsLabel))
                return;
            try
            {
                if (Program.MainViewport is IGameViewportLifecycle viewport)
                    viewport.SetMenuBarInUse(true);
                if (!ImGui.BeginMenu(Label))
                    return;
                try
                {
                    bool open = DebugWindow.IsOpen;
                    if (ImGui.MenuItem("EarthStream window", DebugWindow.HotkeyText, ref open, true))
                        DebugWindow.SetOpen(open);
                }
                finally
                {
                    ImGui.EndMenu();
                }
            }
            finally
            {
                ImGui.EndMenu();
            }
        }
        catch (Exception ex)
        {
            if (!_failureLogged)
                Log.Warning($"Mods menu entry failed (logged once): {ex}");
            _failureLogged = true;
        }
    }
}
