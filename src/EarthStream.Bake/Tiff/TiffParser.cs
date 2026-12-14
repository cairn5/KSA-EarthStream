using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace EarthStream.Bake.Tiff;

/// <summary>One IFD entry. <see cref="Data"/> holds the raw value bytes in file byte order once loaded.</summary>
internal sealed class TiffEntry
{
    public required ushort Tag { get; init; }
    public required ushort Type { get; init; }
    public required long Count { get; init; }
    /// <summary>File offset of the values when they do not fit in the entry; -1 when inline.</summary>
    public required long ValueOffset { get; init; }
    public byte[]? Data { get; set; }

    public int TypeSize => TiffParser.TypeSize(Type);
    public long ByteLength => Count * TypeSize;
}

/// <summary>One parsed IFD: its entries by tag, loaded except (possibly) the strip/tile offset and byte-count arrays.</summary>
internal sealed class TiffIfd
{
    public required long Offset { get; init; }
    public required Dictionary<ushort, TiffEntry> Entries { get; init; }
    public required bool LittleEndian { get; init; }

    public bool Has(ushort tag) => Entries.ContainsKey(tag);

    public long GetLong(ushort tag, long fallback, int index = 0)
    {
        if (!Entries.TryGetValue(tag, out var e) || e.Data == null || index >= e.Count) return fallback;
        return TiffParser.ReadInteger(e, index, LittleEndian);
    }

    /// <summary>All values of an integer tag; the same value repeated means "all equal" checks are up to the caller.</summary>
    public long[]? GetLongs(ushort tag)
    {
        if (!Entries.TryGetValue(tag, out var e) || e.Data == null) return null;
        var r = new long[e.Count];
        for (int i = 0; i < r.Length; i++) r[i] = TiffParser.ReadInteger(e, i, LittleEndian);
        return r;
    }

    public double[]? GetDoubles(ushort tag)
    {
        if (!Entries.TryGetValue(tag, out var e) || e.Data == null) return null;
        var r = new double[e.Count];
        for (int i = 0; i < r.Length; i++) r[i] = TiffParser.ReadReal(e, i, LittleEndian);
        return r;
    }

    public string? GetAscii(ushort tag)
    {
        if (!Entries.TryGetValue(tag, out var e) || e.Data == null) return null;
        return Encoding.ASCII.GetString(e.Data).TrimEnd('\0');
    }
}

/// <summary>
/// Reads the TIFF header and the whole IFD chain with few range reads: a 64 KB prefix first (GDAL COGs keep every IFD
/// and usually the tile arrays there), then 16 KB chunks for anything outside what has been fetched.
/// </summary>
internal sealed class TiffParser
{
    internal const int DefaultPrefixBytes = 64 * 1024;
    internal const int DefaultChunkBytes = 16 * 1024;
    private const int MaxEagerTagBytes = 1 << 20;
    private const int MaxIfds = 4096;

    private readonly IRangeSource _src;
    private readonly List<(long Start, byte[] Bytes)> _chunks = [];

    public bool LittleEndian { get; private set; }
    public bool BigTiff { get; private set; }
    public List<TiffIfd> Ifds { get; } = [];

    private readonly int _prefixBytes, _chunkBytes;

    private TiffParser(IRangeSource src, int prefixBytes, int chunkBytes)
    {
        _src = src;
        _prefixBytes = prefixBytes;
        _chunkBytes = chunkBytes;
    }

    /// <param name="prefixBytes">Size of the first read (tests make it tiny to force the lazy paths).</param>
    /// <param name="chunkBytes">Minimum size of later header reads.</param>
    public static async Task<TiffParser> ParseAsync(IRangeSource src, CancellationToken ct,
        int prefixBytes = DefaultPrefixBytes, int chunkBytes = DefaultChunkBytes)
    {
        var p = new TiffParser(src, prefixBytes, chunkBytes);
        await p.RunAsync(ct).ConfigureAwait(false);
        return p;
    }

