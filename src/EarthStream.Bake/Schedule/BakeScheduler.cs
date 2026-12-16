using System.Collections.Concurrent;
using System.Diagnostics;
using EarthStream.Bake.Cache;
using EarthStream.Bake.Layers;
using EarthStream.Core;
using EarthStream.Core.Packs;
using EarthStream.Core.Streaming;

namespace EarthStream.Bake.Schedule;

/// <summary>Where a bake request came from, most urgent first (design 10 §6).</summary>
public enum BakeLane
{
    /// <summary>A page the camera wants now (it came back Deferred from a load).</summary>
    Camera = 0,
    /// <summary>The predictor's look-ahead (PrefetchSet), by need time.</summary>
    Lookahead = 1,
    /// <summary>Anything else asking ahead of time: the out-of-game prefetch tool (section 10.7).</summary>
    External = 2,
}

/// <summary>Settings for a <see cref="BakeScheduler"/>.</summary>
public sealed class BakeSchedulerOptions
{
    /// <summary>Bakes in progress at once. Each has a thread that only waits; the work runs on <see cref="Cpu"/>.</summary>
    public int Workers { get; init; } = 2;

    /// <summary>Most bakes waiting (queued or backing off). On overflow the least urgent one is dropped.</summary>
    public int Capacity { get; init; } = 4096;

    /// <summary>Most look-ahead pages kept queued at once (the most urgent of each new set).</summary>
    public int MaxLookahead { get; init; } = 1536;

    /// <summary>Attempts of a bake that fails transiently (network) before it is given up for now.</summary>
    public int MaxAttempts { get; init; } = 4;

    /// <summary>First backoff after a transient failure; doubles per attempt.</summary>
    public TimeSpan BaseRetryDelay { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Deepest chain of pages a bake may ask for through <see cref="IBakeContext.GetPageAsync"/>.</summary>
    public int MaxDependencyDepth { get; init; } = 6;

    public ThreadPriority ThreadPriority { get; init; } = ThreadPriority.BelowNormal;

    /// <summary>The threads the bakes' work runs on. Null = <see cref="BakeThreads.Shared"/>.</summary>
    public BakeThreads? Cpu { get; init; }

    /// <summary>Failures and notes (any thread).</summary>
    public Action<string>? Log { get; init; }
}

/// <summary>A page that is now in the cache (or known to have no data): the engine may load it again.</summary>
public readonly record struct PageReady(string Layer, PageKey Key, bool HasData);

/// <summary>Counters of one layer, for the window.</summary>
/// <param name="Queued">Waiting bakes (queued or backing off).</param>
/// <param name="InFlight">Bakes running now.</param>
/// <param name="Baked">Pages baked and cached this session (dependencies included).</param>
/// <param name="Failed">Bakes given up: errors, and transient failures after the last attempt.</param>
/// <param name="NoData">Pages found to have no data (marker written).</param>
/// <param name="Retried">Transient failures that were retried.</param>
/// <param name="Dropped">Waiting bakes dropped by the queue bound or a newer look-ahead set.</param>
public readonly record struct BakeCounters(int Queued, int InFlight, long Baked, long Failed, long NoData, long Retried, long Dropped);

/// <summary>
/// The bake scheduler (design 10 §6): a bounded priority queue of page bakes served by a small pool of worker threads,
/// writing into the <see cref="PageCache"/> and reporting each finished page as a <see cref="PageReady"/> event that the
/// main thread drains (<see cref="DrainReady"/>).
/// <para>
/// <b>Order.</b> Lane first (camera, then look-ahead, then external). Camera lane: due time (0.5 s buckets), then screen
/// error, largest first, then level, coarse first; only the ancestor chain of a camera page is forced ahead of it (the
/// ancestors carry its error), not every coarse page of the wanted set (performance pass, 15 Dec: coarse-first over the
/// whole set starved the page under the camera). <see cref="SetCameraWants"/> keeps the lane equal to what the camera
/// waits on now, puts the chain under the camera's nadir first, and drops the rest. Other lanes: level (coarse first), then need time, then arrival. A request for a
/// page already waiting moves it up if the new lane, need time or error is more urgent; a page already baking is not
/// asked twice.
/// </para>
/// <para>
/// <b>Outcomes.</b> A page goes into the cache and raises a ready event; "no data" (the layer returned null, or a
/// source is permanently missing) writes a marker and raises a ready event too, so the engine stops waiting. A
/// transient failure (network, offline) is retried with backoff up to <see cref="BakeSchedulerOptions.MaxAttempts"/>
/// times, then dropped without a marker (asked again later). Any other exception counts as failed and the page is not
/// asked again this session (<see cref="IsFailed"/>).
/// </para>
/// <para>
/// <b>Dependencies.</b> Each bake gets an <see cref="IBakeContext"/> whose <see cref="IBakeContext.GetPageAsync"/>
/// answers from the cache or bakes the other page inline first (stored and announced like any other), with a
/// per-chain cycle check and a depth limit. Inline bakes never wait on another worker's bake, so two workers cannot
/// deadlock on each other; the cost is an occasional duplicate bake.
/// </para>
/// <para>
/// <b>Groups.</b> <see cref="PauseGroup"/> cancels and holds every bake touching a cache group (including dependency
/// bakes run by other groups' jobs), so the group can be deleted from disk; <see cref="ResumeGroup"/> lets it go again.
/// </para>
/// <para>Thread-safe. A worker thread picks a bake and waits for it; all of the bake's work, continuations after network
/// awaits included, runs on <see cref="BakeThreads"/>, never on the shared thread pool.</para>
/// </summary>
public sealed class BakeScheduler : IDisposable
{
    private enum JobState { Queued, Delayed, InFlight }

