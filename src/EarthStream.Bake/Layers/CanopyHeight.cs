using EarthStream.Bake.Tiff;

namespace EarthStream.Bake.Layers;

/// <summary>
/// The Meta/WRI High Resolution Canopy Height Maps (2024, CC BY 4.0; https://registry.opendata.aws/dataforgood-fb-forests/)
/// as the on-demand vegetation source. Verified on the live bucket (15 Dec 2026):
/// <list type="bullet">
/// <item>one file per zoom-9 Web Mercator tile (about 78 km at the equator), <c>chm/&lt;quadkey&gt;.tif</c>: BigTIFF, 65536 px
/// square at 1.1943 m (EPSG:3857, pixel-is-area, the tile's own bounds), uint8 canopy height in metres, no nodata,
/// <b>stripped one row per strip</b> (not tiled, no overviews), DEFLATE with horizontal predictor 2, 140-160 MB a file
/// near Kennedy and Vandenberg;</item>
/// <item>a cloud mask on the same grid, <c>msk/&lt;quadkey&gt;.tif.msk</c>: classic TIFF, no georeferencing, uint8,
/// one-row strips, DEFLATE, about 6 MB. 255 marks pixels under cloud in the source imagery (about 0.1 % of the two
/// tiles sampled; the canopy height there is mostly 0), 0 everything else. (The bucket's readme says the opposite;
/// the data says this.)</item>
/// <item>only land tiles exist: 56,145 of 262,144, listed in <c>tiles.geojson</c> and compiled into
/// <see cref="CanopyTileIndexData"/> by <c>tools/baker/canopy_tiles.py</c>.</item>
/// </list>
/// A row of a full tile is about 2 KB compressed, so the client reads whole rows in bands of <see cref="BandRows"/>
/// (one range request each, shared by every page along that band) and decodes only the columns it needs.
/// </summary>
public static class CanopyHeight
{
    public const string Root = "https://dataforgood-fb-data.s3.amazonaws.com/forests/v1/alsgedi_global_v6_float/";
    public const int Zoom = 9;
    public const int TilesPerEdge = 1 << Zoom;
    public const int TilePixels = 65536;

    /// <summary>Global Web Mercator pixels per edge at the canopy map's resolution: 2^25.</summary>
    public const double WorldPixels = (double)TilesPerEdge * TilePixels;

    /// <summary>Web Mercator half extent, metres (pi times the WGS 84 semi-major axis).</summary>
    public const double HalfExtent = 20037508.342789244;

    /// <summary>Latitude limit of Web Mercator (degrees).</summary>
    public const double MaxLatitude = 85.05112877980659;

    /// <summary>Rows read per range request (aligned to multiples of this), so neighbouring pages share requests and cache entries.</summary>
    public const int BandRows = 256;

    /// <summary>Mask value of a pixel under cloud.</summary>
    public const byte Cloud = 255;

    public static string Quadkey(int x, int y, int zoom = Zoom)
    {
        var c = new char[zoom];
        for (int i = zoom; i > 0; i--)
        {
            int bit = 1 << (i - 1);
            c[zoom - i] = (char)('0' + ((x & bit) != 0 ? 1 : 0) + ((y & bit) != 0 ? 2 : 0));
        }
        return new string(c);
    }

    public static string ChmUrl(int x, int y) => $"{Root}chm/{Quadkey(x, y)}.tif";
    public static string MaskUrl(int x, int y) => $"{Root}msk/{Quadkey(x, y)}.tif.msk";

    /// <summary>Global pixel coordinates (x east from 180 W, y south from 85.05 N) of a latitude and longitude, in 2^25 px.</summary>
    public static (double X, double Y) GlobalPixel(double latDeg, double lonDeg)
    {
        double lat = Math.Clamp(latDeg, -MaxLatitude, MaxLatitude) * Math.PI / 180.0;
        double x = (lonDeg + 180.0) / 360.0 * WorldPixels;
        double y = (0.5 - Math.Log(Math.Tan(Math.PI / 4 + lat / 2)) / (2 * Math.PI)) * WorldPixels;
        return (x, y);
    }

