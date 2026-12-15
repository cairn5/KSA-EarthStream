using System.Buffers;

namespace EarthStream.Core.Streaming;

public enum RequestResult
{
    /// <summary>Newly queued.</summary>
    Queued,
    /// <summary>Already queued, loading or loaded; its priority was updated.</summary>
    AlreadyPending,
    /// <summary>The queue is full of more urgent work; ask again next frame.</summary>
    Rejected,
}

/// <summary>
/// IO worker pool: a bounded, cancellable priority queue of page loads, served by background threads that read
/// and decode pages from an <see cref="IPageSource"/> and hand the results to the main thread through
/// <see cref="Drain"/>.
/// <para>
/// Lifecycle of a request: Queued → InFlight (a worker is loading it) → Completed (waiting for Drain) → gone.
/// Cancelling a queued request removes it; cancelling one in flight or completed marks it so its result is
/// discarded and its buffer recycled. Requesting a cancelled key again revives it.
/// </para>
/// <para>
/// Every public member is thread-safe. One coarse lock guards all state: operations are O(log n) on a queue of a
/// few hundred entries, so contention is negligible next to the IO itself.
/// </para>
/// </summary>
public sealed class PageLoader : IDisposable
{
    private enum TicketState { Queued, InFlight, Completed }

    private sealed class Ticket(PageKey key, PagePriority priority, long sequence)
    {
        public readonly PageKey Key = key;
        public PagePriority Priority = priority;
        public long Sequence = sequence; // FIFO tie-break, and keeps SortedSet entries distinct
        public TicketState State = TicketState.Queued;
        public bool Cancelled;
        public LoadedPage? Result;
    }

    private sealed class TicketOrder : IComparer<Ticket>
    {
        public static readonly TicketOrder Instance = new();
        public int Compare(Ticket? a, Ticket? b)
        {
            if (ReferenceEquals(a, b)) return 0;
            int c = a!.Priority.CompareTo(b!.Priority);
            return c != 0 ? c : a.Sequence.CompareTo(b.Sequence);
        }
    }

    private readonly IPageSource _source;
    private readonly object _gate = new();
    private readonly SortedSet<Ticket> _queue = new(TicketOrder.Instance);
    private readonly Dictionary<ulong, Ticket> _tickets = new();
    private readonly List<Ticket> _completed = new();
    private readonly Thread[] _workers;
    private long _sequence;
    private bool _stopping;
    private int _inFlight;

    /// <summary>Most requests that may wait in the queue (in-flight and completed ones do not count).</summary>
    public int Capacity { get; }

    /// <summary>
    /// The priority of the request an IO worker is loading right now, on that worker's thread (default elsewhere). Lets
    /// an on-demand source tell a camera page (due now) from a predictor page (due later) without widening
    /// <see cref="IPageSource.Load"/>.
    /// </summary>
    public static PagePriority CurrentLoadPriority => _currentPriority;
    [ThreadStatic] private static PagePriority _currentPriority;

    // Statistics, for the debug overlay and tests.
    public long LoadsCompleted { get; private set; }
    public long LoadsDiscarded { get; private set; }
    public long RequestsDropped { get; private set; }

