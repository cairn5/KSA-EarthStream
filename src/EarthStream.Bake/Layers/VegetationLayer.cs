using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using EarthStream.Bake.Baking;
using EarthStream.Bake.Tiff;
using EarthStream.Core;
using EarthStream.Core.Packs;

namespace EarthStream.Bake.Layers;

/// <summary>
/// Clutter masks on demand from a canopy height map (design 08 §1, the "on demand" vegetation tier): pages of one level
/// (<see cref="Level"/>, about 4-5 m texels) whose texels say how much woody vegetation stands there, so the mod keeps
/// the game's stock trees only where real trees are, and clears them from pads, roads, buildings, open ground and water.
/// No AI in the client (design 08 F10): the map is Meta and WRI's, made offline by them (<see cref="CanopyHeight"/>).
/// <para>
/// <b>Page format.</b> A normal 256 x 256 RGBA8 page (format.md §2, gutter included) in the page cache, cache group
/// <c>vegetation</c>, never drawn as imagery: R = vegetation density 0..1, G = coverage in its upper six bits
/// (the fraction of the texel the map has data for, 0..63) and the open ground's kind in the lower two
/// (<see cref="CanopyGround"/>, from ESA WorldCover), B = 0, A = 255. The payload is the clutter mask's RG on the face-uv grid of format.md §3b, so the
/// mod copies it straight into its vegetation window (<see cref="VegetationWindow"/>).
/// </para>
/// <para>
/// <b>Density</b> follows the two-tier convention of the hand-baked masks (tools/clutter <c>green_cap</c> 0.6): per
/// sample of canopy height h (metres), green = ramp(h, 1, 3) and tall = ramp(h, 3, 10); a texel averages
/// R = 0.6 green + 0.4 tall over its <see cref="SubSamples"/>² samples (about 1.1 m apart, the map's own pixel).
/// Bare ground, roads, roofs and water are 0; shrubs and low scrub reach 0.6, where the shipped Tree and SmallTree policies
/// (lo 0.62) keep none; closed forest over 10 m is 1. A sample in a tile the map does not have (sea) counts as covered
/// bare ground; a sample under cloud, or in a tile that cannot be read, is not covered (stock clutter stays there).
/// </para>
/// </summary>
public sealed class VegetationLayer : IOnDemandLayer
{
    public const string LayerName = "ondemand_vegetation";
    public const string Group = "vegetation";

    /// <summary>The one level baked: L13, about 5.1 m texels at a face centre, 4.4 m at Kennedy, 4.3 m at Vandenberg.</summary>
    public const int Level = 13;

    /// <summary>Samples per texel edge (16 a texel).</summary>
    public const int SubSamples = 4;

    public const float GreenLoM = 1f, GreenHiM = 3f, TallLoM = 3f, TallHiM = 10f;
    public const float GreenWeight = 0.6f, TallWeight = 0.4f;

    /// <summary>Largest window read from one tile for one page (pixels per edge); larger means a mapping bug.</summary>
    public const int MaxWindow = 4096;

    private readonly Func<int, int, (string Chm, string? Mask)> _urls;
    private readonly Func<int, int, string> _ground;
    private readonly ConditionalWeakTable<IBakeContext, ConcurrentDictionary<string, Lazy<Task<CogFile?>>>> _files = new();

    /// <param name="index">Which tiles exist; null = the compiled-in index.</param>
    /// <param name="urls">Tile (x, y) to the canopy file and its cloud mask (null = no mask); null = the public bucket.</param>
    /// <param name="ground">Land-cover tile (south-west corner, degrees) to its file; null = the public bucket.</param>
    public VegetationLayer(CanopyTileIndex? index = null, Func<int, int, (string Chm, string? Mask)>? urls = null, Func<int, int, string>? ground = null)
    {
        _ground = ground ?? WaterRule.MapTileUrl;
        Index = index ?? CanopyTileIndex.Default;
        _urls = urls ?? ((x, y) => (CanopyHeight.ChmUrl(x, y), CanopyHeight.MaskUrl(x, y)));
    }

    public CanopyTileIndex Index { get; }

    public string Name => LayerName;
    public string CacheGroup => Group;
    public int MinLevel => Level;
    public int MaxLevel => Level;

