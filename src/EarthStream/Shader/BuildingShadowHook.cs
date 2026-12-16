using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Brutal.ShaderCApi;
using Brutal.VulkanApi;
using HarmonyLib;
using KSA;
using KSA.Rendering.Lighting;
using RenderCore;
using RenderCore.Shaders;

namespace EarthStream.Shader;

/// <summary>
/// Puts <see cref="BuildingShadowPatch"/> into the pipeline the game draws the sun's part shadows with: while the game builds
/// that one pipeline, its description gets our two shaders. Anything unexpected leaves the game's own, and shadows come at once.
/// </summary>
internal static unsafe class BuildingShadowHook
{
    private static bool _building;
    private static VkShaderModule _vertex, _fragment;
    private static VkPipelineShaderStageCreateInfo* _stages;

    public static void Install(Harmony harmony)
    {
        MethodInfo? create = AccessTools.DeclaredMethod(typeof(PartModelRenderer.DepthData), nameof(PartModelRenderer.DepthData.CreateCsmPipeline));
        MethodInfo? setup = AccessTools.DeclaredMethod(typeof(CascadedShadowSystem), nameof(CascadedShadowSystem.SetupGraphicsPipeline));
        if (create == null || setup == null)
        {
            Log.Warning("Building shadows: the game builds its shadow pipeline in another way now; a new building's shadow comes at once.");
            return;
        }
        // This one first: a small method could otherwise already be inlined into the other.
        harmony.Patch(setup, postfix: new HarmonyMethod(typeof(BuildingShadowHook), nameof(SetupPostfix)));
        harmony.Patch(create, prefix: new HarmonyMethod(typeof(BuildingShadowHook), nameof(CreatePrefix)),
            finalizer: new HarmonyMethod(typeof(BuildingShadowHook), nameof(CreateFinalizer)));
    }

    private static void CreatePrefix() => _building = true;

    private static void SetupPostfix(ref VkGraphicsPipelineCreateInfo info)
    {
        if (!_building || _stages != null) return;
        try
        {
            ShaderReference shader = ModLibrary.Get<ShaderReference>(BuildingShadowPatch.VertexId);
            if (shader.Mod?.Id != "Core" || info.StageCount != 1) throw new InvalidOperationException("the shadow shader is not the game's own");
            string path = Path.GetFullPath(shader.ModPath);
            SpliceResult vertex = BuildingShadowPatch.BuildVertex(File.ReadAllText(path));
            if (!vertex.Ok) throw new InvalidOperationException(string.Join("; ", vertex.Errors));
            var device = Program.GetRenderer()!.Device;
            using (CompileOptions options = ShaderCompilerResolve.GetCompileOptionsWithIncludeCallback())
            {
                if (GameSettings.Current.Graphics.VesselDeformation) options.AddMacroDefinition("ENABLE_DEFORMATION"u8, ReadOnlySpan<byte>.Empty);
                _vertex = ShaderModuleUtils.FromString(device, Encoding.UTF8.GetBytes(vertex.Source!), VkShaderStageFlags.VertexBit, options, NativeText.Utf8Z(path));
                _fragment = ShaderModuleUtils.FromString(device, Encoding.UTF8.GetBytes(BuildingShadowPatch.Fragment), VkShaderStageFlags.FragmentBit, options,
                    NativeText.Utf8Z(path + ".earthstream.frag"));
            }
            _stages = (VkPipelineShaderStageCreateInfo*)NativeMemory.Alloc(2, (nuint)sizeof(VkPipelineShaderStageCreateInfo));
            _stages[0] = info.Stages[0]; // with the game's constants
            _stages[0].Module = _vertex;
            _stages[1] = new VkPipelineShaderStageCreateInfo { Name = info.Stages[0].Name, Module = _fragment, Stage = VkShaderStageFlags.FragmentBit };
            info.Stages = _stages;
            info.StageCount = 2;
            Log.Info("Building shadows: they come in with their buildings.");
        }
        catch (Exception ex)
        {
            Log.WarnOnce("building-shadow", $"Building shadows: the game's own shader stays, so a new building's shadow comes at once: {ex.Message}");
        }
    }

    private static void CreateFinalizer()
    {
        _building = false;
        var device = Program.GetRenderer()!.Device;
        if (!_vertex.IsNull()) device.DestroyShaderModule(_vertex, null);
        if (!_fragment.IsNull()) device.DestroyShaderModule(_fragment, null);
        (_vertex, _fragment) = (default, default);
        NativeMemory.Free(_stages);
        _stages = null;
    }
}
