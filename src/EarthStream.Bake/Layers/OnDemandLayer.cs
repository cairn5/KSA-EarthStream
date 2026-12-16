using EarthStream.Bake.Baking;
using EarthStream.Core;

namespace EarthStream.Bake.Layers;

/// <summary>
/// One on-demand albedo layer (design 10): Sentinel-2 for everyone, aerials where published. The scheduler and
/// page cache (section 10.5/10.6) see only this. A bake may ask the context for pages of other layers (ladder
/// colour matching, design 10 §1b); the context returns them from the cache or bakes them first.
/// </summary>
public interface IOnDemandLayer
{
    /// <summary>Folder and display name, e.g. "ondemand_s2". Also the cache folder under pages/.</summary>
    string Name { get; }

    /// <summary>Cache group for deletion from the in-game window: "worldcover" (Sentinel-2) or "aerials".</summary>
    string CacheGroup { get; }

    int MinLevel { get; }
    int MaxLevel { get; }
    int Priority { get; }
    string Attribution { get; }

    /// <summary>Bumped whenever the bake output changes (tone, filter, sources); cached pages with another version are rebaked.</summary>
    int BakeVersion { get; }

    /// <summary>The part of <see cref="BakeVersion"/> that only new code changes, not a setting: when it does, the old pages go at once.</summary>
    int CodeVersion => BakeVersion;

    /// <summary>Cheap, no network: might this layer have data for the page? False means never ask.</summary>
    bool MayCover(PageKey key);

    /// <summary>
    /// Bakes one page. Returns null when the layer has no data there (all sources missing), so the caller can
    /// remember it. Throws <see cref="SourceUnavailableException"/> (transient) when it should be retried later.
    /// </summary>
    Task<BakedPage?> BakeAsync(PageKey key, IBakeContext context, CancellationToken ct);
}

/// <summary>A baked page: straight-alpha sRGB RGBA8, 256 x 256 (format.md §2), and its pack blob.</summary>
public sealed record BakedPage(PageKey Key, byte[] Rgba, byte[] Blob, bool IsConstant);

/// <summary>What a bake may use besides its own sources.</summary>
public interface IBakeContext
{
    /// <summary>Opens a source file by URL or path (the shared range fetcher and its caches).</summary>
    IRangeSource Open(string urlOrPath);

    /// <summary>
    /// The page of another on-demand layer, from the cache or baked first (the scheduler bakes dependencies before
    /// dependants). Null if that layer has no data there. Throws <see cref="SourceUnavailableException"/> (transient)
    /// if it cannot be had now.
    /// </summary>
    Task<BakedPage?> GetPageAsync(string layerName, PageKey key, CancellationToken ct);
}
