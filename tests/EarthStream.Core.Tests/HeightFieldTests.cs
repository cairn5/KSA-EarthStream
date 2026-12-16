using EarthStream.Core.Heights;
using EarthStream.Core.Packs;
using static EarthStream.Core.Tests.HeightTestFixtures;

namespace EarthStream.Core.Tests;

public static class HeightFieldTests
{
    private const double Code = HeightCodec.StepM;

    [Test]
    public static void SamplerFollowsTheRampAtEveryLevel()
    {
        using var tmp = new TempDir();
        var ramp = new Ramp(tmp.Sub("ramp"));
        var (set, store, field) = Open(ramp.Layer);
        var rng = new Random(7);
        for (int i = 0; i < 300; i++)
        {
            double u = ramp.U0 + rng.NextDouble() * (ramp.U1 - ramp.U0), v = ramp.V0 + rng.NextDouble() * (ramp.V1 - ramp.V0);
            Assert.True(field.TrySample(ramp.Dir(u, v), out float h, out float c));
            Assert.Near(ramp.Height(u, v), h, 1.5 * Code, $"at {u:R}, {v:R}");
            Assert.Equal(1f, c);
            Assert.Equal(u < ramp.UMid ? 15 : 14, field.FinestLevelAt(ramp.Dir(u, v)));
        }
        Assert.Near(Ramp.BaseM, ramp.Height(ramp.Uc, ramp.Vc), 1e-9);
        Assert.True(field.TrySample(ramp.Dir(ramp.Uc - 1e-9, ramp.Vc), out float hc, out _));
        Assert.Near(-95.0, hc, 2 * Code, "the sea-bed page round-trips");
        field.Active = false;
        Assert.False(field.TrySample(ramp.Dir(ramp.Uc, ramp.Vc), out _, out _));
        store.Dispose();
    }

    [Test]
    public static void SamplerIsContinuousAcrossPageAndLevelBorders()
    {
        using var tmp = new TempDir();
        var ramp = new Ramp(tmp.Sub("ramp"));
        var (_, store, field) = Open(ramp.Layer);
        const double eps = 1e-12;
        var rng = new Random(3);
        double l15 = 1.0 / (1 << 15), l14 = 1.0 / (1 << 14);
        for (int i = 0; i < 100; i++)
        {
            double v = ramp.V0 + rng.NextDouble() * (ramp.V1 - ramp.V0);
            // An L15 page border, an L14 page border, and the line where L15 pages stop (the level-availability border).
            foreach (double edge in new[] { ramp.U0 + l15, ramp.UMid + l14, ramp.UMid })
            {
                Assert.True(field.TrySample(ramp.Dir(edge - eps, v), out float a, out _));
                Assert.True(field.TrySample(ramp.Dir(edge + eps, v), out float b, out _));
                Assert.AtMost(2 * Code, Math.Abs(a - b), $"step at u {edge:R}, v {v:R}");
            }
            double u = ramp.U0 + rng.NextDouble() * (ramp.U1 - ramp.U0);
            double edgeV = ramp.V0 + l15 * rng.Next(1, 8);
            Assert.True(field.TrySample(ramp.Dir(u, edgeV - eps), out float c0, out _));
            Assert.True(field.TrySample(ramp.Dir(u, edgeV + eps), out float c1, out _));
            Assert.AtMost(2 * Code, Math.Abs(c0 - c1), $"step at v {edgeV:R}");
        }
        store.Dispose();
    }