    /// <summary>Web Mercator metres of a global pixel position (pixel corner coordinates).</summary>
    public static (double X, double Y) GlobalPixelToMercator(double px, double py)
    {
        double m = 2 * HalfExtent / WorldPixels;
        return (px * m - HalfExtent, HalfExtent - py * m);
    }

    /// <summary>
    /// Reads the window [x0, x0 + w) x [y0, y0 + h) of a single-band uint8 stripped TIFF (DEFLATE, LZW or none, predictor 1
    /// or 2) into a w x h array, row-major. Pixels outside the image are 0. Strips are fetched in bands of
    /// <see cref="BandRows"/> rows, one range request per band when its strips are stored together (they are in every
    /// file checked); each needed strip is inflated only up to the window's right edge.
    /// </summary>
    /// <exception cref="NotSupportedException">The file is tiled, has several bands or a sample type other than uint8.</exception>
    public static async Task<byte[]> ReadStripWindowAsync(CogFile file, int x0, int y0, int w, int h, CancellationToken ct = default)
    {
        var lv = file.FullResolution;
        if (lv.IsTiled || lv.SamplesPerPixel != 1 || lv.SampleType != SampleType.UInt8 || lv.Planar != TiffPlanar.Chunky)
            throw new NotSupportedException($"{file.Source.Id}: expected a single-band uint8 stripped TIFF, found {lv}");
        if (lv.Predictor is not (1 or 2))
            throw new NotSupportedException($"{file.Source.Id}: predictor {lv.Predictor} on a uint8 strip");
        if (w <= 0 || h <= 0) throw new ArgumentOutOfRangeException(nameof(w), "window must be non-empty");
        var result = new byte[(long)w * h];
        int ix0 = Math.Max(x0, 0), iy0 = Math.Max(y0, 0);
        int ix1 = (int)Math.Min((long)x0 + w, lv.Width), iy1 = (int)Math.Min((long)y0 + h, lv.Height);
        if (ix0 >= ix1 || iy0 >= iy1) return result;

        var table = await lv.GetChunkTableAsync().WaitAsync(ct).ConfigureAwait(false);
        int rps = lv.TileHeight;
        int s0 = iy0 / rps, s1 = (iy1 - 1) / rps;
        int perBand = Math.Max(1, BandRows / rps);
        int b0 = s0 / perBand, b1 = s1 / perBand;
        var bands = new List<Task<(int First, int End, long Base, ReadOnlyMemory<byte> Data, bool PerStrip)>>();
        for (int b = b0; b <= b1; b++)
            bands.Add(ReadBandAsync(file, table, b * perBand, Math.Min((b + 1) * perBand, lv.TilesDown), ct));
        await Task.WhenAll(bands).ConfigureAwait(false);

        // Columns 0..ix1 of a strip: predictor 2 accumulates from column 0, so the left part is decoded too. A strip of
        // one row is inflated only up to the window's right edge; a strip of several rows needs its whole rows.
        bool single = rps == 1;
        int stride = single ? ix1 : lv.Width;
        var scratch = new byte[(long)stride * rps];
        foreach (var t in bands)
        {
            var (first, end, baseOffset, data, perStrip) = t.Result;
            for (int s = Math.Max(first, s0); s < Math.Min(end, s1 + 1); s++)
            {
                ct.ThrowIfCancellationRequested();
                long off = table.Offsets[s], count = table.ByteCounts[s];
                int stripY0 = s * rps;
                int rows = Math.Min(rps, lv.Height - stripY0);
                if (count == 0) continue; // sparse strip: zeros
                ReadOnlyMemory<byte> raw = perStrip
                    ? await file.Source.ReadAsync(off, (int)count, ct).ConfigureAwait(false)
                    : data.Slice((int)(off - baseOffset), (int)count);
                if (raw.Length < count) throw new InvalidDataException($"{file.Source.Id}: strip {s} is past the end of the file");
                Span<byte> dest = scratch.AsSpan(0, single ? ix1 : stride * rows);
                int produced;
                try { produced = Codecs.Decompress(lv.Compression, raw, dest); }
                catch (InvalidDataException e) { throw new InvalidDataException($"{file.Source.Id}: strip {s}: {e.Message}", e); }
                if (produced < dest.Length) throw new InvalidDataException($"{file.Source.Id}: strip {s} decoded to {produced} bytes, expected {dest.Length}");
                if (lv.Predictor == 2)
                    for (int r = 0; r < rows; r++) Predictors.UndoHorizontal(dest.Slice(r * stride, ix1), 1, ix1, 1, 1);
                for (int r = 0; r < rows; r++)
                {
                    int y = stripY0 + r;
                    if (y < iy0 || y >= iy1) continue;
                    dest.Slice(r * stride + ix0, ix1 - ix0).CopyTo(result.AsSpan((int)((long)(y - y0) * w + (ix0 - x0)), ix1 - ix0));
                }
            }
        }
        return result;
    }

