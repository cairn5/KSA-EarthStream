using System.Diagnostics;
using System.Text.Json;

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
    public enum Section { Vt, OnDemandPump, Tick, Upload, Heights, Solvers, Buildings, Clutter, Select, Merge, Residency, Clip, Params, Predictor, Gui, ClutterApply, Night, Count }

    private const double HitchMs = 25.0;
    private const double ReportSeconds = 5.0;
    private const int MaxFrames = 2048;

    private static readonly string[] Names = ["vt", "pump", "tick", "upload", "heights", "solvers", "buildings", "clutter", "tick.select", "tick.merge", "tick.residency", "tick.clip", "params", "predictor", "gui", "gui.clutter", "night"];

    /// <summary>Sections not nested in another one: their sum is EarthStream's share of a frame.</summary>
    private static readonly Section[] TopLevel = [Section.Vt, Section.Heights, Section.Solvers, Section.Buildings, Section.Clutter, Section.Params, Section.Predictor, Section.Gui];
    private static readonly double TickMs = 1000.0 / Stopwatch.Frequency;

    public static bool Enabled { get; set; }

    // A capture: the driver's measurement of one camera sweep, independent of the 5 s reports.
    private static readonly List<double> CaptureOwn = [];
    private static readonly double[] CaptureSum = new double[(int)Section.Count];
    private static readonly double[] CaptureMax = new double[(int)Section.Count];
    private static bool _capturing, _enabledBefore;
    private static string _captureStallText = "";
    private static double _captureWorst, _captureGcSum, _captureGcMax, _captureUnexplained;
    private static string _captureWorstText = "";
    private static long _captureAlloc, _captureStart;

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

    public static void BeginCapture()
    {
        if (!_capturing)
            _enabledBefore = Enabled;
        Enabled = true;
        _capturing = true;
        _frameStart = 0;
        CaptureOwn.Clear();
        Array.Clear(CaptureSum);
        Array.Clear(CaptureMax);
        _captureWorst = _captureGcSum = _captureGcMax = _captureUnexplained = 0;
        _captureWorstText = _captureStallText = "";
        _cpu = default;
        _captureAlloc = GC.GetTotalAllocatedBytes();
        _captureStart = Stopwatch.GetTimestamp();
    }

    /// <summary>Ends the capture: EarthStream's main-thread time per frame since <see cref="BeginCapture"/>, as JSON.</summary>
    public static string EndCapture()
    {
        if (!_capturing)
            return "{}";
        _capturing = false;
        Enabled = _enabledBefore;
        double seconds = (Stopwatch.GetTimestamp() - _captureStart) * TickMs / 1000.0;
        int n = CaptureOwn.Count;
        double[] sorted = [.. CaptureOwn.Order()];
        double At(double q) => n == 0 ? 0 : Math.Round(sorted[Math.Min(n - 1, (int)(n * q))], 3);
        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["frames"] = n,
            ["ownP50Ms"] = At(0.5),
            ["ownP99Ms"] = At(0.99),
            ["ownMaxMs"] = n == 0 ? 0 : Math.Round(sorted[^1], 3),
            ["sections"] = Enumerable.Range(0, (int)Section.Count).Where(i => CaptureMax[i] >= 0.05)
                .ToDictionary(i => Names[i], i => new[] { Math.Round(CaptureSum[i] / Math.Max(1, n), 3), Math.Round(CaptureMax[i], 2) }),
            ["worstOwn"] = _captureWorstText,
            ["worstOtherMs"] = Math.Round(_captureUnexplained, 1),
            ["worstOther"] = _captureStallText,
            ["gcPauseSumMs"] = Math.Round(_captureGcSum, 1),
            ["gcPauseMaxMs"] = Math.Round(_captureGcMax, 1),
            ["allocMBs"] = Math.Round((GC.GetTotalAllocatedBytes() - _captureAlloc) / 1048576.0 / Math.Max(1e-3, seconds), 1),
            ["engine"] = Extra?.Invoke() ?? "",
        });
    }

    private static (double Main, double Process, double Waited) _cpu;

    /// <summary>Main-thread time spent waiting for the game's job schedulers so far (they can be starved by busy threads of ours).</summary>
    public static double GameWaitMs { get; set; }

    private static double ThreadCpuMs() =>
        GetThreadTimes(GetCurrentThread(), out _, out _, out long kernel, out long user) ? (kernel + user) / 10_000.0 : 0;

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern nint GetCurrentThread();

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool GetThreadTimes(nint thread, out long creation, out long exit, out long kernel, out long user);

    private static void CaptureFrame(double frameMs, double gcMs)
    {
        double own = 0;
        foreach (Section s in TopLevel)
            own += Ticks[(int)s] * TickMs;
        CaptureOwn.Add(own);
        for (int i = 0; i < (int)Section.Count; i++)
        {
            double ms = Ticks[i] * TickMs;
            CaptureSum[i] += ms;
            CaptureMax[i] = Math.Max(CaptureMax[i], ms);
        }
        _captureGcSum += gcMs;
        _captureGcMax = Math.Max(_captureGcMax, gcMs);
        (double Main, double Process, double Waited) before = _cpu;
        _cpu = (ThreadCpuMs(), Environment.CpuUsage.TotalTime.TotalMilliseconds, GameWaitMs);
        double other = frameMs - own - gcMs;
        if (other > _captureUnexplained)
        {
            _captureUnexplained = other;
            _captureStallText = before == default ? "" : $"frame {CaptureOwn.Count}, {frameMs:F0} ms: main thread ran {_cpu.Main - before.Main:F0} ms, "
                + $"waited {_cpu.Waited - before.Waited:F0} ms for the game's job threads; {(_cpu.Process - before.Process) / frameMs:F1} cores busy, {ThreadPool.ThreadCount} pool threads, {ThreadPool.PendingWorkItemCount} queued";
        }
        if (own > _captureWorst)
        {
            _captureWorst = own;
            _captureWorstText = $"frame {CaptureOwn.Count}, {own:F2} ms: gc {gcMs:F1}, {SectionText(0.2)}";
        }
    }

    private static string SectionText(double minMs) => string.Join(", ",
        Enumerable.Range(0, (int)Section.Count).Where(i => Ticks[i] * TickMs >= minMs).Select(i => $"{Names[i]} {Ticks[i] * TickMs:F2}"));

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

    /// <summary>Write down what the collector did in every frame it held up for 8 ms or more (predictTelemetry).</summary>
    public static bool LogPauses { get; set; }
    private static AllocationProbe? _allocations;

    private static string PauseText(double ms)
    {
        GCMemoryInfo g = GC.GetGCMemoryInfo(GCKind.Any), e = GC.GetGCMemoryInfo(GCKind.Ephemeral);
        if (e.Index > g.Index) g = e;
        return $"gc pause {ms:F1} ms: no. {g.Index}, gen{g.Generation}{(g.Concurrent ? " background" : "")}{(g.Compacted ? " compacting" : "")}, pauses "
            + string.Join("+", g.PauseDurations.ToArray().Select(d => $"{d.TotalMilliseconds:F1}"))
            + $" ms, promoted {g.PromotedBytes / 1048576.0:F1} MB, pinned {g.PinnedObjectsCount}, heap {g.HeapSizeBytes >> 20} MB, committed {g.TotalCommittedBytes >> 20} MB, generations after "
            + string.Join("/", g.GenerationInfo.ToArray().Select(i => $"{i.SizeAfterBytes / 1048576.0:F0}")) + " MB";
    }

    private static void CloseFrame(long now, TimeSpan pause, int gen2)
    {
        double frame = (now - _frameStart) * TickMs;
        double gc = (pause - _pauseAtStart).TotalMilliseconds;
        if (_capturing)
            CaptureFrame(frame, gc);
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
            // vt contains pump, tick and upload, tick its parts, and gui the clutter re-apply: attribute a hitch to the finest section.
            if (i != (int)Section.Vt && i != (int)Section.Tick && i != (int)Section.Gui && ms > topMs) { topMs = ms; top = i; }
        }
        if (gc >= 8 && LogPauses) Log.Info("FrameProbe: " + PauseText(gc));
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
        if (LogPauses)
        {
            if (_allocations == null) _allocations = new AllocationProbe();
            else Log.Info("FrameProbe: objects made in 5 s: " + _allocations.Take());
        }
        double seconds = (now - _windowStart) * TickMs / 1000.0;
        int n = Math.Min(_frames, MaxFrames);
        float[] sorted = FrameMs.AsSpan(0, n).ToArray();
        Array.Sort(sorted);
        double p50 = sorted[n / 2], p99 = sorted[Math.Min(n - 1, (int)(n * 0.99))], max = sorted[n - 1];
        double allocMBs = (GC.GetTotalAllocatedBytes() - _allocAtWindow) / 1048576.0 / seconds;
        string sections = string.Join(", ", Enumerable.Range(0, (int)Section.Count)
            .Where(i => SectionMax[i] >= 0.1)
            .Select(i => $"{Names[i]} {SectionSum[i] / _frames:F2}/{SectionMax[i]:F1}"));
        string hitchSections = string.Join(", ", Enumerable.Range(0, (int)Section.Count)
            .Where(i => HitchBySection[i] > 0).Select(i => $"{Names[i]} {HitchBySection[i]}"));
        var mem = GC.GetGCMemoryInfo();
        Log.Info($"FrameProbe {seconds:F1}s: {_frames} frames ({_frames / seconds:F0} fps), frame p50 {p50:F1} p99 {p99:F1} max {max:F1} ms; " +
                 $"hitches >{HitchMs:F0} ms {_hitches} (gc {_hitchGc}, game {_hitchGame}{(hitchSections.Length > 0 ? ", " + hitchSections : "")}); " +
                 $"main-thread ms avg/max: {sections}; gc pause sum {_gcPauseSum:F0} max {_gcPauseMax:F1} ms, " +
                 $"collections gen0 {GC.CollectionCount(0) - _gen0AtWindow} gen1 {GC.CollectionCount(1) - _gen1AtWindow} gen2 {_gen2}, " +
                 $"alloc {allocMBs:F0} MB/s, heap {mem.HeapSizeBytes / 1048576} MB; {Extra?.Invoke()}; worst {_worst}");
    }
}
