using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using EarthStream.Bake.Baking;
using EarthStream.Bake.Geo;
using EarthStream.Bake.Layers;
using EarthStream.Bake.Tiff;
using EarthStream.Core;

namespace EarthStream.Bake.Heights;

/// <summary>
/// NAVD88 heights to KSA heights (section 10.9). The Starbase hand bake uses KSA 0 m = NAVD88 + 0.02 m (mean sea level
/// at Port Isabel; <c>tools/baker/config/heights_starbase.toml</c> [datum]); GLO-30 on demand uses EGM2008 + 0. NAVD88
/// and EGM2008 differ by D = H_NAVD88 - H_EGM2008, +0.11 m at Starbase, -0.26..+1.36 m over the contiguous US (the
/// tilt of NAVD88; <c>tools/baker/geoid_table.py</c>, PROJ's GEOID18 and EGM2008 grids, 0.5 degree table).
/// <para>KSA height = H_NAVD88 + 0.02 - (D(lat, lon) - D(Starbase)): the hand bake's convention exactly at Starbase,
/// and the same physical surface everywhere else, so 3DEP meets GLO-30 with a constant 0.13 m step
/// (D(Starbase) + 0.02) rather than one that varies with the tilt.</para>
/// </summary>
public static class NavdToKsa
{
    /// <summary>KSA 0 m = NAVD88 + this at Starbase (heights_starbase.toml datum.offset_m).</summary>
    public const double StarbaseOffsetM = 0.02;

    /// <summary>D = H_NAVD88 - H_EGM2008 (m), bilinear in the 0.5 degree table, clamped to its edges outside it.</summary>
    public static double NavdMinusEgmM(double lat, double lon)
    {
        double y = Math.Clamp((lat - NavdEgmData.LatMin) / NavdEgmData.Step, 0, NavdEgmData.Rows - 1);
        double x = Math.Clamp((lon - NavdEgmData.LonMin) / NavdEgmData.Step, 0, NavdEgmData.Columns - 1);
        int x0 = Math.Min((int)x, NavdEgmData.Columns - 2), y0 = Math.Min((int)y, NavdEgmData.Rows - 2);
        double fx = x - x0, fy = y - y0;
        short[] c = NavdEgmData.Centimetres;
        int w = NavdEgmData.Columns;
        double a = c[y0 * w + x0] * (1 - fx) + c[y0 * w + x0 + 1] * fx;
        double b = c[(y0 + 1) * w + x0] * (1 - fx) + c[(y0 + 1) * w + x0 + 1] * fx;
        return (a * (1 - fy) + b * fy) / 100.0;
    }

    /// <summary>OLM-A, where the hand bake's datum was set.</summary>
    public const double StarbaseLat = 25.99670, StarbaseLon = -97.15730;

    /// <summary>The table's own D at Starbase (0.101 m against the exact 0.112 m: the 0.5 degree bilinear is 1 cm off
    /// there), so the offset is exactly <see cref="StarbaseOffsetM"/> at Starbase whatever the table's error.</summary>
    private static readonly double StarbaseTableM = NavdMinusEgmM(StarbaseLat, StarbaseLon);

    /// <summary>Added to a NAVD88 height to give the KSA height at (lat, lon).</summary>
    public static double OffsetM(double lat, double lon) => StarbaseOffsetM - (NavdMinusEgmM(lat, lon) - StarbaseTableM);
}

/// <summary>One USGS 3DEP 1 m DEM tile (10 x 10 km, UTM, NAD83) from the TNM Access API.</summary>
public sealed record Dem1mFile(string Url, LatLonBox Box, DateTime Date, string Title)
{
    /// <summary>Decimal year of the publication date, for the ITRF2014 to NAD83(2011) shift (lidar is flown a year or
    /// two earlier: 1-2 cm of plate motion, well under a 1 m pixel).</summary>
    public double Epoch => Date.Year + (Date.DayOfYear - 0.5) / (DateTime.IsLeapYear(Date.Year) ? 366.0 : 365.0);
}

