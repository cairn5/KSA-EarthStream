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
    public int FadeFrames { get; init; } = 8;
}

/// <summary>What the camera looks like to selection, plus where to centre the clip stack.</summary>
/// <param name="Camera">Position (CCF), field of view, viewport height, terrain height under the camera.</param>
/// <param name="Face">Face of the camera's nadir; the clip stack is built on it.</param>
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
    private readonly StreamingSettings _settings;
    private readonly Stopwatch _timer = new();

    public ClipStack Clip { get; } = new();
    public ResidencyManager Residency => _residency;
    public StreamingSettings Settings => _settings;

    /// <summary>Main-thread milliseconds of the last <see cref="Tick"/> (selection + residency + tables).</summary>
    public double LastTickMilliseconds { get; private set; }
    public int LastWantedCount { get; private set; }
    public double LastThreshold { get; private set; }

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
        }, ownsLoader: true);
        _selection = new SelectionSettings
        {
            MaxPages = settings.CameraPages,
            MaxPixelsPerTexel = settings.PixelsPerTexel,
            MaxLevel = Math.Min(settings.MaxLevel, ClipStack.MaxLevel),
        };
    }

    /// <summary>Registers the pinned coarse pages (format.md §4). Call once, after the layers' indices are loaded.</summary>
    public void Start() => _residency.PinCoarseLevels();

    /// <summary>
    /// One frame: select what the camera needs, request and receive pages, then update the clip stack. The
    /// returned update is reused next frame: copy its uploads (and Release each page) before calling again.
    /// </summary>
    public FrameUpdate Tick(in StreamingView view)
    {
        _timer.Restart();
        _wanted.Clear();
        LastThreshold = PageSelector.SelectFromCamera(view.Camera, _residency.FitSelection(_selection), _source, _wanted);
        LastWantedCount = _wanted.Count;
        FrameUpdate update = _residency.Update(_wanted);
        Clip.Update(_residency.Pool, view.Face, view.U, view.V, _residency.Frame, _settings.FadeFrames);
        LastTickMilliseconds = _timer.Elapsed.TotalMilliseconds;
        return update;
    }

    /// <summary>
    /// A frame in which the camera is not over the streamed body: nothing new is wanted, but finished loads are
    /// still placed and fades still advance, so the tables stay consistent with the pool.
    /// </summary>
    public FrameUpdate TickIdle()
    {
        _wanted.Clear();
        FrameUpdate update = _residency.Update(_wanted);
        if (Clip.Face >= 0)
        {
            PageTableWindow w = Clip.Window(ClipStack.TableIndex(ClipStack.MaxLevel, 0));
            double u = (w.OriginX + w.Width * 0.5) / (1 << w.Level), v = (w.OriginY + w.Height * 0.5) / (1 << w.Level);
            Clip.Update(_residency.Pool, Clip.Face, u, v, _residency.Frame, _settings.FadeFrames);
        }
        return update;
    }

    public void Dispose() => _residency.Dispose();
}
