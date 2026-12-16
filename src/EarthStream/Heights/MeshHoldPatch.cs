using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using EarthStream.Core.Heights;
using HarmonyLib;
using KSA;
using KSA.Rendering.Planet;

namespace EarthStream.Heights;

/// <summary>Puts <see cref="MeshHold"/> in the place where the game picks a view's planet mesh.</summary>
internal static class MeshHoldPatch
{
    private sealed class Held
    {
        public Celestial? Body;
        public int Mesh = -1;
    }

    private static readonly ConditionalWeakTable<PlanetViewportData, Held> Views = new();

    public static void Install(Harmony harmony)
    {
        try
        {
            MethodInfo? target = AccessTools.DeclaredMethod(typeof(PlanetViewportData), nameof(PlanetViewportData.OnPreRender));
            if (target == null)
                throw new MissingMethodException("PlanetViewportData.OnPreRender");
            harmony.Patch(target, transpiler: new HarmonyMethod(typeof(MeshHoldPatch), nameof(Transpiler)));
            Log.Info("Heights: the planet mesh is held over canyon rims and ridges.");
        }
        catch (Exception ex)
        {
            Log.Warning($"Heights: the planet mesh cannot be held, so the ground may flicker between meshes over steep terrain: {ex.Message}");
        }
    }

    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        MethodInfo stock = AccessTools.DeclaredMethod(typeof(Celestial), nameof(Celestial.GetLodLevel));
        var code = instructions.ToList();
        int at = code.FindIndex(c => c.Calls(stock));
        if (stock == null || at < 0 || code.FindIndex(at + 1, c => c.Calls(stock)) >= 0)
            throw new InvalidOperationException("the game picks its planet mesh in another way now");
        code[at].opcode = OpCodes.Call;
        code[at].operand = AccessTools.DeclaredMethod(typeof(MeshHoldPatch), nameof(Choose));
        code.Insert(at, new CodeInstruction(OpCodes.Ldarg_0));
        return code;
    }

    private static int Choose(Celestial body, double height, PlanetViewportData view)
    {
        int wanted = body.GetLodLevel(height);
        if (body.BodyTemplate.MeshCollection?.Value is not { } meshes)
            return wanted;
        Held held = Views.GetOrCreateValue(view);
        int mesh = MeshHold.Choose(held.Body == body ? held.Mesh : -1, wanted, height, i => meshes.Get(i).RenderDistance.InMeters());
        (held.Body, held.Mesh) = (body, mesh);
        return mesh;
    }
}
