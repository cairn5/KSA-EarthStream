namespace EarthStream.Core.Tests;

public static class PageKeyTests
{
    [Test]
    public static void PackingMatchesFormat()
    {
        var k = new PageKey(3, 18, 5, 7);
        Assert.Equal(3UL << 61 | 18UL << 56 | 7UL << 28 | 5UL, k.Value);
        var max = new PageKey(5, 27, (1 << 27) - 1, (1 << 27) - 1);
        Assert.Equal((5, 27, (1 << 27) - 1, (1 << 27) - 1), (max.Face, max.Level, max.X, max.Y));
    }

    [Test]
    public static void RandomKeysRoundTrip()
    {
        var rng = new Random(42);
        for (int i = 0; i < 10_000; i++)
        {
            int level = rng.Next(PageLayout.MaxLevel + 1);
            int n = 1 << level;
            var k = new PageKey(rng.Next(6), level, rng.Next(n), rng.Next(n));
            Assert.True(PageKey.IsValid(k.Value));
            var back = PageKey.FromValue(k.Value);
            Assert.Equal(k, back);
            Assert.Equal((k.Face, k.Level, k.X, k.Y), (back.Face, back.Level, back.X, back.Y));
        }
    }

    [Test]
    public static void NumericOrderIsFaceLevelRowColumn()
    {
        var rng = new Random(5);
        var keys = Enumerable.Range(0, 2000).Select(_ =>
        {
            int level = rng.Next(12);
            int n = 1 << level;
            return new PageKey(rng.Next(6), level, rng.Next(n), rng.Next(n));
        }).ToList();
        var byValue = keys.OrderBy(k => k.Value).ToList();
        var byFields = keys.OrderBy(k => k.Face).ThenBy(k => k.Level).ThenBy(k => k.Y).ThenBy(k => k.X).ToList();
        Assert.True(byValue.SequenceEqual(byFields));
    }

