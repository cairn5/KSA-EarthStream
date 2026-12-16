using System.Collections.Concurrent;
using EarthStream.Core.Heights;
using EarthStream.Core.Packs;
using static EarthStream.Core.Tests.HeightTestFixtures;

namespace EarthStream.Core.Tests;

/// <summary>
/// Elevation on demand (section 10.8): an on-demand height layer under the hand-baked one. Off (no on-demand layer) the
/// readers are the step 1 readers; on, the hand-baked layer wins bit for bit where its coverage is full, the on-demand
/// heights fill its feather (no cliff), and only published pages are ever read.
/// </summary>
public static class DynamicHeightTests
{
    private const double GloM = 10.0, PadM = 2.9;

    /// <summary>
    /// "Starbase": L5..L12 pages round one L12 page R, height 2.9 m, coverage 1 within R/4 of R's centre falling to 0
    /// at R/2 (a disc, so the feather is crossed in every direction). Coverage is 0 everywhere else in the pages.
    /// </summary>
    private sealed class Pad
    {
        public readonly double Uc, Vc, R;
        public readonly PackLayer Layer;
        public readonly List<PageKey> Keys = new();

        public Pad(string dir)
        {
            var (su, sv) = StarbaseUv();
            R = 1.0 / 4096;
            double u0 = Math.Floor(su / R) * R, v0 = Math.Floor(sv / R) * R;
            Uc = u0 + R / 2;
            Vc = v0 + R / 2;
            for (int l = 5; l <= 12; l++) Keys.AddRange(Covering(Face, l, u0, v0, u0 + R, v0 + R));
            Layer = Write(dir, Info("starbase_heights", 5, 12, 100), Keys, Field);
        }

        public double Coverage(double u, double v)
        {
            double d = Math.Sqrt((u - Uc) * (u - Uc) + (v - Vc) * (v - Vc));
            return Math.Clamp((R / 2 - d) / (R / 4), 0.0, 1.0);
        }

        public (double H, double C) Field(Vec3d dir)
        {
            CubeMap.DirectionToUvOnFace(dir, Face, out double u, out double v);
            return (PadM, Coverage(u, v));
        }
    }

    /// <summary>An on-demand layer whose pages are GLO = 10 m with full coverage, counting what is loaded.</summary>
    private static DynamicHeightLayer Glo(ConcurrentDictionary<ulong, int> loads) =>
        new("ondemand_glo30", 5, 11, 50, key =>
        {
            loads.AddOrUpdate(key.Value, 1, (_, n) => n + 1);
            return HeightTestFixtures.Page(key, _ => (GloM, 1.0));
        });

    private static IEnumerable<PageKey> GloKeys(Pad pad, double grow)
    {
        for (int l = 5; l <= 11; l++)
            foreach (var k in Covering(Face, l, pad.Uc - grow, pad.Vc - grow, pad.Uc + grow, pad.Vc + grow)) yield return k;
    }

