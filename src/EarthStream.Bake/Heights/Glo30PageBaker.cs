using System.Collections.Concurrent;
using EarthStream.Bake.Baking;
using EarthStream.Bake.Tiff;
using EarthStream.Core;
using EarthStream.Core.Heights;

namespace EarthStream.Bake.Heights;

/// <summary>
/// One height page from Copernicus DEM GLO-30 (design 10 §1 "Elevation", build section 10.8), in the h22c10 texel code
/// of the hand-baked height layers (format.md §3c).
/// <para>
/// <b>Source.</b> 1 x 1 degree COGs named by their south-west corner, EPSG:4326, float32 metres above EGM2008 (KSA's
/// 0 m is the sea, so no datum offset), DEFLATE with the floating-point predictor, 1024 px blocks, overviews /2 /4 /8,
/// PixelIsPoint (pixel centres on whole arcseconds; the reader applies GDAL's half-pixel shift). Longitude spacing
/// widens towards the poles (1" below 50°, then 1.5", 2", 3", 5", 10"), so each tile's grid is read from the file.
/// Tiles that are all sea do not exist (404): no data there. The sea itself is exactly 0.0 in the tiles that do exist.
/// GLO-30 is a surface model (DSM): forest canopy and buildings are in the heights. No correction is made.
/// </para>
/// <para>
/// <b>Sampling.</b> Per tile, the page-to-pixel mapping is the control grid of <see cref="PageMapping"/>, the level and
/// sub-sample count are <see cref="Resampler.Plan"/>'s on-demand rule (the coarsest overview whose pixel is at most the
/// texel, 1-4 sub-samples per axis), but always with bilinear taps (a cubic would overshoot at the coast). Each pixel
/// carries three premultiplied channels: height x land, land, data (data = the pixel exists and is a finite height;
/// land = data and not exactly 0). The tiles' results are summed, so the seam between two tiles is continuous.
/// </para>
/// <para>
/// <b>Texel.</b> d = data fraction, λ = land / data. λ ≥ 0.5: land, height = (height x land) / land, at least
/// <see cref="LandMinM"/>. Else water at <see cref="WaterMaxM"/> (just under the sea, as the Starbase layer's sea band;
/// no depth is invented, the stock sea bed shows where the coverage fades). Coverage = d x the coverage factor (the
/// water rule by default: land and near-shore water 1, open sea fading to 0 within 3 km), so an absent tile, or open
/// sea, leaves the stock ground. Land below sea level (the Caspian, the Dead Sea, polders) is lifted to
/// <see cref="LandMinM"/>: the ocean mask must not flood it.
/// </para>
/// </summary>
public sealed class Glo30PageBaker
{
    public const string UrlRoot = "https://copernicus-dem-30m.s3.amazonaws.com/";

    /// <summary>The carve band of the Starbase height layer (config/heights_starbase.toml): water at or below, land at or above.</summary>
    public const float WaterMaxM = -0.3f, LandMinM = 0.15f;

    /// <summary>Sub-samples per texel axis at most.</summary>
    public const int MaxSub = 4;

    /// <summary>More tiles than this under one page (coarse pages round a pole): no data, the stock ground stays.</summary>
    public const int MaxTilesPerPage = 256;

    /// <summary>Heights below this are not heights (a nodata fill some DEMs use).</summary>
    public const float MinValidM = -1000f;

    private readonly Func<string, IRangeSource> _open;
    private readonly ConcurrentDictionary<string, Lazy<Task<CogFile?>>> _files = new();

    /// <param name="open">URL to a range source; a missing file throws a permanent <see cref="SourceUnavailableException"/>.</param>
    public Glo30PageBaker(Func<string, IRangeSource> open) => _open = open;

    /// <summary>Tile name for the tile whose south-west corner is (lat, lon), e.g. Copernicus_DSM_COG_10_N25_00_W098_00_DEM.</summary>
    public static string TileName(int lat, int lon)
    {
        lon = ((lon + 180) % 360 + 360) % 360 - 180;
        string ns = lat >= 0 ? "N" : "S", ew = lon >= 0 ? "E" : "W";
        return $"Copernicus_DSM_COG_10_{ns}{Math.Abs(lat):00}_00_{ew}{Math.Abs(lon):000}_00_DEM";
    }

    public static string TileUrl(int lat, int lon)
    {
        string name = TileName(lat, lon);
        return $"{UrlRoot}{name}/{name}.tif";
    }

    /// <summary>The south-west corners of the tiles under a page (gutter included), longitudes unwrapped round the page.</summary>
    public static List<(int Lat, int Lon)> TilesFor(PageKey key)
    {
        var box = PageFootprint.LatLonBounds(key);
        int lat0 = (int)Math.Floor(Math.Max(box.LatMin, -90.0)), lat1 = (int)Math.Floor(Math.Min(box.LatMax, 89.999999));
        int lon0 = (int)Math.Floor(box.LonMin), lon1 = (int)Math.Floor(box.LonMax);
        if (lon1 - lon0 >= 360) { lon0 = -180; lon1 = 179; }
        var list = new List<(int, int)>();
        for (int la = lat0; la <= lat1; la++)
            for (int lo = lon0; lo <= lon1; lo++)
                list.Add((la, lo));
        return list;
    }

