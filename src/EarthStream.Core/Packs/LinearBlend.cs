namespace EarthStream.Core.Packs;

/// <summary>
/// Straight-alpha "over" of sRGB-encoded page texels, done in linear light (format.md §4, research 04 §2.3).
/// </summary>
/// <remarks>
/// Page colour is sRGB-encoded and the GPU decodes it to linear before filtering, so blending the stored bytes
/// directly would darken and shift mid-blend colours. With the wide footprint feathers a blend band is hundreds of
/// metres across, where that bias shows. Decoding goes through a 256-entry table; encoding through a 4096-entry
/// table of the linear value, which is within one 8-bit step of the exact curve everywhere.
/// </remarks>
public static class LinearBlend
{
    private const int EncodeSteps = 4096;

    /// <summary>sRGB byte → linear [0, 1].</summary>
    public static readonly float[] ToLinear = BuildDecode();

    private static readonly byte[] Encode = BuildEncode();

    private static float[] BuildDecode()
    {
        var t = new float[256];
        for (int i = 0; i < 256; i++)
        {
            double c = i / 255.0;
            t[i] = (float)(c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4));
        }
        return t;
    }

    private static byte[] BuildEncode()
    {
        var t = new byte[EncodeSteps + 1];
        for (int i = 0; i <= EncodeSteps; i++)
            t[i] = (byte)Math.Round(255.0 * ExactEncode(i / (double)EncodeSteps));
        return t;
    }

    /// <summary>The exact sRGB transfer function, linear [0, 1] → encoded [0, 1].</summary>
    public static double ExactEncode(double linear)
    {
        linear = Math.Clamp(linear, 0.0, 1.0);
        return linear <= 0.0031308 ? 12.92 * linear : 1.055 * Math.Pow(linear, 1.0 / 2.4) - 0.055;
    }

    /// <summary>Linear [0, 1] → sRGB byte (table, nearest step).</summary>
    public static byte ToSrgb(float linear)
    {
        int i = (int)(Math.Clamp(linear, 0f, 1f) * EncodeSteps + 0.5f);
        return Encode[i];
    }

    /// <summary>
    /// top = top over under, straight alpha, colours blended in linear light. outA = aT + aU (1 - aT);
    /// outC = (cT aT + cU aU (1 - aT)) / outA. A fully opaque top or a transparent under leaves top unchanged.
    /// </summary>
    public static void Over(Span<byte> top, byte r, byte g, byte b, byte a)
    {
        int aT = top[3];
        if (aT == 255 || a == 0)
            return;
        float wT = aT * (1f / 255f);
        float wU = a * (1f / 255f) * (1f - wT);
        float sum = wT + wU;
        float inv = 1f / sum;
        top[0] = ToSrgb((ToLinear[top[0]] * wT + ToLinear[r] * wU) * inv);
        top[1] = ToSrgb((ToLinear[top[1]] * wT + ToLinear[g] * wU) * inv);
        top[2] = ToSrgb((ToLinear[top[2]] * wT + ToLinear[b] * wU) * inv);
        top[3] = (byte)Math.Min(255, (int)(sum * 255f + 0.5f));
    }
}
