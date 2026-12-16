using System.Buffers.Binary;

namespace EarthStream.Core.Buildings;

/// <summary>
/// BC1 (4 bits a pixel) with a full mip chain, quick enough for a bake thread. The two end colours of a block are the
/// corners of its colour box, drawn in a little, along the diagonal its colours follow.
/// </summary>
public static class Bc1
{
    public static int MipCount(int size) => System.Numerics.BitOperations.Log2((uint)size) + 1;

    /// <summary>Bytes of one level of a square image.</summary>
    public static int LevelBytes(int size) => Math.Max(1, (size + 3) / 4) * Math.Max(1, (size + 3) / 4) * 8;

    public static int ChainBytes(int size)
    {
        int total = 0;
        for (int s = size; s >= 1; s >>= 1) total += LevelBytes(s);
        return total;
    }

    /// <summary>Encodes a square power-of-two RGBA image and its mips, finest first. <paramref name="rgba"/> is overwritten.</summary>
    public static void EncodeChain(Span<byte> rgba, int size, Span<byte> to)
    {
        for (int s = size, at = 0; s >= 1; s >>= 1)
        {
            Encode(rgba, s, to[at..]);
            at += LevelBytes(s);
            if (s > 1) Halve(rgba, s);
        }
    }

    /// <summary>The mean of each 2 x 2, written from the start of the same memory: reads are never behind the writes.</summary>
    private static void Halve(Span<byte> p, int size)
    {
        int half = size / 2;
        for (int y = 0; y < half; y++)
            for (int x = 0; x < half; x++)
            {
                int a = (2 * y * size + 2 * x) * 4, b = a + size * 4, o = (y * half + x) * 4;
                for (int c = 0; c < 4; c++) p[o + c] = (byte)((p[a + c] + p[a + 4 + c] + p[b + c] + p[b + 4 + c] + 2) >> 2);
            }
    }

    private static void Encode(ReadOnlySpan<byte> rgba, int size, Span<byte> to)
    {
        Span<int> block = stackalloc int[48];
        int blocks = Math.Max(1, (size + 3) / 4), at = 0;
        for (int by = 0; by < blocks; by++)
            for (int bx = 0; bx < blocks; bx++, at += 8)
            {
                for (int i = 0; i < 16; i++)
                {
                    int x = Math.Min(size - 1, bx * 4 + (i & 3)), y = Math.Min(size - 1, by * 4 + (i >> 2)), p = (y * size + x) * 4;
                    (block[i * 3], block[i * 3 + 1], block[i * 3 + 2]) = (rgba[p], rgba[p + 1], rgba[p + 2]);
                }
                EncodeBlock(block, to.Slice(at, 8));
            }
    }

    private static void EncodeBlock(ReadOnlySpan<int> p, Span<byte> to)
    {
        Span<int> lo = [255, 255, 255], hi = [0, 0, 0], sum = [0, 0, 0];
        for (int i = 0; i < 48; i++)
        {
            int c = i % 3;
            lo[c] = Math.Min(lo[c], p[i]);
            hi[c] = Math.Max(hi[c], p[i]);
            sum[c] += p[i];
        }
        // Which corner of the box: red and blue may run against green.
        long rg = 0, bg = 0;
        for (int i = 0; i < 16; i++)
        {
            long g = p[i * 3 + 1] * 16 - sum[1];
            rg += (p[i * 3] * 16 - sum[0]) * g;
            bg += (p[i * 3 + 2] * 16 - sum[2]) * g;
        }
        for (int c = 0; c < 3; c++)
        {
            int inset = (hi[c] - lo[c]) >> 4;
            lo[c] += inset;
            hi[c] -= inset;
        }
        if (rg < 0) (lo[0], hi[0]) = (hi[0], lo[0]);
        if (bg < 0) (lo[2], hi[2]) = (hi[2], lo[2]);

        ushort c0 = To565(hi), c1 = To565(lo);
        if (c0 < c1) (c0, c1) = (c1, c0);
        BinaryPrimitives.WriteUInt16LittleEndian(to, c0);
        BinaryPrimitives.WriteUInt16LittleEndian(to[2..], c1);
        uint indices = 0;
        if (c0 != c1) // equal ends mean the three-colour mode, where index 0 is still right
        {
            Span<int> palette = stackalloc int[12];
            From565(c0, palette);
            From565(c1, palette[3..]);
            for (int c = 0; c < 3; c++)
            {
                palette[6 + c] = (2 * palette[c] + palette[3 + c]) / 3;
                palette[9 + c] = (palette[c] + 2 * palette[3 + c]) / 3;
            }
            for (int i = 0; i < 16; i++)
            {
                int best = int.MaxValue, pick = 0;
                for (int k = 0; k < 4; k++)
                {
                    int r = p[i * 3] - palette[k * 3], g = p[i * 3 + 1] - palette[k * 3 + 1], b = p[i * 3 + 2] - palette[k * 3 + 2];
                    int d = r * r + g * g + b * b;
                    if (d < best) (best, pick) = (d, k);
                }
                indices |= (uint)pick << (i * 2);
            }
        }
        BinaryPrimitives.WriteUInt32LittleEndian(to[4..], indices);
    }

    private static ushort To565(ReadOnlySpan<int> c) =>
        (ushort)(((c[0] * 31 + 127) / 255 << 11) | ((c[1] * 63 + 127) / 255 << 5) | ((c[2] * 31 + 127) / 255));

    private static void From565(ushort v, Span<int> c)
    {
        int r = v >> 11, g = (v >> 5) & 63, b = v & 31;
        (c[0], c[1], c[2]) = ((r << 3) | (r >> 2), (g << 2) | (g >> 4), (b << 3) | (b >> 2));
    }

    /// <summary>Back to RGBA, one level. For tests and offline pictures.</summary>
    public static byte[] Decode(ReadOnlySpan<byte> from, int size)
    {
        var rgba = new byte[size * size * 4];
        int blocks = Math.Max(1, (size + 3) / 4);
        Span<int> palette = stackalloc int[12];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                var b = from.Slice((y / 4 * blocks + x / 4) * 8, 8);
                From565(BinaryPrimitives.ReadUInt16LittleEndian(b), palette);
                From565(BinaryPrimitives.ReadUInt16LittleEndian(b[2..]), palette[3..]);
                int k = (int)(BinaryPrimitives.ReadUInt32LittleEndian(b[4..]) >> (((y & 3) * 4 + (x & 3)) * 2)) & 3, o = (y * size + x) * 4;
                for (int c = 0; c < 3; c++)
                    rgba[o + c] = (byte)(k switch
                    {
                        0 => palette[c], 1 => palette[3 + c], 2 => (2 * palette[c] + palette[3 + c]) / 3, _ => (palette[c] + 2 * palette[3 + c]) / 3,
                    });
                rgba[o + 3] = 255;
            }
        return rgba;
    }
}
