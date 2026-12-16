using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using EarthStream.Bake.Layers;
using EarthStream.Bake.Net;
using EarthStream.Core;
using EarthStream.Core.Packs;

namespace EarthStream.Bake.Tests;

/// <summary>
/// Support for the on-demand layer tests (section 10.7b): a bake context, and recording / replay of every byte range a
/// bake reads, so the offline tests run the real code on the real bytes without the network.
/// <para>Recordings live in Fixtures/layers/*.esrec (gzip: entries of url, offset, asked length, bytes; plus urls that were
/// missing and text GETs). They are made by <see cref="LayerLiveTests.LayerRecordFixtures"/> (ES_RECORD=1, network).</para>
/// </summary>
internal static class LayerHarness
{
    public static string FixtureDir => Path.Combine(AppContext.BaseDirectory, "Fixtures", "layers");

    /// <summary>The repository root (the folder with EarthStream.slnx), for writing fixtures back into the source tree.</summary>
    public static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "EarthStream.slnx"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    public static byte[] Decode(BakedPage p)
    {
        var rgba = new byte[PageLayout.PageBytes];
        PackFormat.DecodeBlob(p.Blob, p.IsConstant, rgba);
        return rgba;
    }
}

/// <summary>
/// A bake context for tests and previews: files through <see cref="Opener"/>, other layers' pages from fixture pages
/// or baked on demand by the registered layers (memoised), like the real scheduler's dependency rule.
/// </summary>
internal sealed class LayerTestContext(Func<string, IRangeSource> opener) : IBakeContext
{
    private readonly ConcurrentDictionary<(string, ulong), Lazy<Task<BakedPage?>>> _pages = new();

    public Func<string, IRangeSource> Opener { get; } = opener;
    public Dictionary<string, IOnDemandLayer> Layers { get; } = new();

    /// <summary>Pages served as they are (fixtures); a key not here and with no registered layer is "no data".</summary>
    public ConcurrentDictionary<(string, ulong), BakedPage?> Fixed { get; } = new();

    /// <summary>Every dependency page that was asked for (to save as fixtures).</summary>
    public ConcurrentDictionary<(string, ulong), BakedPage?> Served { get; } = new();

    public IRangeSource Open(string urlOrPath) => Opener(urlOrPath);

    public Task<BakedPage?> GetPageAsync(string layerName, PageKey key, CancellationToken ct)
    {
        if (Fixed.TryGetValue((layerName, key.Value), out var fixedPage)) return Task.FromResult(fixedPage);
        if (!Layers.TryGetValue(layerName, out var layer)) return Task.FromResult<BakedPage?>(null);
        var lazy = _pages.GetOrAdd((layerName, key.Value), _ => new Lazy<Task<BakedPage?>>(async () =>
        {
            var p = await layer.BakeAsync(key, this, CancellationToken.None).ConfigureAwait(false);
            Served[(layerName, key.Value)] = p;
            return p;
        }));
        return lazy.Value.WaitAsync(ct);
    }
}

/// <summary>Records reads and missing files of wrapped sources, and text GETs.</summary>
internal sealed class RangeRecorder
{
    private readonly ConcurrentDictionary<(string Url, long Offset, int Length), byte[]> _reads = new();
    private readonly ConcurrentDictionary<string, bool> _missing = new();
    private readonly ConcurrentDictionary<string, string> _texts = new();

    public long Bytes => _reads.Values.Sum(b => (long)b.Length);

    public IRangeSource Wrap(string url, Func<string, IRangeSource> inner)
    {
        IRangeSource src;
        try { src = inner(url); }
        catch (SourceUnavailableException e) when (e.Permanent) { _missing[url] = true; throw; }
        return new Recording(this, src);
    }

    public Func<string, CancellationToken, Task<string>> WrapGet(Func<string, CancellationToken, Task<string>> inner) => async (url, ct) =>
    {
        string s = await inner(url, ct).ConfigureAwait(false);
        _texts[url] = s;
        return s;
    };

    private sealed class Recording(RangeRecorder rec, IRangeSource inner) : IRangeSource
    {
        public string Id => inner.Id;
        public long? Length => inner.Length;

        public async ValueTask<ReadOnlyMemory<byte>> ReadAsync(long offset, int length, CancellationToken ct = default)
        {
            try
            {
                var m = await inner.ReadAsync(offset, length, ct).ConfigureAwait(false);
                rec._reads[(inner.Id, offset, length)] = m.ToArray();
                return m;
            }
            catch (SourceUnavailableException e) when (e.Permanent)
            {
                rec._missing[inner.Id] = true;
                throw;
            }
        }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var fs = File.Create(path);
        using var gz = new GZipStream(fs, CompressionLevel.SmallestSize);
        using var w = new BinaryWriter(gz, Encoding.UTF8);
        w.Write("ESREC1");
        var reads = _reads.OrderBy(k => k.Key.Url, StringComparer.Ordinal).ThenBy(k => k.Key.Offset).ToList();
        w.Write(reads.Count);
        foreach (var (k, v) in reads)
        {
            w.Write(k.Url); w.Write(k.Offset); w.Write(k.Length); w.Write(v.Length); w.Write(v);
        }
        var missing = _missing.Keys.Order(StringComparer.Ordinal).ToList();
        w.Write(missing.Count);
        foreach (var m in missing) w.Write(m);
        var texts = _texts.OrderBy(k => k.Key, StringComparer.Ordinal).ToList();
        w.Write(texts.Count);
        foreach (var (k, v) in texts) { w.Write(k); w.Write(v); }
    }
}