/// <summary>
/// Finds 3DEP 1 m tiles (section 10.9). The products live on <c>prd-tnm.s3.amazonaws.com/StagedProducts/Elevation/1m/
/// Projects/&lt;project&gt;/TIFF/</c>, one folder per lidar project, tile names without dates and not computable from
/// a position across projects; the S3 listing has no extents. The TNM Access API (<c>tnmaccess.nationalmap.gov/api/v1/
/// products</c>, dataset "Digital Elevation Model (DEM) 1 meter") answers a bbox query with each tile's download URL,
/// lat/lon bbox and publication date (checked 15 Dec 2026: Starbase gives 5 tiles from TX_South_B8_2018 and
/// TX_LowerRioGrande_D22, about 1 s). Queried per 0.1 degree cell (plain GET, memoised; a failure is transient).
/// <para>The seamless S1M product (<c>StagedProducts/Elevation/S1M/</c>, 10 km Albers tiles, NAVD88/GEOID18) was
/// checked and not used: it covers only part of CONUS (no tiles at Starbase or Houston) and its file names carry a
/// processing date, so it would need the same kind of query.</para>
/// <para>Where projects overlap, an older tile whose bbox is 98 % inside a newer one's is dropped (the same 10 km
/// tile re-flown); other overlaps are averaged by the bake.</para>
/// </summary>
public sealed class TnmCatalogue
{
    public const string ApiRoot = "https://tnmaccess.nationalmap.gov/api/v1/products";
    public const string Dataset = "Digital Elevation Model (DEM) 1 meter";
    public const double CellDegrees = 0.1;

    private readonly Func<string, CancellationToken, Task<string>> _get;
    private readonly ConcurrentDictionary<(int, int), Lazy<Task<IReadOnlyList<Dem1mFile>>>> _cells = new();

    /// <param name="get">GET a URL as text. Default: the shared discovery HttpClient.</param>
    public TnmCatalogue(Func<string, CancellationToken, Task<string>>? get = null) => _get = get ?? HttpGet.GetStringAsync;

    /// <summary>The contiguous US (the 1 m DEM's NAVD88 coverage and the geoid table's extent).</summary>
    public static bool MayCover(LatLonBox b) => b.LatMax >= 24.0 && b.LatMin <= 50.0 && b.LonMax >= -125.0 && b.LonMin <= -66.0;

    public static string SearchUrl(int i, int j)
    {
        double s = i * CellDegrees, w = j * CellDegrees;
        return string.Create(CultureInfo.InvariantCulture,
            $"{ApiRoot}?datasets={Uri.EscapeDataString(Dataset)}&bbox={w:0.###},{s:0.###},{w + CellDegrees:0.###},{s + CellDegrees:0.###}&max=1000&outputFormat=JSON");
    }

    /// <summary>The tiles whose bbox meets the box, newest first.</summary>
    public async Task<IReadOnlyList<Dem1mFile>> FilesAsync(LatLonBox b, CancellationToken ct)
    {
        if (!MayCover(b)) return [];
        var tasks = new List<Task<IReadOnlyList<Dem1mFile>>>();
        for (int i = (int)Math.Floor(b.LatMin / CellDegrees); i <= (int)Math.Floor(b.LatMax / CellDegrees); i++)
            for (int j = (int)Math.Floor(b.LonMin / CellDegrees); j <= (int)Math.Floor(b.LonMax / CellDegrees); j++)
                tasks.Add(CellAsync(i, j, ct));
        var all = (await Task.WhenAll(tasks).ConfigureAwait(false)).SelectMany(x => x)
            .Where(f => f.Box.LatMax >= b.LatMin && f.Box.LatMin <= b.LatMax && f.Box.LonMax >= b.LonMin && f.Box.LonMin <= b.LonMax)
            .GroupBy(f => f.Url).Select(g => g.First()).ToList();
        return Supersede(all);
    }

