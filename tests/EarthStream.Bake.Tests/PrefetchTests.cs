using System.Text;
using EarthStream.Bake.Net;
using EarthStream.Core;
using EarthStream.Prefetch;

namespace EarthStream.Bake.Tests;

/// <summary>Prefetch client (section 10.7): page enumeration, argument parsing, dry-run, lock refusal, a run on a fake layer. No network.</summary>
public static class PrefetchTests
{
    private static string TempRoot() => Path.Combine(Path.GetTempPath(), "es-prefetch-" + Guid.NewGuid().ToString("N"));
    private static void Cleanup(string root) { try { Directory.Delete(root, true); } catch (IOException) { } }

    private static PlanLayer Layer(string name, int min, int max, Func<PageKey, bool>? cover = null) =>
        new(name, "g", min, max, cover ?? (k => k.Level >= min && k.Level <= max));

    private static List<PlanEntry> Plan(IReadOnlyList<(double, double)> pts, double km, int min, int max, params PlanLayer[] layers)
    {
        var ranges = layers.Select(l => PagePlan.LevelRange(l, min, max)).ToList();
        return PagePlan.Build(pts, km, layers, ranges);
    }

    private static (double Lat, double Lon) LatLon(Vec3d d)
    {
        var (lat, lon) = CubeMap.DirectionToLatLon(d);
        return (lat, lon);
    }

    /// <summary>Angle in radians from <paramref name="c"/> to the nearest of a dense grid of points on the page (sample spacing returned too).</summary>
    private static (double MinAngle, double Spacing) SampledDistance(PageKey key, Vec3d c, int n = 8)
    {
        double size = 1.0 / key.PagesPerEdge, best = double.MaxValue;
        for (int i = 0; i <= n; i++)
            for (int j = 0; j <= n; j++)
            {
                var d = CubeMap.FaceUvToDirection(key.Face, (key.X + (double)i / n) * size, (key.Y + (double)j / n) * size);
                best = Math.Min(best, Vec3d.AngleBetween(c, d));
            }
        var cap = PageGeometry.GetBounds(key).CapAngle;
        return (best, 2 * cap / n * 1.5);
    }

    // ---- arguments ----

    [Test]
    public static void PrefetchArgsArea()
    {
        var a = Parser.Parse(["area", "--lat", "46.25", "--lon", "-97.15", "--radius-km", "50", "--layers", "s2,aerial", "--dry-run", "--cache-root", @"C:\x"]);
        Assert.Equal(CommandKind.Area, a.Command);
        Assert.Near(46.25, a.Points[0].Lat, 1e-12);
        Assert.Near(-97.15, a.Points[0].Lon, 1e-12);
        Assert.Near(50, a.RadiusKm, 1e-12);
        Assert.Equal(5, a.MinLevel);
        Assert.Equal(12, a.MaxLevel);
        Assert.False(a.MaxLevelGiven);
        Assert.True(a.DryRun);
        Assert.Equal(2, a.Layers.Count);
        Assert.Equal(@"C:\x", a.CacheRoot);

        var b = Parser.Parse(["area", "--lat=1", "--lon=200", "--radius-km=2", "--max-level=14", "--min-level=8"]);
        Assert.True(b.MaxLevelGiven);
        Assert.Equal(14, b.MaxLevel);
        Assert.Equal(8, b.MinLevel);
        Assert.Near(-160, b.Points[0].Lon, 1e-12); // 200 E is 160 W
        Assert.Equal(LayerChoice.S2, b.Layers.Single());
    }

    [Test]
    public static void PrefetchArgsRoute()
    {
        var a = Parser.Parse(["route", "--points", "46.2,6.1; 47,8;-33.5,151.2", "--corridor-km", "5", "--max-level", "11"]);
        Assert.Equal(CommandKind.Route, a.Command);
        Assert.Equal(3, a.Points.Count);
        Assert.Near(-33.5, a.Points[2].Lat, 1e-12);
        Assert.Near(5, a.RadiusKm, 1e-12);
        Assert.Equal(11, a.MaxLevel);
    }

