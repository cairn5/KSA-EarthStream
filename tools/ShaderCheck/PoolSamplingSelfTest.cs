using EarthStream.Core;
using EarthStream.Gpu;

namespace EarthStream.ShaderCheck;

/// <summary>
/// Offline check of the page-pool read in EarthStream.glsl (EsSamplePool / EsPoolTap): replays the tap placement,
/// LOD choice and clamp in fp32 for a wide spread of footprints and page positions, and proves that no bilinear
/// footprint on either blended mip leaves the 256² page image. A footprint that left it would wrap through the
/// REPEAT sampler to the far edge of the image, i.e. to another part of the planet (report bug 2: seams at page
/// borders). The same samples are also run through a model of the previous hardware path (textureGrad, aniso 8)
/// to show the test reaches the cases that used to overrun.
/// </summary>
internal static class PoolSamplingSelfTest
{
    private const int Size = PageLayout.PageSize;

    public static void Run(Action<bool, string> check)
    {
        Constants(check);
        Replay(check);
        CatmullRom(check);
    }

    private static void Constants(Action<bool, string> check)
    {
        bool ok = PoolSampling.MaxLod == PoolSampling.Mips - 1
                  && PoolSampling.GutterAtMip(PoolSampling.MaxLod) >= 1
                  && Size >> PoolSampling.MaxLod >= 2 * PoolSampling.GutterAtMip(PoolSampling.MaxLod) + 1
                  && VtGpuPoolMips == PoolSampling.Mips;
        check(ok, $"pool sampling constants: {PoolSampling.Mips} mips, max lod {PoolSampling.MaxLod}, gutter {PoolSampling.GutterAtMip(PoolSampling.MaxLod)} texel(s) at the max lod (>= 1)");
    }

    // VtGpu itself needs game types; its PoolMips is defined as PoolSampling.Mips, so the constant is the same one.
    private const int VtGpuPoolMips = PoolSampling.Mips;

    /// <summary>One tap as EsPoolTap places it: mip-0 texel position after the clamp, and whether the clamp moved it.</summary>
    public readonly record struct Tap(float X, float Y, bool Moved, float UnclampedX, float UnclampedY);

    /// <summary>fp32 replay of EsSamplePool's tap placement and LOD, statement by statement.</summary>
    public static int Taps(float cx, float cy, float gxX, float gxY, float gyX, float gyY, Span<Tap> taps, out float lod)
    {
        float lx = MathF.Sqrt(gxX * gxX + gxY * gxY), ly = MathF.Sqrt(gyX * gyX + gyY * gyY);
        float majorX = lx >= ly ? gxX : gyX, majorY = lx >= ly ? gxY : gyY;
        float majorLen = MathF.Max(lx, ly);
        float minorLen = MathF.Min(lx, ly);
        float n = Math.Clamp(MathF.Ceiling(majorLen / MathF.Max(minorLen, 1e-6f)), 1f, PoolSampling.MaxAnisoTaps);
        lod = Math.Clamp(MathF.Log2(MathF.Max(majorLen / n, 1e-6f)), 0f, PoolSampling.MaxLod);

        int count = 0;
        for (int i = 0; i < PoolSampling.MaxAnisoTaps; i++)
        {
            if (i >= n)
                break;
            float t = (i + 0.5f) / n - 0.5f;
            float px = cx + majorX * t, py = cy + majorY * t;
            float reach = TapReach(lod);
            // GLSL clamp(x, lo, hi) = min(max(x, lo), hi)
            float qx = MathF.Min(MathF.Max(px, reach), Size - reach);
            float qy = MathF.Min(MathF.Max(py, reach), Size - reach);
            taps[count++] = new Tap(qx, qy, qx != px || qy != py, px, py);
        }
        return count;
    }

    /// <summary>EsPoolTapReach: half a texel of mip ceil(lod), in mip-0 texels.</summary>
    public static float TapReach(float lod) => 0.5f * MathF.Pow(2f, MathF.Ceiling(lod));

    /// <summary>True if a bilinear tap at mip-0 position p, read on mip m, touches only texels inside the image.</summary>
    private static bool InsideAtMip(double p, int mip)
    {
        double x = p / (1 << mip);       // position in mip-m texels
        int size = Size >> mip;
        return x - 0.5 >= 0 && x + 0.5 <= size;
    }