    [Test]
    public static void SamplerIsContinuousAcrossCubeFaceEdges()
    {
        using var tmp = new TempDir();
        int nb = CubeMap.EdgeNeighbour(Face, CubeMap.Edge.U1);
        static (double, double) F(Vec3d d) => (1000 * (d.X + 2 * d.Y + 3 * d.Z), 1.0);
        var vs = Enumerable.Range(1, 40).Select(k => 0.5 + k * 5e-6).ToList();
        var keys = new List<PageKey>();
        for (int l = 5; l <= 12; l++)
            foreach (double v in vs)
            {
                keys.Add(PageKey.FromDirection(CubeMap.FaceUvToCubePoint(Face, 1 - 1e-10, v), l));
                keys.Add(PageKey.FromDirection(CubeMap.FaceUvToCubePoint(Face, 1 + 1e-10, v), l));
            }
        var layer = Write(tmp.Sub("edge"), Info("edge", 5, 12), keys, F);
        var (_, store, field) = Open(layer);
        foreach (double v in vs)
        {
            var a = CubeMap.FaceUvToCubePoint(Face, 1 - 1e-10, v);
            var b = CubeMap.FaceUvToCubePoint(Face, 1 + 1e-10, v);
            Assert.Equal(Face, CubeMap.DirectionToFaceUv(a, out _, out _));
            Assert.Equal(nb, CubeMap.DirectionToFaceUv(b, out _, out _));
            Assert.True(field.TrySample(a, out float ha, out _));
            Assert.True(field.TrySample(b, out float hb, out _));
            Assert.Equal(12, field.FinestLevelAt(a));
            Assert.Equal(12, field.FinestLevelAt(b));
            Assert.AtMost(2 * Code, Math.Abs(ha - hb), $"step across the face edge at v {v:R}");
            Assert.Near(F(a.Normalized()).Item1, ha, 2 * Code);
        }
        store.Dispose();
    }

    [Test]
    public static void CoverageIsEqualAcrossLevels()
    {
        using var tmp = new TempDir();
        var (su, sv) = StarbaseUv();
        const double r = 1.0 / 4096;
        double u0 = Math.Floor(su / r) * r, v0 = Math.Floor(sv / r) * r, uc = u0 + r / 2;
        (double, double) F(Vec3d d)
        {
            CubeMap.DirectionToUvOnFace(d, Face, out double u, out _);
            return (5.0, 0.5 + 10 * (u - uc));
        }
        var keys = new List<PageKey>();
        for (int l = 5; l <= 13; l++) keys.AddRange(Covering(Face, l, u0, v0, u0 + r, v0 + r));
        var layer = Write(tmp.Sub("cov"), Info("cov", 5, 13), keys, F);
        var (set, store, _) = Open(layer);
        var rng = new Random(11);
        for (int i = 0; i < 200; i++)
        {
            double u = u0 + rng.NextDouble() * r, v = v0 + rng.NextDouble() * r;
            float c13 = 0;
            for (int level = 13; level >= 5; level--)
            {
                Assert.True(HeightField.Sample(set, Face, u, v, level, store.GetForSampler, out float h, out float c));
                if (level == 13) c13 = c;
                Assert.Near(c13, c, 1.0 / 1023, $"coverage at L{level}");
                Assert.Near(5.0, h, 1e-5, "premultiplied height of a flat field");
                Assert.Near(0.5 + 10 * (u - uc), c, 0.6 / 1023);
            }
        }
        store.Dispose();
    }

    [Test]
    public static void IoErrorFallsBackToTheFinestLoadableAncestor()
    {
        using var tmp = new TempDir();
        var (su, sv) = StarbaseUv();
        var bad = PageKey.FromFaceUv(Face, su, sv, 12).Child(0).Child(0).Child(0);   // first L15 page of the ramp
        var ramp = new Ramp(tmp.Sub("ramp"), new HashSet<PageKey> { bad });
        var (_, store, field) = Open(ramp.Layer);
        double u = (bad.X + 0.3) / (1 << 15), v = (bad.Y + 0.6) / (1 << 15);
        Assert.Equal(15, field.FinestLevelAt(ramp.Dir(u, v)));
        Assert.True(field.TrySample(ramp.Dir(u, v), out float h, out float c));
        Assert.Near(ramp.Height(u, v), h, 1.5 * Code, "answered from L14");
        Assert.Equal(1f, c);
        Assert.Equal(1L, store.Failures);
        long loads = store.SyncLoads;
        Assert.True(field.TrySample(ramp.Dir(u, v), out _, out _));
        Assert.Equal(1L, store.Failures);
        Assert.Equal(loads, store.SyncLoads);   // the failure is cached: no second attempt
        store.Dispose();
    }

