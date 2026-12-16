using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using EarthStream.Bake.Baking;
using EarthStream.Bake.Geo;
using EarthStream.Core;

namespace EarthStream.Bake.Layers;

/// <summary>
/// Aerial photos on demand (design 10 §1b, section 10.7b): every source of an <see cref="AerialCatalogue"/> (NOAA Digital
/// Coast projects at 0.25 m, NOAA Emergency Response Imagery at 0.25-0.3 m round Cape Canaveral and Vandenberg, LINZ
/// at 0.2 m in Hawke's Bay, NAIP at 0.6 m), at L11..L18, over <c>ondemand_s2</c>. The same rules everywhere; Starbase is
/// only the first place where two exist. Per texel p of a page, for each source x (finest first):
/// <code>
///   colour_x(p) = aerial_x(p) * G_x(p)                         ladder gain to Sentinel-2 (<see cref="LadderField"/>)
///   alpha_x(p)  = coverage_x(p) * feather_x(p) * water(p) * override_x(p)
/// </code>
/// composited finest over coarser in linear light ("over", straight alpha). G and the feather come from the fixed L11
/// grid (Sentinel-2 L11 pages through <see cref="IBakeContext.GetPageAsync"/>, the aerial's own L11 resample from its
/// overviews); water is <see cref="WaterRule"/> (the same as Sentinel-2's); override_x is 0 inside an
/// <see cref="OverridePolygon"/> that names x the loser (NOAA under the Pad B and Gigabay polygons, where NAIP 2024 is
/// newer), with a 12 m filtered ramp. Datum: per file (<see cref="AerialFile.Shift"/>): NOAA Digital Coast and NAIP
/// through the ITRF2014 to NAD83(2011) Helmert at the flight's epoch (NOAA 2023.0, NAIP from the item date); NOAA ERI
/// is WGS 84 (no shift); LINZ is NZGD2000 through LINZ's deformation model at the flight epoch. Sources without a
/// near-infrared band (ERI, LINZ) cannot tell water in the ladder mask, so every opaque texel counts as land there
/// (open sea is still kept out by the layer below's water fade); an alpha band, where present, is the data mask.
/// </summary>
public sealed class AerialLayer : IOnDemandLayer
{
    public const string LayerName = "ondemand_aerial";
    public const double OverrideFeatherM = 12.0;

    private readonly ConditionalWeakTable<IBakeContext, PageBaker> _bakers = new();
    private readonly ConcurrentDictionary<(string Source, ulong Key), Lazy<Task<RawPage?>>> _raw = new();

    public AerialLayer(AerialCatalogue? catalogue = null, string belowLayer = Sentinel2Layer.LayerName)
    {
        Catalogue = catalogue ?? AerialCatalogue.CreateDefault();
        BelowLayer = belowLayer;
    }

    public AerialCatalogue Catalogue { get; }

    /// <summary>The layer the aerials are matched to (the next rung down the ladder).</summary>
    public string BelowLayer { get; }

    public WaterRule Water { get; init; } = new();

    public string Name => LayerName;
    public string CacheGroup => "aerials";
    public int MinLevel => 11;
    public int MaxLevel => 18;
    public int Priority => 100;
    /// <summary>
    /// 1: first version. 2: the coarse overview rule. 3: more sources (NOAA ERI at Cape Canaveral and Vandenberg, LINZ
    /// in Hawke's Bay): pages there change; Starbase's bytes do not. +2 with water rule version 3 (the photo kept over
    /// water where stock has land), so 5. Over a layer other than <see cref="Sentinel2Layer.LayerName"/> (Earth Index,
    /// section 10.9) the ladder gain differs, so the version is offset by 1000 and the cached pages of the other choice
    /// are rebaked rather than mixed. (4/1004 was the water build before the new sources merged.)
    /// 6 (8 with the stock map): sun glint on water gives way to the layer below (<see cref="LadderField"/>).
    /// </summary>
    public int BakeVersion => Recipe.Version(Recipe.Aerial, (BelowLayer == Sentinel2Layer.LayerName ? 6 : 1006) + (Water.RuleVersion == WaterRule.StockVersion ? 2 : 0));
    public int CodeVersion => Recipe.Aerial;

