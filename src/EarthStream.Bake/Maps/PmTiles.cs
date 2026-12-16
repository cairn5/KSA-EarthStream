using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;

namespace EarthStream.Bake.Maps;

/// <summary>
/// Reads tiles out of one PMTiles v3 archive by byte ranges (github.com/protomaps/PMTiles, spec v3): a 127-byte header,
/// a root directory within the first 16 KB, leaf directories, and gzip-compressed tiles along a Hilbert curve.
/// Directories are kept decoded in memory; the bytes are cached by the source. Each read names its source, since a cache
/// delete closes the open ones. Thread-safe.
/// </summary>
public sealed class PmTiles
{
    private const int HeadBytes = 16384;
    private const int HeaderSize = 127;
    private const int MaxDepth = 4;          // the spec allows 3 directory levels in practice
    private const int MaxInflated = 64 << 20;

    private readonly record struct Entry(ulong TileId, ulong Offset, uint Length, uint Run);

    private readonly string _id;
    private readonly Entry[] _root;
    private readonly ulong _leafAt, _dataAt;
    private readonly bool _gzipDirectories, _gzipTiles;
    private readonly ConcurrentDictionary<ulong, Lazy<Task<Entry[]>>> _leaves = new();

    private PmTiles(IRangeSource source, byte[] head)
    {
        _id = source.Id;
        ulong At(int o) => BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(o));
        _leafAt = At(40);
        _dataAt = At(56);
        _gzipDirectories = Compression(head[97], "directory");
        _gzipTiles = Compression(head[98], "tile");
        MinZoom = head[100];
        MaxZoom = head[101];
        ulong rootAt = At(8), rootLength = At(16);
        if (rootAt + rootLength > (ulong)head.Length) throw new InvalidDataException($"{source.Id}: root directory outside the first {HeadBytes} bytes");
        _root = ParseDirectory(head.AsSpan((int)rootAt, (int)rootLength));
    }

    public int MinZoom { get; }
    public int MaxZoom { get; }

    public static async Task<PmTiles> OpenAsync(IRangeSource source, CancellationToken ct = default)
    {
        byte[] head = (await source.ReadAsync(0, HeadBytes, ct)).ToArray();
        if (head.Length < HeaderSize || !head.AsSpan(0, 7).SequenceEqual("PMTiles"u8) || head[7] != 3)
            throw new InvalidDataException($"{source.Id}: not a PMTiles v3 file");
        return new PmTiles(source, head);
    }

    private static bool Compression(byte code, string what) => code switch
    {
        0 or 1 => false,
        2 => true,
        _ => throw new InvalidDataException($"unsupported {what} compression {code}"),
    };

    /// <summary>The tile's bytes, inflated; null when the archive has none there.</summary>
    public async Task<byte[]?> ReadTileAsync(IRangeSource source, int z, int x, int y, CancellationToken ct = default)
    {
        if (z < MinZoom || z > MaxZoom) return null;
        ulong id = TileId(z, x, y);
        Entry[] directory = _root;
        for (int depth = 0; depth < MaxDepth; depth++)
        {
            if (Find(directory, id) is not { } e) return null;
            if (e.Run > 0)
            {
                var bytes = await ReadAsync(source, _dataAt + e.Offset, e.Length, ct);
                return _gzipTiles ? Inflate(bytes.Span) : bytes.ToArray();
            }
            directory = await LeafAsync(source, e, ct);
        }
        throw new InvalidDataException($"{_id}: directories nested too deep");
    }

    private Task<Entry[]> LeafAsync(IRangeSource source, Entry e, CancellationToken ct)
    {
        if (_leaves.Count > 256) _leaves.Clear();
        var lazy = _leaves.GetOrAdd(e.Offset, _ => new Lazy<Task<Entry[]>>(async () =>
            ParseDirectory((await ReadAsync(source, _leafAt + e.Offset, e.Length, CancellationToken.None)).Span)));
        var t = lazy.Value;
        if (t.IsFaulted || t.IsCanceled) _leaves.TryRemove(new KeyValuePair<ulong, Lazy<Task<Entry[]>>>(e.Offset, lazy));
        return t.WaitAsync(ct);
    }

    private async Task<ReadOnlyMemory<byte>> ReadAsync(IRangeSource source, ulong offset, uint length, CancellationToken ct)
    {
        if (length > MaxInflated) throw new InvalidDataException($"{_id}: {length} bytes at {offset} is not a tile");
        var m = await source.ReadAsync((long)offset, (int)length, ct);
        if (m.Length != length) throw new InvalidDataException($"{_id}: {m.Length} of {length} bytes at {offset}");
        return m;
    }

    /// <summary>The entry holding <paramref name="id"/>: a run of equal tiles, or a leaf directory (run 0); null if none.</summary>
    private static Entry? Find(Entry[] entries, ulong id)
    {
        int lo = 0, hi = entries.Length - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (entries[mid].TileId <= id) lo = mid + 1;
            else hi = mid - 1;
        }
        if (hi < 0) return null;
        Entry e = entries[hi];
        return e.Run == 0 || id - e.TileId < e.Run ? e : null;
    }

    private Entry[] ParseDirectory(ReadOnlySpan<byte> stored)
    {
        ReadOnlySpan<byte> b = _gzipDirectories ? Inflate(stored) : stored;
        int p = 0;
        ulong n = Varint.Read(b, ref p);
        if (n > (ulong)b.Length) throw new InvalidDataException($"{_id}: damaged directory");
        var ids = new ulong[n];
        var runs = new uint[n];
        var lengths = new uint[n];
        ulong id = 0;
        for (ulong i = 0; i < n; i++) ids[i] = id += Varint.Read(b, ref p);
        for (ulong i = 0; i < n; i++) runs[i] = checked((uint)Varint.Read(b, ref p));
        for (ulong i = 0; i < n; i++) lengths[i] = checked((uint)Varint.Read(b, ref p));
        var entries = new Entry[n];
        for (ulong i = 0; i < n; i++)
        {
            ulong v = Varint.Read(b, ref p);
            // 0 = straight after the one before; otherwise the offset plus one.
            ulong offset = v == 0 ? (i > 0 ? entries[i - 1].Offset + entries[i - 1].Length : throw new InvalidDataException("damaged directory")) : v - 1;
            entries[i] = new Entry(ids[i], offset, lengths[i], runs[i]);
        }
        return entries;
    }

    internal static byte[] Inflate(ReadOnlySpan<byte> gzip)
    {
        // A gzip ends with the length of what it holds, so the memory is taken once and at its right size.
        if (gzip.Length < 18) throw new InvalidDataException("tile cut short");
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(gzip[^4..]);
        if (length > MaxInflated) throw new InvalidDataException("tile inflates to more than 64 MB");
        byte[] packed = System.Buffers.ArrayPool<byte>.Shared.Rent(gzip.Length);
        try
        {
            gzip.CopyTo(packed);
            using var unzip = new GZipStream(new MemoryStream(packed, 0, gzip.Length), CompressionMode.Decompress);
            var output = GC.AllocateUninitializedArray<byte>((int)length);
            if (unzip.ReadAtLeast(output, output.Length, throwOnEndOfStream: false) < output.Length || unzip.ReadByte() >= 0) throw new InvalidDataException("tile of another length than it says");
            return output;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(packed);
        }
    }

    /// <summary>Position of a tile in the archive's order: all coarser zooms, then the Hilbert curve of its own.</summary>
    public static ulong TileId(int z, int x, int y)
    {
        if (z is < 0 or > 31 || x < 0 || y < 0 || x >= 1L << z || y >= 1L << z) throw new ArgumentOutOfRangeException(nameof(z), $"no tile {z}/{x}/{y}");
        ulong id = ((1UL << (2 * z)) - 1) / 3;
        long tx = x, ty = y;
        for (int a = z - 1; a >= 0; a--)
        {
            long s = 1L << a;
            long rx = (tx & s) != 0 ? 1 : 0, ry = (ty & s) != 0 ? 1 : 0;
            id += (ulong)((3 * rx) ^ ry) << (2 * a);
            if (ry == 0)
            {
                if (rx == 1)
                {
                    tx = s - 1 - (tx & (s - 1));
                    ty = s - 1 - (ty & (s - 1));
                }
                (tx, ty) = (ty, tx);
            }
            tx &= s - 1;
            ty &= s - 1;
        }
        return id;
    }
}

/// <summary>Little-endian base-128 integers (protobuf, PMTiles).</summary>
internal static class Varint
{
    public static ulong Read(ReadOnlySpan<byte> b, ref int p)
    {
        ulong v = 0;
        for (int shift = 0; shift < 64; shift += 7)
        {
            if (p >= b.Length) throw new InvalidDataException("data ends inside a number");
            byte c = b[p++];
            v |= (ulong)(c & 0x7F) << shift;
            if (c < 0x80) return v;
        }
        throw new InvalidDataException("number longer than 64 bits");
    }
}
