namespace EarthStream.Bake.Tiff;

/// <summary>
/// WebP lossless (VP8L) image streams, written from RFC 9649 ("WebP Image Format", sections 3-5): transforms (predictor,
/// colour, subtract-green, colour indexing), colour cache, meta prefix codes, LZ77 backward references. Used for VP8L
/// chunks and for losslessly compressed ALPH chunks (the header-less form, alpha in green); the container is in
/// <see cref="WebP"/>. LINZ's nz-imagery COGs are RGBA WebP, lossless at full resolution (gap aerials, 15 Dec).
/// </summary>
internal static class WebPLossless
{
    /// <summary>Decodes a VP8L chunk body (signature, size, image stream) to ARGB pixels.</summary>
    public static uint[] Decode(ReadOnlySpan<byte> vp8l, out int width, out int height)
    {
        var br = new BitReader(vp8l);
        if (br.Read(8) != 0x2f) throw new InvalidDataException("WebP: bad VP8L signature");
        width = (int)br.Read(14) + 1;
        height = (int)br.Read(14) + 1;
        br.Read(1); // alpha_is_used: a hint only
        if (br.Read(3) != 0) throw new InvalidDataException("WebP: unknown VP8L version");
        return DecodeStream(ref br, width, height);
    }

    /// <summary>Decodes a header-less image stream of a known size (an ALPH chunk with compression 1) to ARGB pixels.</summary>
    public static uint[] DecodeHeaderless(ReadOnlySpan<byte> data, int width, int height)
    {
        var br = new BitReader(data);
        return DecodeStream(ref br, width, height);
    }

    // ---- bit reader (LSB first) -----------------------------------------------------------------------------------

    private ref struct BitReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _d = data;
        private ulong _buf;
        private int _n;
        private int _pos;

        private void Fill()
        {
            while (_n <= 56)
            {
                ulong b = _pos < _d.Length ? _d[_pos] : 0UL;
                _pos++;
                _buf |= b << _n;
                _n += 8;
            }
        }

        public uint Peek(int bits)
        {
            if (_n < bits) Fill();
            return (uint)(_buf & ((1UL << bits) - 1));
        }

        public void Skip(int bits) { _buf >>= bits; _n -= bits; }

        public uint Read(int bits)
        {
            if (bits == 0) return 0;
            uint v = Peek(bits);
            Skip(bits);
            return v;
        }