    /// <summary>
    /// The summed accumulators of the page, 256 x 256 x 3 floats (height x land, land, data), or null when no tile
    /// under the page exists. Throws <see cref="SourceUnavailableException"/> (transient) when a tile cannot be read now.
    /// </summary>
    public async Task<float[]?> AccumulateAsync(PageKey key, CancellationToken ct)
    {
        var tiles = TilesFor(key);
        if (tiles.Count > MaxTilesPerPage) return null;
        var page = PageMapping.ForPage(key);
        var results = await Task.WhenAll(tiles.Select(t => TileAsync(page, t.Lat, t.Lon, ct)));
        float[]? acc = null;
        foreach (var r in results)
        {
            if (r == null) continue;
            if (acc == null) { acc = r; continue; }
            for (int i = 0; i < acc.Length; i++) acc[i] += r[i];
        }
        return acc;
    }

    private Task<CogFile?> OpenAsync(string url, CancellationToken ct) =>
        _files.GetOrAdd(url, u => new Lazy<Task<CogFile?>>(async () =>
        {
            try
            {
                return await CogFile.OpenAsync(_open(u), CancellationToken.None);
            }
            catch (SourceUnavailableException e) when (e.Permanent)
            {
                return null; // all sea: the tile does not exist
            }
        })).Value.WaitAsync(ct);

    private async Task<float[]?> TileAsync(PageMapping page, int lat, int lon, CancellationToken ct)
    {
        string url = TileUrl(lat, lon);
        CogFile? cog;
        try
        {
            cog = await OpenAsync(url, ct);
        }
        catch (SourceUnavailableException)
        {
            _files.TryRemove(url, out _); // transient: ask again next time
            throw;
        }
        if (cog == null) return null;
        var full = cog.FullResolution;
        if (full.SampleType != SampleType.Float32 || full.SamplesPerPixel != 1 || full.Transform is not { } transform)
            throw new InvalidDataException($"{url}: expected one float32 band with a geotransform");

        var mapping = MapToTile(page, transform, lon);
        var levels = cog.Levels.Select(l => (l.Width, l.Height)).ToList();
        if (Resampler.Plan(mapping, MaxSub, full.Width, full.Height, levels) is not { } plan) return null;
        var lv = cog.Levels[plan.Level];
        // The plan's window is the whole page in this tile's pixels: far north a coarse page spans dozens of tiles, and all but this one's part is empty.
        var read = plan with
        {
            ColLo = Math.Max(plan.ColLo, 0), ColHi = Math.Min(plan.ColHi, lv.Width),
            RowLo = Math.Max(plan.RowLo, 0), RowHi = Math.Min(plan.RowHi, lv.Height),
        };
        if (read.WindowWidth <= 0 || read.WindowHeight <= 0) return null;
        if ((long)read.WindowWidth * read.WindowHeight > PageBaker.MaxWindowPixels)
            throw new InvalidOperationException($"{url}: window {read.WindowWidth} x {read.WindowHeight} at level {plan.Level} for {page.Key}");
        using var scratch = new Scratch();
        var raw = await cog.ReadWindowAsync(plan.Level, read.ColLo, read.RowLo, read.WindowWidth, read.WindowHeight, ct, scratch);
        var window = Channels(raw, read, scratch);
        if (window == null) return null;
        return Reproject(mapping, plan, read, window, (double)lv.Width / full.Width, (double)lv.Height / full.Height);
    }

    /// <summary>Control grid to the tile's mip-0 pixels; longitude unwrapped round the tile's centre.</summary>
    internal static RasterMapping MapToTile(PageMapping page, RasterTransform t, int tileLon)
    {
        int n = page.Lat.Length;
        var col = new double[n];
        var row = new double[n];
        double centre = tileLon + 0.5;
        for (int i = 0; i < n; i++)
        {
            double lon = PageFootprint.Wrap180(page.Lon[i] - centre) + centre;
            var (c, r) = t.CrsToPixel(lon, page.Lat[i]);
            col[i] = c;
            row[i] = r;
        }
        return new RasterMapping(col, row);
    }

    /// <summary>(height x land, land, data) per window pixel; null when the window has no data pixel.</summary>
    private static float[]? Channels(RasterBuffer raw, BakePlan read, Scratch scratch)
    {
        var v = raw.As<float>();
        var outp = scratch.Floats(v.Length * 3);
        bool any = false;
        for (int y = 0; y < read.WindowHeight; y++)
        {
            for (int x = 0; x < read.WindowWidth; x++)
            {
                int i = y * read.WindowWidth + x;
                float h = v[i];
                if (!float.IsFinite(h) || h < MinValidM) continue;
                any = true;
                outp[i * 3 + 2] = 1f;
                if (h != 0f)
                {
                    outp[i * 3] = h;
                    outp[i * 3 + 1] = 1f;
                }
            }
        }
        return any ? outp : null;
    }