    /// <summary>The clutter directory's priority: over the regional Gulf Landsat mask (10), under the hand-baked site masks (90, 100).</summary>
    public int Priority => 50;

    public int BakeVersion => Version;
    public static int Version => Recipe.Version(Recipe.Vegetation, 2);
    public int CodeVersion => Code;
    public static int Code => Recipe.Vegetation;

    public string Attribution =>
        "Tree masks: High Resolution Canopy Height Maps (CHM) by WRI and Meta; Meta and World Resources Institute (WRI) - 2024; "
        + "source imagery for CHM (c) 2016 Maxar. CC BY 4.0 (https://creativecommons.org/licenses/by/4.0/); modified: "
        + "resampled into tree masks. https://registry.opendata.aws/dataforgood-fb-forests/ Open ground: (c) ESA WorldCover project 2021 / "
        + "Contains modified Copernicus Sentinel data (2021) processed by ESA WorldCover consortium, CC BY 4.0.";

    public bool MayCover(PageKey key)
    {
        if (key.Level != Level) return false;
        double n = key.PagesPerEdge;
        var (lat, _) = CubeMap.DirectionToLatLon(CubeMap.FaceUvToCubePoint(key.Face, (key.X + 0.5) / n, (key.Y + 0.5) / n));
        return Math.Abs(lat) < CanopyHeight.MaxLatitude + 0.05; // a page reaching into the map keeps it; beyond is never asked
    }

    public async Task<BakedPage?> BakeAsync(PageKey key, IBakeContext context, CancellationToken ct)
    {
        if (!MayCover(key)) return null;
        var rgba = await BakeRgbaAsync(key, context.Open, _files.GetValue(context, _ => new()), ct);
        if (rgba == null) return null;
        var (blob, constant) = PageBaker.Blob(rgba);
        return new BakedPage(key, rgba, blob, constant);
    }

    /// <summary>The page's RGBA (R density, G coverage), or null when no texel has any coverage.</summary>
    public Task<byte[]?> BakeRgbaAsync(PageKey key, Func<string, IRangeSource> open, CancellationToken ct = default) =>
        BakeRgbaAsync(key, open, new ConcurrentDictionary<string, Lazy<Task<CogFile?>>>(), ct);

    private sealed class TileData
    {
        public required int Tx, Ty;
        public double A, B, C, D;          // local col = A gx + B, row = C gy + D
        public int X0, Y0, W, H;           // window in file pixels
        public byte[]? Chm, Mask;          // null Chm: the file is missing or unreadable (not covered)
        public double MinCol = double.MaxValue, MaxCol = double.MinValue, MinRow = double.MaxValue, MaxRow = double.MinValue;
    }