    /// <summary>Newest first; an older file mostly inside a newer one is dropped.</summary>
    public static IReadOnlyList<Dem1mFile> Supersede(IEnumerable<Dem1mFile> files)
    {
        var sorted = files.OrderByDescending(f => f.Date).ThenBy(f => f.Url, StringComparer.Ordinal).ToList();
        var keep = new List<Dem1mFile>();
        foreach (var f in sorted)
        {
            double area = Area(f.Box);
            if (keep.Any(k => k.Date > f.Date && area > 0 && Area(Intersect(k.Box, f.Box)) >= 0.98 * area)) continue;
            keep.Add(f);
        }
        return keep;
    }

    private static LatLonBox Intersect(LatLonBox a, LatLonBox b) =>
        new(Math.Max(a.LatMin, b.LatMin), Math.Min(a.LatMax, b.LatMax), Math.Max(a.LonMin, b.LonMin), Math.Min(a.LonMax, b.LonMax));

    private static double Area(LatLonBox b) => Math.Max(0, b.LatMax - b.LatMin) * Math.Max(0, b.LonMax - b.LonMin);

    private Task<IReadOnlyList<Dem1mFile>> CellAsync(int i, int j, CancellationToken ct)
    {
        var lazy = _cells.GetOrAdd((i, j), k => new Lazy<Task<IReadOnlyList<Dem1mFile>>>(() => QueryAsync(k.Item1, k.Item2)));
        var t = lazy.Value;
        if (t.IsFaulted || t.IsCanceled) _cells.TryRemove(new KeyValuePair<(int, int), Lazy<Task<IReadOnlyList<Dem1mFile>>>>((i, j), lazy));
        return t.WaitAsync(ct);
    }

    private async Task<IReadOnlyList<Dem1mFile>> QueryAsync(int i, int j)
    {
        string url = SearchUrl(i, j);
        string json;
        try { json = await _get(url, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            throw new SourceUnavailableException(url, false, "TNM Access search failed: " + e.Message, e);
        }
        try { return Parse(json); }
        catch (JsonException e) { throw new SourceUnavailableException(url, false, "TNM Access answer is not JSON: " + e.Message, e); }
    }

    /// <summary>The GeoTIFF items of a TNM Access products answer.</summary>
    public static IReadOnlyList<Dem1mFile> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<Dem1mFile>();
        if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return list;
        foreach (var it in items.EnumerateArray())
        {
            if (!it.TryGetProperty("downloadURL", out var u) || u.GetString() is not { } url) continue;
            if (!url.EndsWith(".tif", StringComparison.OrdinalIgnoreCase) || !url.StartsWith("https://prd-tnm.s3.amazonaws.com/", StringComparison.OrdinalIgnoreCase)) continue;
            if (!it.TryGetProperty("boundingBox", out var bb)) continue;
            var box = new LatLonBox(bb.GetProperty("minY").GetDouble(), bb.GetProperty("maxY").GetDouble(), bb.GetProperty("minX").GetDouble(), bb.GetProperty("maxX").GetDouble());
            DateTime date = DateTime.MinValue;
            if (it.TryGetProperty("publicationDate", out var pd) && pd.GetString() is { } ds)
                DateTime.TryParse(ds, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out date);
            string title = it.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
            list.Add(new Dem1mFile(url, box, date, title));
        }
        return list;
    }
}

/// <summary>
/// The edge feather of the 3DEP layer: 0 outside the lidar's data, rising to 1 at <see cref="FeatherM"/> inside it, on a
/// fixed global grid of 1/2400 degree (about 46 m north-south) so that every page and level sees the same value at a
/// ground position. A cell has data when any tile's coarsest overview of at most 32 m pixels has a valid height at
/// the cell centre. Computed per 0.05 degree chunk with a margin wider than the feather, cached.
/// </summary>
public sealed class DemDataFeather(TnmCatalogue catalogue, Func<string, IRangeSource> open)
{
    public const int CellsPerDegree = 2400;
    public const int ChunkCells = 120;
    /// <summary>The ramp from the data edge to full coverage (the Starbase layer's lidar to GLO-30 feather).</summary>
    public const double FeatherM = 250.0;
    private const int Margin = 8;
    private const int MaxChunks = 512;
    private const int MaxMasks = 96;

