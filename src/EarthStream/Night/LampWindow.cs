using System.Diagnostics;
using Brutal.VulkanApi;
using EarthStream.Bake.Cache;
using EarthStream.Bake.Layers;
using EarthStream.Bake.Schedule;
using EarthStream.Clutter;
using EarthStream.Core;
using EarthStream.Core.Clutter;
using EarthStream.Core.Streaming;
using EarthStream.Core.Residency;
using EarthStream.Gpu;
using EarthStream.OnDemand;
using EarthStream.Params;
using EarthStream.Prediction;
using KSA;

namespace EarthStream.Night;

/// <summary>
/// A square of lamp pages round the camera on the GPU: <see cref="StreetLightLayer"/> close up, <see cref="TownLightLayer"/>
/// from farther. Main thread only; pages are baked and put together on the bake threads.
/// </summary>
internal sealed class LampWindow : IDisposable
{
    private static readonly TimeSpan ComposeEvery = TimeSpan.FromSeconds(5);

    private readonly int _level, _pages;
    private readonly bool _whole;
    private readonly PageCache _cache;
    private readonly List<PageReady> _ready = [];
    private VegetationWindowGpu? _gpu;
    private VegetationWindowPlan? _plan;
    private Task<(ClutterMask Mask, HashSet<PageKey> Present)>? _compose;
    private ClutterMask? _mask;                 // the window on the GPU
    private int _handle = -1;
    private float _fade;
    private byte[]? _pixels;
    private bool _dirty;
    private List<(PageKey Key, PagePriority Priority)>? _again; // the window's wants, to be asked for once more
    private long _composedAt, _aheadAt;
    private bool _ahead;

    /// <param name="whole">Shown only once all its pages are there: from far up, half a window looks like patches.</param>
    public LampWindow(IOnDemandLayer layer, int level, int pages, OnDemandCache cache, int workers, bool whole = false)
    {
        (Layer, _level, _pages, _cache, _whole) = (layer, level, pages, cache.Pages, whole);
        Scheduler = new BakeScheduler([layer], cache.Pages, cache.OpenSource,
            new BakeSchedulerOptions { Workers = workers, Log = m => Log.Warning("Night lights: " + m) });
    }

    public IOnDemandLayer Layer { get; }

    /// <summary>From orbit: how far to the sides (metres) and ahead (seconds) pages are made before the window gets there; 0 = not.</summary>
    public (double HalfWidthM, double AheadSeconds) Corridor { get; init; }
    public BakeScheduler Scheduler { get; }

    /// <summary>Pages in the window that is shown.</summary>
    public int Pages { get; private set; }
    public bool Copying => _gpu?.Busy == true;
    public bool Idle => Scheduler.IsIdle && _compose == null && !_dirty && !Copying;

    public NightBlockState.Lamps Block => _mask is { } m && _handle >= 0 ? new(_handle, m.Face, _level, m.X0, m.Y0, m.Width, _fade) : default;

    /// <summary>The cache was emptied: plan the window again.</summary>
    public void Forget() => _plan = null;

    public void Step(CommandBuffer commandBuffer, int frameIndex, bool wanted, float dt)
    {
        if (_gpu == null)
        {
            if (!wanted) return;
            _gpu = new VegetationWindowGpu(Program.GetRenderer()!, Program.Instance.TextureSystem, _pages * PageLayout.PayloadSize, commandBuffer);
        }
        if (_gpu.RecordSlice(commandBuffer, frameIndex, out ClutterMask done, out int handle))
        {
            if (_mask == null) _fade = 0;
            (_mask, _handle) = (done, handle);
        }
        _fade = Math.Min(1, _fade + dt);

        _ready.Clear();
        Scheduler.DrainReady(_ready);
        foreach (PageReady r in _ready)
            if (r.HasData && _plan is { } p && p.Contains(r.Key)) _dirty = true;

        if (_compose is { IsCompleted: true } composed)
        {
            _compose = null;
            if (composed.IsCompletedSuccessfully)
            {
                Pages = composed.Result.Present.Count;
                _gpu.Begin(composed.Result.Mask);
                // Composing drops damaged pages, and those of another bake version, which the scheduler had taken for good ones.
                if (_again != null && _plan != null) Scheduler.PostCameraWants(_again);
                _again = null;
            }
            else
            {
                Log.WarnOnce("night-compose-" + Layer.Name, $"Night lights: composing {Layer.Name} failed: {composed.Exception?.InnerException?.Message}");
            }
        }

        VtRuntime.NadirPoint nadir = VtRuntime.Nadir;
        if (!wanted || nadir.Face < 0)
        {
            if (_plan != null) Scheduler.PostCameraWants([]);
            if (_ahead) Scheduler.PostLookahead([]);
            _ahead = false;
            _plan = null;
            _dirty = false;
            return;
        }
        if (Corridor.AheadSeconds > 0 && Stopwatch.GetElapsedTime(_aheadAt).TotalSeconds > 5)
        {
            _aheadAt = Stopwatch.GetTimestamp();
            // The craft's path over the ground, as for the photos. The window itself always comes first (the camera lane).
            if (PredictorRuntime.Craft is { } craft && craft.SimSpeed <= 10 && OnDemandRuntime.Config is { OrbitCorridor: true })
            {
                OrbitCorridor.Band[] bands = [new(_level, Corridor.HalfWidthM, Corridor.AheadSeconds, 0)];
                Scheduler.PostLookahead(() => OrbitCorridor.Plan(craft, bands));
                _ahead = true;
            }
            else if (_ahead)
            {
                Scheduler.PostLookahead([]);
                _ahead = false;
            }
        }
        var plan = VegetationWindow.Plan(nadir.Face, nadir.U, nadir.V, _pages, _level);
        if (_plan is not { } current || current.Distance(plan) >= 2)
        {
            _plan = plan;
            _dirty = true; // what the cache already has
            double cx = nadir.U * (1 << plan.Level), cy = nadir.V * (1 << plan.Level);
            var wants = new List<(PageKey Key, PagePriority Priority)>();
            foreach (PageKey k in plan.Keys())
                wants.Add((k, PagePriority.Now(k.Level, (float)(1000.0 / (1.0 + Math.Max(Math.Abs(k.X + 0.5 - cx), Math.Abs(k.Y + 0.5 - cy)))))));
            Scheduler.PostCameraWants(wants, (nadir.Face, nadir.U, nadir.V));
            _again = wants;
        }
        // Once the window's bakes have settled, or every few seconds until then. Not while the last one is being copied: it lies in the same bytes.
        if (_dirty && _compose == null && !_gpu.Busy && Scheduler.TryState(Layer.Name, out bool idle, out _)
            && (idle || (!_whole && Stopwatch.GetElapsedTime(_composedAt) > ComposeEvery)))
        {
            _dirty = false;
            _composedAt = Stopwatch.GetTimestamp();
            VegetationWindowPlan window = _plan.Value;
            byte[] pixels = _pixels ??= new byte[VegetationWindow.ByteCount(window)];
            _compose = BakeThreads.Shared.Run(() =>
            {
                var result = VegetationWindow.Compose(_cache, window, pixels, Layer.Name, Layer.BakeVersion);
                StreetLightLayer.Feather(pixels, window, result.Present);
                return result;
            });
        }
    }

    public void ReleaseGpu()
    {
        _gpu?.Dispose();
        _gpu = null;
        _mask = null;
        _handle = -1;
        _plan = null;
        Pages = 0;
    }

    public void Dispose() => Scheduler.Dispose();
}
