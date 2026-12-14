using System.Reflection;
using Brutal.Numerics;
using HarmonyLib;
using KSA;
using KSA.Atmosphere.Rendering;
using KSA.Rendering.Water.Rendering;
using KSA.Rendering.Water.Rendering.ShaderStructs;

namespace EarthStream.Heights;

/// <summary>
/// Hands the atlas's bindless handle to the spliced Ocean.frag (research 09 §5.4): a postfix on
/// OceanRenderData.UpdateTangentFrameData writes handle + 1 into FrameTangent.W of that frame's DynamicOceanData.
/// Stock writes 0 there (KSAsource 313379) and no stock shader reads it, so 0 means "no atlas" to our library and
/// nothing to anyone else. Only the covered body's ocean gets it, and only once the heights are armed.
/// </summary>
internal static class OceanMaskHandle
{
    private static OceanRenderData? _mine;
    private static bool _failed;

    public static bool Installed { get; private set; }
    public static long Writes { get; private set; }

    public static bool Install(Harmony harmony)
    {
        MethodInfo? target = AccessTools.DeclaredMethod(typeof(OceanRenderData), nameof(OceanRenderData.UpdateTangentFrameData),
            [typeof(double3), typeof(int), typeof(doubleQuat), typeof(doubleQuat), typeof(float4x4)]);
        if (target == null || AccessTools.Field(typeof(DynamicOceanData), nameof(DynamicOceanData.FrameTangent))?.FieldType != typeof(float4))
        {
            Log.Warning("Heights: OceanRenderData.UpdateTangentFrameData or DynamicOceanData.FrameTangent not found; the far-ocean mask stays stock.");
            return false;
        }
        harmony.Patch(target, postfix: new HarmonyMethod(typeof(OceanMaskHandle), nameof(UpdateTangentFrameDataPostfix)));
        Installed = true;
        return true;
    }

    private static void UpdateTangentFrameDataPostfix(OceanRenderData __instance, int frameIndex)
    {
        if (_failed || !HeightRuntime.Armed)
            return;
        try
        {
            if (HeightRuntime.Gpu is not { Handle: >= 0 } gpu || HeightRuntime.Body is not { } body)
                return;
            if (!ReferenceEquals(__instance, _mine))
            {
                OceanRenderer? ocean = Program.GetOceanRenderer();
                if (ocean == null || !ocean._celestialToOceanRenderData.TryGetValue(body.Hash, out OceanRenderData? data) || !ReferenceEquals(data, __instance))
                    return;
                _mine = __instance;
            }
            ref DynamicOceanData dynamic = ref __instance.OceanDynamicDataMemory.Offset(frameIndex * OceanRenderer.DynamicOceanDataStride).As<DynamicOceanData>();
            float4 tangent = dynamic.FrameTangent;
            dynamic.FrameTangent = new float4(tangent.X, tangent.Y, tangent.Z, gpu.Handle + 1);
            Writes++;
        }
        catch (Exception ex)
        {
            _failed = true;
            Log.Warning($"Heights: writing the atlas handle for the ocean mask failed; the far-ocean mask is stock from here on. {ex}");
        }
    }
}
