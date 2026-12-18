namespace EarthStream.Bake.Net;

/// <summary>Another process (game or prefetch tool) already uses this cache root.</summary>
public sealed class CacheLockedException(string root, Exception? inner = null)
    : IOException($"Cache root '{root}' is in use by another process (lock file held). Close the other EarthStream process or use a different cache folder.", inner)
{
    public string Root { get; } = root;
}

/// <summary>The cache root cannot be made or written (a read-only or missing drive, no permission).</summary>
public sealed class CacheFolderException(string root, Exception inner)
    : IOException($"Cache folder '{root}' cannot be made or written: {inner.Message}", inner)
{
    public string Root { get; } = root;
}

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

    /// <summary>Takes the lock (making the folder if need be).</summary>
    /// <exception cref="CacheFolderException">The folder cannot be made, or the lock file cannot be written there.</exception>
    /// <exception cref="CacheLockedException">Another process holds the lock.</exception>
    public static CacheRootLock Acquire(string root)
    {
        try
        {
            root = Path.GetFullPath(root);
            Directory.CreateDirectory(root);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new CacheFolderException(root, e);
        }
        try
        {
            var fs = new FileStream(Path.Combine(root, "cache.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return new CacheRootLock(fs, root);
        }
        catch (UnauthorizedAccessException e) { throw new CacheFolderException(root, e); }
        catch (DirectoryNotFoundException e) { throw new CacheFolderException(root, e); }
        catch (IOException e) { throw new CacheLockedException(root, e); }
    }

    public void Dispose() => Interlocked.Exchange(ref _stream, null)?.Dispose();
}
