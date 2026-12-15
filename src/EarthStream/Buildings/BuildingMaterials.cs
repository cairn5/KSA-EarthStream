using System.Reflection;
using System.Text.Json;
using HarmonyLib;
using KSA;

namespace EarthStream.Buildings;

/// <summary>
/// M7b: the Starbase site atlas (research 06 §5.3) as the buildings' material, registered from code before
/// <c>ModLibrary.Bind</c>, with the plain M7a material as the fall-back.
/// </summary>
/// <remarks>
/// <para>How the game's own path is reused (KSAsource.cs): a <c>TextureReference</c> is a <c>FileReference</c> whose
/// <c>Load()</c> reads the file (<c>ReadAsset</c>: Brutal.TextureApi, KTX2 through libktx, PNG through stb) and then
/// registers itself with <c>ModLibrary.RegisterBinder</c>; <c>ModLibrary.Bind</c> later uploads every registered binder
/// and gives each texture its bindless handle. The file path is <c>Mod.GetPath(LocalPath)</c>, so an absolute
/// <c>LocalPath</c> with <c>Mod.Empty</c> (empty directory) points straight at the data under D:\KSAData; the
/// <c>Mod</c> setter is internal and is set by reflection. Nothing is added to the mod library, no XML is shipped and
/// no file is copied into the mod folder.</para>
/// <para>Fail-soft: a set without materials, a mismatched build, a missing or unreadable file, or a reflection miss
/// leaves the M7a material in place. A read failure happens in <c>Load()</c> before the binder is registered, so a
/// bad file never reaches <c>Bind</c>. If a texture is still not bound when the first building is drawn, the
/// material's three references are switched back to the default textures.</para>
/// </remarks>
internal static class BuildingMaterials
{
    public static string Status { get; private set; } = "default (M7a)";

    private static PbrMaterialReference? _material;
    private static TextureReference? _fallbackDiffuse, _fallbackNormal, _fallbackPbr;
    private static bool _verified;

    private static readonly string[] Planes = ["diffuse", "normal", "aoRoughMetal"];

    /// <summary>
    /// The site-atlas material for the set in <paramref name="setDir"/>, or null (the caller keeps
    /// <paramref name="fallback"/>). Called from the <c>ModLibrary.Bind</c> prefix.
    /// </summary>
    public static PbrMaterialReference? TryMake(string setDir, string materialId, PbrMaterialReference fallback)
    {
        _material = null;
        _verified = false;
        _fallbackDiffuse = fallback.DiffuseReference?.Value;
        _fallbackNormal = fallback.NormalReference?.Value;
        _fallbackPbr = fallback.PBRMap?.Value;
        try
        {
            if (!ReadDescription(setDir, out string? materialsPath, out JsonDocument? doc, out string why))
            {
                Status = "default (M7a): " + why;
                Log.Info($"Buildings: materials: {Status}.");
                return null;
            }
            using (doc)
            {
                JsonElement textures = doc!.RootElement.GetProperty("textures");
                string dir = Path.GetDirectoryName(materialsPath!)!;
                MethodInfo? setMod = AccessTools.PropertySetter(typeof(SerializedId), nameof(SerializedId.Mod));
                if (setMod == null)
                {
                    Status = "default (M7a): SerializedId.Mod has no setter in this game build";
                    Log.Warning($"Buildings: materials: {Status}.");
                    return null;
                }
                var loaded = new TextureReference[Planes.Length];
                for (int i = 0; i < Planes.Length; i++)
                {
                    if (!textures.TryGetProperty(Planes[i], out JsonElement plane))
                    {
                        Status = $"default (M7a): materials.json has no {Planes[i]}";
                        Log.Warning($"Buildings: materials: {Status}.");
                        return null;
                    }
                    TextureReference? t = LoadPlane(dir, materialId, Planes[i], plane, setMod);
                    if (t == null)
                    {
                        Status = $"default (M7a): the {Planes[i]} texture did not load (see the log)";
                        return null;
                    }
                    loaded[i] = t;
                }
                _material = new PbrMaterialReference
                {
                    Id = materialId + "_M7b",
                    DiffuseReference = new DataReference<TextureReference> { Value = loaded[0] },
                    NormalReference = new DataReference<TextureReference> { Value = loaded[1] },
                    PBRMap = new DataReference<TextureReference> { Value = loaded[2] },
                };
                Status = $"site atlas {loaded[0].Width}x{loaded[0].Height} ({Path.GetFileName(loaded[0].LocalPath)})";
                Log.Info($"Buildings: materials: {Status}; normal {loaded[1].Width}x{loaded[1].Height}, "
                         + $"AoRoughMetal {loaded[2].Width}x{loaded[2].Height}, from {dir}.");
                return _material;
            }
        }
        catch (Exception ex)
        {
            Status = $"default (M7a): {ex.GetType().Name} while loading the materials";
            Log.Warning($"Buildings: materials: {Status}. {ex}");
            return null;
        }
    }

