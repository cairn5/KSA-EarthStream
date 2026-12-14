using System.Buffers.Binary;

namespace EarthStream.Core.Heights;

/// <summary>
/// The <c>h22c10</c> texel code of height pages (design 09 §3.2, format.md §3c): one little-endian uint32 in the four
/// page bytes, bits 0-21 the height in 5 mm steps around <see cref="ZeroCode"/>, bits 22-31 the coverage 0..1023.
/// The alpha byte is then the top 8 bits of coverage, the same meaning as albedo alpha.
/// </summary>
public static class HeightCodec
{
    public const string Name = "h22c10";
    public const double StepM = 0.005;
    public const int ZeroCode = 2_200_000, MaxCode = 4_194_303, MaxCoverage = 1023;
    public const int HeightBits = 22;
    public const uint HeightMask = (1u << HeightBits) - 1;

    /// <summary>
    /// <c>code22 = clamp(floor(h / 0.005 + 0.5) + 2200000, 0, 4194303)</c>, <c>cov = floor(clamp(c, 0, 1) * 1023 + 0.5)</c>.
    /// Throws on NaN: a NaN height must never reach a page.
    /// </summary>
    public static uint Encode(double heightM, double coverage)
    {
        if (double.IsNaN(heightM) || double.IsNaN(coverage))
            throw new ArgumentOutOfRangeException(nameof(heightM), "height and coverage must not be NaN");
        double steps = Math.Floor(heightM / StepM + 0.5) + ZeroCode;
        uint code22 = (uint)Math.Clamp(steps, 0.0, MaxCode);
        uint cov = (uint)Math.Floor(Math.Clamp(coverage, 0.0, 1.0) * MaxCoverage + 0.5);
        return cov << HeightBits | code22;
    }

    public static float DecodeHeight(uint code) => (float)(((int)(code & HeightMask) - ZeroCode) * StepM);

    public static float DecodeCoverage(uint code) => (float)((code >> HeightBits) / (double)MaxCoverage);

    /// <summary>Coverage as its 10-bit integer.</summary>
    public static int CoverageCode(uint code) => (int)(code >> HeightBits);

    public static uint Read(ReadOnlySpan<byte> texel) => BinaryPrimitives.ReadUInt32LittleEndian(texel);

    public static void Write(Span<byte> texel, uint code) => BinaryPrimitives.WriteUInt32LittleEndian(texel, code);
}
