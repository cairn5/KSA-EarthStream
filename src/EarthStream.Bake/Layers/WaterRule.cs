using System.Collections.Concurrent;
using EarthStream.Bake.Baking;
using EarthStream.Bake.Tiff;
using EarthStream.Core;

namespace EarthStream.Bake.Layers;

/// <summary>
/// The water rule of the on-demand layers (section 10.7b), the same everywhere and a function of ground position only:
/// <code>
///   alpha factor(p) = (1 - smoothstep(ShoreKeepM, FadeEndM, dLand(p)) * sea(p)) * smoothstep(0, DataFeatherM, dNoData(p))
///   sea(p)          = smoothstep(OpenLow, OpenHigh, openness(p))
/// </code>
/// <list type="bullet">
/// <item><c>dLand</c>: ground metres from p to the nearest land cell of ESA WorldCover 2021's 10 m land-cover map read at
/// its /16 overview (1/750 degree, about 150 m): land is every class but 80 (permanent water) and 0 (nodata); a 3 x 3
/// degree map tile that does not exist (404) is all water. So land and the real coast keep alpha 1, water within
/// <see cref="ShoreKeepM"/> of land keeps the photo (lagoons, rivers, harbours, small lakes), and open water fades to 0
/// by <see cref="FadeEndM"/> offshore, where KSA's ocean or the stock colour map shows instead.</item>
/// <item><c>openness</c>: the fraction of <see cref="Rays"/> rays from p that run <see cref="OpenReachM"/> over water
/// without meeting land (1 beyond that distance from any land). Open sea off a coast sees about half its rays free;
/// a lagoon, bay or lake sees land almost all round (Laguna Madre, about 2-3 of 16 free along its axis), so enclosed
/// water keeps the photo however far it is from the shore, and only open water fades. Computed on the grid's cells
/// whose global indices are multiples of <see cref="OpenStride"/> (about 600 m) and interpolated, so it is the same
/// for every window.</item>
/// <item><c>dNoData</c>: ground metres to the nearest cell whose 1 x 1 degree WorldCover RGBNIR tile does not exist.
/// Those are the tiles whose absence ended sea data in straight 1° edges (review 10.4); the feather turns that edge
/// into a ramp that starts at 0 on the missing tile's border, so no straight line is left in the sea.</item>
/// </list>
/// Both distances come from the same fixed grid whatever the page level, so pages at different levels, and gutters,
/// agree. The grid window is the page footprint plus the largest distance that matters, so the result does not depend
/// on which page asked. Very large lakes (open in the sense above, e.g. the Great Lakes) fade like the sea.
/// </summary>
public sealed class WaterRule
{
    public const string MapUrlRoot = "https://esa-worldcover.s3.eu-central-1.amazonaws.com/v200/2021/map/";

    /// <summary>Cells per degree of the fixed grid: the land-cover map's /16 overview (2250 px per 3 degree tile, about 150 m).</summary>
    public const int CellsPerDegree = 750;

    /// <summary>Water closer than this to land keeps alpha 1.</summary>
    public const double ShoreKeepM = 250.0;

    /// <summary>Water this far from land is fully transparent.</summary>
    public const double FadeEndM = 3000.0;

    /// <summary>Width of the ramp inside the edge of WorldCover RGBNIR's tile coverage.</summary>
    public const double DataFeatherM = 1500.0;

    /// <summary>Rays per cell for openness.</summary>
    public const int Rays = 16;

    /// <summary>How far a ray must run over water to count as open.</summary>
    public const double OpenReachM = 15000.0;

    /// <summary>Openness below this is enclosed water (kept); above <see cref="OpenHigh"/> open sea (fades).</summary>
    public const double OpenLow = 0.25, OpenHigh = 0.4;

    /// <summary>Openness is evaluated on every OpenStride-th cell (global indices) and interpolated.</summary>
    public const int OpenStride = 4;

    /// <summary>Bumped when the rule changes (the layers' BakeVersion includes it).</summary>
    public const int Version = 1;

    private readonly ConcurrentDictionary<string, Lazy<Task<CogFile?>>> _maps = new();
    private readonly ConcurrentDictionary<string, Lazy<Task<bool>>> _tiles = new();