    private readonly ConcurrentDictionary<(int, int), Lazy<Task<float[]>>> _chunks = new();
    private readonly ConcurrentQueue<(int, int)> _chunkOrder = new();
    private readonly ConcurrentDictionary<string, Lazy<Task<TileMask?>>> _masks = new();
    private readonly ConcurrentQueue<string> _maskOrder = new();

    private sealed record TileMask(Georef Georef, RasterTransform Transform, double Sx, double Sy, int Width, int Height, bool[] Valid);

    /// <summary>The feather at each sample (lat, lon); same length as the inputs.</summary>
    public async Task<float[]> SampleAsync(double[] lat, double[] lon, CancellationToken ct)
    {
        // The cells the bilinear taps touch, then their chunks.
        int r0 = (int)Math.Floor(lat.Min() * CellsPerDegree - 0.5), r1 = (int)Math.Floor(lat.Max() * CellsPerDegree - 0.5) + 1;
        int c0 = (int)Math.Floor(lon.Min() * CellsPerDegree - 0.5), c1 = (int)Math.Floor(lon.Max() * CellsPerDegree - 0.5) + 1;
        var chunks = new Dictionary<(int, int), float[]>();
        var tasks = new List<(int, int, Task<float[]>)>();
        for (int i = FloorDiv(r0, ChunkCells); i <= FloorDiv(r1, ChunkCells); i++)
            for (int j = FloorDiv(c0, ChunkCells); j <= FloorDiv(c1, ChunkCells); j++)
                tasks.Add((i, j, ChunkAsync(i, j, ct)));
        foreach (var (i, j, t) in tasks) chunks[(i, j)] = await t.ConfigureAwait(false);
        var outp = new float[lat.Length];
        for (int k = 0; k < lat.Length; k++)
        {
            double y = lat[k] * CellsPerDegree - 0.5, x = lon[k] * CellsPerDegree - 0.5;
            int y0 = (int)Math.Floor(y), x0 = (int)Math.Floor(x);
            float fy = (float)(y - y0), fx = (float)(x - x0);
            float a = Cell(chunks, y0, x0) * (1 - fx) + Cell(chunks, y0, x0 + 1) * fx;
            float b = Cell(chunks, y0 + 1, x0) * (1 - fx) + Cell(chunks, y0 + 1, x0 + 1) * fx;
            outp[k] = a * (1 - fy) + b * fy;
        }
        return outp;
    }

    private static float Cell(Dictionary<(int, int), float[]> chunks, int row, int col)
    {
        int ci = FloorDiv(row, ChunkCells), cj = FloorDiv(col, ChunkCells);
        if (!chunks.TryGetValue((ci, cj), out var c)) return 0f;
        if (c.Length == 1) return c[0];
        return c[(row - ci * ChunkCells) * ChunkCells + (col - cj * ChunkCells)];
    }

    private static int FloorDiv(int a, int b) => (int)Math.Floor((double)a / b);

    private Task<float[]> ChunkAsync(int ci, int cj, CancellationToken ct)
    {
        var lazy = _chunks.GetOrAdd((ci, cj), k =>
        {
            _chunkOrder.Enqueue(k);
            return new Lazy<Task<float[]>>(() => ComputeChunkAsync(k.Item1, k.Item2));
        });
        var t = lazy.Value;
        if (t.IsFaulted || t.IsCanceled) _chunks.TryRemove(new KeyValuePair<(int, int), Lazy<Task<float[]>>>((ci, cj), lazy));
        while (_chunks.Count > MaxChunks && _chunkOrder.TryDequeue(out var old)) _chunks.TryRemove(old, out _);
        return t.WaitAsync(ct);
    }

