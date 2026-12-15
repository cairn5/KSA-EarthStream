namespace EarthStream.Shader;

/// <summary>Which EarthStream code the spliced Planet.frag carries.</summary>
public enum ShaderVariant
{
    /// <summary>Hooks spliced in but compiled down to identity: proves the splice without changing a pixel.</summary>
    Passthrough,

    /// <summary>Hooks plus the debug overlays (checker, face uv), selected at runtime through the parameter block.</summary>
    DebugOverlays,

    /// <summary>Hooks, overlays and the virtual-texture imagery (M3/M4). Imagery only draws while the block says so.</summary>
    Streaming,
}

/// <summary>
/// The EarthStream edit of Core Shaders/Planet/Planet.frag: which stock lines anchor it and what goes there.
/// Pure text in, text out; the mod and tools/ShaderCheck both call <see cref="Build"/>, so the offline check
/// compiles exactly what the game would.
/// </summary>
/// <remarks>
/// Every variant uses the same anchors, so the passthrough variant proves all of them. Each hook is a single call
/// or macro whose non-VT definition is the identity, so a variant without imagery compiles to the stock maths.
/// </remarks>
public static class PlanetFragPatch
{
    /// <summary>The library file, relative to the mod folder.</summary>
    public const string LibraryRelativePath = "Shaders/EarthStream.glsl";

    /// <summary>Core's Planet.frag relative to the Core mod folder (Content/Core).</summary>
    public const string CoreRelativePath = "Shaders/Planet/Planet.frag";

    /// <summary>Last stock include before main(): everything Planet.glsl declares is visible from here on.</summary>
    public const string DeclarationsAnchor = "#include \"../Common/RingShadows.glsl\"";

    /// <summary>The stock base colour from Earth_Diffuse (Planet.frag:123); the VT samples right after it.</summary>
    public const string ColorMapAnchor =
        "vec3 colorMap = texture(samplerCube(globalTextureCubes[uboPlanet.colorMapId], linearRepeatSampler), sphereTextureNormal).rgb;";

    /// <summary>The vertex-colour blend (Planet.frag:124); imagery goes over it, so it replaces both where covered.</summary>
    public const string VertexColorAnchor = "colorMap = mix(colorMap.rgb, color.rgb, color.a * detailStrength);";

    /// <summary>The per-material replacement colour (Planet.frag:229); detail tiling is scaled down under imagery here.</summary>
    public const string DetailAnchor =
        "vec3 absoluteColor = mix(colorMap.rgb, (rawDiffuse * 0.5 + 0.5) / averageLuminosity, detailStrength);";

    /// <summary>The biome normal back in world space (Planet.frag:241); under imagery the mesh normal replaces it.</summary>
    public const string DetailNormalAnchor = "vec3 detailWorldNormal = normalize(blendedNormal * mat3(pushConsts.textureMatrix));";

    /// <summary>The last material default blend (Planet.frag:255); roughness, metal and AO go to defaults under imagery.</summary>
    public const string MaterialAnchor = "ao = mix(1.0f, ao, detailStrength);";

    /// <summary>Final albedo before lighting, after the stock biome-material blend.</summary>
    public const string SurfaceAnchor = "vec3 surfaceColor = blendedDiffuse.xyz;";

    /// <summary>The sum of all light (Planet.frag:368); night lights are added after it, outside every shadow term.</summary>
    public const string FinalColorAnchor =
        "vec4 finalColor = vec4(lightColor * selfShadowFactor * combinedShadowFactor + environmentLighting * ao + punctualLighting, 1.0f);";

    public static IReadOnlyList<SpliceAnchor> Anchors(string library, ShaderVariant variant)
    {
        string overlays = variant == ShaderVariant.Passthrough ? "0" : "1";
        string vt = variant == ShaderVariant.Streaming ? "1" : "0";
        string declarations =
            "\n// ---- EarthStream: begin (spliced by the EarthStream mod; stock shader is Core Planet.frag) ----\n" +
            $"#define ES_DEBUG_OVERLAYS {overlays}\n" +
            $"#define ES_VT {vt}\n" +
            library.Replace("\r\n", "\n").TrimEnd('\n') + "\n" +
            "// ---- EarthStream: end ----\n";

        return
        [
            new SpliceAnchor("declarations", DeclarationsAnchor, SplicePosition.After, declarations),
            new SpliceAnchor("colormap", ColorMapAnchor, SplicePosition.After,
                "    EsVtSample esVt = EsSampleVirtualTexture(colorMap, sphereTextureNormal); // EarthStream"),
            new SpliceAnchor("vertexcolor", VertexColorAnchor, SplicePosition.After,
                "    colorMap = EsApplyVirtualTexture(colorMap, esVt); // EarthStream"),
            // detailColor = (raw·ds + 1)·c and absoluteColor = mix(c, X, ds) are both linear in ds, so scaling ds by
            // k is exactly mix(c, value, k): the stock lines stay untouched.
            new SpliceAnchor("detail", DetailAnchor, SplicePosition.After,
                "        ES_SUPPRESS_DETAIL(detailColor, absoluteColor, colorMap.rgb, esVt); // EarthStream"),
            new SpliceAnchor("detailnormal", DetailNormalAnchor, SplicePosition.After,
                "    detailWorldNormal = EsSuppressNormal(detailWorldNormal, meshTextureNormal, esVt); // EarthStream"),
            new SpliceAnchor("material", MaterialAnchor, SplicePosition.After,
                "    EsSuppressMaterial(roughness, metallic, ao, esVt); // EarthStream"),
            new SpliceAnchor("surface", SurfaceAnchor, SplicePosition.After,
                "    surfaceColor = EsSurfaceHook(surfaceColor, averageLuminosity, esVt); // EarthStream"),
            new SpliceAnchor("night", FinalColorAnchor, SplicePosition.After,
                "    finalColor.rgb += EsNightLights(directionToSun, surfaceColor * averageLuminosity); // EarthStream"),
        ];
    }

    public static SpliceResult Build(string stockPlanetFrag, string library, ShaderVariant variant)
        => ShaderSplicer.Splice(stockPlanetFrag, Anchors(library, variant));
}
