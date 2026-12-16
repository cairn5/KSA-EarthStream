using System.Collections.Concurrent;

namespace EarthStream.Bake.Schedule;

/// <summary>
/// The few lowest-priority threads that all bake work runs on (decode, resample, encode), shared by every
/// <see cref="BakeScheduler"/> of the process. The game waits on the main thread, every frame, for job threads that run
/// below normal priority; bakes on the shared .NET pool (normal priority, one thread per core) kept those off the CPU for
/// hundreds of milliseconds (15 Dec, scenario hitch-sweep). A slower bake is fine, a stalled frame is not.
/// <para>
/// For this to hold, bake code must <b>not</b> use <c>ConfigureAwait(false)</c>: that sends the rest of the method to the
/// shared pool. Only <see cref="Net.RangeFetcher"/> does, whose continuations are network and cache-file reads.
/// </para>
/// </summary>
public sealed class BakeThreads : TaskScheduler
{
    private readonly ConcurrentQueue<(FrontLane? Front, Task Task)> _queue = new(), _front = new();
    private readonly SemaphoreSlim _waiting = new(0);
    [ThreadStatic] private static BakeThreads? _current;

    private static readonly Lazy<BakeThreads> SharedThreads = new(() => new BakeThreads(Math.Clamp(Environment.ProcessorCount / 4, 1, 4)));

    /// <summary>A quarter of the logical processors, at most four threads.</summary>
    public static BakeThreads Shared => SharedThreads.Value;

    public BakeThreads(int count, ThreadPriority priority = ThreadPriority.Lowest)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        MaximumConcurrencyLevel = count;
        Front = new FrontLane(this);
        for (int i = 0; i < count; i++)
            new Thread(Loop) { IsBackground = true, Priority = priority, Name = $"EarthStream bake cpu {i}" }.Start();
    }

    public override int MaximumConcurrencyLevel { get; }

    /// <summary>
    /// The same threads, ahead of everything queued on them: for short work whose result pops into view (buildings read
    /// back from the cache used to wait behind dozens of photo pages).
    /// </summary>
    public FrontLane Front { get; }

    /// <summary>Runs <paramref name="work"/>, and everything it awaits without ConfigureAwait(false), on these threads.</summary>
    public Task Run(Func<Task> work) => Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.None, this).Unwrap();

    public Task<T> Run<T>(Func<T> work) => Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.None, this);

    private void Loop()
    {
        _current = this;
        while (true)
        {
            _waiting.Wait();
            if (!_front.TryDequeue(out var next) && !_queue.TryDequeue(out next)) continue;
            if (next.Front != null) next.Front.Execute(next.Task);
            else TryExecuteTask(next.Task);
        }
    }

    protected override void QueueTask(Task task)
    {
        _queue.Enqueue((null, task));
        _waiting.Release();
    }

    protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => ReferenceEquals(_current, this) && TryExecuteTask(task);

    protected override IEnumerable<Task> GetScheduledTasks() => _queue.Select(q => q.Task).ToArray();

    public sealed class FrontLane : TaskScheduler
    {
        private readonly BakeThreads _threads;

        internal FrontLane(BakeThreads threads) => _threads = threads;

        public override int MaximumConcurrencyLevel => _threads.MaximumConcurrencyLevel;

        /// <summary>As <see cref="BakeThreads.Run(Func{Task})"/>; what it awaits comes back to this lane too.</summary>
        public Task Run(Func<Task> work) => Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.None, this).Unwrap();

        internal void Execute(Task task) => TryExecuteTask(task);

        protected override void QueueTask(Task task)
        {
            _threads._front.Enqueue((this, task));
            _threads._waiting.Release();
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => ReferenceEquals(_current, _threads) && TryExecuteTask(task);

        protected override IEnumerable<Task> GetScheduledTasks() => _threads._front.Select(q => q.Task).ToArray();
    }
}
