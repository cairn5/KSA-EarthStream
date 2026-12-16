using System.Diagnostics;

namespace EarthStream;

/// <summary>
/// Collects garbage little and often while the mod bakes. A collection holds the whole game still for as long as it takes
/// to move the small objects in use, and the longer the runtime waits, the more of them there are: left to itself, about
/// once a second, 8 to 10 MB and 10 to 25 ms; with a budget ten times as large, 27 MB and 60 to 80 ms (16 Dec,
/// tonight-sweep with empty caches). Every 200 ms: 3 ms each, 3 of 350 over 8 ms. Nothing is done while little memory is asked for: the game alone makes next to none.
/// </summary>
internal static class GcPacer
{
    /// <summary>New memory, large arrays included, that makes a collection worth its pause.</summary>
    private const long WorthBytes = 2 << 20;

    private static Thread? _thread;
    private static ManualResetEventSlim? _stop;

    /// <summary>Starts with <paramref name="everyMs"/> between collections; 0 = leave it to the runtime.</summary>
    public static void Start(int everyMs)
    {
        Stop();
        if (everyMs <= 0) return;
        var stop = _stop = new ManualResetEventSlim();
        // Above normal, as the game waits for it.
        _thread = new Thread(() => Loop(everyMs, stop)) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "EarthStream collections" };
        _thread.Start();
    }

    public static void Stop()
    {
        _stop?.Set();
        _thread?.Join(1000);
        _thread = null;
        _stop = null;
    }

    private static void Loop(int everyMs, ManualResetEventSlim stop)
    {
        int seen = GC.CollectionCount(0);
        long bytes = GC.GetTotalAllocatedBytes(), since = Stopwatch.GetTimestamp();
        while (!stop.Wait(Math.Max(10, everyMs / 4)))
        {
            int count = GC.CollectionCount(0);
            if (count != seen) // the runtime came first
            {
                (seen, bytes, since) = (count, GC.GetTotalAllocatedBytes(), Stopwatch.GetTimestamp());
                continue;
            }
            if (Stopwatch.GetElapsedTime(since).TotalMilliseconds < everyMs || GC.GetTotalAllocatedBytes() - bytes < WorthBytes) continue;
            GC.Collect(1, GCCollectionMode.Forced, blocking: true); // generation 0 alone leaves the moving of 1 to the runtime
            (seen, bytes, since) = (GC.CollectionCount(0), GC.GetTotalAllocatedBytes(), Stopwatch.GetTimestamp());
        }
    }
}