    private sealed class Job(int layer, PageKey key, BakeLane lane, double need, float error, int rank, long sequence)
    {
        public readonly int Layer = layer;
        public readonly PageKey Key = key;
        public BakeLane Lane = lane;
        public double Need = need;
        /// <summary>Screen error (pixels per texel) of the camera page this bake serves; larger is more urgent.</summary>
        public float Error = error;
        public int Rank = rank;
        public long Sequence = sequence;
        public readonly long Created = Stopwatch.GetTimestamp();
        public int Attempts;
        public long NotBefore; // Stopwatch ticks, for Delayed
        public JobState State = JobState.Queued;
    }

    private sealed class JobOrder : IComparer<Job>
    {
        public static readonly JobOrder Instance = new();
        public int Compare(Job? a, Job? b)
        {
            if (ReferenceEquals(a, b)) return 0;
            int c = a!.Rank.CompareTo(b!.Rank);
            if (c != 0) return c;
            c = ((int)a.Lane).CompareTo((int)b.Lane); // an enum's own CompareTo makes an object each time
            if (c != 0) return c;
            if (a.Lane == BakeLane.Camera)
            {
                // The residency's own order without its coarse-first rule (PagePriority: due time, then screen error,
                // largest first); ancestors carry their descendants' error, so a chain bakes coarse to fine.
                c = DueBucket(a.Need).CompareTo(DueBucket(b.Need));
                if (c != 0) return c;
                c = b.Error.CompareTo(a.Error);
                if (c != 0) return c;
                c = a.Key.Level.CompareTo(b.Key.Level);
                if (c != 0) return c;
                c = a.Need.CompareTo(b.Need);
                return c != 0 ? c : a.Sequence.CompareTo(b.Sequence);
            }
            // By minutes, coarse first within one: ten minutes of coarse ground must not hold up what comes next.
            if (a.Lane == BakeLane.Lookahead)
            {
                c = ((long)Math.Min(a.Need / 60, 1L << 40)).CompareTo((long)Math.Min(b.Need / 60, 1L << 40));
                if (c != 0) return c;
            }
            c = a.Key.Level.CompareTo(b.Key.Level);
            if (c != 0) return c;
            c = a.Need.CompareTo(b.Need);
            return c != 0 ? c : a.Sequence.CompareTo(b.Sequence);
        }
    }

    private int _coarseFirst = -1, _turn;
    [ThreadStatic] private static Dictionary<(int, ulong), float>? _wanted; // of SetCameraWants, thousands long

    /// <summary>
    /// Pages at this level and coarser go ahead of finer ones in the camera lane, and those of the look-ahead that are due
    /// within a minute with them: from high up, all the ground at a middling level beats a sharp patch under the craft.
    /// -1 (the start) for the usual order. Any thread; counts for pages asked for from now on.
    /// </summary>
    public int CoarseFirst { get => Volatile.Read(ref _coarseFirst); set => Volatile.Write(ref _coarseFirst, value); }

    /// <summary>0: coarse ground that is in view or about to be. 1: the rest, by lane.</summary>
    private int RankOf(BakeLane lane, PageKey key, double need, float error) =>
        float.IsPositiveInfinity(error) ? 0 // the chain under the camera
        : key.Level <= CoarseFirst && (lane == BakeLane.Camera || (lane == BakeLane.Lookahead && need < 60)) ? 0 : 1;

    private static long DueBucket(double need) => need <= 0 || double.IsNaN(need) ? 0 : (long)Math.Min(Math.Floor(need / 0.5), 1L << 40);

    private sealed class Counters
    {
        public int Queued, InFlight;
        public long Baked, Failed, NoData, Retried, Dropped;
    }

    private readonly IOnDemandLayer[] _layers;
    private readonly Dictionary<string, int> _layerIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly PageCache _cache;
    private readonly Func<string, string, IRangeSource>? _open;
    private readonly BakeSchedulerOptions _o;
    private readonly object _gate = new();
    private readonly SortedSet<Job> _queue = new(JobOrder.Instance);
    private readonly List<Job> _delayed = new();
    private readonly Dictionary<(int, ulong), Job> _jobs = new();
    private readonly Counters[] _counters;
    private readonly ConcurrentQueue<PageReady> _ready = new();
    private readonly ConcurrentDictionary<(int, ulong), string> _failed = new();
    private readonly Dictionary<string, CancellationTokenSource> _groupCts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _groupBusy = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _paused = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Thread[] _workers;
    private readonly BakeThreads _cpu;
    private long _sequence;
    private bool _stopping;
    private int _loggedFailures;

