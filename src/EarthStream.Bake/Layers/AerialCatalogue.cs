using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using EarthStream.Bake.Baking;
using EarthStream.Bake.Geo;

namespace EarthStream.Bake.Layers;

/// <summary>One aerial image file a page may read: an RGBN uint8 COG in a NAD83 UTM CRS.</summary>
/// <param name="Url">The COG's URL (or a local path in tests).</param>
/// <param name="Epsg">Its CRS (NAD83(2011) or NAD83 UTM).</param>
/// <param name="Epoch">Decimal year of the flight, for the ITRF2014 to NAD83(2011) shift.</param>
/// <param name="Box">Lat/lon bounds (WGS84) of the file, for selection.</param>
/// <param name="Date">Flight date (newest wins between files of one source).</param>
public sealed record AerialFile(string Url, int Epsg, double Epoch, LatLonBox Box, DateTime Date);

/// <summary>
/// An aerial imagery source of the catalogue (design 10 §1b "Finding sources"). Implementations are thread-safe.
/// </summary>
public interface IAerialSource
{
    /// <summary>Short id: "noaa" or "naip" (override polygons name these).</summary>
    string Kind { get; }

    /// <summary>Unique name of this entry, e.g. "Noaa14632".</summary>
    string Name { get; }

    /// <summary>Ground pixel size; finer sources go on top.</summary>
    double PixelMetres { get; }

    string Attribution { get; }

    /// <summary>Cheap, no network: might the source have files in the box?</summary>
    bool MayCover(LatLonBox box);

    /// <summary>The files under the box (network allowed, cached). Throws <see cref="SourceUnavailableException"/> (transient) when discovery fails now.</summary>
    Task<IReadOnlyList<AerialFile>> FilesAsync(LatLonBox box, CancellationToken ct);
}

/// <summary>An area where one aerial wins over another although it is coarser (a hand-drawn site extra).</summary>
/// <param name="Name">For logs.</param>
/// <param name="WinnerKind">The source kind that shows inside ("naip").</param>
/// <param name="LoserKind">The source kind that fades out inside ("noaa").</param>
/// <param name="Lon">Ring longitudes (WGS84).</param>
/// <param name="Lat">Ring latitudes.</param>
public sealed record OverridePolygon(string Name, string WinnerKind, string LoserKind, double[] Lon, double[] Lat)
{
    /// <summary>Signed ground distance in metres to the ring (positive inside), local equirectangular.</summary>
    public double SignedDistance(double lat, double lon)
    {
        double kx = GroundFields.MetresPerDegree * Math.Cos(lat * Math.PI / 180.0), ky = GroundFields.MetresPerDegree;
        bool inside = false;
        double best = double.MaxValue;
        int n = Lon.Length;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            double xi = (Lon[i] - lon) * kx, yi = (Lat[i] - lat) * ky, xj = (Lon[j] - lon) * kx, yj = (Lat[j] - lat) * ky;
            if ((yi > 0) != (yj > 0) && 0 < (xj - xi) * (0 - yi) / (yj - yi) + xi) inside = !inside;
            double dx = xj - xi, dy = yj - yi, len2 = dx * dx + dy * dy;
            double t = len2 > 0 ? Math.Clamp(-(xi * dx + yi * dy) / len2, 0, 1) : 0;
            double px = xi + t * dx, py = yi + t * dy;
            best = Math.Min(best, Math.Sqrt(px * px + py * py));
        }
        return inside ? best : -best;
    }

    public LatLonBox Box => new(Lat.Min(), Lat.Max(), Lon.Min(), Lon.Max());
}

/// <summary>
/// A NOAA Digital Coast imagery project: 3 x 3 km tiles named by their north-west corner in the project's UTM CRS,
/// <c>&lt;folder&gt;/&lt;year&gt;_&lt;E&gt;e_&lt;N&gt;n_orthomosaic.tif</c>, the tile list generated from the project's VRT by
/// <c>tools/baker/aerial_catalogue.py</c>. RGBN uint8, NAD83(2011).
/// </summary>
public sealed class NoaaProject : IAerialSource
{
    public const string UrlRoot = "https://coastalimagery.blob.core.windows.net/digitalcoast/";

