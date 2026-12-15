using EarthStream.Core.Streaming;

namespace EarthStream.Core.Residency;

public sealed record ResidencySettings
{
    /// <summary>
    /// Pool size N: GPU array layers available for pages. 2048 is the array-layer limit of common desktop GPUs
    /// (the mod clamps to the device's maxImageArrayLayers); at rgba8 that is 512 MiB of VRAM. The camera's page
    /// budget follows from it (see <see cref="ResidencyManager.CameraPageBudget"/>).
    /// </summary>
    public int SlotCount { get; init; } = 2048;

    /// <summary>K: most pages uploaded per frame (each is a 256² copy into the pool).</summary>
    public int UploadBudgetPerFrame { get; init; } = 32;

    /// <summary>
    /// Levels 0..PinnedMaxLevel are loaded first and never evicted (format.md §4). -1 pins nothing (unless
    /// <see cref="PinCoarsestDataLevel"/> applies).
    /// </summary>
    public int PinnedMaxLevel { get; init; } = 4;

    /// <summary>
    /// If no page at levels 0..PinnedMaxLevel exists (a regional layer such as Starbase, L11..L18), pin the
    /// coarsest level that has any pages instead, so the layer still has a hole-free fallback inside its coverage.
    /// </summary>
    public bool PinCoarsestDataLevel { get; init; } = true;

    /// <summary>
    /// Fraction of the pool pinned pages may take; any pinned level that would not fit is left unpinned (it still
    /// streams like any other level). Keeps room for streaming when the layer has full coarse coverage: with the
    /// defaults, full-coverage L0..L3 (510 pages) is pinned and L4 (another 1536) is not.
    /// </summary>
    public double MaxPinnedFraction { get; init; } = 0.5;

    /// <summary>
    /// Slots kept out of the camera's page budget, for predictor requests and for pages leaving the wanted set
    /// that are still inside the hysteresis window.
    /// </summary>
    public int ReserveSlots { get; init; } = 128;

    /// <summary>Frames a page stays protected from eviction after it was last wanted (unless a more important page needs the slot).</summary>
    public int HysteresisFrames { get; init; } = 30;

    /// <summary>Frames a request may go unwanted before it is cancelled (debounces LOD flicker).</summary>
    public int CancelAfterFrames { get; init; } = 15;

    /// <summary>Most requests outstanding at once (queued, loading or loaded-not-uploaded). Bounds RAM use.</summary>
    public int MaxOutstandingRequests { get; init; } = 256;

    /// <summary>
    /// Most outstanding requests that are not due yet (DueSeconds &gt; 0: the predictor's prefetch lane). The rest
    /// of <see cref="MaxOutstandingRequests"/> stays open for pages wanted now, and a page wanted now that finds the
    /// whole bound taken cancels the least urgent prefetch request (research 07 §4.4).
    /// </summary>
    public int MaxPrefetchOutstanding { get; init; } = 128;

    /// <summary>Monotonic wall clock in seconds for the load-latency estimate; null = a Stopwatch.</summary>
    public Func<double>? WallClock { get; init; }

    /// <summary>Starting value of the load-latency estimate, wall seconds.</summary>
    public double InitialLatencySeconds { get; init; } = 0.5;

    /// <summary>Warnings (missing pinned levels, failed pages). Called on the main thread.</summary>
    public Action<string>? Log { get; init; }

    /// <summary>
    /// Safety net for <see cref="PageLoadStatus.Deferred"/> pages: one still wanted this many frames after it was
    /// deferred is asked for again even if no ready event came. Normally <see cref="ResidencyManager.NotifyReady"/>
    /// brings it back first; this only bounds the cost of a lost event. 0 = never retry without an event.
    /// </summary>
    public int DeferredRetryFrames { get; init; } = 600;
}

/// <summary>A page to copy into pool slot <see cref="Slot"/> this frame. Release <see cref="Page"/> after copying.</summary>
public readonly record struct PageUpload(int Slot, LoadedPage Page)
{
    public PageKey Key => Page.Key;
}

/// <summary>A page that left the pool this frame to make room.</summary>
public readonly record struct PageEviction(int Slot, PageKey Key);

