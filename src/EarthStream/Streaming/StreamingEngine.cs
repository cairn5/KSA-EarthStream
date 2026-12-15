using System.Diagnostics;
using EarthStream.Core;
using EarthStream.Core.Residency;
using EarthStream.Core.Streaming;

namespace EarthStream.Streaming;

/// <summary>Streaming knobs from mod.toml (see <c>EarthStreamConfig</c>), already clamped to sane ranges.</summary>
public sealed record StreamingSettings
{
    /// <summary>Pool array layers (pages resident at once). 1024 = 256 MiB of RGBA8 plus a third for mips.</summary>
    public int PoolPages { get; init; } = 1024;

    /// <summary>K: most pages copied into the pool per frame.</summary>
    public int UploadsPerFrame { get; init; } = 16;

    public int IoThreads { get; init; } = 2;

    /// <summary>Most pages the camera selection asks for (also clamped to what the pool can hold).</summary>
    public int CameraPages { get; init; } = 640;

    /// <summary>Selection threshold: refine while a texel covers more than this many pixels.</summary>
    public double PixelsPerTexel { get; init; } = 1.0;

    /// <summary>Finest level selection asks for.</summary>
    public int MaxLevel { get; init; } = ClipStack.MaxLevel;

    /// <summary>Frames a newly uploaded page takes to fade in over its parent.</summary>
    public double FadeSeconds { get; init; } = 1;

    /// <summary>How prefetch pages compete with the camera's (research 07 §4).</summary>
    public PrefetchSettings Prefetch { get; init; } = new();

    /// <summary>Most prefetch requests outstanding at once (half the outstanding bound by default).</summary>
    public int MaxPrefetchOutstanding { get; init; } = 128;

    /// <summary>Clip-stack face slots in use, 1..3 (<see cref="ClipStack.ActiveSlots"/>).</summary>
    public int FaceSlots { get; init; } = ClipStack.FaceSlots;

    /// <summary>Select the camera's pages on a worker (<see cref="SelectionWorker"/>); false = inside <see cref="StreamingEngine.Tick"/> (tests).</summary>
    public bool BackgroundSelection { get; init; }
}

/// <summary>What the camera looks like to selection, plus where to centre the clip stack.</summary>
/// <param name="Camera">Position (CCF), field of view, viewport height, terrain height under the camera.</param>
/// <param name="Face">Face of the camera's nadir; the clip stack's primary face.</param>
public readonly record struct StreamingView(CameraView Camera, int Face, double U, double V);

/// <summary>
/// Everything the virtual texture does on the CPU, with no game types: page selection, the IO workers, pool
/// residency and the clip-stack indirection tables. The mod calls <see cref="Tick"/> once per frame on the main
/// thread and copies <see cref="FrameUpdate.Uploads"/> and the dirty tables to the GPU.
/// </summary>
public sealed class StreamingEngine : IDisposable
{
    private readonly IPageSource _source;
    private readonly ResidencyManager _residency;
    private readonly SelectionSettings _selection;
    private readonly WantedSet _wanted = new();
    private readonly PrefetchMerger _merger;
    private readonly int[] _finestByFace = new int[CubeMap.FaceCount];
    private readonly StreamingSettings _settings;
    private readonly Stopwatch _timer = new();
    private readonly SelectionWorker? _selector;

    public ClipStack Clip { get; } = new();
    public ResidencyManager Residency => _residency;
    public PrefetchMerger Prefetch => _merger;
    public StreamingSettings Settings => _settings;
    /// <summary>The camera's selection settings (the predictor's page expansion uses the same levels and footprint).</summary>
    public SelectionSettings Selection => _selection;

    /// <summary>Main-thread milliseconds of the last <see cref="Tick"/> (selection + residency + tables).</summary>
    public double LastTickMilliseconds { get; private set; }
    public int LastWantedCount { get; private set; }
    public double LastThreshold => LastSelection.Threshold;
    public SelectionStats LastSelection { get; private set; }
    /// <summary>Wanted pages that came from the camera (before the prefetch merge).</summary>
    public int LastCameraWanted { get; private set; }

    /// <summary>Stopwatch ticks of the last <see cref="Tick"/>'s parts: selection, prefetch merge, residency, clip.</summary>
    public long LastSelectTicks { get; private set; }
    public long LastMergeTicks { get; private set; }
    public long LastResidencyTicks { get; private set; }
    public long LastClipTicks { get; private set; }
    /// <summary>Camera page budget used by the last tick (C - H - F).</summary>
    public int LastCameraBudget { get; private set; }

    /// <param name="log">Warnings from residency (pinning, failed pages). Called on the main thread or the init thread.</param>
    public StreamingEngine(IPageSource source, StreamingSettings settings, Action<string> log)
    {
        _source = source;
        _settings = settings;
        var loader = new PageLoader(source, Math.Clamp(settings.IoThreads, 1, 8), capacity: 1024);
        _residency = new ResidencyManager(source, loader, new ResidencySettings
        {
            SlotCount = settings.PoolPages,
            UploadBudgetPerFrame = settings.UploadsPerFrame,
            Log = log,
            ReserveSlots = Math.Max(0, settings.Prefetch.HysteresisSlots),
            MaxPrefetchOutstanding = Math.Max(1, settings.MaxPrefetchOutstanding),
        }, ownsLoader: true);
        _merger = new PrefetchMerger(settings.Prefetch);
        Clip.ActiveSlots = settings.FaceSlots;
        _selection = new SelectionSettings
        {
            MaxPages = settings.CameraPages,
            MaxPixelsPerTexel = settings.PixelsPerTexel,
            MaxLevel = Math.Min(settings.MaxLevel, ClipStack.MaxLevel),
        };
        if (settings.BackgroundSelection) _selector = new SelectionWorker(source);
    }

