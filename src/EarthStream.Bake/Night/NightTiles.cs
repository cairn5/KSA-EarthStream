using System.Net;
using EarthStream.Core.Night;

namespace EarthStream.Bake.Night;

/// <summary>
/// NASA's night lights as 512 px grey tiles, from GIBS (no login) and kept as files under the cache root. Fetched whole:
/// the server answers "bad request" to a byte range, so they do not go through <see cref="Net.RangeFetcher"/>.
/// </summary>
/// <param name="folder">Where the tiles are kept.</param>
/// <param name="offline">Asked before each fetch: true = files only.</param>
/// <param name="handler">Test seam; null = the network.</param>
public sealed class NightTiles(string folder, Func<bool> offline, HttpMessageHandler? handler = null) : IDisposable
{
    public const string Group = "night";
    private const string Root = "https://gibs.earthdata.nasa.gov/wmts/epsg4326/best/VIIRS_Night_Lights/default/2016-01-01/500m/";

    public static string Attribution =>
        "Night lights: NASA Black Marble 2016 (Suomi NPP VIIRS), NASA Earth Observatory, by way of NASA GIBS, part of ESDIS.";

    private readonly HttpClient _http = Client(handler);
    private long _bytes;

    public long BytesFetched => Interlocked.Read(ref _bytes);

    private static HttpClient Client(HttpMessageHandler? handler)
    {
        var http = new HttpClient(handler ?? new SocketsHttpHandler { MaxConnectionsPerServer = 4, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            Timeout = TimeSpan.FromSeconds(45), // the server sometimes takes 15 s for one tile
        };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "EarthStream-mod/0.1");
        return http;
    }

    /// <summary>
    /// A tile's brightness, 0..255 as NASA drew it; null = nothing there (north or south of the map). The column may run
    /// past the date line either way.
    /// </summary>
    /// <exception cref="SourceUnavailableException">Not on disk, and offline or not answered.</exception>
    public async Task<byte[]?> TileAsync(int level, int x, int y, CancellationToken ct = default)
    {
        int round = NightWindow.TilesRound(level);
        x = (x % round + round) % round;
        if (y < 0 || y * 2 >= round) return null;
        string path = Path.Combine(folder, $"{level}_{y}_{x}.png"), url = $"{Root}{level}/{y}/{x}.png";
        if (File.Exists(path))
        {
            try
            {
                return GreyPng.Decode(File.ReadAllBytes(path), NightWindow.TileSize, NightWindow.TileSize);
            }
            catch (InvalidDataException)
            {
                File.Delete(path); // fetch it again
            }
        }
        if (offline()) throw new SourceUnavailableException(url, false, "offline");
        byte[] png;
        try
        {
            using var answer = await _http.GetAsync(url, ct);
            if (answer.StatusCode == HttpStatusCode.NotFound) return null;
            answer.EnsureSuccessStatusCode();
            png = await answer.Content.ReadAsByteArrayAsync(ct);
        }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new SourceUnavailableException(url, false, e.Message, e);
        }
        Interlocked.Add(ref _bytes, png.Length);
        byte[] grey = GreyPng.Decode(png, NightWindow.TileSize, NightWindow.TileSize);
        try
        {
            Directory.CreateDirectory(folder);
            string part = $"{path}.{Guid.NewGuid():N}.part";
            File.WriteAllBytes(part, png);
            File.Move(part, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Not kept (disk full, or the folder is being deleted): the tile itself is good.
        }
        return grey;
    }

    /// <summary>Deletes the kept tiles. Returns the bytes freed.</summary>
    public long Delete()
    {
        if (!Directory.Exists(folder)) return 0;
        long freed = 0;
        foreach (string file in Directory.EnumerateFiles(folder))
        {
            long size = new FileInfo(file).Length;
            File.Delete(file);
            freed += size;
        }
        return freed;
    }

    public void Dispose() => _http.Dispose();
}
