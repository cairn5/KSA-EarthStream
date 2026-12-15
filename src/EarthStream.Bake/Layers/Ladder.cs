using EarthStream.Bake.Baking;
using EarthStream.Core;

namespace EarthStream.Bake.Layers;

/// <summary>
/// Data of one layer on a window of the fixed L11 texel grid of one cube face (about 26 m texels at face centre).
/// Global texel (i, j) of the face has its centre at u = (i + 0.5) / (240 * 2^11). Row-major, Width x Height,
/// starting at (<see cref="I0"/>, <see cref="J0"/>). Colour is straight display-linear.
/// </summary>
public sealed class LadderGrid(int face, int i0, int j0, int width, int height)
{
    public const int Level = 11;
    public static readonly int FaceTexels = PageLayout.PayloadSize << Level;

    public int Face { get; } = face;
    public int I0 { get; } = i0;
    public int J0 { get; } = j0;
    public int Width { get; } = width;
    public int Height { get; } = height;
    public float[] Rgb { get; } = new float[width * height * 3];
    public float[] Alpha { get; } = new float[width * height];

    /// <summary>Near-infrared water index where the layer has one (aerials), else 0 (treated as land).</summary>
    public float[] Ndwi { get; } = new float[width * height];

    /// <summary>1 where the land-cover map says water, else 0 (all 0 until filled: only the glint rule reads it).</summary>
    public float[] Water { get; } = new float[width * height];

    /// <summary>The L11 page keys whose payload overlaps the window (on this face).</summary>
    public IEnumerable<PageKey> Pages()
    {
        int n = 1 << Level;
        int px0 = Math.Max(I0, 0) / PageLayout.PayloadSize, px1 = Math.Min(I0 + Width - 1, FaceTexels - 1) / PageLayout.PayloadSize;
        int py0 = Math.Max(J0, 0) / PageLayout.PayloadSize, py1 = Math.Min(J0 + Height - 1, FaceTexels - 1) / PageLayout.PayloadSize;
        for (int py = py0; py <= Math.Min(py1, n - 1); py++)
            for (int px = px0; px <= Math.Min(px1, n - 1); px++)
                yield return new PageKey(Face, Level, px, py);
    }

    /// <summary>Copies a 256 x 256 page's payload into the window (straight colour, alpha, optional NDWI).</summary>
    public void Put(PageKey key, Func<int, (float R, float G, float B, float A, float Ndwi)> texel)
    {
        int baseI = key.X * PageLayout.PayloadSize - I0, baseJ = key.Y * PageLayout.PayloadSize - J0;
        for (int r = 0; r < PageLayout.PayloadSize; r++)
        {
            int y = baseJ + r;
            if ((uint)y >= (uint)Height) continue;
            for (int c = 0; c < PageLayout.PayloadSize; c++)
            {
                int x = baseI + c;
                if ((uint)x >= (uint)Width) continue;
                var t = texel((r + PageLayout.Gutter) * PageLayout.PageSize + c + PageLayout.Gutter);
                int o = y * Width + x;
                Rgb[o * 3] = t.R; Rgb[o * 3 + 1] = t.G; Rgb[o * 3 + 2] = t.B;
                Alpha[o] = t.A;
                Ndwi[o] = t.Ndwi;
            }
        }
    }

    /// <summary>Copies a 256 x 256 page's water mask into <see cref="Water"/>.</summary>
    public void PutWater(PageKey key, bool[] mask)
    {
        int baseI = key.X * PageLayout.PayloadSize - I0, baseJ = key.Y * PageLayout.PayloadSize - J0;
        for (int r = Math.Max(0, -baseJ); r < PageLayout.PayloadSize && baseJ + r < Height; r++)
            for (int c = Math.Max(0, -baseI); c < PageLayout.PayloadSize && baseI + c < Width; c++)
                Water[(baseJ + r) * Width + baseI + c] = mask[(r + PageLayout.Gutter) * PageLayout.PageSize + c + PageLayout.Gutter] ? 1f : 0f;
    }