    [Test]
    public static void PrefetchArgsStatusAndDelete()
    {
        Assert.Equal(CommandKind.Status, Parser.Parse(["status", "--cache-root", "x"]).Command);
        var d = Parser.Parse(["delete", "--group", "AERIALS"]);
        Assert.Equal("aerials", d.Group);
        Assert.Equal("worldcover", Parser.Parse(["delete", "--group", "worldcover"]).Group);
        Assert.Equal("all", Parser.Parse(["delete", "--group", "all"]).Group);
        Assert.Equal("vegetation", Parser.Parse(["delete", "--group", "Vegetation"]).Group);
        var v = Parser.Parse(["area", "--lat", "28.6", "--lon", "-80.6", "--radius-km", "2", "--layers", "trees,s2"]);
        Assert.Equal(LayerChoice.Vegetation, v.Layers[0]);
        Assert.Equal(LayerChoice.S2, v.Layers[1]);
        Assert.Near(1.0, Estimate.NetworkMb("ondemand_vegetation", 13), 1e-9);
    }

    [Test]
    public static void PrefetchArgsErrors()
    {
        string[][] bad =
        [
            [], ["frobnicate"], ["area"], ["area", "--lat", "46", "--lon", "6"], ["area", "--lat", "95", "--lon", "6", "--radius-km", "1"],
            ["area", "--lat", "x", "--lon", "6", "--radius-km", "1"], ["area", "--lat", "1", "--lon", "6", "--radius-km", "0"],
            ["area", "--lat", "1", "--lon", "6", "--radius-km", "1", "--min-level", "9", "--max-level", "8"],
            ["area", "--lat", "1", "--lon", "6", "--radius-km", "1", "--layers", "s3"],
            ["area", "--lat", "1", "--lon", "6", "--radius-km", "1", "--bogus", "1"],
            ["area", "--lat", "1", "--lon", "6", "--radius-km", "1", "--lat", "2"],
            ["area", "--lat", "1", "--lon", "6", "--radius-km", "1", "--points", "1,2"],
            ["area", "--lat", "1", "--lon"],
            ["route", "--points", "1,2;3", "--corridor-km", "1"], ["route", "--points", "1,2;3,4"], ["route", "--corridor-km", "1"],
            ["delete"], ["delete", "--group", "pages"], ["status", "--dry-run"],
        ];
        foreach (var args in bad)
        {
            var ex = Assert.Throws<UsageException>(() => Parser.Parse(args));
            Assert.True(ex.Message.Length > 0);
        }
    }

    [Test]
    public static void PrefetchModTomlSettings()
    {
        var s = ModSettings.Parse("""
            [EarthStream]
            dataRoot = 'E:\KSAData'   # comment
            cacheRoot = ""
            cacheMaxGB = 7.5
            bakeThreads = 3
            """);
        Assert.Equal(@"E:\KSAData", s.DataRoot);
        string shared = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EarthStream", "cache");
        Assert.Equal(shared, s.CacheRootPath);
        Assert.Near(7.5, s.CacheMaxGB, 1e-12);
        Assert.Equal(3, s.BakeThreads);
        Assert.Equal(6, s.FetchConcurrency);
        var t = ModSettings.Parse("dataRoot = \"D:\\\\Data\"\ncacheRoot = 'F:\\c'\n");
        Assert.Equal(@"D:\Data", t.DataRoot);
        Assert.Equal(@"F:\c", t.CacheRootPath);
        Assert.Equal(shared, new ModSettings().CacheRootPath);
        Assert.Equal(shared, ModPaths.CacheRoot(TempRoot(), " "));
        Assert.Equal(shared, ModPaths.CacheRoot(TempRoot(), null));
    }