    private async Task<byte[]?> BakeRgbaAsync(PageKey key, Func<string, IRangeSource> open,
        ConcurrentDictionary<string, Lazy<Task<CogFile?>>> files, CancellationToken ct)
    {
        const int P = PageMapping.Points;
        var page = PageMapping.ForPage(key);
        // Control grid in global Web Mercator pixels, x unwrapped round the page centre (a page across 180 degrees).
        var gx = new double[P * P];
        var gy = new double[P * P];
        double cx = CanopyHeight.GlobalPixel(page.Lat[P * P / 2], page.Lon[P * P / 2]).X;
        for (int i = 0; i < gx.Length; i++)
        {
            var (x, y) = CanopyHeight.GlobalPixel(page.Lat[i], page.Lon[i]);
            if (x - cx > CanopyHeight.WorldPixels / 2) x -= CanopyHeight.WorldPixels;
            else if (cx - x > CanopyHeight.WorldPixels / 2) x += CanopyHeight.WorldPixels;
            gx[i] = x;
            gy[i] = Math.Abs(page.Lat[i]) > CanopyHeight.MaxLatitude ? double.NaN : y;
        }
        var (i0, f) = PageMapping.SampleIndex(SubSamples);
        int n = PageLayout.PageSize * SubSamples;

        // Pass 1: which tiles the samples fall in, and their pixel bounds.
        var tiles = new Dictionary<int, TileData>();
        for (int sy = 0; sy < n; sy++)
            for (int sx = 0; sx < n; sx++)
            {
                if (!Sample(gx, gy, i0, f, sx, sy, out double x, out double y)) continue;
                int tx = Wrap((int)Math.Floor(x / CanopyHeight.TilePixels)), ty = (int)Math.Floor(y / CanopyHeight.TilePixels);
                if (!Index.Contains(tx, ty)) continue;
                int id = ty * CanopyHeight.TilesPerEdge + tx;
                if (!tiles.TryGetValue(id, out var t)) tiles[id] = t = new TileData { Tx = tx, Ty = ty };
                double gxw = x - Math.Floor(x / CanopyHeight.WorldPixels) * CanopyHeight.WorldPixels;
                t.MinCol = Math.Min(t.MinCol, gxw); t.MaxCol = Math.Max(t.MaxCol, gxw);
                t.MinRow = Math.Min(t.MinRow, y); t.MaxRow = Math.Max(t.MaxRow, y);
            }

        // Pass 2: read each tile's window (canopy and cloud mask), concurrently.
        // No canopy tile at all is open sea: nothing to ask the land cover.
        var ground = tiles.Count == 0 ? Task.FromResult(new byte[PageLayout.PageSize * PageLayout.PageSize])
            : CanopyGround.OfPageAsync(page, _ground, u => OpenAsync(u, open, files), ct);
        await Task.WhenAll(tiles.Values.Select(t => ReadTileAsync(t, open, files, ct)).Append(ground));
        byte[] kinds = await ground;

        // Pass 3: per texel, the samples' green and tall fractions.
        var rgba = new byte[PageLayout.PageBytes];
        bool any = false;
        const float per = 1f / (SubSamples * SubSamples);
        for (int ty = 0; ty < PageLayout.PageSize; ty++)
            for (int tx = 0; tx < PageLayout.PageSize; tx++)
            {
                float green = 0, tall = 0;
                int valid = 0;
                for (int j = 0; j < SubSamples; j++)
                    for (int i = 0; i < SubSamples; i++)
                    {
                        if (!Sample(gx, gy, i0, f, tx * SubSamples + i, ty * SubSamples + j, out double x, out double y)) continue;
                        int ctx = Wrap((int)Math.Floor(x / CanopyHeight.TilePixels)), cty = (int)Math.Floor(y / CanopyHeight.TilePixels);
                        if (!Index.Contains(ctx, cty))
                        {
                            valid++; // no tile: sea (or beyond the map's land), bare
                            continue;
                        }
                        var t = tiles[cty * CanopyHeight.TilesPerEdge + ctx];
                        if (t.Chm == null) continue;
                        double gxw = x - Math.Floor(x / CanopyHeight.WorldPixels) * CanopyHeight.WorldPixels;
                        int col = (int)Math.Floor(t.A * gxw + t.B) - t.X0, row = (int)Math.Floor(t.C * y + t.D) - t.Y0;
                        if ((uint)col >= (uint)t.W || (uint)row >= (uint)t.H) continue;
                        int o = row * t.W + col;
                        if (t.Mask != null && t.Mask[o] == CanopyHeight.Cloud) continue;
                        float h = t.Chm[o];
                        green += Ramp(h, GreenLoM, GreenHiM);
                        tall += Ramp(h, TallLoM, TallHiM);
                        valid++;
                    }
                int p = (ty * PageLayout.PageSize + tx) * 4;
                if (valid > 0)
                {
                    float r = (GreenWeight * green + TallWeight * tall) / valid;
                    rgba[p] = Quantise(r);
                    rgba[p + 1] = (byte)((int)MathF.Round(valid * per * 63f) << 2 | kinds[p / 4]);
                    any = true;
                }
                rgba[p + 3] = 255;
            }
        return any ? rgba : null;
    }

    private static bool Sample(double[] gx, double[] gy, int[] i0, double[] f, int sx, int sy, out double x, out double y)
    {
        int ix = i0[sx], iy = i0[sy];
        y = RasterMapping.Interpolate(gy, iy, f[sy], ix, f[sx]);
        x = RasterMapping.Interpolate(gx, iy, f[sy], ix, f[sx]);
        return !double.IsNaN(y) && y >= 0 && y < CanopyHeight.WorldPixels;
    }

    private static int Wrap(int tx) => ((tx % CanopyHeight.TilesPerEdge) + CanopyHeight.TilesPerEdge) % CanopyHeight.TilesPerEdge;