    /// <summary>The L11 window around a page (L ≥ 11) with <paramref name="margin"/> L11 texels on every side.</summary>
    public static (int I0, int J0, int Width, int Height) WindowFor(PageKey key, int margin)
    {
        if (key.Level < Level) throw new ArgumentException("ladder pages are L11 or finer", nameof(key));
        double s = Math.Pow(2.0, Level - key.Level);
        // Texel centres of the page's columns 0 and 255 in L11 texel coordinates (centres at integers).
        double g0 = (key.X + (0.5 - PageLayout.Gutter) / PageLayout.PayloadSize) * s * PageLayout.PayloadSize - 0.5;
        double g1 = (key.X + (255.5 - PageLayout.Gutter) / PageLayout.PayloadSize) * s * PageLayout.PayloadSize - 0.5;
        double h0 = (key.Y + (0.5 - PageLayout.Gutter) / PageLayout.PayloadSize) * s * PageLayout.PayloadSize - 0.5;
        double h1 = (key.Y + (255.5 - PageLayout.Gutter) / PageLayout.PayloadSize) * s * PageLayout.PayloadSize - 0.5;
        int i0 = (int)Math.Floor(g0) - margin, i1 = (int)Math.Ceiling(g1) + margin;
        int j0 = (int)Math.Floor(h0) - margin, j1 = (int)Math.Ceiling(h1) + margin;
        return (i0, j0, i1 - i0 + 1, j1 - j0 + 1);
    }

    /// <summary>L11 texel coordinates (centres at integers, relative to the window) of a page's texel centres along one axis.</summary>
    public static double[] AxisCoords(PageKey key, bool alongU, int origin)
    {
        double s = Math.Pow(2.0, Level - key.Level);
        int p = alongU ? key.X : key.Y;
        var outp = new double[PageLayout.PageSize];
        for (int t = 0; t < PageLayout.PageSize; t++)
            outp[t] = (p + (t + 0.5 - PageLayout.Gutter) / PageLayout.PayloadSize) * s * PageLayout.PayloadSize - 0.5 - origin;
        return outp;
    }
}

/// <summary>
/// Ladder colour matching and footprint feather of one aerial source over the layer below it (design 10 §1b), on the
/// fixed L11 grid, so both are functions of ground position only and every level and gutter gets the same value:
/// <code>
///   G(p) = 1 + (clamp(LP[Y_below m] / LP[Y_x m], GMin, GMax) * hue_c - 1) * confidence      per channel c
///   hue_c = clamp(((LP[c_below m] / LP[c_x m]) / luminance ratio) ^ Chroma, 1 - ChromaClamp, 1 + ChromaClamp)
///   feather(p) = smoothstep(0, FeatherM, ground distance inside the source's L11 coverage)
/// </code>
/// LP is a Gaussian of <see cref="SigmaTexels"/> L11 texels (about 100 m), truncated at 3 sigma, on luminance with a
/// limited chroma correction. m: both layers opaque, the aerial's NIR says land, and (second pass) the texel's
/// luminance ratio is within <see cref="ChangedRatio"/> of the first-pass gain (changed ground: new buildings, a
/// newer photo than the satellite's). Confidence is the masked fraction of the low-pass over <see cref="FullSupport"/>,
/// so where the mask is thin (sea, changed ground) G falls back towards 1, which is the source's own colour.
/// <para>
/// Sun glint: aerial frames over water can be near white with a hard edge per frame (NAIP over the Indian River). There
/// the photo gives way to the layer below, through the same weight as the footprint edge:
/// <code>
///   feather *= 1 - water * smoothstep(GlintRatioLo, GlintRatioHi, X / B) * smoothstep(GlintLumaLo, GlintLumaHi, X - B)
/// </code>
/// X and B are the two layers' luminance, a small Gaussian over water texels only, so a bridge or a bright shore does
/// not count. Both tests are needed: dark water a little brighter in the photo is not glint. Glint texels are also left
/// out of the gain.
/// </para>
/// </summary>
public sealed class LadderField
{
    public const double SigmaTexels = 4.0;
    public const int Radius = 12;
    public const double GMin = 0.5, GMax = 2.0;
    public const double Chroma = 0.35, ChromaClamp = 0.08;
    public const double ChangedRatio = 1.5;
    public const double FullSupport = 0.3;
    public const double FeatherM = 250.0;
    public const double GlintRatioLo = 1.5, GlintRatioHi = 2.5;
    public const double GlintLumaLo = 0.03, GlintLumaHi = 0.08;
    public const double GlintSigmaTexels = 1.5;
    public const int GlintRadius = 5;

    /// <summary>L11 texels a window needs around the points it is sampled at: two passes of the low-pass plus the bilinear tap.</summary>
    public const int Margin = 2 * Radius + 4;