    [Test]
    public static void PrefetchUsesTheProfilesLocalOverride()
    {
        string root = TempRoot();
        Directory.CreateDirectory(root);
        try
        {
            string file = Path.Combine(root, "mod.toml");
            File.WriteAllText(file, "[EarthStream]\ncacheRoot = 'profile-cache'");
            Assert.Equal(Path.Combine(root, "profile-cache"), ModSettings.Load(file).CacheRootPath);
            File.WriteAllText(Path.Combine(root, "mod.local.toml"), "[EarthStream]\ncacheRoot = 'private'");
            Assert.Equal(Path.Combine(root, "private"), ModSettings.Load(file).CacheRootPath);
        }
        finally { Cleanup(root); }
    }

    // ---- enumeration ----

    [Test]
    public static void PrefetchAreaCountsOrderAndNoDuplicates()
    {
        var s2 = Layer("s2", 5, 12);
        var plan = Plan([(46.25, 6.15)], 2, 5, 12, s2);
        Assert.Equal(plan.Count, plan.Select(e => (e.Layer, e.Key.Value)).Distinct().Count());
        // Coarse first: levels never decrease.
        for (int i = 1; i < plan.Count; i++) Assert.True(plan[i].Key.Level >= plan[i - 1].Key.Level, "coarse first");
        var perLevel = plan.GroupBy(e => e.Key.Level).ToDictionary(g => g.Key, g => g.Count());
        for (int lv = 5; lv <= 12; lv++) Assert.True(perLevel.ContainsKey(lv), $"level {lv} present");
        Assert.Equal(1, perLevel[5]);
        Assert.AtMost(9, perLevel[12]); // a 2 km circle against pages of about 2-3 km
        // Growing radius never loses pages.
        var bigger = Plan([(46.25, 6.15)], 20, 5, 12, s2);
        var set = bigger.Select(e => e.Key.Value).ToHashSet();
        Assert.True(plan.All(e => set.Contains(e.Key.Value)));
        Assert.True(bigger.Count(e => e.Key.Level == 12) > perLevel[12]);
    }

    [Test]
    public static void PrefetchAreaCoverageAndTightness()
    {
        // Every point inside the circle falls in a listed page; every listed page reaches the circle (by dense sampling).
        var centre = (Lat: 46.25, Lon: 6.15);
        double km = 12;
        double r = km * 1000 / CubeMap.EarthRadiusMeters;
        var layer = Layer("s2", 5, 12);
        var plan = Plan([centre], km, 5, 12, layer);
        var c = CubeMap.LatLonToDirection(centre.Lat, centre.Lon);
        var rng = new Random(7);
        for (int level = 5; level <= 12; level++)
        {
            var set = plan.Where(e => e.Key.Level == level).Select(e => e.Key.Value).ToHashSet();
            for (int n = 0; n < 400; n++)
            {
                double ang = r * Math.Sqrt(rng.NextDouble()) * 0.999, az = rng.NextDouble() * 2 * Math.PI;
                var d = Offset(c, ang, az);
                Assert.True(set.Contains(PageKey.FromDirection(d, level).Value), $"L{level} page of an interior point listed");
            }
            foreach (var e in plan.Where(e => e.Key.Level == level))
            {
                var (min, spacing) = SampledDistance(e.Key, c, 12);
                Assert.AtMost(r + spacing, min, $"{e.Key} reaches the circle");
            }
        }
    }

    [Test]
    public static void PrefetchAreaMatchesBruteForceAtL6()
    {
        // The whole cube at L6 with a big circle that crosses face edges and a cube corner.
        var layer = Layer("s2", 6, 6);
        var centre = (Lat: 35.26, Lon: 45.0); // near a cube corner direction (1,1,1)
        double km = 2500;
        double r = km * 1000 / CubeMap.EarthRadiusMeters;
        var plan = Plan([centre], km, 6, 6, layer);
        var set = plan.Select(e => e.Key.Value).ToHashSet();
        var c = CubeMap.LatLonToDirection(centre.Lat, centre.Lon);
        int checkedPages = 0;
        for (int face = 0; face < 6; face++)
            for (int y = 0; y < 64; y++)
                for (int x = 0; x < 64; x++)
                {
                    var key = new PageKey(face, 6, x, y);
                    var (min, spacing) = SampledDistance(key, c, 8);
                    bool listed = set.Contains(key.Value);
                    if (min <= r - spacing) { Assert.True(listed, $"{key} clearly inside must be listed"); checkedPages++; }
                    else if (min > r + spacing) Assert.False(listed, $"{key} clearly outside must not be listed");
                }
        Assert.True(checkedPages > 1000, "the circle holds many pages");
        Assert.True(plan.Select(e => e.Key.Face).Distinct().Count() == 3, "a circle at a cube corner spans three faces");
    }