    private static void Replay(Action<bool, string> check)
    {
        var rng = new Random(2026_12_13);
        Span<Tap> taps = stackalloc Tap[PoolSampling.MaxAnisoTaps];
        int samples = 0, tapCount = 0, outside = 0, lodTooCoarse = 0, payloadTapMoved = 0, clamped = 0, oldOverruns = 0;
        double worstMove = 0;

        for (int i = 0; i < 200_000; i++)
        {
            // Centre: the fragment's position in the page's payload (EsPoolCoord), including both payload edges.
            double lu = i % 50 == 0 ? 0.0 : i % 50 == 1 ? 1.0 - 1e-7 : rng.NextDouble();
            double lv = i % 47 == 0 ? 0.0 : i % 47 == 1 ? 1.0 - 1e-7 : rng.NextDouble();
            float cx = (float)(PageLayout.Gutter + lu * PageLayout.PayloadSize);
            float cy = (float)(PageLayout.Gutter + lv * PageLayout.PayloadSize);

            // Footprint: major axis 1/16 .. 512 mip-0 texels (magnified pages up to the L5 clamp seen from orbit with
            // a +4 level bias), anisotropy 1:1 .. 64:1, any orientation.
            double major = Math.Pow(2, -4 + rng.NextDouble() * 13);
            double ratio = Math.Pow(2, rng.NextDouble() * 6);
            double angle = rng.NextDouble() * Math.PI;
            float axX = (float)(Math.Cos(angle) * major), axY = (float)(Math.Sin(angle) * major);
            float bxX = (float)(-Math.Sin(angle) * major / ratio), bxY = (float)(Math.Cos(angle) * major / ratio);
            bool swap = (i & 1) == 1; // the major axis may arrive as either derivative
            int n = swap
                ? Taps(cx, cy, bxX, bxY, axX, axY, taps, out float lod)
                : Taps(cx, cy, axX, axY, bxX, bxY, taps, out lod);

            samples++;
            int lowMip = (int)MathF.Floor(lod), highMip = (int)MathF.Ceiling(lod);
            if (highMip > PoolSampling.MaxLod || PoolSampling.GutterAtMip(highMip) < 1)
                lodTooCoarse++;
            for (int k = 0; k < n; k++)
            {
                Tap tap = taps[k];
                tapCount++;
                if (!InsideAtMip(tap.X, lowMip) || !InsideAtMip(tap.Y, lowMip) || !InsideAtMip(tap.X, highMip) || !InsideAtMip(tap.Y, highMip))
                    outside++;
                if (tap.Moved)
                {
                    clamped++;
                    worstMove = Math.Max(worstMove, Math.Max(Math.Abs(tap.X - tap.UnclampedX), Math.Abs(tap.Y - tap.UnclampedY)));
                }
                bool inPayload = tap.UnclampedX >= PageLayout.Gutter && tap.UnclampedX <= Size - PageLayout.Gutter
                                 && tap.UnclampedY >= PageLayout.Gutter && tap.UnclampedY <= Size - PageLayout.Gutter;
                if (inPayload && tap.Moved)
                    payloadTapMoved++;
            }

            if (OldPathOverruns(cx, cy, axX, axY, (float)(major / ratio)))
                oldOverruns++;
        }

        check(outside == 0 && lodTooCoarse == 0,
            $"pool read replay ({samples} footprints, {tapCount} taps): {outside} bilinear footprints leave the page image, "
            + $"{lodTooCoarse} reads coarser than mip {PoolSampling.MaxLod} (gutter >= 1 texel there)");
        check(payloadTapMoved == 0,
            $"pool read replay: taps centred on the payload are never moved by the clamp ({payloadTapMoved} moved; "
            + $"{clamped} taps pushed past the gutter by long footprints were clamped, by at most {worstMove:F1} texels)");
        check(oldOverruns > 0,
            $"the same footprints through the old textureGrad/aniso-8 path: {oldOverruns} of {samples} reached past the gutter "
            + "(so this replay covers the seam cases)");
    }

    /// <summary>
    /// A model of the previous read: textureGrad through linearRepeatSampler (aniso 8, 4 mips). The hardware takes up
    /// to 8 probes spread along the major axis and filters each bilinearly (trilinearly) at log2(major / probes).
    /// True if that footprint reaches outside the 256² image on either axis.
    /// </summary>
    private static bool OldPathOverruns(float cx, float cy, float majorX, float majorY, float minorLen)
    {
        float majorLen = MathF.Sqrt(majorX * majorX + majorY * majorY);
        float n = Math.Clamp(MathF.Ceiling(majorLen / MathF.Max(minorLen, 1e-6f)), 1f, 8f);
        float lod = Math.Clamp(MathF.Log2(MathF.Max(majorLen / n, 1e-6f)), 0f, PoolSampling.Mips - 1);
        float spread = (n - 1) / (2 * n); // outermost probe offset along the major axis, as a fraction of it
        float reach = 0.5f * MathF.Pow(2f, MathF.Ceiling(lod));
        float ex = MathF.Abs(majorX) * spread + reach, ey = MathF.Abs(majorY) * spread + reach;
        return cx - ex < 0 || cx + ex > Size || cy - ey < 0 || cy + ey > Size;
    }

