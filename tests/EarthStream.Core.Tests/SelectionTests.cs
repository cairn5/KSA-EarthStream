using EarthStream.Core.Residency;
using EarthStream.Core.Streaming;

namespace EarthStream.Core.Tests;

public static class SelectionTests
{
    internal static readonly Vec3d Starbase = CubeMap.LatLonToDirection(25.9967, -97.1544);
    internal const double R = CubeMap.EarthRadiusMeters;

    internal static CameraView CameraAbove(Vec3d dir, double altitude) =>
        new(dir.Normalized() * (R + altitude), 70 * Math.PI / 180, 1080);

    private static readonly SelectionSettings Unlimited = new() { MaxPages = 1_000_000 };

    /// <summary>Finest wanted level over the camera's nadir point.</summary>
    private static int FinestAtNadir(WantedSet wanted, Vec3d dir)
    {
        for (int level = 27; level >= 0; level--)
            if (wanted.Contains(PageKey.FromDirection(dir, level))) return level;
        return -1;
    }

    [Test]
    public static void FinerWhenCloserCoarserWhenFarther()
    {
        int previous = int.MaxValue;
        var levels = new List<int>();
        foreach (double alt in new[] { 2.0, 10, 50, 200, 1e3, 5e3, 2e4, 1e5, 4e5, 2e6, 1e7, 4e7 })
        {
            var wanted = new WantedSet();
            PageSelector.SelectFromCamera(CameraAbove(Starbase, alt), Unlimited, null, wanted);
            int finest = FinestAtNadir(wanted, Starbase);
            levels.Add(finest);
            Assert.True(finest <= previous, $"finest level rose from {previous} to {finest} at {alt} m");
            previous = finest;
        }
        Assert.Equal(18, levels[0], "2 m above the pad reaches MaxLevel");
        Assert.AtMost(4, levels[^1], "from 40,000 km the planet is a few pixels of texels");
    }

    /// <summary>Same check at random places and directions: distance alone never makes selection finer.</summary>
    [Test]
    public static void MonotonicAtRandomPlaces()
    {
        var rng = new Random(11);
        for (int i = 0; i < 20; i++)
        {
            var dir = CubeMapTests.RandomDirection(rng);
            int previous = int.MaxValue;
            for (double alt = 5; alt < 5e7; alt *= 4)
            {
                var wanted = new WantedSet();
                PageSelector.SelectFromCamera(CameraAbove(dir, alt), Unlimited, null, wanted);
                int finest = FinestAtNadir(wanted, dir);
                Assert.True(finest <= previous, $"{dir}: finest rose to {finest} at {alt} m");
                previous = finest;
            }
        }
    }

    [Test]
    public static void SelectionIsClosedUnderAncestorsAndMeetsTheError()
    {
        var cam = CameraAbove(Starbase, 300);
        var wanted = new WantedSet();
        double threshold = PageSelector.SelectFromCamera(cam, Unlimited, null, wanted);
        Assert.Equal(1.0, threshold);
        foreach (var (key, priority) in wanted)
        {
            if (key.Level > 0) Assert.True(wanted.Contains(key.Parent), $"{key}'s parent is wanted");
            Assert.Equal(key.Level, priority.Level);
            Assert.Equal(0.0, priority.DueSeconds);
            // A page is refined exactly when its texels are too large on screen.
            bool refined = wanted.Contains(key.Child(0)) || wanted.Contains(key.Child(1)) || wanted.Contains(key.Child(2)) || wanted.Contains(key.Child(3));
            if (refined) Assert.True(priority.ScreenError > 1.0, $"{key} refined at error {priority.ScreenError}");
        }
        // The nadir leaf meets the error target.
        int finest = FinestAtNadir(wanted, Starbase);
        wanted.TryGetPriority(PageKey.FromDirection(Starbase, finest), out var leaf);
        Assert.AtMost(1.0, leaf.ScreenError);
    }

    [Test]
    public static void PagesBehindTheHorizonAreSkipped()
    {
        var cam = CameraAbove(Starbase, 400e3);
        var wanted = new WantedSet();
        PageSelector.SelectFromCamera(cam, Unlimited, null, wanted);
        double horizon = PageSelector.HorizonAngle(R + 400e3, R, 9000);
        foreach (var (key, _) in wanted)
        {
            var b = PageGeometry.GetBounds(key);
            Assert.AtMost(horizon + 1e-12, Vec3d.AngleBetween(Starbase, b.CentreDirection) - b.CapAngle, $"{key} is beyond the horizon");
        }
        Assert.False(wanted.Contains(PageKey.FromDirection(-Starbase, 3)), "antipode not wanted");
    }

