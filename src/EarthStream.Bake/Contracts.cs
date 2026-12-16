namespace EarthStream.Bake;

/// <summary>
/// Random access to the bytes of one source file: a local file in tests and the prefetch tool's offline mode,
/// an HTTP range fetcher with caches in the client (design 10 §5). The TIFF reader sees only this.
/// Implementations must be safe to call from several threads at once.
/// </summary>
public interface IRangeSource
{
    /// <summary>Stable identity of the file (its URL or full path), used as a cache key.</summary>
    string Id { get; }

    /// <summary>Total length in bytes, if known without a request; otherwise null.</summary>
    long? Length { get; }

    /// <summary>
    /// Reads exactly <paramref name="length"/> bytes at <paramref name="offset"/>, or fewer only at the end of the file.
    /// Throws <see cref="SourceUnavailableException"/> when the source is missing (404) or unreachable after retries.
    /// </summary>
    ValueTask<ReadOnlyMemory<byte>> ReadAsync(long offset, int length, CancellationToken ct = default);
}

/// <summary>The source file does not exist (permanent) or cannot be reached now (transient).</summary>
public sealed class SourceUnavailableException(string id, bool permanent, string message, Exception? inner = null)
    : Exception($"{id}: {message}", inner)
{
    public string Id { get; } = id;
    public bool Permanent { get; } = permanent;
}

/// <summary>A local file as an <see cref="IRangeSource"/>.</summary>
public sealed class LocalFileRangeSource : IRangeSource, IDisposable
{
    private readonly Microsoft.Win32.SafeHandles.SafeFileHandle _handle;

    public LocalFileRangeSource(string path)
    {
        Id = Path.GetFullPath(path);
        _handle = File.OpenHandle(Id, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
        Length = RandomAccess.GetLength(_handle);
    }

    public string Id { get; }
    public long? Length { get; }

    public void Dispose() => _handle.Dispose();

    public ValueTask<ReadOnlyMemory<byte>> ReadAsync(long offset, int length, CancellationToken ct = default)
    {
        long avail = Math.Max(0, Length!.Value - offset);
        var buf = new byte[(int)Math.Min(length, avail)];
        int read = 0;
        while (read < buf.Length)
        {
            int n = RandomAccess.Read(_handle, buf.AsSpan(read), offset + read);
            if (n == 0) break;
            read += n;
        }
        return ValueTask.FromResult<ReadOnlyMemory<byte>>(buf.AsMemory(0, read));
    }
}
