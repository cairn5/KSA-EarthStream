using EarthStream.Core.Residency;

namespace EarthStream.Core.Tests;

public static class PageTableTests
{
    /// <summary>Residency defined by a dictionary, for building tables against known answers.</summary>
    private sealed class FakeResidency : IResidencyView
    {
        public readonly Dictionary<ulong, (int Slot, long Upload)> Pages = new();
        public void Add(PageKey k, int slot, long upload = 0) => Pages[k.Value] = (slot, upload);
        public bool TryGetResident(PageKey key, out int slot, out long uploadFrame)
        {
            bool ok = Pages.TryGetValue(key.Value, out var e);
            (slot, uploadFrame) = e;
            return ok;
        }
    }

    [Test]
    public static void EntryEncodingIsDocumentedLayout()
    {
        var e = PageTableEntry.Create(slot: 5, level: 3, fade: 255);
        Assert.Equal(0x8000_0000u | 255u << 18 | 3u << 13 | 5u, e.Raw);
        Assert.Equal((true, 5, 3, 255), (e.IsValid, e.Slot, e.Level, e.Fade));

        var max = PageTableEntry.Create(PageTableEntry.MaxSlots - 1, 27, 0);
        Assert.Equal((PageTableEntry.MaxSlots - 1, 27, 0), (max.Slot, max.Level, max.Fade));
        Assert.Equal(0u, max.Raw & 0x7C00_0000u, "reserved bits stay zero");
        Assert.False(PageTableEntry.Invalid.IsValid);
        Assert.Throws<ArgumentOutOfRangeException>(() => PageTableEntry.Create(PageTableEntry.MaxSlots, 0, 0));
    }

    /// <summary>offset + local·scale inside the table page equals the position inside the resident ancestor.</summary>
    [Test]
    public static void TransformMapsIntoTheAncestor()
    {
        var rng = new Random(21);
        for (int i = 0; i < 2000; i++)
        {
            int t = rng.Next(0, 19);
            int lr = rng.Next(0, t + 1);
            double u = rng.NextDouble(), v = rng.NextDouble();
            var tablePage = PageKey.FromFaceUv(4, u, v, t);
            var entry = PageTableEntry.Create(1, lr, 255);
            var (scale, ou, ov) = entry.Transform(tablePage);
            double localU = u * (1 << t) - tablePage.X, localV = v * (1 << t) - tablePage.Y;

            var resident = entry.ResidentPage(tablePage);
            Assert.Equal(PageKey.FromFaceUv(4, u, v, lr), resident);
            Assert.Near(u * (1 << lr) - resident.X, ou + localU * scale, 1e-9);
            Assert.Near(v * (1 << lr) - resident.Y, ov + localV * scale, 1e-9);
        }
    }

    /// <summary>The coarse-to-fine builder agrees with a per-entry ancestor walk, including windows hanging off the face.</summary>
    [Test]
    public static void BuilderMatchesBruteForce()
    {
        var rng = new Random(5);
        for (int trial = 0; trial < 40; trial++)
        {
            var res = new FakeResidency();
            var centre = PageKey.FromDirection(SelectionTests.Starbase, 14);
            int slot = 0;
            // Random sparse residency at all levels around the centre, plus some on other faces.
            for (int level = 0; level <= 14; level++)
            {
                var anchor = centre.AncestorAt(level);
                int n = 1 << level;
                for (int j = 0; j < 30; j++)
                {
                    if (rng.Next(3) == 0) continue;
                    int x = Math.Clamp(anchor.X + rng.Next(-6, 7), 0, n - 1), y = Math.Clamp(anchor.Y + rng.Next(-6, 7), 0, n - 1);
                    res.Add(new PageKey(rng.Next(10) == 0 ? 2 : 3, level, x, y), slot++ % 8000, upload: rng.Next(10));
                }
            }

            int tableLevel = rng.Next(0, 15);
            int size = 1 << rng.Next(2, 6);
            var c = centre.AncestorAt(tableLevel);
            var window = new PageTableWindow(3, tableLevel, c.X - rng.Next(size + 4) + 2, c.Y - rng.Next(size + 4) + 2, size, size);
            var table = new uint[window.EntryCount];
            PageTableBuilder.Build(res, window, table, frame: 8, fadeFrames: 4);

            int n2 = 1 << tableLevel;
            for (int y = window.OriginY; y < window.OriginY + size; y++)
            for (int x = window.OriginX; x < window.OriginX + size; x++)
            {
                var got = new PageTableEntry(table[window.StorageIndex(x, y)]);
                if (x < 0 || y < 0 || x >= n2 || y >= n2)
                {
                    Assert.False(got.IsValid, "entries off the face are invalid");
                    continue;
                }
                var expected = PageTableBuilder.Resolve(res, new PageKey(3, tableLevel, x, y), 8, 4);
                Assert.Equal(expected, got, $"entry ({x},{y}) of {window}");
            }
        }
    }

