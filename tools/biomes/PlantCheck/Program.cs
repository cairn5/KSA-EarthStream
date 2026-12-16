using System.Runtime.CompilerServices;
using System.Xml.Serialization;
using Brutal.VulkanApi;
using EarthStream.ShaderCheck;
using KSA;
using RenderCore;
using Brutal.GltfApi;
using RenderCore.Gltf;

namespace EarthStream.PlantCheck;

internal static class Program
{
    private static int _bad;

    private static int Main()
    {
        GameAssemblies.Install(GameAssemblies.BuildDefault("KsaDir")!);
        return Run(GameAssemblies.BuildDefault("ModFolder")!);
    }

    private static void Check(bool ok, string what)
    {
        if (ok) return;
        _bad++;
        Console.WriteLine("BAD  " + what);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(string mod)
    {
        // The XML, through the game's own types: an element it does not know is an error here.
        var serializer = new XmlSerializer(typeof(AssetBundle));
        serializer.UnknownElement += (_, e) => Check(false, $"unknown element <{e.Element.Name}> at line {e.LineNumber}");
        serializer.UnknownAttribute += (_, e) => Check(false, $"unknown attribute {e.Attr.Name} at line {e.LineNumber}");
        AssetBundle bundle;
        using (FileStream xml = File.OpenRead(Path.Combine(mod, "BiomePlantsAssets.xml")))
            bundle = (AssetBundle)serializer.Deserialize(xml)!;
        var textures = bundle.Assets.OfType<TextureReference>().ToDictionary(t => t.Id);
        var materials = bundle.Assets.OfType<GroundClutterMaterialReference>().ToDictionary(m => m.Id);
        var objects = bundle.Assets.OfType<ClutterObjectTemplate>().ToList();
        MeshAtlasFileReference atlas = bundle.Assets.OfType<MeshAtlasFileReference>().Single();

        foreach (TextureReference t in textures.Values)
        {
            var asset = new TextureAsset(Path.Combine(mod, t.LocalPath), TextureAsset.LoadOptions(VkFormat.R8G8B8A8UNorm, Brutal.KtxApi.KtxTranscodeFmt.Rgba32));
            Console.WriteLine($"texture {t.Id}: {asset.Texture.Format}, {asset.Texture.LevelCount} levels");
        }
        foreach (GroundClutterMaterialReference m in materials.Values)
            foreach (string? r in new[] { m.DiffuseReference?.Ref, m.NormalReference?.Ref, m.PBRMap?.Ref, m.OpacityMap?.Ref, m.ThicknessMap?.Ref })
                Check(r != null && textures.ContainsKey(r), $"{m.Id}: texture {r} is not defined");

        // The meshes, read as the game reads a clutter atlas.
        var meshes = new Dictionary<string, MeshReference>();
        using (var loader = new GltfLoader(Path.Combine(mod, atlas.LocalPath)))
            for (int i = 0; i < loader.GltfJson.Meshes.Length; i++)
            {
                var mesh = new MeshReference { Id = loader.GltfJson.Meshes[i].Name!, Simple = false, Interleaved = true };
                mesh.Load(loader, i, createDeviceMesh: false);
                Check(meshes.TryAdd(mesh.Id, mesh), $"mesh name {mesh.Id} twice");
            }

        foreach (ClutterObjectTemplate o in objects)
        {
            Check(o.Atlas?.Ref == atlas.Id, $"{o.Id}: atlas {o.Atlas?.Ref}");
            Check(o.Lods.Count == 5, $"{o.Id}: {o.Lods.Count} levels, the game wants 5");
            for (int k = 0; k < o.Lods.Count; k++)
            {
                GroundClutterLodReference lod = o.Lods[k];
                Check(k == 0 || lod.MinScreenSizePixels < o.Lods[k - 1].MinScreenSizePixels, $"{o.Id}: screen sizes must fall");
                var used = new SortedSet<int>();
                foreach (var r in lod.MeshRefs)
                    if (meshes.TryGetValue(r.Ref, out MeshReference? mesh)) used.UnionWith(mesh.PrimitiveMaterialIds);
                    else Check(false, $"{o.Id}: mesh {r.Ref} is not in the atlas");
                Check(used.Count == lod.MaterialRefs.Count, $"{o.Id} level {k}: {used.Count} mesh materials, {lod.MaterialRefs.Count} listed");
                foreach (var r in lod.MaterialRefs) Check(materials.ContainsKey(r.Ref), $"{o.Id}: material {r.Ref}");
            }
        }
        double radius = meshes.Values.Max(m => m.BoundingSphereRadius);
        Console.WriteLine($"{objects.Count} plants, {meshes.Count} meshes, {materials.Count} materials, {objects.Count(o => o.Colliders.Count > 0)} with a trunk to hit, widest reach {radius:0.0} m");
        Console.WriteLine(_bad == 0 ? "PASS" : $"FAIL ({_bad})");
        return _bad == 0 ? 0 : 1;
    }
}
