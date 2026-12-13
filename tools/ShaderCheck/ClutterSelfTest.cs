using System.Reflection;
using System.Runtime.CompilerServices;
using EarthStream.Core;
using EarthStream.Core.Clutter;
using EarthStream.Shader;

namespace EarthStream.ShaderCheck;

/// <summary>
/// Offline gate for the clutter mask (research 05 §7): anchors in the real Core placement shaders, every variant the
/// game compiles through its own shaderc, the hook targets and the EcotypeData layout by reflection on KSA.dll, and
/// the float32 addressing of the real baked masks.
/// </summary>
internal static class ClutterSelfTest
{
    // GroundClutterCommon.glsl struct EcotypeData under std140: PlacementParams (16 vec4 scales, 4 scalar rows,
    // biome row, 6 exclusion vec4) = 432, TextureHandles 16, then 4 scalars: 464.
    private const int Std140EcotypeData = 464;
    private const int Std140PlacementParams = 432;

    public static void Run(Options options, Action<bool, string> check)
    {
        Console.WriteLine("  clutter:");
        string libraryPath = Path.Combine(options.ModDir, ClutterPatch.LibraryRelativePath);
        if (!File.Exists(libraryPath))
        {
            check(false, $"clutter library {libraryPath} exists");
            return;
        }
        string library = File.ReadAllText(libraryPath);
        string core = Path.Combine(options.KsaDir, "Content", "Core");
        Splices(core, library, check);
        HookTargets(options, check);
        MaskAddressing(options, check);
    }

    private static void Splices(string core, string library, Action<bool, string> check)
    {
        foreach ((string rel, string[][] variants) in new[]
                 {
                     // BuildFrameResources: Generate with SNAP_TO_MESH and without, GenerateCollision without.
                     (ClutterPatch.GenerateCorePath, new[] { Array.Empty<string>(), new[] { "SNAP_TO_MESH" } }),
                     (ClutterPatch.CollisionCorePath, new[] { Array.Empty<string>() }),
                 })
        {
            string path = Path.GetFullPath(Path.Combine(core, rel));
            string stock = File.ReadAllText(path);
            SpliceResult splice = ClutterPatch.Build(stock, library);
            check(splice.Ok, $"{Path.GetFileName(path)}: both clutter anchors found exactly once"
                             + (splice.Ok ? "" : ": " + string.Join("; ", splice.Errors)));
            if (!splice.Ok)
                continue;
            int kill = splice.Source!.IndexOf("EsClutterKeep(ecotypeInfo", StringComparison.Ordinal);
            int biome = splice.Source.IndexOf("vec4 biomeIDs = textureLod", StringComparison.Ordinal);
            int exclusion = splice.Source.IndexOf("exclusionZone.w > 0.0", StringComparison.Ordinal);
            check(kill > exclusion && exclusion > 0 && kill < biome,
                $"{Path.GetFileName(path)}: kill test sits after the launch-pad exclusions and before the biome sampling");

            foreach (string[] macros in variants)
            {
                foreach (bool rq in new[] { false, true })
                {
                    string label = $"{Path.GetFileName(path)}{(macros.Length > 0 ? " +" + string.Join("+", macros) : "")} rayQueries={(rq ? "on" : "off")}";
                    ShaderCompileResult stockResult = GameShaderCompiler.CompileCompute(stock, path, rq, macros);
                    ShaderCompileResult ours = GameShaderCompiler.CompileCompute(splice.Source, path, rq, macros);
                    check(stockResult.Ok, $"stock {label} compiles in the harness ({stockResult.Status})");
                    check(ours.Ok, $"spliced {label} compiles ({ours.Status}, {ours.SpirvBytes} bytes SPIR-V vs {stockResult.SpirvBytes} stock)"
                                   + (ours.Ok ? "" : "\n" + ours.Messages));
                }
            }
        }
    }