    /// <summary>URL of the 3 x 3 degree map tile holding (lat, lon); corners at multiples of 3 degrees.</summary>
    public static string MapTileUrl(int lat3, int lon3)
    {
        lon3 = ((lon3 + 180) % 360 + 360) % 360 - 180;
        string ns = lat3 >= 0 ? "N" : "S", ew = lon3 >= 0 ? "E" : "W";
        return $"{MapUrlRoot}ESA_WorldCover_10m_2021_v200_{ns}{Math.Abs(lat3):00}{ew}{Math.Abs(lon3):000}_Map.tif";
    }

    /// <summary>The factor on a lat/lon grid around a box (gutter included), with what it was made from.</summary>
    public sealed record Grid(int Col0, int Row0, int Width, int Height, float[] Factor)
    {
        /// <summary>Factor at a lat/lon (bilinear between cell centres).</summary>
        public float Sample(double lat, double lon)
        {
            double x = (lon + 180.0) * CellsPerDegree - 0.5 - Col0;
            double y = (90.0 - lat) * CellsPerDegree - 0.5 - Row0;
            return GroundFields.Bilinear(Factor, Width, Height, x, y);
        }

        public bool AllZero => Factor.All(f => f <= 0f);
    }

    /// <summary>
    /// The water factor of every texel of a page (256 x 256, row-major, in [0, 1]), box-filtered over the texel with up
    /// to 4 x 4 sub-samples when a texel is larger than a grid cell; null when it is 0 everywhere (open ocean).
    /// Throws <see cref="SourceUnavailableException"/> (transient) if a map tile or tile probe cannot be read now.
    /// </summary>
    public async Task<float[]?> PageFactorAsync(PageKey key, Func<string, IRangeSource> open, CancellationToken ct)
    {
        var grid = await GridAsync(PageFootprint.LatLonBounds(key), open, ct).ConfigureAwait(false);
        if (grid.AllZero) return null;
        double ppe = key.PagesPerEdge;
        double texel = CubeMap.TexelSize(key.Level, (key.X + 0.5) / ppe, (key.Y + 0.5) / ppe);
        int sub = Math.Clamp((int)Math.Ceiling(texel / (GroundFields.MetresPerDegree / CellsPerDegree)), 1, 4);
        var (lat, lon) = GroundFields.LatLon(key, sub);
        var f = new float[lat.Length];
        for (int i = 0; i < f.Length; i++) f[i] = grid.Sample(lat[i], lon[i]);
        var outp = GroundFields.BoxDown(f, sub);
        return outp.Any(v => v > 0f) ? outp : null;
    }

    /// <summary>Ground metres beyond a cell that its factor depends on (fade, openness rays and stride, data feather).</summary>
    private static double ReachM => Math.Max(FadeEndM + OpenReachM + (2 * OpenStride + 2) * (GroundFields.MetresPerDegree / CellsPerDegree), DataFeatherM + 3 * (GroundFields.MetresPerDegree / CellsPerDegree));

    /// <summary>Cells per side of a cached chunk of the factor field: 1 x 1 degree (performance pass, 15 Dec).</summary>
    public const int ChunkCells = CellsPerDegree;

    /// <summary>Most bytes of mixed (not all-0 or all-1) chunks kept in memory; 2.25 MB each.</summary>
    public long ChunkCacheBytes { get; init; } = 96L * 1024 * 1024;

    /// <summary>One 1 x 1 degree chunk of the factor: an array, or one value everywhere (all land, all open sea).</summary>
    private sealed record Chunk(float[]? Factor, float Uniform)
    {
        public float At(int i) => Factor?[i] ?? Uniform;
    }

    private readonly ConcurrentDictionary<(int Row, int Col), Lazy<Task<Chunk>>> _chunks = new();
    private readonly Queue<(int, int)> _chunkOrder = new();
    private long _chunkBytes;

    /// <summary>Chunks computed so far (a cache miss each), for tests and logs.</summary>
    public long ChunksComputed => Interlocked.Read(ref _chunksComputed);
    private long _chunksComputed;

