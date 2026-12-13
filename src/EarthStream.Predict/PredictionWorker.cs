using System.Diagnostics;

namespace EarthStream.Predict;

/// <summary>
/// Everything one prediction needs, copied out of the game on the main thread. Immutable by construction (records of
/// values and immutable tables), so the worker never touches game objects. The terrain delegate inside
/// <see cref="Body"/> is the one exception and must be safe to call off the main thread.
/// </summary>
public sealed record PredictionSnapshot(
    VehicleState State,
    BodyModel Body,
    AeroModel Aero,
    CameraModel Camera,
    PredictorOptions? Predictor = null,
    DispersionOptions? Dispersion = null,
    PlannerOptions? Planner = null,
    bool RunDispersion = true)
{
    /// <summary>Caller-defined tag carried through to the result (e.g. a vehicle id), so stale results can be spotted.</summary>
    public object? Tag { get; init; }
}

/// <summary>The published output of one snapshot.</summary>
public sealed record PredictionResult(
    PredictionSnapshot Snapshot,
    DispersionResult Dispersion,
    RequestPlan Plan,
    double ComputeMilliseconds,
    long Sequence)
{
    public TrajectoryResult Nominal => Dispersion.Nominal;

    /// <summary>
    /// What the worker's post-processor made of this result on the worker thread (e.g. the mod's page set), or null
    /// without one. Published together with the result, never separately.
    /// </summary>
    public object? Payload { get; init; }
}

/// <summary>
/// Runs predictions on one dedicated background thread. <see cref="Submit"/> replaces the pending snapshot (latest
/// wins, older ones are dropped unrun); results are published with a single reference write, so readers always see
/// a whole result. Runs are spaced at least <see cref="MinInterval"/> apart. Disposing cancels any run in flight and
/// joins the thread. Exceptions inside a run are caught and exposed through <see cref="LastError"/>; the thread
/// keeps going.
/// </summary>
public sealed class PredictionWorker : IDisposable
{
    // Longest single sleep while waiting out the rate limit, s.
    private const double RateLimitSlice = 0.05;

    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Func<double> _clock;
    private readonly Func<PredictionResult, CancellationToken, object?>? _postProcess;
    private PredictionSnapshot? _pending;
    private PredictionResult? _latest;
    private Exception? _lastError;
    private CancellationTokenSource? _runCts;
    private long _sequence;
    private long _runs;
    private long _dropped;
    private int _disposed;