    [Test]
    public static void NoOnDemandLayerIsTheStepOneSet()
    {
        using var tmp = new TempDir();
        var pad = new Pad(tmp.Sub("pad"));
        var a = HeightLayerSet.Open([pad.Layer]);
        var b = HeightLayerSet.Open([pad.Layer], []);
        Assert.True(!a.HasDynamic && !b.HasDynamic, "no on-demand layer: the step 1 rule");
        var sa = new HeightPageStore(a);
        var sb = new HeightPageStore(b);
        sa.LoadPinned();
        sb.LoadPinned();
        var fa = new HeightField(a, sa) { Active = true };
        var fb = new HeightField(b, sb) { Active = true };
        var rng = new Random(7);
        for (int i = 0; i < 2000; i++)
        {
            var dir = CubeMap.FaceUvToDirection(Face, pad.Uc + (rng.NextDouble() - 0.5) * pad.R * 1.5, pad.Vc + (rng.NextDouble() - 0.5) * pad.R * 1.5);
            bool oa = fa.TrySample(dir, out float ha, out float ca), ob = fb.TrySample(dir, out float hb, out float cb);
            Assert.True(oa == ob && ha == hb && ca == cb, $"sample {i} identical");
        }
        var ta = new byte[ClipmapLayout.TileBytes];
        var tb = new byte[ClipmapLayout.TileBytes];
        foreach (int level in new[] { 12, 9, 5 })
        {
            int ox = ClipmapWindows.SnapOrigin(HeightLevelMath.TexelCoord(pad.Uc, level)), oy = ClipmapWindows.SnapOrigin(HeightLevelMath.TexelCoord(pad.Vc, level));
            new ClipmapComposer(a, sa).ComposeTile(level, Face, ox, oy, ta, false);
            new ClipmapComposer(b, sb).ComposeTile(level, Face, ox, oy, tb, false);
            Assert.True(ta.AsSpan().SequenceEqual(tb), $"L{level} tile identical");
        }
        sa.Dispose();
        sb.Dispose();
    }

    [Test]
    public static void HandBakedWinsInsideItsCoverageAndBlendsInItsFeather()
    {
        using var tmp = new TempDir();
        var pad = new Pad(tmp.Sub("pad"));
        var loads = new ConcurrentDictionary<ulong, int>();
        var glo = Glo(loads);
        glo.Publish(GloKeys(pad, 2 * pad.R));
        var (onlySet, onlyStore, only) = Open(pad.Layer);
        var both = HeightLayerSet.Open([pad.Layer], [glo]);
        Assert.True(both.HasDynamic && both.Layers[0].Pack != null && both.Layers[1].Dynamic == glo, "Starbase first, GLO-30 under it");
        var store = new HeightPageStore(both);
        store.LoadPinned();
        var field = new HeightField(both, store) { Active = true };

        int full = 0, feather = 0, outside = 0;
        for (int i = 0; i <= 400; i++)
        {
            // A line through the pad centre out past the feather, diagonally.
            double t = (i / 400.0) * 0.8 * pad.R;
            var dir = CubeMap.FaceUvToDirection(Face, pad.Uc + t * 0.8, pad.Vc + t * 0.6);
            Assert.True(field.TrySample(dir, out float h, out float c), $"step {i}: an answer");
            bool inPad = only.TrySample(dir, out float hp, out float cp);
            if (inPad && cp >= 1f)
            {
                Assert.True(h == hp && c == cp, $"step {i}: inside full coverage the pad layer's own answer, bit for bit ({h} vs {hp})");
                full++;
            }
            else if (inPad && cp > 0f)
            {
                double want = cp * hp + (1 - cp) * GloM;
                Assert.Near(h, want, 1e-4, $"step {i}: the feather blends the pad over GLO-30");
                Assert.Near(c, 1.0, 1e-6, $"step {i}: full coverage in the feather");
                feather++;
            }
            else
            {
                Assert.Near(h, GloM, 1e-6, $"step {i}: outside the pad, GLO-30");
                outside++;
            }
        }
        Assert.True(full > 50 && feather > 50 && outside > 50, $"line crosses all three ({full}, {feather}, {outside})");

        // No cliff: along the line the height moves smoothly from 2.9 m to 10 m (the feather is R/4, about 600 m).
        float prev = float.NaN;
        double worst = 0;
        for (int i = 0; i <= 2000; i++)
        {
            double t = (i / 2000.0) * 0.8 * pad.R;
            field.TrySample(CubeMap.FaceUvToDirection(Face, pad.Uc + t, pad.Vc), out float h, out _);
            if (i > 0) worst = Math.Max(worst, Math.Abs(h - prev));
            prev = h;
        }
        Assert.True(worst < 0.2, $"largest step between samples 1 m apart is {worst:F3} m");

        // The composer: full-coverage texels are the pad page's codes, copied; the feather blends.
        var tile = new byte[ClipmapLayout.TileBytes];
        var padTile = new byte[ClipmapLayout.TileBytes];
        int level = 12;
        int ox = ClipmapWindows.SnapOrigin(HeightLevelMath.TexelCoord(pad.Uc, level)), oy = ClipmapWindows.SnapOrigin(HeightLevelMath.TexelCoord(pad.Vc, level));
        Assert.True(new ClipmapComposer(both, store).ComposeTile(level, Face, ox, oy, tile, false), "covered");
        new ClipmapComposer(onlySet, onlyStore).ComposeTile(level, Face, ox, oy, padTile, false);
        int copied = 0, blended = 0;
        for (int t = 0; t < ClipmapLayout.TileSize * ClipmapLayout.TileSize; t++)
        {
            uint p = HeightCodec.Read(padTile.AsSpan(t * 4, 4)), q = HeightCodec.Read(tile.AsSpan(t * 4, 4));
            if (HeightCodec.CoverageCode(p) == HeightCodec.MaxCoverage) { Assert.Equal(p, q, $"texel {t}: pad code copied"); copied++; }
            else
            {
                Assert.Equal(HeightCodec.MaxCoverage, HeightCodec.CoverageCode(q), $"texel {t}: GLO-30 fills the rest");
                double c = HeightCodec.DecodeCoverage(p), want = c * HeightCodec.DecodeHeight(p) + (1 - c) * GloM;
                Assert.Near(HeightCodec.DecodeHeight(q), want, 0.0051, $"texel {t}: blend");
                blended++;
            }
        }
        Assert.True(copied > 10000 && blended > 10000, $"tile has both ({copied}, {blended})");
        store.Dispose();
        onlyStore.Dispose();
    }