    /// <summary>
    /// fp32 replay of EsPoolCatmullRom: the 9 bilinear taps reproduce cubic convolution (a = -0.5) on a random image
    /// (checked against the 16-tap direct form), reproduce a linear ramp exactly, and every tap's bilinear footprint
    /// stays inside the 256² image for any centre on the payload.
    /// </summary>
    private static void CatmullRom(Action<bool, string> check)
    {
        var rng = new Random(5);
        var img = new float[Size, Size];
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
                img[y, x] = (float)rng.NextDouble();

        static float Bilinear(float[,] im, float px, float py)
        {
            float x = px - 0.5f, y = py - 0.5f;
            int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
            float fx = x - x0, fy = y - y0;
            float a = im[y0, x0] * (1 - fx) + im[y0, x0 + 1] * fx;
            float b = im[y0 + 1, x0] * (1 - fx) + im[y0 + 1, x0 + 1] * fx;
            return a * (1 - fy) + b * fy;
        }

        static (float W0, float W1, float W2, float W3) Weights(float f) =>
            (f * (-0.5f + f * (1f - 0.5f * f)), 1f + f * f * (-2.5f + 1.5f * f), f * (0.5f + f * (2f - 1.5f * f)), f * f * (-0.5f + 0.5f * f));

        double worstDirect = 0, worstRamp = 0;
        bool inside = true;
        for (int s = 0; s < 20_000; s++)
        {
            float cx = 8f + (float)rng.NextDouble() * 240f, cy = 8f + (float)rng.NextDouble() * 240f;
            float px = cx - 0.5f, py = cy - 0.5f;
            float ix = MathF.Floor(px), iy = MathF.Floor(py);
            var wx = Weights(px - ix);
            var wy = Weights(py - iy);
            float[] tx = [ix - 0.5f, ix + 0.5f + wx.W2 / (wx.W1 + wx.W2), ix + 2.5f];
            float[] ty = [iy - 0.5f, iy + 0.5f + wy.W2 / (wy.W1 + wy.W2), iy + 2.5f];
            float[] kx = [wx.W0, wx.W1 + wx.W2, wx.W3];
            float[] ky = [wy.W0, wy.W1 + wy.W2, wy.W3];
            float sum = 0, ramp = 0;
            for (int j = 0; j < 3; j++)
                for (int i = 0; i < 3; i++)
                {
                    float reach = TapReach(0f);
                    float qx = MathF.Min(MathF.Max(tx[i], reach), Size - reach);
                    float qy = MathF.Min(MathF.Max(ty[j], reach), Size - reach);
                    inside &= qx - 0.5f >= 0 && qx + 0.5f <= Size && qy - 0.5f >= 0 && qy + 0.5f <= Size && qx == tx[i] && qy == ty[j];
                    sum += Bilinear(img, qx, qy) * kx[i] * ky[j];
                    ramp += (2f * qx + 3f * qy) * kx[i] * ky[j]; // bilinear of a linear ramp is the ramp itself
                }
            // Direct 16-tap cubic convolution.
            float direct = 0;
            float[] dwx = [wx.W0, wx.W1, wx.W2, wx.W3], dwy = [wy.W0, wy.W1, wy.W2, wy.W3];
            for (int j = 0; j < 4; j++)
                for (int i = 0; i < 4; i++)
                    direct += img[(int)iy - 1 + j, (int)ix - 1 + i] * dwx[i] * dwy[j];
            worstDirect = Math.Max(worstDirect, Math.Abs(sum - direct));
            worstRamp = Math.Max(worstRamp, Math.Abs(ramp - (2f * cx + 3f * cy)));
        }
        check(inside && worstDirect < 1e-4 && worstRamp < 2e-3,
            $"Catmull-Rom magnification (20000 centres): 9-tap form = 16-tap cubic convolution (worst {worstDirect:E1}), "
            + $"linear ramp exact (worst {worstRamp:E1}), all taps inside the page image without clamping");
    }
}