    private async Task<float[]> ComputeChunkAsync(int ci, int cj)
    {
        int w = ChunkCells + 2 * Margin, h = w;
        int row0 = ci * ChunkCells - Margin, col0 = cj * ChunkCells - Margin;
        double latS = (double)row0 / CellsPerDegree, latN = (double)(row0 + h) / CellsPerDegree;
        double lonW = (double)col0 / CellsPerDegree, lonE = (double)(col0 + w) / CellsPerDegree;
        var files = await catalogue.FilesAsync(new LatLonBox(latS, latN, lonW, lonE), CancellationToken.None).ConfigureAwait(false);
        if (files.Count == 0) return [0f];
        var masks = await Task.WhenAll(files.Select(f => MaskAsync(f))).ConfigureAwait(false);
        var data = new bool[w * h];
        bool any = false, all = true;
        for (int r = 0; r < h; r++)
        {
            double lat = (row0 + r + 0.5) / CellsPerDegree;
            for (int c = 0; c < w; c++)
            {
                double lon = (col0 + c + 0.5) / CellsPerDegree;
                bool d = false;
                for (int k = 0; k < files.Count && !d; k++)
                {
                    var b = files[k].Box;
                    if (masks[k] is not { } m || lat < b.LatMin - 1e-3 || lat > b.LatMax + 1e-3 || lon < b.LonMin - 1e-3 || lon > b.LonMax + 1e-3) continue;
                    var (x, y) = m.Georef.ToSource(lat, lon);
                    var (pc, pr) = m.Transform.CrsToPixel(x, y);
                    int px = (int)Math.Floor(pc * m.Sx), py = (int)Math.Floor(pr * m.Sy);
                    d = (uint)px < (uint)m.Width && (uint)py < (uint)m.Height && m.Valid[py * m.Width + px];
                }
                data[r * w + c] = d;
                any |= d;
                all &= d;
            }
        }
        if (!any) return [0f];
        double dy = GroundFields.MetresPerDegree / CellsPerDegree;
        var dx = new double[h];
        for (int r = 0; r < h; r++) dx[r] = dy * Math.Cos((row0 + r + 0.5) / CellsPerDegree * Math.PI / 180.0);
        var gap = new bool[w * h];
        for (int i = 0; i < gap.Length; i++) gap[i] = !data[i];
        var dist = all ? null : GroundFields.DistanceTo(gap, w, h, dy, dx);
        var outp = new float[ChunkCells * ChunkCells];
        bool uniform = true;
        for (int r = 0; r < ChunkCells; r++)
            for (int c = 0; c < ChunkCells; c++)
            {
                int i = (r + Margin) * w + c + Margin;
                float v = dist == null ? 1f : GroundFields.Smoothstep(0.0, FeatherM, dist[i]);
                outp[r * ChunkCells + c] = v;
                uniform &= v == outp[0];
            }
        return uniform ? [outp[0]] : outp;
    }

    private Task<TileMask?> MaskAsync(Dem1mFile f)
    {
        var lazy = _masks.GetOrAdd(f.Url, u =>
        {
            _maskOrder.Enqueue(u);
            return new Lazy<Task<TileMask?>>(() => LoadMaskAsync(f));
        });
        var t = lazy.Value;
        if (t.IsFaulted || t.IsCanceled) _masks.TryRemove(new KeyValuePair<string, Lazy<Task<TileMask?>>>(f.Url, lazy));
        while (_masks.Count > MaxMasks && _maskOrder.TryDequeue(out var old)) _masks.TryRemove(old, out _);
        return t;
    }