    [Test]
    public static void OnlyPublishedPagesAreReadAndPublishingLaterWorks()
    {
        using var tmp = new TempDir();
        var pad = new Pad(tmp.Sub("pad"));
        var loads = new ConcurrentDictionary<ulong, int>();
        var glo = Glo(loads);
        var set = HeightLayerSet.Open([pad.Layer], [glo]);
        var store = new HeightPageStore(set);
        store.LoadPinned();
        var field = new HeightField(set, store) { Active = true };
        var far = CubeMap.FaceUvToDirection(Face, pad.Uc - 3 * pad.R, pad.Vc);   // outside the pad's coverage, inside its L5 page
        bool any0 = field.TrySample(far, out float h0, out float c0);
        Assert.True(any0 && c0 == 0f, $"nothing published: the pad layer answers coverage 0 (stock): {any0} {h0} {c0}");
        var tile = new byte[ClipmapLayout.TileBytes];
        new ClipmapComposer(set, store).ComposeTile(9, Face, ClipmapWindows.SnapOrigin(HeightLevelMath.TexelCoord(pad.Uc, 9)),
            ClipmapWindows.SnapOrigin(HeightLevelMath.TexelCoord(pad.Vc, 9)), tile, false);
        store.Prewarm(far, 2000);
        Thread.Sleep(200);
        Assert.Equal(0, loads.Count, "no unpublished page is ever loaded (a failure would be cached for the session)");

        // Publish L5..L8 first, then L11: the answer refines, and nothing failed on the way.
        int v0 = glo.Version;
        glo.Publish(GloKeys(pad, 4 * pad.R).Where(k => k.Level <= 8));
        Assert.True(glo.Version > v0, "version moves on publish");
        Assert.True(field.TrySample(far, out float h1, out float c1) && Math.Abs(h1 - GloM) < 1e-6 && c1 == 1f, "coarse GLO-30 answers");
        var l11 = PageKey.FromDirection(far, 11);
        Assert.Equal(8, glo.FinestPublished(Face, pad.Uc - 3 * pad.R, pad.Vc), "finest published level 8");
        glo.Publish([l11]);
        Assert.True(glo.FinestPublished(Face, pad.Uc - 3 * pad.R, pad.Vc) == 11 && field.FinestLevelAt(far) == 11 && field.TrySample(far, out _, out _), "L11 published and read");
        Assert.True(loads.ContainsKey(l11.Value), "the L11 page was loaded after publishing");
        Assert.Equal(0L, store.Failures, "no failures");
        Assert.Equal(0, glo.Publish([l11, new PageKey(Face, 12, 0, 0), new PageKey(Face, 4, 0, 0)]).Count, "republish and out-of-range levels add nothing");
        store.Dispose();
    }

