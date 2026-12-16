namespace EarthStream.Shader;

/// <summary>
/// The text splice for Core's ground-clutter placement shaders (research 05 §3.2): the helper library after the
/// TextureSet include, one kill test before the stock biome sampling, and the plant chosen by biome after the stock choice.
/// Generate.comp and GenerateCollision.comp carry the same anchors, each exactly once (the choice goes into another variable). Pure text, shared with tools/ShaderCheck.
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
        "    if (valid && !EsClutterKeep(ecotypeInfo.textureHandles.padding1, ecotypeInfo.textureHandles.padding2, sphereDir, hashCoord)) valid = false; // EarthStream clutter mask\n"
        + "    if (valid && EsClutterNeedsLand() && GetHeightGradient(cellInfo, anchoredDir).x < 0.2) valid = false; // height above the sea, m";

    private const string Choice = "objectId = min(uint(randomFloats.z * float(ecotypeInfo.numObjects)), ecotypeInfo.numObjects - 1u);";

    public static IReadOnlyList<SpliceAnchor> Anchors(string library, string into) =>
    [
        new SpliceAnchor("clutter declarations", DeclarationAnchor, SplicePosition.After,
            "// ---- EarthStream clutter mask (begin) ----\n" + library.Replace("\r\n", "\n").TrimEnd('\n') + "\n// ---- EarthStream clutter mask (end) ----"),
        new SpliceAnchor("clutter kill", KillAnchor, SplicePosition.Before, KillLine),
        new SpliceAnchor("clutter plant", into + Choice, SplicePosition.After, $"            {into}objectId = EsClutterObject({into}objectId); // EarthStream biome plants"),
    ];

    public static SpliceResult Build(string stockText, string library) => ShaderSplicer.Splice(stockText, Anchors(library, stockText.Contains("outData." + Choice) ? "outData." : ""));
}