    /// <summary>
    /// The grid for a lat/lon box: the factor on the cells under the box plus one, assembled from cached 1 x 1 degree
    /// chunks. Each chunk is computed once, from a window of the chunk plus the largest distance that matters, so its
    /// values are those any window holding that reach would give (the field is a function of ground position only),
    /// and every page inside the chunk reuses it instead of casting rays over its own 40 km window.
    /// </summary>
    public async Task<Grid> GridAsync(LatLonBox box, Func<string, IRangeSource> open, CancellationToken ct)
    {
        int col0 = (int)Math.Floor((box.LonMin + 180.0) * CellsPerDegree - 0.5) - 1;
        int col1 = (int)Math.Floor((box.LonMax + 180.0) * CellsPerDegree - 0.5) + 2;
        int row0 = (int)Math.Floor((90.0 - box.LatMax) * CellsPerDegree - 0.5) - 1;
        int row1 = (int)Math.Floor((90.0 - box.LatMin) * CellsPerDegree - 0.5) + 2;
        row0 = Math.Max(row0, 0);
        row1 = Math.Min(row1, 180 * CellsPerDegree);
        int w = col1 - col0, h = row1 - row0;
        if ((long)w * h > 6000L * 6000L || w <= 0 || h <= 0) throw new InvalidOperationException($"water grid {w} x {h} for {box} is too large");
        int cr0 = FloorDiv(row0, ChunkCells), cr1 = FloorDiv(row1 - 1, ChunkCells);
        int cc0 = FloorDiv(col0, ChunkCells), cc1 = FloorDiv(col1 - 1, ChunkCells);
        var tasks = new Dictionary<(int, int), Task<Chunk>>();
        for (int cr = cr0; cr <= cr1; cr++)
            for (int cc = cc0; cc <= cc1; cc++)
                tasks[(cr, cc)] = ChunkAsync(cr, ((cc % 360) + 360) % 360, open, ct);
        await Task.WhenAll(tasks.Values).ConfigureAwait(false);
        var factor = new float[w * h];
        foreach (var ((cr, cc), t) in tasks)
        {
            var chunk = t.Result;
            int r0 = Math.Max(row0, cr * ChunkCells), r1 = Math.Min(row1, (cr + 1) * ChunkCells);
            int c0 = Math.Max(col0, cc * ChunkCells), c1 = Math.Min(col1, (cc + 1) * ChunkCells);
            for (int r = r0; r < r1; r++)
            {
                int src = (r - cr * ChunkCells) * ChunkCells, dst = (r - row0) * w;
                for (int c = c0; c < c1; c++) factor[dst + c - col0] = chunk.At(src + c - cc * ChunkCells);
            }
        }
        return new Grid(col0, row0, w, h, factor);
    }

    private Task<Chunk> ChunkAsync(int cr, int cc, Func<string, IRangeSource> open, CancellationToken ct)
    {
        var lazy = _chunks.GetOrAdd((cr, cc), k => new Lazy<Task<Chunk>>(() => ComputeChunkAsync(k.Row, k.Col, open)));
        var t = lazy.Value;
        if (t.IsFaulted || t.IsCanceled) _chunks.TryRemove(new KeyValuePair<(int, int), Lazy<Task<Chunk>>>((cr, cc), lazy));
        return t.WaitAsync(ct);
    }

