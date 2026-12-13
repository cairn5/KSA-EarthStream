using EarthStream.Core.Streaming;

using System.Diagnostics;

namespace EarthStream.Core.Residency;

/// <summary>Which part of a prediction asked for a page.</summary>
public enum PrefetchKind : byte
{
    /// <summary>Along the predicted ground track.</summary>
    Track,
    /// <summary>The landing disc around the predicted impact.</summary>
    Landing,
}

/// <summary>One external request plus the part of the plan it came from.</summary>
public readonly record struct PrefetchRequest(ExternalRequest Request, PrefetchKind Kind);

/// <summary>
/// One page of a prefetch set.
/// </summary>
/// <param name="NeedTime">Absolute simulation time (s) by which the page should be resident.</param>
/// <param name="Proximity">1 where the page holds a request's centre, falling to 0 at the footprint edge. Ancestors
/// get the largest proximity of the pages they serve.</param>
public readonly record struct PrefetchEntry(PageKey Key, double NeedTime, byte Level, float Proximity, PrefetchKind Kind);

/// <summary>
/// A prediction turned into pages: immutable, built on the predictor's worker thread, read on the main thread every
/// frame by <see cref="PrefetchMerger"/> (research 07 §3). Entries are sorted by need time, then level (coarse first).
/// </summary>
/// <remarks>
/// The metadata properties are for telemetry and the window only; nothing in residency reads them.
/// </remarks>
public sealed class PrefetchSet
{
    private readonly PrefetchEntry[] _entries;

    private PrefetchSet(PrefetchEntry[] entries) => _entries = entries;

    /// <summary>The pages, by need time then level.</summary>
    public ReadOnlySpan<PrefetchEntry> Entries => _entries;

    public int Count => _entries.Length;

    /// <summary>Absolute simulation time the requests' "seconds until needed" count from.</summary>
    public double ReferenceTime { get; init; }

    /// <summary>The prediction's sequence number (one per worker run).</summary>
    public long Sequence { get; init; }

    /// <summary>Unit CCF direction of the predicted impact, or null if the path does not land.</summary>
    public Vec3d? ImpactDirection { get; init; }

    /// <summary>Absolute simulation time of the predicted impact (NaN if none).</summary>
    public double ImpactTime { get; init; } = double.NaN;

    public double EllipseSemiMajor { get; init; }
    public double EllipseSemiMinor { get; init; }
    public bool LowConfidence { get; init; }

    /// <summary>The prediction's outcome as text (Impact, Timeout, ...), for the window and telemetry.</summary>
    public string Outcome { get; init; } = "";

    /// <summary>Pages the requests expanded to before the cap.</summary>
    public int PlannedPages { get; init; }

    /// <summary>Requests that were rejected as malformed (non-finite input).</summary>
    public int RejectedRequests { get; init; }

    /// <summary>Wall time the expansion took on the worker.</summary>
    public double BuildMilliseconds { get; init; }

    /// <summary>A set with no pages (a prediction that asks for nothing, or a stand-in in tests).</summary>
    public static PrefetchSet Empty(double referenceTime, long sequence = 0) => new([]) { ReferenceTime = referenceTime, Sequence = sequence };

