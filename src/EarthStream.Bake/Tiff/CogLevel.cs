namespace EarthStream.Bake.Tiff;

/// <summary>
/// One resolution level of a (Cloud Optimized) GeoTIFF: the full-resolution image (index 0) or a reduced-resolution
/// overview IFD (NewSubfileType bit 0). Immutable apart from the lazily loaded tile offset and byte-count tables.
/// Strip-organised images are exposed as tiles of <see cref="Width"/> x RowsPerStrip.
/// </summary>
public sealed class CogLevel
{
    private readonly IRangeSource _src;
    private readonly TiffIfd _ifd;
    private readonly object _lock = new();
    private Task<ChunkTable>? _table;

    internal CogLevel(IRangeSource src, TiffIfd ifd, int index, CogLevel? full, GeoRasterType rasterType)
    {
        _src = src;
        _ifd = ifd;
        Index = index;
        IfdOffset = ifd.Offset;
        NewSubfileType = (int)ifd.GetLong(TiffTag.NewSubfileType, 0);
        Width = Positive(ifd.GetLong(TiffTag.ImageWidth, 0), "ImageWidth");
        Height = Positive(ifd.GetLong(TiffTag.ImageLength, 0), "ImageLength");
        SamplesPerPixel = Positive(ifd.GetLong(TiffTag.SamplesPerPixel, 1), "SamplesPerPixel");

        var bits = ifd.GetLongs(TiffTag.BitsPerSample) ?? [1];
        if (bits.Any(b => b != bits[0])) throw new NotSupportedException($"{src.Id}: IFD {index} has mixed bits per sample");
        BitsPerSample = (int)bits[0];
        var fmts = ifd.GetLongs(TiffTag.SampleFormat) ?? [1];
        if (fmts.Any(f => f != fmts[0])) throw new NotSupportedException($"{src.Id}: IFD {index} has mixed sample formats");
        SampleFormat = (TiffSampleFormat)fmts[0];
        SampleType = SampleTypeInfo.From(SampleFormat, BitsPerSample)
            ?? throw new NotSupportedException($"{src.Id}: IFD {index}: {BitsPerSample}-bit samples of format {(int)SampleFormat} are not supported");

        Planar = (TiffPlanar)ifd.GetLong(TiffTag.PlanarConfiguration, 1);
        if (Planar is not (TiffPlanar.Chunky or TiffPlanar.Separate)) throw new InvalidDataException($"{src.Id}: bad PlanarConfiguration {(int)Planar}");
        if (SamplesPerPixel == 1) Planar = TiffPlanar.Chunky; // the same layout either way
        Compression = (TiffCompression)ifd.GetLong(TiffTag.Compression, 1);
        Predictor = (int)ifd.GetLong(TiffTag.Predictor, 1);
        Photometric = (int)ifd.GetLong(TiffTag.Photometric, -1);

        IsTiled = ifd.Has(TiffTag.TileWidth);
        if (IsTiled)
        {
            TileWidth = Positive(ifd.GetLong(TiffTag.TileWidth, 0), "TileWidth");
            TileHeight = Positive(ifd.GetLong(TiffTag.TileLength, 0), "TileLength");
        }
        else
        {
            TileWidth = Width;
            long rps = ifd.GetLong(TiffTag.RowsPerStrip, uint.MaxValue);
            TileHeight = (int)Math.Clamp(rps, 1, Height);
        }
        TilesAcross = (Width + TileWidth - 1) / TileWidth;
        TilesDown = (Height + TileHeight - 1) / TileHeight;

        NoDataText = ifd.GetAscii(TiffTag.GdalNoData) ?? full?.NoDataText;
        NoData = TiffParser.ParseNoData(NoDataText);
        NoDataSample = NoData is double nd ? RasterBuffer.EncodeSample(SampleType, nd) : null;

        if (full == null) Transform = GeoKeys.Transform(ifd, rasterType);
        else if (full.Transform is RasterTransform t)
            Transform = t.Scaled((double)full.Width / Width, (double)full.Height / Height);

        long chunks = (long)TilesAcross * TilesDown * (Planar == TiffPlanar.Separate ? SamplesPerPixel : 1);
        ushort offTag = IsTiled ? TiffTag.TileOffsets : TiffTag.StripOffsets;
        ushort cntTag = IsTiled ? TiffTag.TileByteCounts : TiffTag.StripByteCounts;
        if (!ifd.Entries.TryGetValue(offTag, out var offE) || !ifd.Entries.TryGetValue(cntTag, out var cntE))
            throw new InvalidDataException($"{src.Id}: IFD {index} has no {(IsTiled ? "tile" : "strip")} offsets or byte counts");
        if (offE.Count < chunks || cntE.Count < chunks)
            throw new InvalidDataException($"{src.Id}: IFD {index} lists {offE.Count} chunks, needs {chunks}");
        ChunkCount = (int)chunks;
        if (offE.Data != null && cntE.Data != null)
            _table = Task.FromResult(new ChunkTable(Decode(offE, ifd.LittleEndian), Decode(cntE, ifd.LittleEndian)));
        _offsetsEntry = offE;
        _countsEntry = cntE;
    }

