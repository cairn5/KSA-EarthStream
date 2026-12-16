using System.Runtime.CompilerServices;
using EarthStream.Core;
using EarthStream.Core.Heights;
using HarmonyLib;
using KSA;

namespace EarthStream.Heights;

/// <summary>KSA samples the visible pad every frame, but remembers collider positions per simulation and body.
/// Invalidate on the simulation thread once after arming or replacing the ground at the Cape.</summary>
internal static class PadPosePatch
{
    private sealed class Seen { public int Epoch; }
    private static readonly ConditionalWeakTable<ConstraintSim, Seen> Simulations = new();
    private static int _epoch;

    public static void Install(Harmony harmony)
    {
        var target = AccessTools.DeclaredMethod(typeof(ConstraintSim), nameof(ConstraintSim.UpdateStaticObjectCollider));
        if (target == null || AccessTools.DeclaredField(typeof(ConstraintSim), "_launchPadsResolved")?.FieldType != typeof(bool))
        {
            Log.Warning("Heights: KSA pad cache unavailable. Existing simulations may retain the old pad altitude.");
            return;
        }
        harmony.Patch(target, prefix: new HarmonyMethod(typeof(PadPosePatch), nameof(BeforeCollider)));
    }

    public static void Armed() => Interlocked.Increment(ref _epoch);

    public static void GroundChanged(IReadOnlyList<PageKey> pages)
    {
        foreach (var key in pages)
            if (PageKey.FromDirection(PadGround.CapeDirection, key.Level) == key)
            {
                Interlocked.Increment(ref _epoch);
                return;
            }
    }

    private static void BeforeCollider(ConstraintSim __instance, ref bool ____launchPadsResolved)
    {
        int epoch = Volatile.Read(ref _epoch);
        Seen seen = Simulations.GetValue(__instance, static _ => new Seen());
        if (seen.Epoch == epoch) return;
        ____launchPadsResolved = false;
        seen.Epoch = epoch;
    }
}
