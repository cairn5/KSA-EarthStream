using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace EarthStream.Bake.Tiff;

/// <summary>Decompressors. Each fills <c>dest</c> from the start and returns the number of bytes produced.</summary>
internal static class Codecs
{
    public static int Decompress(TiffCompression c, ReadOnlyMemory<byte> src, Span<byte> dest) => c switch
    {
        TiffCompression.None => CopyNone(src.Span, dest),
        TiffCompression.AdobeDeflate or TiffCompression.Deflate => Inflate(src, dest),
        TiffCompression.Lzw => Lzw.Decode(src.Span, dest),
        _ => throw new NotSupportedException($"TIFF compression {(int)c} ({c}) is not supported; only none (1), LZW (5) and DEFLATE (8, 32946) are"),
    };

    private static int CopyNone(ReadOnlySpan<byte> src, Span<byte> dest)
    {
        int n = Math.Min(src.Length, dest.Length);
        src[..n].CopyTo(dest);
        return n;
    }

    /// <summary>zlib-wrapped DEFLATE (TIFF compression 8 and 32946). Stops when <paramref name="dest"/> is full.</summary>
    public static int Inflate(ReadOnlyMemory<byte> src, Span<byte> dest)
    {
        MemoryStream ms = MemoryMarshal.TryGetArray(src, out var seg)
            ? new MemoryStream(seg.Array!, seg.Offset, seg.Count, writable: false)
            : new MemoryStream(src.ToArray(), writable: false);
        using (ms)
        using (var z = new ZLibStream(ms, CompressionMode.Decompress))
        {
            return z.ReadAtLeast(dest, dest.Length, throwOnEndOfStream: false);
        }
    }
}

/// <summary>
/// TIFF LZW (compression 5): MSB-first codes of 9 to 12 bits, Clear = 256, EndOfInformation = 257, and the TIFF
/// "early change" (the code width grows one code before the table needs it, as libtiff does).
/// The old pre-5.0 LSB-first flavour is refused.
/// </summary>
internal static class Lzw
{
    private const int Clear = 256, Eoi = 257, MaxCodes = 4096;

    public static int Decode(ReadOnlySpan<byte> src, Span<byte> dest)
    {
        if (src.Length >= 2 && src[0] == 0 && (src[1] & 1) != 0)
            throw new NotSupportedException("old-style (LSB-first) TIFF LZW is not supported");

        // Each table entry >= 258 is a string already in dest: (start, length). Entries 0..255 are single bytes.
        Span<int> start = stackalloc int[MaxCodes];
        Span<short> length = stackalloc short[MaxCodes];
        int next = 258, width = 9;
        int prevStart = -1, prevLen = 0;
        int outPos = 0;
        int bitBuf = 0, bitCount = 0, inPos = 0;

        while (outPos < dest.Length)
        {
            while (bitCount < width)
            {
                if (inPos >= src.Length) return outPos; // ran out: libtiff warns and keeps what it has
                bitBuf = (bitBuf << 8) | src[inPos++];
                bitCount += 8;
            }
            int code = (bitBuf >> (bitCount - width)) & ((1 << width) - 1);
            bitCount -= width;
            bitBuf &= (1 << bitCount) - 1;

            if (code == Eoi) break;
            if (code == Clear)
            {
                next = 258;
                width = 9;
                prevStart = -1;
                continue;
            }

            int s, len;
            if (code < 256)
            {
                s = outPos;
                len = 1;
                dest[outPos++] = (byte)code;
            }
            else if (code < next && code >= 258)
            {
                s = start[code];
                len = length[code];
                int n = Math.Min(len, dest.Length - outPos);
                dest.Slice(s, n).CopyTo(dest[outPos..]); // source lies wholly before outPos: no overlap
                s = outPos;
                outPos += n;
                if (n < len) break;
            }
            else if (code == next && prevStart >= 0)
            {
                // KwKwK: previous string + its own first byte. Forward byte copy handles the one-byte overlap.
                len = prevLen + 1;
                s = outPos;
                for (int k = 0; k < len && outPos < dest.Length; k++) dest[outPos++] = dest[prevStart + k];
                if (outPos - s < len) break;
            }
            else
            {
                throw new InvalidDataException($"corrupt LZW data: code {code} with table size {next}");
            }

            if (prevStart >= 0 && next < MaxCodes)
            {
                // New entry = previous string + first byte of this one, which sits contiguously right after it.
                start[next] = prevStart;
                length[next] = (short)(prevLen + 1);
                next++;
                if (next + 1 >= (1 << width) && width < 12) width++;
            }
            prevStart = s;
            prevLen = len;
        }
        return outPos;
    }
}

