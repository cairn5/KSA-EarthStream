namespace EarthStream.Bake.Tiff;

/// <summary>
/// A GeoTIFF / Cloud Optimized GeoTIFF read through an <see cref="IRangeSource"/>: classic TIFF or BigTIFF, either
/// byte order, tiled or stripped, chunky or separate planes; compression none, LZW or DEFLATE; predictors 1, 2, 3.
/// <para>Open reads the header and every IFD (normally one 64 KB read for a GDAL COG). Tile reads fetch one byte
/// range per tile (per band for planar Separate). Safe for concurrent tile and window reads.</para>
/// <para>Decoded samples are pixel-interleaved and little-endian; see <see cref="RasterBuffer"/>.</para>
/// </summary>
public sealed class CogFile
{
    private CogFile(IRangeSource source, bool bigTiff, bool littleEndian, IReadOnlyList<CogLevel> levels, GeoKeys? geoKeys)
    {
        Source = source;
        IsBigTiff = bigTiff;
        IsLittleEndian = littleEndian;
        Levels = levels;
        GeoKeys = geoKeys;
    }

    public IRangeSource Source { get; }
    public bool IsBigTiff { get; }
    /// <summary>The file's byte order (decoded samples are always little-endian).</summary>
    public bool IsLittleEndian { get; }
    /// <summary>Full resolution first, then overviews in decreasing size. Internal mask IFDs are not levels.</summary>
    public IReadOnlyList<CogLevel> Levels { get; }
    /// <summary>The GeoKeyDirectory of the first IFD, or null if the file is not a GeoTIFF.</summary>
    public GeoKeys? GeoKeys { get; }
    /// <summary>EPSG code of the CRS (projected if any, else geographic), or null.</summary>
    public int? Epsg => GeoKeys?.Epsg;
    public GeoRasterType RasterType => GeoKeys?.RasterType ?? GeoRasterType.Unknown;
    public CogLevel FullResolution => Levels[0];

    /// <summary>Reads the header and IFD chain. Throws <see cref="InvalidDataException"/> for a malformed file.</summary>
    public static Task<CogFile> OpenAsync(IRangeSource source, CancellationToken ct = default) =>
        OpenAsync(source, TiffParser.DefaultPrefixBytes, TiffParser.DefaultChunkBytes, ct);

    /// <summary>As <see cref="OpenAsync(IRangeSource, CancellationToken)"/> with explicit header read sizes (tests).</summary>
    internal static async Task<CogFile> OpenAsync(IRangeSource source, int prefixBytes, int chunkBytes, CancellationToken ct = default)
    {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("the TIFF reader assumes a little-endian host");
        var p = await TiffParser.ParseAsync(source, ct, prefixBytes, chunkBytes);
        var first = p.Ifds[0];
        var keys = GeoKeys.Parse(first);
        var rasterType = keys?.RasterType ?? GeoRasterType.Unknown;
        var full = new CogLevel(source, first, 0, null, rasterType);
        var overviews = new List<(TiffIfd Ifd, long Width)>();
        foreach (var ifd in p.Ifds.Skip(1))
        {
            long type = ifd.GetLong(TiffTag.NewSubfileType, 0);
            // Bit 0 reduced resolution; bit 2 transparency mask (GDAL internal masks and their overviews are skipped).
            if ((type & 1) == 0 || (type & 4) != 0) continue;
            overviews.Add((ifd, ifd.GetLong(TiffTag.ImageWidth, 0)));
        }
        var levels = new List<CogLevel> { full };
        foreach (var (ifd, _) in overviews.OrderByDescending(o => o.Width))
            levels.Add(new CogLevel(source, ifd, levels.Count, full, rasterType));
        return new CogFile(source, p.BigTiff, p.LittleEndian, levels, keys);
    }

    /// <summary>
    /// Decodes one whole tile (strip, for stripped files), padding included: TileWidth x TileHeight pixels, all bands.
    /// A sparse tile (offset and byte count 0) comes back filled with NoData (or zeros).
    /// Throws <see cref="NotSupportedException"/> for a compression or predictor the reader does not decode.
    /// </summary>
    public Task<RasterBuffer> ReadTileAsync(int level, int tileX, int tileY, CancellationToken ct = default) => ReadTileAsync(level, tileX, tileY, null, ct);

