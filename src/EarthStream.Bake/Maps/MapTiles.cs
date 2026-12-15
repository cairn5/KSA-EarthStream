using System.Collections.Concurrent;
using System.Text.Json;
using EarthStream.Bake.Baking;
using EarthStream.Bake.Layers;

namespace EarthStream.Bake.Maps;

/// <summary>One decoded tile of a theme: where it lies and its features.</summary>
public sealed record MapTile(int Zoom, int X, int Y, int Extent, IReadOnlyList<MapFeature> Features)
{
    /// <summary>Latitude and longitude of a point in tile units (Web Mercator).</summary>
    public (double Lat, double Lon) LatLon(double x, double y)
    {
        double n = 1 << Zoom, v = (Y + y / Extent) / n;
        return (Math.Atan(Math.Sinh(Math.PI * (1 - 2 * v))) * 180 / Math.PI, (X + x / Extent) / n * 360 - 180);
    }
}

/// <summary>
/// Overture Maps vector tiles (design 11 §1): one theme's archive, opened on first use, its decoded tiles kept in
/// memory. The archive is Overture's newest (their releases go offline after about two months, so the address is
/// looked up, once a session), or a copy of our own.
/// </summary>
/// <param name="keepTiles">Decoded tiles kept in memory.</param>
/// <param name="root">Folder URL with <c>&lt;theme&gt;.pmtiles</c>; null = Overture's newest release.</param>
public sealed class MapTiles(string theme, string layer, IReadOnlySet<string> keep, string? root = null, int keepTiles = 96)
{
    public const string CatalogUrl = "https://stac.overturemaps.org/catalog.json";
    public const string OvertureRoot = "https://overturemaps-extras-us-west-2.s3.amazonaws.com/tiles/";
    public const string CacheGroup = "maps";
    public const string Attribution = "© OpenStreetMap contributors, Overture Maps Foundation (ODbL)";

    /// <summary>The zoom that has every feature and class.</summary>
    public const int Zoom = 14;

    private static readonly SemaphoreSlim ReleaseGate = new(1, 1);
    private static string? _release;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (PmTiles Archive, string Url)? _archive;
    private readonly ConcurrentDictionary<(int, int), Lazy<Task<MapTile>>> _tiles = new();

    /// <summary>For tests: replaces the catalogue GET.</summary>
    internal static Func<string, CancellationToken, Task<string>> Get { get; set; } = HttpGet.GetStringAsync;

    /// <summary>The tiles under a lat/lon box (nothing beyond Web Mercator's 85 degrees).</summary>
    public async Task<IReadOnlyList<MapTile>> TilesAsync(LatLonBox box, Func<string, IRangeSource> open, CancellationToken ct)
    {
        const double limit = 85.0;
        if (box.LatMin > limit || box.LatMax < -limit) return [];
        int n = 1 << Zoom;
        int y0 = Row(Math.Min(box.LatMax, limit)), y1 = Row(Math.Max(box.LatMin, -limit));
        int x0 = (int)Math.Floor((box.LonMin + 180) / 360 * n), x1 = (int)Math.Floor((box.LonMax + 180) / 360 * n);
        if ((long)(x1 - x0 + 1) * (y1 - y0 + 1) > 400) throw new ArgumentException($"{box} is too large for zoom {Zoom} tiles", nameof(box));
        var tasks = new List<Task<MapTile>>();
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
                tasks.Add(TileAsync((x % n + n) % n, y, open, ct));
        return await Task.WhenAll(tasks);

        int Row(double lat) => Math.Clamp((int)Math.Floor((1 - Math.Asinh(Math.Tan(lat * Math.PI / 180)) / Math.PI) / 2 * n), 0, n - 1);
    }

    public Task<MapTile> TileAsync(int x, int y, Func<string, IRangeSource> open, CancellationToken ct)
    {
        if (_tiles.Count > keepTiles) _tiles.Clear();
        var lazy = _tiles.GetOrAdd((x, y), _ => new Lazy<Task<MapTile>>(() => LoadAsync(x, y, open)));
        var t = lazy.Value;
        if (t.IsFaulted || t.IsCanceled) _tiles.TryRemove(new KeyValuePair<(int, int), Lazy<Task<MapTile>>>((x, y), lazy));
        return t.WaitAsync(ct);
    }

    private async Task<MapTile> LoadAsync(int x, int y, Func<string, IRangeSource> open)
    {
        try
        {
            var (archive, url) = await ArchiveAsync(open);
            byte[]? bytes = await archive.ReadTileAsync(open(url), Zoom, x, y);
            if (bytes == null) return new MapTile(Zoom, x, y, 4096, []);
            var (extent, features) = VectorTile.Decode(bytes, layer, keep);
            return new MapTile(Zoom, x, y, extent, features);
        }
        catch (SourceUnavailableException e) when (e.Permanent)
        {
            // The whole archive is gone (a release went offline), which says nothing about this place: look again later.
            _archive = null;
            _release = null;
            throw new SourceUnavailableException(e.Id, false, "map archive not found: " + e.Message, e);
        }
    }

    private async Task<(PmTiles Archive, string Url)> ArchiveAsync(Func<string, IRangeSource> open)
    {
        if (_archive is { } ready) return ready;
        await _gate.WaitAsync();
        try
        {
            if (_archive is { } made) return made;
            string folder = root ?? OvertureRoot + await ReleaseAsync() + "/";
            string url = folder.TrimEnd('/') + "/" + theme + ".pmtiles";
            var opened = (await PmTiles.OpenAsync(open(url)), url);
            _archive = opened;
            return opened;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Overture's newest release, asked once a session.</summary>
    private static async Task<string> ReleaseAsync()
    {
        if (_release is { } known) return known;
        await ReleaseGate.WaitAsync();
        try
        {
            if (_release is { } made) return made;
            using var doc = JsonDocument.Parse(await Get(CatalogUrl, CancellationToken.None));
            string latest = doc.RootElement.GetProperty("latest").GetString() ?? "";
            // It becomes part of an address, so only the documented form is taken.
            if (!System.Text.RegularExpressions.Regex.IsMatch(latest, @"^\d{4}-\d{2}-\d{2}\.\d+$")) throw new InvalidDataException($"unexpected release name '{latest}'");
            return _release = latest;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or JsonException or KeyNotFoundException or InvalidDataException)
        {
            throw new SourceUnavailableException(CatalogUrl, false, "no Overture release: " + e.Message, e);
        }
        finally { ReleaseGate.Release(); }
    }
}