    /// <summary>
    /// Bytes [offset, offset+length) from the already fetched chunks, or null. Used after parsing to decode tile arrays
    /// that happened to sit inside the header reads, so they cost no extra request.
    /// </summary>
    public byte[]? TryGetCached(long offset, long length)
    {
        foreach (var (start, bytes) in _chunks)
        {
            if (offset >= start && offset + length <= start + bytes.Length)
                return bytes.AsSpan((int)(offset - start), (int)length).ToArray();
        }
        return null;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var head = await GetAsync(0, 16, ct).ConfigureAwait(false);
        if (head.Length < 8) throw Bad("file shorter than a TIFF header");
        if (head[0] == (byte)'I' && head[1] == (byte)'I') LittleEndian = true;
        else if (head[0] == (byte)'M' && head[1] == (byte)'M') LittleEndian = false;
        else throw Bad("not a TIFF (no II/MM byte-order mark)");

        int magic = U16(head, 2);
        long next;
        if (magic == 42)
        {
            next = U32(head, 4);
        }
        else if (magic == 43)
        {
            BigTiff = true;
            if (head.Length < 16 || U16(head, 4) != 8 || U16(head, 6) != 0) throw Bad("bad BigTIFF header");
            next = (long)U64(head, 8);
        }
        else throw Bad($"bad TIFF magic {magic}");

        var seen = new HashSet<long>();
        while (next != 0)
        {
            if (!seen.Add(next) || Ifds.Count >= MaxIfds) throw Bad($"IFD chain loops or is too long at offset {next}");
            var ifd = await ReadIfdAsync(next, ct).ConfigureAwait(false);
            Ifds.Add(ifd.Ifd);
            next = ifd.Next;
        }
        if (Ifds.Count == 0) throw Bad("no IFD");
    }

    private async Task<(TiffIfd Ifd, long Next)> ReadIfdAsync(long offset, CancellationToken ct)
    {
        int countSize = BigTiff ? 8 : 2, entrySize = BigTiff ? 20 : 12, nextSize = BigTiff ? 8 : 4;
        var cb = await GetAsync(offset, countSize, ct).ConfigureAwait(false);
        if (cb.Length < countSize) throw Bad($"IFD at {offset} is past the end of the file");
        long n = BigTiff ? (long)U64(cb, 0) : U16(cb, 0);
        if (n <= 0 || n > 10000) throw Bad($"IFD at {offset} has {n} entries");
        int len = (int)(n * entrySize + nextSize);
        var b = await GetAsync(offset + countSize, len, ct).ConfigureAwait(false);
        if (b.Length < len) throw Bad($"IFD at {offset} is truncated");

        var entries = new Dictionary<ushort, TiffEntry>();
        for (int i = 0; i < n; i++)
        {
            int o = i * entrySize;
            ushort tag = U16(b, o), type = U16(b, o + 2);
            long count = BigTiff ? (long)U64(b, o + 4) : U32(b, o + 4);
            int valuePos = o + (BigTiff ? 12 : 8);
            int inlineSize = BigTiff ? 8 : 4;
            int ts = TypeSize(type);
            if (ts == 0 || count < 0) continue; // unknown type: skip the entry, as libtiff does
            long bytes = count * ts;
            TiffEntry e;
            if (bytes <= inlineSize)
            {
                e = new TiffEntry { Tag = tag, Type = type, Count = count, ValueOffset = -1, Data = b.AsSpan(valuePos, (int)bytes).ToArray() };
            }
            else
            {
                long vo = BigTiff ? (long)U64(b, valuePos) : U32(b, valuePos);
                e = new TiffEntry { Tag = tag, Type = type, Count = count, ValueOffset = vo };
            }
            entries[tag] = e; // a duplicate tag: the last one wins
        }
        long next = BigTiff ? (long)U64(b, (int)(n * entrySize)) : U32(b, (int)(n * entrySize));

        foreach (var e in entries.Values)
        {
            if (e.Data != null) continue;
            if (TiffParser.IsChunkArrayTag(e.Tag))
            {
                // Lazy: decoded now only if the header reads already hold it.
                if (e.ByteLength <= int.MaxValue) e.Data = TryGetCached(e.ValueOffset, e.ByteLength);
                continue;
            }
            if (e.ByteLength > MaxEagerTagBytes) continue;
            var d = await GetAsync(e.ValueOffset, (int)e.ByteLength, ct).ConfigureAwait(false);
            if (d.Length < e.ByteLength) throw Bad($"tag {e.Tag} values are past the end of the file");
            e.Data = d;
        }
        return (new TiffIfd { Offset = offset, Entries = entries, LittleEndian = LittleEndian }, next);
    }

    private static bool IsChunkArrayTag(ushort tag) => TiffTag.IsChunkArray(tag);

    /// <summary>Bytes at [offset, offset+length), from fetched chunks when possible, else one range read of at least 16 KB.</summary>
    private async Task<byte[]> GetAsync(long offset, int length, CancellationToken ct)
    {
        var hit = TryGetCached(offset, length);
        if (hit != null) return hit;
        int want = _chunks.Count == 0 ? Math.Max(length, _prefixBytes) : Math.Max(length, _chunkBytes);
        if (_src.Length is long total) want = (int)Math.Max(0, Math.Min(want, total - offset));
        var mem = await _src.ReadAsync(offset, want, ct).ConfigureAwait(false);
        var bytes = mem.ToArray();
        _chunks.Add((offset, bytes));
        return bytes.AsSpan(0, Math.Min(length, bytes.Length)).ToArray();
    }

