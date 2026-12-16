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
/// on which page asked.
/// <para>
/// <b>Stock land and depth (version 3, review step2-gap-water).</b> The fade only hands over to stock where stock draws sea. With
/// a stock height map (<see cref="Stock"/>, <see cref="IStockLand"/>), <c>L(p)</c> is the stock land fraction (1 where the
/// stock ground stands above the sea: inland lakes such as the Great Lakes, and the strip between the real coast and
/// stock's coarse 2.4 km coast), and the rule gives two fields:
/// <code>
///   s2(p)   = (1 - smoothstep(ShoreKeepM, FadeEndM, dLand) * sea(p) * (1 - L(p))) * smoothstep(0, DataFeatherM, dNoData)
///   fill(p) = water(p) * max(smoothstep(0, FillLandHi, L(p)), 1 - smoothstep(FillDepthLoM, FillDepthHiM, -H(p)))
/// </code>
/// <c>s2</c> is the weight of the photo (the old factor where L = 0), <c>fill</c> the alpha of a plain water colour
/// (<see cref="FillReflectance"/>) under it, where the cell is water and stock would show its own ground: on stock land
/// (no KSA ocean at all), and under stock sea shallower than about 100 m (<c>H</c> the stock height), where KSA's ocean
/// is nearly clear below 10 km (opacity about view path / 100 m) and the stock sea bed shows its Beach/Desert biome
/// sand and dunes (seen 5 km off Starbase, stock depth 12 m). From 20 km up KSA's ocean is opaque over stock sea, so
/// there the fill only shows on stock land. So lake and sea water look like water, and the photo's missing tiles and
/// swath ends become water colour, not stock ground. Without a stock map fill = 0 and L = 0: version 1, byte for byte.
/// </para>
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

    /// <summary>The rule without a stock map (the layers' BakeVersion includes it); <see cref="RuleVersion"/> with one.</summary>
    public const int Version = 1;

    /// <summary>
    /// The rule with a stock map: the fade only where stock draws sea, and the water fill. (2 was an interim test build
    /// on 15 Dec with the fill on stock land only; its pages may sit in the test profile's cache.)
    /// </summary>
    public const int StockVersion = 3;

    /// <summary>Stock land fraction at which the fill reaches alpha 1 (0 = none of the stock land colour shows).</summary>
    public const float FillLandHi = 0.25f;

    /// <summary>
    /// Stock sea depths (m) over which the fill fades out: full alpha to 40 m, none from 120 m (the shelf edge: off
    /// Starbase the stock sea is 44 m deep at 55 km and 234 m at 85 km; off Cocoa Beach 39 m at 50 km, 257 m at 60 km).
    /// </summary>
    public const double FillDepthLoM = 40.0, FillDepthHiM = 120.0;

    /// <summary>
    /// Surface reflectance of the water fill (R, G, B), toned like the layer's Sentinel-2: a dark green-blue between
    /// Sentinel-2's open Gulf (about 0.02, 0.035, 0.05) and its lakes (Erie about 0.03, 0.045, 0.04).
    /// </summary>
    public static readonly float[] FillReflectance = [0.024f, 0.040f, 0.048f];

    /// <summary>
    /// The stock map every new rule uses unless given one (set once by the mod before the layers are made; null in tests
    /// and when the game's height map cannot be read).
    /// </summary>
    public static IStockLand? DefaultStock { get; set; }

    /// <summary>The stock land map of this rule, or null for version 1 (no fill, fade wherever the water is open).</summary>
    public IStockLand? Stock { get; init; } = DefaultStock;

    /// <summary><see cref="Version"/> or <see cref="StockVersion"/>, whichever this rule computes.</summary>
    public int RuleVersion => Stock != null ? StockVersion : Version;

    /// <summary>Stock land is evaluated on every StockStride-th cell (600 m; the stock map's texels are 2.4 km) and interpolated.</summary>
    public const int StockStride = 4;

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
    public sealed record Grid(int Col0, int Row0, int Width, int Height, float[] Factor, float[] Fill)
    {
        /// <summary>Photo weight at a lat/lon (bilinear between cell centres).</summary>
        public float Sample(double lat, double lon) => GroundFields.Bilinear(Factor, Width, Height, X(lon), Y(lat));

        /// <summary>Water fill alpha at a lat/lon (bilinear between cell centres).</summary>
        public float SampleFill(double lat, double lon) => GroundFields.Bilinear(Fill, Width, Height, X(lon), Y(lat));

        private double X(double lon) => (lon + 180.0) * CellsPerDegree - 0.5 - Col0;
        private double Y(double lat) => (90.0 - lat) * CellsPerDegree - 0.5 - Row0;

        public bool AllZero => Factor.All(f => f <= 0f) && Fill.All(f => f <= 0f);
    }

    /// <summary>The two fields of a page (256 x 256 each, in [0, 1]); either null when 0 on every texel.</summary>
    public sealed record PageFields(float[]? Photo, float[]? Fill);

    /// <summary>
    /// The water factor of every texel of a page (256 x 256, row-major, in [0, 1]), box-filtered over the texel with up
    /// to 4 x 4 sub-samples when a texel is larger than a grid cell; null when it is 0 everywhere (open ocean).
    /// Throws <see cref="SourceUnavailableException"/> (transient) if a map tile or tile probe cannot be read now.
    /// </summary>
    public async Task<float[]?> PageFactorAsync(PageKey key, Func<string, IRangeSource> open, CancellationToken ct)
        => (await PageFieldsAsync(key, open, ct)).Photo;

    /// <summary>
    /// The photo weight and the water fill alpha of every texel of a page, box-filtered as <see cref="PageFactorAsync"/>.
    /// </summary>
    public async Task<PageFields> PageFieldsAsync(PageKey key, Func<string, IRangeSource> open, CancellationToken ct)
    {
        var box = PageFootprint.LatLonBounds(key);
        if (!Reaches(box)) return new PageFields(null, null);
        var grid = Fits(Cells(box)) ? await GridAsync(box, open, ct) : null;
        if (grid is { AllZero: true }) return new PageFields(null, null);
        double ppe = key.PagesPerEdge;
        double texel = CubeMap.TexelSize(key.Level, (key.X + 0.5) / ppe, (key.Y + 0.5) / ppe);
        int sub = Math.Clamp((int)Math.Ceiling(texel / (GroundFields.MetresPerDegree / CellsPerDegree)), 1, 4);
        using var scratch = new Scratch();
        var (lat, lon) = GroundFields.LatLon(key, sub, scratch);
        int n = PageLayout.PageSize * sub * PageLayout.PageSize * sub;
        // BoxDown returns its input when sub is 1, so only finer samples may be borrowed.
        var f = sub == 1 ? new float[n] : scratch.Floats(n);
        var g = grid == null || grid.Fill.Any(v => v > 0f) ? sub == 1 ? new float[n] : scratch.Floats(n) : null;   // not f: BoxDown returns its input when sub is 1
        if (grid == null) await SamplePartAsync(0, 0, PageLayout.PageSize * sub);
        else
        {
            for (int i = 0; i < n; i++) f[i] = grid.Sample(lat[i], lon[i]);
            if (g != null) for (int i = 0; i < n; i++) g[i] = grid.SampleFill(lat[i], lon[i]);
        }
        var photo = GroundFields.BoxDown(f, sub);
        float[]? fill = null;
        if (g != null)
        {
            fill = GroundFields.BoxDown(g, sub);
            if (!fill.Any(v => v > 0f)) fill = null;
        }
        return new PageFields(photo.Any(v => v > 0f) ? photo : null, fill);

        // Far north a coarse page is 13 degrees wide and more, too much for one grid: quarters of it, one after the other, each
        // with a grid of its own (the fields are functions of ground position only, so no seams).
        async Task SamplePartAsync(int x0, int y0, int size)
        {
            int side = PageLayout.PageSize * sub;
            double latMin = double.MaxValue, latMax = double.MinValue, lonMin = double.MaxValue, lonMax = double.MinValue;
            for (int y = y0; y < y0 + size; y++)
                for (int x = x0; x < x0 + size; x++)
                {
                    int i = y * side + x;
                    latMin = Math.Min(latMin, lat[i]); latMax = Math.Max(latMax, lat[i]);
                    lonMin = Math.Min(lonMin, lon[i]); lonMax = Math.Max(lonMax, lon[i]);
                }
            var part = new LatLonBox(latMin, latMax, lonMin, lonMax);
            if (!Reaches(part)) return;
            if (!Fits(Cells(part)) && size > 1)
            {
                int half = size / 2;
                for (int q = 0; q < 4; q++) await SamplePartAsync(x0 + (q & 1) * half, y0 + (q >> 1) * half, half);
                return;
            }
            var own = await GridAsync(part, open, ct);
            if (own.AllZero) return;
            for (int y = y0; y < y0 + size; y++)
                for (int x = x0; x < x0 + size; x++)
                {
                    int i = y * side + x;
                    f[i] = own.Sample(lat[i], lon[i]);
                    g![i] = own.SampleFill(lat[i], lon[i]);
                }
        }
    }

    /// <summary>The cells under a lat/lon box plus one.</summary>
    private static (int Col0, int Row0, int Width, int Height) Cells(LatLonBox box)
    {
        int col0 = (int)Math.Floor((box.LonMin + 180.0) * CellsPerDegree - 0.5) - 1;
        int col1 = (int)Math.Floor((box.LonMax + 180.0) * CellsPerDegree - 0.5) + 2;
        int row0 = (int)Math.Floor((90.0 - box.LatMax) * CellsPerDegree - 0.5) - 1;
        int row1 = (int)Math.Floor((90.0 - box.LatMin) * CellsPerDegree - 0.5) + 2;
        row0 = Math.Max(row0, 0);
        row1 = Math.Min(row1, 180 * CellsPerDegree);
        return (col0, row0, col1 - col0, row1 - row0);
    }

    /// <summary>Most cells of one grid (two floats each). Tests set it lower.</summary>
    internal long MaxGridCells { get; init; } = 6000L * 6000L;

    private bool Fits((int Col0, int Row0, int Width, int Height) c) => (long)c.Width * c.Height <= MaxGridCells;

    /// <summary>Ground metres beyond a cell that its factor depends on (fade, openness rays and stride, data feather).</summary>
    private static double ReachM => Math.Max(FadeEndM + OpenReachM + (2 * OpenStride + 2) * (GroundFields.MetresPerDegree / CellsPerDegree), DataFeatherM + 3 * (GroundFields.MetresPerDegree / CellsPerDegree));

    /// <summary>Cells per side of a cached chunk of the factor field: 1 x 1 degree (performance pass, 15 Dec).</summary>
    public const int ChunkCells = CellsPerDegree;

    /// <summary>Most bytes of mixed (not all-0 or all-1) chunks kept in memory; 2.25 MB per field (photo, fill).</summary>
    public long ChunkCacheBytes { get; init; } = 96L * 1024 * 1024;

    /// <summary>One 1 x 1 degree chunk of the two fields: arrays, or one value each everywhere (all land, all open sea).</summary>
    private sealed record Chunk(float[]? Factor, float Uniform, float[]? Fill, float UniformFill)
    {
        public float At(int i) => Factor?[i] ?? Uniform;
        public float FillAt(int i) => Fill?[i] ?? UniformFill;
    }

    private readonly ConcurrentDictionary<(int Row, int Col), Lazy<Task<Chunk>>> _chunks = new();
    private readonly Queue<(int, int, long)> _chunkOrder = new();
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
        var cells = Cells(box);
        var (col0, row0, w, h) = cells;
        int col1 = col0 + w, row1 = row0 + h;
        if (!Fits(cells) || w <= 0 || h <= 0) throw new InvalidOperationException($"water grid {w} x {h} for {box} is too large");
        int cr0 = FloorDiv(row0, ChunkCells), cr1 = FloorDiv(row1 - 1, ChunkCells);
        int cc0 = FloorDiv(col0, ChunkCells), cc1 = FloorDiv(col1 - 1, ChunkCells);
        var tasks = new Dictionary<(int, int), Task<Chunk>>();
        for (int cr = cr0; cr <= cr1; cr++)
            for (int cc = cc0; cc <= cc1; cc++)
                tasks[(cr, cc)] = ChunkAsync(cr, ((cc % 360) + 360) % 360, open, ct);
        await Task.WhenAll(tasks.Values);
        var factor = new float[w * h];
        var fill = new float[w * h];
        foreach (var ((cr, cc), t) in tasks)
        {
            var chunk = t.Result;
            int r0 = Math.Max(row0, cr * ChunkCells), r1 = Math.Min(row1, (cr + 1) * ChunkCells);
            int c0 = Math.Max(col0, cc * ChunkCells), c1 = Math.Min(col1, (cc + 1) * ChunkCells);
            for (int r = r0; r < r1; r++)
            {
                int src = (r - cr * ChunkCells) * ChunkCells, dst = (r - row0) * w;
                for (int c = c0; c < c1; c++)
                {
                    factor[dst + c - col0] = chunk.At(src + c - cc * ChunkCells);
                    fill[dst + c - col0] = chunk.FillAt(src + c - cc * ChunkCells);
                }
            }
        }
        return new Grid(col0, row0, w, h, factor, fill);
    }

    /// <summary>
    /// The latitudes with photos and a land map (WorldCover: 60 S to 82.75 N, in whole tiles). Beyond them everything is stock:
    /// "no land map" there used to read as "all sea", and the window of a chunk near a pole is hundreds of degrees wide.
    /// </summary>
    public const int SouthLimit = -60, NorthLimit = 84;

    /// <summary>False when the box lies wholly beyond <see cref="SouthLimit"/> or <see cref="NorthLimit"/>.</summary>
    public static bool Reaches(LatLonBox box) => box.LatMax > SouthLimit && box.LatMin < NorthLimit;

    private static readonly Task<Chunk> NothingThere = Task.FromResult(new Chunk(null, 0f, null, 0f));

    private Task<Chunk> ChunkAsync(int cr, int cc, Func<string, IRangeSource> open, CancellationToken ct)
    {
        if (90 - cr <= SouthLimit || 90 - (cr + 1) >= NorthLimit) return NothingThere;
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
        using var scratch = new Scratch();
        var (window, windowFill) = await WindowFactorAsync(row0, row1, col0, col1, open, scratch, CancellationToken.None);
        int w = col1 - col0;
        int rOff = cr * ChunkCells - row0, cOff = mc;
        int rows = Math.Min(ChunkCells, row1 - cr * ChunkCells);
        var f = scratch.Floats(ChunkCells * ChunkCells);
        var g = scratch.Floats(ChunkCells * ChunkCells);
        float first = window[rOff * w + cOff], firstFill = windowFill[rOff * w + cOff];
        bool uniform = true, uniformFill = true;
        for (int r = 0; r < ChunkCells; r++)
        {
            int rr = Math.Min(r, rows - 1);
            for (int c = 0; c < ChunkCells; c++)
            {
                int i = (rOff + rr) * w + cOff + c;
                float v = window[i], vf = windowFill[i];
                f[r * ChunkCells + c] = v;
                g[r * ChunkCells + c] = vf;
                uniform &= v == first;
                uniformFill &= vf == firstFill;
            }
        }
        if (uniform && uniformFill) return new Chunk(null, first, null, firstFill);
        var chunk = new Chunk(uniform ? null : f.AsSpan(0, ChunkCells * ChunkCells).ToArray(), first, uniformFill ? null : g.AsSpan(0, ChunkCells * ChunkCells).ToArray(), firstFill);
        long bytes = ((uniform ? 0 : 1) + (uniformFill ? 0 : 1)) * (long)ChunkCells * ChunkCells * sizeof(float);
        lock (_chunkOrder)
        {
            _chunkOrder.Enqueue((cr, cc, bytes));
            _chunkBytes += bytes;
            while (_chunkBytes > ChunkCacheBytes && _chunkOrder.Count > 1)
            {
                // Every queued entry added its chunk's bytes. A key queued twice (evicted, then computed again) loses
                // its newer entry early; it is computed once more when next needed.
                var (er, ec, eb) = _chunkOrder.Dequeue();
                _chunks.TryRemove((er, ec), out _);
                _chunkBytes -= eb;
            }
        }
        return chunk;
    }

    /// <summary>The photo weight and fill on a window of the fixed grid (rows [row0, row1), columns [col0, col1), columns may pass +-180), in arrays of <paramref name="scratch"/>.</summary>
    private async Task<(float[] Factor, float[] Fill)> WindowFactorAsync(int row0, int row1, int col0, int col1, Func<string, IRangeSource> open, Scratch scratch, CancellationToken ct)
    {
        int w = col1 - col0, h = row1 - row0, n = w * h;
        if ((long)w * h > 6000L * 6000L) throw new InvalidOperationException($"water window {w} x {h} at row {row0}, column {col0} is too large");
        var land = scratch.Bools(n);
        var data = scratch.Bools(n);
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
        await Task.WhenAll(reads.Concat(exist.Values));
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
        var dLand = GroundFields.DistanceTo(land, w, h, dy, dx, scratch);
        var noData = scratch.Bools(n);
        bool anyNoData = false;
        for (int i = 0; i < n; i++) { noData[i] = !data[i]; anyNoData |= noData[i]; }
        float[]? dNo = anyNoData ? GroundFields.DistanceTo(noData, w, h, dy, dx, scratch) : null;
        var openness = Openness(land, dLand, w, h, col0, row0, dy, dx, scratch);
        var (stockLand, stockDepthKeep) = Stock != null ? StockFields(Stock, land, w, h, col0, row0, scratch) : (null, null);
        var factor = scratch.Floats(n);
        var fill = scratch.Floats(n);
        for (int i = 0; i < n; i++)
        {
            float fade = GroundFields.Smoothstep(ShoreKeepM, FadeEndM, dLand[i]);
            float l = stockLand?[i] ?? 0f;
            float f = fade > 0f ? 1f - fade * GroundFields.Smoothstep(OpenLow, OpenHigh, openness[i]) * (1f - l) : 1f;
            if (dNo != null) f *= GroundFields.Smoothstep(0.0, DataFeatherM, dNo[i]);
            factor[i] = f;
            if (!land[i] && stockDepthKeep != null) fill[i] = Math.Max(GroundFields.Smoothstep(0.0, FillLandHi, l), stockDepthKeep[i]);
        }
        return (factor, fill);
    }

    /// <summary>
    /// Stock land fraction and the fill's depth term <c>1 - smoothstep(FillDepthLoM, FillDepthHiM, -H)</c> per cell:
    /// evaluated on the cells whose global row and column are multiples of <see cref="StockStride"/> and bilinear in
    /// between, so the same for every window. 0 on land cells (not needed there).
    /// </summary>
    private static (float[] Land, float[] DepthKeep) StockFields(IStockLand stock, bool[] land, int w, int h, int col0, int row0, Scratch scratch)
    {
        int s = StockStride;
        int ga0 = FloorDiv(col0, s), ga1 = FloorDiv(col0 + w - 1, s) + 1;
        int gb0 = FloorDiv(row0, s), gb1 = FloorDiv(row0 + h - 1, s) + 1;
        int aw = ga1 - ga0 + 1, ah = gb1 - gb0 + 1;
        var coarse = new float[aw * ah];
        var coarseKeep = new float[aw * ah];
        var few = new ParallelOptions { TaskScheduler = TaskScheduler.Current, MaxDegreeOfParallelism = Math.Max(1, TaskScheduler.Current.MaximumConcurrencyLevel / 2) };
        Parallel.For(0, ah, few, b =>
        {
            double lat = 90.0 - ((gb0 + b) * s + 0.5) / CellsPerDegree;
            for (int a = 0; a < aw; a++)
            {
                double lon = ((ga0 + a) * s + 0.5) / CellsPerDegree - 180.0;
                coarse[b * aw + a] = stock.LandFraction(lat, lon);
                coarseKeep[b * aw + a] = 1f - GroundFields.Smoothstep(FillDepthLoM, FillDepthHiM, -stock.HeightAt(lat, lon));
            }
        });
        var outp = scratch.Floats(w * h);
        var keep = scratch.Floats(w * h);
        for (int r = 0; r < h; r++)
            for (int c = 0; c < w; c++)
            {
                if (land[r * w + c]) continue;
                double x = (double)(col0 + c) / s - ga0, y = (double)(row0 + r) / s - gb0;
                outp[r * w + c] = GroundFields.Bilinear(coarse, aw, ah, x, y);
                keep[r * w + c] = GroundFields.Bilinear(coarseKeep, aw, ah, x, y);
            }
        return (outp, keep);
    }

    /// <summary>
    /// Openness per cell: on the cells whose global row and column are multiples of <see cref="OpenStride"/>, the fraction of
    /// rays that run <see cref="OpenReachM"/> without meeting land (1 when the cell is that far from all land, 0 on land);
    /// bilinear in between. Only cells where the fade can matter (water beyond <see cref="ShoreKeepM"/>) are cast.
    /// </summary>
    private static float[] Openness(bool[] land, float[] dLand, int w, int h, int col0, int row0, double dy, double[] dx, Scratch scratch)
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
        var outp = scratch.Floats(w * h);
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
        var map = await OpenMapAsync(MapTileUrl(lat3, lon3), open, ct);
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
        using var scratch = new Scratch();
        var buf = await map.ReadWindowAsync(level, x0, y0, x1 - x0, y1 - y0, ct, scratch);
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

    /// <summary>Finest cells per degree <see cref="WaterMaskAsync"/> reads: the land-cover map's /4 overview (about 37 m).</summary>
    public const int MaskCellsPerDegree = 3000;

    private readonly ConcurrentDictionary<ulong, Lazy<Task<bool[]?>>> _masks = new();

    /// <summary>
    /// Water (class 80, or no map tile) at every texel centre of a 256 x 256 page, nearest cell of the land-cover map at
    /// about the page's own texel size but no finer than <see cref="MaskCellsPerDegree"/>; null when there is none.
    /// For the L11 grid of the aerials' glint rule, which the distance grid above (150 m) is too coarse for. Memoised.
    /// </summary>
    public Task<bool[]?> WaterMaskAsync(PageKey key, Func<string, IRangeSource> open, CancellationToken ct)
    {
        if (_masks.Count > 512) _masks.Clear();
        var lazy = _masks.GetOrAdd(key.Value, _ => new Lazy<Task<bool[]?>>(() => WaterMaskCoreAsync(key, open, CancellationToken.None)));
        var t = lazy.Value;
        if (t.IsFaulted || t.IsCanceled) _masks.TryRemove(new KeyValuePair<ulong, Lazy<Task<bool[]?>>>(key.Value, lazy));
        return t.WaitAsync(ct);
    }

    private async Task<bool[]?> WaterMaskCoreAsync(PageKey key, Func<string, IRangeSource> open, CancellationToken ct)
    {
        var (lat, lon) = GroundFields.LatLon(key, 1);
        var water = new bool[lat.Length];
        bool any = false;
        foreach (var tile in Enumerable.Range(0, lat.Length).GroupBy(i => (La: FloorTo3(lat[i]), Lo: FloorTo3(lon[i]))))
        {
            var map = await OpenMapAsync(MapTileUrl(tile.Key.La, tile.Key.Lo), open, ct);
            if (map == null)
            {
                foreach (int i in tile) water[i] = true;
                any = true;
                continue;
            }
            int level = 0;
            while (level + 1 < map.Levels.Count && map.Levels[level].Width > 3 * MaskCellsPerDegree) level++;
            var lv = map.Levels[level];
            double perDegree = lv.Width / 3.0;
            var cells = tile.Select(i => (Texel: i,
                X: Math.Clamp((int)((lon[i] - tile.Key.Lo) * perDegree), 0, lv.Width - 1),
                Y: Math.Clamp((int)((tile.Key.La + 3 - lat[i]) * perDegree), 0, lv.Height - 1))).ToList();
            int x0 = cells.Min(c => c.X), y0 = cells.Min(c => c.Y), w = cells.Max(c => c.X) - x0 + 1, h = cells.Max(c => c.Y) - y0 + 1;
            using var scratch = new Scratch();
            var buf = await map.ReadWindowAsync(level, x0, y0, w, h, ct, scratch);
            foreach (var c in cells)
                if (buf.Data[(c.Y - y0) * w + (c.X - x0)] == 80) { water[c.Texel] = true; any = true; }
        }
        return any ? water : null;
    }

    private Task<CogFile?> OpenMapAsync(string url, Func<string, IRangeSource> open, CancellationToken ct)
    {
        var lazy = _maps.GetOrAdd(url, u => new Lazy<Task<CogFile?>>(async () =>
        {
            try { return await CogFile.OpenAsync(open(u)); }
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
                var m = await open(u).ReadAsync(0, 8);
                return m.Length > 0;
            }
            catch (SourceUnavailableException e) when (e.Permanent) { return false; }
        }));
        var t = lazy.Value;
        if (t.IsFaulted || t.IsCanceled) _tiles.TryRemove(new KeyValuePair<string, Lazy<Task<bool>>>(url, lazy));
        return t.WaitAsync(ct);
    }
}