    private static Vec3d Offset(Vec3d c, double angle, double azimuth)
    {
        // A point `angle` radians from c in direction `azimuth` (0 = towards +Z).
        var east = Vec3d.Cross(new Vec3d(0, 0, 1), c);
        if (east.Length < 1e-9) east = new Vec3d(0, 1, 0);
        east = east.Normalized();
        var north = Vec3d.Cross(c, east).Normalized();
        var dir = north * Math.Cos(azimuth) + east * Math.Sin(azimuth);
        return (c * Math.Cos(angle) + dir * Math.Sin(angle)).Normalized();
    }

    [Test]
    public static void PrefetchRouteCoverageAndOrder()
    {
        var pts = new (double, double)[] { (46.2, 6.1), (46.6, 7.4), (47.4, 8.5) };
        double km = 3;
        var layer = Layer("s2", 5, 12);
        var plan = Plan(pts, km, 5, 12, layer);
        Assert.Equal(plan.Count, plan.Select(e => e.Key.Value).Distinct().Count());
        for (int i = 1; i < plan.Count; i++) Assert.True(plan[i].Key.Level >= plan[i - 1].Key.Level, "coarse first");
        var a = CubeMap.LatLonToDirection(pts[0].Item1, pts[0].Item2);
        var b = CubeMap.LatLonToDirection(pts[1].Item1, pts[1].Item2);
        var c = CubeMap.LatLonToDirection(pts[2].Item1, pts[2].Item2);
        double r = km * 1000 / CubeMap.EarthRadiusMeters;
        for (int level = 5; level <= 12; level++)
        {
            var set = plan.Where(e => e.Key.Level == level).Select(e => e.Key.Value).ToHashSet();
            foreach (var (p, q) in new[] { (a, b), (b, c) })
                for (int i = 0; i <= 300; i++)
                {
                    var on = Slerp(p, q, i / 300.0);
                    Assert.True(set.Contains(PageKey.FromDirection(on, level).Value), $"L{level} page on the route listed");
                    // A point just inside the corridor edge, to the side.
                    var tangent = Vec3d.Cross(Vec3d.Cross(p, q), on).Normalized();
                    var side = (on * Math.Cos(r * 0.95) + tangent * Math.Sin(r * 0.95)).Normalized();
                    Assert.True(set.Contains(PageKey.FromDirection(side, level).Value), $"L{level} page beside the route listed");
                }
        }
        // Earlier along the route first within a level (order is km along the route).
        var l12 = plan.Where(e => e.Key.Level == 12).ToList();
        for (int i = 1; i < l12.Count; i++) Assert.True(l12[i].OrderKm >= l12[i - 1].OrderKm);
        Assert.True(l12[^1].OrderKm > 150, "the route is about 190 km");
        // More pages than the area of one point of it, fewer than a circle round the whole thing.
        Assert.True(l12.Count > Plan([(46.2, 6.1)], km, 12, 12, layer).Count * 10);
    }

    private static Vec3d Slerp(Vec3d a, Vec3d b, double t)
    {
        double w = Vec3d.AngleBetween(a, b);
        if (w < 1e-12) return a;
        return ((a * Math.Sin((1 - t) * w) + b * Math.Sin(t * w)) / Math.Sin(w)).Normalized();
    }