    /// <summary>
    /// The material of the on-demand buildings: the mod's own wall and roof texture, or the game's plain one if that
    /// does not load. From the <c>ModLibrary.Bind</c> prefix.
    /// </summary>
    public static PbrMaterialReference MakeCity(string folder)
    {
        PbrMaterialReference material = BuildingRuntime.MakeMaterial("EarthStream_City");
        MethodInfo? setMod = AccessTools.PropertySetter(typeof(SerializedId), nameof(SerializedId.Mod));
        if (setMod == null)
        {
            Log.Warning("City: SerializedId.Mod has no setter in this game build; buildings stay plain.");
            return material;
        }
        TextureReference? Load(string name) =>
            LoadFile(Path.Combine(folder, name), "EarthStream_" + Path.GetFileNameWithoutExtension(name), name, 0, 0, setMod);
        if (Load("city_diffuse.png") is { } diffuse)
            material.DiffuseReference = new DataReference<TextureReference> { Value = diffuse };
        if (Load("city_pbr.png") is { } pbr)
            material.PBRMap = new DataReference<TextureReference> { Value = pbr };
        if (Load("city_night.png") is { } night)
            material.EmissiveMap = new DataReference<TextureReference> { Value = night };
        return material;
    }

    /// <summary>What the photo roofs share: flat, rough, not metal. Their colour textures are their own.</summary>
    public static PbrMaterialReference MakeRoof(string folder)
    {
        PbrMaterialReference material = BuildingRuntime.MakeMaterial("EarthStream_Roofs");
        if (AccessTools.PropertySetter(typeof(SerializedId), nameof(SerializedId.Mod)) is { } setMod
            && LoadFile(Path.Combine(folder, "city_roof_pbr.png"), "EarthStream_city_roof_pbr", "city_roof_pbr.png", 0, 0, setMod) is { } pbr)
            material.PBRMap = new DataReference<TextureReference> { Value = pbr };
        return material;
    }

    /// <summary>
    /// Once, before the first building is drawn: every atlas texture must have been bound by <c>ModLibrary.Bind</c>;
    /// if one is not, the material goes back to the default textures for the session.
    /// </summary>
    public static void VerifyBound()
    {
        if (_verified)
            return;
        _verified = true;
        PbrMaterialReference? m = _material;
        if (m == null)
            return;
        bool ok = m.DiffuseReference?.Value?.IsBound == true && m.NormalReference?.Value?.IsBound == true
                  && m.PBRMap?.Value?.IsBound == true;
        if (ok)
            return;
        if (_fallbackDiffuse == null || _fallbackNormal == null || _fallbackPbr == null)
            return;
        m.DiffuseReference = new DataReference<TextureReference> { Value = _fallbackDiffuse };
        m.NormalReference = new DataReference<TextureReference> { Value = _fallbackNormal };
        m.PBRMap = new DataReference<TextureReference> { Value = _fallbackPbr };
        Status = "default (M7a): an atlas texture was not bound by the game";
        Log.Warning($"Buildings: materials: {Status}; using the plain material.");
    }