    private async Task<RasterBuffer> ReadTileAsync(int level, int tileX, int tileY, Scratch? scratch, CancellationToken ct)
    {
        var lv = Level(level);
        if ((uint)tileX >= (uint)lv.TilesAcross || (uint)tileY >= (uint)lv.TilesDown)
            throw new ArgumentOutOfRangeException(nameof(tileX), $"tile ({tileX}, {tileY}) is outside {lv.TilesAcross} x {lv.TilesDown}");
        var table = await lv.GetChunkTableAsync().WaitAsync(ct);
        int bands = lv.SamplesPerPixel, bps = lv.BytesPerSample;
        int tileIndex = tileY * lv.TilesAcross + tileX;
        if (lv.Planar == TiffPlanar.Chunky)
        {
            var data = await ReadChunkAsync(lv, table, tileIndex, tileY, bands, scratch, ct);
            return new RasterBuffer(lv.TileWidth, lv.TileHeight, bands, lv.SampleType, data);
        }

        int perPlane = lv.TilesAcross * lv.TilesDown;
        var planes = new Task<byte[]>[bands];
        for (int b = 0; b < bands; b++) planes[b] = ReadChunkAsync(lv, table, b * perPlane + tileIndex, tileY, 1, scratch, ct);
        await Task.WhenAll(planes);
        int pixels = lv.TileWidth * lv.TileHeight;
        var outBytes = scratch?.Bytes(pixels * bands * bps) ?? new byte[pixels * bands * bps];
        for (int b = 0; b < bands; b++)
        {
            var src = planes[b].Result;
            for (int i = 0; i < pixels; i++)
                src.AsSpan(i * bps, bps).CopyTo(outBytes.AsSpan((i * bands + b) * bps, bps));
        }
        return new RasterBuffer(lv.TileWidth, lv.TileHeight, bands, lv.SampleType, outBytes);
    }

    /// <summary>
    /// Reads the window [x0, x0+width) x [y0, y0+height) of a level, assembling the tiles it touches (read concurrently).
    /// The window may extend past the image; pixels outside are NoData when the level has a representable NoData,
    /// else zero.
    /// </summary>
    public async Task<RasterBuffer> ReadWindowAsync(int level, int x0, int y0, int width, int height, CancellationToken ct = default, Scratch? scratch = null)
    {
        var lv = Level(level);
        using var tiles = new Scratch();
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "window must be non-empty");
        int bands = lv.SamplesPerPixel, bps = lv.BytesPerSample, pixBytes = bands * bps;
        int size = checked(width * height * pixBytes);
        var result = scratch?.Bytes(size) ?? new byte[size];

        int ix0 = Math.Max(x0, 0), iy0 = Math.Max(y0, 0);
        int ix1 = (int)Math.Min((long)x0 + width, lv.Width), iy1 = (int)Math.Min((long)y0 + height, lv.Height);
        bool inside = ix0 == x0 && iy0 == y0 && ix1 == x0 + width && iy1 == y0 + height;
        if (!inside) RasterBuffer.Fill(result.AsSpan(0, size), lv.NoDataSample);
        if (ix0 >= ix1 || iy0 >= iy1) return new RasterBuffer(width, height, bands, lv.SampleType, result);

        int tx0 = ix0 / lv.TileWidth, tx1 = (ix1 - 1) / lv.TileWidth;
        int ty0 = iy0 / lv.TileHeight, ty1 = (iy1 - 1) / lv.TileHeight;
        var tasks = new List<(int Tx, int Ty, Task<RasterBuffer> Task)>();
        for (int ty = ty0; ty <= ty1; ty++)
            for (int tx = tx0; tx <= tx1; tx++)
                tasks.Add((tx, ty, ReadTileAsync(level, tx, ty, tiles, ct)));
        await Task.WhenAll(tasks.Select(t => t.Task));

