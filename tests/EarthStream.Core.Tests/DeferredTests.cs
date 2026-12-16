using System.Collections.Concurrent;
using EarthStream.Core.Packs;
using EarthStream.Core.Residency;
using EarthStream.Core.Streaming;
using EarthStream.Streaming;

namespace EarthStream.Core.Tests;

/// <summary>
/// A source whose pages are "baked" on demand: a page not yet in <see cref="Ready"/> answers Deferred and is
/// recorded in <see cref="Asked"/> (the bake request); <see cref="MakeReady"/> is the bake finishing.
/// </summary>
public sealed class DeferringSource(Func<PageKey, bool>? covers = null, byte alpha = 255, byte red = 200) : IPageSource
{
    private readonly Func<PageKey, bool> _covers = covers ?? (_ => true);
    private int _loads;

    public ConcurrentDictionary<ulong, bool> Ready { get; } = new();
    public ConcurrentQueue<(PageKey Key, PagePriority Priority)> Asked { get; } = new();
    public int Loads => Volatile.Read(ref _loads);

    public void MakeReady(PageKey key) => Ready[key.Value] = true;

    public bool HasPage(PageKey key) => _covers(key);
    public bool MayHaveData(PageKey key) => true;

    public PageLoadStatus Load(PageKey key, Span<byte> rgba)
    {
        Interlocked.Increment(ref _loads);
        if (!_covers(key)) return PageLoadStatus.Missing;
        if (!Ready.ContainsKey(key.Value))
        {
            Asked.Enqueue((key, PageLoader.CurrentLoadPriority));
            return PageLoadStatus.Deferred;
        }
        SyntheticSource.Fill(key, rgba);
        for (int i = 0; i < PageLayout.PageBytes; i += 4) { rgba[i] = red; rgba[i + 3] = alpha; }
        return PageLoadStatus.Loaded;
    }
}

public static class DeferredTests
{
    private static readonly PageKey P = new(2, 10, 300, 400);

    private static ResidencyManager NewManager(IPageSource source, int retryFrames = 0) =>
        new(source, new PageLoader(source, 1), new ResidencySettings
        {
            SlotCount = 256, UploadBudgetPerFrame = 8, PinnedMaxLevel = -1, PinCoarsestDataLevel = false,
            DeferredRetryFrames = retryFrames,
        }, ownsLoader: true);

    private static WantedSet Want(params PageKey[] keys)
    {
        var w = new WantedSet();
        foreach (var k in keys) w.Add(k, PagePriority.Now(k.Level, 4f));
        return w;
    }

    /// <summary>Runs frames until <paramref name="done"/>, releasing uploads; fails after the limit.</summary>
    private static void Frames(ResidencyManager rm, WantedSet wanted, Func<FrameUpdate, bool> done, int max = 2000)
    {
        for (int i = 0; i < max; i++)
        {
            var u = rm.Update(wanted);
            bool stop = done(u);
            foreach (var up in u.Uploads) up.Page.Release();
            if (stop) return;
            Thread.Sleep(1);
        }
        Assert.Fail($"condition not reached in {max} frames");
    }

    private static void Idle(ResidencyManager rm, WantedSet wanted, int frames)
    {
        for (int i = 0; i < frames; i++)
        {
            foreach (var up in rm.Update(wanted).Uploads) up.Page.Release();
            Thread.Sleep(1);
        }
    }

    [Test]
    public static void LoaderPassesDeferredAndThePriority()
    {
        var source = new DeferringSource();
        using var loader = new PageLoader(source, 1);
        var prio = new PagePriority(12.5, P.Level, 1f);
        loader.Request(P, prio);
        var output = new List<LoadedPage>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (output.Count == 0 && sw.ElapsedMilliseconds < 5000) { loader.Drain(output, 0); Thread.Sleep(1); }
        Assert.Equal(1, output.Count, "a Deferred result is drained even with no upload budget");
        Assert.Equal(PageLoadStatus.Deferred, output[0].Status);
        Assert.True(output[0].Rgba.IsEmpty, "no pixels");
        Assert.True(source.Asked.TryDequeue(out var asked));
        Assert.Equal(12.5, asked.Priority.DueSeconds, "the source saw the request's priority");
        Assert.Equal(0.0, PageLoader.CurrentLoadPriority.DueSeconds, "the main thread has no load priority");
        output[0].Release();
    }

