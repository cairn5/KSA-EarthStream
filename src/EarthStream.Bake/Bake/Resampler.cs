using EarthStream.Core;

namespace EarthStream.Bake.Baking;

public enum FilterKernel
{
    /// <summary>Catmull-Rom, 4 x 4 taps (upsampling, footprint at most 1 source pixel).</summary>
    CatmullRom,

    /// <summary>Bilinear (each of the S x S sub-samples when downsampling).</summary>
    Bilinear,
}

/// <summary>
/// How one raster is sampled for one page: <c>resample.choose_filter</c> plus the file level and the window read.
/// </summary>
/// <param name="Sub">Sub-samples per texel axis (1 when upsampling).</param>
/// <param name="Mip">Ideal mip: sub-sample spacing at most one pixel of mip <c>2^Mip</c>.</param>
/// <param name="Kernel">Filter kernel.</param>
/// <param name="Footprint">Output texel size in source mip-0 pixels (largest axis).</param>
/// <param name="Level">File level read (0 = full resolution); the coarsest whose nominal decimation is at most 2^Mip.</param>
/// <param name="RowLo">Window rows [RowLo, RowHi) of that level, kernel margin included; may extend past the image.</param>
/// <param name="RowHi">Exclusive.</param>
/// <param name="ColLo">Window columns [ColLo, ColHi).</param>
/// <param name="ColHi">Exclusive.</param>
public readonly record struct BakePlan(int Sub, int Mip, FilterKernel Kernel, double Footprint, int Level, int RowLo, int RowHi, int ColLo, int ColHi)
{
    public int WindowWidth => ColHi - ColLo;
    public int WindowHeight => RowHi - RowLo;
}

/// <summary>
/// The filtering rule of <c>tools/baker/esbaker/resample.py</c>, on the source file's own levels, in premultiplied
/// linear RGBA (alpha = coverage):
/// <list type="bullet">
/// <item>f = output texel size in source mip-0 pixels (largest axis, from the control grid);</item>
/// <item>f &lt;= 1: one Catmull-Rom tap per texel on mip 0;</item>
/// <item>f &gt; 1, the offline rule (<see cref="ChooseFilter"/>, resample.choose_filter): S x S sub-samples per texel,
/// S = min(ceil f, maxSub), bilinear on the level whose pixels make the sub-sample spacing at most one pixel, averaged.</item>
/// <item>f &gt; 1, the on-demand rule (<see cref="ChooseFilterCoarse"/>, twin.choose_filter_coarse, what
/// <see cref="Plan"/> uses): the coarsest overview whose pixel is at most the texel, m = floor(log2 f), and
/// S = ceil(f / 2^m) (1 or 2) bilinear sub-samples on it. It reads 4-16x fewer source pixels than the offline rule
/// (which picks a level 2-4x finer than the texel), at the cost of a little more aliasing.</item>
/// </list>
/// Arithmetic is single precision for pixel values and double for coordinates, as numpy does it there.
/// </summary>
public static class Resampler
{
    /// <summary>Kernel margin around the window, in level pixels (resample.reproject).</summary>
    public const int Margin = 3;

    /// <summary>Premultiplied colour may reach alpha times this (bright sand can exceed reflectance 1).</summary>
    public const float ColourCeiling = 4.0f;

    /// <summary>resample.choose_filter: (sub, mip, kernel).</summary>
    public static (int Sub, int Mip, FilterKernel Kernel) ChooseFilter(double footprint, int maxSub)
    {
        if (footprint <= 1.0) return (1, 0, FilterKernel.CatmullRom);
        int sub = Math.Min(maxSub, (int)Math.Ceiling(footprint - 1e-9));
        double spacing = footprint / sub;
        int mip = spacing > 1.0 ? Math.Max(0, (int)Math.Ceiling(Math.Log2(spacing) - 1e-9)) : 0;
        return (sub, mip, FilterKernel.Bilinear);
    }

    /// <summary>Tests only (bytes-per-page and preview comparisons): <see cref="Plan"/> uses the offline rule instead.</summary>
    internal static bool UseOfflineRuleForTests;

