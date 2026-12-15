using System.Collections.Concurrent;
using EarthStream.Bake.Geo;
using EarthStream.Bake.Tiff;
using EarthStream.Core;
using EarthStream.Core.Packs;

namespace EarthStream.Bake.Baking;

/// <summary>What happened to one raster during a page bake.</summary>
/// <param name="Name">The raster's <see cref="RasterRequest.Name"/>.</param>
/// <param name="Missing">A file does not exist (404, or no fixture): no data there.</param>
/// <param name="Plan">How it was sampled; null when missing or when the page misses it.</param>
/// <param name="HadData">The window held at least one valid pixel.</param>
public sealed record RasterBakeInfo(string Name, bool Missing, BakePlan? Plan, bool HadData);

/// <summary>One raster of a page, resampled on its own.</summary>
/// <param name="Request">The raster.</param>
/// <param name="Image">Premultiplied linear RGBA, 256 x 256 x 4; null when missing or without data on the page.</param>
/// <param name="Info">Missing, plan, data.</param>
/// <param name="Mapping">The page's control grid in the raster's mip-0 pixels; null when the file is missing.</param>
/// <param name="Width">Mip-0 width of the raster (0 when missing).</param>
/// <param name="Height">Mip-0 height of the raster (0 when missing).</param>
public sealed record RasterResample(RasterRequest Request, float[]? Image, RasterBakeInfo Info, RasterMapping? Mapping, int Width, int Height);

/// <summary>The result of baking one page.</summary>
/// <param name="Key">The page.</param>
/// <param name="Source">The source's catalogue name.</param>
/// <param name="Rgba">256 x 256 RGBA8, row 0 = smallest v, sRGB colour and straight linear alpha; null when the page has no data.</param>
/// <param name="Blob">The <c>rgba8-deflate</c> pack blob (or the 4-byte constant blob); null when the page has no data.</param>
/// <param name="IsConstant">True when every texel is the same and <see cref="Blob"/> is a constant blob (pack flag bit 0).</param>
/// <param name="Rasters">Per raster: missing, plan, data.</param>
public sealed record PageBakeResult(PageKey Key, string Source, byte[]? Rgba, byte[]? Blob, bool IsConstant, IReadOnlyList<RasterBakeInfo> Rasters)
{
    public bool HasData => Rgba != null;
}

/// <summary>
/// Bakes one cube-face page from COG sources (design 10 §4, section 10.4): footprint, rasters, windows read by range,
/// resample in premultiplied linear RGBA (<see cref="Resampler"/>), coverage-weighted mosaic of the rasters, tone, sRGB,
/// straight alpha, colour bled into transparent texels, pack blob. The Python twin is <c>tools/baker/esbaker/twin.py</c>.
/// <para>Not here (later sections): open-sea water cut, footprint feather, ladder colour matching (10.7b), page cache (10.5).</para>
/// <para>Thread-safe: several pages may bake at once. Opened files (their IFDs) are kept for the baker's lifetime.</para>
/// </summary>
public sealed class PageBaker : IDisposable
{
    /// <summary>engine.ALPHA_EPS: a page whose coverage never reaches half an 8-bit step is empty.</summary>
    public const float AlphaEpsilon = 0.5f / 255f;

    /// <summary>Largest window read for one raster, in level pixels; larger means a planning bug, not a page.</summary>
    public const long MaxWindowPixels = 2048L * 2048L;

    private readonly Func<string, IRangeSource> _open;
    private readonly ConcurrentDictionary<string, Lazy<Task<CogFile?>>> _files = new();
    private readonly ConcurrentBag<IDisposable> _owned = [];

    /// <param name="open">
    /// URL or path to a range source: <see cref="Net.RangeFetcher.Open"/> for the network, a local file, or a test map.
    /// A file that does not exist must surface as a permanent <see cref="SourceUnavailableException"/> (from this
    /// function or from the first read): that raster is then no data. Sources that are IDisposable are disposed with the baker.
    /// </param>
    public PageBaker(Func<string, IRangeSource> open) => _open = open;

    public void Dispose()
    {
        while (_owned.TryTake(out var d)) d.Dispose();
    }

