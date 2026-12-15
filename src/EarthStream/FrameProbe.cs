using System.Diagnostics;

namespace EarthStream;

/// <summary>
/// Stutter diagnosis (mod.toml <c>frameProbe = true</c>): times EarthStream's work on the game's main thread per frame,
/// and the .NET garbage collector's pauses (which stop every thread, the game's included), then logs a summary every
/// 5 s. Each frame longer than <see cref="HitchMs"/> is put down to the largest of: a GC pause, one EarthStream
/// section, or "game" (neither: the game itself, the GPU, or the OS).
/// </summary>
/// <remarks>Off: every call is one bool test. On: a few Stopwatch reads per frame and no allocation per frame.</remarks>
internal static class FrameProbe
{
    public enum Section { Vt, OnDemandPump, Tick, Upload, Heights, Solvers, Buildings, Clutter, Select, Merge, Residency, Clip, Count }

    private const double HitchMs = 25.0;
    private const double ReportSeconds = 5.0;
    private const int MaxFrames = 2048;

    private static readonly string[] Names = ["vt", "pump", "tick", "upload", "heights", "solvers", "buildings", "clutter", "tick.select", "tick.merge", "tick.residency", "tick.clip"];
    private static readonly double TickMs = 1000.0 / Stopwatch.Frequency;

    public static bool Enabled { get; set; }

    // Current frame.
    private static readonly long[] Ticks = new long[(int)Section.Count];
    private static long _frameStart;
    private static TimeSpan _pauseAtStart;
    private static int _gen2AtStart;

    // Report window.
    private static readonly float[] FrameMs = new float[MaxFrames];
    private static int _frames;
    private static readonly double[] SectionSum = new double[(int)Section.Count];
    private static readonly double[] SectionMax = new double[(int)Section.Count];
    private static double _gcPauseSum, _gcPauseMax;
    private static int _hitches, _hitchGc, _hitchGame, _gen2;
    private static readonly int[] HitchBySection = new int[(int)Section.Count];
    private static double _worstMs;
    private static string _worst = "";
    private static long _windowStart;
    private static long _allocAtWindow;
    private static int _gen0AtWindow, _gen1AtWindow;

    /// <summary>Times one section on the main thread: <c>using var _ = FrameProbe.Time(Section.Upload);</c></summary>
    public static Scope Time(Section section) => new(Enabled ? section : Section.Count, Enabled ? Stopwatch.GetTimestamp() : 0);

    public readonly struct Scope(Section section, long start) : IDisposable
    {
        public void Dispose()
        {
            if (section != Section.Count)
                Ticks[(int)section] += Stopwatch.GetTimestamp() - start;
        }
    }

    /// <summary>Adds Stopwatch ticks measured elsewhere (sub-sections of a timed section).</summary>
    public static void Add(Section section, long ticks)
    {
        if (Enabled)
            Ticks[(int)section] += ticks;
    }

    /// <summary>Extra text for the report (e.g. the engine's wanted counts), read once per report.</summary>
    public static Func<string>? Extra { get; set; }

    /// <summary>Called once per frame, first thing in the imagery pre-render hook: closes the last frame.</summary>
    public static void FrameBoundary()
    {
        if (!Enabled)
            return;
        long now = Stopwatch.GetTimestamp();
        TimeSpan pause = GC.GetTotalPauseDuration();
        int gen2 = GC.CollectionCount(2);
        if (_frameStart != 0)
            CloseFrame(now, pause, gen2);
        else
            StartWindow(now);
        _frameStart = now;
        _pauseAtStart = pause;
        _gen2AtStart = gen2;
        Array.Clear(Ticks);
        if ((now - _windowStart) * TickMs >= ReportSeconds * 1000.0)
        {
            Report(now);
            StartWindow(now);
        }
    }

