namespace EarthStream.Core.Heights;

/// <summary>Level and face-grid arithmetic shared by the windows, the composer and ShaderCheck (design 09 §1.4, §1.6, §4.1).</summary>
public static class HeightLevelMath
{
    /// <summary>Payload texels across a face at <paramref name="level"/>: 240 · 2^L.</summary>
    public static long FaceTexels(int level) => (long)PageLayout.PayloadSize << level;

    /// <summary>Face-grid texel containing a face coordinate (u or v); may lie outside the face.</summary>
    public static long TexelIndex(double faceCoord, int level) => (long)Math.Floor(faceCoord * FaceTexels(level));

    /// <summary>Face coordinate of the centre of face-grid texel <paramref name="index"/>: <c>(index + 0.5) / (240 · 2^L)</c>.</summary>
    public static double TexelCentre(long index, int level) => (index + 0.5) / FaceTexels(level);

    /// <summary>Continuous texel coordinate of a face coordinate (texel i spans [i, i + 1)).</summary>
    public static double TexelCoord(double faceCoord, int level) => faceCoord * FaceTexels(level);

    /// <summary>Floor division that rounds towards negative infinity, for texel indices left of or above a face.</summary>
    public static long FloorDiv(long a, long b) => a >= 0 ? a / b : -((-a + b - 1) / b);

    /// <summary>
    /// The level the TERRAIN variant reads for a mesh of unit-sphere vertex spacing <paramref name="vertexSpacing"/>
    /// (design 09 §1.6 step 3): <c>clamp(ceil(log2(2 / (240 · spacing)) + bias), min, max)</c>; spacing 0 means the
    /// finest level, with no bias.
    /// </summary>
    public static int LevelForVertexSpacing(double vertexSpacing, double bias, int minLevel = ClipmapLayout.MinLevel,
        int maxLevel = ClipmapLayout.MaxLevel)
    {
        if (!(vertexSpacing > 0)) return maxLevel;
        double l = Math.Ceiling(Math.Log2(2.0 / (PageLayout.PayloadSize * vertexSpacing)) + bias);
        return (int)Math.Clamp(l, minLevel, maxLevel);
    }

    /// <summary>Level bias as the header stores it: signed eighths of a level, plus 128, in one byte.</summary>
    public static byte BiasByte(double bias) => (byte)Math.Clamp(Math.Round(bias * 8.0) + 128, 0, 255);

    public static double BiasFromByte(byte b) => (b - 128) / 8.0;
}
