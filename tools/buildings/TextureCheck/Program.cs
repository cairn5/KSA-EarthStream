using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;

namespace EarthStream.TextureCheck;

/// <summary>
/// Offline gate for the building materials: every texture in materials.json must load through the game's texture
/// code with the expected size, format and mip count, the KTX2 and PNG copies must hold the same level 0, and the
/// members BuildingMaterials uses must exist. Exit code 0 only if every check passed.
/// </summary>
internal static class Program
{
    private static string _ksaDir = "";
    private static int _failures;

    private static int Main(string[] args)
    {
        _ksaDir = typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "KsaDir")?.Value ?? @"C:\Program Files\Ahwoo\Games\Kitten Space Agency";
        string set = args.Length > 0 ? args[0] : @"D:\KSAData\buildings\starbase_merged2";
        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            string path = Path.Combine(_ksaDir, name.Name + ".dll");
            return File.Exists(path) ? ctx.LoadFromAssemblyPath(path) : null;
        };
        Run(set);
        Console.WriteLine(_failures == 0 ? "TextureCheck: all checks passed." : $"TextureCheck: {_failures} check(s) FAILED.");
        return _failures == 0 ? 0 : 1;
    }

    private static void Check(bool ok, string what)
    {
        Console.WriteLine($"  {(ok ? "ok  " : "FAIL")}  {what}");
        if (!ok)
            _failures++;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run(string set)
    {
        Members();
        string materials = Path.Combine(set, "materials", "materials.json");
        if (!File.Exists(materials))
        {
            Console.WriteLine($"  skip  no {materials}");
            return;
        }
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(materials));
        JsonElement textures = doc.RootElement.GetProperty("textures");
        string dir = Path.GetDirectoryName(materials)!;
        using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(set, "manifest.json")));
        Check(manifest.RootElement.TryGetProperty("materials", out JsonElement m)
              && m.GetProperty("built").GetString() == doc.RootElement.GetProperty("built").GetString(),
            "manifest.json materials.built matches materials.json built");
        foreach (JsonProperty plane in textures.EnumerateObject())
        {
            int w = plane.Value.GetProperty("width").GetInt32(), h = plane.Value.GetProperty("height").GetInt32();
            int levels = plane.Value.GetProperty("levels").GetInt32();
            byte[]? ktxLevel0 = null, pngLevel0 = null;
            foreach (string kind in new[] { "ktx2", "png" })
            {
                if (!plane.Value.TryGetProperty(kind, out JsonElement f))
                    continue;
                string path = Path.Combine(dir, f.GetString()!);
                try
                {
                    using var asset = new RenderCore.TextureAsset(path, RenderCore.TextureAsset.LoadOptions(
                        Brutal.VulkanApi.VkFormat.R8G8B8A8UNorm, Brutal.KtxApi.KtxTranscodeFmt.Rgba32));
                    var tex = asset.Texture;
                    int tw = Brutal.TextureApi.DerivedTexturePropertiesExtensions.get_Width(tex);
                    int th = Brutal.TextureApi.DerivedTexturePropertiesExtensions.get_Height(tex);
                    Check(tw == w && th == h, $"{plane.Name} {kind}: {tw}x{th} (want {w}x{h})");
                    Check(asset.SampleFormat == Brutal.VulkanApi.VkFormat.R8G8B8A8UNorm, $"{plane.Name} {kind}: format {asset.SampleFormat}");
                    if (kind == "ktx2")
                        Check(tex.LevelCount == levels, $"{plane.Name} {kind}: {tex.LevelCount} levels (want {levels})");
                    Check(!tex.IsCubemap && tex.FaceCount == 1, $"{plane.Name} {kind}: one 2D face");
                    byte[] level0 = asset.FaceData(0).ToArray();
                    Check(level0.Length == w * h * 4, $"{plane.Name} {kind}: level 0 holds {level0.Length} bytes");
                    if (kind == "ktx2")
                        ktxLevel0 = level0;
                    else
                        pngLevel0 = level0;
                }
                catch (Exception ex)
                {
                    Check(false, $"{plane.Name} {kind}: {ex.GetType().Name}: {ex.Message}");
                }
            }
            if (ktxLevel0 != null && pngLevel0 != null)
                Check(ktxLevel0.AsSpan().SequenceEqual(pngLevel0), $"{plane.Name}: KTX2 and PNG level 0 are identical");
            // As BuildingMaterials does it in the game (Load registers a binder; nothing binds offline).
            string first = Path.Combine(dir, (plane.Value.TryGetProperty("ktx2", out JsonElement k) ? k : plane.Value.GetProperty("png")).GetString()!);
            try
            {
                var t = new KSA.TextureReference { Id = "TextureCheck_" + plane.Name, LocalPath = Path.GetFullPath(first), Category = KSA.TextureCategory.Default };
                MethodInfo setter = typeof(KSA.SerializedId).GetProperty(nameof(KSA.SerializedId.Mod))!.GetSetMethod(true)!;
                setter.Invoke(t, [KSA.Mod.Empty]);
                t.Load();
                Check(t.IsLoaded() && t.Width == w && t.Height == h && !t.IsBound,
                    $"{plane.Name}: TextureReference.Load() through Mod.Empty + absolute path: {t.Width}x{t.Height}, loaded {t.IsLoaded()}");
            }
            catch (Exception ex)
            {
                Check(false, $"{plane.Name}: TextureReference.Load(): {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private static void Members()
    {
        Type tr = typeof(KSA.TextureReference);
        Check(typeof(KSA.SerializedId).GetProperty("Mod")?.GetSetMethod(true) != null, "SerializedId.Mod has a (non-public) setter");
        Check(typeof(KSA.Mod).GetField("Empty", BindingFlags.Public | BindingFlags.Static) != null, "Mod.Empty exists");
        Check(tr.GetMethod("Load", Type.EmptyTypes) != null, "TextureReference.Load() exists");
        Check(tr.GetProperty("IsBound") != null && tr.GetProperty("BindlessHandle") != null, "TextureReference.IsBound and BindlessHandle exist");
        Type pm = typeof(KSA.PbrMaterialReference);
        Check(pm.GetField("DiffuseReference") != null && pm.GetField("NormalReference") != null && pm.GetField("PBRMap") != null,
            "PbrMaterialReference.DiffuseReference, NormalReference, PBRMap exist");
        Check(typeof(KSA.GameSettings).GetMethod("GetMaxTextureSize", [typeof(KSA.TextureCategory)]) != null,
            "GameSettings.GetMaxTextureSize(TextureCategory) exists (Default category: no cap)");
    }
}
