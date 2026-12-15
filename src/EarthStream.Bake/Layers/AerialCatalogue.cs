using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using EarthStream.Bake.Baking;
using EarthStream.Bake.Geo;

namespace EarthStream.Bake.Layers;

/// <summary>Which bands of an aerial COG hold what (0-based; -1 when absent).</summary>
public sealed record AerialBands(int Red, int Green, int Blue, int Nir = -1, int Alpha = -1)
{
    /// <summary>NOAA Digital Coast and NAIP: red, green, blue, near-infrared; fill is black in every band.</summary>
    public static readonly AerialBands Rgbn = new(0, 1, 2, 3);

    /// <summary>NOAA ERI and LINZ: red, green, blue and an alpha mask band.</summary>
    public static readonly AerialBands RgbAlpha = new(0, 1, 2, -1, 3);
}

/// <summary>One aerial image file a page may read: an 8-bit COG.</summary>
/// <param name="Url">The COG's URL (or a local path in tests).</param>
/// <param name="Epsg">Its CRS.</param>
/// <param name="Epoch">Decimal year of the flight, for a time-dependent <see cref="Shift"/>.</param>
/// <param name="Box">Lat/lon bounds (WGS84) of the file, for selection.</param>
/// <param name="Date">Flight date (newest wins between files of one source).</param>
public sealed record AerialFile(string Url, int Epsg, double Epoch, LatLonBox Box, DateTime Date)
{
    /// <summary>Page lat/lon to the file's datum: NAD83(2011) for NOAA Digital Coast and NAIP.</summary>
    public DatumShift Shift { get; init; } = DatumShift.Itrf2014ToNad83_2011;

    public AerialBands Bands { get; init; } = AerialBands.Rgbn;
}

/// <summary>
/// An aerial imagery source of the catalogue (design 10 §1b "Finding sources"). Implementations are thread-safe.
/// </summary>
public interface IAerialSource
{
    /// <summary>Short id: "noaa", "noaa-eri", "linz" or "naip" (override polygons name these).</summary>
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
/// A tiled aerial imagery project: a folder of COG tiles of one flight or programme, in one CRS, whose tile list (the
/// north-west corner of each tile in the project CRS, and its file-name stem when the name is not made from the corner)
/// is generated offline into <see cref="AerialCatalogueData"/> by <c>tools/baker/aerial_catalogue.py</c>. Adding a
/// project is data: one entry in the script and a rerun. Used for NOAA Digital Coast (3 km tiles in NAD83(2011) UTM,
/// RGBN), NOAA NGS Emergency Response Imagery (45" tiles in WGS 84 geographic, RGBA) and LINZ (Topo50 1:5000 tiles in
/// NZTM2000, RGBA, WebP lossless).
/// </summary>
public sealed class AerialProject : IAerialSource
{
    private readonly (double X, double Y, string? Stem)[] _tiles;
    private readonly Georef _georef;
    private readonly LatLonBox _box;

    /// <param name="name">Unique catalogue name, e.g. "Noaa14632".</param>
    /// <param name="kind">Source kind for override polygons: "noaa", "noaa-eri", "linz".</param>
    /// <param name="root">URL prefix of the tiles (ends with '/').</param>
    /// <param name="template">File name from the tile: {x} and {y} are the north-west corner as integers, {s} the stem.</param>
    /// <param name="epsg">Project CRS.</param>
    /// <param name="shift">Datum shift from page lat/lon to the CRS's datum.</param>
    /// <param name="epoch">Decimal year of the flights, for a time-dependent shift.</param>
    /// <param name="date">First flight date.</param>
    /// <param name="pixelMetres">Ground sample distance; finer projects composite on top.</param>
    /// <param name="tileWidth">Tile width in CRS units (metres, or degrees for EPSG:4326), overlap included.</param>
    /// <param name="tileHeight">Tile height in CRS units.</param>
    /// <param name="bands">Which bands are red, green, blue, near-infrared and alpha.</param>
    /// <param name="attribution">Credit.</param>
    /// <param name="tiles">"x,y;x,y,stem;...": north-west corners (CRS units, invariant decimals) and optional stems.</param>
    public AerialProject(string name, string kind, string root, string template, int epsg, DatumShift shift, double epoch, DateTime date,
        double pixelMetres, double tileWidth, double tileHeight, AerialBands bands, string attribution, string tiles)
    {
        Name = name;
        Kind = kind;
        Root = root;
        Template = template;
        Epsg = epsg;
        Shift = shift;
        Epoch = epoch;
        Date = date;
        PixelMetres = pixelMetres;
        TileWidth = tileWidth;
        TileHeight = tileHeight;
        Bands = bands;
        Attribution = attribution;
        _tiles = tiles.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Split(','))
            .Select(p => (double.Parse(p[0], CultureInfo.InvariantCulture), double.Parse(p[1], CultureInfo.InvariantCulture), p.Length > 2 ? p[2] : null))
            .ToArray();
        if (_tiles.Length == 0) throw new ArgumentException($"{name}: no tiles", nameof(tiles));
        _georef = new Georef(epsg, shift, shift == DatumShift.None ? null : epoch);
        double la0 = 90, la1 = -90, lo0 = 180, lo1 = -180;
        foreach (var (x, y, _) in _tiles)
        {
            var b = TileBox(x, y);
            la0 = Math.Min(la0, b.LatMin); la1 = Math.Max(la1, b.LatMax); lo0 = Math.Min(lo0, b.LonMin); lo1 = Math.Max(lo1, b.LonMax);
        }
        _box = new LatLonBox(la0, la1, lo0, lo1);
    }