    [Test]
    public static void OnDemandLayerFollowsTheCameraWithNoAnchoredLevel()
    {
        using var tmp = new TempDir();
        var pad = new Pad(tmp.Sub("pad"));
        var glo = Glo(new ConcurrentDictionary<ulong, int>());
        var stepOne = HeightLayerSet.Open([pad.Layer]);
        var on = HeightLayerSet.Open([pad.Layer], [glo]);
        var p1 = ClipmapWindows.Plan(stepOne, Face, pad.Uc, pad.Vc, null);
        Assert.True(p1.Levels.Any(l => l.Anchored), "step 1: the coarse levels are anchored on the pad");
        var p2 = ClipmapWindows.Plan(on, Face, pad.Uc, pad.Vc, null);
        Assert.True(p2.Levels.All(l => !l.Anchored) && p2.CameraOnWindowFace, "on: every level follows the camera");
        var p3 = ClipmapWindows.Plan(on, 1, 0.5, 0.5, p2);
        Assert.True(p3.WindowFace == 1 && p3.CameraOnWindowFace, "on: the window face is the camera's face anywhere");
    }

    [Test]
    public static void ALoadedSaveGetsItsGroundBack()
    {
        using var tmp = new TempDir();
        var pad = new Pad(tmp.Sub("pad"));
        var layer = Glo(new());
        var layers = HeightLayerSet.Open([pad.Layer], [layer]);
        using var store = new HeightPageStore(layers);
        store.LoadPinned();
        var field = new HeightField(layers, store) { Active = true };
        var dir = CubeMap.FaceUvToDirection(Face, pad.Uc + 2 * pad.R, pad.Vc);   // outside the hand-baked disc
        int face = CubeMap.DirectionToFaceUv(dir, out double u, out double v);
        var page = PageKey.FromFaceUv(face, u, v, 11);
        Assert.True(!field.TrySample(dir, out _, out float c) || c == 0, "no real ground yet");
        for (int round = 0; round < 3; round++)
        {
            Assert.Equal(1, layer.Replace([], [page]).Count);
            Assert.True(field.TrySample(dir, out float h, out c) && Math.Abs(h - GloM) < 0.1, "real ground");
            Assert.Equal(1, layer.Replace([page], []).Count);
            Assert.True(!field.TrySample(dir, out _, out c) || c == 0, "taken back");
        }
        layer.Publish([page]);
        int version = layer.Version;
        Assert.Equal(0, layer.Replace([page], [page]).Count);
        Assert.True(layer.IsPublished(page), "still there");
        Assert.Equal(version, layer.Version);
    }

    [Test]
    public static void TheSavedGroundNoteRoundTrips()
    {
        var pages = new List<(string, PageKey)> { ("ondemand_glo30", new PageKey(3, 11, 1200, 7)), ("ondemand_glo30", new PageKey(0, 5, 31, 30)) };
        var back = SavedGround.Parse(SavedGround.Format(pages).Replace("\n", "\r\n"));
        Assert.True(back.ToHashSet().SetEquals(pages), "same pages");
        Assert.Equal(0, SavedGround.Parse(SavedGround.Format([])).Count);
        foreach (string bad in new[] { "", "format 2\n", "format 1\nx\n", "format 1\nx zz\n", "format 1\nx ffffffffffffffff\n" })
        {
            bool threw = false;
            try { SavedGround.Parse(bad); } catch (InvalidDataException) { threw = true; }
            Assert.True(threw, $"'{bad}' is refused");
        }
    }

