using EarthStream.Bake.Cache;
using EarthStream.Bake.Layers;
using EarthStream.Bake.Schedule;
using EarthStream.Core;
using EarthStream.Core.Packs;
using EarthStream.Core.Streaming;

namespace EarthStream.OnDemand;

/// <summary>
/// One on-demand layer as an albedo page source (design 10 §3): coverage from the layer, pages from the page cache, and
/// a bake request plus <see cref="PageLoadStatus.Deferred"/> on a miss. It never touches the network on an IO thread.
/// </summary>
/// <remarks>
/// <para><b>HasPage</b> is the layer's coverage (no network, no disk) minus pages known to have no data (persisted
/// markers) and pages that failed this session. <b>MayHaveData</b> is true above the layer's levels (any coarser key may
/// have covered descendants) and the coverage within them.</para>
/// <para><b>Load</b>: a cached page decodes as Loaded; a no-data marker or a session failure is Missing (the layers below
/// show); anything else asks the scheduler for a bake (camera lane, or look-ahead when the load itself is a predictor
/// request: <see cref="PageLoader.CurrentLoadPriority"/>, with the request's screen error so camera bakes follow the
/// residency's order) and answers Deferred. The camera lane is then kept in step with the view by
/// <see cref="OnDemandRuntime.Pump"/> (<see cref="BakeScheduler.SetCameraWants"/>).</para>
/// <para>Fail-soft: an exception anywhere in here switches the whole on-demand tier off for the session (one log
/// line, through <paramref name="fail"/>); the source then has no pages and the local and stock imagery stays.</para>
/// </remarks>
internal sealed class OnDemandPageSource(IOnDemandLayer layer, PageCache cache, BakeScheduler scheduler, Func<bool> enabled,
    Action<string, Exception> fail) : IPageSource
{
    public IOnDemandLayer Layer => layer;

    /// <summary>Loads served from the cache, and loads answered Deferred, this session.</summary>
    public long Hits => Interlocked.Read(ref _hits);
    public long Misses => Interlocked.Read(ref _misses);
    private long _hits, _misses;

    public bool HasPage(PageKey key)
    {
        if (!enabled()) return false;
        try
        {
            return layer.MayCover(key) && !cache.IsNoData(layer.Name, key, layer.BakeVersion) && !scheduler.IsFailed(layer.Name, key);
        }
        catch (Exception ex)
        {
            fail($"{layer.Name}: coverage check", ex);
            return false;
        }
    }

    public bool MayHaveData(PageKey key)
    {
        if (!enabled() || key.Level > layer.MaxLevel) return false;
        if (key.Level < layer.MinLevel) return true;
        try
        {
            // Not under a no-data page: over open sea the camera walk would otherwise descend to the finest level
            // through pages that cannot count toward its budget (stutter 15 Dec).
            return layer.MayCover(key) && !cache.IsNoDataAtOrAbove(layer.Name, key, layer.BakeVersion, layer.MinLevel);
        }
        catch (Exception ex)
        {
            fail($"{layer.Name}: coverage check", ex);
            return false;
        }
    }

    public PageLoadStatus Load(PageKey key, Span<byte> rgba)
    {
        if (!enabled()) return PageLoadStatus.Missing;
        try
        {
            switch (cache.TryGet(layer.Name, key, layer.BakeVersion, out var page))
            {
                case PageCacheStatus.NoData:
                    return PageLoadStatus.Missing;
                case PageCacheStatus.Hit:
                    try
                    {
                        PackFormat.DecodeBlob(page.Blob, page.IsConstant, rgba);
                        Interlocked.Increment(ref _hits);
                        return PageLoadStatus.Loaded;
                    }
                    catch (InvalidDataException)
                    {
                        cache.Remove(layer.Name, key); // passed its CRC but does not inflate: bake it again
                    }
                    break;
            }
            if (scheduler.IsFailed(layer.Name, key) || !layer.MayCover(key)) return PageLoadStatus.Missing;
            if (cache.IsNoDataAtOrAbove(layer.Name, key, layer.BakeVersion, layer.MinLevel)) return PageLoadStatus.Missing;

            PagePriority priority = PageLoader.CurrentLoadPriority;
            bool ahead = priority.DueSeconds > 0 && double.IsFinite(priority.DueSeconds);
            scheduler.Request(layer.Name, key, ahead ? BakeLane.Lookahead : BakeLane.Camera, ahead ? priority.DueSeconds : 0, priority.ScreenError);
            Interlocked.Increment(ref _misses);
            return PageLoadStatus.Deferred;
        }
        catch (Exception ex)
        {
            fail($"{layer.Name}: loading {key}", ex);
            return PageLoadStatus.Missing;
        }
    }
}
