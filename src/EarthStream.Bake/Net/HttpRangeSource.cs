namespace EarthStream.Bake.Net;

/// <summary>One remote file read through a shared <see cref="RangeFetcher"/> (create with <see cref="RangeFetcher.Open"/>).</summary>
public sealed class HttpRangeSource : IRangeSource
{
    private readonly RangeFetcher _fetcher;

    internal HttpRangeSource(RangeFetcher fetcher, string url) { _fetcher = fetcher; Id = url; }

    /// <summary>The URL.</summary>
    public string Id { get; }

    /// <summary>Total length once any response has revealed it (Content-Range total); otherwise null.</summary>
    public long? Length => _fetcher.KnownLength(Id);

    public ValueTask<ReadOnlyMemory<byte>> ReadAsync(long offset, int length, CancellationToken ct = default)
        => _fetcher.ReadAsync(Id, offset, length, ct);
}
