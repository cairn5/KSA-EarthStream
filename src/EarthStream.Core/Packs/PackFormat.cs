using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace EarthStream.Core.Packs;

/// <summary>Constants and codecs for <c>f&lt;face&gt;/L&lt;level&gt;.pack</c> files (format.md §3). All integers little-endian.</summary>
public static class PackFormat
{
    /// <summary>"ESPK" read as a little-endian uint32.</summary>
    public const uint Magic = 'E' | 'S' << 8 | 'P' << 16 | 'K' << 24;
    public const uint Version = 1;
    public const int HeaderSize = 16;
    public const int IndexEntrySize = 24;

    /// <summary>Entry flag bit 0: the blob is 4 bytes of RGBA and the whole page is that colour.</summary>
    public const uint FlagConstant = 1;

    public static string PackPath(string layerDirectory, int face, int level) =>
        Path.Combine(layerDirectory, $"f{face}", $"L{level}.pack");

    /// <summary>One index entry. <see cref="Offset"/> is an absolute byte offset from the start of the pack file.</summary>
    public readonly record struct IndexEntry(ulong Key, ulong Offset, uint Length, uint Flags)
    {
        public bool IsConstant => (Flags & FlagConstant) != 0;
    }

    public static void WriteHeader(Span<byte> dest, uint pageCount)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dest, Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[4..], Version);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[8..], pageCount);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[12..], 0);
    }

    /// <summary>Validates a header and returns the page count.</summary>
    public static uint ReadHeader(ReadOnlySpan<byte> src)
    {
        if (src.Length < HeaderSize) throw new InvalidDataException("pack header truncated");
        if (BinaryPrimitives.ReadUInt32LittleEndian(src) != Magic) throw new InvalidDataException("not an ESPK pack (bad magic)");
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(src[4..]);
        if (version != Version) throw new InvalidDataException($"pack version {version} is not supported (expected {Version})");
        return BinaryPrimitives.ReadUInt32LittleEndian(src[8..]);
    }

    public static void WriteEntry(Span<byte> dest, IndexEntry e)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(dest, e.Key);
        BinaryPrimitives.WriteUInt64LittleEndian(dest[8..], e.Offset);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[16..], e.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[20..], e.Flags);
    }

    public static IndexEntry ReadEntry(ReadOnlySpan<byte> src) => new(
        BinaryPrimitives.ReadUInt64LittleEndian(src),
        BinaryPrimitives.ReadUInt64LittleEndian(src[8..]),
        BinaryPrimitives.ReadUInt32LittleEndian(src[16..]),
        BinaryPrimitives.ReadUInt32LittleEndian(src[20..]));

    /// <summary>
    /// Decodes one blob into a full RGBA8 page. Constant pages are a 4-byte colour repeated; others are a zlib
    /// (RFC 1950) stream that must inflate to exactly <see cref="PageLayout.PageBytes"/> bytes.
    /// </summary>
    public static void DecodeBlob(ReadOnlySpan<byte> blob, bool constant, Span<byte> rgba)
    {
        if (rgba.Length < PageLayout.PageBytes) throw new ArgumentException("destination smaller than a page", nameof(rgba));
        rgba = rgba[..PageLayout.PageBytes];
        if (constant)
        {
            if (blob.Length != 4) throw new InvalidDataException($"constant page blob is {blob.Length} bytes, expected 4");
            MemoryMarshal.Cast<byte, uint>(rgba).Fill(MemoryMarshal.Read<uint>(blob));
            return;
        }

        unsafe
        {
            fixed (byte* p = blob)
            {
                using var raw = new UnmanagedMemoryStream(p, blob.Length);
                using var z = new ZLibStream(raw, CompressionMode.Decompress);
                int total = 0;
                while (total < rgba.Length)
                {
                    int n = z.Read(rgba[total..]);
                    if (n == 0) throw new InvalidDataException($"page inflated to {total} bytes, expected {PageLayout.PageBytes}");
                    total += n;
                }
                Span<byte> probe = stackalloc byte[1];
                if (z.Read(probe) != 0) throw new InvalidDataException($"page inflates to more than {PageLayout.PageBytes} bytes");
            }
        }
    }

    /// <summary>Compresses a full RGBA8 page into an <c>rgba8-deflate</c> blob.</summary>
    public static byte[] EncodeRgba(ReadOnlySpan<byte> rgba, CompressionLevel level = CompressionLevel.Fastest)
    {
        if (rgba.Length != PageLayout.PageBytes) throw new ArgumentException($"page must be {PageLayout.PageBytes} bytes", nameof(rgba));
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, level, leaveOpen: true)) z.Write(rgba);
        return ms.ToArray();
    }

    /// <summary>The 4-byte blob of a constant page.</summary>
    public static byte[] ConstantBlob(byte r, byte g, byte b, byte a) => [r, g, b, a];
}