    public string Attribution => string.Join("; ", Catalogue.Sources.Select(s => s.Attribution).Distinct());

    public bool MayCover(PageKey key)
    {
        if (key.Level < MinLevel || key.Level > MaxLevel) return false;
        // Memoised: the answer never changes, and the camera walk asks it thousands of times a frame; the footprint
        // costs ~5 us of trigonometry (stutter 15 Dec: ~19 ms a frame at 300 m). Bounded: cleared when large.
        if (_mayCover.TryGetValue(key.Value, out bool cached)) return cached;
        var box = PageFootprint.LatLonBounds(key);
        bool covers = false;
        foreach (var s in Catalogue.Sources)
            if (s.MayCover(box)) { covers = true; break; }
        if (_mayCover.Count >= MayCoverMemoLimit) _mayCover.Clear();
        _mayCover[key.Value] = covers;
        return covers;
    }

    private const int MayCoverMemoLimit = 1 << 18;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, bool> _mayCover = new();

    /// <summary>Straight linear colour, coverage and NDWI of one source on one page, before any factor.</summary>
    internal sealed record RawPage(float[] Rgb, float[] Coverage, float[] Ndwi);

    public async Task<BakedPage?> BakeAsync(PageKey key, IBakeContext context, CancellationToken ct)
    {
        var r = await BakeDetailedAsync(key, context, ct);
        return r?.Page;
    }

    /// <summary>A bake with its per-source fields, for tests and previews.</summary>
    public sealed record AerialBake(BakedPage Page, IReadOnlyList<SourceFields> Sources);

    /// <summary>What one source contributed: its gain and feather on the page (null when it had no data there).</summary>
    public sealed record SourceFields(string Source, float[] Gain, float[] Feather, float[] Alpha, LadderField Field);

    public async Task<AerialBake?> BakeDetailedAsync(PageKey key, IBakeContext context, CancellationToken ct)
    {
        if (key.Level < MinLevel || key.Level > MaxLevel) return null;
        var box = PageFootprint.LatLonBounds(key);
        var sources = Catalogue.Sources.Where(s => s.MayCover(box)).ToList();
        if (sources.Count == 0) return null;
        // Raw pages first: no data from any source means no page, before touching water or the layer below. A source
        // that cannot be read now (NAIP's STAC search failing, a transient network error) does not fail the page yet:
        // if the sources above it cover every texel that is not open water, it could not show anyway (below).
        var raws = new List<(IAerialSource Src, RawPage Raw, int Index)>();
        var failed = new List<(int Index, SourceUnavailableException Error)>();
        for (int si = 0; si < sources.Count; si++)
        {
            RawPage? raw;
            try { raw = await RawAsync(sources[si], key, context, ct); }
            catch (SourceUnavailableException e) when (!e.Permanent && !ct.IsCancellationRequested)
            {
                failed.Add((si, e));
                continue;
            }
            if (raw != null) raws.Add((sources[si], raw, si));
        }
        if (raws.Count == 0)
        {
            if (failed.Count > 0) throw failed[0].Error; // nothing to show yet: retried later
            return null;
        }
        var water = await Water.PageFactorAsync(key, context.Open, ct);
        if (water == null) return null;

        const int n = PageLayout.PageSize * PageLayout.PageSize;
        var accRgb = new float[n * 3];
        var trans = new float[n];
        Array.Fill(trans, 1f);
        var fields = new List<SourceFields>();
        double texel = CubeMap.TexelSize(key.Level, (key.X + 0.5) / key.PagesPerEdge, (key.Y + 0.5) / key.PagesPerEdge);
        (double[] Lat, double[] Lon)? latlon = null;
        var alphas = new List<(int Index, float[] Alpha)>();
        foreach (var (src, raw, si) in raws)
        {
            var field = await FieldAsync(src, key, context, ct);
            var (gain, feather) = field.ForPage(key);
            var over = OverrideFactor(src, key, texel, ref latlon);
            var alpha = new float[n];
            for (int t = 0; t < n; t++)
            {
                float a = raw.Coverage[t] * feather[t] * water[t] * (over?[t] ?? 1f);
                alpha[t] = a;
                float k = a * trans[t];
                for (int c = 0; c < 3; c++) accRgb[t * 3 + c] += raw.Rgb[t * 3 + c] * gain[t * 3 + c] * k;
                trans[t] *= 1f - a;
            }
            fields.Add(new SourceFields(src.Name, gain, feather, alpha, field));
            alphas.Add((si, alpha));
        }
        foreach (var (fi, error) in failed)
            if (!CoveredAbove(fi, alphas, water)) throw error;
        var outA = new float[n];
        var outRgb = new float[n * 3];
        for (int t = 0; t < n; t++)
        {
            float a = 1f - trans[t];
            outA[t] = a;
            float d = MathF.Max(a, 1e-6f);
            for (int c = 0; c < 3; c++) outRgb[t * 3 + c] = accRgb[t * 3 + c] / d;
        }
        var rgba = PageBaker.EncodeDisplay(outRgb, outA);
        if (rgba == null) return null;
        var (blob, constant) = PageBaker.Blob(rgba);
        return new AerialBake(new BakedPage(key, rgba, blob, constant), fields);
    }

