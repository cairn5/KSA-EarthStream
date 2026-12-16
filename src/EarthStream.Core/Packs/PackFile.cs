using System.Buffers;
using Microsoft.Win32.SafeHandles;

namespace EarthStream.Core.Packs;

/// <summary>
/// One open <c>L&lt;level&gt;.pack</c>: the whole index in memory plus a file handle for blob reads.
/// <para>
/// Memory: 16 bytes per page, in two parallel arrays (the sorted keys, and each blob's offset, length and
/// constant flag packed into one ulong), read from disk in small chunks so opening a large pack does not
/// allocate a buffer the size of its index. A full face at L10 (1M pages) costs 16 MiB.
/// </para>
/// <para>
/// Thread safety: the index is immutable after <see cref="Open"/>, and blobs are read with
/// <see cref="RandomAccess.Read(SafeFileHandle, Span{byte}, long)"/>, a positional read with no shared file
/// pointer, so any number of IO workers can read concurrently through the one handle.
/// </para>
/// </summary>
public sealed class PackFile : IDisposable
{
    // Location word: offset << 21 | length << 1 | constant. 43 bits of offset (8 TiB) and 20 of length (1 MiB)
    // are far beyond any real pack or page blob; Open rejects entries that do not fit.
    private const int LengthBits = 20;
    private const int OffsetShift = LengthBits + 1;
    /// <summary>Largest blob a pack may hold (a 256 KiB page that zlib could not compress is ~262,200 bytes).</summary>
    public const uint MaxBlobLength = (1u << LengthBits) - 1;
    private const ulong MaxOffset = (1UL << (64 - OffsetShift)) - 1;
    private const int IndexChunkEntries = 2048; // 48 KiB per read

    private readonly SafeFileHandle _handle;
    private readonly ulong[] _keys;          // sorted ascending, for binary search
    private readonly ulong[] _locations;     // parallel to _keys

    public string Path { get; }
    public int Face { get; }
    public int Level { get; }
    public int PageCount => _keys.Length;
    public long FileLength { get; }

    private PackFile(string path, int face, int level, SafeFileHandle handle, ulong[] keys, ulong[] locations, long length)
    {
        Path = path; Face = face; Level = level; _handle = handle; _keys = keys; _locations = locations; FileLength = length;
    }

    /// <summary>Opens and validates a pack. Throws <see cref="InvalidDataException"/> on a malformed file.</summary>
    public static PackFile Open(string path, int face, int level)
    {
        var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
        byte[]? chunk = null;
        try
        {
            long length = RandomAccess.GetLength(handle);
            Span<byte> header = stackalloc byte[PackFormat.HeaderSize];
            ReadExactly(handle, header, 0);
            uint count = PackFormat.ReadHeader(header);

            long indexBytes = (long)count * PackFormat.IndexEntrySize;
            long blobStart = PackFormat.HeaderSize + indexBytes;
            if (blobStart > length) throw new InvalidDataException($"{path}: index of {count} entries runs past end of file");

            var keys = new ulong[count];
            var locations = new ulong[count];
            chunk = ArrayPool<byte>.Shared.Rent(IndexChunkEntries * PackFormat.IndexEntrySize);
            for (int first = 0; first < count; first += IndexChunkEntries)
            {
                int n = (int)Math.Min(IndexChunkEntries, count - first);
                var bytes = chunk.AsSpan(0, n * PackFormat.IndexEntrySize);
                ReadExactly(handle, bytes, PackFormat.HeaderSize + (long)first * PackFormat.IndexEntrySize);
                for (int j = 0; j < n; j++)
                {
                    int i = first + j;
                    var e = PackFormat.ReadEntry(bytes.Slice(j * PackFormat.IndexEntrySize, PackFormat.IndexEntrySize));
                    Validate(path, face, level, i, e, i > 0 ? keys[i - 1] : null, blobStart, length);
                    keys[i] = e.Key;
                    locations[i] = e.Offset << OffsetShift | (ulong)e.Length << 1 | (e.IsConstant ? 1UL : 0);
                }
            }
            return new PackFile(path, face, level, handle, keys, locations, length);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
        finally
        {
            if (chunk != null) ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private static void Validate(string path, int face, int level, int i, PackFormat.IndexEntry e, ulong? previousKey, long blobStart, long length)
    {
        if (!PageKey.IsValid(e.Key)) throw new InvalidDataException($"{path}: entry {i} has an invalid key 0x{e.Key:X16}");
        var k = PageKey.FromValue(e.Key);
        if (k.Face != face || k.Level != level)
            throw new InvalidDataException($"{path}: entry {i} ({k}) does not belong in f{face}/L{level}");
        if (previousKey is { } prev && e.Key <= prev) throw new InvalidDataException($"{path}: index is not strictly sorted at entry {i}");
        // Written so nothing can overflow: Offset is checked against the file length before Length is added.
        if (e.Offset < (ulong)blobStart || e.Offset > (ulong)length || e.Length > (ulong)length - e.Offset)
            throw new InvalidDataException($"{path}: entry {i} ({k}) blob [{e.Offset}, +{e.Length}) is outside the blob area");
        if (e.Length > MaxBlobLength || e.Offset > MaxOffset)
            throw new InvalidDataException($"{path}: entry {i} ({k}) blob of {e.Length} bytes at {e.Offset} is too large");
    }

    public bool Contains(PageKey key) => Array.BinarySearch(_keys, key.Value) >= 0;

    public bool TryGetEntry(PageKey key, out PackFormat.IndexEntry entry)
    {
        int i = Array.BinarySearch(_keys, key.Value);
        if (i < 0) { entry = default; return false; }
        ulong loc = _locations[i];
        entry = new PackFormat.IndexEntry(_keys[i], loc >> OffsetShift, (uint)(loc >> 1 & MaxBlobLength),
            (uint)(loc & 1) * PackFormat.FlagConstant);
        return true;
    }

    /// <summary>
    /// True if any page in rows [y0, y1] and columns [x0, x1] exists. One binary search per row, because keys
    /// are row-major (y above x).
    /// </summary>
    public bool AnyInRect(int x0, int y0, int x1, int y1)
    {
        for (int y = y0; y <= y1; y++)
        {
            ulong lo = new PageKey(Face, Level, x0, y).Value;
            int i = Array.BinarySearch(_keys, lo);
            if (i >= 0) return true;
            i = ~i;
            if (i < _keys.Length && _keys[i] <= new PageKey(Face, Level, x1, y).Value) return true;
        }
        return false;
    }

    /// <summary>All keys in the pack, ascending.</summary>
    public ReadOnlySpan<ulong> Keys => _keys;

    /// <summary>Reads and decodes one page. Returns false if the page is not in this pack.</summary>
    public bool TryLoad(PageKey key, Span<byte> rgba)
    {
        if (!TryGetEntry(key, out var e)) return false;
        byte[] blob = ArrayPool<byte>.Shared.Rent((int)e.Length);
        try
        {
            var span = blob.AsSpan(0, (int)e.Length);
            ReadExactly(_handle, span, (long)e.Offset);
            PackFormat.DecodeBlob(span, e.IsConstant, rgba);
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(blob);
        }
    }

    private static void ReadExactly(SafeFileHandle handle, Span<byte> dest, long offset)
    {
        while (!dest.IsEmpty)
        {
            int n = RandomAccess.Read(handle, dest, offset);
            if (n == 0) throw new EndOfStreamException($"unexpected end of pack at offset {offset}");
            dest = dest[n..];
            offset += n;
        }
    }

    public void Dispose() => _handle.Dispose();
}