/// <summary>Serves a recording: reads inside a recorded range, missing files as permanent 404s, unknown files likewise.</summary>
internal sealed class RangeReplay
{
    private readonly Dictionary<string, List<(long Offset, byte[] Data)>> _reads = new(StringComparer.Ordinal);
    private readonly HashSet<string> _missing = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _texts = new(StringComparer.Ordinal);

    public RangeReplay(params string[] paths)
    {
        foreach (var path in paths)
        {
            using var fs = File.OpenRead(path);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            using var r = new BinaryReader(gz, Encoding.UTF8);
            if (r.ReadString() != "ESREC1") throw new InvalidDataException(path);
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                string url = r.ReadString(); long off = r.ReadInt64(); r.ReadInt32(); int len = r.ReadInt32(); var data = r.ReadBytes(len);
                if (!_reads.TryGetValue(url, out var list)) _reads[url] = list = [];
                list.Add((off, data));
            }
            n = r.ReadInt32();
            for (int i = 0; i < n; i++) _missing.Add(r.ReadString());
            n = r.ReadInt32();
            for (int i = 0; i < n; i++) _texts[r.ReadString()] = r.ReadString();
        }
    }

    /// <summary>Unrecorded reads asked for (a test should fail on them, not silently see zeros).</summary>
    public ConcurrentBag<string> Misses { get; } = [];

    public IRangeSource Open(string url)
    {
        if (_missing.Contains(url) || !_reads.ContainsKey(url)) throw new SourceUnavailableException(url, true, "HTTP 404 (replay)");
        return new Replay(this, url);
    }

    public Task<string> GetAsync(string url, CancellationToken ct) =>
        _texts.TryGetValue(url, out var s) ? Task.FromResult(s) : throw new HttpRequestException($"not recorded: {url}");

    private sealed class Replay(RangeReplay owner, string url) : IRangeSource
    {
        public string Id => url;
        public long? Length => null;

        public ValueTask<ReadOnlyMemory<byte>> ReadAsync(long offset, int length, CancellationToken ct = default)
        {
            foreach (var (off, data) in owner._reads[url])
            {
                if (offset >= off && offset + length <= off + data.Length)
                    return ValueTask.FromResult<ReadOnlyMemory<byte>>(data.AsMemory((int)(offset - off), length));
                if (offset == off && data.Length < length)
                    return ValueTask.FromResult<ReadOnlyMemory<byte>>(data); // recorded at end of file
            }
            owner.Misses.Add($"{url} @{offset}+{length}");
            throw new SourceUnavailableException(url, false, $"read {offset}+{length} not recorded");
        }
    }
}

/// <summary>Live setup for the opt-in tests: one shared fetcher with a persistent cache (so reruns cost no network).</summary>
internal static class LayerLive
{
    public static string CacheRoot => Environment.GetEnvironmentVariable("ES_CACHE") ?? @"D:\KSAData\cache_test\bake10_7b";

    public static RangeFetcher Fetcher() => new(new RangeFetcherOptions { CacheRoot = CacheRoot, DiskCacheBytes = 8L << 30 });
}

/// <summary>
/// The offline Starbase scenario (Fixtures/layers): a 650 x 440 m crop of NOAA tile 2022_684000e_2877000n at 1 m
/// (served for that tile's URL; every other NOAA tile is missing), the recorded water rule reads, the Sentinel-2 L11
/// page under the ladder window, and the Python layer's L16 page at OLM-A.
/// </summary>
internal static class StarbaseFixture
{
    public const string CropTile = "2022_684000e_2877000n_orthomosaic.tif";

    public static AerialProject Noaa() => new("Noaa14632", "noaa", AerialCatalogueData.Noaa14632.Root, AerialCatalogueData.Noaa14632.Template,
        6343, Geo.DatumShift.Itrf2014ToNad83_2011, 2023.0, new DateTime(2022, 12, 5), 0.25, 3000, 3000, AerialBands.Rgbn, "NOAA (test)", "684000,2877000");

    public static AerialLayer Layer(bool overrides) => new(new AerialCatalogue([Noaa()], overrides ? AerialCatalogueData.Overrides : []));

    public static LayerTestContext Context()
    {
        var replay = new RangeReplay(Path.Combine(LayerHarness.FixtureDir, "water_starbase.esrec"));
        string crop = Path.Combine(LayerHarness.FixtureDir, "noaa14632_684000e_2877000n_crop.gtif");
        var ctx = new LayerTestContext(url => url.EndsWith("/" + CropTile, StringComparison.Ordinal) ? new LocalFileRangeSource(crop) : replay.Open(url));
        foreach (var f in Directory.GetFiles(LayerHarness.FixtureDir, "ondemand_s2_*.espg"))
        {
            var p = Path.GetFileNameWithoutExtension(f).Split('_'); // ondemand s2 f3 L11 x y
            var key = new PageKey(int.Parse(p[2][1..]), int.Parse(p[3][1..]), int.Parse(p[4]), int.Parse(p[5]));
            ctx.Fixed[(Sentinel2Layer.LayerName, key.Value)] = PageFromBlob(key, File.ReadAllBytes(f));
        }
        return ctx;
    }

    public static BakedPage PageFromBlob(PageKey key, byte[] blob)
    {
        bool constant = blob.Length == 4;
        var rgba = new byte[PageLayout.PageBytes];
        PackFormat.DecodeBlob(blob, constant, rgba);
        return new BakedPage(key, rgba, blob, constant);
    }
}
