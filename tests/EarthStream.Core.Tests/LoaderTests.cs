using System.Diagnostics;
using EarthStream.Core.Streaming;

namespace EarthStream.Core.Tests;

public static class LoaderTests
{
    /// <summary>Drains until <paramref name="count"/> results arrived (or 10 s passed).</summary>
    internal static List<LoadedPage> DrainUntil(PageLoader loader, int count, int maxLoadedPerDrain = int.MaxValue)
    {
        var results = new List<LoadedPage>();
        var sw = Stopwatch.StartNew();
        while (results.Count < count && sw.Elapsed < TimeSpan.FromSeconds(10))
        {
            if (loader.Drain(results, maxLoadedPerDrain) == 0) Thread.Sleep(1);
        }
        Assert.True(results.Count >= count, $"only {results.Count}/{count} loads finished in time");
        return results;
    }

    private static PageKey Key(int i) => new(3, 10, i, 7);

    /// <summary>Starts a gated load on the (single) worker and waits until it is in flight.</summary>
    private static PageKey Block(PageLoader loader, SyntheticSource source)
    {
        var blocker = new PageKey(0, 0, 0, 0);
        loader.Request(blocker, PagePriority.Pinned(0));
        Assert.True(source.LoadStarted.Wait(TimeSpan.FromSeconds(5)), "worker picked up the blocker");
        return blocker;
    }

    [Test]
    public static void LoadsDecodeOnWorkersAndDrainOnCaller()
    {
        var source = new SyntheticSource();
        using var loader = new PageLoader(source, workerCount: 3);
        for (int i = 0; i < 40; i++) Assert.Equal(RequestResult.Queued, loader.Request(Key(i), PagePriority.Now(10, i)));
        var results = DrainUntil(loader, 40);
        foreach (var r in results)
        {
            Assert.Equal(PageLoadStatus.Loaded, r.Status);
            Assert.Equal(r.Key.Value, SyntheticSource.KeyIn(r.Rgba), "pixels belong to the key");
            r.Release();
            Assert.True(r.Rgba.IsEmpty, "released");
        }
        Assert.Equal(40, results.Select(r => r.Key).Distinct().Count());
        Assert.Equal(RequestResult.Queued, loader.Request(Key(0), PagePriority.Now(10, 0)), "drained keys can be requested again");
    }

    [Test]
    public static void ServesMostUrgentFirst()
    {
        var source = new SyntheticSource { Gate = new ManualResetEventSlim(false) };
        using var loader = new PageLoader(source, workerCount: 1);
        Block(loader, source);

        var priorities = new[]
        {
            new PagePriority(5.0, 3, 0), new PagePriority(0, 12, 2), new PagePriority(0, 4, 1),
            new PagePriority(0, 12, 9), new PagePriority(30, 0, 0), new PagePriority(0.2, 2, 0),
        };
        for (int i = 0; i < priorities.Length; i++) loader.Request(Key(i), priorities[i]);
        // Re-prioritising a queued request moves it.
        loader.Request(Key(4), PagePriority.Now(1, 0));

        source.Gate.Set();
        DrainUntil(loader, priorities.Length + 1).ForEach(r => r.Release());
        var order = source.LoadOrder.Skip(1).Select(k => k.X).ToArray();
        // Due bucket 0 (0, 0.2): by level then error; then 5 s; nothing at 30 s any more.
        Assert.Equal("4,5,2,3,1,0", string.Join(",", order));
    }

    [Test]
    public static void CancelledRequestsNeverArrive()
    {
        var source = new SyntheticSource { Gate = new ManualResetEventSlim(false) };
        using var loader = new PageLoader(source, workerCount: 1);
        var blocker = Block(loader, source);
        for (int i = 0; i < 20; i++) loader.Request(Key(i), PagePriority.Now(10, 0));

        for (int i = 0; i < 20; i += 2) Assert.True(loader.Cancel(Key(i)));
        Assert.True(loader.Cancel(blocker), "in-flight request can be cancelled");
        Assert.False(loader.IsPending(blocker));
        Assert.False(loader.Cancel(Key(0)), "already cancelled");
        Assert.Equal(1, loader.CancelWhere(k => k.X == 19));
        Assert.Equal(9, loader.QueuedCount);

        source.Gate.Set();
        var results = DrainUntil(loader, 9);
        Thread.Sleep(50);
        loader.Drain(results, int.MaxValue);
        var arrived = results.Select(r => r.Key.X).OrderBy(x => x).ToArray();
        Assert.Equal("1,3,5,7,9,11,13,15,17", string.Join(",", arrived));
        Assert.False(results.Any(r => r.Key == blocker), "cancelled in-flight result discarded");
        Assert.Equal(10, source.LoadCount, "blocker + 9 survivors; cancelled queued requests were never read");
        Assert.True(loader.LoadsDiscarded >= 1);
        results.ForEach(r => r.Release());
    }