    /// <summary>A tile made from the one before it is the tile made from nothing, whatever was published or moved in between.</summary>
    [Test]
    public static void ATileMadeFromTheLastOneIsTheSame()
    {
        static (double, double) Ground(PageKey key, int salt, Vec3d d) => (500 + 40 * key.Level + salt + 30 * Math.Sin(d.X * 9000) * Math.Cos(d.Y * 7000), (key.X + key.Y + salt) % 5 == 0 ? 0.4 : 1);
        var coarse = new DynamicHeightLayer("ondemand_glo30", 5, 11, 50, k => HeightTestFixtures.Page(k, d => Ground(k, 0, d)));
        var fine = new DynamicHeightLayer("ondemand_3dep", 11, 15, 60, k => HeightTestFixtures.Page(k, d => Ground(k, 3, d)));
        var set = HeightLayerSet.Open([], [coarse, fine]);
        var composer = new ClipmapComposer(set, new HeightPageStore(set));
        var rng = new Random(5);
        double u = 0.3, v = 0.4;
        var last = new ComposedTile?[16];
        var waiting = Enumerable.Range(0, 16).Select(_ => new List<PageKey>()).ToArray();
        byte[] made = new byte[ClipmapLayout.TileBytes], full = new byte[ClipmapLayout.TileBytes];
        int copied = 0;
        for (int step = 0; step < 14; step++)
        {
            var published = new List<PageKey>();
            foreach (var (layer, level) in new[] { (coarse, 9), (coarse, 11), (fine, 11), (fine, 12), (fine, 13), (fine, 14) })
                for (int i = 0; i < 3; i++)
                    published.AddRange(layer.Publish([PageKey.FromFaceUv(2, u + (rng.NextDouble() - 0.5) * 3 / (1 << level), v + (rng.NextDouble() - 0.5) * 3 / (1 << level), level)]));
            foreach (int level in new[] { 11, 13, 14 })
            {
                waiting[level].AddRange(published);
                int ox = ClipmapWindows.SnapOrigin(HeightLevelMath.TexelCoord(u, level)), oy = ClipmapWindows.SnapOrigin(HeightLevelMath.TexelCoord(v, level));
                bool a = composer.ComposeTile(level, 2, ox, oy, made, false, last[level], waiting[level]);
                bool b = composer.ComposeTile(level, 2, ox, oy, full, false);
                Assert.True(made.AsSpan().SequenceEqual(full), $"step {step}, L{level}");
                Assert.True(a || !b, "covered");
                if (last[level] is { } before && Math.Abs(before.OriginX - ox) < 1024) copied++;
                last[level] = new ComposedTile(ox, oy, a, [.. made]);
                waiting[level].Clear();
            }
            u += (rng.NextDouble() - 0.3) * 1.5 / (1 << 13);
            v += (rng.NextDouble() - 0.3) * 1.5 / (1 << 13);
        }
        Assert.True(copied > 20, $"{copied} tiles overlapped their last");
    }

    [Test]
    public static void APageTouchesOnlyTheWindowsItLiesIn()
    {
        var page = new PageKey(2, 12, 1000, 1000); // L14: texels 960,000 to 960,960 each way
        Assert.True(ClipmapWindows.Touches(page, 2, 14, 960_900, 960_900, 961_924, 961_924));
        Assert.False(ClipmapWindows.Touches(page, 2, 14, 961_000, 960_000, 962_024, 961_024), "beside it");
        Assert.False(ClipmapWindows.Touches(page, 2, 11, 0, 0, 1 << 20, 1 << 20), "a finer page is not in a coarser window");
        Assert.False(ClipmapWindows.Touches(page, 3, 14, 960_000, 960_000, 961_024, 961_024), "another face");
        Assert.True(ClipmapWindows.Touches(page, 3, 14, -100, 500, 924, 1524), "a window over the edge may show it");
    }
}