    private readonly HashSet<(int E, int N)> _tiles;
    private readonly Georef _georef;
    private readonly LatLonBox _box;

    /// <param name="name">Catalogue name.</param>
    /// <param name="folder">Project folder in the container.</param>
    /// <param name="year">Year in the tile names.</param>
    /// <param name="epsg">Project CRS.</param>
    /// <param name="epoch">Datum epoch (decimal year).</param>
    /// <param name="date">First flight date.</param>
    /// <param name="pixelMetres">Ground sample distance.</param>
    /// <param name="tileMetres">Tile side.</param>
    /// <param name="attribution">Credit.</param>
    /// <param name="tilesKm">"E,N;E,N;..." north-west corners in km.</param>
    public NoaaProject(string name, string folder, int year, int epsg, double epoch, DateTime date, double pixelMetres, double tileMetres, string attribution, string tilesKm)
    {
        Name = name;
        Folder = folder;
        Year = year;
        Epsg = epsg;
        Epoch = epoch;
        Date = date;
        PixelMetres = pixelMetres;
        TileMetres = tileMetres;
        Attribution = attribution;
        _tiles = tilesKm.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Split(','))
            .Select(p => (int.Parse(p[0], CultureInfo.InvariantCulture) * 1000, int.Parse(p[1], CultureInfo.InvariantCulture) * 1000))
            .ToHashSet();
        _georef = new Georef(epsg, DatumShift.Itrf2014ToNad83_2011, epoch);
        double la0 = 90, la1 = -90, lo0 = 180, lo1 = -180;
        foreach (var (e, n) in _tiles)
            foreach (var (x, y) in new[] { (e, n), (e + tileMetres, n), (e, n - tileMetres), (e + tileMetres, n - tileMetres) })
            {
                var (la, lo) = _georef.FromSource(x, y);
                la0 = Math.Min(la0, la); la1 = Math.Max(la1, la); lo0 = Math.Min(lo0, lo); lo1 = Math.Max(lo1, lo);
            }
        _box = new LatLonBox(la0, la1, lo0, lo1);
    }

    public string Kind => "noaa";
    public string Name { get; }
    public string Folder { get; }
    public int Year { get; }
    public int Epsg { get; }
    public double Epoch { get; }
    public DateTime Date { get; }
    public double PixelMetres { get; }
    public double TileMetres { get; }
    public string Attribution { get; }
    public int TileCount => _tiles.Count;

    /// <summary>Lat/lon bounds of all tiles.</summary>
    public LatLonBox Bounds => _box;

    /// <summary>Overrides the URL root (tests map it to local fixtures).</summary>
    public string Root { get; init; } = UrlRoot;

    public string TileUrl(int e, int n) => $"{Root}{Folder}/{Year}_{e}e_{n}n_orthomosaic.tif";

    public bool MayCover(LatLonBox b) => b.LatMax >= _box.LatMin && b.LatMin <= _box.LatMax && b.LonMax >= _box.LonMin && b.LonMin <= _box.LonMax;

    public Task<IReadOnlyList<AerialFile>> FilesAsync(LatLonBox b, CancellationToken ct) => Task.FromResult(Files(b));

    public IReadOnlyList<AerialFile> Files(LatLonBox b)
    {
        if (!MayCover(b)) return [];
        double x0 = double.MaxValue, x1 = double.MinValue, y0 = double.MaxValue, y1 = double.MinValue;
        for (int i = 0; i <= 8; i++)
            foreach (var (la, lo) in new[] { (b.LatMin + (b.LatMax - b.LatMin) * i / 8, b.LonMin), (b.LatMin + (b.LatMax - b.LatMin) * i / 8, b.LonMax),
                                              (b.LatMin, b.LonMin + (b.LonMax - b.LonMin) * i / 8), (b.LatMax, b.LonMin + (b.LonMax - b.LonMin) * i / 8) })
            {
                var (x, y) = _georef.ToSource(la, lo);
                x0 = Math.Min(x0, x); x1 = Math.Max(x1, x); y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
            }
        int t = (int)TileMetres;
        var list = new List<AerialFile>();
        for (int e = (int)Math.Floor(x0 / t) * t; e <= x1; e += t)
            for (int n = (int)Math.Floor(y0 / t) * t + t; n - t <= y1; n += t)
            {
                if (!_tiles.Contains((e, n))) continue;
                var (la0, lo0) = _georef.FromSource(e, n - t);
                var (la1, lo1) = _georef.FromSource(e + t, n);
                list.Add(new AerialFile(TileUrl(e, n), Epsg, Epoch, new LatLonBox(la0, la1, lo0, lo1), Date));
            }
        return list;
    }
}