    private async Task<Chunk> ComputeChunkAsync(int cr, int cc, Func<string, IRangeSource> open)
    {
        Interlocked.Increment(ref _chunksComputed);
        double cell = GroundFields.MetresPerDegree / CellsPerDegree;
        double reach = ReachM;
        int mr = (int)Math.Ceiling(reach / cell) + 1;
        int row0 = Math.Max(cr * ChunkCells - mr, 0), row1 = Math.Min((cr + 1) * ChunkCells + mr, 180 * CellsPerDegree);
        double latA = 90.0 - (double)row0 / CellsPerDegree, latB = 90.0 - (double)row1 / CellsPerDegree;
        double cosMin = Math.Max(Math.Cos(Math.Max(Math.Abs(latA), Math.Abs(latB)) * Math.PI / 180.0), 0.01);
        int mc = (int)Math.Ceiling(reach / (cell * cosMin)) + 1;
        int col0 = cc * ChunkCells - mc, col1 = (cc + 1) * ChunkCells + mc;
        // Shared by every page that needs it, so not cancelled by any one of them.
        var window = await WindowFactorAsync(row0, row1, col0, col1, open, CancellationToken.None).ConfigureAwait(false);
        int w = col1 - col0;
        int rOff = cr * ChunkCells - row0, cOff = mc;
        int rows = Math.Min(ChunkCells, row1 - cr * ChunkCells);
        var f = new float[ChunkCells * ChunkCells];
        float first = window[rOff * w + cOff];
        bool uniform = true;
        for (int r = 0; r < ChunkCells; r++)
        {
            int rr = Math.Min(r, rows - 1);
            for (int c = 0; c < ChunkCells; c++)
            {
                float v = window[(rOff + rr) * w + cOff + c];
                f[r * ChunkCells + c] = v;
                uniform &= v == first;
            }
        }
        if (uniform) return new Chunk(null, first);
        lock (_chunkOrder)
        {
            _chunkOrder.Enqueue((cr, cc));
            _chunkBytes += f.Length * sizeof(float);
            while (_chunkBytes > ChunkCacheBytes && _chunkOrder.Count > 1)
            {
                // Every queued entry added one chunk's bytes. A key queued twice (evicted, then computed again) loses
                // its newer entry early; it is computed once more when next needed.
                _chunks.TryRemove(_chunkOrder.Dequeue(), out _);
                _chunkBytes -= f.Length * sizeof(float);
            }
        }
        return new Chunk(f, 0f);
    }

    /// <summary>The factor on a window of the fixed grid (rows [row0, row1), columns [col0, col1), columns may pass +-180).</summary>
    private async Task<float[]> WindowFactorAsync(int row0, int row1, int col0, int col1, Func<string, IRangeSource> open, CancellationToken ct)
    {
        int w = col1 - col0, h = row1 - row0;
        if ((long)w * h > 6000L * 6000L) throw new InvalidOperationException($"water window {w} x {h} at row {row0}, column {col0} is too large");
        var land = new bool[w * h];
        var data = new bool[w * h];
        // Land: the map tiles under the window, each read once at its 1/750-degree level.
        int tLat0 = FloorTo3(90.0 - (row1 - 0.5) / (double)CellsPerDegree), tLat1 = FloorTo3(90.0 - (row0 + 0.5) / (double)CellsPerDegree);
        int tLon0 = FloorTo3((col0 + 0.5) / (double)CellsPerDegree - 180.0), tLon1 = FloorTo3((col1 - 0.5) / (double)CellsPerDegree - 180.0);
        var reads = new List<Task>();
        for (int la = tLat0; la <= tLat1; la += 3)
            for (int lo = tLon0; lo <= tLon1; lo += 3)
                reads.Add(FillLandAsync(la, lo, col0, row0, w, h, land, open, ct));
        // Data: which 1 x 1 degree RGBNIR tiles exist.
        int dLat0 = (int)Math.Floor(90.0 - (row1 - 0.5) / (double)CellsPerDegree), dLat1 = (int)Math.Floor(90.0 - (row0 + 0.5) / (double)CellsPerDegree);
        int dLon0 = (int)Math.Floor((col0 + 0.5) / (double)CellsPerDegree - 180.0), dLon1 = (int)Math.Floor((col1 - 0.5) / (double)CellsPerDegree - 180.0);
        var exist = new Dictionary<(int, int), Task<bool>>();
        for (int la = dLat0; la <= dLat1; la++)
            for (int lo = dLon0; lo <= dLon1; lo++)
                exist[(la, lo)] = TileExistsAsync(la, lo, open, ct);
        await Task.WhenAll(reads.Concat(exist.Values)).ConfigureAwait(false);
        for (int la = dLat0; la <= dLat1; la++)
            for (int lo = dLon0; lo <= dLon1; lo++)
            {
                if (!exist[(la, lo)].Result) continue;
                // Cells whose centre lies in [la, la+1) x [lo, lo+1).
                int r0 = Math.Max((90 - (la + 1)) * CellsPerDegree - row0, 0), r1 = Math.Min((90 - la) * CellsPerDegree - row0, h);
                int c0 = Math.Max((lo + 180) * CellsPerDegree - col0, 0), c1 = Math.Min((lo + 181) * CellsPerDegree - col0, w);
                for (int r = r0; r < r1; r++)
                    for (int c = c0; c < c1; c++) data[r * w + c] = true;
            }

        double dy = GroundFields.MetresPerDegree / CellsPerDegree;
        var dx = new double[h];
        for (int r = 0; r < h; r++)
        {
            double lat = 90.0 - (row0 + r + 0.5) / CellsPerDegree;
            dx[r] = dy * Math.Cos(lat * Math.PI / 180.0);
        }
        var dLand = GroundFields.DistanceTo(land, w, h, dy, dx);
        var noData = new bool[data.Length];
        bool anyNoData = false;
        for (int i = 0; i < data.Length; i++) { noData[i] = !data[i]; anyNoData |= noData[i]; }
        float[]? dNo = anyNoData ? GroundFields.DistanceTo(noData, w, h, dy, dx) : null;
        var openness = Openness(land, dLand, w, h, col0, row0, dy, dx);
        var factor = new float[w * h];
        for (int i = 0; i < factor.Length; i++)
        {
            float fade = GroundFields.Smoothstep(ShoreKeepM, FadeEndM, dLand[i]);
            float f = fade > 0f ? 1f - fade * GroundFields.Smoothstep(OpenLow, OpenHigh, openness[i]) : 1f;
            if (dNo != null) f *= GroundFields.Smoothstep(0.0, DataFeatherM, dNo[i]);
            factor[i] = f;
        }
        return factor;
    }

