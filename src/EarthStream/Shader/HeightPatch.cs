namespace EarthStream.Shader;

/// <summary>
/// The text splice for Core ProceduralModifiers.comp (research 09 §1.5): the heights library after the Modifiers
/// include, guarded so only the MODIFIER_DECAL variants see it, and one dispatch line at the top of the stock decal
/// body that hands the EarthStream entry (Seed ESH_SEED) to EsHeightApply. Every other modifier type preprocesses
/// to the stock text. Pure text, shared with tools/ShaderCheck.
/// </summary>
public static class HeightPatch
{
    public const string LibraryRelativePath = "Shaders/EarthStreamHeight.glsl";
    public const string ShaderId = "ProceduralModifiers";

    /// <summary>Core-relative path of the shader (DefaultAssets.xml), for the offline checks.</summary>
    public const string CoreRelativePath = "Shaders/Planet/ProceduralModifiersLibrary/ProceduralModifiers.comp";

    public const string DecalMacro = "MODIFIER_DECAL";

    /// <summary>The macros that name the six Decal pipelines of research 09 §1.1, probed in this order.</summary>
    public static readonly string[] VariantMacros =
        ["TERRAIN", "GROUND_CLUTTER", "GROUND_CLUTTER_COLLISIONS", "PLANET_HEIGHT_BAKER", "SPARSE_TEXTURES_SET", "MAP"];

    public const string DeclarationAnchor = "#include \"Modifiers.glsl\"";
    public const string DispatchAnchor = "int lutId = mod.intParam1;";

    public const string DispatchLine =
        "    if (mod.seed == ESH_SEED) return EsHeightApply(mod, commonData, cubemapAnchor, heightGradient, color); // EarthStream heights";

    public static IReadOnlyList<SpliceAnchor> Anchors(string library) =>
    [
        new SpliceAnchor("heights library", DeclarationAnchor, SplicePosition.After,
            "#if defined (" + DecalMacro + ")\n// ---- EarthStream heights (begin) ----\n"
            + library.Replace("\r\n", "\n").TrimEnd('\n')
            + "\n// ---- EarthStream heights (end) ----\n#endif"),
        new SpliceAnchor("heights dispatch", DispatchAnchor, SplicePosition.Before, DispatchLine),
    ];

    public static SpliceResult Build(string stockSource, string library) => ShaderSplicer.Splice(stockSource, Anchors(library));

    /// <summary>
    /// A shader that fails to compile exactly when <paramref name="macro"/> is defined by the caller's compile
    /// options. The build prefix cannot read the options' macros, so it compiles this with them instead.
    /// </summary>
    public static string ProbeSource(string macro) =>
        "#version 450\n"
        + "#if defined (" + macro + ")\n"
        + "#error ESH_" + (macro == DecalMacro ? "DECAL" : macro) + "\n"
        + "#endif\n"
        + "void main(){}\n";
}