    private async Task<TileMask?> LoadMaskAsync(Dem1mFile f)
    {
        CogFile cog;
        try { cog = await CogFile.OpenAsync(open(f.Url)).ConfigureAwait(false); }
        catch (SourceUnavailableException e) when (e.Permanent) { return null; }
        if (Usgs3depPageBaker.GeorefFor(cog, f) is not { } georef || cog.FullResolution.Transform is not { } tf) return null;
        var full = cog.FullResolution;
        double px = Math.Abs(tf.A);
        int level = 0;
        for (int l = 1; l < cog.Levels.Count; l++)
            if (px * full.Width / cog.Levels[l].Width <= 32.0 + 1e-6) level = l;
        var lv = cog.Levels[level];
        var raw = await cog.ReadWindowAsync(level, 0, 0, lv.Width, lv.Height).ConfigureAwait(false);
        var v = raw.As<float>();
        var valid = new bool[lv.Width * lv.Height];
        for (int i = 0; i < valid.Length; i++) valid[i] = Usgs3depPageBaker.IsHeight(v[i]);
        return new TileMask(georef, tf, (double)lv.Width / full.Width, (double)lv.Height / full.Height, lv.Width, lv.Height, valid);
    }
}

/// <summary>
/// One height page from USGS 3DEP 1 m DEMs (section 10.9), in the h22c10 code of <see cref="Glo30PageBaker"/>.
/// <para><b>Source.</b> 10 km tiles, float32 metres NAVD88 (bare earth, hydro-flattened water), UTM on NAD83 (EPSG
/// 269xx; NAD83(2011) in practice), LZW with the floating-point predictor (newer COGs, 512 px blocks) or no predictor
/// (older, 256 px), overviews /2../32, nodata -999999 (newer) or -3.4e38 (older). Page lat/lon (ITRF2014) go through
/// the ITRF2014 to NAD83(2011) Helmert at the tile's publication date, as the aerials do.</para>
/// <para><b>Sampling</b> as GLO-30: per tile, the on-demand overview rule with bilinear taps of (height x land, land,
/// data), tiles summed (the 6 m overlaps of a project and the overlaps of two projects average).</para>
/// <para><b>Water.</b> Lidar DEMs flatten water to one exact value. A pixel whose four neighbours hold exactly its
/// value and whose KSA height is below <see cref="SeaFlatMaxM"/> (the Starbase layer's flat_max_m) is sea-level
/// water: the texel becomes water at <see cref="Glo30PageBaker.WaterMaxM"/> as in GLO-30. Flattened lakes above that
/// stay land at their surface height (GLO-30 does the same).</para>
/// <para><b>Heights</b> are NAVD88 + <see cref="NavdToKsa.OffsetM"/> per texel.</para>
/// </summary>
public sealed class Usgs3depPageBaker(TnmCatalogue catalogue, Func<string, IRangeSource> open)
{
    public const int MaxSub = 4;
    public const float SeaFlatMaxM = 0.6f;
    /// <summary>More tiles than this under a page: no data (not expected at L11+; a guard).</summary>
    public const int MaxTilesPerPage = 64;

    private readonly ConcurrentDictionary<string, Lazy<Task<CogFile?>>> _files = new();

    public TnmCatalogue Catalogue { get; } = catalogue;

    public static bool IsHeight(float h) => float.IsFinite(h) && h > -1000f && h < 9000f;

    /// <summary>The tile's CRS with the datum shift (NAD83 codes) or none (WGS 84 UTM); null when unsupported.</summary>
    internal static Georef? GeorefFor(CogFile cog, Dem1mFile f)
    {
        if (cog.Epsg is not { } epsg || !Crs.IsSupported(epsg)) return null;
        var crs = Crs.FromEpsg(epsg);
        return crs.Datum == GeodeticDatum.Nad83 ? new Georef(crs, DatumShift.Itrf2014ToNad83_2011, f.Epoch) : new Georef(crs);
    }

