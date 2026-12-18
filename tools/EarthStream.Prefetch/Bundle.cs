using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using EarthStream.Bake;
using EarthStream.Bake.Cache;
using EarthStream.Bake.Heights;
using EarthStream.Bake.Layers;
using EarthStream.Core;
using EarthStream.Core.Heights;
using EarthStream.Core.Packs;

namespace EarthStream.Prefetch;

/// <summary>A launch site whose ground ships with the mod: a square at 5 m, and discs round its launch complexes at the finest level.</summary>
public sealed record GroundSite(string Name, double Lat, double Lon, double HalfM, IReadOnlyList<(string Name, double Lat, double Lon, double RadiusM)> Complexes)
{
    /// <summary>L13 is about 5 m at both sites (4.9 x 5.6 m at the Cape), L15 about 1.3 m: the finest level there is.</summary>
    public const int SquareLevel = 13, ComplexLevel = 15;

    /// <summary>A cropped layer fades out over this far beyond the square, so its edge is a slope and not a step.</summary>
    public const double FadeM = 500;

    public static readonly GroundSite Cape = new("cape", 28.60829876577433, -80.60412690984597, 10_000,
    [
        ("LC-39A", 28.60829876577433, -80.60412690984597, 1000),
        ("LC-39B", 28.62716, -80.62085, 800),
        ("SLC-41", 28.58341, -80.58303, 700),
        ("SLC-40", 28.56197, -80.57718, 700),
        ("SLC-37", 28.53190, -80.56600, 800),
    ]);

    public static readonly GroundSite Starbase = new("starbase", 25.996143841726674, -97.15441574026951, 10_000,
    [
        ("Pads A and B", 25.99640, -97.15600, 1000),
        ("Production site", 25.98770, -97.18650, 900),
    ]);

    private Vec3d Up => CubeMap.LatLonToDirection(Lat, Lon);

    /// <summary>Metres from the square's centre to a point, along the longer of its two sides.</summary>
    public double SquareDistance(Vec3d dir)
    {
        Vec3d up = Up, east = Vec3d.Cross(new Vec3d(0, 0, 1), up).Normalized(), north = Vec3d.Cross(up, east);
        if (Vec3d.Dot(dir, up) <= 0) return double.PositiveInfinity;
        var d = (dir.Normalized() - up) * CubeMap.EarthRadiusMeters;
        return Math.Max(Math.Abs(Vec3d.Dot(d, east)), Math.Abs(Vec3d.Dot(d, north)));
    }

    /// <summary>The pages that hold the square (to <see cref="SquareLevel"/>) and the complexes (to <paramref name="maxLevel"/>), and all above them.</summary>
    public IReadOnlyList<PageKey> Pages(int minLevel, int maxLevel, double growM = 0)
    {
        var keys = new HashSet<ulong>();
        void Add(double lat, double lon, double halfM, int level, bool disc)
        {
            if (level < minLevel) return;
            Vec3d up = CubeMap.LatLonToDirection(lat, lon), east = Vec3d.Cross(new Vec3d(0, 0, 1), up).Normalized(), north = Vec3d.Cross(up, east);
            // A page is never smaller than 0.4 of one at a face's centre.
            double step = 0.2 * CubeMap.TexelSizeAtFaceCentre(level) * PageLayout.PayloadSize;
            int n = (int)Math.Ceiling(halfM / step);
            for (int j = -n; j <= n; j++)
            for (int i = -n; i <= n; i++)
            {
                double e = halfM * i / n, s = halfM * j / n;
                if (disc && e * e + s * s > halfM * halfM) continue;
                var key = PageKey.FromDirection(up + (east * e + north * s) / CubeMap.EarthRadiusMeters, level);
                for (int l = level; l >= minLevel; l--) keys.Add(key.AncestorAt(l).Value);
            }
        }
        Add(Lat, Lon, HalfM + growM, Math.Min(SquareLevel, maxLevel), false);
        if (maxLevel > SquareLevel)
            foreach (var c in Complexes) Add(c.Lat, c.Lon, c.RadiusM, Math.Min(ComplexLevel, maxLevel), true);
        return [.. keys.Select(PageKey.FromValue).OrderBy(k => k.Level).ThenBy(k => k.Value)];
    }
}

