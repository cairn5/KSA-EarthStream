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
/// <item>multiply by the channel's <see cref="BandGain"/> (1 unless set);</item>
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

    /// <summary>
    /// The Sentinel-2 tone (section 10.7b), fitted by <c>tools/baker/s2tone.py</c>: quantiles of WorldCover 2021 land
    /// reflectance at Starbase matched to NOAA 2022-23's own display colour there (713 land cells of 100 m, q = 5..95 %),
    /// with the black offsets capped at 0.02 so dark vegetation elsewhere is not crushed and the shoulder from 0.55 so
    /// bright desert keeps texture. Median NOAA / toned-S2 luminance at Starbase 1.02 (Landsat's tone: 0.62).
    /// </summary>
    public static ReflectanceTone Sentinel2 { get; } = new(2.425, 0.0200, 0.0152, 0.0089, 1.080, 0.55);

    /// <summary>
    /// <see cref="Sentinel2"/> for the Sentinel-2 L2A 120 m mosaic (July 2020): its reflectance is first scaled per band
    /// by the median WorldCover / mosaic ratio over six places (0.94, 0.94, 0.93; s2tone.py), so L8 and L9 meet.
    /// </summary>
    public static ReflectanceTone Sentinel2Mosaic { get; } = Sentinel2 with { BandGainR = 0.937, BandGainG = 0.943, BandGainB = 0.932 };

    /// <summary>
    /// <see cref="Sentinel2"/> for Earth Index Imagery V7 (section 10.9), whose TCI is read as reflectance (0.3 = 255):
    /// first scaled per band by the median WorldCover / Earth Index ratio over the six s2tone.py places
    /// (<c>tools/baker/eitone.py</c>, 0.9 km land cells): (1.025, 0.942, 0.933). Per place it ranges from 0.62 (Paris,
    /// red) to 1.77 (Alps, blue): a 2025-26 seasonal medoid against a 2021 median, as wide a spread as the mosaic's.
    /// </summary>
    public static ReflectanceTone EarthIndexV7 { get; } = Sentinel2 with { BandGainR = 1.025, BandGainG = 0.942, BandGainB = 0.933 };

    /// <summary>Per-band reflectance factor applied before everything else (a source's calibration to another); 1 = none.</summary>
    public double BandGainR { get; init; } = 1.0;
    public double BandGainG { get; init; } = 1.0;
    public double BandGainB { get; init; } = 1.0;

    public double BandGain(int channel) => channel switch { 0 => BandGainR, 1 => BandGainG, 2 => BandGainB, _ => throw new ArgumentOutOfRangeException(nameof(channel)) };

    public double Black(int channel) => channel switch { 0 => BlackR, 1 => BlackG, 2 => BlackB, _ => throw new ArgumentOutOfRangeException(nameof(channel)) };

    /// <summary>One channel of reflectance (linear) to display-linear.</summary>
    public float Apply(float reflectance, int channel)
    {
        double bg = BandGain(channel);
        if (bg != 1.0) reflectance *= (float)bg;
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