    private static void CloseFrame(long now, TimeSpan pause, int gen2)
    {
        double frame = (now - _frameStart) * TickMs;
        double gc = (pause - _pauseAtStart).TotalMilliseconds;
        if (_frames < MaxFrames)
            FrameMs[_frames] = (float)frame;
        _frames++;
        _gcPauseSum += gc;
        _gcPauseMax = Math.Max(_gcPauseMax, gc);
        _gen2 += gen2 - _gen2AtStart;

        int top = -1;
        double topMs = 0;
        for (int i = 0; i < (int)Section.Count; i++)
        {
            double ms = Ticks[i] * TickMs;
            SectionSum[i] += ms;
            SectionMax[i] = Math.Max(SectionMax[i], ms);
            // vt contains pump, tick and upload, and tick its parts: attribute a hitch to the finest section.
            if (i != (int)Section.Vt && i != (int)Section.Tick && ms > topMs) { topMs = ms; top = i; }
        }
        if (frame < HitchMs)
            return;
        _hitches++;
        if (gc >= topMs && gc >= 4.0) _hitchGc++;
        else if (top >= 0 && topMs >= 4.0) HitchBySection[top]++;
        else _hitchGame++;
        if (frame > _worstMs)
        {
            _worstMs = frame;
            _worst = $"{frame:F0} ms: gc {gc:F1}, gen2 {gen2 - _gen2AtStart}, " + string.Join(", ",
                Enumerable.Range(1, (int)Section.Count - 1).Where(i => Ticks[i] * TickMs >= 0.5).Select(i => $"{Names[i]} {Ticks[i] * TickMs:F1}"));
        }
    }

    private static void StartWindow(long now)
    {
        _windowStart = now;
        _frames = 0;
        Array.Clear(SectionSum);
        Array.Clear(SectionMax);
        Array.Clear(HitchBySection);
        _gcPauseSum = _gcPauseMax = 0;
        _hitches = _hitchGc = _hitchGame = _gen2 = 0;
        _worstMs = 0;
        _worst = "";
        _allocAtWindow = GC.GetTotalAllocatedBytes();
        _gen0AtWindow = GC.CollectionCount(0);
        _gen1AtWindow = GC.CollectionCount(1);
    }

    private static void Report(long now)
    {
        if (_frames == 0)
            return;
        double seconds = (now - _windowStart) * TickMs / 1000.0;
        int n = Math.Min(_frames, MaxFrames);
        float[] sorted = FrameMs.AsSpan(0, n).ToArray();
        Array.Sort(sorted);
        double p50 = sorted[n / 2], p99 = sorted[Math.Min(n - 1, (int)(n * 0.99))], max = sorted[n - 1];
        double allocMBs = (GC.GetTotalAllocatedBytes() - _allocAtWindow) / 1048576.0 / seconds;
        string sections = string.Join(", ", Enumerable.Range(0, (int)Section.Count - 1)
            .Where(i => SectionMax[i] >= 0.1)
            .Select(i => $"{Names[i]} {SectionSum[i] / _frames:F2}/{SectionMax[i]:F1}"));
        string hitchSections = string.Join(", ", Enumerable.Range(0, (int)Section.Count - 1)
            .Where(i => HitchBySection[i] > 0).Select(i => $"{Names[i]} {HitchBySection[i]}"));
        var mem = GC.GetGCMemoryInfo();
        Log.Info($"FrameProbe {seconds:F1}s: {_frames} frames ({_frames / seconds:F0} fps), frame p50 {p50:F1} p99 {p99:F1} max {max:F1} ms; " +
                 $"hitches >{HitchMs:F0} ms {_hitches} (gc {_hitchGc}, game {_hitchGame}{(hitchSections.Length > 0 ? ", " + hitchSections : "")}); " +
                 $"main-thread ms avg/max: {sections}; gc pause sum {_gcPauseSum:F0} max {_gcPauseMax:F1} ms, " +
                 $"collections gen0 {GC.CollectionCount(0) - _gen0AtWindow} gen1 {GC.CollectionCount(1) - _gen1AtWindow} gen2 {_gen2}, " +
                 $"alloc {allocMBs:F0} MB/s, heap {mem.HeapSizeBytes / 1048576} MB; {Extra?.Invoke()}; worst {_worst}");
    }
}