    /// <summary>
    /// Openness per cell: on the cells whose global row and column are multiples of <see cref="OpenStride"/>, the fraction of
    /// rays that run <see cref="OpenReachM"/> without meeting land (1 when the cell is that far from all land, 0 on land);
    /// bilinear in between. Only cells where the fade can matter (water beyond <see cref="ShoreKeepM"/>) are cast.
    /// </summary>
    private static float[] Openness(bool[] land, float[] dLand, int w, int h, int col0, int row0, double dy, double[] dx)
    {
        int s = OpenStride;
        int ga0 = FloorDiv(col0, s), ga1 = FloorDiv(col0 + w - 1, s) + 1;
        int gb0 = FloorDiv(row0, s), gb1 = FloorDiv(row0 + h - 1, s) + 1;
        int aw = ga1 - ga0 + 1, ah = gb1 - gb0 + 1;
        var coarse = new float[aw * ah];
        var dirs = new (double S, double C)[Rays];
        for (int k = 0; k < Rays; k++) dirs[k] = (Math.Sin(2 * Math.PI * k / Rays), Math.Cos(2 * Math.PI * k / Rays));
        int steps = (int)Math.Ceiling(OpenReachM / dy);
        for (int b = 0; b < ah; b++)
            for (int a = 0; a < aw; a++)
            {
                int c = (ga0 + a) * s - col0, r = (gb0 + b) * s - row0;
                int cc = Math.Clamp(c, 0, w - 1), rc = Math.Clamp(r, 0, h - 1);
                int i = rc * w + cc;
                if (land[i] || dLand[i] <= ShoreKeepM * 0.5) { coarse[b * aw + a] = 0f; continue; }
                if (dLand[i] >= OpenReachM + dy) { coarse[b * aw + a] = 1f; continue; }
                int free = 0;
                double kx = dy / dx[rc];
                foreach (var (sn, cs) in dirs)
                {
                    bool hit = false;
                    for (int t = 1; t <= steps && !hit; t++)
                    {
                        int rr = r - (int)Math.Round(sn * t), c2 = c + (int)Math.Round(cs * t * kx);
                        if ((uint)rr >= (uint)h || (uint)c2 >= (uint)w) break; // outside the window: counted as water
                        hit = land[rr * w + c2];
                    }
                    if (!hit) free++;
                }
                coarse[b * aw + a] = (float)free / Rays;
            }
        var outp = new float[w * h];
        for (int r = 0; r < h; r++)
            for (int c = 0; c < w; c++)
            {
                double x = (double)(col0 + c) / s - ga0, y = (double)(row0 + r) / s - gb0;
                outp[r * w + c] = GroundFields.Bilinear(coarse, aw, ah, x, y);
            }
        return outp;
    }

