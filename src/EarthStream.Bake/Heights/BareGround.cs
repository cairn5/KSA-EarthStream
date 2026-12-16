using System.Collections.Concurrent;
using EarthStream.Bake.Baking;
using EarthStream.Bake.Layers;
using EarthStream.Bake.Tiff;
using EarthStream.Core;

namespace EarthStream.Bake.Heights;

/// <summary>
/// The ground without trees and houses: GEDTM30 v1.2 (OpenGeoHub, CC BY 4.0), a 30 m model of the bare earth from 65 S to
/// 85 N in one file. GLO-30 is what the radar saw, treetops and roofs included, and trees of ours would stand on those.
/// </summary>
/// <remarks>
/// The model does not see through the middle of a large city (downtown Houston still reaches 64 m, over ground at 15).
/// One rule for every city (<see cref="Flatten"/>): where the land map says built-up, bumps narrower than
/// <see cref="BumpM"/> are cut off, if the ground that leaves is gentle. Hills are wider than that, and steep towns stay.
/// One instance for as long as the layer lives: the file's index alone is 2 MB. Its blocks are 2048 x 2048 and 5 to 13 MB each, 60 km of ground at the finest level, so the decoded ones are kept.
/// </remarks>
public sealed class BareGround
{
    public const string Url = "https://s3.opengeohub.org/global/dtm/v1.2/gedtm_rf_m_30m_s_20060101_20151231_go_epsg.4326.3855_v1.2.tif";
    public const double SouthLimit = -65, NorthLimit = 85;

    /// <summary>Width of the widest bump taken for buildings, and the rise within that distance up to which ground is gentle; the model leaves at most
    /// <see cref="TallestM"/> of a city centre standing.</summary>
    public const double BumpM = 1500, GentleM = 20, SteepM = 45, TallestM = 80;

    /// <summary>At or below this the model says sea or a shore flooded at high tide: water, as GLO-30's zeros are.</summary>
    private const float WaterM = 0.05f;

    private const double PixelM = 30.9;
    private const int KeepBlocks = 6; // 16 MB each

    private readonly ConcurrentDictionary<(int Level, int X, int Y), Lazy<Task<RasterBuffer>>> _blocks = new();
    private readonly ConcurrentQueue<(int, int, int)> _order = new();
    private readonly SemaphoreSlim _decoding = new(2);

    private Lazy<Task<CogFile>>? _file;
    private readonly ConcurrentDictionary<string, Lazy<Task<CogFile?>>> _maps = new();

    private Task<CogFile> FileAsync(Func<string, IRangeSource> open)
    {
        lock (_maps)
        {
            if (_file is { Value: { IsFaulted: true } or { IsCanceled: true } }) _file = null; // no network then: once more
            return (_file ??= new Lazy<Task<CogFile>>(() => CogFile.OpenAsync(open(Url), CancellationToken.None))).Value;
        }
    }

    /// <summary>The page's accumulators as <see cref="Glo30PageBaker.AccumulateAsync"/>, or null when the model has nothing there.</summary>
    public async Task<float[]?> AccumulateAsync(PageKey key, Func<string, IRangeSource> open, CancellationToken ct)
    {
        var box = PageFootprint.LatLonBounds(key);
        if (box.LatMin >= NorthLimit || box.LatMax <= SouthLimit || box.LonMax - box.LonMin > 60) return null;
        var cog = await FileAsync(open).WaitAsync(ct);
        var full = cog.FullResolution;
        if (full.SampleType != SampleType.Float32 || full.SamplesPerPixel != 1 || full.Transform is not { } transform)
            throw new InvalidDataException($"{Url}: expected one float32 band with a geotransform");
        var page = PageMapping.ForPage(key);
        double centre = PageFootprint.Wrap180((box.LonMin + box.LonMax) / 2);
        int n = page.Lat.Length;
        double[] col = new double[n], row = new double[n];
        for (int i = 0; i < n; i++) (col[i], row[i]) = transform.CrsToPixel(PageFootprint.Wrap180(page.Lon[i] - centre) + centre, page.Lat[i]);
        var mapping = new RasterMapping(col, row);
        if (Resampler.Plan(mapping, Glo30PageBaker.MaxSub, full.Width, full.Height, cog.Levels.Select(l => (l.Width, l.Height)).ToList()) is not { } plan) return null;
        var lv = cog.Levels[plan.Level];
        double scale = (double)lv.Width / full.Width, pixelM = PixelM / scale;

        // A margin for the rule, so that a page and its neighbour see the same surroundings.
        int reach = (int)Math.Round(BumpM / 2 / pixelM), margin = reach > 0 ? 2 * reach + 4 : 0;
        int x0 = plan.ColLo - margin, y0 = plan.RowLo - margin, w = plan.WindowWidth + 2 * margin, h = plan.WindowHeight + 2 * margin;
        if ((long)w * h > PageBaker.MaxWindowPixels) throw new InvalidOperationException($"{Url}: window {w} x {h} at level {plan.Level} for {key}");
        var ground = new float[w * h];
        if (!await ReadAsync(cog, plan.Level, x0, y0, w, h, ground, ct)) return null;
        if (reach > 0)
        {
            double west = transform.PixelToCrs(0, 0).X, north = transform.PixelToCrs(0, 0).Y, step = (transform.PixelToCrs(1, 0).X - west) / scale;
            if (await BuiltUpAsync(north - y0 * step, west + x0 * step, step, w, h, open, ct) is { } built) Flatten(ground, built, w, h, reach);
        }

        using var scratch = new Scratch();
        var window = scratch.Floats(plan.WindowWidth * plan.WindowHeight * 3);
        for (int y = 0; y < plan.WindowHeight; y++)
            for (int x = 0; x < plan.WindowWidth; x++)
            {
                float v = ground[(y + margin) * w + x + margin];
                if (float.IsNaN(v)) continue;
                int o = (y * plan.WindowWidth + x) * 3;
                window[o + 2] = 1f;
                if (v <= WaterM) continue;
                window[o] = v;
                window[o + 1] = 1f;
            }
        return Glo30PageBaker.Reproject(mapping, plan, window, scale, (double)lv.Height / full.Height);
    }

