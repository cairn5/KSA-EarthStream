using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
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

/// <summary>One USGS 3DEP 1 m DEM tile: 10 x 10 km (and 6 m more on each side) in UTM, NAD83. <paramref name="Year"/> 0 = not known.</summary>
public sealed record Dem1mFile(string Url, LatLonBox Box, string Project, int Year)
{
    /// <summary>Decimal year for the ITRF2014 to NAD83(2011) shift (a year off is 2 cm, well under a 1 m pixel).</summary>
    public double Epoch => Year > 0 ? Year + 0.5 : 2018.5;
}

/// <summary>
/// Where the 3DEP 1 m tiles are: a list of all of them that comes with the mod (<c>tools/baker/lidar_catalogue.py</c> makes it
/// from the bucket's own listing), because the lookup service of The National Map (TNM Access) answers one call in three, after
/// 15 to 60 s. A tile's name says its project, UTM zone and 10 km square, so nothing is asked over the network.
/// </summary>
public sealed class LidarTiles
{
    /// <summary>When the bucket was listed. Part of this file, so that a new list has the lidar pages baked again.</summary>
    public const string Listed = "2026-12-16";
    public const string Root = "https://prd-tnm.s3.amazonaws.com/StagedProducts/Elevation/1m/Projects/";
    private const double SquareM = 10_000, OverlapM = 6, SlackM = 10;

    private readonly List<(string Name, char Style, int Zone, int Year)> _sets = [];
    private readonly Dictionary<int, List<int>> _squares = [];

    private static readonly Lazy<LidarTiles> Made = new(() =>
    {
        using var raw = typeof(LidarTiles).Assembly.GetManifestResourceStream("lidar_tiles.txt.gz") ?? throw new InvalidDataException("lidar_tiles.txt.gz is missing from the build");
        using var text = new StreamReader(new System.IO.Compression.GZipStream(raw, System.IO.Compression.CompressionMode.Decompress));
        return new LidarTiles(text);
    });

    /// <summary>The list in the mod. The first call takes a moment: not on the game's main thread.</summary>
    public static LidarTiles Shipped => Made.Value;

    /// <summary>One line a set: project, name style, UTM zone, year, then x,y of each square (tabs, then spaces).</summary>
    public LidarTiles(TextReader text)
    {
        while (text.ReadLine() is { } line)
        {
            string[] f = line.Split('\t');
            if (f.Length != 5) continue;
            int zone = int.Parse(f[2], CultureInfo.InvariantCulture);
            _sets.Add((f[0], f[1][0], zone, int.Parse(f[3], CultureInfo.InvariantCulture)));
            foreach (string at in f[4].Split(' '))
            {
                int comma = at.IndexOf(',');
                int key = Key(zone, int.Parse(at.AsSpan(0, comma), CultureInfo.InvariantCulture), int.Parse(at.AsSpan(comma + 1), CultureInfo.InvariantCulture));
                if (!_squares.TryGetValue(key, out var here)) _squares[key] = here = [];
                here.Add(_sets.Count - 1);
                Count++;
            }
        }
    }

    public int Count { get; }

    private static int Key(int zone, int x, int y) => (zone * 1000 + x) * 1000 + y;

    private static readonly UtmCrs[] Zones = [.. Enumerable.Range(1, 23).Select(z => (UtmCrs)Crs.FromEpsg(26900 + z))];
    private static UtmCrs Utm(int zone) => Zones[zone - 1];

    /// <summary>The contiguous US: NAVD88 and the geoid table end there.</summary>
    private static bool InReach(LatLonBox b) => b.LatMax >= 24.0 && b.LatMin <= 50.0 && b.LonMax >= -125.0 && b.LonMin <= -66.0;

    /// <summary>True when a tile's square meets the box. No network, no files.</summary>
    public bool Any(LatLonBox b) => Squares(b).Any();