    [Test]
    public static void CancelledThenRequestedAgainIsRevived()
    {
        var source = new SyntheticSource { Gate = new ManualResetEventSlim(false) };
        using var loader = new PageLoader(source, workerCount: 1);
        var blocker = Block(loader, source);
        loader.Cancel(blocker);
        Assert.Equal(RequestResult.AlreadyPending, loader.Request(blocker, PagePriority.Pinned(0)));
        source.Gate.Set();
        var results = DrainUntil(loader, 1);
        Assert.Equal(blocker, results[0].Key);
        results[0].Release();
    }

    [Test]
    public static void QueueIsBoundedAndKeepsTheMostUrgent()
    {
        var source = new SyntheticSource { Gate = new ManualResetEventSlim(false) };
        using var loader = new PageLoader(source, workerCount: 1, capacity: 4);
        var blocker = Block(loader, source);

        // Errors 1..4 fill the queue; 0 is worse than everything and is rejected; 9 and 8 displace 1 and 2.
        for (int e = 1; e <= 4; e++) Assert.Equal(RequestResult.Queued, loader.Request(Key(e), PagePriority.Now(10, e)));
        Assert.Equal(RequestResult.Rejected, loader.Request(Key(0), PagePriority.Now(10, 0)));
        Assert.Equal(RequestResult.Queued, loader.Request(Key(9), PagePriority.Now(10, 9)));
        Assert.Equal(RequestResult.Queued, loader.Request(Key(8), PagePriority.Now(10, 8)));
        Assert.Equal(4, loader.QueuedCount);
        Assert.Equal(2L, loader.RequestsDropped);
        Assert.False(loader.IsPending(Key(1)));

        source.Gate.Set();
        var results = DrainUntil(loader, 5);
        Thread.Sleep(50);
        loader.Drain(results, int.MaxValue);
        var loaded = results.Select(r => r.Key).ToHashSet();
        Assert.True(loaded.SetEquals(new[] { blocker, Key(3), Key(4), Key(8), Key(9) }), $"loaded {string.Join(" ", loaded)}");
        results.ForEach(r => r.Release());
    }

    [Test]
    public static void DrainRespectsBudgetButAlwaysReturnsMisses()
    {
        var source = new SyntheticSource(exists: k => k.X % 2 == 0);
        using var loader = new PageLoader(source, workerCount: 2);
        for (int i = 0; i < 10; i++) loader.Request(Key(i), PagePriority.Now(10, 0));
        var sw = Stopwatch.StartNew();
        while (loader.CompletedCount < 10 && sw.ElapsedMilliseconds < 5000) Thread.Sleep(1);

        var first = new List<LoadedPage>();
        loader.Drain(first, maxLoaded: 3);
        Assert.Equal(3, first.Count(r => r.Status == PageLoadStatus.Loaded));
        Assert.Equal(5, first.Count(r => r.Status == PageLoadStatus.Missing));
        var rest = new List<LoadedPage>();
        loader.Drain(rest, maxLoaded: 100);
        Assert.Equal(2, rest.Count);
        first.Concat(rest).ToList().ForEach(r => r.Release());
    }

    [Test]
    public static void ExceptionsBecomeFailedResults()
    {
        var source = new SyntheticSource();
        source.Throwing.Add(Key(1).Value);
        using var loader = new PageLoader(source, workerCount: 1);
        loader.Request(Key(1), PagePriority.Now(10, 0));
        loader.Request(Key(2), PagePriority.Now(10, 0));
        var results = DrainUntil(loader, 2);
        Assert.Equal(PageLoadStatus.Failed, results.Single(r => r.Key == Key(1)).Status);
        Assert.Equal(PageLoadStatus.Loaded, results.Single(r => r.Key == Key(2)).Status, "worker survived");
        results.ForEach(r => r.Release());
    }

    [Test]
    public static void DisposeStopsPromptly()
    {
        var source = new SyntheticSource { Gate = new ManualResetEventSlim(false) };
        var loader = new PageLoader(source, workerCount: 2);
        for (int i = 0; i < 50; i++) loader.Request(Key(i), PagePriority.Now(10, 0));
        Assert.True(source.LoadStarted.Wait(TimeSpan.FromSeconds(5)));
        var sw = Stopwatch.StartNew();
        var disposing = Task.Run(loader.Dispose);
        Thread.Sleep(20);
        source.Gate.Set(); // let in-flight loads finish
        Assert.True(disposing.Wait(TimeSpan.FromSeconds(5)), "dispose returned");
        Assert.AtMost(10, source.LoadCount, "queued loads were not started after dispose");
        Assert.Throws<ObjectDisposedException>(() => loader.Request(Key(0), PagePriority.Now(10, 0)));
    }
}