    [Test]
    public static void DeferredIsNotMissingAndWaitsForTheReadyEvent()
    {
        var source = new DeferringSource();
        using var rm = NewManager(source);
        var wanted = Want(P);
        Frames(rm, wanted, u => u.DeferredLoads > 0);
        Assert.True(rm.IsDeferred(P));
        Assert.False(rm.IsKnownMissing(P), "Deferred never goes into the negative cache");

        int loads = source.Loads;
        Idle(rm, wanted, 50);
        Assert.Equal(loads, source.Loads, "no polling while waiting for the ready event");
        Assert.False(rm.Pool.IsResident(P));

        source.MakeReady(P);
        rm.NotifyReady(P);
        Assert.False(rm.IsDeferred(P));
        Frames(rm, wanted, _ => rm.Pool.IsResident(P));
    }

    [Test]
    public static void AReadyAncestorReleasesDeferredDescendants()
    {
        var source = new DeferringSource();
        using var rm = NewManager(source);
        PageKey child = P.Child(3), grandchild = P.Child(3).Child(0), other = new(2, 11, 0, 0);
        var wanted = Want(child, grandchild, other);
        Frames(rm, wanted, _ => rm.DeferredCount == 3);
        source.MakeReady(child);
        source.MakeReady(grandchild);
        rm.NotifyReady(P); // e.g. the fill ancestor of both became ready
        Assert.False(rm.IsDeferred(child));
        Assert.False(rm.IsDeferred(grandchild));
        Assert.True(rm.IsDeferred(other), "an unrelated page keeps waiting");
        Frames(rm, wanted, _ => rm.Pool.IsResident(child) && rm.Pool.IsResident(grandchild));
    }

    /// <summary>The bake finishes while the Deferred load is still on its way back: the page must not be parked.</summary>
    [Test]
    public static void AReadyEventDuringTheLoadIsNotLost()
    {
        var source = new DeferringSource();
        var gate = new ManualResetEventSlim(false);
        var gated = new GatedSource(source, gate);
        using var rm = NewManager(gated);
        var wanted = Want(P);
        rm.Update(wanted); // request issued; the worker blocks inside Load
        Assert.True(gated.Entered.Wait(5000), "the worker started the load");
        // Load has decided "Deferred" (the source answers before the gate); the bake finishes now and its event is drained.
        source.MakeReady(P);
        rm.NotifyReady(P);
        gate.Set();
        Frames(rm, wanted, _ => rm.Pool.IsResident(P), 500);
        Assert.False(rm.IsDeferred(P));
    }

    [Test]
    public static void DeferredPagesAreRetriedAfterTheSafetyNet()
    {
        var source = new DeferringSource();
        using var rm = NewManager(source, retryFrames: 20);
        var wanted = Want(P);
        Frames(rm, wanted, _ => rm.IsDeferred(P));
        int loads = source.Loads;
        Frames(rm, wanted, _ => source.Loads > loads, 200);
    }

    [Test]
    public static void FlushReloadsEverything()
    {
        var source = new DeferringSource();
        source.MakeReady(P);
        PageKey absent = new(1, 9, 1, 1);
        var partial = new DeferringSource(k => k != absent);
        partial.MakeReady(P);
        using var rm = NewManager(partial);
        var wanted = Want(P, absent);
        Frames(rm, wanted, _ => rm.Pool.IsResident(P) && rm.IsKnownMissing(absent));
        rm.Flush();
        Assert.False(rm.Pool.IsResident(P), "flushed");
        Assert.False(rm.IsKnownMissing(absent), "the negative cache is cleared");
        int loads = partial.Loads;
        Frames(rm, wanted, _ => rm.Pool.IsResident(P));
        Assert.True(partial.Loads > loads, "reloaded from the source");
    }

