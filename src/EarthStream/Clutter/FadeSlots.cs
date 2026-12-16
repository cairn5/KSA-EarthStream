using System.Reflection;
using HarmonyLib;
using KSA;

namespace EarthStream.Clutter;

/// <summary>
/// Every clutter cell in view has a place in the table of fades. When an ecotype regenerates, the game gives all places back and hands them
/// out anew in another order, so each cell would find a stranger's fades and <see cref="Shader.ClutterFadePatch"/> would dissolve every
/// plant in again, every few seconds while ground is arriving. Here a cell that stays keeps its place.
/// </summary>
internal static class FadeSlots
{
    private static AccessTools.FieldRef<ClutterEcotypeRenderData, Dictionary<CubeCellGrid.Cell, uint>[]>? _blocks;
    private static AccessTools.FieldRef<ClutterEcotypeRenderData, Stack<uint>[]>? _free;
    private static AccessTools.FieldRef<ClutterEcotypeRenderData, CubeCellGrid[]>? _grids;

    /// <summary>The places of the cells unloaded in this call of OnFrameViewport; null outside a regeneration. Main thread only.</summary>
    private static Dictionary<CubeCellGrid.Cell, uint>? _kept;
    private static bool _sorted;

    /// <summary>Only then may new plants fade in.</summary>
    public static bool Installed { get; private set; }

    public static void Install(Harmony harmony)
    {
        try
        {
            Type data = typeof(ClutterEcotypeRenderData);
            _blocks = AccessTools.FieldRefAccess<ClutterEcotypeRenderData, Dictionary<CubeCellGrid.Cell, uint>[]>("_viewportFadeBlocks");
            _free = AccessTools.FieldRefAccess<ClutterEcotypeRenderData, Stack<uint>[]>("_freeFadeBlocks");
            _grids = AccessTools.FieldRefAccess<ClutterEcotypeRenderData, CubeCellGrid[]>("_viewportCellGrids");
            MethodInfo release = AccessTools.DeclaredMethod(data, "ReleaseFadeBlock") ?? throw new MissingMethodException("ReleaseFadeBlock");
            MethodInfo assign = AccessTools.DeclaredMethod(data, "AssignFadeBlock") ?? throw new MissingMethodException("AssignFadeBlock");
            MethodInfo frame = AccessTools.DeclaredMethod(data, "OnFrameViewport") ?? throw new MissingMethodException("OnFrameViewport");
            // The small ones first: they could otherwise already be inlined into the other.
            harmony.Patch(release, prefix: new HarmonyMethod(typeof(FadeSlots), nameof(ReleasePrefix)));
            harmony.Patch(assign, prefix: new HarmonyMethod(typeof(FadeSlots), nameof(AssignPrefix)));
            harmony.Patch(frame, prefix: new HarmonyMethod(typeof(FadeSlots), nameof(FramePrefix)), finalizer: new HarmonyMethod(typeof(FadeSlots), nameof(FrameFinalizer)));
            Installed = true;
        }
        catch (Exception ex)
        {
            Log.Warning($"Clutter: new plants do not fade in, because the game keeps its fades in another way now: {ex.Message}");
        }
    }

    private static void FramePrefix(bool needsRegeneration)
    {
        _kept = needsRegeneration ? new() : null;
        _sorted = false;
    }

    private static bool ReleasePrefix(ClutterEcotypeRenderData __instance, CubeCellGrid.Cell cell, int viewportSlot)
    {
        if (_kept == null) return true;
        if (_blocks!(__instance)[viewportSlot].Remove(cell, out uint block)) _kept[cell] = block;
        return false;
    }

    private static bool AssignPrefix(ClutterEcotypeRenderData __instance, CubeCellGrid.Cell cell, int viewportSlot)
    {
        if (_kept == null) return true;
        if (!_sorted)
        {
            // All have been unloaded by now: the places of those that do not come back are free for new cells.
            _sorted = true;
            var coming = new HashSet<CubeCellGrid.Cell>(_grids!(__instance)[viewportSlot].CellsToLoad);
            foreach (CubeCellGrid.Cell gone in _kept.Keys.Where(c => !coming.Contains(c)).ToList())
                if (_kept.Remove(gone, out uint free)) _free!(__instance)[viewportSlot].Push(free);
        }
        if (!_kept.Remove(cell, out uint block)) return true;
        _blocks!(__instance)[viewportSlot].TryAdd(cell, block);
        return false;
    }

    private static void FrameFinalizer(ClutterEcotypeRenderData __instance, IViewport viewport)
    {
        if (_kept is { Count: > 0 } left)
            foreach (uint block in left.Values) _free!(__instance)[GroundClutterRenderer.ResolveViewportSlot(viewport)].Push(block);
        _kept = null;
    }
}
