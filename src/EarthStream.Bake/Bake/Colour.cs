namespace EarthStream.Bake.Baking;

/// <summary>
/// Transfer functions, a port of <c>tools/baker/esbaker/colour.py</c>. Everything is single precision, as numpy does it
/// there on float32 arrays, so the C# and Python pages round the same way almost everywhere.
/// </summary>
public static class ColourMath
{
    /// <summary>sRGB-encoded [0, 1] to linear (IEC 61966-2-1 piecewise curve).</summary>
    public static float SrgbToLinear(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);

    /// <summary>Linear to sRGB-encoded, clamped to [0, 1] first (colour.linear_to_srgb).</summary>
    public static float LinearToSrgb(float c)
    {
        c = Math.Clamp(c, 0f, 1f);
        return c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, (float)(1.0 / 2.4)) - 0.055f;
    }

    /// <summary>[0, 1] to a byte, round half to even like numpy's rint (colour.quantise8).</summary>
    public static byte Quantise8(float c) => (byte)Math.Clamp(MathF.Round(c * 255f, MidpointRounding.ToEven), 0f, 255f);

    /// <summary>8-bit sRGB to linear (colour.SRGB8_TO_LINEAR).</summary>
    public static readonly float[] Srgb8ToLinear = BuildSrgb8Table();

    private static float[] BuildSrgb8Table()
    {
        var t = new float[256];
        for (int i = 0; i < 256; i++) t[i] = SrgbToLinear(i / 255f);
        return t;
    }
}

/// <summary>
/// Surface reflectance to display-linear colour for a true-colour image: <c>colour.reflectance_tone</c> applied per
/// channel as <c>layers.Layer.display_linear</c> does for <c>encoding = "reflectance"</c>.
/// <list type="number">
/// <item>subtract the channel's <see cref="Black"/> offset (blue haze), clamp at 0;</item>
/// <item>multiply by <see cref="Gain"/>;</item>
/// <item>raise to <see cref="ExposureGamma"/> (below 1 lifts the darks);</item>
/// <item>above <see cref="Knee"/>, roll off towards 1 with tanh instead of clipping.</item>
/// </list>
/// The result is then sRGB-encoded with <see cref="ColourMath.LinearToSrgb"/>.
/// </summary>
/// <param name="Gain">Exposure.</param>
/// <param name="BlackR">Black offset of the red channel, in reflectance.</param>
/// <param name="BlackG">Black offset of the green channel.</param>
/// <param name="BlackB">Black offset of the blue channel.</param>
/// <param name="ExposureGamma">Power after the gain; 1 = none.</param>
/// <param name="Knee">Start of the soft shoulder, in [0, 1).</param>
public sealed record ReflectanceTone(double Gain, double BlackR, double BlackG, double BlackB, double ExposureGamma, double Knee)
{
    /// <summary>
    /// <c>gulf_landsat202507.tone</c> from <c>tools/baker/config/layers.toml</c> (gain 3.2, black 0.010/0.012/0.020, gamma
    /// 0.92, knee 0.80). A starting point for Sentinel-2 only: a tone fitted for Sentinel-2 is a later task.
    /// </summary>
    public static ReflectanceTone GulfLandsat202507 { get; } = new(3.2, 0.010, 0.012, 0.020, 0.92, 0.80);

    public double Black(int channel) => channel switch { 0 => BlackR, 1 => BlackG, 2 => BlackB, _ => throw new ArgumentOutOfRangeException(nameof(channel)) };

    /// <summary>One channel of reflectance (linear) to display-linear.</summary>
    public float Apply(float reflectance, int channel)
    {
        float x = MathF.Max(reflectance - (float)Black(channel), 0f) * (float)Gain;
        if (ExposureGamma != 1.0) x = MathF.Pow(x, (float)ExposureGamma);
        float knee = (float)Knee;
        if (x > knee)
        {
            float head = (float)(1.0 - Knee);
            x = knee + head * MathF.Tanh((x - knee) / head);
        }
        return x;
    }
}