    /// <summary>
    /// True when the sources above source <paramref name="index"/> (finer, composited on top) leave less than half an
    /// 8-bit step of transmission on every texel the water rule keeps: a source there could change nothing, so its
    /// failure need not fail the page (NOAA alone covering a page where the NAIP lookup failed).
    /// </summary>
    internal static bool CoveredAbove(int index, IReadOnlyList<(int Index, float[] Alpha)> alphas, float[] water)
    {
        const float eps = 0.5f / 255f;
        for (int t = 0; t < water.Length; t++)
        {
            if (water[t] <= 0f) continue;
            float trans = 1f;
            foreach (var (i, a) in alphas)
                if (i < index) trans *= 1f - a[t];
            if (trans > eps) return false;
        }
        return true;
    }

    private float[]? OverrideFactor(IAerialSource src, PageKey key, double texel, ref (double[] Lat, double[] Lon)? latlon)
    {
        var polys = Catalogue.Overrides.Where(p => p.LoserKind == src.Kind).ToList();
        if (polys.Count == 0) return null;
        var box = PageFootprint.LatLonBounds(key);
        double padDeg = (OverrideFeatherM + texel) / GroundFields.MetresPerDegree * 2;
        polys = polys.Where(p => { var b = p.Box; return b.LatMax + padDeg >= box.LatMin && b.LatMin - padDeg <= box.LatMax && b.LonMax + padDeg * 1.2 >= box.LonMin && b.LonMin - padDeg * 1.2 <= box.LonMax; }).ToList();
        if (polys.Count == 0) return null;
        latlon ??= GroundFields.LatLon(key, 1);
        var (lat, lon) = latlon.Value;
        double half = Math.Max(OverrideFeatherM, texel) / 2;
        var f = new float[lat.Length];
        for (int t = 0; t < f.Length; t++)
        {
            double sd = polys.Max(p => p.SignedDistance(lat[t], lon[t]));
            f[t] = 1f - GroundFields.Smoothstep(-half, half, sd);
        }
        return f;
    }

    // ---- sources on pages ---------------------------------------------------------------------------------------

    private PageBaker Baker(IBakeContext context) => _bakers.GetValue(context, c => new PageBaker(url => OpenAerial(c, url)));

    /// <summary>NAIP blobs: anonymous first; if refused, signed with the Planetary Computer's SAS token.</summary>
    private static IRangeSource OpenAerial(IBakeContext c, string url) =>
        url.StartsWith(PlanetaryComputerSigning.NaipBlobRoot, StringComparison.Ordinal) ? new PlanetaryComputerSigning.Source(c, url) : c.Open(url);

