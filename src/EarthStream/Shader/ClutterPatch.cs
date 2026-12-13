namespace EarthStream.Shader;

/// <summary>
/// The text splice for Core's ground-clutter placement shaders (research 05 §3.2): the helper library after the
/// TextureSet include, and one kill test before the stock biome sampling. Generate.comp and GenerateCollision.comp
/// carry the same two anchor lines, each exactly once. Pure text, shared with tools/ShaderCheck.
/// </summary>
public static class ClutterPatch
{
    public const string LibraryRelativePath = "Shaders/EarthStreamClutter.glsl";

    public const string GenerateId = "GroundClutterGenerator";
    public const string CollisionId = "GroundClutterCollisionGenerator";

    /// <summary>Core-relative paths of the two shaders (DefaultAssets.xml), for the offline checks.</summary>
    public const string GenerateCorePath = "Shaders/Planet/GroundClutter/Generate.comp";
    public const string CollisionCorePath = "Shaders/Planet/GroundClutter/GenerateCollision.comp";

    public static readonly string[] ShaderIds = [GenerateId, CollisionId];

    public const string DeclarationAnchor = "#include \"../../Common/TextureSet.glsl\"";
    public const string KillAnchor = "// Biome sampling";

    public const string KillLine =
        "    if (valid && !EsClutterKeep(ecotypeInfo.textureHandles.padding1, ecotypeInfo.textureHandles.padding2, sphereDir, hashCoord)) valid = false; // EarthStream clutter mask";

    public static IReadOnlyList<SpliceAnchor> Anchors(string library) =>
    [
        new SpliceAnchor("clutter declarations", DeclarationAnchor, SplicePosition.After,
            "// ---- EarthStream clutter mask (begin) ----\n" + library.Replace("\r\n", "\n").TrimEnd('\n') + "\n// ---- EarthStream clutter mask (end) ----"),
        new SpliceAnchor("clutter kill", KillAnchor, SplicePosition.Before, KillLine),
    ];

    public static SpliceResult Build(string stockText, string library) => ShaderSplicer.Splice(stockText, Anchors(library));
}
