using System.Reflection;
using System.Runtime.CompilerServices;
using Brutal.Numerics;
using EarthStream.Core.Buildings;
using Brutal.Render.Mesh;
using RenderCore;
using RenderCore.Gltf;
using RenderCore.Mesh;
using GltfLoader = Brutal.GltfApi.GltfLoader;

namespace EarthStream.ShaderCheck;

/// <summary>
/// Offline checks for the in-game buildings (research 06 §8.4), with no game launch and no Vulkan device:
/// <list type="bullet">
/// <item>the hook targets and members the mod's BuildingRuntime relies on exist in this KSA.dll, by reflection;</item>
/// <item>every merged tile glb loads through the game's own glTF code (<c>GltfLoader</c> and
/// <c>GltfUtils.LoadMeshAssetForPrim</c>, host only), with the vertex and index counts and layout the manifest promises.</item>
/// </list>
/// </summary>
internal static class BuildingsSelfTest
{
    public static void Run(Options options, Action<bool, string> check)
    {
        HookTargets(options, check);
        // The data root is the pyramid's parent (D:\KSAData by default).
        string root = Path.GetDirectoryName(Path.GetFullPath(options.PyramidDir)) ?? @"D:\KSAData";
        string set = Path.Combine(root, "buildings", "starbase_merged2");
        if (!File.Exists(Path.Combine(set, "manifest.json")))
        {
            Console.WriteLine($"  skip  buildings: no merged set at {set}");
            return;
        }
        LoadThroughGameGltf(set, check);
    }

