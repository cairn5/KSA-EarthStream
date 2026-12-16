using System.Numerics;

namespace EarthStream.Bake.Tiff;

/// <summary>
/// VP8 key-frame decoder for lossy WebP (RFC 6386; tables from its reference decoder, <see cref="Vp8Tables"/>), written
/// to give libwebp's output exactly, since GDAL and Pillow decode with libwebp: prediction from unfiltered neighbours
/// with libwebp's edge values (127 above the frame, 129 left of it, the above-right replicated at the right edge), the
/// loop filter over the whole frame afterwards in macroblock order, and libwebp's fancy chroma upsampling and 14-bit
/// YUV to RGB. Inter frames are refused (WebP has none). Returns ARGB with alpha 255.
/// </summary>
internal static class Vp8
{
    private static ReadOnlySpan<byte> Zigzag => [0, 1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15];
    private static ReadOnlySpan<byte> Bands => [0, 1, 2, 3, 6, 4, 5, 6, 6, 6, 6, 6, 6, 6, 6, 7, 0];
    private static ReadOnlySpan<byte> Cat3 => [173, 148, 140];
    private static ReadOnlySpan<byte> Cat4 => [176, 155, 140, 135];
    private static ReadOnlySpan<byte> Cat5 => [180, 157, 141, 134, 130];
    private static ReadOnlySpan<byte> Cat6 => [254, 254, 243, 230, 196, 177, 153, 140, 133, 130, 129];

    // RFC 6386 b_mode_tree; modes B_DC, B_TM, B_VE, B_HE, B_LD, B_RD, B_VR, B_VL, B_HD, B_HU = 0..9.
    private static ReadOnlySpan<sbyte> BModeTree => [-0, 2, -1, 4, -2, 6, 8, 12, -3, 10, -5, -6, -4, 14, -7, 16, -8, -9];
    private const int BDc = 0, BTm = 1, BVe = 2, BHe = 3, BLd = 4, BRd = 5, BVr = 6, BVl = 7, BHd = 8, BHu = 9;
    private const int DcPred = 0, VPred = 1, HPred = 2, TmPred = 3;

    /// <summary>The boolean entropy decoder of RFC 6386 section 7, renormalising several bits at a time.</summary>
    private sealed class BoolDecoder
    {
        private readonly byte[] _d;
        private int _pos;
        private readonly int _end;
        private int _value, _range = 255, _bitCount;

        public BoolDecoder(byte[] d, int start, int length)
        {
            _d = d; _pos = start; _end = start + Math.Max(0, length);
            _value = (Next() << 8) | Next();
        }

        private int Next() => _pos < _end ? _d[_pos++] : 0;

        public int Get(int prob)
        {
            int split = 1 + (((_range - 1) * prob) >> 8), bigSplit = split << 8, bit;
            if (_value >= bigSplit) { bit = 1; _range -= split; _value -= bigSplit; }
            else { bit = 0; _range = split; }
            if (_range < 128)
            {
                int shift = BitOperations.LeadingZeroCount((uint)_range) - 24;
                _value <<= shift; _range <<= shift; _bitCount += shift;
                if (_bitCount >= 8) { _bitCount -= 8; _value |= Next() << _bitCount; }
            }
            return bit;
        }

        public int Bit() => Get(128);
        public int Literal(int bits) { int v = 0; while (bits-- > 0) v = (v << 1) | Bit(); return v; }
        public int Signed(int bits) { int v = Literal(bits); return Bit() != 0 ? -v : v; }
        public int MaybeSigned(int bits) => Bit() != 0 ? Signed(bits) : 0;
    }

    private struct Filter { public int Limit, ILevel, HevThresh; public bool Inner; }