/// <summary>
/// <c>prefetch bundle</c>: the ground of the launch sites as it ships with the mod (<see cref="BundledGround"/>). The Cape's are the
/// very pages the game would bake for itself, so nothing moves when it streams finer ones beside them. Starbase's are cut from the
/// hand-made layer.
/// </summary>
public static class Bundle
{
    public const string Usage = """
        prefetch bundle --site cape --out <mod>\Ground --cache-root <dir> [--local <dir or tile.tif=file>]... [--game-dir <dir>]
        prefetch bundle --site starbase --out <mod>\Ground --layer <pyramid>\starbase_heights
        --cache-root: a folder of its own for what is fetched, never the game's cache. --local: lidar tiles already on disk.
        """;

    private sealed class Context(Func<string, IRangeSource> open) : IBakeContext
    {
        public IRangeSource Open(string urlOrPath) => open(urlOrPath);

        public Task<BakedPage?> GetPageAsync(string layerName, PageKey key, CancellationToken ct) =>
            throw new NotSupportedException($"a height page asked for a page of {layerName}");
    }

    public static async Task<int> RunAsync(string[] args, string defaultGameDir, TextWriter output, CancellationToken ct)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var local = new List<string>();
        for (int i = 0; i < args.Length; i += 2)
        {
            if (args[i] is not ("--site" or "--out" or "--cache-root" or "--local" or "--game-dir" or "--layer") || i + 1 >= args.Length)
                throw new UsageException($"bundle: cannot use '{args[i]}'\n{Usage}");
            if (args[i] == "--local") local.Add(args[i + 1]);
            else values[args[i]] = args[i + 1];
        }
        string Need(string name) => values.GetValueOrDefault(name) ?? throw new UsageException($"bundle needs {name}\n{Usage}");
        GroundSite site = Need("--site") switch
        {
            "cape" => GroundSite.Cape,
            "starbase" => GroundSite.Starbase,
            var s => throw new UsageException($"unknown site '{s}' (cape, starbase)"),
        };
        string to = Path.Combine(Path.GetFullPath(Need("--out")), site.Name);
        if (values.TryGetValue("--layer", out string? source))
        {
            Crop(site, source, to, output);
            return Cli.ExitOk;
        }

