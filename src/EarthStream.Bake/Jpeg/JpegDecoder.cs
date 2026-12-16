namespace EarthStream.Bake.Jpeg;

/// <summary>
/// Baseline and progressive JPEG (Huffman, 8 bits, one or three components, any sampling, restart markers) to RGB. What the
/// photo tile services send; lossless, hierarchical and arithmetic coding are refused. Damaged data throws <see cref="InvalidDataException"/>.
/// </summary>
public static class JpegDecoder
{
    private static readonly byte[] ZigZag =
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
    ];

    /// <summary>cos((2x + 1) u pi / 16) / 2, times 1/sqrt(2) for u = 0; [x * 8 + u].</summary>
    private static readonly float[] Cosines = MakeCosines();

    private sealed class Component
    {
        public int Id, H, V, Quant, Dc, Ac, Predictor, Stride, Rows;
        public byte[] Samples = [];
        public short[] Coefficients = []; // progressive: 64 per block, in normal order, block rows of Stride / 8
    }

    /// <summary>A Huffman table: nine bits looked up at once, longer codes walked.</summary>
    private sealed class Huffman
    {
        public readonly ushort[] Fast = new ushort[512]; // length << 8 | symbol; 0 = longer than nine bits
        public readonly int[] MaxCode = new int[18], Offset = new int[17];
        public readonly byte[] Symbols;

        public Huffman(ReadOnlySpan<byte> counts, ReadOnlySpan<byte> symbols)
        {
            Symbols = symbols.ToArray();
            int code = 0, k = 0;
            for (int len = 1; len <= 16; len++)
            {
                Offset[len] = k - code;
                for (int i = 0; i < counts[len - 1]; i++, k++, code++)
                {
                    if (code >= 1 << len) throw Bad("Huffman table");
                    if (len > 9) continue;
                    int first = code << (9 - len);
                    for (int f = 0; f < 1 << (9 - len); f++) Fast[first + f] = (ushort)(len << 8 | Symbols[k]);
                }
                MaxCode[len] = counts[len - 1] > 0 ? code - 1 : -1;
                code <<= 1;
            }
        }
    }

    private static InvalidDataException Bad(string what) => new("JPEG: " + what);

    /// <param name="maxPixels">Larger pictures are refused before any memory is taken.</param>
    /// <returns>Width, height and tightly packed RGB rows.</returns>
    public static (int Width, int Height, byte[] Rgb) Decode(ReadOnlySpan<byte> data, int maxPixels = 1 << 24)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) throw Bad("no start marker");
        var quant = new float[4][];
        Huffman?[] dc = new Huffman?[4], ac = new Huffman?[4];
        Component[]? parts = null;
        int width = 0, height = 0, restart = 0, adobe = -1, at = 2, scans = 0;
        bool progressive = false;
        while (true)
        {
            if (at + 2 > data.Length) throw Bad("ends early");
            if (data[at] != 0xFF) throw Bad("marker expected");
            byte marker = data[at + 1];
            if (marker == 0xFF) { at++; continue; }
            if (marker == 0xD9 && scans > 0)
            {
                Finish(parts!, quant);
                return (width, height, ToRgb(width, height, parts!, adobe));
            }
            if (at + 4 > data.Length) throw Bad("ends early");
            int length = data[at + 2] << 8 | data[at + 3];
            if (length < 2 || at + 2 + length > data.Length) throw Bad("segment too long");
            var seg = data.Slice(at + 4, length - 2);
            at += 2 + length;
            switch (marker)
            {
                case 0xDB:
                    while (seg.Length > 0)
                    {
                        int wide = seg[0] >> 4, id = seg[0] & 15, size = wide == 0 ? 64 : 128;
                        if (wide > 1 || id > 3 || seg.Length < 1 + size) throw Bad("quantisation table");
                        var q = quant[id] = new float[64];
                        for (int i = 0; i < 64; i++) q[ZigZag[i]] = wide == 0 ? seg[1 + i] : seg[1 + 2 * i] << 8 | seg[2 + 2 * i];
                        seg = seg[(1 + size)..];
                    }
                    break;
                case 0xC4:
                    while (seg.Length > 0)
                    {
                        if (seg.Length < 17) throw Bad("Huffman table");
                        int kind = seg[0] >> 4, id = seg[0] & 15, total = 0;
                        for (int i = 1; i <= 16; i++) total += seg[i];
                        if (kind > 1 || id > 3 || total > 256 || seg.Length < 17 + total) throw Bad("Huffman table");
                        (kind == 0 ? dc : ac)[id] = new Huffman(seg.Slice(1, 16), seg.Slice(17, total));
                        seg = seg[(17 + total)..];
                    }
                    break;
                case 0xC0 or 0xC1 or 0xC2:
                    progressive = marker == 0xC2;
                    if (parts != null || seg.Length < 6 || seg[0] != 8) throw Bad("frame");
                    (height, width) = (seg[1] << 8 | seg[2], seg[3] << 8 | seg[4]);
                    int n = seg[5];
                    if (width == 0 || height == 0 || (long)width * height > maxPixels || n is not (1 or 3) || seg.Length < 6 + 3 * n) throw Bad("frame size");
                    parts = new Component[n];
                    for (int i = 0; i < n; i++)
                    {
                        var c = parts[i] = new Component { Id = seg[6 + 3 * i], H = seg[7 + 3 * i] >> 4, V = seg[7 + 3 * i] & 15, Quant = seg[8 + 3 * i] };
                        if (c.H is < 1 or > 4 || c.V is < 1 or > 4 || c.Quant > 3) throw Bad("component");
                    }
                    if (n == 1) parts[0].H = parts[0].V = 1;
                    if (progressive)
                    {
                        Lay(width, height, parts);
                        foreach (var c in parts) c.Coefficients = new short[c.Stride * c.Rows];
                    }
                    break;
                case 0xC3 or (>= 0xC5 and <= 0xC7) or (>= 0xC9 and <= 0xCB) or (>= 0xCD and <= 0xCF):
                    throw Bad("a kind not supported");
                case 0xDD:
                    if (seg.Length < 2) throw Bad("restart interval");
                    restart = seg[0] << 8 | seg[1];
                    break;
                case 0xEE:
                    if (seg.Length >= 12 && seg[..5].SequenceEqual("Adobe"u8)) adobe = seg[11];
                    break;
                case 0xD9:
                    throw Bad("no picture");
                case 0xDA when progressive:
                    if (++scans > 100) throw Bad("too many scans");
                    at += ScanPart(data[at..], seg, width, height, parts!, dc, ac, restart);
                    break;
                case 0xDA:
                    if (parts == null || seg.Length < 4 + 2 * parts.Length || seg[0] != parts.Length) throw Bad("scan");
                    for (int i = 0; i < parts.Length; i++)
                    {
                        var c = parts[i];
                        if (seg[1 + 2 * i] != c.Id) throw Bad("scan order");
                        (c.Dc, c.Ac) = (seg[2 + 2 * i] >> 4, seg[2 + 2 * i] & 15);
                        if (c.Dc > 3 || c.Ac > 3 || dc[c.Dc] == null || ac[c.Ac] == null || quant[c.Quant] == null) throw Bad("missing table");
                    }
                    Scan(data[at..], width, height, parts, quant, dc!, ac!, restart);
                    return (width, height, ToRgb(width, height, parts, adobe));
            }
        }
    }

    private ref struct Bits(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _at;
        private uint _bits;
        private int _count;

        private void Fill()
        {
            while (_count <= 24)
            {
                int b = 0;
                if (_at < _data.Length)
                {
                    b = _data[_at];
                    if (b != 0xFF) _at++;
                    else if (_at + 1 < _data.Length && _data[_at + 1] == 0) _at += 2;
                    else b = 0; // a marker: zeros from here on
                }
                _bits |= (uint)b << (24 - _count);
                _count += 8;
            }
        }

        public int Raw(int n)
        {
            if (n == 0) return 0;
            if (_count < n) Fill();
            int v = (int)(_bits >> (32 - n));
            Drop(n);
            return v;
        }

        public int Symbol(Huffman h)
        {
            if (_count < 16) Fill();
            int fast = h.Fast[_bits >> 23];
            if (fast != 0)
            {
                Drop(fast >> 8);
                return fast & 255;
            }
            for (int len = 10; len <= 16; len++)
            {
                int code = (int)(_bits >> (32 - len));
                if (h.MaxCode[len] < 0 || code > h.MaxCode[len]) continue;
                int k = h.Offset[len] + code;
                if (k < 0 || k >= h.Symbols.Length) break;
                Drop(len);
                return h.Symbols[k];
            }
            throw Bad("bad code");
        }

        /// <summary>The next n bits as a signed coefficient (F.2.2.1).</summary>
        public int Value(int n)
        {
            if (n == 0) return 0;
            if (_count < n) Fill();
            int v = (int)(_bits >> (32 - n));
            Drop(n);
            return v < 1 << (n - 1) ? v - (1 << n) + 1 : v;
        }

        private void Drop(int n)
        {
            _bits <<= n;
            _count -= n;
        }

        /// <summary>To just after the next restart marker.</summary>
        public void Restart()
        {
            (_bits, _count) = (0, 0);
            while (_at + 1 < _data.Length && !(_data[_at] == 0xFF && _data[_at + 1] is >= 0xD0 and <= 0xD7)) _at++;
            _at += 2;
        }

        /// <summary>No more data although the picture is not complete.</summary>
        public readonly bool Ended => _at >= _data.Length && _count <= 0;
    }

    /// <summary>Memory for whole units of blocks.</summary>
    private static void Lay(int width, int height, Component[] parts)
    {
        int hMax = parts.Max(c => c.H), vMax = parts.Max(c => c.V);
        int across = (width + 8 * hMax - 1) / (8 * hMax), down = (height + 8 * vMax - 1) / (8 * vMax);
        foreach (var c in parts)
        {
            (c.Stride, c.Rows) = (across * c.H * 8, down * c.V * 8);
            c.Samples = new byte[c.Stride * c.Rows];
        }
    }

    /// <summary>One scan of a progressive picture (G.1.2): some coefficients, or one more bit of them. Returns its length.</summary>
    private static int ScanPart(ReadOnlySpan<byte> data, ReadOnlySpan<byte> head, int width, int height, Component[] all, Huffman?[] dc, Huffman?[] ac, int restart)
    {
        int n = head.Length > 0 ? head[0] : 0;
        if (n is < 1 or > 3 || head.Length < 4 + 2 * n) throw Bad("scan");
        var parts = new Component[n];
        for (int i = 0; i < n; i++)
        {
            byte id = head[1 + 2 * i];
            parts[i] = Array.Find(all, c => c.Id == id) ?? throw Bad("scan component");
            (parts[i].Dc, parts[i].Ac) = (head[2 + 2 * i] >> 4 & 3, head[2 + 2 * i] & 3);
            parts[i].Predictor = 0;
        }
        int from = head[1 + 2 * n], to = head[2 + 2 * n], high = head[3 + 2 * n] >> 4, low = head[3 + 2 * n] & 15;
        if (from > to || to > 63 || low > 13 || (from == 0 && to != 0) || (from > 0 && n != 1)) throw Bad("scan range");
        foreach (var c in parts)
            if (from == 0 ? high == 0 && dc[c.Dc] == null : ac[c.Ac] == null) throw Bad("missing table");
        int hMax = all.Max(c => c.H), vMax = all.Max(c => c.V), across, down;
        var one = parts[0];
        if (n == 1) (across, down) = (((width * one.H + hMax - 1) / hMax + 7) / 8, ((height * one.V + vMax - 1) / vMax + 7) / 8);
        else (across, down) = (one.Stride / (8 * one.H), one.Rows / (8 * one.V));
        var bits = new Bits(data);
        int skip = 0; // blocks whose rest is all zero (end-of-band run)
        for (int my = 0, left = restart; my < down; my++)
            for (int mx = 0; mx < across; mx++)
            {
                if (restart > 0 && left-- == 0)
                {
                    bits.Restart();
                    foreach (var c in parts) c.Predictor = 0;
                    (skip, left) = (0, restart - 1);
                }
                if (bits.Ended && skip == 0) throw Bad("ends early");
                foreach (var c in parts)
                    for (int by = 0; by < (n == 1 ? 1 : c.V); by++)
                        for (int bx = 0; bx < (n == 1 ? 1 : c.H); bx++)
                        {
                            int column = n == 1 ? mx : mx * c.H + bx, row = n == 1 ? my : my * c.V + by;
                            var block = c.Coefficients.AsSpan((row * (c.Stride / 8) + column) * 64, 64);
                            if (from == 0 && high == 0)
                            {
                                int size = bits.Symbol(dc[c.Dc]!);
                                if (size > 11) throw Bad("coefficient");
                                c.Predictor += bits.Value(size);
                                block[0] = (short)(c.Predictor << low);
                            }
                            else if (from == 0) block[0] |= (short)(bits.Raw(1) << low);
                            else if (high == 0) First(ref bits, block, ac[c.Ac]!, from, to, low, ref skip);
                            else Refine(ref bits, block, ac[c.Ac]!, from, to, low, ref skip);
                        }
            }
        int end = 0;
        while (end + 1 < data.Length && !(data[end] == 0xFF && data[end + 1] is not 0 and not 0xFF and not (>= 0xD0 and <= 0xD7))) end++;
        return end;
    }

    private static void First(ref Bits bits, Span<short> block, Huffman table, int from, int to, int low, ref int skip)
    {
        if (skip > 0)
        {
            skip--;
            return;
        }
        for (int k = from; k <= to; k++)
        {
            int rs = bits.Symbol(table), run = rs >> 4, s = rs & 15;
            if (s == 0)
            {
                if (run < 15)
                {
                    skip = (1 << run) - 1 + bits.Raw(run);
                    return;
                }
                k += 15;
                continue;
            }
            k += run;
            if (k > to) throw Bad("coefficient");
            block[ZigZag[k]] = (short)(bits.Value(s) * (1 << low));
        }
    }

    private static void Refine(ref Bits bits, Span<short> block, Huffman table, int from, int to, int low, ref int skip)
    {
        short bit = (short)(1 << low);
        int k = from;
        if (skip == 0)
            for (; k <= to; k++)
            {
                int rs = bits.Symbol(table), run = rs >> 4, s = rs & 15;
                short fresh = 0;
                if (s == 1) fresh = bits.Raw(1) != 0 ? bit : (short)-bit;
                else if (s != 0) throw Bad("coefficient");
                else if (run < 15)
                {
                    skip = (1 << run) + bits.Raw(run);
                    break;
                }
                // Past `run` zeros; what is there already gets its next bit on the way.
                for (; k <= to; k++)
                {
                    ref short at = ref block[ZigZag[k]];
                    if (at != 0) More(ref bits, ref at, bit);
                    else if (run-- == 0)
                    {
                        at = fresh;
                        break;
                    }
                }
            }
        if (skip == 0) return;
        for (; k <= to; k++)
        {
            ref short at = ref block[ZigZag[k]];
            if (at != 0) More(ref bits, ref at, bit);
        }
        skip--;

        static void More(ref Bits bits, ref short at, short bit)
        {
            if (bits.Raw(1) != 0 && (at & bit) == 0) at += at > 0 ? bit : (short)-bit;
        }
    }

    private static void Finish(Component[] parts, float[]?[] quant)
    {
        Span<float> block = stackalloc float[64];
        foreach (var c in parts)
        {
            float[] q = quant[c.Quant] ?? throw Bad("missing table");
            int across = c.Stride / 8;
            for (int i = 0; i < c.Coefficients.Length / 64; i++)
            {
                var from = c.Coefficients.AsSpan(i * 64, 64);
                for (int k = 0; k < 64; k++) block[k] = from[k] * q[k];
                Put(block, !from[1..].ContainsAnyExcept((short)0), c.Samples.AsSpan(i / across * 8 * c.Stride + i % across * 8), c.Stride);
            }
        }
    }

    private static void Scan(ReadOnlySpan<byte> data, int width, int height, Component[] parts, float[]?[] quant, Huffman[] dc, Huffman[] ac, int restart)
    {
        int hMax = parts.Max(c => c.H), vMax = parts.Max(c => c.V);
        int across = (width + 8 * hMax - 1) / (8 * hMax), down = (height + 8 * vMax - 1) / (8 * vMax);
        Lay(width, height, parts);
        var bits = new Bits(data);
        Span<float> block = stackalloc float[64];
        for (int my = 0, left = restart; my < down; my++)
            for (int mx = 0; mx < across; mx++)
            {
                if (restart > 0 && left-- == 0)
                {
                    bits.Restart();
                    foreach (var c in parts) c.Predictor = 0;
                    left = restart - 1;
                }
                if (bits.Ended) throw Bad("ends early");
                foreach (var c in parts)
                    for (int by = 0; by < c.V; by++)
                        for (int bx = 0; bx < c.H; bx++)
                        {
                            float[] q = quant[c.Quant]!;
                            block.Clear();
                            int size = bits.Symbol(dc[c.Dc]);
                            if (size > 11) throw Bad("coefficient");
                            c.Predictor += bits.Value(size);
                            block[0] = c.Predictor * q[0];
                            bool flat = true;
                            for (int k = 1; k < 64; k++)
                            {
                                int rs = bits.Symbol(ac[c.Ac]), s = rs & 15;
                                if (s == 0)
                                {
                                    if (rs != 0xF0) break;
                                    k += 15;
                                    continue;
                                }
                                k += rs >> 4;
                                if (k > 63) throw Bad("coefficient");
                                block[ZigZag[k]] = bits.Value(s) * q[ZigZag[k]];
                                flat = false;
                            }
                            Put(block, flat, c.Samples.AsSpan((my * c.V + by) * 8 * c.Stride + (mx * c.H + bx) * 8), c.Stride);
                        }
            }
    }

    private static void Put(Span<float> block, bool flat, Span<byte> dest, int stride)
    {
        if (flat)
        {
            byte v = Clamp(block[0] / 8 + 128);
            for (int y = 0; y < 8; y++) dest.Slice(y * stride, 8).Fill(v);
            return;
        }
        ReadOnlySpan<float> cos = Cosines;
        Span<float> half = stackalloc float[64];
        for (int row = 0; row < 8; row++)
        {
            var r = block.Slice(row * 8, 8);
            for (int x = 0; x < 8; x++)
            {
                var c = cos.Slice(x * 8, 8);
                half[row * 8 + x] = r[0] * c[0] + r[1] * c[1] + r[2] * c[2] + r[3] * c[3] + r[4] * c[4] + r[5] * c[5] + r[6] * c[6] + r[7] * c[7];
            }
        }
        for (int y = 0; y < 8; y++)
        {
            var c = cos.Slice(y * 8, 8);
            var d = dest.Slice(y * stride, 8);
            for (int x = 0; x < 8; x++)
                d[x] = Clamp(half[x] * c[0] + half[8 + x] * c[1] + half[16 + x] * c[2] + half[24 + x] * c[3] + half[32 + x] * c[4] + half[40 + x] * c[5] + half[48 + x] * c[6] + half[56 + x] * c[7] + 128);
        }
    }

    private static byte[] ToRgb(int width, int height, Component[] parts, int adobe)
    {
        var rgb = new byte[width * height * 3];
        int hMax = parts.Max(c => c.H), vMax = parts.Max(c => c.V);
        if (parts.Length == 1)
        {
            for (int y = 0, o = 0; y < height; y++)
                for (int x = 0; x < width; x++, o += 3) rgb[o] = rgb[o + 1] = rgb[o + 2] = parts[0].Samples[y * parts[0].Stride + x];
            return rgb;
        }
        float[][] rows = [new float[width], new float[width], new float[width]];
        for (int y = 0, o = 0; y < height; y++)
        {
            for (int i = 0; i < 3; i++) Row(parts[i], y, width, height, hMax, vMax, rows[i]);
            for (int x = 0; x < width; x++, o += 3)
            {
                float a = rows[0][x], b = rows[1][x], c = rows[2][x];
                if (adobe == 0)
                {
                    (rgb[o], rgb[o + 1], rgb[o + 2]) = (Clamp(a), Clamp(b), Clamp(c));
                    continue;
                }
                b -= 128;
                c -= 128;
                rgb[o] = Clamp(a + 1.402f * c);
                rgb[o + 1] = Clamp(a - 0.344136f * b - 0.714136f * c);
                rgb[o + 2] = Clamp(a + 1.772f * b);
            }
        }
        return rgb;
    }

    /// <summary>One picture row of a component, drawn out smoothly where it is stored smaller.</summary>
    private static void Row(Component c, int y, int width, int height, int hMax, int vMax, float[] row)
    {
        if (c.H == hMax && c.V == vMax)
        {
            for (int x = 0; x < width; x++) row[x] = c.Samples[y * c.Stride + x];
            return;
        }
        float sx = (float)c.H / hMax, sy = (float)c.V / vMax;
        int w = Math.Max(1, (width * c.H + hMax - 1) / hMax), h = Math.Max(1, (height * c.V + vMax - 1) / vMax);
        float fy = Math.Clamp((y + 0.5f) * sy - 0.5f, 0, h - 1);
        int y0 = (int)fy, y1 = Math.Min(y0 + 1, h - 1);
        fy -= y0;
        for (int x = 0; x < width; x++)
        {
            float fx = Math.Clamp((x + 0.5f) * sx - 0.5f, 0, w - 1);
            int x0 = (int)fx, x1 = Math.Min(x0 + 1, w - 1);
            fx -= x0;
            float top = c.Samples[y0 * c.Stride + x0] * (1 - fx) + c.Samples[y0 * c.Stride + x1] * fx;
            float low = c.Samples[y1 * c.Stride + x0] * (1 - fx) + c.Samples[y1 * c.Stride + x1] * fx;
            row[x] = top * (1 - fy) + low * fy;
        }
    }

    private static byte Clamp(float v) => (byte)Math.Clamp(v + 0.5f, 0f, 255f);

    private static float[] MakeCosines()
    {
        var c = new float[64];
        for (int x = 0; x < 8; x++)
            for (int u = 0; u < 8; u++)
                c[x * 8 + u] = (float)(0.5 * Math.Cos((2 * x + 1) * u * Math.PI / 16) * (u == 0 ? Math.Sqrt(0.5) : 1));
        return c;
    }
}