        foreach (var (tx, ty, task) in tasks)
        {
            var tile = task.Result;
            int tileX0 = tx * lv.TileWidth, tileY0 = ty * lv.TileHeight;
            int cx0 = Math.Max(ix0, tileX0), cx1 = Math.Min(ix1, tileX0 + lv.TileWidth);
            int cy0 = Math.Max(iy0, tileY0), cy1 = Math.Min(iy1, tileY0 + lv.TileHeight);
            int rowLen = (cx1 - cx0) * pixBytes;
            for (int y = cy0; y < cy1; y++)
            {
                var src = tile.Data.AsSpan(((y - tileY0) * lv.TileWidth + (cx0 - tileX0)) * pixBytes, rowLen);
                src.CopyTo(result.AsSpan((int)(((long)(y - y0) * width + (cx0 - x0)) * pixBytes), rowLen));
            }
        }
        return new RasterBuffer(width, height, bands, lv.SampleType, result);
    }

    private CogLevel Level(int level) =>
        (uint)level < (uint)Levels.Count ? Levels[level] : throw new ArgumentOutOfRangeException(nameof(level), $"level {level} of {Levels.Count}");

    /// <summary>Fetches and decodes one compressed chunk into TileWidth x TileHeight x samples samples, little-endian.</summary>
    private async Task<byte[]> ReadChunkAsync(CogLevel lv, CogLevel.ChunkTable table, int chunk, int tileY, int samples, Scratch? scratch, CancellationToken ct)
    {
        int bps = lv.BytesPerSample;
        int rowBytes = lv.TileWidth * samples * bps;
        int size = checked(rowBytes * lv.TileHeight);
        var buf = scratch?.Bytes(size) ?? new byte[size];
        long offset = table.Offsets[chunk], count = table.ByteCounts[chunk];
        if (count == 0)
        {
            RasterBuffer.Fill(buf.AsSpan(0, size), lv.NoDataSample);
            return buf;
        }
        if (lv.Compression is not (TiffCompression.None or TiffCompression.Lzw or TiffCompression.Deflate or TiffCompression.AdobeDeflate or TiffCompression.WebP))
            throw new NotSupportedException($"{Source.Id}: TIFF compression {(int)lv.Compression} ({lv.Compression}) is not supported; only none (1), LZW (5), DEFLATE (8, 32946) and WebP (50001: lossless VP8L, lossy VP8 key frames) are");
        if (lv.Compression == TiffCompression.WebP && (bps != 1 || (lv.Planar != TiffPlanar.Chunky && samples > 1)))
            throw new NotSupportedException($"{Source.Id}: WebP tiles must be 8-bit and pixel-interleaved");
        if (lv.Predictor is not (1 or 2 or 3))
            throw new NotSupportedException($"{Source.Id}: TIFF predictor {lv.Predictor} is not supported");
        if (lv.Predictor == 3 && !lv.SampleType.IsFloat())
            throw new NotSupportedException($"{Source.Id}: floating-point predictor on {lv.SampleType} samples");
        if (count > int.MaxValue) throw new InvalidDataException($"{Source.Id}: tile of {count} bytes");

        var raw = await Source.ReadAsync(offset, (int)count, ct);
        if (raw.Length < count) throw new InvalidDataException($"{Source.Id}: L{lv.Index} chunk {chunk} at {offset} (+{count}) is past the end of the file");

        int produced;
        try
        {
            produced = lv.Compression == TiffCompression.WebP
                ? WebP.Decode(raw.Span, buf.AsSpan(0, size), lv.TileWidth, lv.TileHeight, samples)
                : Codecs.Decompress(lv.Compression, raw, buf.AsSpan(0, size));
        }
        catch (InvalidDataException e) { throw new InvalidDataException($"{Source.Id}: L{lv.Index} chunk {chunk}: {e.Message}", e); }

        int validRows = Math.Min(lv.TileHeight, lv.Height - tileY * lv.TileHeight);
        if (produced < (long)validRows * rowBytes)
            throw new InvalidDataException($"{Source.Id}: L{lv.Index} chunk {chunk} decoded to {produced} bytes, expected {(long)validRows * rowBytes}");

        switch (lv.Predictor)
        {
            case 3:
                Predictors.UndoFloatingPoint(buf.AsSpan(0, size), lv.TileHeight, lv.TileWidth, samples, bps, new byte[rowBytes]);
                break;
            case 2:
                if (!IsLittleEndian && bps > 1) Predictors.Swap(buf.AsSpan(0, size), bps);
                Predictors.UndoHorizontal(buf.AsSpan(0, size), lv.TileHeight, lv.TileWidth, samples, bps);
                break;
            default:
                if (!IsLittleEndian && bps > 1) Predictors.Swap(buf.AsSpan(0, size), bps);
                break;
        }
        return buf;
    }
}