    /// <summary>
    /// Expands <paramref name="requests"/> into pages with the camera selector's own request maths
    /// (<see cref="PageSelector.ExpandExternalRequest"/>): the main page at the coarsest level that meets the texel
    /// size, the footprint flood around it, and every ancestor that has data, all with the request's absolute need
    /// time. A page asked for more than once keeps its earliest need time and its largest proximity.
    /// <para>
    /// Capped at <paramref name="maxPages"/>: coarse levels first, then by need time, so every area keeps its
    /// fallbacks and the cut set stays closed under ancestors (an ancestor is coarser and never needed later than
    /// its descendants). Pure and thread-safe: the selector's scratch is per thread and <see cref="IPageSource"/> is
    /// safe to query from several threads.
    /// </para>
    /// </summary>
    /// <param name="referenceTime">Absolute time the requests' SecondsUntilNeeded count from.</param>
    /// <param name="settings">Planet radius, finest level and footprint bound (the camera's selection settings).</param>
    /// <param name="catalog">Data availability; null = assume every page exists.</param>
    public static PrefetchSet Build(IReadOnlyList<PrefetchRequest> requests, double referenceTime, SelectionSettings settings,
        IPageSource? catalog, int maxPages, CancellationToken cancellation = default,
        long sequence = 0)
    {
        long start = Stopwatch.GetTimestamp();
        var best = new Dictionary<ulong, PrefetchEntry>();
        var pages = new List<(PageKey Key, float Proximity)>();
        int rejected = 0;
        for (int i = 0; i < requests.Count; i++)
        {
            if ((i & 15) == 0) cancellation.ThrowIfCancellationRequested();
            var (request, kind) = requests[i];
            pages.Clear();
            if (!PageSelector.ExpandExternalRequest(request, settings, catalog, pages, out _))
            {
                rejected++;
                continue;
            }
            double need = referenceTime + Math.Max(0, request.SecondsUntilNeeded);
            foreach (var (key, proximity) in pages)
            {
                for (int level = key.Level; level >= 0; level--)
                {
                    var k = key.AncestorAt(level);
                    if (catalog != null && !catalog.HasPage(k)) continue;
                    Merge(best, new PrefetchEntry(k, need, (byte)level, proximity, kind));
                }
            }
        }

        var all = best.Values.ToArray();
        int planned = all.Length;
        if (maxPages >= 0 && all.Length > maxPages)
        {
            Array.Sort(all, static (a, b) =>
            {
                int c = a.Level.CompareTo(b.Level);
                if (c != 0) return c;
                c = a.NeedTime.CompareTo(b.NeedTime);
                return c != 0 ? c : a.Key.Value.CompareTo(b.Key.Value);
            });
            Array.Resize(ref all, maxPages);
        }
        Array.Sort(all, static (a, b) =>
        {
            int c = a.NeedTime.CompareTo(b.NeedTime);
            if (c != 0) return c;
            c = a.Level.CompareTo(b.Level);
            return c != 0 ? c : a.Key.Value.CompareTo(b.Key.Value);
        });
        return new PrefetchSet(all)
        {
            ReferenceTime = referenceTime,
            Sequence = sequence,
            PlannedPages = planned,
            RejectedRequests = rejected,
            BuildMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds,
        };
    }

    /// <summary>A copy with the telemetry fields set (the entries are shared: they are immutable).</summary>
    public PrefetchSet WithTelemetry(Vec3d? impactDirection, double impactTime, double semiMajor, double semiMinor,
        bool lowConfidence, string outcome) => new(_entries)
    {
        ReferenceTime = ReferenceTime,
        Sequence = Sequence,
        PlannedPages = PlannedPages,
        RejectedRequests = RejectedRequests,
        BuildMilliseconds = BuildMilliseconds,
        ImpactDirection = impactDirection,
        ImpactTime = impactTime,
        EllipseSemiMajor = semiMajor,
        EllipseSemiMinor = semiMinor,
        LowConfidence = lowConfidence,
        Outcome = outcome,
    };

    private static void Merge(Dictionary<ulong, PrefetchEntry> best, PrefetchEntry e)
    {
        if (!best.TryGetValue(e.Key.Value, out var old))
        {
            best.Add(e.Key.Value, e);
            return;
        }
        // Earliest need wins (with its kind); proximity is the best of either.
        var keep = e.NeedTime < old.NeedTime ? e : old;
        best[e.Key.Value] = keep with { Proximity = Math.Max(e.Proximity, old.Proximity) };
    }

    /// <summary>True if the set holds <paramref name="key"/> (linear; for tests and telemetry, not per frame).</summary>
    public bool Contains(PageKey key)
    {
        foreach (var e in _entries) if (e.Key == key) return true;
        return false;
    }
}