    [Test]
    public static void BudgetRelaxesTheThreshold()
    {
        var settings = new SelectionSettings { MaxPages = 150 };
        var wanted = new WantedSet();
        double threshold = PageSelector.SelectFromCamera(CameraAbove(Starbase, 20), settings, null, wanted);
        Assert.AtMost(150, wanted.Count);
        Assert.True(threshold > 1.0, "threshold was relaxed");
        Assert.True(wanted.Count > 100, $"the cut is tight, not a coarse step ({wanted.Count})");

        // The budget cut is exactly a selection at the relaxed threshold (just above it, as the cut is strict).
        var direct = new WantedSet();
        PageSelector.SelectFromCamera(CameraAbove(Starbase, 20), new SelectionSettings { MaxPixelsPerTexel = threshold, MaxPages = 1_000_000 }, null, direct);
        Assert.Equal(direct.Count, wanted.Count);
        foreach (var (k, _) in direct) Assert.True(wanted.Contains(k), $"{k} missing from the budgeted set");
    }

    [Test]
    public static void SelectionStopsWhereDataEnds()
    {
        // Data everywhere to L10, plus L11..L16 only in a box around Starbase.
        var box = PageKey.FromDirection(Starbase, 9);
        var source = new SyntheticSource(16, k => k.Level <= 10 || box.IsAncestorOrSelfOf(k));
        var wanted = new WantedSet();
        PageSelector.SelectFromCamera(CameraAbove(Starbase, 2), Unlimited, source, wanted);
        Assert.Equal(16, FinestAtNadir(wanted, Starbase));
        foreach (var (key, _) in wanted) Assert.True(source.HasPage(key), $"{key} has no data");

        var elsewhere = CubeMap.LatLonToDirection(-30, 20);
        wanted.Clear();
        PageSelector.SelectFromCamera(CameraAbove(elsewhere, 2), Unlimited, source, wanted);
        Assert.Equal(10, FinestAtNadir(wanted, elsewhere));
    }

    /// <summary>
    /// The best-first walk (stutter fix, 15 Dec) picks exactly what the exhaustive walk picked: same pages, same
    /// priorities, same threshold, over random places, altitudes, budgets and data with holes.
    /// </summary>
    [Test]
    public static void BestFirstMatchesTheExhaustiveWalk()
    {
        var rng = new Random(15);
        var holes = new SyntheticSource(18, k => k.Level <= 5 || (k.Value * 0x9E3779B97F4A7C15UL >> 61) != 0);
        int compared = 0;
        foreach (IPageSource? source in new IPageSource?[] { null, holes })
        {
            for (int i = 0; i < 12; i++)
            {
                var dir = CubeMapTests.RandomDirection(rng);
                foreach (double alt in new[] { 3.0, 300, 5e3, 1e5, 3e6 })
                {
                    foreach (int budget in new[] { 0, 1, 7, 150, 640, 4000 })
                    {
                        var settings = new SelectionSettings { MaxPages = budget };
                        var a = new WantedSet();
                        var b = new WantedSet();
                        double ta = PageSelector.SelectFromCamera(CameraAbove(dir, alt), settings, source, a);
                        double tb = PageSelector.SelectFromCameraExhaustive(CameraAbove(dir, alt), settings, source, b);
                        string where = $"{dir} at {alt} m, budget {budget}, {(source == null ? "no catalog" : "holes")}";
                        Assert.Equal(tb, ta, where);
                        Assert.Equal(b.Count, a.Count, where);
                        foreach (var (k, p) in b)
                        {
                            Assert.True(a.Contains(k), $"{where}: {k} missing");
                        }
                        compared++;
                    }
                }
            }
        }
        Assert.Equal(2 * 12 * 5 * 6, compared);
    }

    /// <summary>At 300 m with the default budget the walk looks at a few budgets' worth of pages, not the tree.</summary>
    [Test]
    public static void BestFirstVisitsAboutTheBudget()
    {
        int calls = 0;
        var counting = new SyntheticSource(18, k => { calls++; return true; });
        var settings = new SelectionSettings { MaxPages = 640 };
        var wanted = new WantedSet();
        PageSelector.SelectFromCamera(CameraAbove(Starbase, 300), settings, counting, wanted);
        Assert.AtMost(640, wanted.Count);
        Assert.AtMost(640 * 12, calls, $"{calls} coverage calls");
    }