    /// <summary>With L0..L4 resident everywhere, every entry of every window at every level has a page: no holes.</summary>
    [Test]
    public static void PinnedLevelsMeanNoHoles()
    {
        var res = new FakeResidency();
        int slot = 0;
        for (int level = 0; level <= 4; level++)
        for (int f = 0; f < 6; f++)
        for (int y = 0; y < 1 << level; y++)
        for (int x = 0; x < 1 << level; x++)
            res.Add(new PageKey(f, level, x, y), slot++);

        var rng = new Random(2);
        for (int i = 0; i < 60; i++)
        {
            var dir = CubeMapTests.RandomDirection(rng);
            int face = CubeMap.DirectionToFaceUv(dir, out double u, out double v);
            int level = rng.Next(0, 19);
            var window = PageTableWindow.CenteredOn(face, level, u, v, 32);
            var table = new uint[window.EntryCount];
            PageTableBuilder.Build(res, window, table);
            int n = 1 << level;
            for (int y = window.OriginY; y < window.OriginY + window.Height; y++)
            for (int x = window.OriginX; x < window.OriginX + window.Width; x++)
            {
                if (x >= n || y >= n) continue;
                var e = new PageTableEntry(table[window.StorageIndex(x, y)]);
                Assert.True(e.IsValid, $"hole at f{face} L{level} ({x},{y})");
                Assert.True(e.Level <= Math.Min(4, level));
            }
        }
    }

    [Test]
    public static void FadeRampsAfterUpload()
    {
        Assert.Equal(255, PageTableBuilder.FadeFor(10, 10, 0));
        Assert.Equal(0, PageTableBuilder.FadeFor(10, 10, 8));
        Assert.Equal(127, PageTableBuilder.FadeFor(14, 10, 8));
        Assert.Equal(255, PageTableBuilder.FadeFor(30, 10, 8));
    }

    /// <summary>
    /// The incremental updater always leaves the table exactly as a full rebuild would, through random uploads,
    /// evictions, fades, quiet frames and window slides (including windows hanging off the face).
    /// </summary>
    [Test]
    public static void UpdaterMatchesFullRebuild()
    {
        var rng = new Random(17);
        var pool = new PagePool(600);
        var centre = PageKey.FromDirection(SelectionTests.Starbase, 12);
        const int size = 32, fadeFrames = 4;
        var window = new PageTableWindow(3, 12, centre.X - 16, centre.Y - 16, size, size);
        var updater = new PageTableUpdater();
        var table = new uint[size * size];
        var expected = new uint[size * size];
        int incremental = 0, skipped = 0;
        for (long frame = 1; frame <= 1500; frame++)
        {
            // Residency churn: some frames busy, some quiet (fades must still advance).
            int changes = rng.Next(4) == 0 ? 0 : rng.Next(1, 6);
            for (int i = 0; i < changes; i++)
            {
                int level = rng.Next(0, 15);
                var anchor = centre.AncestorAt(Math.Min(level, 12));
                int n = 1 << level;
                int spread = level > 12 ? 1 << (level - 12) : 2;
                int x = Math.Clamp((anchor.X << Math.Max(0, level - 12)) + rng.Next(-spread * 20, spread * 20), 0, n - 1);
                int y = Math.Clamp((anchor.Y << Math.Max(0, level - 12)) + rng.Next(-spread * 20, spread * 20), 0, n - 1);
                var key = new PageKey(rng.Next(12) == 0 ? 2 : 3, level, x, y);
                if (pool.IsResident(key)) pool.Free(key);
                else pool.Allocate(key, frame, false, out _);
            }

            // Window motion: mostly small slides, sometimes a jump, sometimes off the face's edge.
            int r = rng.Next(20);
            if (r < 6) window = window with { OriginX = window.OriginX + rng.Next(-4, 5), OriginY = window.OriginY + rng.Next(-4, 5) };
            else if (r == 6) window = window with { OriginX = centre.X + rng.Next(-200, 200), OriginY = centre.Y + rng.Next(-200, 200) };
            else if (r == 7) window = window with { OriginX = -rng.Next(1, size), OriginY = (1 << 12) - rng.Next(1, size) };

            int written = updater.Update(pool, window, table, frame, fadeFrames);
            if (!updater.LastUpdateWasFull) incremental++;
            if (written == 0) skipped++;
            PageTableBuilder.Build(pool, window, expected, frame, fadeFrames);
            for (int i = 0; i < expected.Length; i++)
                if (expected[i] != table[i])
                    Assert.Fail($"frame {frame}, {window}, cell {i}: expected {new PageTableEntry(expected[i])}, got {new PageTableEntry(table[i])}");
        }
        Assert.True(incremental > 500, $"the incremental path ran ({incremental} of 1500)");
        Assert.True(skipped > 20, $"quiet frames with settled fades write nothing ({skipped})");
    }