    /// <summary>Bakes <paramref name="key"/> from <paramref name="source"/>. A transient network failure throws (the caller retries later).</summary>
    public async Task<PageBakeResult> BakeAsync(PageKey key, IImagerySource source, CancellationToken ct = default)
    {
        var (acc, infos) = await ResampleAsync(key, source, ct).ConfigureAwait(false);
        if (acc == null) return new PageBakeResult(key, source.Info.Name, null, null, false, infos);
        var rgba = Encode(acc, source.Info.Tone);
        if (rgba == null) return new PageBakeResult(key, source.Info.Name, null, null, false, infos);
        bool constant = IsUniform(rgba);
        byte[] blob = constant ? PackFormat.ConstantBlob(rgba[0], rgba[1], rgba[2], rgba[3]) : PackFormat.EncodeRgba(rgba, System.IO.Compression.CompressionLevel.Optimal);
        return new PageBakeResult(key, source.Info.Name, rgba, blob, constant, infos);
    }

    /// <summary>
    /// The coverage-weighted sum of every raster on the page: premultiplied linear RGBA, 256 x 256 x 4 floats (alpha may
    /// exceed 1 where rasters overlap), or null when no raster had data. <c>engine.composite</c> before the division.
    /// </summary>
    public async Task<(float[]? Sum, IReadOnlyList<RasterBakeInfo> Rasters)> ResampleAsync(PageKey key, IImagerySource source, CancellationToken ct = default)
    {
        var results = await ResampleEachAsync(key, source, ct).ConfigureAwait(false);
        float[]? acc = null;
        var infos = new List<RasterBakeInfo>(results.Count);
        foreach (var r in results)
        {
            infos.Add(r.Info);
            if (r.Image is not { } img) continue;
            acc ??= new float[img.Length];
            for (int i = 0; i < img.Length; i++) acc[i] += img[i];
        }
        return (acc, infos);
    }