/// <summary>What one <see cref="ResidencyManager.Update"/> did. Reused between frames: consume it before the next call.</summary>
public sealed class FrameUpdate
{
    public long Frame { get; internal set; }
    /// <summary>Pages to copy into the pool this frame (at most the upload budget). The caller must Release each.</summary>
    public List<PageUpload> Uploads { get; } = new();
    public List<PageEviction> Evictions { get; } = new();
    public int NewRequests { get; internal set; }
    public int Cancelled { get; internal set; }
    public int Missing { get; internal set; }
    /// <summary>Prefetch (not yet due) requests cancelled to make room for pages wanted now.</summary>
    public int PrefetchDisplaced { get; internal set; }
    /// <summary>Prefetch requests not issued this frame because the prefetch lane was full.</summary>
    public int PrefetchLaneFull { get; internal set; }
    public int Failed { get; internal set; }
    /// <summary>Loads answered <see cref="PageLoadStatus.Deferred"/> this frame (not ready yet; asked again when ready).</summary>
    public int DeferredLoads { get; internal set; }
    /// <summary>Loaded pages held back because no slot could be freed (every slot pinned, referenced or just uploaded).</summary>
    public int Deferred { get; internal set; }
    /// <summary>
    /// Wanted pages not requested this frame because the pool cannot hold the whole wanted set and they are the
    /// least important. Persistently non-zero means the camera budget is too large for the pool.
    /// </summary>
    public int OverCapacity { get; internal set; }

    internal void Reset(long frame)
    {
        Frame = frame;
        Uploads.Clear();
        Evictions.Clear();
        NewRequests = Cancelled = Missing = Failed = Deferred = DeferredLoads = OverCapacity = PrefetchDisplaced = PrefetchLaneFull = 0;
    }
}

/// <summary>
/// Glue between selection, the IO workers and the GPU pool. Once per frame, on the main thread:
/// <code>
///   wanted.Clear();
///   PageSelector.SelectFromCamera(camera, residency.FitSelection(selection), source, wanted);
///   PageSelector.AddExternalRequest(...);              // predictor, any number
///   var update = residency.Update(wanted);
///   foreach (var u in update.Uploads) { copy u.Page.Rgba to staging for slot u.Slot; u.Page.Release(); }
///   tableUpdater.Update(residency.Pool, window, table, residency.Frame, fadeFrames);
/// </code>
/// Update requests what is wanted and not resident (most urgent first), cancels what has stopped being wanted,
/// and turns finished loads into uploads within the per-frame budget, evicting as needed.
/// <para>
/// <b>Capacity.</b> The pool cannot always hold the whole wanted set (a predictor burst, a budget set too high).
/// Then the wanted pages are ranked by <see cref="PagePriority.CompareImportance"/> and only the top
/// <see cref="StreamingCapacity"/> are admitted: the rest are not requested, and resident ones among them are the
/// first to give up their slots. So under pressure the pool converges on the most important pages (the finest
/// pages under the camera keep theirs; the least visible go), instead of filling with whatever loaded first.
/// <see cref="FitSelection(SelectionSettings)"/> keeps the camera's own selection inside the capacity so this is the exception.
/// </para>
/// </summary>
public sealed class ResidencyManager : IResidencyView, IDisposable
{
    /// <summary>Most pages the coarsest-data-level search looks at, bounding its start-up cost.</summary>
    private const int MaxPinSearchFrontier = 1 << 16;

    private enum RankedState : byte { Absent, Ready, Resident }

    private readonly record struct Ranked(PageKey Key, PagePriority Priority, RankedState State);

    private readonly IPageSource _source;
    private readonly PageLoader _loader;
    private readonly bool _ownsLoader;
    private readonly ResidencySettings _settings;
    private readonly FrameUpdate _update = new();