    /// <summary>
    /// One band of strips [first, end): one range read covering every non-empty strip when they lie close together
    /// (the span is at most twice their bytes plus 64 KB), else per-strip reads (marked PerStrip, no data).
    /// </summary>
    private static async Task<(int First, int End, long Base, ReadOnlyMemory<byte> Data, bool PerStrip)> ReadBandAsync(CogFile file,
        CogLevel.ChunkTable table, int first, int end, CancellationToken ct)
    {
        long lo = long.MaxValue, hi = 0, sum = 0;
        for (int s = first; s < end; s++)
        {
            long c = table.ByteCounts[s];
            if (c == 0) continue;
            lo = Math.Min(lo, table.Offsets[s]);
            hi = Math.Max(hi, table.Offsets[s] + c);
            sum += c;
        }
        if (sum == 0) return (first, end, 0, ReadOnlyMemory<byte>.Empty, false);
        long span = hi - lo;
        if (span > int.MaxValue / 2 || span > 2 * sum + 65536) return (first, end, 0, ReadOnlyMemory<byte>.Empty, true);
        var data = await file.Source.ReadAsync(lo, (int)span, ct).ConfigureAwait(false);
        return (first, end, lo, data, false);
    }
}

/// <summary>Which canopy tiles exist (<see cref="CanopyTileIndexData"/>): a tile that does not exist is sea, or beyond the map.</summary>
public sealed class CanopyTileIndex
{
    private readonly byte[] _bits;

    public CanopyTileIndex(byte[] bits)
    {
        if (bits.Length != CanopyHeight.TilesPerEdge * CanopyHeight.TilesPerEdge / 8)
            throw new ArgumentException($"expected {CanopyHeight.TilesPerEdge * CanopyHeight.TilesPerEdge / 8} bytes", nameof(bits));
        _bits = bits;
    }

    /// <summary>The index compiled into the client (Meta/WRI v1, 56,145 tiles).</summary>
    public static CanopyTileIndex Default { get; } = new(Convert.FromBase64String(CanopyTileIndexData.Bitmap));

    /// <summary>An index with exactly the given tiles (tests).</summary>
    public static CanopyTileIndex Of(IEnumerable<(int X, int Y)> tiles)
    {
        var bits = new byte[CanopyHeight.TilesPerEdge * CanopyHeight.TilesPerEdge / 8];
        foreach (var (x, y) in tiles)
        {
            int i = y * CanopyHeight.TilesPerEdge + x;
            bits[i >> 3] |= (byte)(1 << (i & 7));
        }
        return new CanopyTileIndex(bits);
    }

    public bool Contains(int x, int y)
    {
        if ((uint)x >= CanopyHeight.TilesPerEdge || (uint)y >= CanopyHeight.TilesPerEdge) return false;
        int i = y * CanopyHeight.TilesPerEdge + x;
        return (_bits[i >> 3] & (1 << (i & 7))) != 0;
    }

    public int Count
    {
        get
        {
            int n = 0;
            foreach (byte b in _bits) n += System.Numerics.BitOperations.PopCount(b);
            return n;
        }
    }
}
