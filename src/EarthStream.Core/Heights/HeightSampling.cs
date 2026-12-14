namespace EarthStream.Core.Heights;

/// <summary>
/// The one bilinear of height pages (design 09 §1.6 step 5). The shader, the CPU sampler and the composer's
/// upsampling all follow it, and ShaderCheck replays the shader against it.
/// </summary>
public static class HeightSampling
{
    /// <summary>
    /// Bilinear on coverage-premultiplied values: <c>C = Σ w c</c>, <c>H = Σ w c h / C</c>.
    /// <para>
    /// <paramref name="x"/>, <paramref name="y"/> are texel coordinates in the 256 x 256 page, gutter included, with
    /// texel centres at +0.5 (so payload texel i has its centre at 8 + i + 0.5). The four texels are
    /// <c>floor(x - 0.5)</c> and the next one, clamped into the page.
    /// </para>
    /// <para>
    /// Where all four coverages are 0 the premultiplied height is undefined; then <paramref name="heightM"/> is the
    /// plain bilinear of the heights. That value has weight 0 everywhere it is used (format.md §3c).
    /// </para>
    /// </summary>
    public static void Bilinear(ReadOnlySpan<byte> pageRgba, double x, double y, out float heightM, out float coverage)
    {
        const int n = PageLayout.PageSize;
        double px = x - 0.5, py = y - 0.5;
        double fx0 = Math.Floor(px), fy0 = Math.Floor(py);
        double fx = px - fx0, fy = py - fy0;
        int x0 = Math.Clamp((int)fx0, 0, n - 1), y0 = Math.Clamp((int)fy0, 0, n - 1);
        int x1 = Math.Min(x0 + 1, n - 1), y1 = Math.Min(y0 + 1, n - 1);

        double c = 0, ch = 0, h = 0;
        Accumulate(pageRgba, x0, y0, (1 - fx) * (1 - fy), ref c, ref ch, ref h);
        Accumulate(pageRgba, x1, y0, fx * (1 - fy), ref c, ref ch, ref h);
        Accumulate(pageRgba, x0, y1, (1 - fx) * fy, ref c, ref ch, ref h);
        Accumulate(pageRgba, x1, y1, fx * fy, ref c, ref ch, ref h);
        coverage = (float)c;
        heightM = c > 0 ? (float)(ch / c) : (float)h;
    }

    private static void Accumulate(ReadOnlySpan<byte> page, int x, int y, double w, ref double c, ref double ch, ref double h)
    {
        uint code = HeightCodec.Read(page.Slice((y * PageLayout.PageSize + x) * PageLayout.BytesPerTexel, 4));
        double hi = HeightCodec.DecodeHeight(code);
        double ci = HeightCodec.DecodeCoverage(code);
        c += w * ci;
        ch += w * ci * hi;
        h += w * hi;
    }

    /// <summary>Texel coordinate in a page image (gutter included, centres at +0.5) of a face coordinate.</summary>
    public static double ImageCoord(double faceCoord, int level, int pageIndex) =>
        (faceCoord * (1L << level) - pageIndex) * PageLayout.PayloadSize + PageLayout.Gutter;
}
