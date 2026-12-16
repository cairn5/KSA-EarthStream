using System.Buffers.Binary;
using EarthStream.Core.Streaming;

namespace EarthStream.Core.Tests;

/// <summary>
/// In-memory page source for residency and loader tests. Every page's pixels encode its key, so a test can
/// check that the right bytes arrived. Optionally blocks loads on a gate to make worker timing deterministic.
/// </summary>
public sealed class SyntheticSource : IPageSource
{
    private readonly Func<PageKey, bool> _exists;
    private readonly int _maxLevel;
    private int _loadCount;
    private readonly List<PageKey> _loadOrder = new();

    public SyntheticSource(int maxLevel = 18, Func<PageKey, bool>? exists = null)
    {
        _maxLevel = maxLevel;
        _exists = exists ?? (_ => true);
    }

    /// <summary>When set, each load waits for the gate before returning.</summary>
    public ManualResetEventSlim? Gate { get; set; }

    /// <summary>Set when a load starts (lets a test wait until a worker is busy).</summary>
    public SemaphoreSlim LoadStarted { get; } = new(0);

    /// <summary>Keys for which Load throws, to exercise the Failed path.</summary>
    public HashSet<ulong> Throwing { get; } = new();

    public int LoadCount => Volatile.Read(ref _loadCount);

    public PageKey[] LoadOrder { get { lock (_loadOrder) return _loadOrder.ToArray(); } }

    public bool HasPage(PageKey key) => key.Level <= _maxLevel && _exists(key);

    public bool MayHaveData(PageKey key) => key.Level <= _maxLevel;

    public PageLoadStatus Load(PageKey key, Span<byte> rgba)
    {
        Interlocked.Increment(ref _loadCount);
        lock (_loadOrder) _loadOrder.Add(key);
        LoadStarted.Release();
        Gate?.Wait(TimeSpan.FromSeconds(10));
        if (Throwing.Contains(key.Value)) throw new InvalidDataException($"synthetic failure for {key}");
        if (!HasPage(key)) return PageLoadStatus.Missing;
        Fill(key, rgba);
        return PageLoadStatus.Loaded;
    }

    /// <summary>Writes the key into the first 8 bytes and a key-derived colour everywhere else.</summary>
    public static void Fill(PageKey key, Span<byte> rgba)
    {
        uint colour = (uint)(key.Value * 0x9E3779B97F4A7C15UL >> 32) | 0xFF000000u;
        System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(rgba[..PageLayout.PageBytes]).Fill(colour);
        BinaryPrimitives.WriteUInt64LittleEndian(rgba, key.Value);
    }

    public static ulong KeyIn(ReadOnlySpan<byte> rgba) => BinaryPrimitives.ReadUInt64LittleEndian(rgba);
}