/// <summary>TIFF predictors, applied row by row on decoded bytes.</summary>
internal static class Predictors
{
    /// <summary>
    /// Predictor 2, horizontal differencing: within each row, sample k accumulates sample k - stride, where stride is
    /// the number of interleaved samples per pixel in the chunk. Values must already be in host (little-endian) order.
    /// </summary>
    public static void UndoHorizontal(Span<byte> data, int rows, int rowWidth, int stride, int bytesPerSample)
    {
        int rowElems = rowWidth * stride;
        int rowBytes = rowElems * bytesPerSample;
        for (int r = 0; r < rows; r++)
        {
            var row = data.Slice(r * rowBytes, rowBytes);
            switch (bytesPerSample)
            {
                case 1:
                    for (int i = stride; i < rowElems; i++) row[i] = (byte)(row[i] + row[i - stride]);
                    break;
                case 2:
                {
                    var v = MemoryMarshal.Cast<byte, ushort>(row);
                    for (int i = stride; i < rowElems; i++) v[i] = (ushort)(v[i] + v[i - stride]);
                    break;
                }
                case 4:
                {
                    var v = MemoryMarshal.Cast<byte, uint>(row);
                    for (int i = stride; i < rowElems; i++) v[i] += v[i - stride];
                    break;
                }
                case 8:
                {
                    var v = MemoryMarshal.Cast<byte, ulong>(row);
                    for (int i = stride; i < rowElems; i++) v[i] += v[i - stride];
                    break;
                }
                default: throw new NotSupportedException($"predictor 2 with {bytesPerSample * 8}-bit samples");
            }
        }
    }

    /// <summary>
    /// Predictor 3, floating point (TIFF Technical Note 3, libtiff fpAcc): each row is first byte-wise accumulated with a
    /// stride of samples per pixel, then un-shuffled from byte planes, the first plane holding the most significant
    /// byte whatever the file's byte order. The output is little-endian (host order); no byte swap follows.
    /// </summary>
    public static void UndoFloatingPoint(Span<byte> data, int rows, int rowWidth, int stride, int bytesPerSample, Span<byte> scratch)
    {
        int wc = rowWidth * stride;
        int rowBytes = wc * bytesPerSample;
        var tmp = scratch[..rowBytes];
        for (int r = 0; r < rows; r++)
        {
            var row = data.Slice(r * rowBytes, rowBytes);
            for (int i = stride; i < rowBytes; i++) row[i] = (byte)(row[i] + row[i - stride]);
            row.CopyTo(tmp);
            for (int b = 0; b < bytesPerSample; b++)
            {
                var plane = tmp.Slice((bytesPerSample - 1 - b) * wc, wc);
                for (int i = 0; i < wc; i++) row[i * bytesPerSample + b] = plane[i];
            }
        }
    }

    /// <summary>Reverses the byte order of every sample (big-endian file to little-endian host).</summary>
    public static void Swap(Span<byte> data, int bytesPerSample)
    {
        switch (bytesPerSample)
        {
            case 2: BinaryPrimitives.ReverseEndianness(MemoryMarshal.Cast<byte, ushort>(data), MemoryMarshal.Cast<byte, ushort>(data)); break;
            case 4: BinaryPrimitives.ReverseEndianness(MemoryMarshal.Cast<byte, uint>(data), MemoryMarshal.Cast<byte, uint>(data)); break;
            case 8: BinaryPrimitives.ReverseEndianness(MemoryMarshal.Cast<byte, ulong>(data), MemoryMarshal.Cast<byte, ulong>(data)); break;
        }
    }
}
