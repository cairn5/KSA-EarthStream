namespace EarthStream.Shader;

/// <summary>
/// The text splice for the two Core shaders that write a rocket part's glow: for instances that carry
/// <see cref="StateBit"/> (our on-demand buildings, nothing else) the glow texture has colours of its own. A part without
/// the bit pays for one test of a flag. New buildings also dissolve in, by <see cref="Faded"/>. Pure text, shared with tools/ShaderCheck.
/// </summary>
/// <remarks>
/// The main view is deferred: MeshNormalIndirect.frag (the pre-pass) writes the glow and PbrMaterial.frag adds the light.
/// MeshIndirect.frag draws the same parts in one go for the other views (docking cameras, reflections, thumbnails).
/// The glow texture (tools/buildings/make_city_atlas.py): RGB = lit windows as they look, blue alone = a red roof light,
/// alpha = street light falling on the wall, which is scaled by the instance's EmissiveColor and shows the wall's own colour.
/// Without the splice the game reads red only: windows stay white, and the other two are dark.
/// </remarks>
public static class PartGlowPatch
{
    /// <summary>The shader's id, its file under Core, and the variable it adds light to.</summary>
    public readonly record struct Target(string ShaderId, string CoreRelativePath, string Light);

    public static readonly Target[] Targets =
    [
        new("PrePassIndirectFrag", "Shaders/Mesh/MeshNormalIndirect.frag", "color"),
        new("MeshIndirectFrag", "Shaders/Mesh/MeshIndirect.frag", "lightColor"),
    ];

    /// <summary>The game uses bits 0 to 13.</summary>
    public const int StateBit = 1 << 28;

    /// <summary>How much of a building is still missing, in six bits: 0 is all there, so a part never pays more than the test.</summary>
    public const int FadeShift = 14, FadeSteps = 63;

    /// <summary>The state bits for a building that is <paramref name="there"/> (0..1) of the way in.</summary>
    public static int Faded(double there) => (int)Math.Ceiling(FadeSteps * (1 - Math.Clamp(there, 0, 1))) << FadeShift;

    private const string MainAnchor = "bool planetShine = true;";

    // An 8 x 8 ordered pattern, as the game uses on its plants. Both passes drop the same pixels.
    internal const string FadeText = """
            // ---- EarthStream buildings come in (begin) ----
            uint esMissing = bitfieldExtract(inStateFlags, 14, 6);
            if (esMissing != 0u)
            {
                uvec2 esP = uvec2(gl_FragCoord.xy) & 7u;
                uint esX = esP.x ^ esP.y, esRank = 0u;
                for (uint i = 0u; i < 3u; i++)
                    esRank |= (((esX >> i) & 1u) << (5u - 2u * i)) | (((esP.y >> i) & 1u) << (4u - 2u * i));
                if (esRank < esMissing) discard;
            }
            // ---- EarthStream buildings come in (end) ----
        """;

    public const string Anchor = "float sampledEmissive = texture(sampler2D(globalTextures[drawData.emissiveTextureIndex], textureSampler), inUv).x;";

    private const string Text = """
                // ---- EarthStream buildings at night (begin) ----
                if ((inStateFlags & (1u << 28u)) != 0u)
                {
                    vec4 esGlow = texture(sampler2D(globalTextures[drawData.emissiveTextureIndex], textureSampler), inUv);
                    float esRed = clamp(esGlow.b - esGlow.r, 0.0, 1.0);
                    LIGHT += gammaToLinear(esGlow.rgb * EMISSIVE_MULTIPLIER) * (1.0 - esRed);
                    LIGHT += vec3(14.0, 0.5, 0.25) * esRed; // far brighter than a window: it is a point, seen from kilometres
                    LIGHT += sampledColor * vec3(1.0, 0.66, 0.36) * (0.5 * esGlow.a * unpackRGB(inEmissiveColor).r);
                    sampledEmissive = 0.0;
                }
                // ---- EarthStream buildings at night (end) ----
        """;

    public static SpliceResult Build(Target target, string stockText) =>
        ShaderSplicer.Splice(stockText, [new SpliceAnchor("part fade", MainAnchor, SplicePosition.Before, FadeText.Replace("\r\n", "\n")),
            new SpliceAnchor("part glow", Anchor, SplicePosition.After, Text.Replace("\r\n", "\n").Replace("LIGHT", target.Light))]);
}
