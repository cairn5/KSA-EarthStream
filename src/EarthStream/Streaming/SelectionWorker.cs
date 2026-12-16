using EarthStream.Core.Residency;
using EarthStream.Core.Streaming;

namespace EarthStream.Streaming;

/// <summary>Diagnostics of one camera selection (frame probe).</summary>
public readonly record struct SelectionStats(double Threshold, int Pops, int DataNodes, bool CapHit, int CatalogCalls, double CatalogMs);

/// <summary>
/// Runs the camera's page selection off the main thread, where it cost 1 to 3 ms of every frame (15 Dec, scenario
/// hitch-sweep). The main thread offers the newest view each frame and takes the newest finished set, so the wanted set
/// is a frame or two behind the camera and never waited for; pages take far longer than that to load anyway.
/// </summary>
public sealed class SelectionWorker : IDisposable
{
    private readonly IPageSource _source;
    private readonly Thread _thread;
    private readonly object _gate = new();
    private WantedSet _back = new(), _front = new();
    private CameraView _camera;
    private SelectionSettings? _settings;
    private bool _busy, _finished, _stopping;
    private Exception? _error;
    private SelectionStats _backStats;

    public SelectionWorker(IPageSource source)
    {
        _source = source;
        _thread = new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "EarthStream select" };
        _thread.Start();
    }

    /// <summary>The newest finished selection (main thread); empty before the first one.</summary>
    public WantedSet Latest => _front;

    public SelectionStats Stats { get; private set; }

    /// <summary>
    /// Main thread, every frame: takes a finished selection and starts the next one if the worker is free. An error of
    /// the worker is rethrown here, as it would be from a selection on this thread.
    /// </summary>
    public void Exchange(in CameraView camera, SelectionSettings settings)
    {
        // Held for moments only, but the worker may be put aside with it while every core bakes: the set of the last frame, then.
        if (!Monitor.TryEnter(_gate)) return;
        try
        {
            if (_error is { } error) throw new InvalidOperationException("page selection failed", error);
            if (_finished)
            {
                (_front, _back) = (_back, _front);
                Stats = _backStats;
                _finished = false;
            }
            if (_busy || _stopping) return;
            _camera = camera;
            _settings = settings;
            _busy = true;
            Monitor.Pulse(_gate);
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    public static SelectionStats Select(in CameraView camera, SelectionSettings settings, IPageSource source, WantedSet output)
    {
        double threshold = PageSelector.SelectFromCamera(camera, settings, source, output);
        return new SelectionStats(threshold, PageSelector.LastPops, PageSelector.LastDataNodes, PageSelector.LastCapHit, PageSelector.LastCatalogCalls,
            PageSelector.LastCatalogTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
    }

    private void Loop()
    {
        while (true)
        {
            CameraView camera;
            SelectionSettings settings;
            lock (_gate)
            {
                while (!_busy && !_stopping) Monitor.Wait(_gate);
                if (_stopping) return;
                camera = _camera;
                settings = _settings!;
            }
            // Busy and not finished: the main thread leaves the back set alone until _finished is set below.
            try
            {
                _back.Clear();
                _backStats = Select(camera, settings, _source, _back);
            }
            catch (Exception ex)
            {
                lock (_gate) { _error = ex; _busy = false; }
                return;
            }
            lock (_gate) { _finished = true; _busy = false; }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _stopping = true;
            Monitor.PulseAll(_gate);
        }
        _thread.Join(TimeSpan.FromSeconds(5)); // before the caller closes the packs the source reads
    }
}