    /// <param name="source">Where pages come from; must be thread-safe.</param>
    /// <param name="workerCount">IO threads. 2-4 is plenty: each load is one positional read plus an inflate.</param>
    /// <param name="capacity">Queue bound. When full, a more urgent request displaces the least urgent one.</param>
    public PageLoader(IPageSource source, int workerCount = 2, int capacity = 1024)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(workerCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _source = source;
        Capacity = capacity;
        _workers = new Thread[workerCount];
        for (int i = 0; i < workerCount; i++)
        {
            // Below-normal background threads: streaming must never compete with the render or physics threads,
            // and must never keep the process alive.
            _workers[i] = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = $"EarthStream IO {i}",
            };
            _workers[i].Start();
        }
    }

    public int QueuedCount { get { lock (_gate) return _queue.Count; } }
    public int InFlightCount { get { lock (_gate) return _inFlight; } }
    public int CompletedCount { get { lock (_gate) return _completed.Count; } }

    /// <summary>Asks for a page, or updates the priority of a page already asked for.</summary>
    public RequestResult Request(PageKey key, PagePriority priority)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            if (_tickets.TryGetValue(key.Value, out var t))
            {
                t.Cancelled = false;
                if (t.State == TicketState.Queued)
                {
                    if (t.Priority != priority)
                    {
                        _queue.Remove(t);
                        t.Priority = priority;
                        _queue.Add(t);
                    }
                }
                else
                {
                    t.Priority = priority; // only affects the order of Drain
                }
                return RequestResult.AlreadyPending;
            }

            if (_queue.Count >= Capacity)
            {
                var worst = _queue.Max!;
                if (priority.CompareTo(worst.Priority) >= 0) return RequestResult.Rejected;
                _queue.Remove(worst);
                _tickets.Remove(worst.Key.Value);
                RequestsDropped++;
            }

            t = new Ticket(key, priority, _sequence++);
            _tickets.Add(key.Value, t);
            _queue.Add(t);
            Monitor.Pulse(_gate);
            return RequestResult.Queued;
        }
    }

    /// <summary>Cancels a request in any state. Returns false if the key was not pending.</summary>
    public bool Cancel(PageKey key)
    {
        lock (_gate) return CancelLocked(key.Value);
    }

    /// <summary>Cancels every pending request whose key matches. Returns how many were cancelled.</summary>
    public int CancelWhere(Func<PageKey, bool> predicate)
    {
        lock (_gate)
        {
            var doomed = _tickets.Values.Where(t => !t.Cancelled && predicate(t.Key)).Select(t => t.Key.Value).ToList();
            foreach (ulong k in doomed) CancelLocked(k);
            return doomed.Count;
        }
    }

    private bool CancelLocked(ulong key)
    {
        if (!_tickets.TryGetValue(key, out var t) || t.Cancelled) return false;
        switch (t.State)
        {
            case TicketState.Queued:
                _queue.Remove(t);
                _tickets.Remove(key);
                break;
            case TicketState.InFlight:
                t.Cancelled = true; // the worker discards the result when it finishes
                break;
            case TicketState.Completed:
                _completed.Remove(t);
                _tickets.Remove(key);
                t.Result?.Release();
                LoadsDiscarded++;
                break;
        }
        return true;
    }

    /// <summary>True if the key is queued, loading, or loaded and waiting for <see cref="Drain"/>.</summary>
    public bool IsPending(PageKey key)
    {
        lock (_gate) return _tickets.TryGetValue(key.Value, out var t) && !t.Cancelled;
    }

    /// <summary>
    /// Main thread: moves finished loads to <paramref name="output"/>, most urgent first. At most
    /// <paramref name="maxLoaded"/> successfully loaded pages are taken (the per-frame upload budget); Missing,
    /// Failed and Deferred results carry no pixels and are always taken. The caller owns the returned pages.
    /// </summary>
    public int Drain(List<LoadedPage> output, int maxLoaded)
    {
        lock (_gate)
        {
            if (_completed.Count == 0) return 0;
            _completed.Sort(TicketOrder.Instance);
            int taken = 0, loaded = 0, write = 0;
            for (int i = 0; i < _completed.Count; i++)
            {
                var t = _completed[i];
                var r = t.Result!;
                if (r.Status == PageLoadStatus.Loaded && loaded >= maxLoaded)
                {
                    _completed[write++] = t; // keep for a later frame
                    continue;
                }
                if (r.Status == PageLoadStatus.Loaded) loaded++;
                r.Priority = t.Priority;
                output.Add(r);
                _tickets.Remove(t.Key.Value);
                taken++;
            }
            _completed.RemoveRange(write, _completed.Count - write);
            return taken;
        }
    }

    private void WorkerLoop()
    {
        while (true)
        {
            Ticket t;
            lock (_gate)
            {
                while (!_stopping && _queue.Count == 0) Monitor.Wait(_gate);
                if (_stopping) return;
                t = _queue.Min!;
                _queue.Remove(t);
                t.State = TicketState.InFlight;
                _inFlight++;
                _currentPriority = t.Priority;
            }

            byte[] rented = ArrayPool<byte>.Shared.Rent(PageLayout.PageBytes);
            PageLoadStatus status;
            string? error = null;
            try
            {
                status = _source.Load(t.Key, rented.AsSpan(0, PageLayout.PageBytes));
            }
            catch (Exception ex)
            {
                // Fail soft: a corrupt page becomes a Failed result, never a dead worker.
                status = PageLoadStatus.Failed;
                error = $"{ex.GetType().Name}: {ex.Message}";
            }
            _currentPriority = default;

            byte[]? buffer = rented;
            if (status != PageLoadStatus.Loaded)
            {
                ArrayPool<byte>.Shared.Return(rented);
                buffer = null;
            }

            lock (_gate)
            {
                _inFlight--;
                if (t.Cancelled || _stopping)
                {
                    if (buffer != null) ArrayPool<byte>.Shared.Return(buffer);
                    if (_tickets.TryGetValue(t.Key.Value, out var current) && ReferenceEquals(current, t))
                        _tickets.Remove(t.Key.Value);
                    LoadsDiscarded++;
                    continue;
                }
                t.State = TicketState.Completed;
                t.Result = new LoadedPage(t.Key, status, t.Priority, buffer, error);
                _completed.Add(t);
                LoadsCompleted++;
            }
        }
    }

    /// <summary>Stops the workers (waiting for in-flight loads) and recycles any undrained buffers.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_stopping) return;
            _stopping = true;
            Monitor.PulseAll(_gate);
        }
        foreach (var w in _workers) w.Join(TimeSpan.FromSeconds(5));
        lock (_gate)
        {
            foreach (var t in _completed) t.Result?.Release();
            _completed.Clear();
            _queue.Clear();
            _tickets.Clear();
        }
    }
}
