namespace EarthStream.Bake.Net;

/// <summary>Another process (game or prefetch tool) already uses this cache root.</summary>
public sealed class CacheLockedException(string root, Exception? inner = null)
    : IOException($"Cache root '{root}' is in use by another process (lock file held). Close the other EarthStream process or use a different cache folder.", inner);

/// <summary>
/// Exclusive lock on a cache root: <c>&lt;root&gt;\cache.lock</c> opened with FileShare.None and kept open.
/// The OS releases it when the process dies, so a crashed process never leaves a stale lock; the file itself
/// may remain on disk and is simply reopened.
/// </summary>
public sealed class CacheRootLock : IDisposable
{
    private FileStream? _stream;

    private CacheRootLock(FileStream stream, string root) { _stream = stream; Root = root; }

    public string Root { get; }

    /// <summary>Takes the lock or throws <see cref="CacheLockedException"/>.</summary>
    public static CacheRootLock Acquire(string root)
    {
        root = Path.GetFullPath(root);
        Directory.CreateDirectory(root);
        try
        {
            var fs = new FileStream(Path.Combine(root, "cache.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return new CacheRootLock(fs, root);
        }
        catch (IOException e) { throw new CacheLockedException(root, e); }
        catch (UnauthorizedAccessException e) { throw new CacheLockedException(root, e); }
    }

    public void Dispose() => Interlocked.Exchange(ref _stream, null)?.Dispose();
}