    /// <summary>Adds a request that must be accepted and returns its main page.</summary>
    private static PageKey Request(ExternalRequest request, IPageSource? source, WantedSet wanted, SelectionSettings? settings = null)
    {
        Assert.True(PageSelector.AddExternalRequest(request, settings ?? new SelectionSettings(), source, wanted, out var key), $"{request} accepted");
        return key;
    }

    [Test]
    public static void ExternalRequestPicksTheRightLevel()
    {
        var wanted = new WantedSet();
        var key = Request(new ExternalRequest(Starbase * 7e6, 0.5, 12.0), null, wanted);
        CubeMap.DirectionToFaceUv(Starbase, out double u, out double v);
        Assert.AtMost(0.5, CubeMap.TexelSize(key.Level, u, v));
        Assert.True(CubeMap.TexelSize(key.Level - 1, u, v) > 0.5);
        Assert.Equal(PageKey.FromDirection(Starbase, key.Level), key);
        Assert.Equal(key.Level + 1, wanted.Count, "the page and its ancestors");
        Assert.True(wanted.TryGetPriority(key.AncestorAt(3), out var p) && p.DueSeconds == 12.0 && p.Level == 3);

        // Clamped to the finest level with data.
        var source = new SyntheticSource(14);
        wanted.Clear();
        Assert.Equal(14, Request(new ExternalRequest(Starbase, 0.1, 0), source, wanted).Level);

        // A footprint adds neighbouring pages.
        wanted.Clear();
        var centre = Request(new ExternalRequest(Starbase, 50, 3, FootprintRadiusMeters: 30_000), null, wanted);
        int sameLevel = 0;
        foreach (var (k, _) in wanted) if (k.Level == centre.Level) sameLevel++;
        Assert.True(sameLevel > 1, $"footprint added neighbours ({sameLevel})");
    }

    /// <summary>Malformed predictor input is rejected and adds nothing; edge values are clamped, not trusted.</summary>
    [Test]
    public static void ExternalRequestRejectsBadInput()
    {
        var settings = new SelectionSettings();
        var wanted = new WantedSet();
        var bad = new[]
        {
            new ExternalRequest(Vec3d.Zero, 1, 0),
            new ExternalRequest(new Vec3d(double.NaN, 0, 1), 1, 0),
            new ExternalRequest(new Vec3d(double.PositiveInfinity, 0, 0), 1, 0),
            new ExternalRequest(new Vec3d(1e300, 1e300, 1e300), 1, 0), // length² overflows
            new ExternalRequest(Starbase, double.NaN, 0),
            new ExternalRequest(Starbase, 0, 0),
            new ExternalRequest(Starbase, -5, 0),
            new ExternalRequest(Starbase, double.PositiveInfinity, 0),
            new ExternalRequest(Starbase, 1, double.NaN),
            new ExternalRequest(Starbase, 1, double.PositiveInfinity),
            new ExternalRequest(Starbase, 1, 0, double.NaN),
            new ExternalRequest(Vec3d.Zero, double.NaN, double.NaN),
        };
        foreach (var r in bad)
        {
            Assert.False(PageSelector.AddExternalRequest(r, settings, null, wanted, out _), $"{r} rejected");
            Assert.Equal(0, wanted.Count, $"{r} added nothing");
        }

        // A negative due time means now; a negative footprint means none.
        var key = Request(new ExternalRequest(Starbase, 100, -3, -50), null, wanted, settings);
        Assert.True(wanted.TryGetPriority(key, out var p) && p.DueSeconds == 0);
        Assert.Equal(key.Level + 1, wanted.Count);

        // NaN and huge due times rank explicitly, not by how a cast happens to saturate.
        Assert.Equal(0, new PagePriority(double.NaN, 5, 0).CompareTo(new PagePriority(0, 5, 0)), "NaN due = now");
        Assert.True(new PagePriority(1e300, 5, 0) < new PagePriority(double.PositiveInfinity, 5, 0), "huge but finite before never");
        Assert.True(new PagePriority(1e300, 5, 0) > new PagePriority(1e6, 5, 0));
    }