    [Test]
    public static void PinnedLevelsLoadOnceAndThrowOnFailure()
    {
        using var tmp = new TempDir();
        var ramp = new Ramp(tmp.Sub("ramp"));
        var (_, store, field) = Open(ramp.Layer);
        store.LoadPinned();
        Assert.Equal(ramp.Keys.Count(k => k.Level <= 9), store.PinnedPages);
        // Sampling a pinned level never touches the LRU.
        Assert.True(HeightField.Sample(store.Layers, Face, ramp.Uc, ramp.Vc, 9, store.GetForSampler, out _, out _));
        Assert.Equal(0, store.CachedPages);
        Assert.Equal(0L, store.SyncLoads);
        store.Dispose();

        var badKey = ramp.Keys.First(k => k.Level == 7);
        var broken = new Ramp(tmp.Sub("broken"), new HashSet<PageKey> { badKey });
        var (_, store2, _) = Open(broken.Layer);
        Assert.Throws<InvalidDataException>(store2.LoadPinned);
        store2.Dispose();
    }

    [Test]
    public static void ConcurrentReadersSeeOneAnswer()
    {
        using var tmp = new TempDir();
        var ramp = new Ramp(tmp.Sub("ramp"));
        var points = new List<Vec3d>();
        var rng = new Random(5);
        for (int i = 0; i < 400; i++)
            points.Add(ramp.Dir(ramp.U0 + rng.NextDouble() * (ramp.U1 - ramp.U0), ramp.V0 + rng.NextDouble() * (ramp.V1 - ramp.V0)));

        var (_, refStore, refField) = Open(ramp.Layer);
        var expected = points.Select(p => { refField.TrySample(p, out float h, out _); return h; }).ToArray();
        refStore.Dispose();

        var (_, store, field) = Open(PackLayer.Open(ramp.Layer.Directory));
        int mismatches = 0;
        var threads = Enumerable.Range(0, 8).Select(t => new Thread(() =>
        {
            var order = new Random(t);
            for (int n = 0; n < 4000; n++)
            {
                int i = order.Next(points.Count);
                if (!field.TrySample(points[i], out float h, out _) || h != expected[i]) Interlocked.Increment(ref mismatches);
            }
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        Assert.Equal(0, mismatches);
        Assert.AtMost(ramp.Keys.Count, store.CachedPages);
        store.Dispose();
    }

    [Test]
    public static void OneWriterKeepsEveryInsert()
    {
        using var tmp = new TempDir();
        var ramp = new Ramp(tmp.Sub("ramp"));
        var fine = ramp.Keys.Where(k => k.Level >= 13).ToList();
        for (int round = 0; round < 3; round++)
        {
            var (_, store, _) = Open(PackLayer.Open(ramp.Layer.Directory));
            for (int i = 0; i + 1 < fine.Count; i += 2)
            {
                using var barrier = new Barrier(2);
                var a = fine[i];
                var b = fine[i + 1];
                var ta = new Thread(() => { barrier.SignalAndWait(); store.GetForSampler(0, a); });
                var tb = new Thread(() => { barrier.SignalAndWait(); store.GetForSampler(0, b); });
                ta.Start(); tb.Start(); ta.Join(); tb.Join();
            }
            var present = store.LruOrder().Select(k => k.Page).ToHashSet();
            int pairs = fine.Count / 2 * 2;
            Assert.Equal(pairs, present.Count);
            foreach (var k in fine.Take(pairs)) Assert.True(present.Contains(k.Value), $"{k} lost");
            store.Dispose();
        }
    }

    [Test]
    public static void PrewarmLoadsTheFinestPagesNearby()
    {
        using var tmp = new TempDir();
        var ramp = new Ramp(tmp.Sub("ramp"));
        var (_, store, _) = Open(ramp.Layer);
        var centre = ramp.Dir(ramp.UMid, ramp.Vc);
        var want = store.PagesNear(centre, 300).ToList();
        Assert.True(want.Count >= 2, "a 300 m disc spans more than one L15 page");
        Assert.True(want.All(p => p.Key.Level is 14 or 15));
        store.Prewarm(centre, 300);
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (store.CachedPages < want.Count && DateTime.UtcNow < deadline) Thread.Sleep(10);
        Assert.Equal(want.Count, store.CachedPages);
        store.Dispose();
    }
}