    /// <summary>manifest.json → its "materials" entry → materials.json, checked to be the same texturing run.</summary>
    private static bool ReadDescription(string setDir, out string? materialsPath, out JsonDocument? doc, out string why)
    {
        materialsPath = null;
        doc = null;
        string manifestPath = Path.Combine(setDir, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            why = "no manifest";
            return false;
        }
        string? file, built;
        using (JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(manifestPath)))
        {
            if (!manifest.RootElement.TryGetProperty("materials", out JsonElement m) || m.ValueKind != JsonValueKind.Object)
            {
                why = "the set has no materials (run tools\\buildings\\texture_buildings.py)";
                return false;
            }
            file = Str(m, "file");
            built = Str(m, "built");
        }
        if (string.IsNullOrEmpty(file))
        {
            why = "the manifest's materials entry names no file";
            return false;
        }
        materialsPath = Path.GetFullPath(Path.Combine(setDir, file));
        if (!File.Exists(materialsPath))
        {
            why = $"{materialsPath} is missing";
            return false;
        }
        doc = JsonDocument.Parse(File.ReadAllText(materialsPath));
        JsonElement root = doc.RootElement;
        if (Str(root, "format") != "earthstream-building-materials"
            || !root.TryGetProperty("version", out JsonElement v) || v.ValueKind != JsonValueKind.Number || v.GetInt32() != 1)
        {
            why = "materials.json is not format earthstream-building-materials v1";
            doc.Dispose();
            doc = null;
            return false;
        }
        if (built != null && Str(root, "built") != built)
        {
            // The tiles' UVs and the textures come from one texturing run; a mismatch means one was redone alone.
            why = $"materials.json (built {Str(root, "built")}) is not from the run that wrote the tiles (built {built})";
            doc.Dispose();
            doc = null;
            return false;
        }
        if (!root.TryGetProperty("textures", out JsonElement t) || t.ValueKind != JsonValueKind.Object)
        {
            why = "materials.json lists no textures";
            doc.Dispose();
            doc = null;
            return false;
        }
        why = "";
        return true;
    }

    /// <summary>One texture: the KTX2 (full mip chain) if it is there, else the PNG (the game makes the mips).</summary>
    private static TextureReference? LoadPlane(string dir, string materialId, string plane, JsonElement entry, MethodInfo setMod)
    {
        int width = Int(entry, "width"), height = Int(entry, "height");
        var candidates = new List<string>();
        foreach (string key in new[] { "ktx2", "png" })
            if (Str(entry, key) is { Length: > 0 } name)
                candidates.Add(Path.Combine(dir, name));
        foreach (string path in candidates)
            if (LoadFile(path, $"{materialId}_{plane}", plane, width, height, setMod) is { } t)
                return t;
        return null;
    }

    private static TextureReference? LoadFile(string path, string id, string plane, int width, int height, MethodInfo setMod)
    {
        if (!File.Exists(path))
        {
            Log.Warning($"Buildings: materials: {path} is missing.");
            return null;
        }
        try
        {
            var t = new TextureReference
            {
                Id = id,
                LocalPath = Path.GetFullPath(path),
                Category = TextureCategory.Default, // no texture-size cap from the settings
            };
            setMod.Invoke(t, [Mod.Empty]);
            t.Load(); // reads the file, then registers the binder (only if the read worked)
            if (!t.IsLoaded())
            {
                Log.Warning($"Buildings: materials: {path} did not load.");
                return null;
            }
            if ((width > 0 && t.Width != width) || (height > 0 && t.Height != height))
                Log.Warning($"Buildings: materials: {path} is {t.Width}x{t.Height}, materials.json says {width}x{height}; using it anyway.");
            Log.Info($"Buildings: materials: {plane} {Path.GetFileName(path)} {t.Width}x{t.Height}, "
                     + $"{t.TextureAsset.Texture.LevelCount} levels, {t.TextureAsset.SampleFormat}.");
            return t;
        }
        catch (Exception ex)
        {
            Log.Warning($"Buildings: materials: {path} could not be read ({ex.GetType().Name}: {ex.Message}).");
            return null;
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int Int(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i : 0;
}