    /// <summary>
    /// The files as rasters: colour (red, green, blue) or, for <paramref name="ndwi"/>, (green, NIR, NIR) of the files
    /// that have a NIR band. Black in every channel is fill (NOAA, NAIP); an alpha band, where there is one, is the mask.
    /// </summary>
    private static IImagerySource ImageryFor(IAerialSource src, IReadOnlyList<AerialFile> files, bool ndwi)
    {
        var info = new SourceInfo(src.Name, 0, 30, 0, src.Attribution, "");
        var rasters = files.Where(f => !ndwi || f.Bands.Nir >= 0).Select(f =>
        {
            var b = f.Bands;
            bool alpha = b.Alpha >= 0;
            return new RasterRequest(f.Url, [f.Url], ndwi ? [b.Green, b.Nir, b.Nir] : [b.Red, b.Green, b.Blue], SampleEncoding.Srgb8)
            {
                Epsg = f.Epsg, Shift = f.Shift, Epoch = f.Shift == DatumShift.None ? null : f.Epoch,
                NoData = alpha ? null : 0, IgnoreFileNoData = true, NoDataAllChannels = !alpha, AlphaBand = alpha ? b.Alpha : null,
            };
        }).ToList();
        return new ListSource(info, rasters);
    }

    private sealed class ListSource(SourceInfo info, IReadOnlyList<RasterRequest> rasters) : IImagerySource
    {
        public SourceInfo Info { get; } = info;
        public IReadOnlyList<RasterRequest> RastersFor(PageKey key) => rasters;
    }

    /// <summary>One source on one page (memoised for the L11 pages the ladder reads again and again).</summary>
    internal Task<RawPage?> RawAsync(IAerialSource src, PageKey key, IBakeContext context, CancellationToken ct)
    {
        if (key.Level != LadderGrid.Level) return RawCoreAsync(src, key, context, ct);
        if (_raw.Count > 512) _raw.Clear();
        var lazy = _raw.GetOrAdd((src.Name, key.Value), _ => new Lazy<Task<RawPage?>>(() => RawCoreAsync(src, key, context, CancellationToken.None)));
        var t = lazy.Value;
        if (t.IsFaulted || t.IsCanceled) _raw.TryRemove(new KeyValuePair<(string, ulong), Lazy<Task<RawPage?>>>((src.Name, key.Value), lazy));
        return t.WaitAsync(ct);
    }

    private async Task<RawPage?> RawCoreAsync(IAerialSource src, PageKey key, IBakeContext context, CancellationToken ct)
    {
        if (src is AerialTiles tiles) return await tiles.RawAsync(key, context.Open, ct);
        var files = await src.FilesAsync(PageFootprint.LatLonBounds(key), ct);
        if (files.Count == 0) return null;
        var baker = Baker(context);
        var (acc, _) = await baker.ResampleAsync(key, ImageryFor(src, files, false), ct);
        if (acc == null) return null;
        // No NIR in any file (ERI, LINZ): no NDWI; every texel counts as land in the ladder mask (ndwi -1 below).
        bool hasNir = files.Any(f => f.Bands.Nir >= 0);
        var (accN, _) = hasNir ? await baker.ResampleAsync(key, ImageryFor(src, files, true), ct) : (null, []);
        const int n = PageLayout.PageSize * PageLayout.PageSize;
        var rgb = new float[n * 3];
        var cov = new float[n];
        var ndwi = new float[n];
        bool any = false;
        for (int t = 0; t < n; t++)
        {
            float a = acc[t * 4 + 3];
            cov[t] = MathF.Min(a, 1f);
            any |= cov[t] >= PageBaker.AlphaEpsilon;
            float d = MathF.Max(a, 1e-6f);
            for (int c = 0; c < 3; c++) rgb[t * 3 + c] = acc[t * 4 + c] / d;
            if (accN != null)
            {
                float g = accN[t * 4], nir = accN[t * 4 + 1];
                ndwi[t] = g + nir > 1e-6f ? (g - nir) / (g + nir) : 0f;
            }
            else if (!hasNir) ndwi[t] = -1f;
        }
        return any ? new RawPage(rgb, cov, ndwi) : null;
    }

