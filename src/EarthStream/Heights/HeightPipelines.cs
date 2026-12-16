using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using Brutal.ShaderCApi;
using Brutal.VulkanApi;
using Core;
using EarthStream.Shader;
using HarmonyLib;
using KSA;
using KSA.Rendering;
using RenderCore;
using RenderCore.Shaders;

namespace EarthStream.Heights;

/// <summary>
/// G4 (research 09 §1.5): splices the heights library into the MODIFIER_DECAL builds of Core's
/// ProceduralModifiers.comp. The prefix cannot read the macros in the caller's compile options, so it compiles a
/// five-line probe with them first: only a Decal variant fails it. Every other modifier type is built by the stock
/// method from the stock text.
/// </summary>
/// <remarks>
/// A variant that cannot be spliced is built stock. Before arming that is recorded and, if the variant is one the
/// mesh, the clutter or the terrain baker draws from, the heights never arm. After arming (a renderer rebuild) it
/// cannot disarm, so it is logged as an error and that one consumer shows stock ground.
/// </remarks>
internal static class HeightPipelines
{
    public const string Terrain = "terrain", Clutter = "clutter", ClutterCollisions = "clutter collisions",
        Baker = "baker", BakerSparse = "baker sparse", Map = "map", Unknown = "unknown";

    /// <summary>The six Decal variants of research 09 §1.1, in display order.</summary>
    public static readonly string[] Variants = [Terrain, Clutter, ClutterCollisions, Baker, BakerSparse, Map];

    private const string CoreModId = "Core";
    private static readonly byte[] ProbeName = NativeText.Utf8Z("EarthStreamHeightProbe.comp");
    private static readonly byte[] EntryPoint = "main\0"u8.ToArray();
    private static readonly ConcurrentDictionary<string, bool> Results = new();
    private static string _library = "";

    /// <summary>Decal builds whose variant the probes could not name (spliced anyway: the inserted text is guarded).</summary>
    public static int UnknownVariants => Results.TryGetValue(Unknown, out _) ? 1 : 0;

    public static MethodInfo? Target() =>
        AccessTools.DeclaredMethod(typeof(ComputePipelineWrapper), nameof(ComputePipelineWrapper.BuildPipeline),
            [typeof(VkPipelineLayout), typeof(ShaderReference), typeof(global::Core.Renderer), typeof(VkSpecializationInfo?), typeof(CompileOptions?)]);

    public static void Install(Harmony harmony, MethodInfo target, string library)
    {
        _library = library;
        harmony.Patch(target, prefix: new HarmonyMethod(typeof(HeightPipelines), nameof(BuildPipelinePrefix)));
    }

    /// <summary>True: spliced. False: tried and built stock. Null: never built.</summary>
    public static bool? Result(string variant) => Results.TryGetValue(variant, out bool ok) ? ok : null;

    /// <summary>
    /// The variants that must be spliced before arming: the mesh's, and with ground clutter on the two clutter and
    /// the two baker ones as well, because the baker's heights feed the clutter's terrain data (KSAsource 259735-259811)
    /// and must not stay stock while the mesh is real. MAP is built lazily by the map exporter and never required.
    /// </summary>
    public static IEnumerable<string> RequiredVariants() =>
        GameSettings.GenerateGroundClutter() ? [Terrain, Clutter, ClutterCollisions, Baker, BakerSparse] : [Terrain];

    public static string Summary() =>
        string.Join(", ", Variants.Append(Unknown).Where(v => Results.ContainsKey(v)).Select(v => $"{v} {(Results[v] ? "ok" : "STOCK")}"));

