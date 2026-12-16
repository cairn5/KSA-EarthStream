namespace EarthStream.Core.Streaming;

public enum PageLoadStatus
{
    /// <summary>The page was decoded into the destination buffer.</summary>
    Loaded,
    /// <summary>No layer has this page. Not an error: callers fall back to a coarser level or stock.</summary>
    Missing,
    /// <summary>The page exists but could not be read or decoded.</summary>
    Failed,
    /// <summary>
    /// Not available yet (an on-demand layer is baking it): keep showing the parent, do not remember the key as
    /// missing, and ask again when the source reports the page ready (<c>ResidencyManager.NotifyReady</c>).
    /// Carries no pixels.
    /// </summary>
    Deferred,
}

/// <summary>
/// Something that can produce decoded RGBA8 pages (<see cref="PageLayout.PageBytes"/> bytes, row 0 = smallest v).
/// Implementations must be safe to call from several IO worker threads at once.
/// </summary>
public interface IPageSource
{
    /// <summary>True if the page itself exists. Cheap (in-memory index), callable on the main thread.</summary>
    bool HasPage(PageKey key);

    /// <summary>
    /// True if the page or any page below it might exist. Selection uses this to stop refining where there is
    /// no data. Cheap, callable on the main thread; false positives are allowed, false negatives are not.
    /// </summary>
    bool MayHaveData(PageKey key);

    /// <summary>
    /// Decodes a page into <paramref name="rgba"/> (at least <see cref="PageLayout.PageBytes"/> long). May return
    /// <see cref="PageLoadStatus.Deferred"/> when the page is coming but not ready; it must never block on the network.
    /// <see cref="PageLoader.CurrentLoadPriority"/> holds the request's priority while a worker calls this.
    /// </summary>
    PageLoadStatus Load(PageKey key, Span<byte> rgba);
}