    /// <summary>S x S bilinear sub-samples per texel of the three channels, averaged (single precision, as numpy).</summary>
    internal static float[] Reproject(RasterMapping m, BakePlan plan, float[] window, double sx, double sy) => Reproject(m, plan, plan, window, sx, sy);

    /// <summary>
    /// The same from a window that holds only the <paramref name="read"/> part of the plan's; the rest is no data (the neighbouring
    /// tiles add their own). Positions are still counted from the plan's corner, so the rounding, and every byte, is the same.
    /// </summary>
    internal static float[] Reproject(RasterMapping m, BakePlan plan, BakePlan read, float[] window, double sx, double sy)
    {
        const int size = PageLayout.PageSize;
        int sub = plan.Sub, ww = read.WindowWidth, wh = read.WindowHeight, left = read.ColLo - plan.ColLo, top = read.RowLo - plan.RowLo;
        var (i0, f) = PageMapping.SampleIndex(sub);
        var outp = new float[size * size * 3];
        Span<float> acc = stackalloc float[3];
        float count = sub * sub;
        for (int ty = 0; ty < size; ty++)
        {
            for (int tx = 0; tx < size; tx++)
            {
                acc.Clear();
                for (int sy2 = 0; sy2 < sub; sy2++)
                {
                    int py = ty * sub + sy2;
                    for (int sx2 = 0; sx2 < sub; sx2++)
                    {
                        int px = tx * sub + sx2;
                        double col = RasterMapping.Interpolate(m.Col, i0[py], f[py], i0[px], f[px]);
                        double row = RasterMapping.Interpolate(m.Row, i0[py], f[py], i0[px], f[px]);
                        Bilinear(window, ww, wh, left, top, col * sx - plan.ColLo - 0.5, row * sy - plan.RowLo - 0.5, acc);
                    }
                }
                int o = (ty * size + tx) * 3;
                for (int c = 0; c < 3; c++) outp[o + c] = sub > 1 ? acc[c] / count : acc[c];
            }
        }
        return outp;
    }

    private static void Bilinear(float[] img, int ww, int wh, int left, int top, double x, double y, Span<float> acc)
    {
        double x0d = Math.Floor(x), y0d = Math.Floor(y);
        int x0 = (int)x0d - left, y0 = (int)y0d - top;
        float fx = (float)(x - x0d), fy = (float)(y - y0d);
        float gx = 1 - fx, gy = 1 - fy;
        for (int c = 0; c < 3; c++)
        {
            float a = Tap(img, ww, wh, x0, y0, c) * gx + Tap(img, ww, wh, x0 + 1, y0, c) * fx;
            float b = Tap(img, ww, wh, x0, y0 + 1, c) * gx + Tap(img, ww, wh, x0 + 1, y0 + 1, c) * fx;
            acc[c] += a * gy + b * fy;
        }
    }

    private static float Tap(float[] img, int ww, int wh, int x, int y, int c) =>
        (uint)x < (uint)ww && (uint)y < (uint)wh ? img[(y * ww + x) * 3 + c] : 0f;   // outside the window: no data

    /// <summary>
    /// The h22c10 page (256 x 256 x 4 bytes) from the accumulators and a per-texel coverage factor (null = 1); null when
    /// no texel has coverage.
    /// </summary>
    /// <param name="bed">
    /// The stock map's height per texel, or null. Water then keeps its coverage over shallow stock ground however far out, and
    /// goes from the flat <see cref="WaterMaxM"/> by the shore down to the stock depth as the factor falls.
    /// </param>
    public static byte[]? Encode(float[] acc, float[]? factor, float[]? bed = null)
    {
        const int n = PageLayout.PageSize * PageLayout.PageSize;
        if (acc.Length != n * 3) throw new ArgumentException("accumulators must be 256 x 256 x 3", nameof(acc));
        var rgba = new byte[n * 4];
        bool any = false;
        for (int t = 0; t < n; t++)
        {
            float hl = acc[t * 3], l = acc[t * 3 + 1], d = acc[t * 3 + 2];
            double c = 0, h = 0;
            if (d > 1e-6f)
            {
                bool land = l / d >= 0.5f;
                h = land ? Math.Max(hl / l, LandMinM) : WaterMaxM;
                double near = factor?[t] ?? 1f;
                if (bed != null && !land)
                {
                    h += Math.Min(0, bed[t] - WaterMaxM) * (1 - near);
                    near = Math.Max(near, 1 - GroundFields.Smoothstep(Glo30Layer.BumpDepthM, Glo30Layer.DeepM, -bed[t]));
                }
                c = Math.Clamp(d, 0f, 1f) * near;
            }
            uint code = HeightCodec.Encode(h, c);
            HeightCodec.Write(rgba.AsSpan(t * 4, 4), code);
            any |= HeightCodec.CoverageCode(code) != 0;
        }
        return any ? rgba : null;
    }
}