    private LadderField(LadderGrid grid, float[] gain, float[] feather, float[] confidence)
    {
        Grid = grid;
        Gain = gain;
        Feather = feather;
        Confidence = confidence;
    }

    public LadderGrid Grid { get; }

    /// <summary>Per texel and channel (3 per texel).</summary>
    public float[] Gain { get; }
    public float[] Feather { get; }
    public float[] Confidence { get; }

    /// <summary>Builds the field from the aerial's grid and the layer below's grid (same window).</summary>
    public static LadderField Build(LadderGrid x, LadderGrid below, double texelMetres)
    {
        int w = x.Width, h = x.Height, n = w * h;
        if (below.Width != w || below.Height != h || below.I0 != x.I0 || below.J0 != x.J0) throw new ArgumentException("windows differ");
        var yx = new float[n];
        var yb = new float[n];
        var m = new float[n];
        for (int i = 0; i < n; i++)
        {
            yx[i] = Luma(x.Rgb, i);
            yb[i] = Luma(below.Rgb, i);
            bool ok = x.Alpha[i] >= 0.99f && below.Alpha[i] >= 0.99f && x.Ndwi[i] < 0f && yx[i] > 0.003f && yb[i] > 0.003f
                      && !(below.Water[i] > 0f && IsBright(yx[i], yb[i]));
            m[i] = ok ? 1f : 0f;
        }
        // Pass 1: the plain ratio, only to find changed ground.
        var r0 = Ratio(yb, yx, m, w, h, out var w0);
        float lim = (float)Math.Log(ChangedRatio);
        var m2 = new float[n];
        for (int i = 0; i < n; i++)
        {
            if (m[i] == 0f) continue;
            if (w0[i] <= 1e-4f) { m2[i] = 1f; continue; }
            float d = MathF.Log(yb[i] / (yx[i] * r0[i]));
            m2[i] = MathF.Abs(d) < lim ? 1f : 0f;
        }
        // Pass 2: luminance and per-channel ratios on the cleaned mask.
        var rl = Ratio(yb, yx, m2, w, h, out var support);
        var rc = new float[3][];
        for (int c = 0; c < 3; c++)
        {
            var xb = new float[n];
            var xx = new float[n];
            for (int i = 0; i < n; i++) { xb[i] = below.Rgb[i * 3 + c]; xx[i] = x.Rgb[i * 3 + c]; }
            rc[c] = Ratio(xb, xx, m2, w, h, out _);
        }
        var gain = new float[n * 3];
        var conf = new float[n];
        for (int i = 0; i < n; i++)
        {
            float cf = (float)Math.Clamp(support[i] / FullSupport, 0.0, 1.0);
            conf[i] = cf;
            if (cf <= 0f) { gain[i * 3] = gain[i * 3 + 1] = gain[i * 3 + 2] = 1f; continue; }
            double gl = Math.Clamp(rl[i], GMin, GMax);
            for (int c = 0; c < 3; c++)
            {
                double hue = rl[i] > 0 ? rc[c][i] / rl[i] : 1.0;
                hue = Math.Clamp(Math.Pow(Math.Max(hue, 1e-6), Chroma), 1.0 - ChromaClamp, 1.0 + ChromaClamp);
                gain[i * 3 + c] = (float)(1.0 + (gl * hue - 1.0) * cf);
            }
        }
        // Feather: ground distance from each covered texel centre to the nearest uncovered one, less half a texel (the edge).
        var outside = new bool[n];
        for (int i = 0; i < n; i++) outside[i] = x.Alpha[i] < 0.5f;
        var dx = Enumerable.Repeat(texelMetres, h).ToArray();
        var dIn = GroundFields.DistanceTo(outside, w, h, texelMetres, dx);
        var feather = new float[n];
        for (int i = 0; i < n; i++)
            feather[i] = outside[i] ? 0f : GroundFields.Smoothstep(0.0, FeatherM, float.IsPositiveInfinity(dIn[i]) ? 1e9 : dIn[i] - 0.5 * texelMetres);
        var glint = Glint(x, below, yx, yb);
        if (glint != null)
            for (int i = 0; i < n; i++) feather[i] *= 1f - glint[i];
        return new LadderField(x, gain, feather, conf);
    }

    /// <summary>Whether one texel alone is bright enough over the layer below to be glint, were it water.</summary>
    private static bool IsBright(float yx, float yb) => yx - yb > GlintLumaLo && yx > yb * GlintRatioLo;