/// <summary>
/// NAIP (USDA, 0.6 m, contiguous US) through the Microsoft Planetary Computer STAC API, collection <c>naip</c>
/// (design 10 §1b). Discovery is per 1/8 degree cell (aligned, so every page under a cell shares one query); per
/// quarter-quad the newest item wins. Items give the COG URL on <c>naipeuwest.blob.core.windows.net</c> (anonymous range
/// reads work; <see cref="AerialLayer"/> signs with the SAS token endpoint if a read is refused), the CRS (269xx,
/// NAD83, really the current NAD83(2011) realisation) and the flight date, which is the datum epoch.
/// </summary>
public sealed class NaipStac : IAerialSource
{
    public const string SearchRoot = "https://planetarycomputer.microsoft.com/api/stac/v1/search";
    public const double CellDegrees = 0.125;

    private readonly Func<string, CancellationToken, Task<string>> _get;
    private readonly ConcurrentDictionary<(int, int), Lazy<Task<IReadOnlyList<AerialFile>>>> _cells = new();

    /// <param name="get">GET a URL as text (the STAC API refuses range requests, so this is not the range fetcher). Default: a shared HttpClient.</param>
    public NaipStac(Func<string, CancellationToken, Task<string>>? get = null) => _get = get ?? HttpGet.GetStringAsync;

    public string Kind => "naip";
    public string Name => "naip";
    public double PixelMetres => 0.6;
    public string Attribution => "USDA Farm Production and Conservation Business Center: National Agriculture Imagery Program (NAIP), via Microsoft Planetary Computer";

    /// <summary>Contiguous US (NAIP's coverage), roughly.</summary>
    public bool MayCover(LatLonBox b) => b.LatMax >= 24.0 && b.LatMin <= 49.6 && b.LonMax >= -125.0 && b.LonMin <= -66.5;

    public static string SearchUrl(int cellLat, int cellLon)
    {
        double s = cellLat * CellDegrees, w = cellLon * CellDegrees;
        return string.Create(CultureInfo.InvariantCulture, $"{SearchRoot}?collections=naip&bbox={w:0.###},{s:0.###},{w + CellDegrees:0.###},{s + CellDegrees:0.###}&limit=1000");
    }

    public async Task<IReadOnlyList<AerialFile>> FilesAsync(LatLonBox b, CancellationToken ct)
    {
        if (!MayCover(b)) return [];
        var tasks = new List<Task<IReadOnlyList<AerialFile>>>();
        for (int i = (int)Math.Floor(b.LatMin / CellDegrees); i <= (int)Math.Floor(b.LatMax / CellDegrees); i++)
            for (int j = (int)Math.Floor(b.LonMin / CellDegrees); j <= (int)Math.Floor(b.LonMax / CellDegrees); j++)
                tasks.Add(CellAsync(i, j, ct));
        var all = (await Task.WhenAll(tasks).ConfigureAwait(false)).SelectMany(x => x);
        return all.Where(f => f.Box.LatMax >= b.LatMin && f.Box.LatMin <= b.LatMax && f.Box.LonMax >= b.LonMin && f.Box.LonMin <= b.LonMax)
            .GroupBy(f => f.Url).Select(g => g.First()).ToList();
    }