    /// <summary>Heights of a window (NaN where there are none); false when it has none at all.</summary>
    private async Task<bool> ReadAsync(CogFile cog, int level, int x0, int y0, int w, int h, float[] ground, CancellationToken ct)
    {
        Array.Fill(ground, float.NaN);
        var lv = cog.Levels[level];
        int ix0 = Math.Max(x0, 0), iy0 = Math.Max(y0, 0), ix1 = Math.Min(x0 + w, lv.Width), iy1 = Math.Min(y0 + h, lv.Height);
        bool any = false;
        if (ix0 >= ix1 || iy0 >= iy1) return false;
        for (int ty = iy0 / lv.TileHeight; ty <= (iy1 - 1) / lv.TileHeight; ty++)
            for (int tx = ix0 / lv.TileWidth; tx <= (ix1 - 1) / lv.TileWidth; tx++)
            {
                var block = await BlockAsync(cog, level, tx, ty, ct);
                int bx = tx * lv.TileWidth, by = ty * lv.TileHeight;
                var v = block.As<float>();
                for (int y = Math.Max(iy0, by); y < Math.Min(iy1, by + lv.TileHeight); y++)
                    for (int x = Math.Max(ix0, bx); x < Math.Min(ix1, bx + lv.TileWidth); x++)
                    {
                        float g = v[(y - by) * lv.TileWidth + x - bx];
                        if (!(g > Glo30PageBaker.MinValidM && g < 9500)) continue; // the fill is 3.4e38
                        ground[(y - y0) * w + x - x0] = g;
                        any = true;
                    }
            }
        return any;
    }

    private async Task<RasterBuffer> BlockAsync(CogFile cog, int level, int x, int y, CancellationToken ct)
    {
        var key = (level, x, y);
        var lazy = _blocks.GetOrAdd(key, k => new Lazy<Task<RasterBuffer>>(() =>
        {
            _order.Enqueue(k);
            while (_order.Count > KeepBlocks && _order.TryDequeue(out var old)) _blocks.TryRemove(old, out _);
            return LoadAsync();
        }));
        var t = lazy.Value;
        if (t.IsFaulted || t.IsCanceled) _blocks.TryRemove(new KeyValuePair<(int, int, int), Lazy<Task<RasterBuffer>>>(key, lazy));
        return await t.WaitAsync(ct);

        async Task<RasterBuffer> LoadAsync()
        {
            await _decoding.WaitAsync();
            try
            {
                // One connection gives well under 1 MB/s, so the block comes in slices at once; the read below finds them cached.
                var lv = cog.Levels[level];
                var table = await lv.GetChunkTableAsync();
                long at = table.Offsets[y * lv.TilesAcross + x], size = table.ByteCounts[y * lv.TilesAcross + x];
                const int slice = 1 << 20;
                if (size > slice)
                    await Task.WhenAll(Enumerable.Range(0, (int)((size + slice - 1) / slice)).Select(i => cog.Source.ReadAsync(at + (long)i * slice, (int)Math.Min(slice, size - (long)i * slice)).AsTask()));
                return await cog.ReadTileAsync(level, x, y, CancellationToken.None);
            }
            finally { _decoding.Release(); }
        }
    }

