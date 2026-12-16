using EarthStream.Core.Buildings;

namespace EarthStream.Core.Tests;

public static class RangeAllocatorTests
{
    [Test]
    public static void FillsFreesAndJoins()
    {
        var a = new RangeAllocator(1000, 32); // 992 usable
        Assert.Equal(992L, a.Capacity);
        long x = a.Allocate(100), y = a.Allocate(320), z = a.Allocate(512);
        Assert.Equal(0L, x);
        Assert.Equal(128L, y, "lengths round up to the alignment");
        Assert.Equal(448L, z);
        Assert.Equal(-1L, a.Allocate(33), "32 left");
        a.Free(x);
        Assert.Equal(-1L, a.Allocate(200), "the hole is too short");
        a.Free(y);
        Assert.Equal(448L, a.LargestFree, "neighbours joined");
        a.Free(z);
        Assert.Equal(992L, a.LargestFree);
        Assert.Equal(0L, a.Used);
        Assert.Throws<ArgumentException>(() => a.Free(z));
    }

    [Test]
    public static void RandomUseNeverOverlaps()
    {
        var rng = new Random(5);
        var a = new RangeAllocator(1 << 20, 32);
        var live = new Dictionary<long, long>();
        for (int i = 0; i < 20_000; i++)
        {
            if (live.Count > 0 && rng.Next(100) < 48)
            {
                long at = live.Keys.ElementAt(rng.Next(live.Count));
                a.Free(at);
                live.Remove(at);
                continue;
            }
            long n = rng.Next(1, 60_000), o = a.Allocate(n);
            if (o < 0) continue;
            Assert.Equal(0L, o % 32);
            Assert.True(o + n <= a.Capacity);
            foreach (var (p, m) in live) Assert.True(o + n <= p || p + m <= o, "overlap");
            live[o] = n;
        }
        foreach (long o in live.Keys) a.Free(o);
        Assert.Equal(a.Capacity, a.LargestFree);
    }
}