    private Task<IReadOnlyList<AerialFile>> CellAsync(int i, int j, CancellationToken ct)
    {
        var lazy = _cells.GetOrAdd((i, j), k => new Lazy<Task<IReadOnlyList<AerialFile>>>(() => QueryAsync(k.Item1, k.Item2)));
        var t = lazy.Value;
        if (t.IsFaulted || t.IsCanceled) _cells.TryRemove(new KeyValuePair<(int, int), Lazy<Task<IReadOnlyList<AerialFile>>>>((i, j), lazy));
        return t.WaitAsync(ct);
    }

    private async Task<IReadOnlyList<AerialFile>> QueryAsync(int i, int j)
    {
        string url = SearchUrl(i, j);
        string json;
        try { json = await _get(url, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            throw new SourceUnavailableException(url, false, "NAIP STAC search failed: " + e.Message, e);
        }
        return Parse(json);
    }

    /// <summary>The newest item per quarter-quad from a STAC search response (an ItemCollection).</summary>
    public static IReadOnlyList<AerialFile> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var best = new Dictionary<string, AerialFile>();
        foreach (var f in doc.RootElement.GetProperty("features").EnumerateArray())
        {
            string id = f.GetProperty("id").GetString()!;
            var p = f.GetProperty("properties");
            var date = DateTime.Parse(p.GetProperty("datetime").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
            int epsg = 0;
            if (p.TryGetProperty("proj:epsg", out var pe) && pe.ValueKind == JsonValueKind.Number) epsg = pe.GetInt32();
            else if (p.TryGetProperty("proj:code", out var pc) && pc.GetString() is { } code && code.StartsWith("EPSG:", StringComparison.Ordinal))
                epsg = int.Parse(code[5..], CultureInfo.InvariantCulture);
            if (epsg == 0 || !Crs.IsSupported(epsg)) continue;
            if (!f.TryGetProperty("assets", out var assets) || !assets.TryGetProperty("image", out var img)) continue;
            string href = img.GetProperty("href").GetString()!;
            var bb = f.GetProperty("bbox");
            var box = new LatLonBox(bb[1].GetDouble(), bb[3].GetDouble(), bb[0].GetDouble(), bb[2].GetDouble());
            // Quarter-quad identity: "tx_m_2509707_ne_14_060_20241014" -> "m_2509707_ne".
            var parts = id.Split('_');
            string qq = parts.Length >= 4 ? $"{parts[1]}_{parts[2]}_{parts[3]}" : id;
            double epoch = date.Year + (date.DayOfYear - 0.5) / (DateTime.IsLeapYear(date.Year) ? 366.0 : 365.0);
            var file = new AerialFile(href, epsg, epoch, box, date);
            if (!best.TryGetValue(qq, out var cur) || cur.Date < date) best[qq] = file;
        }
        return best.Values.OrderBy(f => f.Url, StringComparer.Ordinal).ToList();
    }
}

/// <summary>Plain GETs for discovery endpoints (STAC search, SAS token) that refuse range requests.</summary>
internal static class HttpGet
{
    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("EarthStream-mod/0.1");
        return c;
    }

    public static async Task<string> GetStringAsync(string url, CancellationToken ct)
    {
        using var resp = await Client.GetAsync(url, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)resp.StatusCode} from {url}");
        return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>The aerial catalogue: sources finest first, and the override polygons (a site extra).</summary>
public sealed class AerialCatalogue(IReadOnlyList<IAerialSource> sources, IReadOnlyList<OverridePolygon> overrides)
{
    /// <summary>Finest first (NOAA 0.25 m over NAIP 0.6 m).</summary>
    public IReadOnlyList<IAerialSource> Sources { get; } = sources.OrderBy(s => s.PixelMetres).ToList();

    public IReadOnlyList<OverridePolygon> Overrides { get; } = overrides;

    /// <summary>NOAA project 14632 (Brownsville to Corpus Christi), NAIP everywhere in the contiguous US, and the Starbase overrides.</summary>
    public static AerialCatalogue CreateDefault() => new([AerialCatalogueData.Noaa14632, new NaipStac()], AerialCatalogueData.Overrides);
}