    /// <summary>(height x land, land, data) summed over the tiles, 256 x 256 x 3, heights already in KSA metres; null when nothing.</summary>
    public async Task<float[]?> AccumulateAsync(PageKey key, CancellationToken ct)
    {
        var box = PageFootprint.LatLonBounds(key);
        var files = await Catalogue.FilesAsync(box, ct).ConfigureAwait(false);
        if (files.Count == 0 || files.Count > MaxTilesPerPage) return null;
        var page = PageMapping.ForPage(key);
        var c = CubeMap.DirectionToLatLon(CubeMap.FaceUvToCubePoint(key.Face, (key.X + 0.5) / key.PagesPerEdge, (key.Y + 0.5) / key.PagesPerEdge));
        double centreOffset = NavdToKsa.OffsetM(c.Item1, c.Item2);
        var results = await Task.WhenAll(files.Select(f => TileAsync(page, f, centreOffset, ct))).ConfigureAwait(false);
        float[]? acc = null;
        foreach (var r in results)
        {
            if (r == null) continue;
            if (acc == null) { acc = r; continue; }
            for (int i = 0; i < acc.Length; i++) acc[i] += r[i];
        }
        if (acc == null) return null;
        // NAVD88 to KSA per texel: hl += offset x land.
        var (lat, lon) = GroundFields.LatLon(key, 1);
        for (int t = 0; t < lat.Length; t++)
            acc[t * 3] += (float)NavdToKsa.OffsetM(lat[t], lon[t]) * acc[t * 3 + 1];
        return acc;
    }

    private Task<CogFile?> OpenAsync(string url, CancellationToken ct) =>
        _files.GetOrAdd(url, u => new Lazy<Task<CogFile?>>(async () =>
        {
            try { return await CogFile.OpenAsync(open(u), CancellationToken.None).ConfigureAwait(false); }
            catch (SourceUnavailableException e) when (e.Permanent) { return null; }
        })).Value.WaitAsync(ct);

    private async Task<float[]?> TileAsync(PageMapping page, Dem1mFile f, double centreOffset, CancellationToken ct)
    {
        CogFile? cog;
        try { cog = await OpenAsync(f.Url, ct).ConfigureAwait(false); }
        catch (SourceUnavailableException)
        {
            _files.TryRemove(f.Url, out _);
            throw;
        }
        if (cog == null) return null;
        var full = cog.FullResolution;
        if (full.SampleType != SampleType.Float32 || full.SamplesPerPixel != 1 || full.Transform is not { } transform) return null;
        if (GeorefFor(cog, f) is not { } georef) return null;
        int n = page.Lat.Length;
        var col = new double[n];
        var row = new double[n];
        for (int i = 0; i < n; i++)
        {
            var (x, y) = georef.ToSource(page.Lat[i], page.Lon[i]);
            (col[i], row[i]) = transform.CrsToPixel(x, y);
        }
        var mapping = new RasterMapping(col, row);
        var levels = cog.Levels.Select(l => (l.Width, l.Height)).ToList();
        if (Resampler.Plan(mapping, MaxSub, full.Width, full.Height, levels) is not { } plan) return null;
        if ((long)plan.WindowWidth * plan.WindowHeight > PageBaker.MaxWindowPixels)
            throw new InvalidOperationException($"{f.Url}: window {plan.WindowWidth} x {plan.WindowHeight} at level {plan.Level} for {page.Key}");
        var lv = cog.Levels[plan.Level];
        // Only the part inside the level is read; the rest stays no data.
        int x0 = Math.Max(plan.ColLo, 0), y0 = Math.Max(plan.RowLo, 0);
        int x1 = Math.Min(plan.ColLo + plan.WindowWidth, lv.Width), y1 = Math.Min(plan.RowLo + plan.WindowHeight, lv.Height);
        if (x0 >= x1 || y0 >= y1) return null;
        var raw = await cog.ReadWindowAsync(plan.Level, x0, y0, x1 - x0, y1 - y0, ct).ConfigureAwait(false);
        var window = Channels(raw.As<float>(), x1 - x0, y1 - y0, x0 - plan.ColLo, y0 - plan.RowLo, plan, (float)centreOffset);
        if (window == null) return null;
        return Glo30PageBaker.Reproject(mapping, plan, window, (double)lv.Width / full.Width, (double)lv.Height / full.Height);
    }

