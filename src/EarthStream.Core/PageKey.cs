namespace EarthStream.Core;

/// <summary>
/// Address of one page: (face, level, x, y), packed into the uint64 used by packs and the runtime
/// (format.md §2): <c>face &lt;&lt; 61 | L &lt;&lt; 56 | y &lt;&lt; 28 | x</c>.
/// <para>
/// Packing in this order makes numeric order equal to (face, level, y, x) order, so a pack index sorted by
/// key is also sorted row-major within a level.
/// </para>
/// </summary>
public readonly struct PageKey : IEquatable<PageKey>, IComparable<PageKey>
{
    private const int FaceShift = 61;
    private const int LevelShift = 56;
    private const int YShift = 28;
    private const ulong CoordMask = (1UL << 28) - 1;
    private const ulong LevelMask = 0x1F;

    /// <summary>The packed uint64 key.</summary>
    public readonly ulong Value;

    public PageKey(int face, int level, int x, int y)
    {
        if ((uint)face >= CubeMap.FaceCount) throw new ArgumentOutOfRangeException(nameof(face), face, "face must be 0..5");
        if ((uint)level > PageLayout.MaxLevel) throw new ArgumentOutOfRangeException(nameof(level), level, "level must be 0..27");
        int n = 1 << level;
        if ((uint)x >= (uint)n) throw new ArgumentOutOfRangeException(nameof(x), x, $"x must be < 2^{level}");
        if ((uint)y >= (uint)n) throw new ArgumentOutOfRangeException(nameof(y), y, $"y must be < 2^{level}");
        // Fields are validated non-negative above, so the uint casts cannot sign-extend.
        Value = (ulong)(uint)face << FaceShift | (ulong)(uint)level << LevelShift | (ulong)(uint)y << YShift | (uint)x;
    }

    private PageKey(ulong value) => Value = value;

    /// <summary>Unpacks and validates a packed key (throws on a key no writer could have produced).</summary>
    public static PageKey FromValue(ulong value)
    {
        var k = new PageKey(value);
        // Re-run the constructor's checks on the decoded fields.
        _ = new PageKey(k.Face, k.Level, k.X, k.Y);
        return k;
    }

    /// <summary>Wraps a value that came from a valid key (e.g. a dictionary of keys) without re-validating it.</summary>
    internal static PageKey FromTrustedValue(ulong value) => new(value);

    /// <summary>True when the packed value decodes to a valid key.</summary>
    public static bool IsValid(ulong value)
    {
        var k = new PageKey(value);
        if (k.Face >= CubeMap.FaceCount || k.Level > PageLayout.MaxLevel) return false;
        int n = 1 << k.Level;
        return k.X < n && k.Y < n;
    }

    public int Face => (int)(Value >> FaceShift);
    public int Level => (int)((Value >> LevelShift) & LevelMask);
    public int Y => (int)((Value >> YShift) & CoordMask);
    public int X => (int)(Value & CoordMask);

    /// <summary>Pages per face edge at this key's level.</summary>
    public int PagesPerEdge => 1 << Level;

    public PageKey Parent => Level == 0
        ? throw new InvalidOperationException("Level-0 pages have no parent")
        : new PageKey(Face, Level - 1, X >> 1, Y >> 1);

    /// <summary>The ancestor (or self) at a coarser or equal level.</summary>
    public PageKey AncestorAt(int level)
    {
        if (level < 0 || level > Level) throw new ArgumentOutOfRangeException(nameof(level));
        int shift = Level - level;
        return new PageKey(Face, level, X >> shift, Y >> shift);
    }

    /// <summary>Child i in 0..3: bit 0 picks +x, bit 1 picks +y.</summary>
    public PageKey Child(int i) => new(Face, Level + 1, X * 2 + (i & 1), Y * 2 + (i >> 1 & 1));

    /// <summary>True if this page is <paramref name="other"/> or one of its ancestors.</summary>
    public bool IsAncestorOrSelfOf(PageKey other) =>
        other.Face == Face && other.Level >= Level && other.AncestorAt(Level).Value == Value;

    /// <summary>The page at <paramref name="level"/> that contains the face position (u, v); u, v are clamped into the face.</summary>
    public static PageKey FromFaceUv(int face, double u, double v, int level)
    {
        int n = 1 << level;
        int x = (int)Math.Clamp(Math.Floor(u * n), 0, n - 1);
        int y = (int)Math.Clamp(Math.Floor(v * n), 0, n - 1);
        return new PageKey(face, level, x, y);
    }

    /// <summary>The page at <paramref name="level"/> that contains a direction.</summary>
    public static PageKey FromDirection(Vec3d dir, int level)
    {
        int face = CubeMap.DirectionToFaceUv(dir, out double u, out double v);
        return FromFaceUv(face, u, v, level);
    }

    public bool Equals(PageKey other) => Value == other.Value;
    public override bool Equals(object? obj) => obj is PageKey k && Equals(k);
    public override int GetHashCode() => Value.GetHashCode();
    public int CompareTo(PageKey other) => Value.CompareTo(other.Value);
    public static bool operator ==(PageKey a, PageKey b) => a.Value == b.Value;
    public static bool operator !=(PageKey a, PageKey b) => a.Value != b.Value;

    public override string ToString() => $"f{Face}/L{Level}/{X},{Y}";
}