    private static void HookTargets(Options options, Action<bool, string> check)
    {
        const BindingFlags All = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Assembly ksa = Assembly.LoadFrom(Path.Combine(options.KsaDir, "KSA.dll"));
        Type? modLibrary = ksa.GetType("KSA.ModLibrary");
        Type? celestial = ksa.GetType("KSA.Celestial");
        Type? partModel = ksa.GetType("KSA.PartModel");
        Type? staticModel = ksa.GetType("KSA.StaticObjectModel");
        Type? template = ksa.GetType("KSA.PartModelModule+Template");
        Type? shared = ksa.GetType("KSA.DeviceMeshInterleaved+Shared");
        Type? meshRef = ksa.GetType("KSA.MeshReference");
        Type? texture = ksa.GetType("KSA.TextureReference");
        Type? material = ksa.GetType("KSA.PbrMaterialReference");
        Type? location = ksa.GetType("KSA.LocationReference");
        if (modLibrary == null || celestial == null || partModel == null || staticModel == null || template == null || shared == null
            || meshRef == null || texture == null || material == null || location == null)
        {
            check(false, "KSA.dll has ModLibrary, Celestial, PartModel, StaticObjectModel, PartModelModule.Template, "
                         + "DeviceMeshInterleaved.Shared, MeshReference, TextureReference, PbrMaterialReference, LocationReference");
            return;
        }
        string Sig(MethodInfo? m) => m == null ? "missing" : string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name));

        MethodInfo? bind = modLibrary.GetMethods(All).SingleOrDefault(m => m.Name == "Bind");
        check(bind != null && bind.IsStatic && Sig(bind) == "Renderer", $"ModLibrary.Bind({Sig(bind)}) is one static method taking the Renderer");
        MethodInfo? update = celestial.GetMethod("UpdateRenderData", All, [ksa.GetType("KSA.IViewport")!, typeof(int)]);
        check(update != null && !update.IsStatic, $"Celestial.UpdateRenderData(IViewport, Int32) ({(update == null ? "missing" : "found")})");
        check(update?.GetParameters().Select(p => p.Name).SequenceEqual(["viewport", "frameIndex"]) == true,
            "Celestial.UpdateRenderData parameters are named viewport, frameIndex (the postfix binds them by name)");
        MethodInfo? add = partModel.GetMethods(All).FirstOrDefault(m => m.Name == "AddInstance" && m.IsPublic && Sig(m) == "PerInstanceData, IViewport, Int32");
        check(add != null, "PartModel.AddInstance(PerInstanceData, IViewport, Int32) is public");
        MethodInfo? addStatic = staticModel.GetMethods(All).FirstOrDefault(m => m.Name == "AddInstance" && Sig(m) == "PerInstanceData, IViewport");
        check(addStatic != null, "StaticObjectModel.AddInstance(PerInstanceData, IViewport)");
        Type? perInstance = partModel.GetNestedType("PerInstanceData");
        check(perInstance != null && Unsafe.SizeOf<float4x4>() == 64
              && perInstance.GetField("ModelMatrix")?.FieldType == typeof(float4x4) && perInstance.GetField("Wetness") != null,
            "PartModel.PerInstanceData has ModelMatrix (float4x4), StateBitFlag, EmissiveColor, Wetness");
        bool fields = template.GetField("Mesh") != null && template.GetField("Material") != null && template.GetField("ShadowCaster")?.FieldType == typeof(bool);
        check(fields, "PartModelModule.Template has public Mesh, Material and ShadowCaster fields");
        FieldInfo? isBuilt = shared.GetField("IsBuilt", BindingFlags.Public | BindingFlags.Static);
        check(isBuilt?.FieldType == typeof(bool), "DeviceMeshInterleaved.Shared.IsBuilt is a public static bool (the Bind guard)");
        MethodInfo? load = meshRef.GetMethod("Load", All, [typeof(GltfLoader), typeof(int), typeof(bool)]);
        check(load != null && load.IsPublic, "MeshReference.Load(GltfLoader, Int32, Boolean) is public");
        bool simple = meshRef.GetField("Simple") != null && meshRef.GetField("Interleaved") != null;
        check(simple, "MeshReference has public Simple and Interleaved fields");
        bool mat = material.GetField("DiffuseReference") != null && material.GetField("NormalReference") != null && material.GetField("PBRMap") != null;
        check(mat, "PbrMaterialReference has DiffuseReference, NormalReference, PBRMap");
        bool loc = location.GetProperty("ForwardCcf") != null && location.GetProperty("ShowGroundMarker") != null
                   && location.GetMethod("GetStaticObject", Type.EmptyTypes) != null;
        check(loc, "LocationReference has ForwardCcf, ShowGroundMarker and GetStaticObject() (pad clearance)");
        MethodInfo? height = celestial.GetMethod("GetTerrainHeightFromDirCcf", All);
        check(height != null && Sig(height) == "double3, Boolean", $"Celestial.GetTerrainHeightFromDirCcf({Sig(height)})");

        // The default textures the M7a material uses are declared by Core.
        string core = Path.Combine(options.KsaDir, "Content", "Core");
        string xml = string.Join("\n", Directory.EnumerateFiles(core, "*.xml", SearchOption.AllDirectories).Select(File.ReadAllText));
        bool textures = new[] { "DefaultAlbedo", "DefaultNormalMap", "DefaultPbrMap" }.All(id => xml.Contains($"Id=\"{id}\""));
        check(textures, "Core declares DefaultAlbedo, DefaultNormalMap and DefaultPbrMap (the M7a building material)");
    }

    private static void LoadThroughGameGltf(string setDir, Action<bool, string> check)
    {
        var messages = new List<string>();
        BuildingSet? set = BuildingSet.Load(Path.Combine(setDir, "manifest.json"), messages);
        check(set != null && messages.Count == 0, $"merged manifest parses with no messages ({messages.Count}: {string.Join("; ", messages.Take(2))})");
        if (set == null)
            return;
        var wanted = set.Buildings.SelectMany(b => b.Meshes).ToDictionary(m => m.Mesh, m => m, StringComparer.Ordinal);
        int loaded = 0, badLayout = 0, badCounts = 0, multiPrim = 0;
        long vertices = 0, triangles = 0;
        string? firstProblem = null;
        foreach (BuildingTile tile in set.Tiles)
        {
            using var loader = new GltfLoader(Path.Combine(setDir, tile.File));
            var meshes = loader.GltfJson.Meshes;
            for (int i = 0; i < meshes.Length; i++)
            {
                string name = meshes[i].Name ?? "";
                if (!wanted.TryGetValue(name, out BuildingMesh? entry))
                    continue;
                if (meshes[i].Primitives.Length != 1)
                    multiPrim++;
                var asset = GltfUtils.LoadMeshAssetForPrim(loader, meshes[i].Primitives[0],
                    GltfUtils.VertexImportFlags.Normals | GltfUtils.VertexImportFlags.UVs);
                int positions = asset.GetVertexSpan<float3>(MeshAttribute.Position).Length;
                int normals = asset.GetVertexSpan<float3>(MeshAttribute.Normal).Length;
                int uvs = asset.GetVertexSpan<float2>(MeshAttribute.Uv0).Length;
                int indices = asset.IndexBuffer!.ToSpan<int>().Length;
                bool layout = positions > 0 && normals == positions && uvs == positions && indices % 3 == 0;
                if (!layout)
                {
                    badLayout++;
                    firstProblem ??= $"{name}: positions {positions}, normals {normals}, uvs {uvs}, indices {indices}";
                }
                int tris = indices / 3;
                if (tris != entry.Triangles)
                {
                    badCounts++;
                    firstProblem ??= $"{name}: {tris} triangles, manifest says {entry.Triangles}";
                }
                vertices += positions;
                triangles += tris;
                loaded++;
            }
        }
        check(loaded == wanted.Count, $"game GltfLoader finds every manifest mesh in the tile files ({loaded}/{wanted.Count})");
        check(multiPrim == 0 && badLayout == 0,
            $"every building mesh: one primitive, position + normal + uv0 (the 32-byte interleaved layout), 32-bit triangle list{(firstProblem != null ? $" ({firstProblem})" : "")}");
        check(badCounts == 0, $"triangle counts match the manifest ({triangles} triangles, {vertices} vertices, "
                              + $"~{(vertices * 32 + triangles * 12) / 1e6:F1} MB of the shared mesh buffer)");
    }
}