    /// <summary>The tiles whose square meets the box, the newest survey first.</summary>
    public IReadOnlyList<Dem1mFile> Files(LatLonBox b)
    {
        var found = new List<Dem1mFile>();
        foreach (var (zone, x, y) in Squares(b))
        {
            var utm = Utm(zone);
            double w = x * SquareM - OverlapM, e = (x + 1) * SquareM + OverlapM, n = y * SquareM + OverlapM, s = (y - 1) * SquareM - OverlapM;
            (double Lat, double Lon)[] c = [utm.Inverse(w, n), utm.Inverse(e, n), utm.Inverse(w, s), utm.Inverse(e, s), utm.Inverse((w + e) / 2, n), utm.Inverse((w + e) / 2, s)];
            var box = new LatLonBox(c.Min(p => p.Lat), c.Max(p => p.Lat), c.Min(p => p.Lon), c.Max(p => p.Lon));
            foreach (int i in _squares[Key(zone, x, y)])
            {
                var (project, style, _, year) = _sets[i];
                string head = style switch { 'M' => $"USGS_1M_{zone}_", 'o' => "USGS_one_meter_", _ => "USGS_1m_" };
                found.Add(new Dem1mFile($"{Root}{project}/TIFF/{head}x{x:00}y{y:00}_{project}.tif", box, project, year));
            }
        }
        return [.. found.OrderByDescending(f => f.Year).ThenBy(f => f.Url, StringComparer.Ordinal)];
    }

    /// <summary>A survey's zone may reach past its own 6 degrees, so the neighbours are looked at too.</summary>
    private IEnumerable<(int Zone, int X, int Y)> Squares(LatLonBox b)
    {
        if (!InReach(b)) yield break;
        double south = Math.Max(b.LatMin, 23), north = Math.Min(b.LatMax, 51), west = Math.Max(b.LonMin, -126), east = Math.Min(b.LonMax, -65);
        for (int zone = Math.Max(9, (int)Math.Floor((west + 180) / 6)); zone <= Math.Min(20, (int)Math.Floor((east + 180) / 6) + 2); zone++)
        {
            var utm = Utm(zone);
            double w = double.MaxValue, e = double.MinValue, s = double.MaxValue, n = double.MinValue;
            foreach (double lat in (double[])[south, (south + north) / 2, north])
                foreach (double lon in (double[])[west, (west + east) / 2, east])
                {
                    // Far from its meridian the projection is no use, and no tile is there.
                    var (x, y) = utm.Forward(lat, Math.Clamp(lon, utm.CentralMeridianDeg - 8, utm.CentralMeridianDeg + 8));
                    (w, e, s, n) = (Math.Min(w, x), Math.Max(e, x), Math.Min(s, y), Math.Max(n, y));
                }
            for (int y = (int)Math.Floor((s - SlackM) / SquareM) + 1; y <= (int)Math.Floor((n + SlackM) / SquareM) + 1; y++)
                for (int x = Math.Max(0, (int)Math.Floor((w - SlackM) / SquareM)); x <= (int)Math.Floor((e + SlackM) / SquareM); x++)
                    if (_squares.ContainsKey(Key(zone, x, y))) yield return (zone, x, y);
        }
    }
}

/// <summary>
/// The edge feather of the 3DEP layer: 0 outside the lidar's data, rising to 1 at <see cref="FeatherM"/> inside it, on a
/// fixed global grid of 1/2400 degree (about 46 m north-south) so that every page and level sees the same value at a
/// ground position. A cell has data when any tile's coarsest overview of at most 32 m pixels has a valid height at
/// the cell centre. Computed per 0.05 degree chunk with a margin wider than the feather, cached.
/// </summary>
public sealed class DemDataFeather(LidarTiles tiles, Func<string, IRangeSource> open)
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
        foreach (var (i, j, t) in tasks) chunks[(i, j)] = await t;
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
        var files = tiles.Files(new LatLonBox(latS, latN, lonW, lonE));
        if (files.Count == 0) return [0f];
        var masks = await Task.WhenAll(files.Select(f => MaskAsync(f)));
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
        try { cog = await CogFile.OpenAsync(open(f.Url)); }
        catch (SourceUnavailableException e) when (e.Permanent) { return null; }
        if (Usgs3depPageBaker.GeorefFor(cog, f) is not { } georef || cog.FullResolution.Transform is not { } tf) return null;
        var full = cog.FullResolution;
        double px = Math.Abs(tf.A);
        int level = 0;
        for (int l = 1; l < cog.Levels.Count; l++)
            if (px * full.Width / cog.Levels[l].Width <= 32.0 + 1e-6) level = l;
        // The smallest overview of the older tiles is all nodata: then the next finer one says.
        for (int tries = 0; ; tries++, level--)
        {
            var lv = cog.Levels[level];
            using var scratch = new Scratch();
            var raw = await cog.ReadWindowAsync(level, 0, 0, lv.Width, lv.Height, default, scratch);
            var v = raw.As<float>();
            var valid = new bool[lv.Width * lv.Height];
            for (int i = 0; i < valid.Length; i++) valid[i] = Usgs3depPageBaker.IsHeight(v[i]);
            if (valid.Contains(true) || level == 0 || tries == 1)
                return new TileMask(georef, tf, (double)lv.Width / full.Width, (double)lv.Height / full.Height, lv.Width, lv.Height, valid);
        }
    }
}