    public static uint[] Decode(ReadOnlySpan<byte> chunk, out int width, out int height)
    {
        if (chunk.Length < 10) throw new InvalidDataException("WebP: VP8 frame too short");
        var data = chunk.ToArray();
        int tag = data[0] | (data[1] << 8) | (data[2] << 16);
        if ((tag & 1) != 0) throw new InvalidDataException("WebP: VP8 inter frame");
        if (((tag >> 1) & 7) > 3) throw new InvalidDataException("WebP: VP8 profile");
        int part0 = tag >> 5;
        if (data[3] != 0x9d || data[4] != 0x01 || data[5] != 0x2a) throw new InvalidDataException("WebP: bad VP8 start code");
        width = (data[6] | (data[7] << 8)) & 0x3fff;
        height = (data[8] | (data[9] << 8)) & 0x3fff;
        if (width == 0 || height == 0) throw new InvalidDataException("WebP: empty VP8 frame");
        if (10 + part0 > data.Length) throw new InvalidDataException("WebP: VP8 first partition truncated");
        var br = new BoolDecoder(data, 10, part0);

        br.Bit(); // colour space
        br.Bit(); // clamping type: libwebp always clamps
        // Segmentation (9.3)
        bool useSegment = br.Bit() != 0, updateMap = false, absolute = false;
        var segQuant = new int[4]; var segFilter = new int[4]; var segProbs = new[] { 255, 255, 255 };
        if (useSegment)
        {
            updateMap = br.Bit() != 0;
            if (br.Bit() != 0)
            {
                absolute = br.Bit() != 0;
                for (int s = 0; s < 4; s++) segQuant[s] = br.MaybeSigned(7);
                for (int s = 0; s < 4; s++) segFilter[s] = br.MaybeSigned(6);
            }
            if (updateMap) for (int i = 0; i < 3; i++) segProbs[i] = br.Bit() != 0 ? br.Literal(8) : 255;
        }
        // Loop filter (9.6)
        bool simple = br.Bit() != 0;
        int level = br.Literal(6), sharpness = br.Literal(3);
        bool useLfDelta = br.Bit() != 0;
        var refDelta = new int[4]; var modeDelta = new int[4];
        if (useLfDelta && br.Bit() != 0)
        {
            for (int i = 0; i < 4; i++) if (br.Bit() != 0) refDelta[i] = br.Signed(6);
            for (int i = 0; i < 4; i++) if (br.Bit() != 0) modeDelta[i] = br.Signed(6);
        }
        // Token partitions (9.5)
        int numParts = 1 << br.Literal(2);
        int partStart = 10 + part0, sizesLen = 3 * (numParts - 1);
        if (partStart + sizesLen > data.Length) throw new InvalidDataException("WebP: VP8 partition table truncated");
        var parts = new BoolDecoder[numParts];
        int p = partStart + sizesLen;
        for (int i = 0; i < numParts; i++)
        {
            int size = i < numParts - 1
                ? data[partStart + 3 * i] | (data[partStart + 3 * i + 1] << 8) | (data[partStart + 3 * i + 2] << 16)
                : data.Length - p;
            if (p + size > data.Length) size = data.Length - p; // libwebp tolerates a short last partition
            parts[i] = new BoolDecoder(data, p, size);
            p += size;
        }
        // Quantisers (9.6, libwebp's VP8ParseQuant)
        int baseQ = br.Literal(7);
        int dqY1Dc = br.MaybeSigned(4), dqY2Dc = br.MaybeSigned(4), dqY2Ac = br.MaybeSigned(4), dqUvDc = br.MaybeSigned(4), dqUvAc = br.MaybeSigned(4);
        var quant = new int[4, 6]; // y1 dc, y1 ac, y2 dc, y2 ac, uv dc, uv ac
        for (int s = 0; s < 4; s++)
        {
            int q = useSegment ? segQuant[s] + (absolute ? 0 : baseQ) : baseQ;
            quant[s, 0] = Vp8Tables.DcQ[Clip(q + dqY1Dc, 127)];
            quant[s, 1] = Vp8Tables.AcQ[Clip(q, 127)];
            quant[s, 2] = Vp8Tables.DcQ[Clip(q + dqY2Dc, 127)] * 2;
            quant[s, 3] = Math.Max(8, Vp8Tables.AcQ[Clip(q + dqY2Ac, 127)] * 101581 >> 16);
            quant[s, 4] = Vp8Tables.DcQ[Clip(q + dqUvDc, 117)];
            quant[s, 5] = Vp8Tables.AcQ[Clip(q + dqUvAc, 127)];
        }
        br.Bit(); // refresh_entropy_probs: meaningless for a single key frame
        // Coefficient probabilities (13.4)
        var proba = new byte[4 * 8 * 3 * 11];
        for (int i = 0; i < proba.Length; i++)
            proba[i] = br.Get(Vp8Tables.CoeffUpdateProbs[i]) != 0 ? (byte)br.Literal(8) : Vp8Tables.DefaultCoeffProbs[i];
        bool useSkip = br.Bit() != 0;
        int skipProb = useSkip ? br.Literal(8) : 0;

        // Filter strengths per segment and i4x4 (libwebp PrecomputeFilterStrengths).
        int filterType = level == 0 ? 0 : simple ? 1 : 2;
        var strengths = new Filter[4, 2];
        for (int s = 0; s < 4; s++)
        {
            int baseLevel = useSegment ? segFilter[s] + (absolute ? 0 : level) : level;
            for (int i4 = 0; i4 <= 1; i4++)
            {
                int lv = baseLevel;
                if (useLfDelta) { lv += refDelta[0]; if (i4 == 1) lv += modeDelta[0]; }
                lv = lv < 0 ? 0 : lv > 63 ? 63 : lv;
                if (lv > 0)
                {
                    int il = lv;
                    if (sharpness > 0)
                    {
                        il >>= sharpness > 4 ? 2 : 1;
                        if (il > 9 - sharpness) il = 9 - sharpness;
                    }
                    if (il < 1) il = 1;
                    strengths[s, i4] = new Filter { ILevel = il, Limit = 2 * lv + il, HevThresh = lv >= 40 ? 2 : lv >= 15 ? 1 : 0, Inner = i4 == 1 };
                }
                else strengths[s, i4] = new Filter { Limit = 0, Inner = i4 == 1 };
            }
        }

        int mbw = (width + 15) >> 4, mbh = (height + 15) >> 4;
        // Planes with a border: row 0 is "above the frame" (127), column 0 "left of it" (129, corner 127); four spare
        // luma columns on the right hold the replicated above-right of the last macroblock column.
        int ys = mbw * 16 + 5, uvs = mbw * 8 + 1;
        var Y = new byte[ys * (mbh * 16 + 1)];
        var U = new byte[uvs * (mbh * 8 + 1)];
        var V = new byte[uvs * (mbh * 8 + 1)];
        InitBorder(Y, ys, mbh * 16); InitBorder(U, uvs, mbh * 8); InitBorder(V, uvs, mbh * 8);

        var filters = new Filter[mbw * mbh];
        var topNz = new byte[mbw * 9];
        var leftNz = new byte[9];
        var topModes = new byte[mbw * 4];
        var leftModes = new byte[4];
        var coeffs = new short[384];
        var dc = new short[16];
        var modes = new byte[16];
        Span<byte> top = stackalloc byte[9];   // top[0] is the above-left, top[1..8] the eight above
        Span<byte> left = stackalloc byte[4];

        for (int mby = 0; mby < mbh; mby++)
        {
            leftNz.AsSpan().Clear();
            leftModes.AsSpan().Clear();
            var tokens = parts[mby & (numParts - 1)];
            for (int mbx = 0; mbx < mbw; mbx++)
            {
                // Macroblock header (19.3).
                int segment = updateMap ? (br.Get(segProbs[0]) == 0 ? br.Get(segProbs[1]) : 2 + br.Get(segProbs[2])) : 0;
                bool skip = useSkip && br.Get(skipProb) != 0;
                bool i4x4 = br.Get(145) == 0;
                int ymode = 0;
                if (!i4x4)
                {
                    ymode = br.Get(156) != 0 ? (br.Get(128) != 0 ? TmPred : HPred) : (br.Get(163) != 0 ? VPred : DcPred);
                    byte ctx = ymode switch { DcPred => BDc, VPred => BVe, HPred => BHe, _ => BTm };
                    for (int i = 0; i < 4; i++) { topModes[mbx * 4 + i] = ctx; leftModes[i] = ctx; }
                }
                else
                {
                    for (int y = 0; y < 4; y++)
                    {
                        int l = leftModes[y];
                        for (int x = 0; x < 4; x++)
                        {
                            int a = topModes[mbx * 4 + x];
                            int probs = (a * 10 + l) * 9, i = 0;
                            while ((i = BModeTree[i + br.Get(Vp8Tables.KfBModeProbs[probs + (i >> 1)])]) > 0) { }
                            l = -i;
                            topModes[mbx * 4 + x] = (byte)l;
                            modes[y * 4 + x] = (byte)l;
                        }
                        leftModes[y] = (byte)l;
                    }
                }
                int uvmode = br.Get(142) == 0 ? DcPred : br.Get(114) == 0 ? VPred : br.Get(183) != 0 ? TmPred : HPred;

                // Residuals (13, libwebp ParseResiduals).
                coeffs.AsSpan().Clear();
                var tn = topNz.AsSpan(mbx * 9, 9);
                bool nonZero = false;
                if (!skip)
                {
                    int first, type;
                    if (!i4x4)
                    {
                        dc.AsSpan().Clear();
                        int nz = Coeffs(tokens, proba, 1, tn[8] + leftNz[8], quant[segment, 2], quant[segment, 3], 0, dc, 0);
                        tn[8] = leftNz[8] = (byte)(nz > 0 ? 1 : 0);
                        if (nz > 1) Wht(dc, coeffs);
                        else { int dc0 = (dc[0] + 3) >> 3; for (int i = 0; i < 256; i += 16) coeffs[i] = (short)dc0; }
                        first = 1; type = 0;
                    }
                    else { first = 0; type = 3; }
                    for (int y = 0; y < 4; y++)
                    {
                        int l = leftNz[y];
                        for (int x = 0; x < 4; x++)
                        {
                            int o = (y * 4 + x) * 16;
                            int nz = Coeffs(tokens, proba, type, l + tn[x], quant[segment, 0], quant[segment, 1], first, coeffs, o);
                            l = nz > first ? 1 : 0;
                            tn[x] = (byte)l;
                            if (nz > 1 || coeffs[o] != 0) nonZero = true;
                        }
                        leftNz[y] = (byte)l;
                    }
                    for (int ch = 4; ch < 8; ch += 2)
                    {
                        for (int y = 0; y < 2; y++)
                        {
                            int l = leftNz[ch + y];
                            for (int x = 0; x < 2; x++)
                            {
                                int o = 256 + ((ch - 4) * 2 + y * 2 + x) * 16;
                                int nz = Coeffs(tokens, proba, 2, l + tn[ch + x], quant[segment, 4], quant[segment, 5], 0, coeffs, o);
                                l = nz > 0 ? 1 : 0;
                                tn[ch + x] = (byte)l;
                                if (nz > 1 || coeffs[o] != 0) nonZero = true;
                            }
                            leftNz[ch + y] = (byte)l;
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < 8; i++) tn[i] = leftNz[i] = 0;
                    if (!i4x4) tn[8] = leftNz[8] = 0;
                }
                bool skipped = skip || !nonZero;
                if (filterType > 0)
                {
                    var f = strengths[segment, i4x4 ? 1 : 0];
                    f.Inner |= !skipped;
                    filters[mby * mbw + mbx] = f;
                }

                // Reconstruction (12, 14): luma.
                int x0 = 1 + mbx * 16, y0 = 1 + mby * 16;
                if (!i4x4)
                {
                    Predict16(Y, ys, x0, y0, ymode, mbx, mby, 16);
                    for (int b = 0; b < 16; b++) AddBlock(coeffs, b * 16, Y, ys, x0 + (b & 3) * 4, y0 + (b >> 2) * 4);
                }
                else
                {
                    // The above-right of the macroblock: the next macroblock's bottom row above, replicated at the right edge.
                    int ar = (y0 - 1) * ys + x0 + 16;
                    if (mby > 0 && mbx == mbw - 1) for (int i = 0; i < 4; i++) Y[ar + i] = Y[ar - 1];
                    for (int b = 0; b < 16; b++)
                    {
                        int bx = x0 + (b & 3) * 4, by = y0 + (b >> 2) * 4;
                        int row = (by - 1) * ys;
                        for (int i = 0; i < 5; i++) top[i] = Y[row + bx - 1 + i];
                        if ((b & 3) == 3) for (int i = 0; i < 4; i++) top[5 + i] = Y[ar + i];
                        else for (int i = 0; i < 4; i++) top[5 + i] = Y[row + bx + 4 + i];
                        for (int i = 0; i < 4; i++) left[i] = Y[(by + i) * ys + bx - 1];
                        Predict4(Y, ys, bx, by, modes[b], top, left);
                        AddBlock(coeffs, b * 16, Y, ys, bx, by);
                    }
                }
                // Chroma.
                int cx = 1 + mbx * 8, cy = 1 + mby * 8;
                Predict16(U, uvs, cx, cy, uvmode, mbx, mby, 8);
                Predict16(V, uvs, cx, cy, uvmode, mbx, mby, 8);
                for (int b = 0; b < 4; b++)
                {
                    AddBlock(coeffs, 256 + b * 16, U, uvs, cx + (b & 1) * 4, cy + (b >> 1) * 4);
                    AddBlock(coeffs, 320 + b * 16, V, uvs, cx + (b & 1) * 4, cy + (b >> 1) * 4);
                }
            }
        }

        if (filterType > 0)
            for (int mby = 0; mby < mbh; mby++)
                for (int mbx = 0; mbx < mbw; mbx++)
                    LoopFilter(filters[mby * mbw + mbx], filterType == 1, Y, ys, U, V, uvs, mbx, mby);

        return ToArgb(Y, ys, U, V, uvs, width, height);
    }

    private static int Clip(int v, int max) => v < 0 ? 0 : v > max ? max : v;
    private static byte Clip8(int v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : v);

    private static void InitBorder(byte[] plane, int stride, int rows)
    {
        plane.AsSpan(0, stride).Fill(127);
        for (int y = 1; y <= rows; y++) plane[y * stride] = 129;
    }

    // ---- tokens -----------------------------------------------------------------------------------------------------

    private static int ProbIndex(int type, int band, int ctx) => ((type * 8 + band) * 3 + ctx) * 11;

    /// <summary>One block's tokens from position <paramref name="n"/>, dequantised into zigzag order (libwebp GetCoeffs). Returns the position after the last token read: <paramref name="n"/> if the block is empty.</summary>
    private static int Coeffs(BoolDecoder br, byte[] proba, int type, int ctx, int dcq, int acq, int n, short[] dst, int off)
    {
        int p = ProbIndex(type, Bands[n], ctx);
        for (; n < 16; ++n)
        {
            if (br.Get(proba[p]) == 0) return n; // end of block
            while (br.Get(proba[p + 1]) == 0)    // zeros
            {
                if (++n == 16) return 16;
                p = ProbIndex(type, Bands[n], 0);
            }
            int v;
            if (br.Get(proba[p + 2]) == 0) { v = 1; p = ProbIndex(type, Bands[n + 1], 1); }
            else { v = LargeValue(br, proba, p); p = ProbIndex(type, Bands[n + 1], 2); }
            dst[off + Zigzag[n]] = (short)((br.Bit() != 0 ? -v : v) * (n > 0 ? acq : dcq));
        }
        return 16;
    }

    private static int LargeValue(BoolDecoder br, byte[] proba, int p)
    {
        if (br.Get(proba[p + 3]) == 0)
            return br.Get(proba[p + 4]) == 0 ? 2 : 3 + br.Get(proba[p + 5]);
        if (br.Get(proba[p + 6]) == 0)
        {
            if (br.Get(proba[p + 7]) == 0) return 5 + br.Get(159);
            int v = 7 + 2 * br.Get(165);
            return v + br.Get(145);
        }
        int bit1 = br.Get(proba[p + 8]);
        int bit0 = br.Get(proba[p + 9 + bit1]);
        int cat = 2 * bit1 + bit0;
        var tab = cat switch { 0 => Cat3, 1 => Cat4, 2 => Cat5, _ => Cat6 };
        int x = 0;
        foreach (var pr in tab) x += x + br.Get(pr);
        return x + 3 + (8 << cat);
    }

    // ---- transforms -------------------------------------------------------------------------------------------------

    /// <summary>Inverse Walsh-Hadamard of the Y2 block into the DC of the 16 luma blocks (libwebp TransformWHT).</summary>
    private static void Wht(short[] input, short[] coeffs)
    {
        Span<int> t = stackalloc int[16];
        for (int i = 0; i < 4; i++)
        {
            int a0 = input[i] + input[12 + i], a1 = input[4 + i] + input[8 + i];
            int a2 = input[4 + i] - input[8 + i], a3 = input[i] - input[12 + i];
            t[i] = a0 + a1; t[8 + i] = a0 - a1; t[4 + i] = a3 + a2; t[12 + i] = a3 - a2;
        }
        for (int i = 0; i < 4; i++)
        {
            int dc = t[i * 4] + 3;
            int a0 = dc + t[3 + i * 4], a1 = t[1 + i * 4] + t[2 + i * 4];
            int a2 = t[1 + i * 4] - t[2 + i * 4], a3 = dc - t[3 + i * 4];
            int o = i * 64;
            coeffs[o] = (short)((a0 + a1) >> 3);
            coeffs[o + 16] = (short)((a3 + a2) >> 3);
            coeffs[o + 32] = (short)((a0 - a1) >> 3);
            coeffs[o + 48] = (short)((a3 - a2) >> 3);
        }
    }

    private static int Mul1(int a) => ((a * 20091) >> 16) + a;
    private static int Mul2(int a) => (a * 35468) >> 16;

    /// <summary>Inverse DCT of one 4x4 block added to the prediction (libwebp TransformOne); nothing for an empty block.</summary>
    private static void AddBlock(short[] c, int o, byte[] plane, int stride, int x0, int y0)
    {
        bool any = false;
        for (int i = 0; i < 16; i++) if (c[o + i] != 0) { any = true; break; }
        if (!any) return;
        Span<int> t = stackalloc int[16];
        for (int i = 0; i < 4; i++)
        {
            int a = c[o + i] + c[o + 8 + i], b = c[o + i] - c[o + 8 + i];
            int cc = Mul2(c[o + 4 + i]) - Mul1(c[o + 12 + i]);
            int d = Mul1(c[o + 4 + i]) + Mul2(c[o + 12 + i]);
            t[i * 4] = a + d; t[i * 4 + 1] = b + cc; t[i * 4 + 2] = b - cc; t[i * 4 + 3] = a - d;
        }
        for (int i = 0; i < 4; i++)
        {
            int dc = t[i] + 4;
            int a = dc + t[8 + i], b = dc - t[8 + i];
            int cc = Mul2(t[4 + i]) - Mul1(t[12 + i]);
            int d = Mul1(t[4 + i]) + Mul2(t[12 + i]);
            int r = (y0 + i) * stride + x0;
            plane[r] = Clip8(plane[r] + ((a + d) >> 3));
            plane[r + 1] = Clip8(plane[r + 1] + ((b + cc) >> 3));
            plane[r + 2] = Clip8(plane[r + 2] + ((b - cc) >> 3));
            plane[r + 3] = Clip8(plane[r + 3] + ((a - d) >> 3));
        }
    }

    // ---- prediction -------------------------------------------------------------------------------------------------

    /// <summary>16x16 luma or 8x8 chroma prediction (12.2); DC without the missing edge as libwebp's CheckMode.</summary>
    private static void Predict16(byte[] p, int s, int x0, int y0, int mode, int mbx, int mby, int n)
    {
        int above = (y0 - 1) * s + x0;
        switch (mode)
        {
            case DcPred:
            {
                int sum = 0, shift = n == 16 ? 3 : 2, dcv;
                if (mbx > 0 && mby > 0)
                {
                    for (int i = 0; i < n; i++) sum += p[above + i] + p[(y0 + i) * s + x0 - 1];
                    dcv = (sum + n) >> (shift + 2);
                }
                else if (mby > 0) { for (int i = 0; i < n; i++) sum += p[above + i]; dcv = (sum + (n >> 1)) >> (shift + 1); }
                else if (mbx > 0) { for (int i = 0; i < n; i++) sum += p[(y0 + i) * s + x0 - 1]; dcv = (sum + (n >> 1)) >> (shift + 1); }
                else dcv = 128;
                for (int y = 0; y < n; y++) p.AsSpan((y0 + y) * s + x0, n).Fill((byte)dcv);
                break;
            }
            case VPred:
                for (int y = 0; y < n; y++) Array.Copy(p, above, p, (y0 + y) * s + x0, n);
                break;
            case HPred:
                for (int y = 0; y < n; y++) p.AsSpan((y0 + y) * s + x0, n).Fill(p[(y0 + y) * s + x0 - 1]);
                break;
            default:
            {
                int tl = p[above - 1];
                for (int y = 0; y < n; y++)
                {
                    int r = (y0 + y) * s + x0, l = p[r - 1] - tl;
                    for (int x = 0; x < n; x++) p[r + x] = Clip8(p[above + x] + l);
                }
                break;
            }
        }
    }

    private static byte Avg3(int a, int b, int c) => (byte)((a + 2 * b + c + 2) >> 2);
    private static byte Avg2(int a, int b) => (byte)((a + b + 1) >> 1);

    /// <summary>4x4 sub-block prediction (12.3). <paramref name="t"/>: above-left then the eight above; <paramref name="l"/>: the four left.</summary>
    private static void Predict4(byte[] p, int s, int x0, int y0, int mode, ReadOnlySpan<byte> t, ReadOnlySpan<byte> l)
    {
        Span<byte> d = stackalloc byte[16];
        int X = t[0], A = t[1], B = t[2], C = t[3], D = t[4], E = t[5], F = t[6], G = t[7], H = t[8];
        int I = l[0], J = l[1], K = l[2], L = l[3];
        switch (mode)
        {
            case BDc:
            {
                int dcv = (A + B + C + D + I + J + K + L + 4) >> 3;
                d.Fill((byte)dcv);
                break;
            }
            case BTm:
                for (int y = 0; y < 4; y++) for (int x = 0; x < 4; x++) d[y * 4 + x] = Clip8(t[1 + x] + l[y] - X);
                break;
            case BVe:
            {
                byte v0 = Avg3(X, A, B), v1 = Avg3(A, B, C), v2 = Avg3(B, C, D), v3 = Avg3(C, D, E);
                for (int y = 0; y < 4; y++) { d[y * 4] = v0; d[y * 4 + 1] = v1; d[y * 4 + 2] = v2; d[y * 4 + 3] = v3; }
                break;
            }
            case BHe:
            {
                byte h0 = Avg3(X, I, J), h1 = Avg3(I, J, K), h2 = Avg3(J, K, L), h3 = Avg3(K, L, L);
                d[..4].Fill(h0); d[4..8].Fill(h1); d[8..12].Fill(h2); d[12..].Fill(h3);
                break;
            }
            case BRd:
                d[12] = Avg3(J, K, L);
                d[13] = d[8] = Avg3(I, J, K);
                d[14] = d[9] = d[4] = Avg3(X, I, J);
                d[15] = d[10] = d[5] = d[0] = Avg3(A, X, I);
                d[11] = d[6] = d[1] = Avg3(B, A, X);
                d[7] = d[2] = Avg3(C, B, A);
                d[3] = Avg3(D, C, B);
                break;
            case BLd:
                d[0] = Avg3(A, B, C);
                d[1] = d[4] = Avg3(B, C, D);
                d[2] = d[5] = d[8] = Avg3(C, D, E);
                d[3] = d[6] = d[9] = d[12] = Avg3(D, E, F);
                d[7] = d[10] = d[13] = Avg3(E, F, G);
                d[11] = d[14] = Avg3(F, G, H);
                d[15] = Avg3(G, H, H);
                break;
            case BVr:
                d[0] = d[9] = Avg2(X, A);
                d[1] = d[10] = Avg2(A, B);
                d[2] = d[11] = Avg2(B, C);
                d[3] = Avg2(C, D);
                d[12] = Avg3(K, J, I);
                d[8] = Avg3(J, I, X);
                d[4] = d[13] = Avg3(I, X, A);
                d[5] = d[14] = Avg3(X, A, B);
                d[6] = d[15] = Avg3(A, B, C);
                d[7] = Avg3(B, C, D);
                break;
            case BVl:
                d[0] = Avg2(A, B);
                d[1] = d[8] = Avg2(B, C);
                d[2] = d[9] = Avg2(C, D);
                d[3] = d[10] = Avg2(D, E);
                d[4] = Avg3(A, B, C);
                d[5] = d[12] = Avg3(B, C, D);
                d[6] = d[13] = Avg3(C, D, E);
                d[7] = d[14] = Avg3(D, E, F);
                d[11] = Avg3(E, F, G);
                d[15] = Avg3(F, G, H);
                break;
            case BHd:
                d[0] = d[6] = Avg2(I, X);
                d[4] = d[10] = Avg2(J, I);
                d[8] = d[14] = Avg2(K, J);
                d[12] = Avg2(L, K);
                d[3] = Avg3(A, B, C);
                d[2] = Avg3(X, A, B);
                d[1] = d[7] = Avg3(I, X, A);
                d[5] = d[11] = Avg3(J, I, X);
                d[9] = d[15] = Avg3(K, J, I);
                d[13] = Avg3(L, K, J);
                break;
            default: // BHu
                d[0] = Avg2(I, J);
                d[2] = d[4] = Avg2(J, K);
                d[6] = d[8] = Avg2(K, L);
                d[1] = Avg3(I, J, K);
                d[3] = d[5] = Avg3(J, K, L);
                d[7] = d[9] = Avg3(K, L, L);
                d[10] = d[11] = d[12] = d[13] = d[14] = d[15] = (byte)L;
                break;
        }
        for (int y = 0; y < 4; y++) d.Slice(y * 4, 4).CopyTo(p.AsSpan((y0 + y) * s + x0, 4));
    }

    // ---- loop filter (15, libwebp dsp/dec.c) ------------------------------------------------------------------------

    private static int SClip1(int v) => v < -128 ? -128 : v > 127 ? 127 : v;   // [-1020, 1020] -> [-128, 127]
    private static int SClip2(int v) => v < -16 ? -16 : v > 15 ? 15 : v;       // [-112, 112] -> [-16, 15]

    private static void DoFilter2(byte[] p, int i, int step)
    {
        int p1 = p[i - 2 * step], p0 = p[i - step], q0 = p[i], q1 = p[i + step];
        int a = 3 * (q0 - p0) + SClip1(p1 - q1);
        int a1 = SClip2((a + 4) >> 3), a2 = SClip2((a + 3) >> 3);
        p[i - step] = Clip8(p0 + a2);
        p[i] = Clip8(q0 - a1);
    }

    private static void DoFilter4(byte[] p, int i, int step)
    {
        int p1 = p[i - 2 * step], p0 = p[i - step], q0 = p[i], q1 = p[i + step];
        int a = 3 * (q0 - p0);
        int a1 = SClip2((a + 4) >> 3), a2 = SClip2((a + 3) >> 3), a3 = (a1 + 1) >> 1;
        p[i - 2 * step] = Clip8(p1 + a3);
        p[i - step] = Clip8(p0 + a2);
        p[i] = Clip8(q0 - a1);
        p[i + step] = Clip8(q1 - a3);
    }

    private static void DoFilter6(byte[] p, int i, int step)
    {
        int p2 = p[i - 3 * step], p1 = p[i - 2 * step], p0 = p[i - step];
        int q0 = p[i], q1 = p[i + step], q2 = p[i + 2 * step];
        int a = SClip1(3 * (q0 - p0) + SClip1(p1 - q1));
        int a1 = (27 * a + 63) >> 7, a2 = (18 * a + 63) >> 7, a3 = (9 * a + 63) >> 7;
        p[i - 3 * step] = Clip8(p2 + a3);
        p[i - 2 * step] = Clip8(p1 + a2);
        p[i - step] = Clip8(p0 + a1);
        p[i] = Clip8(q0 - a1);
        p[i + step] = Clip8(q1 - a2);
        p[i + 2 * step] = Clip8(q2 - a3);
    }

    private static bool Hev(byte[] p, int i, int step, int thresh) =>
        Math.Abs(p[i - 2 * step] - p[i - step]) > thresh || Math.Abs(p[i + step] - p[i]) > thresh;

    private static bool NeedsFilter(byte[] p, int i, int step, int t) =>
        4 * Math.Abs(p[i - step] - p[i]) + Math.Abs(p[i - 2 * step] - p[i + step]) <= t;

    private static bool NeedsFilter2(byte[] p, int i, int step, int t, int it)
    {
        int p3 = p[i - 4 * step], p2 = p[i - 3 * step], p1 = p[i - 2 * step], p0 = p[i - step];
        int q0 = p[i], q1 = p[i + step], q2 = p[i + 2 * step], q3 = p[i + 3 * step];
        if (4 * Math.Abs(p0 - q0) + Math.Abs(p1 - q1) > t) return false;
        return Math.Abs(p3 - p2) <= it && Math.Abs(p2 - p1) <= it && Math.Abs(p1 - p0) <= it
            && Math.Abs(q3 - q2) <= it && Math.Abs(q2 - q1) <= it && Math.Abs(q1 - q0) <= it;
    }

    /// <summary>Filters <paramref name="size"/> pixels along an edge: <paramref name="h"/> across it, <paramref name="v"/> along it; 6-tap on macroblock edges, 4-tap inside.</summary>
    private static void FilterLoop(byte[] p, int i, int h, int v, int size, int thresh, int ithresh, int hevThresh, bool mbEdge)
    {
        int t2 = 2 * thresh + 1;
        for (int k = 0; k < size; k++, i += v)
        {
            if (!NeedsFilter2(p, i, h, t2, ithresh)) continue;
            if (Hev(p, i, h, hevThresh)) DoFilter2(p, i, h);
            else if (mbEdge) DoFilter6(p, i, h);
            else DoFilter4(p, i, h);
        }
    }

    private static void SimpleLoop(byte[] p, int i, int h, int v, int thresh)
    {
        int t2 = 2 * thresh + 1;
        for (int k = 0; k < 16; k++, i += v) if (NeedsFilter(p, i, h, t2)) DoFilter2(p, i, h);
    }

    private static void LoopFilter(Filter f, bool simple, byte[] Y, int ys, byte[] U, byte[] V, int uvs, int mbx, int mby)
    {
        int limit = f.Limit;
        if (limit == 0) return;
        int y0 = (1 + mby * 16) * ys + 1 + mbx * 16;
        if (simple)
        {
            if (mbx > 0) SimpleLoop(Y, y0, 1, ys, limit + 4);
            if (f.Inner) for (int k = 4; k < 16; k += 4) SimpleLoop(Y, y0 + k, 1, ys, limit);
            if (mby > 0) SimpleLoop(Y, y0, ys, 1, limit + 4);
            if (f.Inner) for (int k = 4; k < 16; k += 4) SimpleLoop(Y, y0 + k * ys, ys, 1, limit);
            return;
        }
        int c0 = (1 + mby * 8) * uvs + 1 + mbx * 8, il = f.ILevel, hev = f.HevThresh;
        if (mbx > 0)
        {
            FilterLoop(Y, y0, 1, ys, 16, limit + 4, il, hev, true);
            FilterLoop(U, c0, 1, uvs, 8, limit + 4, il, hev, true);
            FilterLoop(V, c0, 1, uvs, 8, limit + 4, il, hev, true);
        }
        if (f.Inner)
        {
            for (int k = 4; k < 16; k += 4) FilterLoop(Y, y0 + k, 1, ys, 16, limit, il, hev, false);
            FilterLoop(U, c0 + 4, 1, uvs, 8, limit, il, hev, false);
            FilterLoop(V, c0 + 4, 1, uvs, 8, limit, il, hev, false);
        }
        if (mby > 0)
        {
            FilterLoop(Y, y0, ys, 1, 16, limit + 4, il, hev, true);
            FilterLoop(U, c0, uvs, 1, 8, limit + 4, il, hev, true);
            FilterLoop(V, c0, uvs, 1, 8, limit + 4, il, hev, true);
        }
        if (f.Inner)
        {
            for (int k = 4; k < 16; k += 4) FilterLoop(Y, y0 + k * ys, ys, 1, 16, limit, il, hev, false);
            FilterLoop(U, c0 + 4 * uvs, uvs, 1, 8, limit, il, hev, false);
            FilterLoop(V, c0 + 4 * uvs, uvs, 1, 8, limit, il, hev, false);
        }
    }

    // ---- colour (libwebp yuv.h, upsampling.c) -----------------------------------------------------------------------

    private static int YuvClip(int v) => (v & ~16383) == 0 ? v >> 6 : v < 0 ? 0 : 255;
    private static int MultHi(int v, int c) => (v * c) >> 8;

    private static uint Rgb(int y, int u, int v)
    {
        int yy = MultHi(y, 19077);
        int r = YuvClip(yy + MultHi(v, 26149) - 14234);
        int g = YuvClip(yy - MultHi(u, 6419) - MultHi(v, 13320) + 8708);
        int b = YuvClip(yy + MultHi(u, 33050) - 17685);
        return 0xff000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
    }

    /// <summary>
    /// Fancy upsampling: each luma row takes chroma from its nearer chroma row (weight 3) and the other neighbour
    /// (weight 1, clamped at the edges), and the same 9-3-3-1 pattern across columns, exactly as libwebp's
    /// UpsampleRgbaLinePair computes it.
    /// </summary>
    private static uint[] ToArgb(byte[] Y, int ys, byte[] U, byte[] V, int uvs, int w, int h)
    {
        var o = new uint[w * h];
        int uvh = (h + 1) >> 1, last = (w - 1) >> 1;
        for (int y = 0; y < h; y++)
        {
            int near = y >> 1, far = (y & 1) != 0 ? near + 1 : near - 1;
            far = far < 0 ? 0 : far >= uvh ? uvh - 1 : far;
            int ry = (1 + y) * ys + 1, rn = (1 + near) * uvs + 1, rf = (1 + far) * uvs + 1, ro = y * w;
            int nu = U[rn], nv = V[rn], fu = U[rf], fv = V[rf];
            o[ro] = Rgb(Y[ry], (3 * nu + fu + 2) >> 2, (3 * nv + fv + 2) >> 2);
            for (int x = 1; x <= last; x++)
            {
                int nu1 = U[rn + x], nv1 = V[rn + x], fu1 = U[rf + x], fv1 = V[rf + x];
                // near/far play libwebp's top/current roles symmetrically: (tl, t) = (near[x-1], near[x]), (l, cur) = (far[x-1], far[x]).
                int avgU = nu + nu1 + fu + fu1 + 8, avgV = nv + nv1 + fv + fv1 + 8;
                int d12u = (avgU + 2 * (nu1 + fu)) >> 3, d12v = (avgV + 2 * (nv1 + fv)) >> 3;
                int d03u = (avgU + 2 * (nu + fu1)) >> 3, d03v = (avgV + 2 * (nv + fv1)) >> 3;
                o[ro + 2 * x - 1] = Rgb(Y[ry + 2 * x - 1], (d12u + nu) >> 1, (d12v + nv) >> 1);
                if (2 * x < w) o[ro + 2 * x] = Rgb(Y[ry + 2 * x], (d03u + nu1) >> 1, (d03v + nv1) >> 1);
                nu = nu1; nv = nv1; fu = fu1; fv = fv1;
            }
            if ((w & 1) == 0 && w > 1) o[ro + w - 1] = Rgb(Y[ry + w - 1], (3 * nu + fu + 2) >> 2, (3 * nv + fv + 2) >> 2);
        }
        return o;
    }
}