    private async Task ReadTileAsync(TileData t, Func<string, IRangeSource> open, ConcurrentDictionary<string, Lazy<Task<CogFile?>>> files,
        CancellationToken ct)
    {
        var (chmUrl, maskUrl) = _urls(t.Tx, t.Ty);
        var chm = await OpenAsync(chmUrl, open, files).WaitAsync(ct);
        if (chm == null) return;
        var lv = chm.FullResolution;
        // Global pixel -> file pixel through the file's own georeferencing (a full tile is an offset; a test crop is too).
        double m = 2 * CanopyHeight.HalfExtent / CanopyHeight.WorldPixels;
        if (lv.Transform is { IsNorthUp: true } tr && tr.A != 0 && tr.E != 0)
        {
            t.A = m / tr.A; t.B = (-CanopyHeight.HalfExtent - tr.C) / tr.A;
            t.C = -m / tr.E; t.D = (CanopyHeight.HalfExtent - tr.F) / tr.E;
        }
        else if (lv.Width == CanopyHeight.TilePixels && lv.Height == CanopyHeight.TilePixels)
        {
            t.A = 1; t.B = -(double)t.Tx * CanopyHeight.TilePixels;
            t.C = 1; t.D = -(double)t.Ty * CanopyHeight.TilePixels;
        }
        else
        {
            throw new InvalidDataException($"{chmUrl}: no north-up georeferencing and not a {CanopyHeight.TilePixels} px tile");
        }
        int c0 = (int)Math.Floor(t.A * t.MinCol + t.B), c1 = (int)Math.Floor(t.A * t.MaxCol + t.B) + 1;
        int r0 = (int)Math.Floor(t.C * t.MinRow + t.D), r1 = (int)Math.Floor(t.C * t.MaxRow + t.D) + 1;
        c0 = Math.Max(c0, 0); r0 = Math.Max(r0, 0);
        c1 = Math.Min(c1, lv.Width); r1 = Math.Min(r1, lv.Height);
        if (c0 >= c1 || r0 >= r1) return; // the page's samples miss this file (a test crop): not covered
        if (c1 - c0 > MaxWindow || r1 - r0 > MaxWindow)
            throw new InvalidDataException($"{chmUrl}: page window {c1 - c0} x {r1 - r0} px is larger than {MaxWindow}");
        t.X0 = c0; t.Y0 = r0; t.W = c1 - c0; t.H = r1 - r0;
        var chmTask = CanopyHeight.ReadStripWindowAsync(chm, c0, r0, t.W, t.H, ct);
        Task<byte[]>? maskTask = null;
        if (maskUrl != null && await OpenAsync(maskUrl, open, files).WaitAsync(ct) is { } mask)
        {
            if (mask.FullResolution.Width == lv.Width && mask.FullResolution.Height == lv.Height)
                maskTask = CanopyHeight.ReadStripWindowAsync(mask, c0, r0, t.W, t.H, ct);
        }
        t.Chm = await chmTask;
        if (maskTask != null) t.Mask = await maskTask;
    }

    /// <summary>Opens a file once per bake context; a missing file (permanent) is null, a transient failure is forgotten and rethrown.</summary>
    private static Task<CogFile?> OpenAsync(string url, Func<string, IRangeSource> open, ConcurrentDictionary<string, Lazy<Task<CogFile?>>> files)
    {
        var lazy = files.GetOrAdd(url, u => new Lazy<Task<CogFile?>>(() => OpenOnceAsync(u, open)));
        var task = lazy.Value;
        // A failed open is forgotten (this caller still sees it): the next bake opens the file again.
        if (task.IsFaulted || task.IsCanceled) files.TryRemove(new KeyValuePair<string, Lazy<Task<CogFile?>>>(url, lazy));
        else _ = task.ContinueWith(t => files.TryRemove(new KeyValuePair<string, Lazy<Task<CogFile?>>>(url, lazy)),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    private static async Task<CogFile?> OpenOnceAsync(string url, Func<string, IRangeSource> open)
    {
        try
        {
            return await CogFile.OpenAsync(open(url));
        }
        catch (SourceUnavailableException e) when (e.Permanent)
        {
            return null;
        }
    }

    public static float Ramp(float h, float lo, float hi) => Math.Clamp((h - lo) / (hi - lo), 0f, 1f);

    private static byte Quantise(float x) => (byte)Math.Round(Math.Clamp(x, 0f, 1f) * 255f);
}