    /// <summary>(height x land, land, data) per plan-window pixel from the part read (w x h at offset ox, oy in the window).</summary>
    internal static float[]? Channels(ReadOnlySpan<float> v, int w, int h, int ox, int oy, BakePlan plan, float offset)
    {
        int ww = plan.WindowWidth;
        var outp = new float[ww * plan.WindowHeight * 3];
        bool any = false;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                float hv = v[y * w + x];
                if (!IsHeight(hv)) continue;
                any = true;
                int o = ((y + oy) * ww + x + ox) * 3;
                outp[o + 2] = 1f;
                bool flat = x > 0 && x < w - 1 && y > 0 && y < h - 1
                    && v[y * w + x - 1] == hv && v[y * w + x + 1] == hv && v[(y - 1) * w + x] == hv && v[(y + 1) * w + x] == hv;
                if (flat && hv + offset < SeaFlatMaxM) continue;   // hydro-flattened sea-level water
                outp[o] = hv;
                outp[o + 1] = 1f;
            }
        }
        return any ? outp : null;
    }
}

/// <summary>
/// USGS 3DEP 1 m lidar DEMs on demand (section 10.9): bare-earth heights at L11..L15 in the contiguous US, a height layer
/// over GLO-30 (priority 60 against 50) and under the hand-baked layers (Starbase, 100, still wins inside its
/// coverage). Coverage = data x edge feather (<see cref="DemDataFeather"/>, 250 m) x the water rule, so the layer
/// blends into GLO-30 at the edge of the lidar and leaves open sea to the stock ground.
/// </summary>
public sealed class Usgs3depLayer : IOnDemandLayer
{
    public const string LayerName = "ondemand_3dep";
    public const int DefaultPriority = 60;
    /// <summary>L11 (26 m) where GLO-30 stops, to L15 (about 0.8 m), the finest height level.</summary>
    public const int DefaultMinLevel = 11, DefaultMaxLevel = 15;
    private const int OwnVersion = 1;

    private readonly IHeightCoverageRule _rule;
    private readonly TnmCatalogue _catalogue;
    private readonly ConditionalWeakTable<IBakeContext, Usgs3depPageBaker> _bakers = new();
    private readonly ConditionalWeakTable<IBakeContext, DemDataFeather> _feathers = new();

    public Usgs3depLayer(TnmCatalogue? catalogue = null, IHeightCoverageRule? rule = null)
    {
        _catalogue = catalogue ?? new TnmCatalogue();
        _rule = rule ?? new WaterCoverageRule();
    }

    public string Name => LayerName;
    public string CacheGroup => Glo30Layer.Group;
    public int MinLevel => DefaultMinLevel;
    public int MaxLevel => DefaultMaxLevel;
    public int Priority => DefaultPriority;
    public int BakeVersion => OwnVersion * 100 + _rule.Version;

    public string Attribution => "USGS 3D Elevation Program (3DEP) 1 m DEMs, public domain, via The National Map";

    public bool MayCover(PageKey key) => key.Level >= MinLevel && key.Level <= MaxLevel && TnmCatalogue.MayCover(PageFootprint.LatLonBounds(key));

    public async Task<BakedPage?> BakeAsync(PageKey key, IBakeContext context, CancellationToken ct)
    {
        if (!MayCover(key)) return null;
        var baker = _bakers.GetValue(context, c => new Usgs3depPageBaker(_catalogue, c.Open));
        var acc = await baker.AccumulateAsync(key, ct).ConfigureAwait(false);
        if (acc == null) return null;
        var water = await _rule.PageFactorAsync(key, context.Open, ct).ConfigureAwait(false);
        if (water == null) return null;
        var factor = (float[])water.Clone();   // the rule may hand out a shared array
        var feather = _feathers.GetValue(context, c => new DemDataFeather(_catalogue, c.Open));
        var (lat, lon) = GroundFields.LatLon(key, 1);
        var edge = await feather.SampleAsync(lat, lon, ct).ConfigureAwait(false);
        for (int i = 0; i < factor.Length; i++) factor[i] *= edge[i];
        var rgba = Glo30PageBaker.Encode(acc, factor);
        if (rgba == null) return null;
        var (blob, constant) = PageBaker.Blob(rgba);
        return new BakedPage(key, rgba, blob, constant);
    }
}
