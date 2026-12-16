using EarthStream.Core.Streaming;

namespace EarthStream.Core.Residency;

/// <summary>How prefetch pages compete with the camera's (research 07 §4).</summary>
public sealed record PrefetchSettings
{
    /// <summary>Pages due further out than this (wall seconds of slack) are not wanted yet, except coarse ones.</summary>
    public double LeadSeconds { get; init; } = 120;

    /// <summary>Levels at or below this are wanted whatever their slack: they are cheap and cover large areas.</summary>
    public int AlwaysWantedMaxLevel { get; init; } = 12;

    /// <summary>A page whose need time passed more than this many simulation seconds ago is dropped.</summary>
    public double StaleSeconds { get; init; } = 2;

    /// <summary>Pages that leave the plan stay wanted this many wall seconds (stops edge flicker between replans).</summary>
    public double KeepAliveSeconds { get; init; } = 3;

    /// <summary>Most of the streaming capacity the predictor's floor may take.</summary>
    public double Share { get; init; } = 0.35;

    /// <summary>Slots kept out of the camera budget for pages in transit and hysteresis (H).</summary>
    public int HysteresisSlots { get; init; } = 64;

    /// <summary>Fastest the predictor's floor may move, pages per wall second (keeps the camera threshold from pumping).</summary>
    public double FloorRampPagesPerSecond { get; init; } = 32;
}

/// <summary>What the frame knows about the prediction.</summary>
/// <param name="Set">The latest prefetch set, or null when no plan is live.</param>
/// <param name="NowSim">Absolute simulation time now (the same clock as the set's need times).</param>
/// <param name="SimSpeed">Simulation seconds per wall second (1 = real time).</param>
/// <param name="NowWall">Monotonic wall seconds (keep-alive and the floor ramp).</param>
public readonly record struct PrefetchInput(PrefetchSet? Set, double NowSim, double SimSpeed, double NowWall)
{
    public static PrefetchInput None(double nowWall) => new(null, 0, 1, nowWall);
}

/// <summary>
/// Merges a <see cref="PrefetchSet"/> into the frame's <see cref="WantedSet"/> beside the camera's pages, and keeps
/// the predictor's share of the pool (research 07 §4.1-4.3). Main-thread only.
/// <list type="bullet">
/// <item>Priority: due = (need - now) / simSpeed - latency in wall seconds, then level, then a screen-error proxy
/// just under the camera threshold scaled by proximity. Camera pages are due 0, so they win ties: earliest deadline
/// first between the lanes, with the camera ahead at equal deadlines.</item>
/// <item>Pages more than <see cref="PrefetchSettings.LeadSeconds"/> out are skipped unless coarse; pages whose need
/// time passed more than <see cref="PrefetchSettings.StaleSeconds"/> ago are dropped.</item>
/// <item>Keep-alive: a page that leaves the plan stays wanted for <see cref="PrefetchSettings.KeepAliveSeconds"/>.</item>
/// <item>Floor: F = min(share × capacity, pages due within the lead), moved at most
/// <see cref="PrefetchSettings.FloorRampPagesPerSecond"/>; 0 at once when no plan is live. The camera budget is
/// capacity - H - F.</item>
/// </list>
/// </summary>
public sealed class PrefetchMerger
{
    private readonly struct Alive(PrefetchEntry entry, double lastSeenWall)
    {
        public readonly PrefetchEntry Entry = entry;
        public readonly double LastSeenWall = lastSeenWall;
    }

    private readonly Dictionary<ulong, Alive> _alive = new();
    private readonly List<ulong> _expired = new();
    private double _floor;
    private double _lastWall = double.NaN;
    private PrefetchSet? _lastSet;

    public PrefetchSettings Settings { get; }

    public PrefetchMerger(PrefetchSettings? settings = null) => Settings = settings ?? new PrefetchSettings();

    /// <summary>The predictor's current slot floor F_t (whole pages).</summary>
    public int Floor => (int)Math.Round(_floor);

    /// <summary>Pages added to the wanted set by the last <see cref="AddTo"/> (plan plus keep-alive).</summary>
    public int LastAdded { get; private set; }

    /// <summary>Of those, pages that were only there through the keep-alive.</summary>
    public int LastKeptAlive { get; private set; }

    /// <summary>Pages of the set due within the lead at the last call (what the floor aims for).</summary>
    public int LastWithinLead { get; private set; }