    [Test]
    public static void PrefetchRouteAcrossFaceEdgeAndAntimeridian()
    {
        var layer = Layer("s2", 5, 9);
        foreach (var pts in new[] { new (double, double)[] { (0, -50), (0, 50) }, new (double, double)[] { (10, 179), (10, -179) }, new (double, double)[] { (80, 0), (80, 180) } })
        {
            var plan = Plan(pts, 20, 5, 9, layer);
            Assert.Equal(plan.Count, plan.Select(e => e.Key.Value).Distinct().Count());
            var a = CubeMap.LatLonToDirection(pts[0].Item1, pts[0].Item2);
            var b = CubeMap.LatLonToDirection(pts[1].Item1, pts[1].Item2);
            for (int level = 5; level <= 9; level++)
            {
                var set = plan.Where(e => e.Key.Level == level).Select(e => e.Key.Value).ToHashSet();
                for (int i = 0; i <= 200; i++)
                    Assert.True(set.Contains(PageKey.FromDirection(Slerp(a, b, i / 200.0), level).Value), "route point covered");
            }
        }
    }

    [Test]
    public static void PrefetchSinglePointRouteEqualsArea()
    {
        var layer = Layer("s2", 8, 10);
        var one = Plan([(10.0, 20.0)], 7, 8, 10, layer);
        var two = Plan([(10.0, 20.0), (10.0, 20.0)], 7, 8, 10, layer);
        Assert.True(one.Select(e => e.Key.Value).OrderBy(v => v).SequenceEqual(two.Select(e => e.Key.Value).OrderBy(v => v)));
    }

    [Test]
    public static void PrefetchLayerRangesAndCoverPruning()
    {
        var s2 = Layer("s2", 5, 12);
        // An aerial-like layer: levels 11..18 and only east of 6.0 E.
        var aerial = Layer("aerial", 11, 18, k =>
        {
            if (k.Level < 11) return false;
            var (_, lon) = LatLon(PageGeometry.GetBounds(k).CentreDirection);
            return lon > 6.0;
        });
        var layers = new[] { s2, aerial };
        var ranges = new (int, int)?[] { PagePlan.LevelRange(s2, 5, 12), PagePlan.LevelRange(aerial, 5, 14) };
        Assert.Equal(11, ranges[1]!.Value.Item1);
        Assert.Equal(14, ranges[1]!.Value.Item2);
        var plan = PagePlan.Build([(46.25, 6.15)], 5, layers, ranges);
        Assert.True(plan.Where(e => e.Layer == 0).All(e => e.Key.Level is >= 5 and <= 12));
        Assert.True(plan.Where(e => e.Layer == 1).All(e => e.Key.Level is >= 11 and <= 14));
        Assert.True(plan.Any(e => e.Layer == 1 && e.Key.Level == 14));
        // Within a level, S2 pages come before aerial pages.
        for (int i = 1; i < plan.Count; i++)
            Assert.True((plan[i].Key.Level, plan[i].Layer).CompareTo((plan[i - 1].Key.Level, plan[i - 1].Layer)) >= 0);
        Assert.True(PagePlan.LevelRange(aerial, 5, 10) == null);
        // The cover test prunes: the same circle far west of 6 E gets no aerial pages.
        var west = PagePlan.Build([(46.25, 3.0)], 5, layers, ranges);
        Assert.False(west.Any(e => e.Layer == 1));
    }

    // ---- estimates and dry run ----