    [Test]
    public static void InvalidKeysAreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new PageKey(6, 0, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new PageKey(0, 28, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new PageKey(0, 3, 8, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new PageKey(0, 3, 0, -1));
        ulong bad = 2UL << 56 | 4UL; // L2 with x = 4
        Assert.False(PageKey.IsValid(bad));
        Assert.Throws<ArgumentOutOfRangeException>(() => PageKey.FromValue(bad));
        Assert.False(PageKey.IsValid(7UL << 61));
    }

    [Test]
    public static void HierarchyIsConsistent()
    {
        var k = new PageKey(3, 18, 123456, 54321);
        Assert.Equal(new PageKey(3, 17, 61728, 27160), k.Parent);
        for (int i = 0; i < 4; i++)
        {
            var c = k.Child(i);
            Assert.Equal(k, c.Parent);
            Assert.True(k.IsAncestorOrSelfOf(c));
            Assert.False(c.IsAncestorOrSelfOf(k));
        }
        Assert.Equal(new PageKey(3, 0, 0, 0), k.AncestorAt(0));
        Assert.Equal(k, k.AncestorAt(18));
        Assert.Equal(new PageKey(3, 10, 123456 >> 8, 54321 >> 8), k.AncestorAt(10));
    }

    [Test]
    public static void PageContainsItsDirection()
    {
        var rng = new Random(8);
        for (int i = 0; i < 3000; i++)
        {
            var dir = CubeMapTests.RandomDirection(rng);
            int level = rng.Next(20);
            var key = PageKey.FromDirection(dir, level);
            int face = CubeMap.DirectionToFaceUv(dir, out double u, out double v);
            Assert.Equal(face, key.Face);
            var b = PageGeometry.GetBounds(key);
            Assert.True(b.ContainsUv(u, v) || u == 1.0 || v == 1.0, $"{key} contains ({u}, {v})");
            Assert.AtMost(b.CapAngle * (1 + 1e-9), Vec3d.AngleBetween(dir, b.CentreDirection), "inside the bounding cap");
        }
    }

    [Test]
    public static void CapBoundsWholePage()
    {
        var rng = new Random(9);
        for (int i = 0; i < 200; i++)
        {
            int level = rng.Next(8);
            int n = 1 << level;
            var key = new PageKey(rng.Next(6), level, rng.Next(n), rng.Next(n));
            var b = PageGeometry.GetBounds(key);
            for (int j = 0; j < 50; j++)
            {
                double u = b.U0 + (b.U1 - b.U0) * rng.NextDouble(), v = b.V0 + (b.V1 - b.V0) * rng.NextDouble();
                Assert.AtMost(b.CapAngle * (1 + 1e-12), Vec3d.AngleBetween(b.CentreDirection, CubeMap.FaceUvToDirection(key.Face, u, v)));
            }
        }
    }

    [Test]
    public static void NeighboursInsideFace()
    {
        var k = new PageKey(2, 4, 5, 9);
        var n4 = PageGeometry.Neighbours4(k);
        Assert.Equal(new PageKey(2, 4, 4, 9), n4[0]);
        Assert.Equal(new PageKey(2, 4, 6, 9), n4[1]);
        Assert.Equal(new PageKey(2, 4, 5, 8), n4[2]);
        Assert.Equal(new PageKey(2, 4, 5, 10), n4[3]);
        Assert.Equal(8, PageGeometry.Neighbours8(k).Count());
    }

    /// <summary>Level-0 faces touch the four faces that are neither themselves nor opposite.</summary>
    [Test]
    public static void FaceNeighboursAtLevel0()
    {
        for (int f = 0; f < 6; f++)
        {
            var faces = PageGeometry.Neighbours4(new PageKey(f, 0, 0, 0)).Select(k => k.Face).OrderBy(x => x).ToArray();
            int opposite = f ^ 1;
            var expected = Enumerable.Range(0, 6).Where(x => x != f && x != opposite).ToArray();
            Assert.True(faces.SequenceEqual(expected), $"face {f}: neighbours {string.Join(",", faces)}");
        }
    }

    /// <summary>
    /// Across every edge page of every face, at several levels: the neighbour is on another face, it is
    /// adjacent (they share the edge: the centre of our edge is on the boundary of both), and stepping back
    /// from the neighbour returns to us.
    /// </summary>
    [Test]
    public static void NeighboursAcrossFaceEdgesAreSymmetric()
    {
        foreach (int level in new[] { 0, 1, 2, 3, 6 })
        {
            int n = 1 << level;
            for (int f = 0; f < 6; f++)
            for (int i = 0; i < n; i++)
            {
                var edgePages = new (PageKey Key, int Dx, int Dy)[]
                {
                    (new PageKey(f, level, 0, i), -1, 0), (new PageKey(f, level, n - 1, i), 1, 0),
                    (new PageKey(f, level, i, 0), 0, -1), (new PageKey(f, level, i, n - 1), 0, 1),
                };
                foreach (var (key, dx, dy) in edgePages)
                {
                    var nb = PageGeometry.Neighbour(key, dx, dy);
                    Assert.True(nb.Face != f, $"{key} step ({dx},{dy}) should leave the face, got {nb}");
                    Assert.Equal(level, nb.Level);
                    Assert.True(PageGeometry.Neighbours4(nb).Contains(key), $"{nb} does not lead back to {key}");

                    // The middle of the shared edge lies on the neighbour's boundary too.
                    double size = 1.0 / n;
                    var edgeMid = CubeMap.FaceUvToDirection(f, (key.X + 0.5 + 0.5 * dx) * size, (key.Y + 0.5 + 0.5 * dy) * size);
                    var nbBounds = PageGeometry.GetBounds(nb);
                    Assert.AtMost(nbBounds.CapAngle * (1 + 1e-9), Vec3d.AngleBetween(edgeMid, nbBounds.CentreDirection));
                }
            }
        }
    }

    [Test]
    public static void TexelCentresFollowFormat()
    {
        // Image column 8 is payload texel 0.
        Assert.Near((5 + 0.5 / 240) / 1024, PageLayout.TexelCentre(10, 5, 8), 1e-18);
        // Column 0 is 8 texels before the page start: (x - 7.5/240) / 2^L.
        Assert.Near((5 - 7.5 / 240) / 1024, PageLayout.TexelCentre(10, 5, 0), 1e-18);
        // Column 255 is 8 texels past the end.
        Assert.Near((6 + 7.5 / 240) / 1024, PageLayout.TexelCentre(10, 5, 255), 1e-18);
        Assert.Near(8.0 / 256, PageLayout.PayloadToImage(0), 1e-18);
        Assert.Near(248.0 / 256, PageLayout.PayloadToImage(1), 1e-18);
        Assert.Equal(262144, PageLayout.PageBytes);
    }
}