    /// <summary>
    /// A page uploaded just before streaming goes quiet still fades all the way in: the updater keeps rewriting
    /// its entries although residency (and so the pool's generation) no longer changes.
    /// </summary>
    [Test]
    public static void FadeCompletesAfterStreamingGoesQuiet()
    {
        var pool = new PagePool(16);
        var page = new PageKey(1, 5, 10, 10);
        pool.Allocate(page.AncestorAt(0), 0, false, out _);
        pool.Allocate(page, 100, false, out _);
        var window = new PageTableWindow(1, 7, 36, 36, 16, 16);
        var table = new uint[window.EntryCount];
        var updater = new PageTableUpdater();
        int cell = window.StorageIndex(41, 41); // a descendant of the page
        for (long frame = 100; frame <= 112; frame++)
        {
            int written = updater.Update(pool, window, table, frame, fadeFrames: 8);
            var e = new PageTableEntry(table[cell]);
            Assert.Equal(5, e.Level);
            Assert.Equal(PageTableBuilder.FadeFor(frame, 100, 8), e.Fade, $"fade at frame {frame}");
            if (frame <= 108) Assert.True(written > 0, $"frame {frame} rewrote the fading page");
            else Assert.Equal(0, written, $"frame {frame}: fully faded and nothing changed");
        }
        Assert.Equal(255, new PageTableEntry(table[cell]).Fade);
        Assert.Equal(0, updater.FadingCount);
    }

    /// <summary>Sliding a toroidal window keeps every surviving page at the same storage index.</summary>
    [Test]
    public static void ToroidalWindowKeepsOverlap()
    {
        var res = new FakeResidency();
        for (int x = 0; x < 64; x++)
        for (int y = 0; y < 64; y++)
            res.Add(new PageKey(1, 6, x, y), (x * 64 + y) % 8000);
        var a = new PageTableWindow(1, 6, 10, 20, 16, 16);
        var b = a with { OriginX = 13, OriginY = 18 };
        var ta = new uint[256];
        var tb = new uint[256];
        PageTableBuilder.Build(res, a, ta);
        PageTableBuilder.Build(res, b, tb);
        int overlap = 0;
        for (int y = 20; y < 34; y++)
        for (int x = 13; x < 26; x++)
        {
            Assert.Equal(a.StorageIndex(x, y), b.StorageIndex(x, y));
            Assert.Equal(ta[a.StorageIndex(x, y)], tb[b.StorageIndex(x, y)]);
            overlap++;
        }
        Assert.Equal(14 * 13, overlap);
        Assert.Equal(new PageTableWindow(0, 3, 0, 0, 32, 32), PageTableWindow.CenteredOn(0, 3, 0.5, 0.5, 32));
        Assert.Equal(new PageTableWindow(0, 10, 1024 - 32, 0, 32, 32), PageTableWindow.CenteredOn(0, 10, 0.9999, 0.0001, 32));
    }
}