    /// <summary>
    /// Every raster of the page on its own (the parts <see cref="ResampleAsync"/> sums), with the control-grid mapping
    /// into the raster's mip-0 pixels and the raster's size, for sources that weight their rasters per texel
    /// (Earth Index's overlapping tiles, section 10.9).
    /// </summary>
    public async Task<IReadOnlyList<RasterResample>> ResampleEachAsync(PageKey key, IImagerySource source, CancellationToken ct = default)
    {
        var requests = source.RastersFor(key);
        var page = PageMapping.ForPage(key);
        var tasks = requests.Select(r => ResampleRasterAsync(page, r, source.Info.MaxSub, ct)).ToList();
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>engine.render_page</c> without colour fits, alpha factors or sea fill: colour = sum / alpha, alpha = min(sum, 1);
    /// tone (reflectance sources) or none (sRGB sources); sRGB-encode; quantise; bleed colour into transparent texels.
    /// Null when no texel reaches an 8-bit alpha of 1.
    /// </summary>
    public static byte[]? Encode(float[] acc, ReflectanceTone? tone) => Encode(acc, tone, null);

    /// <summary>
    /// <see cref="Encode(float[], ReflectanceTone?)"/> with a per-texel alpha factor (water fade, feathers; 256 x 256, in
    /// [0, 1]) multiplied into the coverage before quantising. Null factor: the plain 10.4 encode, byte for byte.
    /// </summary>
    public static byte[]? Encode(float[] acc, ReflectanceTone? tone, float[]? alphaFactor)
    {
        var (rgb, alpha) = ToDisplay(acc, tone);
        if (alphaFactor != null)
        {
            if (alphaFactor.Length != alpha.Length) throw new ArgumentException("alpha factor is not 256 x 256", nameof(alphaFactor));
            for (int t = 0; t < alpha.Length; t++) alpha[t] *= alphaFactor[t];
        }
        return EncodeDisplay(rgb, alpha);
    }

    /// <summary>
    /// The photo over a plain water fill (review step2-gap-water): per texel the photo's coverage times
    /// <paramref name="photoFactor"/> is <c>S</c>, the fill takes <c>(1 - S) * fill</c> under it, and the page is their
    /// "over": alpha = S + (1 - S) fill, colour = (S photo + (1 - S) fill colour) / alpha. <paramref name="fillReflectance"/>
    /// is toned like the photo. A null <paramref name="acc"/> or <paramref name="photoFactor"/> is no photo (fill only;
    /// unlike the three-argument overload, where a null factor is 1); a null <paramref name="fill"/> is
    /// <see cref="Encode(float[], ReflectanceTone?, float[])"/> byte for byte. Null when nothing is left.
    /// </summary>
    public static byte[]? Encode(float[]? acc, ReflectanceTone? tone, float[]? photoFactor, float[]? fill, IReadOnlyList<float> fillReflectance)
    {
        if (fill == null) return acc == null ? null : Encode(acc, tone, photoFactor);
        const int n = PageLayout.PageSize * PageLayout.PageSize;
        if (fill.Length != n || (photoFactor != null && photoFactor.Length != n)) throw new ArgumentException("fields are not 256 x 256");
        var fc = new float[3];
        for (int c = 0; c < 3; c++) fc[c] = tone != null ? tone.Apply(fillReflectance[c], c) : fillReflectance[c];
        float[] rgb, alpha;
        if (acc != null) (rgb, alpha) = ToDisplay(acc, tone);
        else (rgb, alpha) = (new float[n * 3], new float[n]);
        for (int t = 0; t < n; t++)
        {
            float s = acc == null || photoFactor == null ? 0f : alpha[t] * photoFactor[t];
            float f = (1f - s) * fill[t];
            float a = s + f;
            alpha[t] = a;
            if (a <= 0f) continue;
            for (int c = 0; c < 3; c++) rgb[t * 3 + c] = (s * rgb[t * 3 + c] + f * fc[c]) / a;
        }
        return EncodeDisplay(rgb, alpha);
    }

    /// <summary>Premultiplied sum to straight display-linear colour (tone applied) and alpha = min(sum, 1).</summary>
    public static (float[] Rgb, float[] Alpha) ToDisplay(float[] acc, ReflectanceTone? tone)
    {
        const int n = PageLayout.PageSize * PageLayout.PageSize;
        if (acc.Length != n * 4) throw new ArgumentException("not a 256 x 256 x 4 page", nameof(acc));
        var rgb = new float[n * 3];
        var alpha = new float[n];
        for (int t = 0; t < n; t++)
        {
            float a = acc[t * 4 + 3];
            float d = MathF.Max(a, 1e-6f);
            for (int c = 0; c < 3; c++)
            {
                float v = acc[t * 4 + c] / d;
                if (tone != null) v = tone.Apply(v, c);
                rgb[t * 3 + c] = v;
            }
            alpha[t] = MathF.Min(a, 1f);
        }
        return (rgb, alpha);
    }

    /// <summary>
    /// Straight display-linear colour and alpha to the page: sRGB-encode, quantise, bleed colour into transparent
    /// texels. Null when no texel reaches an 8-bit alpha of 1.
    /// </summary>
    public static byte[]? EncodeDisplay(float[] rgb, float[] alpha)
    {
        const int n = PageLayout.PageSize * PageLayout.PageSize;
        if (rgb.Length != n * 3 || alpha.Length != n) throw new ArgumentException("not a 256 x 256 page");
        var enc = new float[n * 3];
        float amax = 0;
        for (int t = 0; t < n; t++)
        {
            for (int c = 0; c < 3; c++) enc[t * 3 + c] = ColourMath.LinearToSrgb(rgb[t * 3 + c]);
            amax = MathF.Max(amax, alpha[t]);
        }
        if (amax < AlphaEpsilon) return null;
        var valid = new bool[n];
        bool any = false;
        var outp = new byte[PageLayout.PageBytes];
        for (int t = 0; t < n; t++)
        {
            byte a8 = ColourMath.Quantise8(alpha[t]);
            outp[t * 4 + 3] = a8;
            valid[t] = a8 > 0;
            any |= valid[t];
        }
        if (!any) return null;
        FillTransparent(enc, valid, PageLayout.PageSize, PageLayout.PageSize);
        for (int t = 0; t < n; t++)
            for (int c = 0; c < 3; c++) outp[t * 4 + c] = ColourMath.Quantise8(enc[t * 3 + c]);
        return outp;
    }

    /// <summary>The pack blob of a page: constant when uniform, else rgba8-deflate.</summary>
    public static (byte[] Blob, bool Constant) Blob(byte[] rgba)
    {
        bool constant = IsUniform(rgba);
        return (constant ? PackFormat.ConstantBlob(rgba[0], rgba[1], rgba[2], rgba[3]) : PackFormat.EncodeRgba(rgba, System.IO.Compression.CompressionLevel.Optimal), constant);
    }

    /// <summary>
    /// <c>engine.fill_transparent</c>: grow valid colour into transparent texels, up to 24 rounds of a 3 x 3 mean of the
    /// texels filled so far; anything still empty gets the mean valid colour. So runtime bilinear filtering of
    /// straight-alpha pages does not pull a dark nodata colour into the edges.
    /// </summary>
    public static void FillTransparent(float[] rgb, bool[] valid, int width, int height, int iterations = 24)
    {
        int n = width * height;
        bool allValid = true, anyValid = false;
        for (int i = 0; i < n; i++) { allValid &= valid[i]; anyValid |= valid[i]; }
        if (allValid) return;
        if (!anyValid) { Array.Clear(rgb); return; }
        var orig = (float[])rgb.Clone();
        var filled = (bool[])valid.Clone();
        for (int i = 0; i < n; i++)
            if (!valid[i]) { rgb[i * 3] = 0; rgb[i * 3 + 1] = 0; rgb[i * 3 + 2] = 0; }
        var s = new float[n * 3];
        var cnt = new float[n];
        for (int it = 0; it < iterations; it++)
        {
            bool all = true;
            for (int i = 0; i < n; i++) all &= filled[i];
            if (all) break;
            // Box sums over the 3 x 3 neighbourhood (zero outside), dy-major then dx, as engine._box3.
            Array.Clear(s);
            Array.Clear(cnt);
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                    for (int y = 0; y < height; y++)
                    {
                        int yy = y + dy;
                        if ((uint)yy >= (uint)height) continue;
                        for (int x = 0; x < width; x++)
                        {
                            int xx = x + dx;
                            if ((uint)xx >= (uint)width) continue;
                            int src = yy * width + xx, dst = y * width + x;
                            if (!filled[src]) continue;
                            s[dst * 3] += rgb[src * 3];
                            s[dst * 3 + 1] += rgb[src * 3 + 1];
                            s[dst * 3 + 2] += rgb[src * 3 + 2];
                            cnt[dst] += 1f;
                        }
                    }
            var grow = new List<int>();
            for (int i = 0; i < n; i++)
                if (!filled[i] && cnt[i] > 0) grow.Add(i);
            foreach (int i in grow)
            {
                rgb[i * 3] = s[i * 3] / cnt[i];
                rgb[i * 3 + 1] = s[i * 3 + 1] / cnt[i];
                rgb[i * 3 + 2] = s[i * 3 + 2] / cnt[i];
                filled[i] = true;
            }
        }
        bool done = true;
        for (int i = 0; i < n; i++) done &= filled[i];
        if (done) return;
        double m0 = 0, m1 = 0, m2 = 0, w = 0;
        for (int i = 0; i < n; i++)
        {
            if (!valid[i]) continue;
            m0 += orig[i * 3]; m1 += orig[i * 3 + 1]; m2 += orig[i * 3 + 2]; w += 1;
        }
        for (int i = 0; i < n; i++)
        {
            if (filled[i]) continue;
            rgb[i * 3] = (float)(m0 / w); rgb[i * 3 + 1] = (float)(m1 / w); rgb[i * 3 + 2] = (float)(m2 / w);
        }
    }

    private static bool IsUniform(byte[] rgba)
    {
        uint first = BitConverter.ToUInt32(rgba, 0);
        var px = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(rgba.AsSpan());
        foreach (uint p in px)
            if (p != first) return false;
        return true;
    }

    // ---- one raster ----------------------------------------------------------------------------------------------

    private sealed record OpenRaster(RasterRequest Request, CogFile[] Files, Georef Georef, RasterTransform Transform);

    private async Task<RasterResample> ResampleRasterAsync(PageMapping page, RasterRequest req, int maxSub, CancellationToken ct)
    {
        var raster = await OpenRasterAsync(req, ct).ConfigureAwait(false);
        if (raster == null) return new RasterResample(req, null, new RasterBakeInfo(req.Name, true, null, false), null, 0, 0);

        var mapping = MapToRaster(page, raster);
        var full = raster.Files[0].FullResolution;
        var levels = raster.Files[0].Levels.Select(l => (l.Width, l.Height)).ToList();
        var plan = Resampler.Plan(mapping, maxSub, full.Width, full.Height, levels);
        if (plan is not { } p) return new RasterResample(req, null, new RasterBakeInfo(req.Name, false, null, false), mapping, full.Width, full.Height);
        if ((long)p.WindowWidth * p.WindowHeight > MaxWindowPixels)
            throw new InvalidOperationException($"{req.Name}: window {p.WindowWidth} x {p.WindowHeight} at level {p.Level} for {page.Key} is larger than {MaxWindowPixels} pixels");

        var (window, any) = await ReadWindowAsync(raster, p, ct).ConfigureAwait(false);
        if (!any) return new RasterResample(req, null, new RasterBakeInfo(req.Name, false, p, false), mapping, full.Width, full.Height);
        var lv = raster.Files[0].Levels[p.Level];
        var img = Resampler.Reproject(mapping, p, window, (double)lv.Width / full.Width, (double)lv.Height / full.Height);
        return new RasterResample(req, img, new RasterBakeInfo(req.Name, false, p, true), mapping, full.Width, full.Height);
    }

    /// <summary>Control grid to source mip-0 pixels: page lat/lon -> Georef (datum shift, projection) -> inverse affine.</summary>
    private static RasterMapping MapToRaster(PageMapping page, OpenRaster r)
    {
        int n = page.Lat.Length;
        var col = new double[n];
        var row = new double[n];
        double? lonCentre = null;
        if (r.Georef.Crs.IsGeographic)
        {
            // Unwrap longitude round the raster's centre, so a page across the antimeridian maps continuously.
            var full = r.Files[0].FullResolution;
            lonCentre = r.Transform.PixelToCrs(full.Width / 2.0, full.Height / 2.0).X;
        }
        for (int i = 0; i < n; i++)
        {
            double lon = page.Lon[i];
            if (lonCentre is { } lc) lon = PageFootprint.Wrap180(lon - lc) + lc;
            var (x, y) = r.Georef.ToSource(page.Lat[i], lon);
            var (c, rr) = r.Transform.CrsToPixel(x, y);
            col[i] = c;
            row[i] = rr;
        }
        return new RasterMapping(col, row);
    }

    private async Task<OpenRaster?> OpenRasterAsync(RasterRequest req, CancellationToken ct)
    {
        if (req.Bands.Count != 3) throw new ArgumentException($"{req.Name}: three channels expected");
        if (req.Files.Count != 1 && req.Files.Count != req.Bands.Count) throw new ArgumentException($"{req.Name}: one file, or one file per channel");
        if (req.AlphaBand != null && req.Files.Count != 1) throw new ArgumentException($"{req.Name}: an alpha band needs a single file");
        var files = await Task.WhenAll(req.Files.Select(f => OpenFileAsync(f, ct))).ConfigureAwait(false);
        if (files.Any(f => f == null)) return null;
        var cogs = files.Select(f => f!).ToArray();
        var first = cogs[0];
        foreach (var c in cogs.Skip(1))
        {
            if (c.Levels.Count != first.Levels.Count || c.Levels.Zip(first.Levels).Any(z => z.First.Width != z.Second.Width || z.First.Height != z.Second.Height))
                throw new InvalidDataException($"{req.Name}: band files do not share a grid ({c.Source.Id})");
        }
        for (int ch = 0; ch < 3; ch++)
        {
            var f = cogs[req.Files.Count == 1 ? 0 : ch];
            if (req.Bands[ch] < 0 || req.Bands[ch] >= f.FullResolution.SamplesPerPixel)
                throw new InvalidDataException($"{f.Source.Id}: band {req.Bands[ch]} of {f.FullResolution.SamplesPerPixel}");
            if (req.Encoding == SampleEncoding.Srgb8 && f.FullResolution.SampleType != SampleType.UInt8)
                throw new InvalidDataException($"{f.Source.Id}: sRGB8 source with {f.FullResolution.SampleType} samples");
        }
        if (req.AlphaBand is { } ab && (ab < 0 || ab >= first.FullResolution.SamplesPerPixel))
            throw new InvalidDataException($"{first.Source.Id}: alpha band {ab} of {first.FullResolution.SamplesPerPixel}");
        int epsg = req.Epsg ?? first.Epsg ?? throw new InvalidDataException($"{first.Source.Id}: no EPSG code and none given");
        var transform = first.FullResolution.Transform ?? throw new InvalidDataException($"{first.Source.Id}: not georeferenced");
        return new OpenRaster(req, cogs, new Georef(epsg, req.Shift, req.Epoch), transform);
    }

    private async Task<CogFile?> OpenFileAsync(string id, CancellationToken ct)
    {
        var lazy = _files.GetOrAdd(id, k => new Lazy<Task<CogFile?>>(() => OpenFileCoreAsync(k)));
        var task = lazy.Value;
        if (task.IsFaulted || task.IsCanceled)
        {
            // A transient failure is not remembered: the next bake tries again.
            _files.TryRemove(new KeyValuePair<string, Lazy<Task<CogFile?>>>(id, lazy));
        }
        return await task.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task<CogFile?> OpenFileCoreAsync(string id)
    {
        IRangeSource src;
        try { src = _open(id); }
        catch (SourceUnavailableException e) when (e.Permanent) { return null; }
        if (src is IDisposable d) _owned.Add(d);
        try { return await CogFile.OpenAsync(src).ConfigureAwait(false); }
        catch (SourceUnavailableException e) when (e.Permanent) { return null; }
    }

    /// <summary>
    /// The plan's window as premultiplied linear RGBA floats (zero outside the image): only the part inside the level is
    /// read, from each band file. A pixel is data when no channel equals nodata.
    /// </summary>
    private static async Task<(float[] Window, bool Any)> ReadWindowAsync(OpenRaster r, BakePlan p, CancellationToken ct)
    {
        int ww = p.WindowWidth, wh = p.WindowHeight;
        var outp = new float[ww * wh * 4];
        var lv0 = r.Files[0].Levels[p.Level];
        int x0 = Math.Max(p.ColLo, 0), y0 = Math.Max(p.RowLo, 0);
        int x1 = Math.Min(p.ColHi, lv0.Width), y1 = Math.Min(p.RowHi, lv0.Height);
        if (x0 >= x1 || y0 >= y1) return (outp, false);

        var req = r.Request;
        var bufTasks = new Task<RasterBuffer>[r.Files.Length];
        for (int i = 0; i < r.Files.Length; i++) bufTasks[i] = r.Files[i].ReadWindowAsync(p.Level, x0, y0, x1 - x0, y1 - y0, ct);
        var bufs = await Task.WhenAll(bufTasks).ConfigureAwait(false);

        var src = new (RasterBuffer Buf, int Band, double? NoData)[3];
        for (int ch = 0; ch < 3; ch++)
        {
            int fi = r.Files.Length == 1 ? 0 : ch;
            double? nd = req.IgnoreFileNoData ? req.NoData : req.NoData ?? r.Files[fi].Levels[p.Level].NoData;
            src[ch] = (bufs[fi], req.Bands[ch], nd);
        }
        float scale = (float)req.Scale;
        bool any = false;
        int w = x1 - x0;
        var vals = new double[3];
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                bool valid = true;
                int ndCount = 0;
                for (int ch = 0; ch < 3; ch++)
                {
                    var (buf, band, nd) = src[ch];
                    double v = Sample(buf, (y - y0) * w + (x - x0), band);
                    vals[ch] = v;
                    if (nd is { } ndv && v == ndv) { valid = false; ndCount++; }
                }
                if (req.NoDataAllChannels) valid = ndCount < 3;
                if (req.AlphaBand is { } ab) valid = Sample(bufs[0], (y - y0) * w + (x - x0), ab) > 0;
                int o = ((y - p.RowLo) * ww + (x - p.ColLo)) * 4;
                if (!valid) continue; // zeros: transparent
                any = true;
                for (int ch = 0; ch < 3; ch++)
                {
                    outp[o + ch] = req.Encoding == SampleEncoding.Srgb8
                        ? ColourMath.Srgb8ToLinear[(int)vals[ch]]
                        : (float)vals[ch] * scale;
                }
                outp[o + 3] = 1f;
            }
        }
        return (outp, any);
    }

    private static double Sample(RasterBuffer b, int pixel, int band)
    {
        int i = pixel * b.Bands + band;
        return b.Type switch
        {
            SampleType.UInt8 => b.Data[i],
            SampleType.UInt16 => BitConverter.ToUInt16(b.Data, i * 2),
            SampleType.Int16 => BitConverter.ToInt16(b.Data, i * 2),
            _ => b.GetDouble(pixel % b.Width, pixel / b.Width, band),
        };
    }
}