    /// <summary>The on-demand rule: (sub, mip, kernel) with mip = floor(log2 f) and sub = ceil(f / 2^mip), at most maxSub.</summary>
    public static (int Sub, int Mip, FilterKernel Kernel) ChooseFilterCoarse(double footprint, int maxSub)
    {
        if (footprint <= 1.0) return (1, 0, FilterKernel.CatmullRom);
        int mip = Math.Max(0, (int)Math.Floor(Math.Log2(footprint) + 1e-9));
        int sub = Math.Min(maxSub, Math.Max(1, (int)Math.Ceiling(footprint / Math.Pow(2.0, mip) - 1e-9)));
        return (sub, mip, FilterKernel.Bilinear);
    }

    /// <summary>
    /// The coarsest level whose nominal decimation, round(log2(fullWidth / width)), is at most <paramref name="mip"/>.
    /// Nominal because overview sizes are rounded either way (GDAL: 5021 -> 2511; the 120 m mosaic: 5021 -> 2510).
    /// </summary>
    public static int LevelForMip(int fullWidth, IReadOnlyList<int> levelWidths, int mip)
    {
        int best = 0;
        for (int l = 0; l < levelWidths.Count; l++)
            if ((int)Math.Round(Math.Log2((double)fullWidth / levelWidths[l]), MidpointRounding.ToEven) <= mip) best = l;
        return best;
    }

    /// <summary>
    /// The plan for one raster on one page, or null when the page's window misses the level entirely
    /// (<c>resample.reproject</c>'s early return).
    /// </summary>
    public static BakePlan? Plan(RasterMapping m, int maxSub, int fullWidth, int fullHeight, IReadOnlyList<(int Width, int Height)> levels)
    {
        double fp = m.Footprint();
        var (sub, mip, kernel) = UseOfflineRuleForTests ? ChooseFilter(fp, maxSub) : ChooseFilterCoarse(fp, maxSub);
        int level = LevelForMip(fullWidth, levels.Select(l => l.Width).ToList(), mip);
        var (w, h) = levels[level];
        double sx = (double)w / fullWidth, sy = (double)h / fullHeight;
        double cMin = double.MaxValue, cMax = double.MinValue, rMin = double.MaxValue, rMax = double.MinValue;
        for (int i = 0; i < m.Col.Length; i++)
        {
            cMin = Math.Min(cMin, m.Col[i]); cMax = Math.Max(cMax, m.Col[i]);
            rMin = Math.Min(rMin, m.Row[i]); rMax = Math.Max(rMax, m.Row[i]);
        }
        if (!double.IsFinite(cMin + cMax + rMin + rMax)) return null;
        double cl = Math.Floor(cMin * sx) - Margin, ch = Math.Ceiling(cMax * sx) + Margin;
        double rl = Math.Floor(rMin * sy) - Margin, rh = Math.Ceiling(rMax * sy) + Margin;
        if (ch < 0 || rh < 0 || cl > w || rl > h) return null;
        if (ch - cl > int.MaxValue / 8 || rh - rl > int.MaxValue / 8) throw new InvalidOperationException($"window {ch - cl} x {rh - rl} level pixels");
        return new BakePlan(sub, mip, kernel, fp, level, (int)rl, (int)rh, (int)cl, (int)ch);
    }

