using System.Reflection;
using System.Text;
using Brutal.ShaderCApi;
using Brutal.VulkanApi;
using HarmonyLib;
using KSA;
using RenderCore;
using RenderCore.Shaders;

namespace EarthStream.Shader;

/// <summary>
/// Compiles <see cref="PartGlowPatch"/> in place of Core's part shaders whenever the game builds its part pipelines. Anything
/// unexpected (another mod's shader, a changed line, a compile error) lets the game compile its own.
/// </summary>
internal static class PartGlowHook
{
    public static string Status { get; private set; } = "not installed";

    /// <summary>The part shaders are ours, so a building can dissolve in.</summary>
    public static bool On => Status == "on";

    public static void Install(Harmony harmony)
    {
        MethodInfo? compile = AccessTools.DeclaredMethod(typeof(ShaderReference), nameof(ShaderReference.CompileVariantWithCustomOptions), [typeof(CompileOptions)]);
        if (compile == null || compile.ReturnType != typeof(VkShaderModule?))
        {
            Status = "stock (game changed: CompileVariantWithCustomOptions not found)";
            Log.Warning($"Building lights: {Status}; windows stay white, no street light on walls, no roof lights, and new buildings rise instead of fading in.");
            return;
        }
        harmony.Patch(compile, prefix: new HarmonyMethod(typeof(PartGlowHook), nameof(CompilePrefix)));
        Status = "waiting for the part pipelines";
    }

    private static bool CompilePrefix(ShaderReference __instance, CompileOptions options, ref VkShaderModule? __result)
    {
        int at = Array.FindIndex(PartGlowPatch.Targets, t => t.ShaderId == __instance.Id);
        if (at < 0) return true;
        try
        {
            if (__instance.Mod?.Id != "Core")
            {
                Stock($"the part shader is supplied by mod '{__instance.Mod?.Id}'");
                return true;
            }
            string path = Path.GetFullPath(__instance.ModPath);
            SpliceResult splice = PartGlowPatch.Build(PartGlowPatch.Targets[at], File.ReadAllText(path));
            if (!splice.Ok)
            {
                Stock(string.Join("; ", splice.Errors));
                return true;
            }
            __result = ShaderModuleUtils.FromString(Program.GetRenderer()!.Device, Encoding.UTF8.GetBytes(splice.Source!), VkShaderStageFlags.FragmentBit,
                options, NativeText.Utf8Z(path));
            if (!Status.StartsWith("stock")) Status = "on";
            Log.Info($"Building lights: compiled into {Path.GetFileName(path)}.");
            return false;
        }
        catch (Exception ex)
        {
            Stock($"{ex.GetType().Name}: {ex.Message}");
            return true;
        }
    }

    private static void Stock(string why)
    {
        Status = $"stock ({why})";
        Log.WarnOnce("part-glow", $"Building lights: the part shader stays the game's own, so windows stay white and walls get no street light: {why}");
    }
}