        /// <summary>Bytes consumed beyond the end of the data (a corrupt stream reads zeros; checked at the end).</summary>
        public readonly bool Overrun => _pos - _n / 8 > _d.Length + 8;
    }

    // ---- prefix (Huffman) codes ----------------------------------------------------------------------------------

    private const int MaxCodeLength = 15, FastBits = 10;

    /// <summary>A canonical prefix code: a 10-bit lookup table and a slow canonical walk for longer codes.</summary>
    private sealed class PrefixCode
    {
        private readonly ushort[] _fast = new ushort[1 << FastBits]; // symbol << 4 | length; 0 = not in the table
        private readonly int[] _count = new int[MaxCodeLength + 1];
        private readonly int[] _sorted;
        private readonly int _single = -1;

        public PrefixCode(int[] lengths)
        {
            int nonZero = 0, last = 0;
            for (int s = 0; s < lengths.Length; s++)
                if (lengths[s] > 0) { nonZero++; last = s; _count[lengths[s]]++; }
            if (nonZero == 0) throw new InvalidDataException("WebP: empty prefix code");
            _sorted = new int[nonZero];
            if (nonZero == 1) { _single = last; return; }
            // Canonical codes (as DEFLATE): shorter first, then by symbol.
            var next = new int[MaxCodeLength + 2];
            int code = 0, left = 1;
            for (int len = 1; len <= MaxCodeLength; len++)
            {
                left = (left << 1) - _count[len];
                if (left < 0) throw new InvalidDataException("WebP: over-subscribed prefix code");
                next[len] = code;
                code = (code + _count[len]) << 1;
            }
            var offs = new int[MaxCodeLength + 2];
            for (int len = 1; len <= MaxCodeLength; len++) offs[len + 1] = offs[len] + _count[len];
            for (int s = 0; s < lengths.Length; s++)
            {
                int len = lengths[s];
                if (len == 0) continue;
                _sorted[offs[len]++] = s;
                int c = next[len]++;
                if (len > FastBits) continue;
                int rev = Reverse(c, len);
                for (int k = rev; k < 1 << FastBits; k += 1 << len) _fast[k] = (ushort)(s << 4 | len);
            }
        }

        private static int Reverse(int c, int len)
        {
            int r = 0;
            for (int i = 0; i < len; i++) { r = r << 1 | (c & 1); c >>= 1; }
            return r;
        }

        public int Read(ref BitReader br)
        {
            if (_single >= 0) return _single;
            uint bits = br.Peek(MaxCodeLength);
            int e = _fast[bits & ((1 << FastBits) - 1)];
            if (e != 0) { br.Skip(e & 15); return e >> 4; }
            // Canonical walk (puff.c): the first bit read is the code's most significant bit.
            int code = 0, first = 0, index = 0;
            for (int len = 1; len <= MaxCodeLength; len++)
            {
                code |= (int)(bits >> (len - 1)) & 1;
                int count = _count[len];
                if (code - count < first) { br.Skip(len); return _sorted[index + (code - first)]; }
                index += count;
                first = (first + count) << 1;
                code <<= 1;
            }
            throw new InvalidDataException("WebP: bad prefix code");
        }
    }

    private static readonly int[] CodeLengthOrder = [17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];

    private static PrefixCode ReadPrefixCode(ref BitReader br, int alphabet)
    {
        var lengths = new int[alphabet];
        if (br.Read(1) == 1)
        {
            // Simple code: one or two symbols.
            int num = (int)br.Read(1) + 1;
            int firstBits = br.Read(1) == 1 ? 8 : 1;
            int s0 = (int)br.Read(firstBits);
            if (s0 >= alphabet) throw new InvalidDataException("WebP: symbol out of range");
            lengths[s0] = 1;
            if (num == 2)
            {
                int s1 = (int)br.Read(8);
                if (s1 >= alphabet) throw new InvalidDataException("WebP: symbol out of range");
                lengths[s1] = 1;
            }
            return new PrefixCode(lengths);
        }
        var clLengths = new int[19];
        int numCl = 4 + (int)br.Read(4);
        for (int i = 0; i < numCl; i++) clLengths[CodeLengthOrder[i]] = (int)br.Read(3);
        var cl = new PrefixCode(clLengths);
        int maxSymbol = alphabet;
        if (br.Read(1) == 1)
        {
            int nbits = 2 + 2 * (int)br.Read(3);
            maxSymbol = 2 + (int)br.Read(nbits);
            if (maxSymbol > alphabet) throw new InvalidDataException("WebP: max_symbol beyond the alphabet");
        }
        int sym = 0, prev = 8;
        while (sym < alphabet)
        {
            if (maxSymbol-- == 0) break;
            int c = cl.Read(ref br);
            if (c < 16)
            {
                lengths[sym++] = c;
                if (c != 0) prev = c;
                continue;
            }
            int repeat, value;
            switch (c)
            {
                case 16: repeat = 3 + (int)br.Read(2); value = prev; break;
                case 17: repeat = 3 + (int)br.Read(3); value = 0; break;
                default: repeat = 11 + (int)br.Read(7); value = 0; break;
            }
            if (sym + repeat > alphabet) throw new InvalidDataException("WebP: code lengths overrun");
            for (int i = 0; i < repeat; i++) lengths[sym++] = value;
        }
        return new PrefixCode(lengths);
    }

    private sealed class Group(PrefixCode green, PrefixCode red, PrefixCode blue, PrefixCode alpha, PrefixCode dist)
    {
        public readonly PrefixCode Green = green, Red = red, Blue = blue, Alpha = alpha, Dist = dist;
    }

    // ---- image streams -------------------------------------------------------------------------------------------

    private enum TransformType { Predictor = 0, Colour = 1, SubtractGreen = 2, ColourIndexing = 3 }

    private sealed record Transform(TransformType Type, int Width, int Height, int Bits, uint[] Data);

    private static uint[] DecodeStream(ref BitReader br, int width, int height)
    {
        var transforms = new List<Transform>();
        int xsize = width;
        int seenMask = 0;
        while (br.Read(1) == 1)
        {
            var type = (TransformType)br.Read(2);
            if ((seenMask & (1 << (int)type)) != 0) throw new InvalidDataException("WebP: transform used twice");
            seenMask |= 1 << (int)type;
            switch (type)
            {
                case TransformType.Predictor:
                case TransformType.Colour:
                {
                    int bits = (int)br.Read(3) + 2;
                    int bw = DivRoundUp(xsize, bits), bh = DivRoundUp(height, bits);
                    var data = DecodeImage(ref br, bw, bh, false);
                    transforms.Add(new Transform(type, xsize, height, bits, data));
                    break;
                }
                case TransformType.SubtractGreen:
                    transforms.Add(new Transform(type, xsize, height, 0, []));
                    break;
                default:
                {
                    int size = (int)br.Read(8) + 1;
                    var table = DecodeImage(ref br, size, 1, false);
                    for (int i = 1; i < size; i++) table[i] = AddPixels(table[i], table[i - 1]);
                    int bits = size <= 2 ? 3 : size <= 4 ? 2 : size <= 16 ? 1 : 0;
                    transforms.Add(new Transform(type, xsize, height, bits, table));
                    xsize = DivRoundUp(xsize, bits);
                    break;
                }
            }
        }
        var img = DecodeImage(ref br, xsize, height, true);
        if (br.Overrun) throw new InvalidDataException("WebP: stream ends early");
        for (int i = transforms.Count - 1; i >= 0; i--) img = Inverse(transforms[i], img);
        return img;
    }

    private static int DivRoundUp(int n, int bits) => (n + (1 << bits) - 1) >> bits;

    /// <summary>One entropy-coded image (RFC 9649 5.2): the ARGB image when <paramref name="top"/>, else a sub-image (transform data, entropy image, colour table).</summary>
    private static uint[] DecodeImage(ref BitReader br, int w, int h, bool top)
    {
        int cacheBits = 0;
        if (br.Read(1) == 1)
        {
            cacheBits = (int)br.Read(4);
            if (cacheBits is < 1 or > 11) throw new InvalidDataException("WebP: bad colour cache size");
        }
        int metaBits = 0, metaW = 0;
        uint[]? meta = null;
        int groups = 1;
        if (top && br.Read(1) == 1)
        {
            metaBits = (int)br.Read(3) + 2;
            metaW = DivRoundUp(w, metaBits);
            meta = DecodeImage(ref br, metaW, DivRoundUp(h, metaBits), false);
            int max = 0;
            for (int i = 0; i < meta.Length; i++) { meta[i] = (meta[i] >> 8) & 0xffff; max = Math.Max(max, (int)meta[i]); }
            groups = max + 1;
        }
        int cacheSize = cacheBits > 0 ? 1 << cacheBits : 0;
        var codes = new Group[groups];
        for (int g = 0; g < groups; g++)
        {
            var green = ReadPrefixCode(ref br, 256 + 24 + cacheSize);
            var red = ReadPrefixCode(ref br, 256);
            var blue = ReadPrefixCode(ref br, 256);
            var alpha = ReadPrefixCode(ref br, 256);
            var dist = ReadPrefixCode(ref br, 40);
            codes[g] = new Group(green, red, blue, alpha, dist);
        }

        var outp = new uint[(long)w * h];
        var cache = cacheSize > 0 ? new uint[cacheSize] : null;
        int shift = 32 - cacheBits;
        int total = outp.Length, pos = 0, cached = 0;
        while (pos < total)
        {
            int x = pos % w, y = pos / w;
            var grp = meta == null ? codes[0] : codes[meta[(y >> metaBits) * metaW + (x >> metaBits)]];
            int s = grp.Green.Read(ref br);
            if (s < 256)
            {
                uint r = (uint)grp.Red.Read(ref br), b = (uint)grp.Blue.Read(ref br), a = (uint)grp.Alpha.Read(ref br);
                outp[pos++] = a << 24 | r << 16 | (uint)s << 8 | b;
            }
            else if (s < 256 + 24)
            {
                int len = PrefixValue(ref br, s - 256);
                int dcode = PrefixValue(ref br, grp.Dist.Read(ref br));
                int dist = DistanceFor(dcode, w);
                if (dist > pos || pos + len > total) throw new InvalidDataException("WebP: backward reference out of range");
                for (int i = 0; i < len; i++, pos++) outp[pos] = outp[pos - dist];
            }
            else
            {
                if (cache == null) throw new InvalidDataException("WebP: colour cache symbol without a cache");
                while (cached < pos) Insert(cache, outp[cached++], shift);
                int idx = s - 280;
                if (idx >= cacheSize) throw new InvalidDataException("WebP: colour cache index out of range");
                outp[pos++] = cache[idx];
            }
            if (cache != null) while (cached < pos) Insert(cache, outp[cached++], shift);
            if (br.Overrun) throw new InvalidDataException("WebP: stream ends early");
        }
        return outp;
    }

    private static void Insert(uint[] cache, uint argb, int shift) => cache[(int)((0x1e35a7bdu * argb) >> shift)] = argb;

    private static int PrefixValue(ref BitReader br, int prefix)
    {
        if (prefix < 4) return prefix + 1;
        int extra = (prefix - 2) >> 1;
        int offset = (2 + (prefix & 1)) << extra;
        return offset + (int)br.Read(extra) + 1;
    }

    /// <summary>RFC 9649 4.2.2: the 120 short distance codes as (dx, dy) near the current pixel.</summary>
    private static readonly sbyte[] DistanceMap =
    [
        0, 1, 1, 0, 1, 1, -1, 1, 0, 2, 2, 0, 1, 2,
        -1, 2, 2, 1, -2, 1, 2, 2, -2, 2, 0, 3, 3, 0,
        1, 3, -1, 3, 3, 1, -3, 1, 2, 3, -2, 3, 3, 2,
        -3, 2, 0, 4, 4, 0, 1, 4, -1, 4, 4, 1, -4, 1,
        3, 3, -3, 3, 2, 4, -2, 4, 4, 2, -4, 2, 0, 5,
        3, 4, -3, 4, 4, 3, -4, 3, 5, 0, 1, 5, -1, 5,
        5, 1, -5, 1, 2, 5, -2, 5, 5, 2, -5, 2, 4, 4,
        -4, 4, 3, 5, -3, 5, 5, 3, -5, 3, 0, 6, 6, 0,
        1, 6, -1, 6, 6, 1, -6, 1, 2, 6, -2, 6, 6, 2,
        -6, 2, 4, 5, -4, 5, 5, 4, -5, 4, 3, 6, -3, 6,
        6, 3, -6, 3, 0, 7, 7, 0, 1, 7, -1, 7, 5, 5,
        -5, 5, 7, 1, -7, 1, 4, 6, -4, 6, 6, 4, -6, 4,
        2, 7, -2, 7, 7, 2, -7, 2, 3, 7, -3, 7, 7, 3,
        -7, 3, 5, 6, -5, 6, 6, 5, -6, 5, 8, 0, 4, 7,
        -4, 7, 7, 4, -7, 4, 8, 1, 8, 2, 6, 6, -6, 6,
        8, 3, 5, 7, -5, 7, 7, 5, -7, 5, 8, 4, 6, 7,
        -6, 7, 7, 6, -7, 6, 8, 5, 7, 7, -7, 7, 8, 6,
        8, 7,
    ];

    private static int DistanceFor(int code, int xsize)
    {
        if (code > 120) return code - 120;
        int dx = DistanceMap[(code - 1) * 2], dy = DistanceMap[(code - 1) * 2 + 1];
        int d = dx + dy * xsize;
        return d < 1 ? 1 : d;
    }

    // ---- inverse transforms --------------------------------------------------------------------------------------

    private static uint AddPixels(uint a, uint b) =>
        (((a & 0xff00ff00u) + (b & 0xff00ff00u)) & 0xff00ff00u) | (((a & 0x00ff00ffu) + (b & 0x00ff00ffu)) & 0x00ff00ffu);

    private static uint[] Inverse(Transform t, uint[] img)
    {
        switch (t.Type)
        {
            case TransformType.SubtractGreen:
                for (int i = 0; i < img.Length; i++)
                {
                    uint p = img[i], g = (p >> 8) & 0xff;
                    uint rb = ((p & 0x00ff00ffu) + (g << 16 | g)) & 0x00ff00ffu;
                    img[i] = (p & 0xff00ff00u) | rb;
                }
                return img;
            case TransformType.Colour:
                InverseColour(t, img);
                return img;
            case TransformType.Predictor:
                InversePredictor(t, img);
                return img;
            default:
                return InverseIndexing(t, img);
        }
    }

    private static int Delta(sbyte t, sbyte c) => (t * c) >> 5;

    private static void InverseColour(Transform t, uint[] img)
    {
        int w = t.Width, bw = DivRoundUp(w, t.Bits);
        for (int y = 0; y < t.Height; y++)
            for (int x = 0; x < w; x++)
            {
                uint e = t.Data[(y >> t.Bits) * bw + (x >> t.Bits)];
                sbyte g2r = (sbyte)(e & 0xff), g2b = (sbyte)((e >> 8) & 0xff), r2b = (sbyte)((e >> 16) & 0xff);
                int i = y * w + x;
                uint p = img[i];
                sbyte g = (sbyte)((p >> 8) & 0xff);
                int r = (int)((p >> 16) & 0xff) + Delta(g2r, g);
                r &= 0xff;
                int b = (int)(p & 0xff) + Delta(g2b, g) + Delta(r2b, (sbyte)r);
                b &= 0xff;
                img[i] = (p & 0xff00ff00u) | (uint)r << 16 | (uint)b;
            }
    }

    private static uint Average2(uint a, uint b) => (((a ^ b) & 0xfefefefeu) >> 1) + (a & b);

    private static int Ch(uint p, int s) => (int)((p >> s) & 0xff);

    private static uint Select(uint l, uint tp, uint tl)
    {
        int pl = 0, pt = 0;
        for (int s = 0; s < 32; s += 8)
        {
            pl += Math.Abs(Ch(tp, s) - Ch(tl, s));
            pt += Math.Abs(Ch(l, s) - Ch(tl, s));
        }
        return pl < pt ? l : tp;
    }

    private static uint ClampFull(uint a, uint b, uint c)
    {
        uint r = 0;
        for (int s = 0; s < 32; s += 8) r |= (uint)Math.Clamp(Ch(a, s) + Ch(b, s) - Ch(c, s), 0, 255) << s;
        return r;
    }

    private static uint ClampHalf(uint a, uint b)
    {
        uint r = 0;
        for (int s = 0; s < 32; s += 8)
        {
            int ca = Ch(a, s), cb = Ch(b, s);
            r |= (uint)Math.Clamp(ca + (ca - cb) / 2, 0, 255) << s;
        }
        return r;
    }

    private static void InversePredictor(Transform t, uint[] img)
    {
        int w = t.Width, h = t.Height, bw = DivRoundUp(w, t.Bits);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                uint pred;
                if (y == 0) pred = x == 0 ? 0xff000000u : img[i - 1];
                else if (x == 0) pred = img[i - w];
                else
                {
                    int mode = (int)((t.Data[(y >> t.Bits) * bw + (x >> t.Bits)] >> 8) & 0xf);
                    uint l = img[i - 1], tp = img[i - w], tl = img[i - w - 1];
                    uint tr = img[i - w + 1]; // the rightmost column reads the first pixel of the current row: memory order, as the RFC says
                    pred = mode switch
                    {
                        0 => 0xff000000u,
                        1 => l,
                        2 => tp,
                        3 => tr,
                        4 => tl,
                        5 => Average2(Average2(l, tr), tp),
                        6 => Average2(l, tl),
                        7 => Average2(l, tp),
                        8 => Average2(tl, tp),
                        9 => Average2(tp, tr),
                        10 => Average2(Average2(l, tl), Average2(tp, tr)),
                        11 => Select(l, tp, tl),
                        12 => ClampFull(l, tp, tl),
                        13 => ClampHalf(Average2(l, tp), tl),
                        _ => 0xff000000u, // 14 and 15 are unused; libwebp predicts black there too
                    };
                }
                img[i] = AddPixels(img[i], pred);
            }
    }

    private static uint[] InverseIndexing(Transform t, uint[] img)
    {
        int w = t.Width, h = t.Height, pw = DivRoundUp(w, t.Bits);
        var outp = new uint[(long)w * h];
        int per = 1 << t.Bits, bitsPer = 8 >> t.Bits, mask = (1 << bitsPer) - 1;
        var table = t.Data;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                uint packed = (img[y * pw + (x >> t.Bits)] >> 8) & 0xff;
                int idx = (int)(packed >> ((x & (per - 1)) * bitsPer)) & mask;
                outp[y * w + x] = idx < table.Length ? table[idx] : 0u;
            }
        return outp;
    }
}
