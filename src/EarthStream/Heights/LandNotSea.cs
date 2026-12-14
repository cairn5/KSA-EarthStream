using System.Reflection;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Core;
using EarthStream.Config;
using EarthStream.Core.Heights;
using HarmonyLib;
using KSA;
using KSA.Rendering.Water.Rendering;

namespace EarthStream.Heights;

/// <summary>
/// Land is not sea (research 09 §5.5). With real heights the pad stands 3 m above the still sea, inside the reach of
/// the game's wave-height estimate, so a standing craft would count as in the ocean. Three patches, each with its own
/// switch, each skipped on its own if its target is missing, all three asking the one dry-land question
/// (<see cref="HeightRuntime.IsDryLand"/>) and acting only inside height coverage and only once armed.
/// </summary>
internal static class LandNotSea
{
    /// <summary>Above this camera height over the still sea the stock underwater pass returns by itself.</summary>
    private const double UnderwaterCheckBelowM = 100;

    private static long _o1Hits, _o1FloatingSkips, _o2Hits, _o3Hits;

    public static string Status { get; private set; } = "not installed";
    public static long O1Hits => Interlocked.Read(ref _o1Hits);
    public static long O1FloatingSkips => Interlocked.Read(ref _o1FloatingSkips);
    public static long O2Hits => Interlocked.Read(ref _o2Hits);
    public static long O3Hits => Interlocked.Read(ref _o3Hits);

    public static void Install(Harmony harmony, EarthStreamConfig config)
    {
        var parts = new List<string>();
        if (config.HeightsOceanContactFix)
        {
            MethodInfo? recompute = AccessTools.DeclaredMethod(typeof(PhysicsEnvironment), nameof(PhysicsEnvironment.RecomputePositionalValues),
                [typeof(double3), typeof(double3), typeof(VehicleProperties).MakeByRefType()]);
            if (recompute != null && recompute.IsStatic)
                recompute = null;
            parts.Add(Patch(harmony, recompute, "O1 PhysicsEnvironment.RecomputePositionalValues", postfix: nameof(RecomputePositionalValuesPostfix)));
        }
        if (config.HeightsOceanQueryFix)
        {
            MethodInfo? query = AccessTools.DeclaredMethod(typeof(OceanRenderer), nameof(OceanRenderer.GetOceanHeightAtPositionCcf),
                [typeof(Celestial), typeof(double3)]);
            parts.Add(Patch(harmony, query, "O2 OceanRenderer.GetOceanHeightAtPositionCcf", postfix: nameof(GetOceanHeightPostfix)));
        }
        if (config.HeightsUnderwaterFix)
        {
            MethodInfo? underwater = AccessTools.DeclaredMethod(typeof(OceanRenderer), nameof(OceanRenderer.RenderUnderwater),
                [typeof(Celestial), typeof(CommandBuffer), typeof(IViewport), typeof(int)]);
            parts.Add(Patch(harmony, underwater, "O3 OceanRenderer.RenderUnderwater", prefix: nameof(RenderUnderwaterPrefix)));
        }
        Status = parts.Count == 0 ? "off (all three switches are false)" : string.Join(", ", parts);
        Log.Info($"Heights: land-not-sea patches: {Status}.");
    }

    private static string Patch(Harmony harmony, MethodInfo? target, string name, string? prefix = null, string? postfix = null)
    {
        string label = name[..2];
        if (target == null)
        {
            Log.Warning($"Heights: {name} not found; that patch is skipped, the heights still arm.");
            return label + " missing";
        }
        try
        {
            harmony.Patch(target,
                prefix: prefix == null ? null : new HarmonyMethod(typeof(LandNotSea), prefix),
                postfix: postfix == null ? null : new HarmonyMethod(typeof(LandNotSea), postfix));
            return label + " on";
        }
        catch (Exception ex)
        {
            Log.Warning($"Heights: {name} could not be patched; that patch is skipped, the heights still arm. {ex.Message}");
            return label + " failed";
        }
    }

    /// <summary>
    /// O1. Runs on the vehicle solver thread after every positional recompute. 0 is what the game itself stores for a
    /// body with no ocean (KSAsource 156346-156358), and the readers of these fields accept it, except one:
    /// UpdateFlotationRadius (161043-161052) moves a Floating craft to OceanRadius plus its draft. So a Floating craft
    /// is left alone (<see cref="DryLandRule.ShouldZeroOcean"/>).
    /// </summary>
    private static void RecomputePositionalValuesPostfix(ref PhysicsEnvironment __instance, double3 positionClosestParentCcf, in VehicleProperties props)
    {
        if (!HeightRuntime.Armed || __instance.OceanRadius == 0.0)
            return;
        try
        {
            if (__instance.ClosestParent is not Celestial body || body.Id != HeightRuntime.BodyId)
                return;
            bool dry = HeightRuntime.IsDryLand(positionClosestParentCcf);
            if (!dry)
                return;
            if (!DryLandRule.ShouldZeroOcean(dry, props.Situation == Situation.Floating))
            {
                Interlocked.Increment(ref _o1FloatingSkips);
                return;
            }
            __instance.OceanRadius = 0.0;
            __instance.OceanVolume = 0.0;
            __instance.OceanSurfaceArea = 0.0;
            Interlocked.Increment(ref _o1Hits);
        }
        catch (Exception ex)
        {
            Log.WarnOnce("heights-o1", $"Heights: the ocean-contact fix threw; that call kept the stock values. {ex}");
        }
    }

    /// <summary>O2. Over dry real ground the answer is the still level, not a wave, so radar altitude reads to the ground.</summary>
    private static void GetOceanHeightPostfix(Celestial body, double3 positionCcf, ref double __result)
    {
        if (!HeightRuntime.Armed || body == null)
            return;
        try
        {
            double level = HeightRuntime.OceanLevelM;
            if (__result == level || body.Id != HeightRuntime.BodyId || !HeightRuntime.HasOcean)
                return;
            if (!HeightRuntime.IsDryLand(positionCcf))
                return;
            __result = level;
            Interlocked.Increment(ref _o2Hits);
        }
        catch (Exception ex)
        {
            Log.WarnOnce("heights-o2", $"Heights: the ocean-query fix threw; that call kept the stock value. {ex}");
        }
    }

    /// <summary>O3. The underwater post-process has no terrain check; skip it for a camera over dry real ground.</summary>
    private static bool RenderUnderwaterPrefix(Celestial? celestial, IViewport inViewport)
    {
        if (!HeightRuntime.Armed || celestial == null)
            return true;
        try
        {
            if (celestial.Id != HeightRuntime.BodyId || !HeightRuntime.HasOcean)
                return true;
            double3 cameraCcf = celestial.GetPositionCce(inViewport.GetCamera().PositionEcl).Transform(celestial.GetCce2Ccf());
            if (cameraCcf.Length() - (celestial.MeanRadius + HeightRuntime.OceanLevelM) > UnderwaterCheckBelowM)
                return true;
            if (!HeightRuntime.IsDryLand(cameraCcf))
                return true;
            Interlocked.Increment(ref _o3Hits);
            return false;
        }
        catch (Exception ex)
        {
            Log.WarnOnce("heights-o3", $"Heights: the underwater fix threw; the stock pass runs. {ex}");
            return true;
        }
    }
}