    [Test]
    public static void PrefetchEstimateReport()
    {
        var layer = new PlanLayer("ondemand_s2", "worldcover", 5, 12, _ => true);
        var plan = Plan([(46.25, 6.15)], 30, 5, 12, layer);
        string text = Estimate.Report([layer], plan, null, 20L << 30, 0, out bool exceeds, out double net, out double disk);
        Assert.False(exceeds);
        double expect = plan.Sum(e => Estimate.S2NetworkMb(e.Key.Level));
        Assert.Near(expect, net, 1e-6);
        Assert.Near(plan.Count * Estimate.S2DiskKb / 1024.0, disk, 1e-6);
        Assert.True(text.Contains("L12") && text.Contains("total"));
        Estimate.Report([layer], plan, null, 1L << 20, 0, out bool tiny, out _, out _);
        Assert.True(tiny, "a 1 MB cap is exceeded");
        string warn = Estimate.Report([layer], plan, null, 1L << 20, 0, out _, out _, out _);
        Assert.True(warn.Contains("WARNING") && warn.Contains("cap"));
        // Pages already cached cost nothing.
        Estimate.Report([layer], plan, _ => true, 20L << 30, 0, out _, out double none, out _);
        Assert.Near(0, none, 1e-9);
        Assert.Near(2.1, Estimate.S2NetworkMb(5), 1e-9);
        Assert.Near(1.22, Estimate.S2NetworkMb(12), 1e-9);
    }