    /// <summary>A footprint wider than a page is covered ring by ring, across face edges, up to the cap.</summary>
    [Test]
    public static void ExternalFootprintCoversTheWholeDisk()
    {
        var settings = new SelectionSettings { MaxFootprintPages = 1000 };
        var wanted = new WantedSet();
        // ~0.2 m texels: L18 pages (~48 m), and a 500 m impact ellipse.
        var centre = Request(new ExternalRequest(Starbase, 0.2, 0, 500), null, wanted, settings);
        Assert.Equal(18, centre.Level);
        var level18 = new List<PageKey>();
        foreach (var (k, _) in wanted) if (k.Level == 18) level18.Add(k);
        Assert.True(level18.Count > 100, $"a 500 m disk of 48 m pages is hundreds of pages, got {level18.Count}");

        // Every page whose centre lies inside the disk is there (not only the 8 next to the centre page).
        double reach = 500 / R;
        for (int dy = -15; dy <= 15; dy++)
        for (int dx = -15; dx <= 15; dx++)
        {
            var k = new PageKey(centre.Face, 18, centre.X + dx, centre.Y + dy);
            if (Vec3d.AngleBetween(Starbase, PageGeometry.GetBounds(k).CentreDirection) < reach)
                Assert.True(wanted.Contains(k), $"{k} inside the footprint");
        }
        // Nothing far outside it.
        foreach (var k in level18)
        {
            var b = PageGeometry.GetBounds(k);
            Assert.AtMost(reach + 1e-12, Vec3d.AngleBetween(Starbase, b.CentreDirection) - b.CapAngle, $"{k} outside the footprint");
        }

        // The cap bounds the cost and keeps the nearest pages.
        wanted.Clear();
        Request(new ExternalRequest(Starbase, 0.2, 0, 500), null, wanted, new SelectionSettings { MaxFootprintPages = 20 });
        int capped = 0;
        foreach (var (k, _) in wanted) if (k.Level == 18) capped++;
        Assert.Equal(20, capped);
        foreach (var nb in PageGeometry.Neighbours8(centre)) Assert.True(wanted.Contains(nb), $"nearest ring kept: {nb}");

        // Across a face edge: a footprint centred on an edge reaches both faces.
        wanted.Clear();
        var edge = CubeMap.FaceUvToDirection(3, 1.0 - 1e-9, 0.5);
        Request(new ExternalRequest(edge, 0.2, 0, 300), null, wanted, settings);
        var faces = new HashSet<int>();
        foreach (var (k, _) in wanted) if (k.Level == 18) faces.Add(k.Face);
        Assert.Equal(2, faces.Count, "pages on both sides of the edge");
    }

    /// <summary>Screen error is measured to the ground under the camera, not to the mean sphere.</summary>
    [Test]
    public static void GroundElevationRefinesOverHighTerrain()
    {
        // 400 m above a 1600 m plateau selects like 400 m above sea level, and finer than 2000 m above sea level.
        var plateau = CameraAbove(Starbase, 2000) with { GroundElevationMeters = 1600 };
        int onPlateau = FinestAt(plateau), seaLevel400 = FinestAt(CameraAbove(Starbase, 400)), seaLevel2000 = FinestAt(CameraAbove(Starbase, 2000));
        Assert.Equal(seaLevel400, onPlateau);
        Assert.True(onPlateau >= seaLevel2000 + 2, $"plateau L{onPlateau} vs 2000 m L{seaLevel2000}");

        // A non-finite elevation is ignored; a camera below the stated ground is treated as standing on it.
        Assert.Equal(seaLevel2000, FinestAt(CameraAbove(Starbase, 2000) with { GroundElevationMeters = double.NaN }));
        Assert.Equal(18, FinestAt(CameraAbove(Starbase, 100) with { GroundElevationMeters = 300 }));

        static int FinestAt(CameraView cam)
        {
            var wanted = new WantedSet();
            PageSelector.SelectFromCamera(cam, Unlimited, null, wanted);
            return FinestAtNadir(wanted, Starbase);
        }
    }

    [Test]
    public static void PriorityOrdering()
    {
        Assert.True(PagePriority.Pinned(4) < PagePriority.Now(0, 100));
        Assert.True(PagePriority.Now(5, 0) < PagePriority.Now(6, 100), "coarse first");
        Assert.True(PagePriority.Now(6, 9) < PagePriority.Now(6, 2), "then larger error");
        Assert.True(new PagePriority(0.1, 9, 0) < new PagePriority(0.3, 2, 0) == false, "same bucket: level decides");
        Assert.True(new PagePriority(0.4, 9, 0) < new PagePriority(0.6, 2, 0), "earlier bucket first");
        var set = new WantedSet();
        var k = new PageKey(1, 3, 2, 2);
        set.Add(k, new PagePriority(5, 3, 0));
        set.Add(k, new PagePriority(1, 3, 0));
        set.Add(k, new PagePriority(9, 3, 0));
        Assert.True(set.TryGetPriority(k, out var best) && best.DueSeconds == 1, "keeps the most urgent");
    }
}