    private readonly HashSet<ulong> _pinned = new();          // every key that should be pinned
    private readonly HashSet<ulong> _pinnedPending = new();   // pinned keys not yet resident
    private readonly HashSet<ulong> _missing = new();         // known absent or unreadable: never re-request
    private readonly Dictionary<ulong, long> _deferred = new(); // answered Deferred: key -> frame; wait for NotifyReady
    private readonly Dictionary<ulong, long> _issuedFrame = new(); // outstanding key -> frame it was first requested
    private readonly List<(PageKey Key, long Frame)> _recentReady = new(); // NotifyReady calls, for loads still in flight
    private readonly Dictionary<ulong, long> _outstanding = new(); // key -> last frame it was wanted
    private readonly Dictionary<ulong, PagePriority> _outstandingPriority = new(); // key -> priority last requested with
    private readonly HashSet<ulong> _prefetchLane = new();     // outstanding keys whose last priority was not yet due
    private readonly Dictionary<ulong, double> _requestedAt = new(); // key -> wall seconds of its first request
    private readonly Func<double> _wallClock;
    private readonly List<LoadedPage> _ready = new();         // loaded but waiting for a free slot
    private readonly HashSet<ulong> _readyKeys = new();
    private readonly List<LoadedPage> _drained = new();
    private readonly List<(PageKey Key, PagePriority Priority)> _candidates = new();
    private readonly List<Ranked> _ranked = new();            // wanted unpinned pages, most important first when over capacity
    private readonly HashSet<ulong> _overCapacity = new();    // wanted pages ranked below the capacity cut this frame
    private int _admittedCount;                               // _ranked[0.._admittedCount) are admitted
    private int _displaceCursor;                              // next over-capacity page to give up its slot (walks down)
    private readonly List<ulong> _scratchKeys = new();
    private SelectionSettings? _fitInput, _fitOutput;
    private int _fitBudget;

    public PagePool Pool { get; }
    public long Frame { get; private set; }
    public ResidencySettings Settings => _settings;
    public int PinnedTargetCount => _pinned.Count;
    public int OutstandingCount => _outstanding.Count;

    /// <summary>True while a request for <paramref name="key"/> is outstanding (queued, loading or loaded, not placed).</summary>
    public bool IsRequestOutstanding(PageKey key) => _outstanding.ContainsKey(key.Value);

    /// <summary>Outstanding requests in the prefetch lane (not yet due).</summary>
    public int PrefetchOutstandingCount => _prefetchLane.Count;

    /// <summary>
    /// Exponential moving average (weight 0.1) of the wall time from a page's first request to its upload, seconds.
    /// The predictor subtracts it from its deadlines.
    /// </summary>
    public double LatencyEstimateSeconds { get; private set; }

    /// <summary>Uploads that fed <see cref="LatencyEstimateSeconds"/>.</summary>
    public long LatencySamples { get; private set; }

    /// <summary>
    /// Slots available to streamed (unpinned) pages: the pool minus pinned pages (resident or still coming) minus
    /// unpinned pages held by <see cref="AddRef"/>.
    /// </summary>
    public int StreamingCapacity =>
        Math.Max(0, Pool.SlotCount - Pool.PinnedCount - _pinnedPending.Count - Pool.ReferencedUnpinnedCount);

    /// <summary>
    /// The most pages the camera's selection should ask for: <see cref="StreamingCapacity"/> minus
    /// <see cref="ResidencySettings.ReserveSlots"/> (brief 01 §2.3 step 5). Conservative, because the selection
    /// also counts its pinned ancestors.
    /// </summary>
    public int CameraPageBudget => Math.Max(1, StreamingCapacity - _settings.ReserveSlots);

