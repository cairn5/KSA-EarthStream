namespace EarthStream.Core.Streaming;

/// <summary>
/// How urgently a page is wanted. Ordering (smaller = sooner):
/// <list type="number">
/// <item>Due time, bucketed to <see cref="DueQuantumSeconds"/> so that pages needed at about the same time are
/// ordered by the next keys rather than by noise in the predictor's timing.</item>
/// <item>Level, coarse first: a coarse page fills a hole for a large area, and finer pages are useless without
/// their ancestors as fallback anyway.</item>
/// <item>Screen error, largest first.</item>
/// </list>
/// Pinned pages use <see cref="double.NegativeInfinity"/> as due time and so precede everything.
/// </summary>
public readonly record struct PagePriority(double DueSeconds, int Level, float ScreenError) : IComparable<PagePriority>
{
    public const double DueQuantumSeconds = 0.5;

    /// <summary>Pinned coarse pages: always first.</summary>
    public static PagePriority Pinned(int level) => new(double.NegativeInfinity, level, float.MaxValue);

    /// <summary>A page the camera needs now.</summary>
    public static PagePriority Now(int level, float screenError) => new(0, level, screenError);

    /// <summary>
    /// The due-time bucket. Clamped explicitly rather than relying on how a double-to-long cast saturates:
    /// NaN and negatives count as "now"; huge values share the last finite bucket; +inf is "never".
    /// </summary>
    private long DueBucket
    {
        get
        {
            if (double.IsNegativeInfinity(DueSeconds)) return long.MinValue;
            if (double.IsPositiveInfinity(DueSeconds)) return long.MaxValue;
            if (double.IsNaN(DueSeconds) || DueSeconds <= 0) return 0;
            double bucket = Math.Floor(DueSeconds / DueQuantumSeconds);
            return bucket >= MaxFiniteBucket ? MaxFiniteBucket : (long)bucket;
        }
    }

    // Far beyond any real due time, and exactly representable as a double.
    private const long MaxFiniteBucket = 1L << 52;

    public int CompareTo(PagePriority other)
    {
        int c = DueBucket.CompareTo(other.DueBucket);
        if (c != 0) return c;
        c = Level.CompareTo(other.Level);
        if (c != 0) return c;
        return other.ScreenError.CompareTo(ScreenError);
    }

    /// <summary>
    /// How much a page is worth keeping when the pool cannot hold every wanted page (negative = <paramref name="a"/>
    /// is worth more). Unlike the load order above, this ranks by screen error before level: under pressure the
    /// pages to give up are the ones whose texels are smallest on screen, which is the same cut the selector's
    /// budget makes. Screen error does not grow from a page to its children, so the kept set stays closed under
    /// ancestors (ties go to the coarser page).
    /// </summary>
    public static int CompareImportance(PagePriority a, PagePriority b)
    {
        int c = a.DueBucket.CompareTo(b.DueBucket);
        if (c != 0) return c;
        c = b.ScreenError.CompareTo(a.ScreenError);
        if (c != 0) return c;
        return a.Level.CompareTo(b.Level);
    }

    /// <summary>The more urgent of two priorities.</summary>
    public static PagePriority Min(PagePriority a, PagePriority b) => a.CompareTo(b) <= 0 ? a : b;

    public static bool operator <(PagePriority a, PagePriority b) => a.CompareTo(b) < 0;
    public static bool operator >(PagePriority a, PagePriority b) => a.CompareTo(b) > 0;
    public static bool operator <=(PagePriority a, PagePriority b) => a.CompareTo(b) <= 0;
    public static bool operator >=(PagePriority a, PagePriority b) => a.CompareTo(b) >= 0;
}