    /// <summary>The ladder field of one source for a page: both layers on the L11 window round it.</summary>
    internal async Task<LadderField> FieldAsync(IAerialSource src, PageKey key, IBakeContext context, CancellationToken ct)
    {
        var (i0, j0, w, h) = LadderGrid.WindowFor(key, LadderField.Margin);
        var gx = new LadderGrid(key.Face, i0, j0, w, h);
        var gb = new LadderGrid(key.Face, i0, j0, w, h);
        var tasks = new List<Task>();
        foreach (var pk in gx.Pages())
        {
            tasks.Add(FillAerialAsync(gx, src, pk, context, ct));
            tasks.Add(FillBelowAsync(gb, pk, context, ct));
        }
        await Task.WhenAll(tasks);
        // Sun glint on water: the land-cover map is only read where the photo is much brighter than the layer below.
        if (LadderField.MayGlint(gx, gb))
            foreach (var pk in gb.Pages())
                if (await Water.WaterMaskAsync(pk, context.Open, ct) is { } mask) gb.PutWater(pk, mask);
        double u = (i0 + w / 2.0 + 0.5) / LadderGrid.FaceTexels, v = (j0 + h / 2.0 + 0.5) / LadderGrid.FaceTexels;
        double texel = CubeMap.TexelSize(LadderGrid.Level, Math.Clamp(u, 0, 1), Math.Clamp(v, 0, 1));
        return LadderField.Build(gx, gb, texel);
    }

    private async Task FillAerialAsync(LadderGrid g, IAerialSource src, PageKey pk, IBakeContext context, CancellationToken ct)
    {
        var raw = await RawAsync(src, pk, context, ct);
        if (raw == null) return;
        lock (g) g.Put(pk, t => (raw.Rgb[t * 3], raw.Rgb[t * 3 + 1], raw.Rgb[t * 3 + 2], raw.Coverage[t], raw.Ndwi[t]));
    }

    private async Task FillBelowAsync(LadderGrid g, PageKey pk, IBakeContext context, CancellationToken ct)
    {
        var page = await context.GetPageAsync(BelowLayer, pk, ct);
        if (page == null) return;
        var lin = ColourMath.Srgb8ToLinear;
        var px = page.Rgba;
        lock (g) g.Put(pk, t => (lin[px[t * 4]], lin[px[t * 4 + 1]], lin[px[t * 4 + 2]], px[t * 4 + 3] / 255f, 0f));
    }
}

/// <summary>Planetary Computer SAS signing for NAIP blobs, used only when an anonymous read is refused.</summary>
internal static class PlanetaryComputerSigning
{
    public const string NaipBlobRoot = "https://naipeuwest.blob.core.windows.net/naip/";
    public const string TokenUrl = "https://planetarycomputer.microsoft.com/api/sas/v1/token/naipeuwest/naip";

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static (string Token, DateTime Expiry)? _token;

    /// <summary>For tests: replaces the token GET.</summary>
    internal static Func<string, CancellationToken, Task<string>> Get { get; set; } = HttpGet.GetStringAsync;

    private static async Task<string> TokenAsync(CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            if (_token is { } t && t.Expiry > DateTime.UtcNow.AddMinutes(5)) return t.Token;
            string json = await Get(TokenUrl, ct);
            using var doc = JsonDocument.Parse(json);
            string token = doc.RootElement.GetProperty("token").GetString()!;
            var expiry = doc.RootElement.TryGetProperty("msft:expiry", out var e) && e.TryGetDateTime(out var dt) ? dt.ToUniversalTime() : DateTime.UtcNow.AddMinutes(30);
            _token = (token, expiry);
            return token;
        }
        finally { Gate.Release(); }
    }

    internal sealed class Source(IBakeContext context, string url) : IRangeSource
    {
        private volatile bool _signed;

        public string Id => url;
        public long? Length => null;

        public async ValueTask<ReadOnlyMemory<byte>> ReadAsync(long offset, int length, CancellationToken ct = default)
        {
            if (!_signed)
            {
                try { return await context.Open(url).ReadAsync(offset, length, ct); }
                catch (SourceUnavailableException e) when (e.Permanent && e.Message.Contains("403", StringComparison.Ordinal)) { _signed = true; }
            }
            string token;
            try { token = await TokenAsync(ct); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or JsonException or KeyNotFoundException)
            {
                throw new SourceUnavailableException(url, false, "NAIP read refused and no SAS token: " + e.Message, e);
            }
            return await context.Open(url + "?" + token).ReadAsync(offset, length, ct);
        }
    }
}
