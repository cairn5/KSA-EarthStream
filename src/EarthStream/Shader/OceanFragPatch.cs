namespace EarthStream.Shader;

/// <summary>
/// The text splice for Core Ocean.frag (research 09 §5.4): the ocean-mask library after the OceanRefraction include,
/// and one call right after the stock GetShoreFilterFade statement, before the stock vessel exception that may
/// still zero the fade. Pure text, shared with tools/ShaderCheck.
/// </summary>
public static class OceanFragPatch
{
    public const string LibraryRelativePath = "Shaders/EarthStreamOceanMask.glsl";
    public const string ShaderId = "OceanFrag";

    /// <summary>Core-relative path of the shader (DefaultAssets.xml), for the offline checks.</summary>
    public const string CoreRelativePath = "Shaders/Water/Ocean.frag";

    public const string DeclarationAnchor = "#include \"OceanRefraction.glsl\"";

    public const string ShoreAnchor =
        "float shoreFilterFade = GetShoreFilterFade(global.lighting.planetPosition.xyz, planetTextureNormal, dxPlanetCubemap, dyPlanetCubemap, landMask, shoreFilterFadeIn);";

    public const string ShoreLine =
        "    EsOceanShore(planetTextureNormal, dxPlanetCubemap, dyPlanetCubemap, shoreFilterFadeIn, shoreFilterFade); // EarthStream ocean mask";

    public static IReadOnlyList<SpliceAnchor> Anchors(string library) =>
    [
        new SpliceAnchor("ocean mask library", DeclarationAnchor, SplicePosition.After,
            "// ---- EarthStream ocean mask (begin) ----\n" + library.Replace("\r\n", "\n").TrimEnd('\n') + "\n// ---- EarthStream ocean mask (end) ----"),
        new SpliceAnchor("ocean mask shore", ShoreAnchor, SplicePosition.After, ShoreLine),
    ];

    public static SpliceResult Build(string stockSource, string library) => ShaderSplicer.Splice(stockSource, Anchors(library));
}