    /// <param name="minInterval">Smallest time between the starts of two runs (the rate limit).</param>
    /// <param name="clockSeconds">Monotonic clock in seconds; defaults to a Stopwatch. Injectable for tests.</param>
    /// <param name="name">Thread name (shows up in debuggers and crash dumps).</param>
    /// <param name="postProcess">
    /// Optional step run on the worker after each successful <see cref="Compute"/>, with the run's cancellation token.
    /// Its return value is published as <see cref="PredictionResult.Payload"/> in the same reference write as the
    /// result; a cancelled run publishes neither, and an exception counts as the run's error.
    /// </param>
    public PredictionWorker(TimeSpan minInterval, Func<double>? clockSeconds = null, string name = "EarthStream.Predict",
        Func<PredictionResult, CancellationToken, object?>? postProcess = null)
    {
        MinInterval = minInterval;
        _postProcess = postProcess;
        if (clockSeconds == null)
        {
            var sw = Stopwatch.StartNew();
            clockSeconds = () => sw.Elapsed.TotalSeconds;
        }
        _clock = clockSeconds;
        // Below normal so the game's render and physics threads always win; IsBackground so a missed Dispose can never
        // keep the game process alive.
        _thread = new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = name };
        _thread.Start();
    }

    public TimeSpan MinInterval { get; }

    /// <summary>The newest published result, or null before the first run completes.</summary>
    public PredictionResult? Latest => Volatile.Read(ref _latest);

    /// <summary>The last exception thrown by a run, if any (cleared by the next successful run).</summary>
    public Exception? LastError => Volatile.Read(ref _lastError);

    /// <summary>Number of runs completed (successfully or not).</summary>
    public long RunCount => Interlocked.Read(ref _runs);

    /// <summary>Number of snapshots replaced by a newer one before they were run.</summary>
    public long DroppedCount => Interlocked.Read(ref _dropped);

    /// <summary>Queues a snapshot, replacing any not yet started. Cheap and safe to call every frame.</summary>
    public void Submit(PredictionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (Volatile.Read(ref _disposed) != 0)
            return;
        if (Interlocked.Exchange(ref _pending, snapshot) != null)
            Interlocked.Increment(ref _dropped);
        try { _wake.Set(); }
        catch (ObjectDisposedException) { } // raced with Dispose; nothing left to wake
    }

    /// <summary>Cancels the run in flight, if any (e.g. on vehicle switch). The pending snapshot, if any, still runs.</summary>
    public void CancelCurrent()
    {
        try { Volatile.Read(ref _runCts)?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// The whole pipeline for one snapshot, synchronously: nominal and dispersion runs, ellipse, then the request plan.
    /// Public so the mod (or a test) can run it inline when no thread is wanted.
    /// </summary>
    public static PredictionResult Compute(PredictionSnapshot snapshot, long sequence = 0, CancellationToken cancellation = default)
    {
        long start = Stopwatch.GetTimestamp();
        DispersionResult dispersion = snapshot.RunDispersion
            ? DispersionAnalysis.Run(snapshot.State, snapshot.Body, snapshot.Aero, snapshot.Predictor, snapshot.Dispersion, cancellation)
            : new DispersionResult(
                TrajectoryPredictor.Predict(snapshot.State, snapshot.Body, snapshot.Aero, snapshot.Predictor, cancellation), [], null);
        RequestPlan plan = RequestPlanner.Plan(dispersion.Nominal, dispersion.Ellipse, snapshot.Body, snapshot.Camera,
            snapshot.State.Time, snapshot.Planner, cancellation);
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        return new PredictionResult(snapshot, dispersion, plan, ms, sequence);
    }

    private void Loop()
    {
        CancellationToken shutdown = _shutdown.Token;
        double lastStart = double.NegativeInfinity;
        while (!shutdown.IsCancellationRequested)
        {
            try
            {
                _wake.WaitOne();
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            if (shutdown.IsCancellationRequested)
                return;

            // Rate limit: sleep out the rest of the interval, still interruptible by shutdown. Sleep in short
            // slices and re-read the clock each time, so the interval is measured on the injected clock (a test or
            // a paused-game clock) rather than assumed to be wall time.
            double wait;
            while ((wait = lastStart + MinInterval.TotalSeconds - _clock()) > 0)
            {
                if (shutdown.WaitHandle.WaitOne(TimeSpan.FromSeconds(Math.Min(wait, RateLimitSlice))))
                    return;
            }

            PredictionSnapshot? snapshot = Interlocked.Exchange(ref _pending, null);
            if (snapshot == null)
                continue;
            lastStart = _clock();
            RunOne(snapshot, shutdown);
        }
    }

    private void RunOne(PredictionSnapshot snapshot, CancellationToken shutdown)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        Volatile.Write(ref _runCts, cts);
        try
        {
            PredictionResult result = Compute(snapshot, Interlocked.Increment(ref _sequence), cts.Token);
            if (_postProcess != null && !cts.IsCancellationRequested)
                result = result with { Payload = _postProcess(result, cts.Token) };
            // A cancelled run's partial path would mislead the planner; keep the previous result instead.
            if (!cts.IsCancellationRequested)
            {
                Volatile.Write(ref _latest, result);
                Volatile.Write(ref _lastError, null);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Cancelled on purpose (idle, vehicle switch, shutdown): not an error; the previous result stays.
        }
        catch (Exception ex)
        {
            // Fail soft: the mod keeps its last good plan and reports the error once on its side.
            Volatile.Write(ref _lastError, ex);
        }
        finally
        {
            Volatile.Write(ref _runCts, null);
            Interlocked.Increment(ref _runs);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _shutdown.Cancel();
        _wake.Set();
        _thread.Join(TimeSpan.FromSeconds(5));
        _wake.Dispose();
        _shutdown.Dispose();
    }
}