    private static int FloorDiv(int a, int b) => (int)Math.Floor((double)a / b);

    private static int FloorTo3(double deg) => (int)Math.Floor(deg / 3.0) * 3;

    private async Task FillLandAsync(int lat3, int lon3, int col0, int row0, int w, int h, bool[] land, Func<string, IRangeSource> open, CancellationToken ct)
    {
        var map = await OpenMapAsync(MapTileUrl(lat3, lon3), open, ct).ConfigureAwait(false);
        if (map == null) return; // no tile: all water
        int level = MapLevel(map);
        var lv = map.Levels[level];
        // Tile cell (0, 0) is global cell ((90 - lat3 - 3) * 750, (lon3 + 180) * 750) in rows/cols. Columns may be
        // offset by a multiple of 360 degrees when the window crosses the antimeridian.
        int tileRow0 = (90 - lat3 - 3) * CellsPerDegree;
        int tileCol0 = (lon3 + 180) * CellsPerDegree;
        int wrap = 360 * CellsPerDegree;
        while (tileCol0 + lv.Width <= col0) tileCol0 += wrap;
        while (tileCol0 > col0 + w) tileCol0 -= wrap;
        int x0 = Math.Max(col0 - tileCol0, 0), x1 = Math.Min(col0 + w - tileCol0, lv.Width);
        int y0 = Math.Max(row0 - tileRow0, 0), y1 = Math.Min(row0 + h - tileRow0, lv.Height);
        if (x0 >= x1 || y0 >= y1) return;
        var buf = await map.ReadWindowAsync(level, x0, y0, x1 - x0, y1 - y0, ct).ConfigureAwait(false);
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                byte cls = buf.Data[(y - y0) * (x1 - x0) + (x - x0)];
                if (cls != 80 && cls != 0) land[(tileRow0 + y - row0) * w + (tileCol0 + x - col0)] = true;
            }
    }

    /// <summary>The level whose cell is 1/750 degree (2250 px for the 3 degree tile); level 0 for a fixture stored at that size.</summary>
    internal static int MapLevel(CogFile map)
    {
        for (int i = 0; i < map.Levels.Count; i++)
            if (map.Levels[i].Width == 3 * CellsPerDegree) return i;
        throw new InvalidDataException($"{map.Source.Id}: no level of {3 * CellsPerDegree} px");
    }

    private Task<CogFile?> OpenMapAsync(string url, Func<string, IRangeSource> open, CancellationToken ct)
    {
        var lazy = _maps.GetOrAdd(url, u => new Lazy<Task<CogFile?>>(async () =>
        {
            try { return await CogFile.OpenAsync(open(u)).ConfigureAwait(false); }
            catch (SourceUnavailableException e) when (e.Permanent) { return null; }
        }));
        var t = lazy.Value;
        if (t.IsFaulted || t.IsCanceled) _maps.TryRemove(new KeyValuePair<string, Lazy<Task<CogFile?>>>(url, lazy));
        return t.WaitAsync(ct);
    }

    private Task<bool> TileExistsAsync(int lat, int lon, Func<string, IRangeSource> open, CancellationToken ct)
    {
        string url = WorldCoverSource.TileUrl(lat, lon);
        var lazy = _tiles.GetOrAdd(url, u => new Lazy<Task<bool>>(async () =>
        {
            try
            {
                var m = await open(u).ReadAsync(0, 8).ConfigureAwait(false);
                return m.Length > 0;
            }
            catch (SourceUnavailableException e) when (e.Permanent) { return false; }
        }));
        var t = lazy.Value;
        if (t.IsFaulted || t.IsCanceled) _tiles.TryRemove(new KeyValuePair<string, Lazy<Task<bool>>>(url, lazy));
        return t.WaitAsync(ct);
    }
}