    /// <summary>
    /// Adds the prefetch pages to <paramref name="wanted"/> (after the camera's, so a page both lanes want keeps the
    /// camera's priority) and advances the floor.
    /// </summary>
    /// <param name="latencySeconds">Current load-latency estimate (wall seconds from request to upload).</param>
    /// <param name="maxPixelsPerTexel">The camera's selection threshold; the screen-error proxy stays below it.</param>
    /// <param name="capacity">Streaming capacity C (pool minus pinned), for the floor's ceiling.</param>
    public void AddTo(WantedSet wanted, in PrefetchInput input, double latencySeconds, double maxPixelsPerTexel, int capacity)
    {
        double speed = double.IsFinite(input.SimSpeed) ? Math.Max(input.SimSpeed, 1e-3) : 1;
        double latency = double.IsFinite(latencySeconds) ? Math.Max(0, latencySeconds) : 0;
        int added = 0, keptAlive = 0, withinLead = 0;

        PrefetchSet? set = input.Set;
        if (set != null)
        {
            foreach (ref readonly var e in set.Entries)
            {
                _alive[e.Key.Value] = new Alive(e, input.NowWall);
                if (TryPriority(e, input.NowSim, speed, latency, maxPixelsPerTexel, out var p, out bool inLead))
                {
                    wanted.Add(e.Key, p);
                    added++;
                }
                if (inLead) withinLead++;
            }
        }

        // Keep-alive: pages seen in an earlier plan within the window and not in this one.
        _expired.Clear();
        foreach (var (k, a) in _alive)
        {
            if (input.NowWall - a.LastSeenWall > Settings.KeepAliveSeconds || !double.IsFinite(input.NowWall))
            {
                _expired.Add(k);
                continue;
            }
            if (a.LastSeenWall == input.NowWall && set != null) continue; // already added above
            if (TryPriority(a.Entry, input.NowSim, speed, latency, maxPixelsPerTexel, out var p, out _))
            {
                wanted.Add(a.Entry.Key, p);
                added++;
                keptAlive++;
            }
        }
        foreach (ulong k in _expired) _alive.Remove(k);

        LastAdded = added;
        LastKeptAlive = keptAlive;
        LastWithinLead = withinLead;
        _lastSet = set;
        AdvanceFloor(set == null ? 0 : withinLead, capacity, input.NowWall);
    }

    /// <summary>Forgets the keep-alive and the floor (vehicle switch, predictor off).</summary>
    public void Reset()
    {
        _alive.Clear();
        _floor = 0;
        _lastWall = double.NaN;
        _lastSet = null;
        LastAdded = LastKeptAlive = LastWithinLead = 0;
    }

    /// <summary>The camera's page budget given the streaming capacity: C - H - F (at least 1).</summary>
    public int CameraBudget(int capacity) => Math.Max(1, capacity - Settings.HysteresisSlots - Floor);

    /// <summary>
    /// The priority of a prefetch entry now, or false if it is not wanted (stale, or beyond the lead and fine).
    /// <paramref name="inLead"/> says whether it counts towards the floor.
    /// </summary>
    public bool TryPriority(in PrefetchEntry e, double nowSim, double simSpeed, double latency, double maxPixelsPerTexel,
        out PagePriority priority, out bool inLead)
    {
        priority = default;
        inLead = false;
        if (!double.IsFinite(e.NeedTime) || e.NeedTime < nowSim - Settings.StaleSeconds) return false;
        double slack = (e.NeedTime - nowSim) / simSpeed - latency;
        inLead = slack <= Settings.LeadSeconds;
        if (!inLead && e.Level > Settings.AlwaysWantedMaxLevel) return false;
        float proxy = (float)(maxPixelsPerTexel * Math.Clamp(e.Proximity, 0f, 1f) * 0.999);
        priority = new PagePriority(Math.Max(0, slack), e.Level, proxy);
        return true;
    }

    private void AdvanceFloor(int target, int capacity, double nowWall)
    {
        double ceiling = Math.Max(0, Math.Round(Settings.Share * Math.Max(0, capacity)));
        double goal = Math.Min(ceiling, target);
        if (_lastSet == null)
        {
            _floor = 0; // no plan: the camera gets everything back at once
        }
        else
        {
            double dt = double.IsFinite(_lastWall) && double.IsFinite(nowWall) ? Math.Max(0, nowWall - _lastWall) : 0;
            double step = Settings.FloorRampPagesPerSecond * dt;
            _floor = goal > _floor ? Math.Min(goal, _floor + step) : Math.Max(goal, _floor - step);
        }
        _lastWall = nowWall;
    }
}