    private static unsafe bool BuildPipelinePrefix(VkPipelineLayout pipelineLayout, ShaderReference shaderReference, global::Core.Renderer renderer,
        VkSpecializationInfo? specializationInfo, CompileOptions? compileOptions, ref VkPipeline __result)
    {
        string? variant = null;
        try
        {
            if (shaderReference?.Id != HeightPatch.ShaderId || !HeightRuntime.SpliceWanted)
                return true;
            // Without options no MODIFIER_ macro can be defined, so it is not one of the six.
            if (!compileOptions.HasValue)
                return true;

            bool? decal = Probe(renderer, compileOptions, HeightPatch.DecalMacro);
            if (decal == false)
                return true;
            variant = decal == true ? NameVariant(renderer, compileOptions) : Unknown;

            if (shaderReference.Mod?.Id != CoreModId)
                return Stock(variant, $"{HeightPatch.ShaderId} is supplied by mod '{shaderReference.Mod?.Id}', not {CoreModId}");
            string path = Path.GetFullPath(shaderReference.ModPath);
            SpliceResult splice = HeightPatch.Build(File.ReadAllText(path), _library);
            if (!splice.Ok)
                return Stock(variant, $"{path} did not splice:\n  " + string.Join("\n  ", splice.Errors));

            VkShaderModule module;
            try
            {
                // The debug name doubles as the path shaderc resolves the shader's own #include lines against.
                module = ShaderModuleUtils.FromString(renderer.Device, Encoding.UTF8.GetBytes(splice.Source!), VkShaderStageFlags.ComputeBit,
                    compileOptions, NativeText.Utf8Z(path));
            }
            catch (ShaderException ex)
            {
                return Stock(variant, $"the spliced {path} did not compile (run tools/ShaderCheck to reproduce):\n{ex.Message}");
            }

            VkPipeline pipeline;
            try
            {
                pipeline = CreatePipeline(renderer, pipelineLayout, module, specializationInfo);
            }
            finally
            {
                // A pipeline does not need its module once created.
                renderer.Device.DestroyShaderModule(module, null);
            }
            if (pipeline.IsNull())
                return Stock(variant, "the spliced shader gave a null pipeline");

            __result = pipeline;
            Results[variant] = true;
            return false;
        }
        catch (Exception ex)
        {
            return Stock(variant ?? Unknown, ex.ToString());
        }
    }

    /// <summary>Records the failure and lets the stock method build this pipeline.</summary>
    private static bool Stock(string variant, string why)
    {
        Results[variant] = false;
        string message = $"Heights: the {variant} Decal pipeline is built stock: {why}";
        if (HeightRuntime.Armed)
            Log.Error(message + "\nThe heights stay armed; this consumer shows stock ground until the game is restarted.");
        else
            Log.Warning(message);
        return true;
    }

    /// <summary>
    /// True: <paramref name="macro"/> is defined by <paramref name="options"/> (the probe's #error fired). False: it
    /// is not. Null: something else went wrong.
    /// </summary>
    private static bool? Probe(global::Core.Renderer renderer, CompileOptions? options, string macro)
    {
        try
        {
            // ShaderModuleUtils.FromString throws ShaderCompilationException, a ShaderException, before it touches
            // the device (checked offline by ShaderCheck).
            VkShaderModule module = ShaderModuleUtils.FromString(renderer.Device, Encoding.UTF8.GetBytes(HeightPatch.ProbeSource(macro)),
                VkShaderStageFlags.ComputeBit, options, ProbeName);
            renderer.Device.DestroyShaderModule(module, null);
            return false;
        }
        catch (ShaderException)
        {
            return true;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string NameVariant(global::Core.Renderer renderer, CompileOptions? options)
    {
        bool Defined(string macro) => Probe(renderer, options, macro) == true;
        // HeightPatch.VariantMacros: TERRAIN, GROUND_CLUTTER, GROUND_CLUTTER_COLLISIONS, PLANET_HEIGHT_BAKER, SPARSE_TEXTURES_SET, MAP.
        // The collision build also defines SPARSE_TEXTURES_SET, so the family is decided first.
        string[] m = HeightPatch.VariantMacros;
        if (Defined(m[0])) return Terrain;
        if (Defined(m[1])) return Defined(m[2]) ? ClutterCollisions : Clutter;
        if (Defined(m[3])) return Defined(m[4]) ? BakerSparse : Baker;
        if (Defined(m[5])) return Map;
        return Unknown;
    }

    private static unsafe VkPipeline CreatePipeline(global::Core.Renderer renderer, VkPipelineLayout layout, VkShaderModule module, VkSpecializationInfo? specialization)
    {
        fixed (byte* entry = EntryPoint)
        {
            VkSpecializationInfo spec = specialization.GetValueOrDefault();
            var stage = new VkPipelineShaderStageCreateInfo
            {
                Module = module,
                Stage = VkShaderStageFlags.ComputeBit,
                Name = entry,
                SpecializationInfo = specialization.HasValue ? &spec : null,
            };
            var info = new VkComputePipelineCreateInfo { Layout = layout, Stage = stage };
            var pipelines = new VkPipeline[1];
            renderer.Device.CreateComputePipelines(PipelineCaches.Shared, new ReadOnlySpan<VkComputePipelineCreateInfo>(in info), null, pipelines);
            return pipelines[0];
        }
    }
}