    /// <summary>Registers the pinned coarse pages (format.md §4). Call once, after the layers' indices are loaded.</summary>
    public void Start() => _residency.PinCoarseLevels();

    /// <summary>
    /// One frame: select what the camera needs, request and receive pages, then update the clip stack. The
    /// returned update is reused next frame: copy its uploads (and Release each page) before calling again.
    /// </summary>
    public FrameUpdate Tick(in StreamingView view) => Tick(view, PrefetchInput.None(double.NaN));

    /// <summary>
    /// One frame: select what the camera needs within its budget (capacity - H - the predictor's floor), merge the
    /// prefetch pages (research 07 §4.1), request and receive pages, then update the clip stack. The returned update
    /// is reused next frame: copy its uploads (and Release each page) before calling again.
    /// </summary>
    public FrameUpdate Tick(in StreamingView view, in PrefetchInput prefetch)
    {
        _timer.Restart();
        long t0 = Stopwatch.GetTimestamp();
        _wanted.Clear();
        SelectionSettings fitted = _residency.FitSelection(_selection, _merger.Floor);
        LastCameraBudget = fitted.MaxPages;
        if (_selector is { } selector)
        {
            selector.Exchange(view.Camera, fitted);
            _wanted.UnionWith(selector.Latest);
            LastSelection = selector.Stats;
        }
        else
        {
            LastSelection = SelectionWorker.Select(view.Camera, fitted, _source, _wanted);
        }
        LastCameraWanted = _wanted.Count;
        long t1 = Stopwatch.GetTimestamp();
        _merger.AddTo(_wanted, prefetch, _residency.LatencyEstimateSeconds, _selection.MaxPixelsPerTexel, _residency.StreamingCapacity);
        LastWantedCount = _wanted.Count;
        long t2 = Stopwatch.GetTimestamp();
        FrameUpdate update = _residency.Update(_wanted);
        long t3 = Stopwatch.GetTimestamp();
        UpdateClip(view);
        long t4 = Stopwatch.GetTimestamp();
        LastSelectTicks = t1 - t0;
        LastMergeTicks = t2 - t1;
        LastResidencyTicks = t3 - t2;
        LastClipTicks = t4 - t3;
        LastTickMilliseconds = _timer.Elapsed.TotalMilliseconds;
        return update;
    }

    private void UpdateClip(in StreamingView view)
    {
        Array.Fill(_finestByFace, -1);
        foreach (var (key, _) in _wanted)
            if (key.Level > _finestByFace[key.Face]) _finestByFace[key.Face] = key.Level;
        Clip.SetWantedFinest(_finestByFace);
        Vec3d position = view.Camera.PositionCcf;
        double distance = position.Length;
        double radius = _selection.PlanetRadius;
        Vec3d direction = distance > 0 ? position / distance : default;
        double horizon = PageSelector.HorizonAngle(Math.Max(distance, radius + 0.01), radius, _selection.HorizonMarginMeters);
        Clip.Update(_residency.Pool, new ClipFrame(view.Face, view.U, view.V, direction, horizon), _residency.Frame, FadeFrames());
    }

    private long _lastTick;
    private double _frameSeconds = 1.0 / 60;
    private int _fadeFrames;

    /// <summary>
    /// <see cref="StreamingSettings.FadeSeconds"/> in frames at the current rate, in steps of a factor of two: the tables are
    /// built anew when it changes.
    /// </summary>
    private int FadeFrames()
    {
        long now = Stopwatch.GetTimestamp();
        double dt = (now - _lastTick) / (double)Stopwatch.Frequency;
        _lastTick = now;
        if (dt is > 0 and < 0.25) _frameSeconds += (dt - _frameSeconds) * 0.02;
        if (_settings.FadeSeconds <= 0) return 0;
        double ideal = Math.Clamp(_settings.FadeSeconds / _frameSeconds, 1, 240);
        if (_fadeFrames == 0 || ideal > _fadeFrames * 1.7 || ideal < _fadeFrames / 1.7) _fadeFrames = Math.Max(1, (int)Math.Round(ideal));
        return _fadeFrames;
    }

    /// <summary>
    /// A frame in which the camera is not over the streamed body: nothing new is wanted, but finished loads are
    /// still placed and fades still advance, so the tables stay consistent with the pool.
    /// </summary>
    public FrameUpdate TickIdle()
    {
        _wanted.Clear();
        _merger.Reset();
        FrameUpdate update = _residency.Update(_wanted);
        if (Clip.Face >= 0)
            Clip.Update(_residency.Pool, Clip.LastFrame, _residency.Frame, FadeFrames());
        return update;
    }

    /// <summary>The finest level this frame's wanted set holds at face position (u, v), or -1 (main thread, after a tick).</summary>
    public int WantedLevelAt(int face, double u, double v)
    {
        for (int level = Math.Min(_selection.MaxLevel, PageLayout.MaxLevel); level >= 0; level--)
            if (_wanted.Contains(PageKey.FromFaceUv(face, u, v, level)))
                return level;
        return -1;
    }

    public void Dispose()
    {
        _selector?.Dispose();
        _residency.Dispose();
    }
}
