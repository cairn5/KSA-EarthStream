using System.Buffers;

namespace EarthStream.Core.Streaming;

/// <summary>
/// The result of one load, handed from an IO worker to the main thread. If <see cref="Status"/> is
/// <see cref="PageLoadStatus.Loaded"/>, <see cref="Rgba"/> holds the decoded page in a pooled buffer: copy it to
/// GPU staging, then call <see cref="Release"/> exactly once.
/// </summary>
public sealed class LoadedPage
{
    private byte[]? _buffer;

    public PageKey Key { get; }
    public PageLoadStatus Status { get; }
    public PagePriority Priority { get; internal set; }
    /// <summary>Why the load failed, when <see cref="Status"/> is <see cref="PageLoadStatus.Failed"/>.</summary>
    public string? Error { get; }

    internal LoadedPage(PageKey key, PageLoadStatus status, PagePriority priority, byte[]? buffer, string? error)
    {
        Key = key;
        Status = status;
        Priority = priority;
        _buffer = buffer;
        Error = error;
    }

    /// <summary>The decoded RGBA8 page (<see cref="PageLayout.PageBytes"/> bytes); empty once released or if not loaded.</summary>
    public ReadOnlySpan<byte> Rgba => _buffer is null ? default : _buffer.AsSpan(0, PageLayout.PageBytes);

    /// <summary>Returns the pixel buffer to the pool. Safe to call more than once.</summary>
    public void Release()
    {
        var b = Interlocked.Exchange(ref _buffer, null);
        if (b != null) ArrayPool<byte>.Shared.Return(b);
    }
}