    /// <summary>Whether any texel of the window could be glint: only then is the land-cover map worth reading.</summary>
    public static bool MayGlint(LadderGrid x, LadderGrid below)
    {
        for (int i = 0; i < x.Alpha.Length; i++)
            if (x.Alpha[i] >= 0.5f && below.Alpha[i] >= 0.99f && IsBright(Luma(x.Rgb, i), Luma(below.Rgb, i))) return true;
        return false;
    }

    /// <summary>The glint weight per texel, or null when there is none.</summary>
    private static float[]? Glint(LadderGrid x, LadderGrid below, float[] yx, float[] yb)
    {
        int w = x.Width, h = x.Height, n = w * h;
        var m = new float[n];
        bool any = false;
        for (int i = 0; i < n; i++)
        {
            if (below.Water[i] <= 0f || x.Alpha[i] < 0.5f || below.Alpha[i] < 0.99f) continue;
            m[i] = 1f;
            any |= IsBright(yx[i], yb[i]);
        }
        if (!any) return null;
        var a = new float[n];
        var b = new float[n];
        for (int i = 0; i < n; i++) { a[i] = yx[i] * m[i]; b[i] = yb[i] * m[i]; }
        var la = GroundFields.Gaussian(a, w, h, GlintSigmaTexels, GlintRadius);
        var lb = GroundFields.Gaussian(b, w, h, GlintSigmaTexels, GlintRadius);
        var lm = GroundFields.Gaussian(m, w, h, GlintSigmaTexels, GlintRadius);
        var g = new float[n];
        for (int i = 0; i < n; i++)
        {
            if (m[i] == 0f || lm[i] < 1e-4f) continue;
            float mx = la[i] / lm[i], mb = lb[i] / lm[i];
            g[i] = GroundFields.Smoothstep(GlintRatioLo, GlintRatioHi, mx / MathF.Max(mb, 1e-4f)) * GroundFields.Smoothstep(GlintLumaLo, GlintLumaHi, mx - mb);
        }
        return g;
    }

    /// <summary>LP[num m] / LP[den m] where defined (else 1), and LP[m] as the support.</summary>
    private static float[] Ratio(float[] num, float[] den, float[] m, int w, int h, out float[] support)
    {
        int n = num.Length;
        var a = new float[n];
        var b = new float[n];
        for (int i = 0; i < n; i++) { a[i] = num[i] * m[i]; b[i] = den[i] * m[i]; }
        var la = GroundFields.Gaussian(a, w, h, SigmaTexels, Radius);
        var lb = GroundFields.Gaussian(b, w, h, SigmaTexels, Radius);
        support = GroundFields.Gaussian(m, w, h, SigmaTexels, Radius);
        var r = new float[n];
        for (int i = 0; i < n; i++) r[i] = support[i] > 1e-4f && lb[i] > 1e-7f ? la[i] / lb[i] : 1f;
        return r;
    }

    private static float Luma(float[] rgb, int i) => 0.2126f * rgb[i * 3] + 0.7152f * rgb[i * 3 + 1] + 0.0722f * rgb[i * 3 + 2];

    /// <summary>Gain (3 per texel) and feather of a page's texels, sampled bilinearly from the field.</summary>
    public (float[] Gain, float[] Feather) ForPage(PageKey key)
    {
        if (key.Face != Grid.Face) throw new ArgumentException("other face", nameof(key));
        var xs = LadderGrid.AxisCoords(key, true, Grid.I0);
        var ys = LadderGrid.AxisCoords(key, false, Grid.J0);
        const int size = PageLayout.PageSize;
        var g = new float[size * size * 3];
        var f = new float[size * size];
        int w = Grid.Width, h = Grid.Height;
        var ch = new float[w * h];
        for (int c = 0; c < 3; c++)
        {
            for (int i = 0; i < w * h; i++) ch[i] = Gain[i * 3 + c];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++) g[(y * size + x) * 3 + c] = GroundFields.Bilinear(ch, w, h, xs[x], ys[y]);
        }
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++) f[y * size + x] = GroundFields.Bilinear(Feather, w, h, xs[x], ys[y]);
        return (g, f);
    }

    /// <summary>Gain at one L11 texel of the window (tests, reports).</summary>
    public (float R, float G, float B) GainAt(int i, int j)
    {
        int o = ((j - Grid.J0) * Grid.Width + (i - Grid.I0)) * 3;
        return (Gain[o], Gain[o + 1], Gain[o + 2]);
    }
}