    /// <summary>0..1 per cell of a lat/lon window: the share of built-up land within about 200 m; null when there is none.</summary>
    private async Task<float[]?> BuiltUpAsync(double north, double west, double step, int w, int h, Func<string, IRangeSource> open, CancellationToken ct)
    {
        var built = new float[w * h];
        bool any = false;
        int la0 = (int)Math.Floor((north - h * step) / 3) * 3, la1 = (int)Math.Floor(north / 3) * 3;
        int lo0 = (int)Math.Floor(west / 3) * 3, lo1 = (int)Math.Floor((west + w * step) / 3) * 3;
        for (int la = la0; la <= la1; la += 3)
            for (int lo = lo0; lo <= lo1; lo += 3)
            {
                string url = WaterRule.MapTileUrl(la, lo);
                var lazy = _maps.GetOrAdd(url, u => new Lazy<Task<CogFile?>>(async () =>
                {
                    try { return await CogFile.OpenAsync(open(u)); }
                    catch (SourceUnavailableException e) when (e.Permanent) { return null; }
                }));
                if (lazy.Value.IsFaulted) _maps.TryRemove(url, out _);
                if (await lazy.Value.WaitAsync(ct) is not { } map) continue;
                int level = 0;
                while (level + 1 < map.Levels.Count && map.Levels[level + 1].Width >= 3 / step) level++;
                var lv = map.Levels[level];
                double per = lv.Width / 3.0;
                int X(double lon) => (int)Math.Floor((lon - lo) * per);
                int Y(double lat) => (int)Math.Floor((la + 3 - lat) * per);
                int mx0 = Math.Clamp(X(west), 0, lv.Width - 1), mx1 = Math.Clamp(X(west + w * step), 0, lv.Width - 1);
                int my0 = Math.Clamp(Y(north), 0, lv.Height - 1), my1 = Math.Clamp(Y(north - h * step), 0, lv.Height - 1);
                using var scratch = new Scratch();
                var buf = await map.ReadWindowAsync(level, mx0, my0, mx1 - mx0 + 1, my1 - my0 + 1, ct, scratch);
                for (int y = 0; y < h; y++)
                {
                    int my = Y(north - (y + 0.5) * step);
                    if (my < my0 || my > my1) continue;
                    for (int x = 0; x < w; x++)
                    {
                        int mx = X(west + (x + 0.5) * step);
                        if (mx < mx0 || mx > mx1 || buf.Data[(my - my0) * (mx1 - mx0 + 1) + mx - mx0] != 50) continue;
                        built[y * w + x] = 1;
                        any = true;
                    }
                }
            }
        if (!any) return null;
        double sigma = 200 / (step * GroundFields.MetresPerDegree);
        return sigma < 0.5 ? built : GroundFields.Gaussian(built, w, h, sigma, (int)Math.Ceiling(2 * sigma));
    }

    /// <summary>
    /// Cuts bumps narrower than 2 <paramref name="reach"/> + 1 cells off built-up ground: the lowest height within reach, then
    /// the highest of those within reach (an opening: flat and evenly sloping ground comes back as it was), smoothed. Only as
    /// far as the ground this leaves is gentle.
    /// </summary>
    internal static void Flatten(float[] ground, float[] built, int w, int h, int reach)
    {
        var low = new float[ground.Length];
        for (int i = 0; i < low.Length; i++) low[i] = ground[i] > WaterM ? ground[i] : float.PositiveInfinity; // a quay is not cut down to the sea beside it
        low = Window(Window(low, w, h, reach, true, false), w, h, reach, false, false);
        var opened = new float[low.Length];
        for (int i = 0; i < low.Length; i++) opened[i] = float.IsPositiveInfinity(low[i]) ? float.NegativeInfinity : low[i];
        opened = Window(Window(opened, w, h, reach, true, true), w, h, reach, false, true);
        for (int i = 0; i < low.Length; i++)
        {
            float g = ground[i], o = opened[i];
            if (!(g > WaterM) || !float.IsFinite(o) || !float.IsFinite(low[i]) || o >= g) continue;
            double share = GroundFields.Smoothstep(0.15, 0.5, built[i]) * (1 - GroundFields.Smoothstep(GentleM, SteepM, o - low[i]))
                * (1 - GroundFields.Smoothstep(TallestM, 1.5 * TallestM, g - o)); // more than that is a hill, whatever stands on it
            ground[i] = (float)(g + (o - g) * share);
        }
    }

    /// <summary>The lowest (or highest) value within <paramref name="reach"/> cells along one axis.</summary>
    private static float[] Window(float[] a, int w, int h, int reach, bool alongX, bool highest)
    {
        var outp = new float[a.Length];
        int lines = alongX ? h : w, n = alongX ? w : h, stride = alongX ? 1 : w;
        var queue = new int[n]; // positions whose values rise (or fall) from head to tail
        for (int l = 0; l < lines; l++)
        {
            int first = alongX ? l * w : l, head = 0, tail = 0;
            for (int i = 0; i < n + reach; i++)
            {
                if (i < n)
                {
                    float v = a[first + i * stride];
                    while (tail > head && (highest ? a[first + queue[tail - 1] * stride] <= v : a[first + queue[tail - 1] * stride] >= v)) tail--;
                    queue[tail++] = i;
                }
                int at = i - reach;
                if (at < 0) continue;
                while (queue[head] < at - reach) head++;
                outp[first + at * stride] = a[first + queue[head] * stride];
            }
        }
        return outp;
    }
}