    /// <param name="layers">The on-demand layers (names unique). The set is fixed for the scheduler's life.</param>
    /// <param name="cache">Where pages and no-data markers go.</param>
    /// <param name="open">(cache group, URL or path) to a range source: <see cref="OnDemandCache.OpenSource"/>. Null = none (tests).</param>
    public BakeScheduler(IReadOnlyList<IOnDemandLayer> layers, PageCache cache, Func<string, string, IRangeSource>? open,
        BakeSchedulerOptions? options = null)
    {
        _o = options ?? new BakeSchedulerOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(_o.Workers, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(_o.Capacity, 1);
        _layers = layers.ToArray();
        for (int i = 0; i < _layers.Length; i++)
        {
            PageCache.ValidateLayerName(_layers[i].Name);
            if (!_layerIndex.TryAdd(_layers[i].Name, i)) throw new ArgumentException($"two on-demand layers are called '{_layers[i].Name}'");
            _groupCts.TryAdd(_layers[i].CacheGroup, new CancellationTokenSource());
            _groupBusy.TryAdd(_layers[i].CacheGroup, 0);
        }
        _counters = _layers.Select(_ => new Counters()).ToArray();
        _cache = cache;
        _open = open;
        _cpu = _o.Cpu ?? BakeThreads.Shared;
        _workers = new Thread[_o.Workers];
        for (int i = 0; i < _workers.Length; i++)
        {
            _workers[i] = new Thread(WorkerLoop) { IsBackground = true, Priority = _o.ThreadPriority, Name = $"EarthStream bake {i}" };
            _workers[i].Start();
        }
    }

    public IReadOnlyList<IOnDemandLayer> Layers => _layers;

    public IOnDemandLayer? Layer(string name) => _layerIndex.TryGetValue(name, out int i) ? _layers[i] : null;

    // ---- requests ----

    /// <summary>
    /// Asks for one page of one layer. Returns true if it is now waiting or baking (new, already there, or moved up);
    /// false if the layer is unknown, does not cover the page, the group is paused, the page failed this session, or the
    /// queue is full of more urgent work. Does not look at the cache: callers do (a cached page is skipped when the
    /// bake starts anyway).
    /// </summary>
    /// <param name="needSeconds">Seconds until the page is needed (0 = now); orders bakes within a lane and level.</param>
    /// <param name="screenError">
    /// Camera lane: the page's screen error (PagePriority.ScreenError, pixels per texel). Camera bakes go by due time,
    /// then screen error, largest first; the page's uncached ancestors in the layer are queued with the same error,
    /// so they bake first (coarse to fine), and only they.
    /// </param>
    public bool Request(string layer, PageKey key, BakeLane lane, double needSeconds = 0, float screenError = 0)
    {
        if (!_layerIndex.TryGetValue(layer, out int i)) return false;
        double need = double.IsFinite(needSeconds) ? Math.Max(0, needSeconds) : 0;
        float error = float.IsFinite(screenError) ? Math.Max(0, screenError) : 0;
        if (lane != BakeLane.Camera)
            lock (_gate) return RequestLocked(i, key, lane, need, error);
        var chain = UncachedChain(i, key);
        lock (_gate)
        {
            bool ok = RequestLocked(i, key, lane, need, error);
            if (ok)
                foreach (var a in chain)
                    if (a != key) RequestLocked(i, a, lane, need, error);
            return ok;
        }
    }

    /// <summary>The key and its ancestors down to the layer's coarsest level that are neither cached nor known empty (no lock held).</summary>
    private List<PageKey> UncachedChain(int i, PageKey key)
    {
        var l = _layers[i];
        var list = new List<PageKey>();
        for (int lv = key.Level; lv >= l.MinLevel; lv--)
        {
            var a = key.AncestorAt(lv);
            if (lv != key.Level && (_cache.Contains(l.Name, a) || _cache.IsNoData(l.Name, a, l.BakeVersion))) continue;
            list.Add(a);
        }
        return list;
    }

    /// <summary>Camera bakes not in a new <see cref="SetCameraWants"/> list are kept this long (a Load's request may race the list).</summary>
    public TimeSpan CameraGrace { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Any thread (the main thread goes through <see cref="PostCameraWants"/>): the pages the camera wants now and waits on (the residency's deferred pages that
    /// are still wanted, with their priorities). The camera lane becomes exactly these pages, each clipped to every
    /// layer's levels (a page finer than a layer's finest asks for its ancestor at that level) plus their uncached
    /// ancestors in each layer, ordered by due time then screen error (an ancestor gets the largest error of the pages
    /// below it, so a chain bakes coarse to fine). Waiting camera bakes the camera no longer wants are dropped (after
    /// <see cref="CameraGrace"/>); a dropped page that is wanted again comes back through the next list. Pages due later
    /// (the predictor's, DueSeconds &gt; 0) are left to <see cref="SetLookahead"/>. Look-ahead bakes of wanted pages move
    /// up to the camera lane.
    /// </summary>
    /// <param name="wants">The pages and their priorities (ResidencyManager.CollectWaitingOnBakes).</param>
    /// <param name="focus">
    /// The point under the camera (face, u, v), or null. Wanted pages that contain it bake before everything else,
    /// coarse to fine: at the measured ~1.8 MB/s, the ring of about ten pages per level whose screen error beats the
    /// page under the camera costs about a minute on a cold cache, the chain under the camera about ten seconds.
    /// </param>
    public void SetCameraWants(IReadOnlyList<(PageKey Key, PagePriority Priority)> wants, (int Face, double U, double V)? focus = null)
    {
        float ErrorOf(PageKey k, PagePriority p)
        {
            if (focus is { } f && f.Face == k.Face && PageKey.FromFaceUv(f.Face, f.U, f.V, k.Level) == k) return float.PositiveInfinity;
            return float.IsFinite(p.ScreenError) ? Math.Max(0, p.ScreenError) : float.MaxValue;
        }
        var order = wants.Where(w => !(w.Priority.DueSeconds > 0)).Select(w => (w.Key, Error: ErrorOf(w.Key, w.Priority)))
            .OrderByDescending(w => w.Error).ThenBy(w => w.Key.Level);
        var wanted = _wanted ??= new Dictionary<(int, ulong), float>();
        wanted.Clear();
        foreach (var (key, error) in order)
        {
            for (int i = 0; i < _layers.Length; i++)
            {
                var l = _layers[i];
                if (key.Level < l.MinLevel) continue;
                var top = key.Level > l.MaxLevel ? key.AncestorAt(l.MaxLevel) : key;
                for (int lv = top.Level; lv >= l.MinLevel; lv--)
                {
                    var a = top.AncestorAt(lv);
                    if (wanted.TryGetValue((i, a.Value), out float e))
                    {
                        // Wants come largest error first, so this page and its chain already carry at least as much.
                        if (e >= error) break;
                        wanted[(i, a.Value)] = error;
                        continue;
                    }
                    if (!l.MayCover(a) || _failed.ContainsKey((i, a.Value))) continue;
                    // Nothing under a no-data page either (as in the camera walk): do not ask level by level.
                    if (_cache.Contains(l.Name, a) || _cache.IsNoDataAtOrAbove(l.Name, a, l.BakeVersion, l.MinLevel)) continue;
                    wanted[(i, a.Value)] = error;
                }
            }
        }
        long grace = (long)(CameraGrace.TotalSeconds * Stopwatch.Frequency), now = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            foreach (var job in _jobs.Values.Where(j => j.Lane == BakeLane.Camera && j.State != JobState.InFlight
                                                         && now - j.Created > grace && !wanted.ContainsKey((j.Layer, j.Key.Value))).ToList())
            {
                RemoveWaitingLocked(job);
                _counters[job.Layer].Dropped++;
            }
            foreach (var ((i, k), error) in wanted)
            {
                if (_jobs.TryGetValue((i, k), out var job))
                {
                    if (job.Lane == BakeLane.Camera && job.Error == error && job.Need == 0) continue;
                    bool queued = job.State == JobState.Queued;
                    if (queued) _queue.Remove(job);
                    job.Lane = BakeLane.Camera;
                    job.Need = 0;
                    job.Error = error;
                    job.Rank = RankOf(BakeLane.Camera, job.Key, 0, error);
                    if (queued) _queue.Add(job);
                    continue;
                }
                RequestLocked(i, PageKey.FromValue(k), BakeLane.Camera, 0, error);
            }
        }
    }

    /// <summary>
    /// The external lane (the out-of-game prefetch tool, section 10.7): every page of every layer that covers it,
    /// skipping pages already cached or known to have no data. Returns how many were queued.
    /// </summary>
    public int RequestExternal(IEnumerable<PageKey> pages, double needSeconds = 0)
    {
        int n = 0;
        foreach (var key in pages)
            for (int i = 0; i < _layers.Length; i++)
            {
                var l = _layers[i];
                if (!l.MayCover(key) || _cache.Contains(l.Name, key) || _cache.IsNoData(l.Name, key, l.BakeVersion)) continue;
                lock (_gate)
                    if (RequestLocked(i, key, BakeLane.External, needSeconds, 0)) n++;
            }
        return n;
    }

    // ---- plans posted by the main thread ----

    private readonly object _planGate = new();
    private Thread? _planner;
    private (List<(PageKey Key, PagePriority Priority)> Wants, (int Face, double U, double V)? Focus)? _postedWants;
    private Func<IReadOnlyList<(PageKey Key, double NeedSeconds)>>? _postedLookahead;
    private bool _planning;

    /// <summary>
    /// <see cref="SetCameraWants"/> on the planner thread: it looks every page and its ancestors up in the cache and
    /// sorts them, which took the main thread up to 27 ms (15 Dec). Copies <paramref name="wants"/>; a list not yet
    /// looked at is replaced by the newer one.
    /// </summary>
    public void PostCameraWants(IEnumerable<(PageKey Key, PagePriority Priority)> wants, (int Face, double U, double V)? focus = null)
    {
        var copy = wants.ToList();
        lock (_planGate) { _postedWants = (copy, focus); WakePlannerLocked(); }
    }

    /// <summary><see cref="SetLookahead"/> on the planner thread. The list must not change afterwards.</summary>
    public void PostLookahead(IReadOnlyList<(PageKey Key, double NeedSeconds)> pages) => PostLookahead(() => pages);

    /// <summary>The same with a list that is itself work to make: <paramref name="plan"/> runs on the planner thread.</summary>
    public void PostLookahead(Func<IReadOnlyList<(PageKey Key, double NeedSeconds)>> plan)
    {
        lock (_planGate) { _postedLookahead = plan; WakePlannerLocked(); }
    }

    private bool PlanPending { get { lock (_planGate) return _planning || _postedWants != null || _postedLookahead != null; } }

    private void WakePlannerLocked()
    {
        if (_planner == null)
        {
            _planner = new Thread(PlannerLoop) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "EarthStream bake planner" };
            _planner.Start();
        }
        Monitor.PulseAll(_planGate);
    }

    private void PlannerLoop()
    {
        while (true)
        {
            (List<(PageKey Key, PagePriority Priority)> Wants, (int Face, double U, double V)? Focus)? wants;
            Func<IReadOnlyList<(PageKey Key, double NeedSeconds)>>? lookahead;
            lock (_planGate)
            {
                _planning = false;
                while (!_shutdown.IsCancellationRequested && _postedWants == null && _postedLookahead == null) Monitor.Wait(_planGate);
                if (_shutdown.IsCancellationRequested) return;
                (wants, lookahead) = (_postedWants, _postedLookahead);
                (_postedWants, _postedLookahead) = (null, null);
                _planning = true;
            }
            try
            {
                if (wants is { } w) SetCameraWants(w.Wants, w.Focus);
                if (lookahead != null) SetLookahead(lookahead());
            }
            catch (Exception ex)
            {
                Note($"bake planner: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Replaces the look-ahead lane with the predictor's newest pages (need time in seconds from now, most urgent first
    /// is best but not required): each layer that covers a page and has neither it nor a no-data marker cached gets a
    /// look-ahead bake. Waiting look-ahead bakes not in the new set are dropped. Camera bakes are never demoted.
    /// </summary>
    public void SetLookahead(IReadOnlyList<(PageKey Key, double NeedSeconds)> pages)
    {
        var wanted = new Dictionary<(int, ulong), double>();
        foreach (var (key, need) in pages.OrderBy(p => p.NeedSeconds).ThenBy(p => p.Key.Level))
        {
            if (wanted.Count >= _o.MaxLookahead) break;
            for (int i = 0; i < _layers.Length && wanted.Count < _o.MaxLookahead; i++)
            {
                var l = _layers[i];
                if (!l.MayCover(key) || _cache.Contains(l.Name, key) || _cache.IsNoData(l.Name, key, l.BakeVersion)) continue;
                wanted.TryAdd((i, key.Value), double.IsFinite(need) ? Math.Max(0, need) : 0);
            }
        }
        lock (_gate)
        {
            foreach (var job in _jobs.Values.Where(j => j.Lane == BakeLane.Lookahead && j.State != JobState.InFlight
                                                         && !wanted.ContainsKey((j.Layer, j.Key.Value))).ToList())
            {
                RemoveWaitingLocked(job);
                _counters[job.Layer].Dropped++;
            }
            foreach (var ((i, k), need) in wanted)
            {
                // A page asked for before has come closer (or the craft has turned): its place follows.
                if (_jobs.TryGetValue((i, k), out var job) && job.Lane == BakeLane.Lookahead && job.State == JobState.Queued)
                {
                    _queue.Remove(job);
                    job.Need = need;
                    job.Rank = RankOf(BakeLane.Lookahead, job.Key, need, 0);
                    _queue.Add(job);
                    continue;
                }
                RequestLocked(i, PageKey.FromValue(k), BakeLane.Lookahead, need, 0);
            }
        }
    }

    private bool RequestLocked(int i, PageKey key, BakeLane lane, double need, float error)
    {
        if (_stopping) return false;
        var layer = _layers[i];
        if (_paused.Contains(layer.CacheGroup) || _failed.ContainsKey((i, key.Value)) || !layer.MayCover(key)) return false;
        if (_jobs.TryGetValue((i, key.Value), out var job))
        {
            bool better = lane < job.Lane || (lane == job.Lane && (need < job.Need || error > job.Error));
            if (better && job.State == JobState.Queued)
            {
                _queue.Remove(job);
                Upgrade(job, lane, need, error);
                _queue.Add(job);
            }
            else if (better)
            {
                Upgrade(job, lane, need, error); // in flight or backing off: keeps its place, carries the lane into a retry
            }
            return true;
        }

        if (_queue.Count + _delayed.Count >= _o.Capacity)
        {
            var worst = _queue.Max;
            var incoming = new Job(i, key, lane, need, error, RankOf(lane, key, need, error), long.MaxValue);
            if (worst == null || JobOrder.Instance.Compare(incoming, worst) >= 0) return false;
            RemoveWaitingLocked(worst);
            _counters[worst.Layer].Dropped++;
        }
        job = new Job(i, key, lane, need, error, RankOf(lane, key, need, error), _sequence++);
        _jobs[(i, key.Value)] = job;
        _queue.Add(job);
        _counters[i].Queued++;
        Monitor.Pulse(_gate);
        return true;
    }

    private void Upgrade(Job job, BakeLane lane, double need, float error)
    {
        if (lane < job.Lane) { job.Lane = lane; job.Need = need; job.Error = error; }
        else
        {
            job.Need = Math.Min(job.Need, need);
            job.Error = Math.Max(job.Error, error);
        }
        job.Rank = RankOf(job.Lane, job.Key, job.Need, job.Error);
    }

    private void RemoveWaitingLocked(Job job)
    {
        if (job.State == JobState.Queued) _queue.Remove(job);
        else if (job.State == JobState.Delayed) _delayed.Remove(job);
        else return;
        _jobs.Remove((job.Layer, job.Key.Value));
        _counters[job.Layer].Queued--;
    }

    // ---- events and state ----

    /// <summary>Main thread: moves the ready events so far, at most <paramref name="max"/>, into <paramref name="output"/>. Returns how many.</summary>
    public int DrainReady(List<PageReady> output, int max = int.MaxValue)
    {
        int n = 0;
        while (n < max && _ready.TryDequeue(out var r)) { output.Add(r); n++; }
        return n;
    }

    /// <summary>True if the page failed with an error this session (it is not asked for again until the group is deleted).</summary>
    public bool IsFailed(string layer, PageKey key) => _layerIndex.TryGetValue(layer, out int i) && _failed.ContainsKey((i, key.Value));

    private bool IsInFlight(int layer, PageKey key)
    {
        lock (_gate) return _jobs.TryGetValue((layer, key.Value), out var job) && job.State == JobState.InFlight;
    }

    /// <summary>True if the page is waiting or baking.</summary>
    public bool IsPending(string layer, PageKey key)
    {
        if (!_layerIndex.TryGetValue(layer, out int i)) return false;
        lock (_gate) return _jobs.ContainsKey((i, key.Value));
    }

    public BakeCounters CountersFor(string layer)
    {
        if (!_layerIndex.TryGetValue(layer, out int i)) return default;
        lock (_gate)
        {
            var c = _counters[i];
            return new BakeCounters(c.Queued, c.InFlight, c.Baked, c.Failed, c.NoData, c.Retried, c.Dropped);
        }
    }

    /// <summary>True when nothing is waiting or baking.</summary>
    public bool IsIdle => !PlanPending && PendingCount == 0;

    /// <summary>
    /// <see cref="IsIdle"/> and <see cref="CountersFor"/> for the game's main thread: false when another thread holds the
    /// scheduler (the bake threads can lose the processor while they do), so the caller asks again in a later frame.
    /// </summary>
    public bool TryState(string layer, out bool idle, out BakeCounters counters)
    {
        idle = false;
        counters = default;
        if (!_layerIndex.TryGetValue(layer, out int i) || !Monitor.TryEnter(_planGate)) return false;
        bool planning;
        try { planning = _planning || _postedWants != null || _postedLookahead != null; }
        finally { Monitor.Exit(_planGate); }
        if (!Monitor.TryEnter(_gate)) return false;
        try
        {
            var c = _counters[i];
            counters = new BakeCounters(c.Queued, c.InFlight, c.Baked, c.Failed, c.NoData, c.Retried, c.Dropped);
            idle = !planning && _jobs.Count == 0;
            return true;
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    /// <summary>Waiting plus baking, all layers.</summary>
    public int PendingCount { get { lock (_gate) return _jobs.Count; } }

    // ---- groups ----

    /// <summary>
    /// Cancels every waiting and running bake of the group's layers (and dependency bakes of them run by other jobs),
    /// and refuses new ones until <see cref="ResumeGroup"/>. Running bakes stop at their next cancellation check; use
    /// <see cref="WaitGroupIdle"/> before deleting the group's files.
    /// </summary>
    public void PauseGroup(string group)
    {
        CancellationTokenSource old;
        lock (_gate)
        {
            _paused.Add(group);
            foreach (var job in _jobs.Values.Where(j => j.State != JobState.InFlight && GroupOf(j.Layer) == group).ToList())
                RemoveWaitingLocked(job);
            old = _groupCts.GetValueOrDefault(group) ?? new CancellationTokenSource();
            _groupCts[group] = new CancellationTokenSource();
        }
        old.Cancel();
    }

    /// <summary>Waits until no bake touches the group (true), or the timeout (false).</summary>
    public bool WaitGroupIdle(string group, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        lock (_gate)
        {
            while (_groupBusy.GetValueOrDefault(group) > 0)
            {
                var left = timeout - sw.Elapsed;
                if (left <= TimeSpan.Zero) return false;
                Monitor.Wait(_gate, left);
            }
            return true;
        }
    }

    /// <summary>Lets the group bake again and forgets its session failures.</summary>
    public void ResumeGroup(string group)
    {
        lock (_gate) _paused.Remove(group);
        foreach (var k in _failed.Keys.Where(k => GroupOf(k.Item1) == group).ToList()) _failed.TryRemove(k, out _);
    }

    public bool IsPaused(string group) { lock (_gate) return _paused.Contains(group); }

    private string GroupOf(int layer) => _layers[layer].CacheGroup;

    private bool EnterGroup(string group)
    {
        lock (_gate)
        {
            if (_paused.Contains(group)) return false;
            _groupBusy[group] = _groupBusy.GetValueOrDefault(group) + 1;
            return true;
        }
    }

    private void LeaveGroup(string group)
    {
        lock (_gate)
        {
            _groupBusy[group]--;
            Monitor.PulseAll(_gate);
        }
    }

    private CancellationToken GroupToken(string group)
    {
        lock (_gate) return _groupCts[group].Token;
    }

    // ---- workers ----

    private void WorkerLoop()
    {
        while (true)
        {
            Job job;
            lock (_gate)
            {
                while (true)
                {
                    if (_stopping) return;
                    PromoteDueLocked(out long waitTicks);
                    if (_queue.Count > 0) break;
                    int ms = waitTicks == long.MaxValue ? 1000 : (int)Math.Clamp(waitTicks * 1000 / Stopwatch.Frequency + 1, 1, 1000);
                    Monitor.Wait(_gate, ms);
                }
                job = _queue.Min!;
                // From high up the view never runs out of wishes, so the ground ahead gets every third turn.
                if (CoarseFirst >= 0 && job.Rank > 0 && ++_turn % 3 == 0)
                    job = _queue.FirstOrDefault(j => j.Lane == BakeLane.Lookahead && j.Need < 180) ?? job;
                _queue.Remove(job);
                job.State = JobState.InFlight;
                var c = _counters[job.Layer];
                c.Queued--;
                c.InFlight++;
            }

            try
            {
                _cpu.Run(() => RunAsync(job)).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                // RunAsync handles its own outcomes; this only guards the thread.
                Note($"bake worker: unexpected {ex.GetType().Name}: {ex.Message}");
                lock (_gate)
                {
                    _jobs.Remove((job.Layer, job.Key.Value));
                    _counters[job.Layer].InFlight--;
                    _counters[job.Layer].Failed++;
                }
            }
        }
    }

    private void PromoteDueLocked(out long waitTicks)
    {
        waitTicks = long.MaxValue;
        if (_delayed.Count == 0) return;
        long now = Stopwatch.GetTimestamp();
        for (int i = _delayed.Count - 1; i >= 0; i--)
        {
            var j = _delayed[i];
            if (j.NotBefore <= now)
            {
                _delayed.RemoveAt(i);
                j.State = JobState.Queued;
                _queue.Add(j);
            }
            else waitTicks = Math.Min(waitTicks, j.NotBefore - now);
        }
    }

    private async Task RunAsync(Job job)
    {
        var layer = _layers[job.Layer];
        string group = layer.CacheGroup;
        bool entered = EnterGroup(group);
        string outcome = "cancelled";
        Exception? error = null;
        try
        {
            if (!entered) return;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(GroupToken(group), _shutdown.Token);
            var ct = linked.Token;
            if (_cache.Contains(layer.Name, job.Key) || _cache.IsNoData(layer.Name, job.Key, layer.BakeVersion))
            {
                // Baked meanwhile (a dependency of another page, or an earlier run): just announce it. A stale-version
                // page is found and deleted by the next load, which asks again.
                _ready.Enqueue(new PageReady(layer.Name, job.Key, _cache.Contains(layer.Name, job.Key)));
                outcome = "cached";
                return;
            }
            var chain = new HashSet<(int, ulong)> { (job.Layer, job.Key.Value) };
            var page = await layer.BakeAsync(job.Key, new Context(this, job.Layer, chain, ct), ct);
            ct.ThrowIfCancellationRequested();
            outcome = Store(job.Layer, job.Key, page) ? "baked" : "nodata";
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested || IsPaused(group) || GroupCancelled(group))
        {
            outcome = "cancelled";
        }
        catch (SourceUnavailableException e) when (e.Permanent)
        {
            // A source that does not exist at all: no data here, remembered.
            try
            {
                Store(job.Layer, job.Key, null);
                outcome = "nodata";
            }
            catch (Exception storeError) { error = storeError; outcome = "failed"; }
        }
        catch (SourceUnavailableException e)
        {
            error = e;
            outcome = "transient";
        }
        catch (Exception e)
        {
            error = e;
            outcome = "failed";
        }
        finally
        {
            if (entered) LeaveGroup(group);
            Finish(job, outcome, error);
        }
    }

    private bool GroupCancelled(string group)
    {
        lock (_gate) return !_groupCts.TryGetValue(group, out var cts) || cts.IsCancellationRequested;
    }

    private void Finish(Job job, string outcome, Exception? error)
    {
        var layer = _layers[job.Layer];
        lock (_gate)
        {
            var c = _counters[job.Layer];
            c.InFlight--;
            switch (outcome)
            {
                case "transient" when job.Attempts + 1 < _o.MaxAttempts && !_stopping && !_paused.Contains(layer.CacheGroup):
                    job.Attempts++;
                    c.Retried++;
                    double delay = Math.Min(_o.BaseRetryDelay.TotalSeconds * Math.Pow(2, job.Attempts - 1), _o.MaxRetryDelay.TotalSeconds);
                    job.NotBefore = Stopwatch.GetTimestamp() + (long)(delay * Stopwatch.Frequency);
                    job.State = JobState.Delayed;
                    _delayed.Add(job);
                    c.Queued++;
                    Monitor.Pulse(_gate);
                    return;
                case "transient":
                    c.Failed++; // given up for now; not remembered, so a later request tries again
                    break;
                case "failed":
                    c.Failed++;
                    _failed[(job.Layer, job.Key.Value)] = error?.Message ?? "failed";
                    _ready.Enqueue(new PageReady(layer.Name, job.Key, false)); // the engine stops waiting for it
                    break;
            }
            _jobs.Remove((job.Layer, job.Key.Value));
            Monitor.PulseAll(_gate);
        }
        if (error != null && (outcome == "failed" || job.Attempts + 1 >= _o.MaxAttempts))
            Note($"{layer.Name} {job.Key}: {(outcome == "failed" ? "bake failed" : "gave up for now")} ({error.GetType().Name}: {error.Message})");
    }

    /// <summary>Writes a bake result (page or no-data marker) and announces it. True if it had data.</summary>
    private bool Store(int layerIndex, PageKey key, BakedPage? page)
    {
        var layer = _layers[layerIndex];
        if (page != null)
        {
            _cache.Put(layer.Name, key, layer.BakeVersion, page.Blob, page.IsConstant);
            lock (_gate) _counters[layerIndex].Baked++;
            _ready.Enqueue(new PageReady(layer.Name, key, true));
            return true;
        }
        _cache.PutNoData(layer.Name, key, layer.BakeVersion);
        lock (_gate) _counters[layerIndex].NoData++;
        _ready.Enqueue(new PageReady(layer.Name, key, false));
        return false;
    }

    private void Note(string message)
    {
        if (Interlocked.Increment(ref _loggedFailures) > 50) return;
        try { _o.Log?.Invoke(message); }
        catch { /* logging must never take a worker down */ }
    }

    /// <summary>What one bake may use: its group's sources and other layers' pages.</summary>
    private sealed class Context(BakeScheduler owner, int layer, HashSet<(int, ulong)> chain, CancellationToken ct) : IBakeContext
    {
        public IRangeSource Open(string urlOrPath)
        {
            ct.ThrowIfCancellationRequested();
            if (owner._open == null) throw new SourceUnavailableException(urlOrPath, false, "no source opener configured");
            return owner._open(owner._layers[layer].CacheGroup, urlOrPath);
        }

        public async Task<BakedPage?> GetPageAsync(string layerName, PageKey key, CancellationToken token)
        {
            if (!owner._layerIndex.TryGetValue(layerName, out int i))
                throw new ArgumentException($"no on-demand layer is called '{layerName}'", nameof(layerName));
            var dep = owner._layers[i];
            if (chain.Contains((i, key.Value)))
                throw new InvalidOperationException($"dependency cycle: {dep.Name} {key} is already being baked in this chain");
            if (chain.Count >= owner._o.MaxDependencyDepth)
                throw new InvalidOperationException($"dependency chain deeper than {owner._o.MaxDependencyDepth} at {dep.Name} {key}");

            switch (owner._cache.TryGet(dep.Name, key, dep.BakeVersion, out var cached))
            {
                case PageCacheStatus.NoData:
                    return null;
                case PageCacheStatus.Hit:
                    var rgba = new byte[PageLayout.PageBytes];
                    try
                    {
                        PackFormat.DecodeBlob(cached.Blob, cached.IsConstant, rgba);
                        return new BakedPage(key, rgba, cached.Blob, cached.IsConstant);
                    }
                    catch (InvalidDataException)
                    {
                        owner._cache.Remove(dep.Name, key); // damaged despite its CRC: bake it again below
                    }
                    break;
            }
            if (!dep.MayCover(key)) return null;

            // Another worker has it in hand: wait for that rather than bake it twice. No deadlock: layers depend on one
            // another in one direction only, and a job in flight already has its thread.
            if (owner.IsInFlight(i, key))
            {
                while (owner.IsInFlight(i, key)) await Task.Delay(50, token);
                ct.ThrowIfCancellationRequested();
                return await GetPageAsync(layerName, key, token);
            }

            // Bake it here, first. Counts against its own group, which may be paused for deletion.
            if (!owner.EnterGroup(dep.CacheGroup))
                throw new SourceUnavailableException($"{dep.Name} {key}", false, $"cache group '{dep.CacheGroup}' is being deleted");
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, ct, owner.GroupToken(dep.CacheGroup));
                var next = new HashSet<(int, ulong)>(chain) { (i, key.Value) };
                var page = await dep.BakeAsync(key, new Context(owner, i, next, linked.Token), linked.Token);
                linked.Token.ThrowIfCancellationRequested();
                owner.Store(i, key, page);
                return page;
            }
            finally
            {
                owner.LeaveGroup(dep.CacheGroup);
            }
        }
    }

    /// <summary>How long after <see cref="BeginStop"/> <see cref="Dispose"/> still waits for bakes to notice.</summary>
    public static readonly TimeSpan StopWait = TimeSpan.FromSeconds(3);

    private long _stopBy;

    /// <summary>
    /// Tells the bakes to stop and returns at once. With several schedulers, call this on all of them before disposing
    /// any: they share the threads, and then they share one wait instead of adding theirs up (45 s, 15 Dec).
    /// </summary>
    public void BeginStop()
    {
        lock (_gate)
        {
            if (_stopping) return;
            _stopping = true;
            _stopBy = Stopwatch.GetTimestamp() + (long)(StopWait.TotalSeconds * Stopwatch.Frequency);
            _queue.Clear();
            _delayed.Clear();
            Monitor.PulseAll(_gate);
        }
        _shutdown.Cancel();
        lock (_planGate) Monitor.PulseAll(_planGate);
    }

    /// <summary>
    /// Stops, waiting until <see cref="StopWait"/> after the stop was asked for at most. A bake that is still running then
    /// throws its page away when it ends (it checks for the stop before storing), so the cache may be closed.
    /// </summary>
    public void Dispose()
    {
        BeginStop();
        foreach (var w in _workers)
        {
            double left = (_stopBy - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency;
            w.Join(TimeSpan.FromSeconds(Math.Max(0, left)));
        }
    }
}