    private InvalidDataException Bad(string msg) => new($"{_src.Id}: {msg}");

    private ushort U16(byte[] b, int o) => LittleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o)) : BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(o));
    private uint U32(byte[] b, int o) => LittleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o)) : BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(o));
    private ulong U64(byte[] b, int o) => LittleEndian ? BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(o)) : BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(o));

    public static int TypeSize(ushort type) => type switch
    {
        1 or 2 or 6 or 7 => 1,
        3 or 8 => 2,
        4 or 9 or 11 or 13 => 4,
        5 or 10 or 12 or 16 or 17 or 18 => 8,
        _ => 0,
    };

    /// <summary>Value <paramref name="i"/> of an integer-typed entry (BYTE, SHORT, LONG, LONG8, IFD, signed variants).</summary>
    public static long ReadInteger(TiffEntry e, int i, bool le) => ReadInteger(e.Type, e.Data!, i, le);

    public static long ReadInteger(ushort type, ReadOnlySpan<byte> d, int i, bool le) => type switch
    {
        1 or 7 or 2 => d[i],
        6 => (sbyte)d[i],
        3 => le ? BinaryPrimitives.ReadUInt16LittleEndian(d[(i * 2)..]) : BinaryPrimitives.ReadUInt16BigEndian(d[(i * 2)..]),
        8 => le ? BinaryPrimitives.ReadInt16LittleEndian(d[(i * 2)..]) : BinaryPrimitives.ReadInt16BigEndian(d[(i * 2)..]),
        4 or 13 => le ? BinaryPrimitives.ReadUInt32LittleEndian(d[(i * 4)..]) : BinaryPrimitives.ReadUInt32BigEndian(d[(i * 4)..]),
        9 => le ? BinaryPrimitives.ReadInt32LittleEndian(d[(i * 4)..]) : BinaryPrimitives.ReadInt32BigEndian(d[(i * 4)..]),
        16 or 18 => (long)(le ? BinaryPrimitives.ReadUInt64LittleEndian(d[(i * 8)..]) : BinaryPrimitives.ReadUInt64BigEndian(d[(i * 8)..])),
        17 => le ? BinaryPrimitives.ReadInt64LittleEndian(d[(i * 8)..]) : BinaryPrimitives.ReadInt64BigEndian(d[(i * 8)..]),
        _ => (long)ReadReal(type, d, i, le),
    };

    public static double ReadReal(TiffEntry e, int i, bool le) => ReadReal(e.Type, e.Data!, i, le);

    public static double ReadReal(ushort type, ReadOnlySpan<byte> d, int i, bool le)
    {
        switch (type)
        {
            case 11: return le ? BinaryPrimitives.ReadSingleLittleEndian(d[(i * 4)..]) : BinaryPrimitives.ReadSingleBigEndian(d[(i * 4)..]);
            case 12: return le ? BinaryPrimitives.ReadDoubleLittleEndian(d[(i * 8)..]) : BinaryPrimitives.ReadDoubleBigEndian(d[(i * 8)..]);
            case 5:
            {
                double num = le ? BinaryPrimitives.ReadUInt32LittleEndian(d[(i * 8)..]) : BinaryPrimitives.ReadUInt32BigEndian(d[(i * 8)..]);
                double den = le ? BinaryPrimitives.ReadUInt32LittleEndian(d[(i * 8 + 4)..]) : BinaryPrimitives.ReadUInt32BigEndian(d[(i * 8 + 4)..]);
                return num / den;
            }
            case 10:
            {
                double num = le ? BinaryPrimitives.ReadInt32LittleEndian(d[(i * 8)..]) : BinaryPrimitives.ReadInt32BigEndian(d[(i * 8)..]);
                double den = le ? BinaryPrimitives.ReadInt32LittleEndian(d[(i * 8 + 4)..]) : BinaryPrimitives.ReadInt32BigEndian(d[(i * 8 + 4)..]);
                return num / den;
            }
            default: return ReadInteger(type, d, i, le);
        }
    }

    /// <summary>Parses GDAL_NODATA text ("-999999", "nan", "inf") as GDAL does (invariant culture).</summary>
    public static double? ParseNoData(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string t = text.Trim();
        if (t.Equals("nan", StringComparison.OrdinalIgnoreCase)) return double.NaN;
        if (t.Equals("inf", StringComparison.OrdinalIgnoreCase) || t.Equals("+inf", StringComparison.OrdinalIgnoreCase)) return double.PositiveInfinity;
        if (t.Equals("-inf", StringComparison.OrdinalIgnoreCase)) return double.NegativeInfinity;
        return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
    }
}