    private static void HookTargets(Options options, Action<bool, string> check)
    {
        const BindingFlags Declared = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Assembly ksa = Assembly.LoadFrom(Path.Combine(options.KsaDir, "KSA.dll"));
        Type? wrapper = ksa.GetType("KSA.Rendering.ComputePipelineWrapper");
        Type? placement = ksa.GetType("KSA.GroundClutterPlacementData");
        Type? resources = ksa.GetType("KSA.GroundClutterGpuResources");
        Type? renderer = ksa.GetType("KSA.GroundClutterRenderer");
        Type? renderData = ksa.GetType("KSA.ClutterEcotypeRenderData");
        Type? physical = ksa.GetType("KSA.ClutterEcotypePhysicalData");
        check(wrapper != null && placement != null && resources != null && renderer != null && renderData != null && physical != null,
            "KSA.dll has ComputePipelineWrapper, GroundClutterPlacementData, GroundClutterGpuResources, GroundClutterRenderer, ClutterEcotypeRender/PhysicalData");
        if (wrapper == null || placement == null || resources == null || renderer == null || renderData == null || physical == null)
            return;

        MethodInfo? build = wrapper.GetMethod("BuildPipeline", Declared);
        string sig = build == null ? "missing" : string.Join(", ", build.GetParameters().Select(p => Nice(p.ParameterType)));
        check(sig == "VkPipelineLayout, ShaderReference, Renderer, VkSpecializationInfo?, CompileOptions?" && build!.ReturnType.Name == "VkPipeline",
            $"ComputePipelineWrapper.BuildPipeline({sig})");

        string Sig(Type t, string name) =>
            t.GetMethod(name, Declared) is MethodInfo m ? $"{Nice(m.ReturnType)} {name}({string.Join(", ", m.GetParameters().Select(p => Nice(p.ParameterType)))})" : name + " missing";
        string br = Sig(placement, "BuildResources");
        check(br == "Void BuildResources(StagingPool, CommandBuffer)", $"GroundClutterPlacementData: {br}");
        string be = Sig(placement, "BuildEcotypeData");
        check(be == "EcotypeData BuildEcotypeData()", $"GroundClutterPlacementData: {be}");
        check(Sig(placement, "Dispose") == "Void Dispose()", "GroundClutterPlacementData: Void Dispose()");
        check(placement.GetProperty("CelestialId") != null && placement.GetProperty("EcotypeId") != null,
            "GroundClutterPlacementData exposes CelestialId and EcotypeId");
        check(Sig(renderer, "BuildFrameResources") == "Void BuildFrameResources()", $"GroundClutterRenderer: {Sig(renderer, "BuildFrameResources")}");
        foreach (string field in new[] { "PlanetPlacementData", "PlanetEcotypeRenderData", "PlanetPhysicalData" })
            check(renderer.GetField(field) != null, $"GroundClutterRenderer.{field} is a public field");
        check(Sig(renderData, "PopulateEcotypeDataBuffer") == "Void PopulateEcotypeDataBuffer(StagingPool, CommandBuffer)"
              && Sig(physical, "PopulateEcotypeDataBuffer") == "Void PopulateEcotypeDataBuffer(StagingPool, CommandBuffer)",
            "render and physical data: PopulateEcotypeDataBuffer(StagingPool, CommandBuffer)");
        check(Sig(renderData, "RequestRegeneration") == "Void RequestRegeneration()" && Sig(physical, "InvalidateGeneratedClutter") == "Void InvalidateGeneratedClutter()",
            "RequestRegeneration() and InvalidateGeneratedClutter() exist");

        Type? ecotype = resources.GetNestedType("EcotypeData");
        Type? handles = resources.GetNestedType("TextureHandles");
        Type? placementParams = resources.GetNestedType("PlacementParams");
        check(handles?.GetField("Padding1")?.FieldType == typeof(uint) && handles.GetField("Padding2")?.FieldType == typeof(uint),
            "EcotypeData.TextureHandles has uint Padding1 and Padding2");
        if (ecotype != null && placementParams != null)
        {
            int size = SizeOf(ecotype), pp = SizeOf(placementParams);
            check(size == Std140EcotypeData && pp == Std140PlacementParams,
                $"EcotypeData is {size} bytes (std140 GLSL {Std140EcotypeData}), PlacementParams {pp} ({Std140PlacementParams}): padding lands on textureHandles.padding1/2");
        }
        else
        {
            check(false, "EcotypeData and PlacementParams types found");
        }
    }