    private static (int Exit, string Out, string Err) Run(string[] args, CancellationToken ct = default, Cli.Hooks? hooks = null)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        int code = Cli.RunAsync(args, o, e, ct, hooks).GetAwaiter().GetResult();
        return (code, o.ToString(), e.ToString());
    }

    [Test]
    public static void PrefetchDryRunPrintsCountsAndTouchesNothing()
    {
        string root = TempRoot();
        try
        {
            var (code, text, err) = Run(["area", "--lat", "46.25", "--lon", "6.15", "--radius-km", "10", "--max-level", "11", "--dry-run", "--cache-root", root]);
            Assert.Equal(0, code, err);
            Assert.True(text.Contains("ondemand_s2") && text.Contains("L5") && text.Contains("L11") && !text.Contains("L12 "), text);
            Assert.True(text.Contains("est. fetch MB") && text.Contains("total"), text);
            Assert.False(Directory.Exists(root), "a dry run creates nothing");
            // The default layer list is Sentinel-2 only, aerials only with --layers.
            Assert.False(text.Contains("ondemand_aerial"));
            var (code2, text2, err2) = Run(["area", "--lat", "46.25", "--lon", "6.15", "--radius-km", "3", "--layers", "s2,aerial", "--dry-run", "--cache-root", root]);
            Assert.Equal(0, code2, err2);
            Assert.True(text2.Contains("ondemand_aerial"), text2);
            Assert.True(text2.Contains("L16") && !text2.Contains("L17"), "aerials stop at 16 unless --max-level is given\n" + text2);
        }
        finally { Cleanup(root); }
    }

    [Test]
    public static void PrefetchDryRunWarnsAboutCap()
    {
        string root = TempRoot();
        try
        {
            var (code, text, _) = Run(["area", "--lat", "46.25", "--lon", "6.15", "--radius-km", "100", "--dry-run", "--cache-root", root, "--cache-max-gb", "0.01"]);
            Assert.Equal(0, code);
            Assert.True(text.Contains("WARNING"), text);
        }
        finally { Cleanup(root); }
    }

    [Test]
    public static void PrefetchUsageErrorExitsOne()
    {
        var (code, _, err) = Run(["area", "--lat", "46"]);
        Assert.Equal(Cli.ExitUsage, code);
        Assert.True(err.Contains("error:") && err.Contains("prefetch area"));
    }

    // ---- lock ----

    [Test]
    public static void PrefetchRefusesWhenCacheIsLocked()
    {
        string root = TempRoot();
        try
        {
            using (var held = CacheRootLock.Acquire(root)) // what the game (or another prefetch run) holds
            {
                // A layer of its own, so that the test does not need the installed game's height map.
                var hooks = new Cli.Hooks { Layers = () => [new FakeLayer("ondemand_s2", "worldcover")] };
                var (code, _, err) = Run(["area", "--lat", "46.25", "--lon", "6.15", "--radius-km", "2", "--max-level", "6", "--cache-root", root], hooks: hooks);
                Assert.Equal(Cli.ExitLocked, code);
                Assert.True(err.Contains("in use by another process"), err);
                Assert.True(err.Contains("game"), err);

                var (dcode, _, derr) = Run(["delete", "--group", "all", "--cache-root", root]);
                Assert.Equal(Cli.ExitLocked, dcode);
                Assert.True(derr.Contains("in use"), derr);

                // Status only reads: it works and says who holds the root.
                var (scode, stext, _) = Run(["status", "--cache-root", root]);
                Assert.Equal(0, scode);
                Assert.True(stext.Contains("in use by another EarthStream process"), stext);
            }
            // Released: the same command now gets in (and, with no layers' network, is only checked as far as the lock).
            var (code2, text2, err2) = Run(["status", "--cache-root", root]);
            Assert.Equal(0, code2, err2);
            Assert.False(text2.Contains("in use"));
        }
        finally { Cleanup(root); }
    }

    [Test]
    public static void PrefetchRefusesToBakeWithoutTheGamesHeightMap()
    {
        // Its pages would carry another version than the game's, and the game deletes those.
        string root = TempRoot();
        try
        {
            var (code, _, err) = Run(["area", "--lat", "46.25", "--lon", "6.15", "--radius-km", "1", "--cache-root", root, "--game-dir", root]);
            Assert.Equal(Cli.ExitUsage, code);
            Assert.True(err.Contains("--game-dir"), err);
            Assert.False(Directory.Exists(Path.Combine(root, "pages")), "nothing was baked");
        }
        finally { Cleanup(root); }
    }

    [Test]
    public static void PrefetchHoldsTheLockWhileRunning()
    {
        string root = TempRoot();
        try
        {
            var layer = new FakeLayer("ondemand_s2", "worldcover");
            layer.Gate = new ManualResetEventSlim(false);
            using var cts = new CancellationTokenSource();
            var o = new StringWriter();
            var run = Task.Run(() => Cli.RunAsync(["area", "--lat", "10", "--lon", "10", "--radius-km", "5", "--max-level", "7", "--cache-root", root], o, new StringWriter(), cts.Token,
                new Cli.Hooks { Layers = () => [layer], ProgressEvery = TimeSpan.FromMilliseconds(50) }));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!CacheInspector.IsLocked(root) && sw.Elapsed < TimeSpan.FromSeconds(10)) Thread.Sleep(10);
            Assert.True(CacheInspector.IsLocked(root), "the run holds the lock");
            Assert.Throws<CacheLockedException>(() => CacheRootLock.Acquire(root).Dispose());
            cts.Cancel();
            layer.Gate.Set();
            Assert.Equal(Cli.ExitStopped, run.GetAwaiter().GetResult());
            Assert.False(CacheInspector.IsLocked(root), "released after the stop");
        }
        finally { Cleanup(root); }
    }

    // ---- a run on a fake layer (no network) ----

    [Test]
    public static void PrefetchRunBakesThenResumesFromCache()
    {
        string root = TempRoot();
        try
        {
            string[] args = ["area", "--lat", "10", "--lon", "10", "--radius-km", "8", "--max-level", "9", "--cache-root", root, "--threads", "1"];
            var layer = new FakeLayer("ondemand_s2", "worldcover");
            var hooks = new Cli.Hooks { Layers = () => [layer], ProgressEvery = TimeSpan.FromMilliseconds(100) };
            var plan = Plan([(10.0, 10.0)], 8, 5, 9, Layer("ondemand_s2", 5, 12));
            var (code, text, err) = Run(args, default, hooks);
            Assert.Equal(0, code, err + text);
            Assert.Equal(plan.Count, layer.Baked.Count);
            var order = layer.Baked.Select(k => k.Level).ToList();
            Assert.True(order.SequenceEqual(order.OrderBy(l => l)), "one worker bakes strictly coarse first");
            var stats = CacheInspector.Scan(root);
            Assert.Equal(plan.Count, stats.Sum(s => s.Pages));
            Assert.True(text.Contains("pages/s") || text.Contains("finished"), text);

            // A rerun finds everything cached and bakes nothing.
            var again = new FakeLayer("ondemand_s2", "worldcover");
            var (code2, text2, err2) = Run(args, default, new Cli.Hooks { Layers = () => [again] });
            Assert.Equal(0, code2, err2);
            Assert.Equal(0, again.Baked.Count);
            Assert.True(text2.Contains($"{plan.Count} already cached"), text2);

            // status lists the levels; delete removes them like the in-game button.
            var (_, st, _) = Run(["status", "--cache-root", root]);
            Assert.True(st.Contains("ondemand_s2") && st.Contains("L9"), st);
            var (dcode, dtext, derr) = Run(["delete", "--group", "worldcover", "--cache-root", root], default, new Cli.Hooks { Layers = () => [again] });
            Assert.Equal(0, code2 + dcode, derr);
            Assert.True(dtext.Contains("deleted worldcover"), dtext);
            Assert.Equal(0, CacheInspector.Scan(root).Sum(s => s.Pages));
        }
        finally { Cleanup(root); }
    }

    /// <summary>A layer whose pages are 200 KB each, to reach a small cap.</summary>
    private sealed class BigPageLayer : EarthStream.Bake.Layers.IOnDemandLayer
    {
        public string Name => "ondemand_s2";
        public string CacheGroup => "worldcover";
        public int MinLevel => 5;
        public int MaxLevel => 12;
        public int Priority => 50;
        public string Attribution => "test";
        public int BakeVersion => 1;
        public bool MayCover(PageKey key) => true;
        public Task<EarthStream.Bake.Layers.BakedPage?> BakeAsync(PageKey key, EarthStream.Bake.Layers.IBakeContext context, CancellationToken ct) =>
            Task.FromResult<EarthStream.Bake.Layers.BakedPage?>(new EarthStream.Bake.Layers.BakedPage(key, [], new byte[200 * 1024], false));
    }

    [Test]
    public static void PrefetchStopsAtCacheCap()
    {
        string root = TempRoot();
        try
        {
            var plan = Plan([(10.0, 10.0)], 40, 5, 9, Layer("ondemand_s2", 5, 12));
            Assert.True(plan.Count * 200 * 1024 > 3L << 20, "the request is bigger than the cap below");
            var (code, text, err) = Run(["area", "--lat", "10", "--lon", "10", "--radius-km", "40", "--max-level", "9", "--cache-root", root, "--cache-max-gb", "0.002", "--threads", "1"],
                default, new Cli.Hooks { Layers = () => [new BigPageLayer()] });
            Assert.Equal(Cli.ExitCap, code, err + text);
            Assert.True(err.Contains("cap"), err);
            long bytes = CacheInspector.Scan(root).Sum(s => s.Bytes);
            Assert.True(bytes > 0 && bytes <= (long)(0.002 * (1L << 30)), $"cache {bytes} stays within the cap");
            Assert.True(text.Contains("WARNING"), "the cap warning is printed before the run");
        }
        finally { Cleanup(root); }
    }

    [Test]
    public static void PrefetchCtrlCStopsCleanly()
    {
        string root = TempRoot();
        try
        {
            var layer = new FakeLayer("ondemand_s2", "worldcover") { Gate = new ManualResetEventSlim(false) };
            using var cts = new CancellationTokenSource();
            cts.CancelAfter(300);
            var (code, text, _) = Run(["area", "--lat", "10", "--lon", "10", "--radius-km", "30", "--max-level", "9", "--cache-root", root, "--threads", "2"],
                cts.Token, new Cli.Hooks { Layers = () => [layer] });
            Assert.Equal(Cli.ExitStopped, code);
            Assert.True(text.Contains("rerun"), text);
            // No half-written files left behind.
            Assert.Equal(0, Directory.Exists(root) ? Directory.EnumerateFiles(root, "*.tmp", SearchOption.AllDirectories).Count() : 0);
        }
        finally { Cleanup(root); }
    }
}