    private readonly TiffEntry _offsetsEntry, _countsEntry;

    /// <summary>0 = full resolution, 1.. = overviews in decreasing size.</summary>
    public int Index { get; }
    public long IfdOffset { get; }
    public int NewSubfileType { get; }
    public int Width { get; }
    public int Height { get; }
    /// <summary>True for a tiled IFD; false for strips (then TileWidth = Width, TileHeight = RowsPerStrip).</summary>
    public bool IsTiled { get; }
    public int TileWidth { get; }
    public int TileHeight { get; }
    public int TilesAcross { get; }
    public int TilesDown { get; }
    public int SamplesPerPixel { get; }
    public int BitsPerSample { get; }
    public TiffSampleFormat SampleFormat { get; }
    public SampleType SampleType { get; }
    public int BytesPerSample => BitsPerSample / 8;
    public TiffPlanar Planar { get; }
    public TiffCompression Compression { get; }
    public int Predictor { get; }
    /// <summary>PhotometricInterpretation (0 min-is-white, 1 min-is-black, 2 RGB, ...), -1 if absent.</summary>
    public int Photometric { get; }
    /// <summary>GDAL_NODATA (tag 42113) parsed; inherited from the full-resolution IFD when an overview lacks it.</summary>
    public double? NoData { get; }
    public string? NoDataText { get; }
    /// <summary>Pixel-corner to CRS affine (see <see cref="RasterTransform"/>); overviews are the full-res transform scaled by the size ratio.</summary>
    public RasterTransform? Transform { get; }
    /// <summary>Number of compressed chunks (tiles or strips, times bands when planar is Separate).</summary>
    public int ChunkCount { get; }

    /// <summary>NoData as one sample in <see cref="SampleType"/>, null if absent or not representable; used to fill sparse tiles and out-of-image pixels.</summary>
    internal byte[]? NoDataSample { get; }
    internal TiffIfd Ifd => _ifd;

    /// <summary>The part of tile (tileX, tileY) inside the image (tiles at the right and bottom edges are padded).</summary>
    public (int Width, int Height) ValidTileSize(int tileX, int tileY) =>
        (Math.Min(TileWidth, Width - tileX * TileWidth), Math.Min(TileHeight, Height - tileY * TileHeight));

    internal sealed record ChunkTable(long[] Offsets, long[] ByteCounts);

    /// <summary>Tile offsets and byte counts: decoded at open when the header reads held them, else one read of each array, cached.</summary>
    internal Task<ChunkTable> GetChunkTableAsync()
    {
        lock (_lock)
        {
            if (_table == null || _table.IsFaulted || _table.IsCanceled) _table = LoadTableAsync();
            return _table;
        }
    }

    private async Task<ChunkTable> LoadTableAsync()
    {
        var a = LoadArrayAsync(_offsetsEntry);
        var b = LoadArrayAsync(_countsEntry);
        return new ChunkTable(await a.ConfigureAwait(false), await b.ConfigureAwait(false));
    }

    private async Task<long[]> LoadArrayAsync(TiffEntry e)
    {
        if (e.Data != null) return Decode(e, _ifd.LittleEndian);
        long len = Math.Min(e.ByteLength, (long)ChunkCount * e.TypeSize);
        if (len > int.MaxValue) throw new InvalidDataException($"{_src.Id}: tile table too large");
        // Shared by every caller, so not cancelled by any one of them.
        var mem = await _src.ReadAsync(e.ValueOffset, (int)len, CancellationToken.None).ConfigureAwait(false);
        if (mem.Length < len) throw new InvalidDataException($"{_src.Id}: tile table of IFD {Index} is past the end of the file");
        var r = new long[len / e.TypeSize];
        for (int i = 0; i < r.Length; i++) r[i] = TiffParser.ReadInteger(e.Type, mem.Span, i, _ifd.LittleEndian);
        return r;
    }

    private static long[] Decode(TiffEntry e, bool le)
    {
        var r = new long[e.Count];
        for (int i = 0; i < r.Length; i++) r[i] = TiffParser.ReadInteger(e, i, le);
        return r;
    }

    private int Positive(long v, string what) =>
        v > 0 && v <= int.MaxValue ? (int)v : throw new InvalidDataException($"{_src.Id}: IFD at {_ifd.Offset}: bad {what} {v}");

    public override string ToString() =>
        $"L{Index} {Width}x{Height} tiles {TileWidth}x{TileHeight} {SamplesPerPixel}x{SampleType} {Planar} {Compression} pred {Predictor}";
}