    /// <param name="loader">The IO workers. If <paramref name="ownsLoader"/>, disposing this disposes it.</param>
    public ResidencyManager(IPageSource source, PageLoader loader, ResidencySettings settings, bool ownsLoader = false)
    {
        _source = source;
        _loader = loader;
        _ownsLoader = ownsLoader;
        _settings = settings;
        Pool = new PagePool(settings.SlotCount, settings.HysteresisFrames);
        LatencyEstimateSeconds = Math.Max(0, settings.InitialLatencySeconds);
        if (settings.WallClock != null)
            _wallClock = settings.WallClock;
        else
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _wallClock = () => sw.Elapsed.TotalSeconds;
        }
    }

    /// <summary>
    /// <paramref name="selection"/> with <see cref="SelectionSettings.MaxPages"/> clamped to
    /// <see cref="CameraPageBudget"/>, so the selector relaxes its threshold rather than asking for more pages
    /// than the pool can hold. Cached: calling it every frame with the same settings allocates nothing.
    /// </summary>
    public SelectionSettings FitSelection(SelectionSettings selection) => FitSelection(selection, 0);

    /// <summary>
    /// As <see cref="FitSelection(SelectionSettings)"/>, with <paramref name="extraReserve"/> more slots kept out of
    /// the camera's budget (the predictor's floor, research 07 §4.3).
    /// </summary>
    public SelectionSettings FitSelection(SelectionSettings selection, int extraReserve)
    {
        int budget = Math.Max(1, CameraPageBudget - Math.Max(0, extraReserve));
        if (selection.MaxPages <= budget) return selection;
        if (!ReferenceEquals(selection, _fitInput) || budget != _fitBudget)
        {
            _fitInput = selection;
            _fitBudget = budget;
            _fitOutput = selection with { MaxPages = budget };
        }
        return _fitOutput!;
    }

    /// <summary>
    /// Registers the pages to pin. They are requested ahead of everything else and, once resident, never
    /// evicted, so the page table always has an ancestor to fall back to (no holes).
    /// <list type="bullet">
    /// <item>Every existing page of levels 0..<see cref="ResidencySettings.PinnedMaxLevel"/>.</item>
    /// <item>If that finds nothing and <see cref="ResidencySettings.PinCoarsestDataLevel"/> is set: every page of
    /// the coarsest level that has any, which for a regional layer is its whole coverage at its MinLevel.</item>
    /// <item>A level that would push pinned pages past <see cref="ResidencySettings.MaxPinnedFraction"/> of the
    /// pool is not pinned, nor is anything finer; a warning is logged.</item>
    /// </list>
    /// The search walks down from the six faces, pruned by <see cref="IPageSource.MayHaveData"/>, so a sparse
    /// layer costs a handful of lookups per level rather than a scan of every key.
    /// </summary>
    public void PinCoarseLevels()
    {
        int budget = (int)(_settings.SlotCount * _settings.MaxPinnedFraction);
        var frontier = new List<PageKey>();
        var next = new List<PageKey>();
        var levelKeys = new List<ulong>();
        for (int f = 0; f < CubeMap.FaceCount; f++)
        {
            var root = new PageKey(f, 0, 0, 0);
            if (_source.MayHaveData(root)) frontier.Add(root);
        }

        bool pinnedAny = false;
        for (int level = 0; level <= PageLayout.MaxLevel && frontier.Count > 0; level++)
        {
            bool inBand = level <= _settings.PinnedMaxLevel || (!pinnedAny && _settings.PinCoarsestDataLevel);
            if (!inBand) break;

            levelKeys.Clear();
            foreach (var key in frontier)
                if (_source.HasPage(key)) levelKeys.Add(key.Value);
            if (levelKeys.Count > 0)
            {
                if (_pinned.Count + levelKeys.Count > budget)
                {
                    _settings.Log?.Invoke(pinnedAny
                        ? $"pinning stops at L{level - 1}: L{level} has {levelKeys.Count} pages and the pin budget is {budget} of {_settings.SlotCount} slots"
                        : $"nothing pinned: the coarsest level with data, L{level}, has {levelKeys.Count} pages and the pin budget is {budget} of {_settings.SlotCount} slots; pages without a resident ancestor show stock");
                    break;
                }
                foreach (ulong k in levelKeys)
                {
                    _pinned.Add(k);
                    if (!Pool.IsResident(PageKey.FromTrustedValue(k))) _pinnedPending.Add(k);
                }
                pinnedAny = true;
            }

            if (level == PageLayout.MaxLevel) break;
            next.Clear();
            foreach (var key in frontier)
            for (int i = 0; i < 4; i++)
            {
                var child = key.Child(i);
                if (_source.MayHaveData(child)) next.Add(child);
            }
            if (next.Count > MaxPinSearchFrontier)
            {
                if (!pinnedAny)
                    _settings.Log?.Invoke($"nothing pinned: no data down to L{level}, and L{level + 1} has too many candidate pages to search");
                break;
            }
            (frontier, next) = (next, frontier);
        }
    }

    /// <summary>True once every pinned page is resident (or known missing).</summary>
    public bool PinnedComplete => _pinnedPending.Count == 0;

    public bool IsKnownMissing(PageKey key) => _missing.Contains(key.Value);

    /// <summary>True while <paramref name="key"/> waits for a ready event after a <see cref="PageLoadStatus.Deferred"/> load.</summary>
    public bool IsDeferred(PageKey key) => _deferred.ContainsKey(key.Value);

    /// <summary>Pages waiting for a ready event.</summary>
    public int DeferredCount => _deferred.Count;

    private WantedSet? _lastWanted;

    /// <summary>
    /// Main thread: the pages that wait for a ready event and were wanted in the last <see cref="Update"/>, with their
    /// priorities there: what the camera (and the merged predictor pages, due later) is waiting on from the on-demand
    /// baker. Appends to <paramref name="output"/>; returns how many.
    /// </summary>
    public int CollectWaitingOnBakes(List<(PageKey Key, PagePriority Priority)> output)
    {
        if (_lastWanted == null || _deferred.Count == 0) return 0;
        int n = 0;
        foreach (ulong k in _deferred.Keys)
        {
            var key = PageKey.FromTrustedValue(k);
            if (_lastWanted.TryGetPriority(key, out var p)) { output.Add((key, p)); n++; }
        }
        return n;
    }

    /// <summary>
    /// Main thread: the source can now produce <paramref name="key"/> (an on-demand bake finished, or found there is no
    /// data). The key and every deferred page below it (whose composite or fill waited on it) become request
    /// candidates again. A load of such a page that is still in flight and comes back Deferred is not parked either:
    /// it raced the bake, so it is asked for again next frame.
    /// </summary>
    public void NotifyReady(PageKey key)
    {
        _recentReady.Add((key, Frame));
        if (_deferred.Count == 0) return;
        _scratchKeys.Clear();
        foreach (ulong k in _deferred.Keys)
            if (key.IsAncestorOrSelfOf(PageKey.FromTrustedValue(k))) _scratchKeys.Add(k);
        foreach (ulong k in _scratchKeys) _deferred.Remove(k);
    }

    /// <summary>
    /// Main thread: forgets everything streamed so far, so every page is loaded again from the sources: frees every
    /// resident page (pinned ones go back to pending), drops loaded-but-unplaced pages, cancels outstanding loads and
    /// clears the negative cache and the deferred set. Used after an on-demand cache was deleted. The page table falls
    /// back to stock until the pages return. Evictions are not reported in <see cref="FrameUpdate.Evictions"/>.
    /// </summary>
    public void Flush()
    {
        foreach (var p in _ready) p.Release();
        _ready.Clear();
        _readyKeys.Clear();
        foreach (ulong k in _outstanding.Keys) _loader.Cancel(PageKey.FromTrustedValue(k));
        _outstanding.Clear();
        _outstandingPriority.Clear();
        _prefetchLane.Clear();
        _requestedAt.Clear();
        _issuedFrame.Clear();
        _missing.Clear();
        _deferred.Clear();
        _recentReady.Clear();
        _scratchKeys.Clear();
        for (int s = 0; s < Pool.SlotCount; s++)
            if (Pool.KeyInSlot(s) is { } k) _scratchKeys.Add(k.Value);
        foreach (ulong k in _scratchKeys)
        {
            Pool.Free(PageKey.FromTrustedValue(k));
            if (_pinned.Contains(k)) _pinnedPending.Add(k);
        }
        _scratchKeys.Clear();
    }

    public bool TryGetResident(PageKey key, out int slot, out long uploadFrame) => Pool.TryGetResident(key, out slot, out uploadFrame);

    /// <summary>Protects a resident page from eviction (e.g. while something else depends on it).</summary>
    public bool AddRef(PageKey key) => Pool.AddRef(key);
    public bool Release(PageKey key) => Pool.Release(key);

    /// <summary>Advances one frame. See the type's remarks. The returned object is reused by the next call.</summary>
    public FrameUpdate Update(WantedSet wanted)
    {
        Frame++;
        _update.Reset(Frame);
        _lastWanted = wanted;

        CollectCandidates(wanted);
        IssueRequests();
        CancelStale();
        PlaceReadyPages(wanted);
        DrainLoads(wanted);
        PruneRecentReady();
        return _update;
    }

    /// <summary>
    /// Touches wanted resident pages, applies the capacity cut, and gathers the admitted wanted pages that are
    /// not resident (plus pending pinned pages) as request candidates, most urgent first.
    /// </summary>
    private void CollectCandidates(WantedSet wanted)
    {
        _candidates.Clear();
        _ranked.Clear();
        _overCapacity.Clear();
        foreach (ulong k in _pinnedPending)
        {
            if (_readyKeys.Contains(k) || StillDeferred(k)) continue;
            var key = PageKey.FromTrustedValue(k);
            _candidates.Add((key, PagePriority.Pinned(key.Level)));
        }

        foreach (var (key, priority) in wanted)
        {
            bool resident = Pool.Touch(key, Frame);
            if (_pinned.Contains(key.Value)) continue; // pinned pages have their own slots and their own requests
            if (resident) { _ranked.Add(new Ranked(key, priority, RankedState.Resident)); continue; }
            if (_readyKeys.Contains(key.Value)) { _ranked.Add(new Ranked(key, priority, RankedState.Ready)); continue; }
            if (_missing.Contains(key.Value) || StillDeferred(key.Value)) continue;
            if (!_source.HasPage(key))
            {
                _missing.Add(key.Value);
                continue;
            }
            _ranked.Add(new Ranked(key, priority, RankedState.Absent));
        }

        int capacity = StreamingCapacity;
        if (_ranked.Count > capacity)
        {
            // Most important first; the key breaks ties so the cut is deterministic from frame to frame.
            _ranked.Sort(static (a, b) =>
            {
                int c = PagePriority.CompareImportance(a.Priority, b.Priority);
                return c != 0 ? c : a.Key.Value.CompareTo(b.Key.Value);
            });
            for (int i = capacity; i < _ranked.Count; i++)
            {
                _overCapacity.Add(_ranked[i].Key.Value);
                if (_ranked[i].State == RankedState.Absent) _update.OverCapacity++;
            }
            _admittedCount = capacity;
        }
        else
        {
            _admittedCount = _ranked.Count;
        }
        _displaceCursor = _ranked.Count - 1;

        for (int i = 0; i < _admittedCount; i++)
            if (_ranked[i].State == RankedState.Absent) _candidates.Add((_ranked[i].Key, _ranked[i].Priority));
        // Most urgent first, so the outstanding-request bound keeps the right ones.
        _candidates.Sort(static (a, b) =>
        {
            int c = a.Priority.CompareTo(b.Priority);
            return c != 0 ? c : a.Key.Value.CompareTo(b.Key.Value);
        });
    }

    /// <summary>True if the key waits for a ready event; past <see cref="ResidencySettings.DeferredRetryFrames"/> it is released.</summary>
    private bool StillDeferred(ulong key)
    {
        if (!_deferred.TryGetValue(key, out long since)) return false;
        int retry = _settings.DeferredRetryFrames;
        if (retry > 0 && Frame - since >= retry)
        {
            _deferred.Remove(key);
            return false;
        }
        return true;
    }

    /// <summary>True if a ready event for the key or one of its ancestors came at or after <paramref name="sinceFrame"/>.</summary>
    private bool ReadySince(PageKey key, long sinceFrame)
    {
        for (int i = _recentReady.Count - 1; i >= 0; i--)
        {
            var (k, f) = _recentReady[i];
            if (f < sinceFrame) break; // appended in frame order
            if (k.IsAncestorOrSelfOf(key)) return true;
        }
        return false;
    }

    /// <summary>Drops ready events older than every outstanding request (they cannot matter any more).</summary>
    private void PruneRecentReady()
    {
        if (_recentReady.Count == 0) return;
        long oldest = Frame;
        foreach (long f in _issuedFrame.Values) if (f < oldest) oldest = f;
        int drop = 0;
        while (drop < _recentReady.Count && _recentReady[drop].Frame < oldest) drop++;
        if (drop > 0) _recentReady.RemoveRange(0, drop);
    }

    private void IssueRequests()
    {
        foreach (var (key, priority) in _candidates)
        {
            bool known = _outstanding.ContainsKey(key.Value);
            bool prefetch = priority.DueSeconds > 0;
            if (!known)
            {
                if (prefetch && _prefetchLane.Count >= _settings.MaxPrefetchOutstanding)
                {
                    _update.PrefetchLaneFull++;
                    continue;
                }
                if (_outstanding.Count >= _settings.MaxOutstandingRequests && (prefetch || !DisplacePrefetchRequest()))
                    continue;
            }
            var result = _loader.Request(key, priority);
            if (result == RequestResult.Rejected) continue;
            _outstanding[key.Value] = Frame;
            _outstandingPriority[key.Value] = priority;
            if (prefetch) _prefetchLane.Add(key.Value);
            else _prefetchLane.Remove(key.Value);
            if (!known)
            {
                _requestedAt.TryAdd(key.Value, _wallClock());
                _issuedFrame.TryAdd(key.Value, Frame);
            }
            if (result == RequestResult.Queued) _update.NewRequests++;
        }
    }

    /// <summary>
    /// Cancels the least urgent outstanding prefetch request so a page wanted now can take its place. False if the
    /// prefetch lane is empty.
    /// </summary>
    private bool DisplacePrefetchRequest()
    {
        ulong worst = 0;
        PagePriority worstPriority = default;
        bool found = false;
        foreach (ulong k in _prefetchLane)
        {
            var p = _outstandingPriority[k];
            if (!found || p > worstPriority || (p.CompareTo(worstPriority) == 0 && k > worst))
            {
                worst = k;
                worstPriority = p;
                found = true;
            }
        }
        if (!found) return false;
        _loader.Cancel(PageKey.FromTrustedValue(worst)); // an in-flight load is discarded when it finishes
        ForgetOutstanding(worst);
        _update.PrefetchDisplaced++;
        _update.Cancelled++;
        return true;
    }

    private void ForgetOutstanding(ulong key)
    {
        _outstanding.Remove(key);
        _outstandingPriority.Remove(key);
        _prefetchLane.Remove(key);
        _requestedAt.Remove(key);
        _issuedFrame.Remove(key);
    }

    private void CancelStale()
    {
        _scratchKeys.Clear();
        foreach (var (k, lastWanted) in _outstanding)
            if (Frame - lastWanted > _settings.CancelAfterFrames && !_pinned.Contains(k))
                _scratchKeys.Add(k);
        foreach (ulong k in _scratchKeys)
        {
            ForgetOutstanding(k);
            if (_loader.Cancel(PageKey.FromTrustedValue(k))) _update.Cancelled++;
        }
    }

    /// <summary>True if a loaded page should take a slot even at the cost of a less important resident page.</summary>
    private bool IsAdmitted(PageKey key, WantedSet wanted) =>
        _pinned.Contains(key.Value) || (wanted.Contains(key) && !_overCapacity.Contains(key.Value));

    /// <summary>
    /// Retries pages that loaded earlier but found no slot. Drops those nobody wants any more and those that fell
    /// below the capacity cut (they are requested again if they climb back above it).
    /// </summary>
    private void PlaceReadyPages(WantedSet wanted)
    {
        int write = 0;
        for (int i = 0; i < _ready.Count; i++)
        {
            var page = _ready[i];
            if (!IsAdmitted(page.Key, wanted) || Pool.IsResident(page.Key))
            {
                _readyKeys.Remove(page.Key.Value);
                _requestedAt.Remove(page.Key.Value);
                page.Release();
                continue;
            }
            if (_update.Uploads.Count >= _settings.UploadBudgetPerFrame || !TryPlace(page, wanted, admitted: true))
                _ready[write++] = page;
            else
                _readyKeys.Remove(page.Key.Value);
        }
        _ready.RemoveRange(write, _ready.Count - write);
    }

    private void DrainLoads(WantedSet wanted)
    {
        // Take at most the upload budget left this frame, and never more than would let the held-back pages
        // exceed one frame's budget, so decoded pages waiting for a slot stay bounded in RAM while new, urgent
        // pages still get through.
        int budget = _settings.UploadBudgetPerFrame;
        int room = Math.Min(budget - _update.Uploads.Count, budget - _ready.Count);
        _drained.Clear();
        _loader.Drain(_drained, Math.Max(0, room));
        foreach (var page in _drained)
        {
            _outstanding.Remove(page.Key.Value);
            _outstandingPriority.Remove(page.Key.Value);
            _prefetchLane.Remove(page.Key.Value);
            _issuedFrame.Remove(page.Key.Value, out long issued);
            switch (page.Status)
            {
                case PageLoadStatus.Deferred:
                    // Not an error and not missing: keep the parent showing and wait for the ready event. The latency
                    // estimate is for loads, so the wait for a bake does not feed it.
                    _requestedAt.Remove(page.Key.Value);
                    _update.DeferredLoads++;
                    if (!ReadySince(page.Key, issued)) _deferred[page.Key.Value] = Frame;
                    page.Release();
                    break;
                case PageLoadStatus.Missing:
                    _requestedAt.Remove(page.Key.Value);
                    MarkMissing(page.Key);
                    _update.Missing++;
                    page.Release();
                    break;
                case PageLoadStatus.Failed:
                    _requestedAt.Remove(page.Key.Value);
                    MarkMissing(page.Key);
                    _update.Failed++;
                    _settings.Log?.Invoke($"page {page.Key} failed to load and will not be retried this session: {page.Error}");
                    page.Release();
                    break;
                default:
                    if (Pool.IsResident(page.Key)) { _requestedAt.Remove(page.Key.Value); page.Release(); break; }
                    bool admitted = IsAdmitted(page.Key, wanted);
                    if (TryPlace(page, wanted, admitted)) break;
                    if (admitted)
                    {
                        _ready.Add(page);
                        _readyKeys.Add(page.Key.Value);
                    }
                    else
                    {
                        _requestedAt.Remove(page.Key.Value);
                        page.Release();
                    }
                    break;
            }
        }
    }

    /// <summary>
    /// Finds a slot for a loaded page: a free slot, else a page unused for the hysteresis window, else (for an
    /// admitted page) a page not wanted this frame, else (admitted) the least important resident page below the
    /// capacity cut.
    /// </summary>
    private bool TryPlace(LoadedPage page, WantedSet wanted, bool admitted)
    {
        bool pinned = _pinned.Contains(page.Key.Value);
        int slot = Pool.Allocate(page.Key, Frame, pinned, out var evicted, underPressure: admitted);
        if (slot < 0 && admitted && !pinned && TryDisplace(page.Key, wanted, out var displaced))
        {
            slot = Pool.Allocate(page.Key, Frame, pinned: false, out _);
            evicted = displaced;
        }
        if (slot < 0)
        {
            _update.Deferred++;
            return false;
        }
        if (evicted is { } e) _update.Evictions.Add(new PageEviction(slot, e));
        if (pinned) _pinnedPending.Remove(page.Key.Value);
        _update.Uploads.Add(new PageUpload(slot, page));
        if (_requestedAt.Remove(page.Key.Value, out double requested))
        {
            double sample = Math.Max(0, _wallClock() - requested);
            LatencyEstimateSeconds += 0.1 * (sample - LatencyEstimateSeconds);
            LatencySamples++;
        }
        return true;
    }

    /// <summary>
    /// Frees the slot of the least important resident page below this frame's capacity cut, if it is worth less
    /// than <paramref name="incoming"/>. Walks the ranked list from the bottom, so each frame's displacements cost
    /// O(pages displaced).
    /// </summary>
    private bool TryDisplace(PageKey incoming, WantedSet wanted, out PageKey displaced)
    {
        displaced = default;
        if (!wanted.TryGetPriority(incoming, out var incomingPriority)) return false;
        for (; _displaceCursor >= _admittedCount; _displaceCursor--)
        {
            var r = _ranked[_displaceCursor];
            if (r.State != RankedState.Resident || !Pool.CanEvict(r.Key, Frame)) continue;
            if (PagePriority.CompareImportance(incomingPriority, r.Priority) > 0) return false;
            Pool.Free(r.Key);
            _displaceCursor--;
            displaced = r.Key;
            return true;
        }
        return false;
    }

    private void MarkMissing(PageKey key)
    {
        _missing.Add(key.Value);
        _pinnedPending.Remove(key.Value);
    }

    /// <summary>Forgets the negative cache (e.g. after new packs were installed).</summary>
    public void ClearMissing() => _missing.Clear();

    public void Dispose()
    {
        foreach (var p in _ready) p.Release();
        _ready.Clear();
        _readyKeys.Clear();
        foreach (ulong k in _outstanding.Keys) _loader.Cancel(PageKey.FromTrustedValue(k));
        _outstanding.Clear();
        _outstandingPriority.Clear();
        _prefetchLane.Clear();
        _requestedAt.Clear();
        _issuedFrame.Clear();
        _deferred.Clear();
        if (_ownsLoader) _loader.Dispose();
    }
}