        string map = Path.Combine(values.GetValueOrDefault("--game-dir") ?? defaultGameDir, StockSea.RelativePath);
        // As the game does: its own height map decides where open water shows.
        WaterRule.DefaultStock = StockSea.TryOpen(map, out string? why) ?? throw new UsageException($"the game's height map could not be read ({why})");
        var files = LocalTiles(local);
        using var cache = OnDemandCache.Open(new OnDemandCacheOptions { Root = Path.GetFullPath(Need("--cache-root")) }, []);
        var opened = new System.Collections.Concurrent.ConcurrentDictionary<string, LocalFileRangeSource>();
        var used = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
        var context = new Context(url =>
        {
            string name = url[(url.LastIndexOf('/') + 1)..];
            if (files.TryGetValue(name, out string? path))
            {
                used[name] = true;
                return opened.GetOrAdd(path, p => new LocalFileRangeSource(p));
            }
            if (url.StartsWith(LidarTiles.Root, StringComparison.Ordinal)) used[name] = false;
            return cache.OpenSource(url.Contains("worldcover", StringComparison.OrdinalIgnoreCase) ? "worldcover" : Glo30Layer.Group, url);
        });
        try
        {
            foreach (IOnDemandLayer layer in (IOnDemandLayer[])[new Glo30Layer(), new Usgs3depLayer()])
                await BakeAsync(site, layer, context, Path.Combine(to, layer.Name), output, ct).ConfigureAwait(false);
        }
        finally
        {
            foreach (var f in opened.Values) f.Dispose();
        }
        foreach (var (name, here) in used.OrderBy(u => u.Key)) output.WriteLine($"  lidar tile {name}: {(here ? "from disk" : "fetched")}");
        return Cli.ExitOk;
    }

    private static Dictionary<string, string> LocalTiles(List<string> local)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string l in local)
        {
            int eq = l.IndexOf('=');
            if (eq > 0) files[l[..eq]] = File.Exists(l[(eq + 1)..]) ? l[(eq + 1)..] : throw new UsageException($"--local: no file {l[(eq + 1)..]}");
            else if (Directory.Exists(l)) foreach (string f in Directory.GetFiles(l, "*.tif")) files[Path.GetFileName(f)] = f;
            else throw new UsageException($"--local: no folder {l}");
        }
        return files;
    }

    private static async Task BakeAsync(GroundSite site, IOnDemandLayer layer, IBakeContext context, string directory, TextWriter output, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var keys = site.Pages(layer.MinLevel, layer.MaxLevel).Where(layer.MayCover).ToList();
        var pages = new System.Collections.Concurrent.ConcurrentBag<PackWriter.Page>();
        await Parallel.ForEachAsync(keys, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, async (key, c) =>
        {
            for (int tries = 1; ; tries++)
            {
                try
                {
                    if (await layer.BakeAsync(key, context, c).ConfigureAwait(false) is { } page)
                        pages.Add(new PackWriter.Page(key, page.IsConstant ? page.Blob : PackFormat.EncodeRgba(page.Rgba, CompressionLevel.SmallestSize), page.IsConstant));
                    return;
                }
                catch (SourceUnavailableException e) when (!e.Permanent && tries < 3)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5 * tries), c).ConfigureAwait(false);
                }
            }
        }).ConfigureAwait(false);
        var info = new LayerInfo
        {
            Name = layer.Name, Kind = LayerInfo.KindHeight, MinLevel = layer.MinLevel, MaxLevel = layer.MaxLevel, Priority = layer.Priority,
            Attribution = layer.Attribution, BuilderVersion = layer.BakeVersion.ToString(CultureInfo.InvariantCulture),
            HeightCoding = new LayerInfo.HeightCodingInfo { Name = HeightCodec.Name, StepM = HeightCodec.StepM, ZeroCode = HeightCodec.ZeroCode },
        };
        Write(directory, info, pages, keys.Count, sw, output);
    }

    /// <summary>Cuts a site out of a hand-made layer: the same heights, the coverage fading out beyond the square.</summary>
    private static void Crop(GroundSite site, string source, string to, TextWriter output)
    {
        var sw = Stopwatch.StartNew();
        using var layer = PackLayer.Open(Path.GetFullPath(source));
        if (layer.Info.Kind != LayerInfo.KindHeight) throw new UsageException($"{source} is not a height layer");
        var pages = new List<PackWriter.Page>();
        var keys = site.Pages(layer.Info.MinLevel, layer.Info.MaxLevel, GroundSite.FadeM);
        var rgba = new byte[PageLayout.PageBytes];
        foreach (PageKey key in keys)
        {
            if (!layer.HasPage(key)) continue;
            if (layer.Load(key, rgba) != Core.Streaming.PageLoadStatus.Loaded) throw new InvalidDataException($"{source}: {key} does not load");
            bool any = false;
            for (int t = 0; t < PageLayout.PageSize * PageLayout.PageSize; t++)
            {
                double u = (key.X + (t % PageLayout.PageSize - PageLayout.Gutter + 0.5) / PageLayout.PayloadSize) / key.PagesPerEdge;
                double v = (key.Y + (t / PageLayout.PageSize - PageLayout.Gutter + 0.5) / PageLayout.PayloadSize) / key.PagesPerEdge;
                double x = Math.Clamp((site.SquareDistance(CubeMap.FaceUvToDirection(key.Face, u, v)) - site.HalfM) / GroundSite.FadeM, 0, 1);
                var texel = rgba.AsSpan(t * 4, 4);
                uint code = HeightCodec.Read(texel);
                uint cover = (uint)Math.Round(HeightCodec.CoverageCode(code) * (1 - x * x * (3 - 2 * x)));
                any |= cover > 0;
                HeightCodec.Write(texel, cover << HeightCodec.HeightBits | code & HeightCodec.HeightMask);
            }
            // An empty page is kept: a page must have its parent.
            pages.Add(new PackWriter.Page(key, any ? PackFormat.EncodeRgba(rgba, CompressionLevel.SmallestSize) : PackFormat.ConstantBlob(0, 0, 0, 0), !any));
        }
        Write(Path.Combine(to, layer.Info.Name), layer.Info with { Built = null }, pages, keys.Count, sw, output);
    }

    private static void Write(string directory, LayerInfo info, IReadOnlyCollection<PackWriter.Page> pages, int wanted, Stopwatch sw, TextWriter output)
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
        PackWriter.WriteLayer(directory, info, pages);
        using var back = PackLayer.Open(directory);
        foreach (var p in pages)
        {
            if (!back.HasPage(p.Key)) throw new InvalidDataException($"{directory}: {p.Key} was not written ({string.Join("; ", back.Errors)})");
            if (p.Key.Level > info.MinLevel && !back.HasPage(p.Key.Parent)) throw new InvalidDataException($"{directory}: {p.Key} has no parent");
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{info.Name}: {pages.Count} of {wanted} pages ({string.Join(", ", pages.GroupBy(p => p.Key.Level).OrderBy(g => g.Key).Select(g => $"L{g.Key} {g.Count()}"))}), {pages.Sum(p => (long)p.Blob.Length) / 1048576.0:F1} MB, {sw.Elapsed.TotalSeconds:F0} s"));
    }
}
