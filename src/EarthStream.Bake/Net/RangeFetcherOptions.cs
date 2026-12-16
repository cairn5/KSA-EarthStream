namespace EarthStream.Bake.Net;

/// <summary>Settings for a <see cref="RangeFetcher"/>. All have sensible defaults.</summary>
public sealed class RangeFetcherOptions
{
    /// <summary>Cache root folder. Null = no disk caching (memory only, no lock file, headers not persisted).</summary>
    public string? CacheRoot { get; init; }

    /// <summary>Global cap on simultaneous upstream requests.</summary>
    public int MaxConcurrency { get; init; } = 6;

    /// <summary>Timeout of one upstream attempt (headers plus body).</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Retries after the first attempt, for 5xx / 408 / 429 / network errors / timeouts.</summary>
    public int MaxRetries { get; init; } = 3;

    /// <summary>First backoff delay; doubles per retry, with jitter (50%..100% of the nominal value).</summary>
    public TimeSpan BaseRetryDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Upper bound for any single wait between retries, including a server's Retry-After.</summary>
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Memory LRU capacity in bytes (blocks as received).</summary>
    public long MemoryCacheBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>Disk LRU capacity in bytes.</summary>
    public long DiskCacheBytes { get; init; } = 2L * 1024 * 1024 * 1024;

    /// <summary>
    /// If a server answers a range request with 200 and the whole body, we read (and discard) up to this many
    /// bytes to reach the wanted slice; beyond it the request fails rather than download the file.
    /// </summary>
    public long MaxFullBodyReadBytes { get; init; } = 32L * 1024 * 1024;

    public string UserAgent { get; init; } = "EarthStream-mod/0.1 (+https://github.com/cairn5/KSA-EarthStream)";

    /// <summary>Initial state of <see cref="RangeFetcher.Offline"/>.</summary>
    public bool Offline { get; init; }
}