    [Test]
    public static void StackIsDeferredWhileALayerAboveTheOpaquePointIsComing()
    {
        var top = new DeferringSource(alpha: 128, red: 10);
        var bottom = new DeferringSource(alpha: 255, red: 250);
        var stack = new LayerStack([top, bottom]);
        var buf = new byte[PageLayout.PageBytes];

        Assert.Equal(PageLoadStatus.Deferred, stack.Load(P, buf));
        Assert.Equal(1, top.Asked.Count);
        Assert.Equal(1, bottom.Asked.Count, "the layer below is asked too, so its bake starts now");

        bottom.MakeReady(P);
        Assert.Equal(PageLoadStatus.Deferred, stack.Load(P, buf), "the top layer is still coming");
        top.MakeReady(P);
        Assert.Equal(PageLoadStatus.Loaded, stack.Load(P, buf));
        Assert.Equal(255, buf[100 * 4 + 3], "composited to opaque");

        // A Deferred layer below an opaque one does not matter.
        var opaqueTop = new DeferringSource(alpha: 255);
        opaqueTop.MakeReady(P);
        var comingBelow = new DeferringSource();
        Assert.Equal(PageLoadStatus.Loaded, new LayerStack([opaqueTop, comingBelow]).Load(P, buf));
        Assert.Equal(0, comingBelow.Asked.Count, "never reached");
    }

    [Test]
    public static void FillFromADeferredAncestorIsDeferred()
    {
        // Fine layer: P only, half transparent. Coarse layer: ancestors of P, coming.
        PageKey ancestor = P.AncestorAt(8);
        var fine = new DeferringSource(k => k == P, alpha: 100);
        fine.MakeReady(P);
        var coarse = new DeferringSource(k => k.Level <= 8);
        var source = new CoverageFillSource(new LayerStack([fine, coarse]), [fine, coarse]);
        var buf = new byte[PageLayout.PageBytes];

        Assert.Equal(PageLoadStatus.Deferred, source.Load(P, buf), "never show an unfilled page as final");
        Assert.True(coarse.Asked.Any(a => a.Key == ancestor), "the ancestor's bake was asked for");

        coarse.MakeReady(ancestor);
        Assert.Equal(PageLoadStatus.Loaded, source.Load(P, buf));
        Assert.True(CoverageFillSource.IsOpaque(buf));

        // The filled ancestor is cached; ClearCache forgets it, so a changed source is read again.
        int loads = coarse.Loads;
        source.Load(P, buf);
        Assert.Equal(loads, coarse.Loads, "ancestor served from the fill cache");
        source.ClearCache();
        source.Load(P, buf);
        Assert.True(coarse.Loads > loads, "read again after ClearCache");
    }

    /// <summary>Runs the inner source's Load, then blocks until the gate opens (the result is decided before the wait).</summary>
    private sealed class GatedSource(IPageSource inner, ManualResetEventSlim gate) : IPageSource
    {
        public ManualResetEventSlim Entered { get; } = new(false);
        public bool HasPage(PageKey key) => inner.HasPage(key);
        public bool MayHaveData(PageKey key) => inner.MayHaveData(key);
        public PageLoadStatus Load(PageKey key, Span<byte> rgba)
        {
            var status = inner.Load(key, rgba);
            Entered.Set();
            gate.Wait(TimeSpan.FromSeconds(10));
            return status;
        }
    }

    /// <summary>
    /// <see cref="ResidencyManager.CollectWaitingOnBakes"/> (performance pass, 15 Dec): the deferred pages still wanted,
    /// with their priorities from the last update; a deferred page no longer wanted is left out.
    /// </summary>
    [Test]
    public static void DeferredWaitingOnBakesFollowsWanted()
    {
        var src = new DeferringSource();
        using var rm = NewManager(src);
        var q = new PageKey(2, 10, 301, 400);
        var both = Want(P, q);
        Frames(rm, both, _ => rm.IsDeferred(P) && rm.IsDeferred(q));
        var list = new List<(PageKey Key, PagePriority Priority)>();
        Assert.Equal(2, rm.CollectWaitingOnBakes(list));
        Assert.Equal(4f, list[0].Priority.ScreenError);
        var only = Want(q);
        rm.Update(only);
        list.Clear();
        Assert.Equal(1, rm.CollectWaitingOnBakes(list));
        Assert.Equal(q, list[0].Key);
    }
}