/// <summary>
/// One height page from USGS 3DEP 1 m DEMs (section 10.9), in the h22c10 code of <see cref="Glo30PageBaker"/>.
/// <para><b>Source.</b> 10 km tiles, float32 metres NAVD88 (bare earth, hydro-flattened water), UTM on NAD83 (EPSG
/// 269xx; NAD83(2011) in practice), LZW with the floating-point predictor (newer COGs, 512 px blocks) or no predictor
/// (older, 256 px), overviews /2../32, nodata -999999 (newer) or -3.4e38 (older). Page lat/lon (ITRF2014) go through
/// the ITRF2014 to NAD83(2011) Helmert at the tile's publication date, as the aerials do.</para>
/// <para><b>Sampling</b> as GLO-30: per tile, the on-demand overview rule with bilinear taps of (height x land, land,
/// data). The tiles of one survey are summed (their 6 m overlaps average); an older survey fills only what the newer ones
/// leave open, and is not read where they leave nothing.</para>
/// <para><b>Water.</b> Lidar DEMs flatten water to one exact value. A pixel whose four neighbours hold exactly its
/// value and whose KSA height is below <see cref="SeaFlatMaxM"/> (the Starbase layer's flat_max_m) is sea-level
/// water: the texel becomes water at <see cref="Glo30PageBaker.WaterMaxM"/> as in GLO-30. Flattened lakes above that
/// stay land at their surface height (GLO-30 does the same).</para>
/// <para><b>Heights</b> are NAVD88 + <see cref="NavdToKsa.OffsetM"/> per texel.</para>
/// </summary>
public sealed class Usgs3depPageBaker(LidarTiles tiles, Func<string, IRangeSource> open)
{
    public const int MaxSub = 4;
    public const float SeaFlatMaxM = 0.6f;
    /// <summary>More tiles than this under a page: no data (not expected at L11+; a guard).</summary>
    public const int MaxTilesPerPage = 64;