    /// <summary>
    /// Premultiplied linear RGBA of one raster on the page, 256 x 256 x 4 floats, row-major (row 0 = smallest v), clamped
    /// as resample.reproject does: alpha into [0, 1], colour into [0, alpha * <see cref="ColourCeiling"/>].
    /// </summary>
    /// <param name="m">The raster's control-grid mapping.</param>
    /// <param name="plan">The plan from <see cref="Plan"/>.</param>
    /// <param name="window">Premultiplied RGBA of the plan's window, <c>[(row - RowLo) * width + (col - ColLo)] * 4</c>.</param>
    /// <param name="sx">Level width over full-resolution width.</param>
    /// <param name="sy">Level height over full-resolution height.</param>
    public static float[] Reproject(RasterMapping m, BakePlan plan, float[] window, double sx, double sy)
    {
        const int size = PageLayout.PageSize;
        int sub = plan.Sub, ww = plan.WindowWidth, wh = plan.WindowHeight;
        if (window.Length != ww * wh * 4) throw new ArgumentException("window does not match the plan", nameof(window));
        var (i0, f) = PageMapping.SampleIndex(sub);
        var outp = new float[size * size * 4];
        var acc = new float[4];
        var tap = new float[4];
        float count = sub * sub;
        for (int ty = 0; ty < size; ty++)
        {
            for (int tx = 0; tx < size; tx++)
            {
                Array.Clear(acc);
                for (int sy2 = 0; sy2 < sub; sy2++)
                {
                    int py = ty * sub + sy2;
                    for (int sx2 = 0; sx2 < sub; sx2++)
                    {
                        int px = tx * sub + sx2;
                        double col = RasterMapping.Interpolate(m.Col, i0[py], f[py], i0[px], f[px]);
                        double row = RasterMapping.Interpolate(m.Row, i0[py], f[py], i0[px], f[px]);
                        double x = col * sx - plan.ColLo - 0.5;
                        double y = row * sy - plan.RowLo - 0.5;
                        if (plan.Kernel == FilterKernel.Bilinear) Bilinear(window, ww, wh, x, y, tap);
                        else CatmullRom(window, ww, wh, x, y, tap);
                        for (int c = 0; c < 4; c++) acc[c] += tap[c];
                    }
                }
                int o = (ty * size + tx) * 4;
                float a = sub > 1 ? acc[3] / count : acc[3];
                a = Math.Clamp(a, 0f, 1f);
                for (int c = 0; c < 3; c++)
                {
                    float v = sub > 1 ? acc[c] / count : acc[c];
                    outp[o + c] = MathF.Min(MathF.Max(v, 0f), a * ColourCeiling);
                }
                outp[o + 3] = a;
            }
        }
        return outp;
    }

    private static int Index(int ww, int wh, int x, int y)
    {
        // The window has a 3-pixel margin, so taps never leave it; check anyway rather than read garbage.
        if ((uint)x >= (uint)ww || (uint)y >= (uint)wh) throw new InvalidOperationException($"tap ({x}, {y}) outside the {ww} x {wh} window");
        return (y * ww + x) * 4;
    }

    private static void Bilinear(float[] img, int ww, int wh, double x, double y, float[] outp)
    {
        double x0d = Math.Floor(x), y0d = Math.Floor(y);
        int x0 = (int)x0d, y0 = (int)y0d;
        float fx = (float)(x - x0d), fy = (float)(y - y0d);
        int i00 = Index(ww, wh, x0, y0), i01 = Index(ww, wh, x0 + 1, y0), i10 = Index(ww, wh, x0, y0 + 1), i11 = Index(ww, wh, x0 + 1, y0 + 1);
        float gx = 1 - fx, gy = 1 - fy;
        for (int c = 0; c < 4; c++)
        {
            float a = img[i00 + c] * gx + img[i01 + c] * fx;
            float b = img[i10 + c] * gx + img[i11 + c] * fx;
            outp[c] = a * gy + b * fy;
        }
    }

    /// <summary>Weights for taps at -1, 0, 1, 2 (resample._catmull_rom), in single precision.</summary>
    public static void CatmullRomWeights(float t, Span<float> w)
    {
        float t2 = t * t, t3 = t * t * t;
        w[0] = 0.5f * (-t3 + 2 * t2 - t);
        w[1] = 0.5f * (3 * t3 - 5 * t2 + 2);
        w[2] = 0.5f * (-3 * t3 + 4 * t2 + t);
        w[3] = 0.5f * (t3 - t2);
    }

    private static void CatmullRom(float[] img, int ww, int wh, double x, double y, float[] outp)
    {
        double x0d = Math.Floor(x), y0d = Math.Floor(y);
        int x0 = (int)x0d, y0 = (int)y0d;
        Span<float> wx = stackalloc float[4], wy = stackalloc float[4], rowsum = stackalloc float[4];
        CatmullRomWeights((float)(x - x0d), wx);
        CatmullRomWeights((float)(y - y0d), wy);
        for (int c = 0; c < 4; c++) outp[c] = 0;
        for (int j = 0; j < 4; j++)
        {
            rowsum.Clear();
            for (int i = 0; i < 4; i++)
            {
                int k = Index(ww, wh, x0 + i - 1, y0 + j - 1);
                for (int c = 0; c < 4; c++) rowsum[c] += img[k + c] * wx[i];
            }
            for (int c = 0; c < 4; c++) outp[c] += rowsum[c] * wy[j];
        }
    }
}