    private static int SizeOf(Type t) =>
        (int)typeof(Unsafe).GetMethod(nameof(Unsafe.SizeOf))!.MakeGenericMethod(t).Invoke(null, null)!;

    private static string Nice(Type t) =>
        Nullable.GetUnderlyingType(t) is Type inner ? inner.Name + "?" : t.Name;

    /// <summary>
    /// For each baked mask: float32 addressing (the shader's DirectionToCubemap and texel maths) against double
    /// precision on 10k random directions inside the mask. The shader only needs this to be well under a texel.
    /// </summary>
    private static void MaskAddressing(Options options, Action<bool, string> check)
    {
        if (!Directory.Exists(options.PyramidDir))
        {
            Console.WriteLine($"  skip  mask addressing: no pyramid at {options.PyramidDir}");
            return;
        }
        int masks = 0;
        foreach (string file in Directory.EnumerateFiles(options.PyramidDir, "*" + ClutterMask.Extension, SearchOption.AllDirectories))
        {
            ClutterMask m;
            try
            {
                m = ClutterMask.Read(file);
            }
            catch (Exception ex)
            {
                check(false, $"{file} reads: {ex.Message}");
                continue;
            }
            masks++;
            var rng = new Random(17);
            double n = 240.0 * Math.Pow(2, m.Level);
            double worst = 0;
            int wrongFace = 0;
            for (int i = 0; i < 10_000; i++)
            {
                double u = (m.X0 + rng.NextDouble() * m.Width) / n, v = (m.Y0 + rng.NextDouble() * m.Height) / n;
                Vec3d d = CubeMap.FaceUvToDirection(m.Face, u, v);
                int face = ClutterReplay.DirectionToCubemap((float)d.X, (float)d.Y, (float)d.Z, out float fu, out float fv);
                if (face != m.Face) { wrongFace++; continue; }
                float scale = ClutterReplay.Payload * MathF.Pow(2f, m.Level);
                double tx = fu * scale - m.X0 - 0.5f, ty = fv * scale - m.Y0 - 0.5f;
                double ex = u * n - m.X0 - 0.5, ey = v * n - m.Y0 - 0.5;
                worst = Math.Max(worst, Math.Max(Math.Abs(tx - ex), Math.Abs(ty - ey)));
            }
            check(wrongFace == 0 && worst < 0.5,
                $"{Path.GetFileName(Path.GetDirectoryName(file))}/{Path.GetFileName(file)} (L{m.Level} {m.Width}x{m.Height}): fp32 addressing worst {worst:F3} texel, {wrongFace} wrong faces");
        }
        if (masks == 0)
            Console.WriteLine($"  skip  mask addressing: no {ClutterMask.Extension} files under {options.PyramidDir}");

        // OLM-A must be inside the Starbase masks with real coverage.
        Vec3d olm = CubeMap.LatLonToDirection(25.9967, -97.1544);
        foreach (string file in Directory.Exists(options.PyramidDir)
                     ? Directory.EnumerateFiles(options.PyramidDir, "clutter_L14" + ClutterMask.Extension, SearchOption.AllDirectories)
                     : [])
        {
            ClutterMask m = ClutterMask.Read(file);
            var region = new ClutterRegion(m.Face, m.Level, m.X0, m.Y0, m.Width, m.Height, 0, 0, "t");
            float keepAll = ClutterReplay.Keep([region], [m], (float)olm.X, (float)olm.Y, (float)olm.Z, new ClutterPolicy(0f, 1f, 0f, true));
            check(keepAll < 0.5f, $"{Path.GetFileName(Path.GetDirectoryName(file))}: OLM-A is covered (keep with cap 0 = {keepAll:F2})");
        }
    }
}