    private readonly ConcurrentDictionary<string, Lazy<Task<CogFile?>>> _files = new();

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
        var files = tiles.Files(box);
        if (files.Count == 0 || files.Count > MaxTilesPerPage) return null;
        var page = PageMapping.ForPage(key);
        var c = CubeMap.DirectionToLatLon(CubeMap.FaceUvToCubePoint(key.Face, (key.X + 0.5) / key.PagesPerEdge, (key.Y + 0.5) / key.PagesPerEdge));
        double centreOffset = NavdToKsa.OffsetM(c.Item1, c.Item2);
        float[]? acc = null;
        foreach (var survey in files.GroupBy(f => f.Project))
        {
            float[]? sum = null;
            foreach (var r in await Task.WhenAll(survey.Select(f => TileAsync(page, f, centreOffset, ct))))
            {
                if (r == null) continue;
                if (sum == null) { sum = r; continue; }
                for (int i = 0; i < sum.Length; i++) sum[i] += r[i];
            }
            if (sum == null) continue;
            if (acc == null) acc = sum;
            else
                for (int t = 0; t < acc.Length; t += 3)
                {
                    float left = 1f - Math.Min(1f, acc[t + 2]);
                    if (left <= 0f) continue;
                    acc[t] += left * sum[t];
                    acc[t + 1] += left * sum[t + 1];
                    acc[t + 2] += left * sum[t + 2];
                }
            bool full = true;
            for (int t = 2; t < acc.Length && full; t += 3) full = acc[t] >= 0.999f;
            if (full) break;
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
            try { return await CogFile.OpenAsync(open(u), CancellationToken.None); }
            catch (SourceUnavailableException e) when (e.Permanent) { return null; }
        })).Value.WaitAsync(ct);

    private async Task<float[]?> TileAsync(PageMapping page, Dem1mFile f, double centreOffset, CancellationToken ct)
    {
        CogFile? cog;
        try { cog = await OpenAsync(f.Url, ct); }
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
        using var scratch = new Scratch();
        var raw = await cog.ReadWindowAsync(plan.Level, x0, y0, x1 - x0, y1 - y0, ct, scratch);
        var window = Channels(raw.As<float>(), x1 - x0, y1 - y0, x0 - plan.ColLo, y0 - plan.RowLo, plan, (float)centreOffset, scratch);
        if (window == null) return null;
        return Glo30PageBaker.Reproject(mapping, plan, window, (double)lv.Width / full.Width, (double)lv.Height / full.Height);
    }

    /// <summary>(height x land, land, data) per plan-window pixel from the part read (w x h at offset ox, oy in the window).</summary>
    internal static float[]? Channels(ReadOnlySpan<float> v, int w, int h, int ox, int oy, BakePlan plan, float offset, Scratch? scratch = null)
    {
        int ww = plan.WindowWidth;
        var outp = scratch?.Floats(ww * plan.WindowHeight * 3) ?? new float[ww * plan.WindowHeight * 3];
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
    private readonly LidarTiles? _tiles;
    private readonly ConditionalWeakTable<IBakeContext, Usgs3depPageBaker> _bakers = new();
    private readonly ConditionalWeakTable<IBakeContext, DemDataFeather> _feathers = new();

    /// <param name="tiles">Null = the list in the mod.</param>
    public Usgs3depLayer(LidarTiles? tiles = null, IHeightCoverageRule? rule = null)
    {
        _tiles = tiles;
        _rule = rule ?? new WaterCoverageRule();
    }

    private LidarTiles Tiles => _tiles ?? LidarTiles.Shipped;

    public string Name => LayerName;
    public string CacheGroup => Glo30Layer.Group;
    public int MinLevel => DefaultMinLevel;
    public int MaxLevel => DefaultMaxLevel;
    public int Priority => DefaultPriority;
    public int BakeVersion => Recipe.Version(Recipe.Lidar, OwnVersion * 100 + _rule.Version);
    public int CodeVersion => Recipe.Lidar;

    public string Attribution => "USGS 3D Elevation Program (3DEP) 1 m DEMs, public domain";

    /// <summary>The same few hundred pages are asked about several times a second, some of it on the game's main thread.</summary>
    private readonly ConcurrentDictionary<ulong, bool> _may = new();

    public bool MayCover(PageKey key)
    {
        if (key.Level < MinLevel || key.Level > MaxLevel) return false;
        if (_may.TryGetValue(key.Value, out bool may)) return may;
        if (_may.Count > 20_000) _may.Clear();
        return _may[key.Value] = (key.Level == MinLevel || MayCover(key.Parent)) && Tiles.Any(PageFootprint.LatLonBounds(key));
    }

    public async Task<BakedPage?> BakeAsync(PageKey key, IBakeContext context, CancellationToken ct)
    {
        if (!MayCover(key)) return null;
        var baker = _bakers.GetValue(context, c => new Usgs3depPageBaker(Tiles, c.Open));
        var acc = await baker.AccumulateAsync(key, ct);
        if (acc == null) return null;
        var water = await _rule.PageFactorAsync(key, context.Open, ct);
        if (water == null) return null;
        var factor = (float[])water.Clone();   // the rule may hand out a shared array
        var feather = _feathers.GetValue(context, c => new DemDataFeather(Tiles, c.Open));
        var (lat, lon) = GroundFields.LatLon(key, 1);
        var edge = await feather.SampleAsync(lat, lon, ct);
        for (int i = 0; i < factor.Length; i++) factor[i] *= edge[i];
        var rgba = Glo30PageBaker.Encode(acc, factor);
        if (rgba == null) return null;
        var (blob, constant) = PageBaker.Blob(rgba);
        return new BakedPage(key, rgba, blob, constant);
    }
}