    public string Kind { get; }
    public string Name { get; }
    public string Root { get; init; }
    public string Template { get; }
    public int Epsg { get; }
    public DatumShift Shift { get; }
    public double Epoch { get; }
    public DateTime Date { get; }
    public double PixelMetres { get; }
    public double TileWidth { get; }
    public double TileHeight { get; }
    public AerialBands Bands { get; }
    public string Attribution { get; }
    public int TileCount => _tiles.Length;

    /// <summary>Lat/lon bounds of all tiles.</summary>
    public LatLonBox Bounds => _box;

    /// <summary>The URL of a tile from its north-west corner and stem.</summary>
    public string TileUrl(double x, double y, string? stem = null) => Root + Template
        .Replace("{x}", Math.Round(x).ToString("0", CultureInfo.InvariantCulture), StringComparison.Ordinal)
        .Replace("{y}", Math.Round(y).ToString("0", CultureInfo.InvariantCulture), StringComparison.Ordinal)
        .Replace("{s}", stem ?? "", StringComparison.Ordinal);

    /// <summary>Lat/lon box of a tile from its four corners and edge midpoints (enough for tiles of a few km).</summary>
    private LatLonBox TileBox(double x, double y)
    {
        double la0 = 90, la1 = -90, lo0 = 180, lo1 = -180;
        for (int i = 0; i <= 2; i++)
            for (int j = 0; j <= 2; j++)
            {
                var (la, lo) = _georef.FromSource(x + TileWidth * i / 2, y - TileHeight * j / 2);
                la0 = Math.Min(la0, la); la1 = Math.Max(la1, la); lo0 = Math.Min(lo0, lo); lo1 = Math.Max(lo1, lo);
            }
        return new LatLonBox(la0, la1, lo0, lo1);
    }

    public bool MayCover(LatLonBox b) => b.LatMax >= _box.LatMin && b.LatMin <= _box.LatMax && b.LonMax >= _box.LonMin && b.LonMin <= _box.LonMax;

    /// <summary>The same project with another datum shift (tests: what a missing shift would do).</summary>
    internal AerialProject WithShift(DatumShift shift) => new(Name, Kind, Root, Template, Epsg, shift, Epoch, Date, PixelMetres, TileWidth, TileHeight, Bands, Attribution,
        string.Join(";", _tiles.Select(t => string.Create(CultureInfo.InvariantCulture, $"{t.X:R},{t.Y:R}") + (t.Stem != null ? "," + t.Stem : ""))));

    public Task<IReadOnlyList<AerialFile>> FilesAsync(LatLonBox b, CancellationToken ct) => Task.FromResult(Files(b));

    public IReadOnlyList<AerialFile> Files(LatLonBox b)
    {
        if (!MayCover(b)) return [];
        // The page box in the project CRS, from 9 points per edge (projections bend straight lat/lon edges).
        double x0 = double.MaxValue, x1 = double.MinValue, y0 = double.MaxValue, y1 = double.MinValue;
        for (int i = 0; i <= 8; i++)
            foreach (var (la, lo) in new[] { (b.LatMin + (b.LatMax - b.LatMin) * i / 8, b.LonMin), (b.LatMin + (b.LatMax - b.LatMin) * i / 8, b.LonMax),
                                              (b.LatMin, b.LonMin + (b.LonMax - b.LonMin) * i / 8), (b.LatMax, b.LonMin + (b.LonMax - b.LonMin) * i / 8) })
            {
                var (x, y) = _georef.ToSource(la, lo);
                x0 = Math.Min(x0, x); x1 = Math.Max(x1, x); y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
            }
        var list = new List<AerialFile>();
        foreach (var (x, y, stem) in _tiles)
        {
            if (x > x1 || x + TileWidth < x0 || y < y0 || y - TileHeight > y1) continue;
            list.Add(new AerialFile(TileUrl(x, y, stem), Epsg, Epoch, TileBox(x, y), Date) { Shift = Shift, Bands = Bands });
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
    /// <summary>Finest first (NOAA 0.25 m over NAIP 0.6 m); equal pixel sizes keep the catalogue's order (newer first there).</summary>
    public IReadOnlyList<IAerialSource> Sources { get; } = sources.OrderBy(s => s.PixelMetres).ToList();

    public IReadOnlyList<OverridePolygon> Overrides { get; } = overrides;

    /// <summary>The generated projects (<see cref="AerialCatalogueData.Projects"/>), NAIP everywhere in the contiguous US, and the Starbase overrides.</summary>
    public static AerialCatalogue CreateDefault() => new([.. AerialCatalogueData.Projects, new NaipStac()], AerialCatalogueData.Overrides);
}
