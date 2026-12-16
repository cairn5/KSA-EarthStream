using System.Buffers;

namespace EarthStream.Core.Residency;

/// <summary>
/// One 32-bit indirection (page-table) entry, as stored in the R32_UINT indirection texture.
/// <code>
///  bit 31     : valid. 0 = no resident ancestor at all: the shader keeps the stock colour.
///  bits 26-30 : reserved, always 0.
///  bits 18-25 : fade, 0..255. How far this page has faded in since its upload (255 = fully in). The shader
///               mixes it with the next coarser sample so new detail does not pop.
///  bits 13-17 : Lr, the level of the resident page that serves this entry (0..27).
///  bits  0-12 : slot, the pool array layer holding that page (0..8191).
/// </code>
/// The entry belongs to a page P = (face, T, x, y) at the table's level T. The resident page is P's ancestor
/// at level Lr ≤ T, i.e. (face, Lr, x &gt;&gt; d, y &gt;&gt; d) with d = T − Lr, so no offset needs storing: the
/// shader derives it from the entry's own coordinates.
/// <code>
///  scale  = 2^-d
///  offset = (x &amp; (2^d − 1), y &amp; (2^d − 1)) · scale
///  local_resident = offset + local_P · scale          // local_P = position inside P, in [0, 1)
///  image_uv       = (8 + local_resident · 240) / 256  // skip the gutter (PageLayout.PayloadToImage)
/// </code>
/// Every value there is a power of two or a small integer times one, so it is exact in fp32, which is what lets
/// the shader compute local_P with its anchored hi/lo arithmetic and lose no precision at L18.
/// </summary>
public readonly record struct PageTableEntry(uint Raw)
{
    public const int SlotBits = 13;
    public const int MaxSlots = 1 << SlotBits;
    public const int LevelShift = 13;
    public const int FadeShift = 18;
    public const uint ValidBit = 1u << 31;
    private const uint SlotMask = MaxSlots - 1;

    public static PageTableEntry Invalid => default;

    public static PageTableEntry Create(int slot, int level, int fade)
    {
        if ((uint)slot >= MaxSlots) throw new ArgumentOutOfRangeException(nameof(slot));
        if ((uint)level > PageLayout.MaxLevel) throw new ArgumentOutOfRangeException(nameof(level));
        uint f = (uint)Math.Clamp(fade, 0, 255);
        return new PageTableEntry(ValidBit | f << FadeShift | (uint)level << LevelShift | (uint)slot);
    }

    public bool IsValid => (Raw & ValidBit) != 0;
    public int Slot => (int)(Raw & SlotMask);
    public int Level => (int)(Raw >> LevelShift & 0x1F);
    public int Fade => (int)(Raw >> FadeShift & 0xFF);

    /// <summary>The resident page serving <paramref name="tablePage"/>.</summary>
    public PageKey ResidentPage(PageKey tablePage) => tablePage.AncestorAt(Level);

    /// <summary>
    /// The map from position inside <paramref name="tablePage"/> to position inside the resident page:
    /// residentLocal = offset + tableLocal · scale (see the type's remarks).
    /// </summary>
    public (double Scale, double OffsetU, double OffsetV) Transform(PageKey tablePage)
    {
        int d = tablePage.Level - Level;
        if (d < 0) throw new InvalidOperationException("entry level is finer than the table page");
        double scale = 1.0 / (1 << d);
        int mask = (1 << d) - 1;
        return (scale, (tablePage.X & mask) * scale, (tablePage.Y & mask) * scale);
    }

    public override string ToString() => IsValid ? $"slot {Slot} L{Level} fade {Fade}" : "invalid";
}

/// <summary>
/// The pages one indirection table covers: a Width × Height window of pages at level <see cref="Level"/> on one
/// face, starting at (<see cref="OriginX"/>, <see cref="OriginY"/>).
/// <para>
/// Storage is toroidal: page (x, y) lives at ((y mod Height) · Width + (x mod Width)). When the window slides
/// with the camera, the pages that stay keep their texels, so only the newly exposed rows and columns need
/// writing (a clip-stack). With a window as large as the face (<see cref="FullFace"/>), it is a plain table.
/// The shader computes the same index from the page coordinates and must also check that the page is inside
/// the window (origin and size are passed in the per-viewport parameters).
/// </para>
/// </summary>
public readonly record struct PageTableWindow(int Face, int Level, int OriginX, int OriginY, int Width, int Height)
{
    public int EntryCount => Width * Height;

    /// <summary>A table covering a whole face at <paramref name="level"/> (2^L × 2^L entries; sensible up to ~L7).</summary>
    public static PageTableWindow FullFace(int face, int level) => new(face, level, 0, 0, 1 << level, 1 << level);

    /// <summary>
    /// A size × size window at <paramref name="level"/> centred on the page containing (u, v), shifted to stay
    /// inside the face. If the face has fewer pages than <paramref name="size"/>, the window is the whole face.
    /// </summary>
    public static PageTableWindow CenteredOn(int face, int level, double u, double v, int size)
    {
        int n = 1 << level;
        if (n <= size) return FullFace(face, level) with { Width = size, Height = size };
        var centre = PageKey.FromFaceUv(face, u, v, level);
        int ox = Math.Clamp(centre.X - size / 2, 0, n - size);
        int oy = Math.Clamp(centre.Y - size / 2, 0, n - size);
        return new PageTableWindow(face, level, ox, oy, size, size);
    }

    public bool Contains(int x, int y) => x >= OriginX && x < OriginX + Width && y >= OriginY && y < OriginY + Height;

    /// <summary>Index into the table's storage for page (x, y) (toroidal addressing).</summary>
    public int StorageIndex(int x, int y)
    {
        int sx = x % Width; if (sx < 0) sx += Width;
        int sy = y % Height; if (sy < 0) sy += Height;
        return sy * Width + sx;
    }
}

/// <summary>Fills indirection tables from the current residency.</summary>
public static class PageTableBuilder
{
    /// <summary>
    /// Writes, for every page of the window that lies on the face, the entry of its finest resident ancestor
    /// (or self); entries outside the face are <see cref="PageTableEntry.Invalid"/>.
    /// <para>
    /// Works coarse to fine over the window's footprint at each level, so each entry costs one residency lookup
    /// plus a copy from its parent: about 4/3 · Width · Height lookups in total, with no per-entry walk.
    /// Measured (Release, 4096 resident pages) at about 0.19 ms per 64 × 64 window at L5..L18, so 2.6 ms for a
    /// 14-level clip stack. Per frame, use <see cref="PageTableUpdater"/> instead: it rewrites only what changed
    /// (about 0.8 ms for the same stack while streaming, nothing once settled) and keeps fades moving.
    /// </para>
    /// </summary>
    /// <param name="frame">Current frame, for the fade.</param>
    /// <param name="fadeFrames">Frames a new page takes to fade in; 0 = no fade (always 255).</param>
    public static void Build(IResidencyView residency, PageTableWindow window, Span<uint> dest, long frame = 0, int fadeFrames = 0) =>
        Build(residency, window, dest, frame, fadeFrames, fading: null);

    /// <param name="fading">If given, receives the key of every resident page written with a fade below 255.</param>
    internal static void Build(IResidencyView residency, PageTableWindow window, Span<uint> dest, long frame, int fadeFrames,
        HashSet<ulong>? fading)
    {
        if (dest.Length < window.EntryCount) throw new ArgumentException("destination smaller than the window", nameof(dest));
        dest[..window.EntryCount].Clear();
        if (ClipToFace(window, window.OriginX, window.OriginY, window.OriginX + window.Width - 1, window.OriginY + window.Height - 1,
                out int x0, out int y0, out int x1, out int y1))
            FillRect(residency, window, x0, y0, x1, y1, dest, frame, fadeFrames, fading);
    }

    /// <summary>Intersects a page rectangle at the window's level with the face. False if nothing is left.</summary>
    internal static bool ClipToFace(PageTableWindow window, int x0, int y0, int x1, int y1, out int cx0, out int cy0, out int cx1, out int cy1)
    {
        int n = 1 << window.Level;
        cx0 = Math.Max(0, x0); cy0 = Math.Max(0, y0);
        cx1 = Math.Min(n - 1, x1); cy1 = Math.Min(n - 1, y1);
        return cx0 <= cx1 && cy0 <= cy1;
    }

    /// <summary>
    /// Writes the entries of pages [x0, x1] × [y0, y1] (on the face, inside the window) coarse to fine: each level
    /// covers the rectangle's footprint and every entry is either its own resident page or a copy of its parent's.
    /// </summary>
    internal static void FillRect(IResidencyView residency, PageTableWindow window, int x0, int y0, int x1, int y1,
        Span<uint> dest, long frame, int fadeFrames, HashSet<ulong>? fading)
    {
        int t = window.Level;
        uint[]? parent = null;
        int parentX0 = 0, parentY0 = 0, parentWidth = 0;
        for (int level = 0; level <= t; level++)
        {
            int shift = t - level;
            int lx0 = x0 >> shift, ly0 = y0 >> shift, lx1 = x1 >> shift, ly1 = y1 >> shift;
            int width = lx1 - lx0 + 1, height = ly1 - ly0 + 1;
            uint[] current = ArrayPool<uint>.Shared.Rent(width * height);
            for (int y = ly0; y <= ly1; y++)
            for (int x = lx0; x <= lx1; x++)
            {
                uint entry;
                var key = new PageKey(window.Face, level, x, y);
                if (residency.TryGetResident(key, out int slot, out long uploadFrame))
                {
                    int fade = FadeFor(frame, uploadFrame, fadeFrames);
                    if (fade < 255) fading?.Add(key.Value);
                    entry = PageTableEntry.Create(slot, level, fade).Raw;
                }
                else if (parent != null)
                    entry = parent[((y >> 1) - parentY0) * parentWidth + ((x >> 1) - parentX0)];
                else
                    entry = 0;
                current[(y - ly0) * width + (x - lx0)] = entry;
            }
            if (parent != null) ArrayPool<uint>.Shared.Return(parent);
            parent = current;
            parentX0 = lx0; parentY0 = ly0; parentWidth = width;
        }

        for (int y = y0; y <= y1; y++)
        for (int x = x0; x <= x1; x++)
            dest[window.StorageIndex(x, y)] = parent![(y - y0) * parentWidth + (x - x0)];
        ArrayPool<uint>.Shared.Return(parent!);
    }

    /// <summary>The entry for one page, by walking up its ancestors. For CPU queries and as a test oracle.</summary>
    public static PageTableEntry Resolve(IResidencyView residency, PageKey page, long frame = 0, int fadeFrames = 0)
    {
        for (int level = page.Level; level >= 0; level--)
        {
            if (residency.TryGetResident(page.AncestorAt(level), out int slot, out long uploadFrame))
                return PageTableEntry.Create(slot, level, FadeFor(frame, uploadFrame, fadeFrames));
        }
        return PageTableEntry.Invalid;
    }

    /// <summary>0 at the upload frame rising linearly to 255 after <paramref name="fadeFrames"/> frames.</summary>
    public static int FadeFor(long frame, long uploadFrame, int fadeFrames)
    {
        if (fadeFrames <= 0) return 255;
        long age = Math.Max(0, frame - uploadFrame);
        return (int)Math.Min(255, age * 255 / fadeFrames);
    }
}

/// <summary>
/// Keeps one indirection table in step with a <see cref="PagePool"/>, rewriting only the entries that can have
/// changed since the last call. One updater per table (per clip level and face slot); main-thread only.
/// <para>
/// An entry can change for three reasons, and each maps to a rectangle of the window:
/// <list type="number">
/// <item>A page at level L ≤ T was uploaded or evicted (from <see cref="PagePool.TryGetChangesSince"/>): the
/// 2^(T−L)-wide square of its descendants.</item>
/// <item>A page is still fading in: its fade value grows every frame although residency did not change, so its
/// square is rewritten until it reaches 255. (Without this, a table built on the upload frame would keep the
/// page at fade 0, invisible, if streaming then went quiet.)</item>
/// <item>The window slid: the newly exposed rows and columns (toroidal storage keeps the rest in place).</item>
/// </list>
/// If those rectangles add up to more than half the window, or the change log no longer reaches back, or the
/// window changed shape, it rebuilds the whole table instead.
/// </para>
/// </summary>
public sealed class PageTableUpdater
{
    private PageTableWindow _window;
    private PagePool? _pool;
    private bool _built;
    private long _generation;
    private int _fadeFrames;
    private long _frame = -1;
    private HashSet<ulong> _fading = new();
    private HashSet<ulong> _nextFading = new();
    private readonly List<PageKey> _changes = new();
    private readonly List<(int X0, int Y0, int X1, int Y1, bool Exposed)> _rects = new();

    /// <summary>The window as of the last <see cref="Update"/>.</summary>
    public PageTableWindow Window => _window;

    /// <summary>Pages that were still fading in at the last update (their entries are rewritten next time).</summary>
    public int FadingCount => _fading.Count;

    /// <summary>Whether the last <see cref="Update"/> rebuilt the whole table.</summary>
    public bool LastUpdateWasFull { get; private set; }

    /// <summary>Forces the next <see cref="Update"/> to rebuild everything (e.g. after the GPU table was recreated).</summary>
    public void Invalidate() => _built = false;

    /// <summary>
    /// Brings <paramref name="dest"/> (the table's storage, <see cref="PageTableWindow.EntryCount"/> entries) up to
    /// date for <paramref name="window"/> at <paramref name="frame"/>. Pass the same buffer every time.
    /// </summary>
    /// <returns>Entries written (rectangles may overlap, so this can count one twice); 0 means the table is
    /// unchanged and its GPU copy need not be updated.</returns>
    public int Update(PagePool pool, PageTableWindow window, Span<uint> dest, long frame, int fadeFrames)
    {
        if (dest.Length < window.EntryCount) throw new ArgumentException("destination smaller than the window", nameof(dest));
        _changes.Clear();
        _rects.Clear();
        bool full = !_built || !ReferenceEquals(pool, _pool)
            || window.Face != _window.Face || window.Level != _window.Level
            || window.Width != _window.Width || window.Height != _window.Height
            || fadeFrames != _fadeFrames
            || !pool.TryGetChangesSince(_generation, _changes);

        int step = fadeFrames >= 32 ? 4 : 1;
        bool stepNow = frame / step != _frame / step;
        long area = 0;
        if (!full)
        {
            area += AddExposed(window, _window);
            foreach (var key in _changes) area += AddDescendantRect(window, key);
            // A long fade moves in steps of a few frames: with hundreds of pages fading, rewriting all of them every frame
            // would cost the main thread more than anyone could see.
            if (stepNow)
                foreach (ulong k in _fading) area += AddDescendantRect(window, PageKey.FromTrustedValue(k));
            full = area * 2 > window.EntryCount;
        }

        _nextFading.Clear();
        int written;
        if (full)
        {
            PageTableBuilder.Build(pool, window, dest, frame, fadeFrames, _nextFading);
            written = window.EntryCount;
        }
        else
        {
            foreach (var (x0, y0, x1, y1, exposed) in _rects)
            {
                // Exposed cells may hold pages that left the window, and some may now be off the face: clear first.
                if (exposed)
                    for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                        dest[window.StorageIndex(x, y)] = 0;
                if (PageTableBuilder.ClipToFace(window, x0, y0, x1, y1, out int cx0, out int cy0, out int cx1, out int cy1))
                    PageTableBuilder.FillRect(pool, window, cx0, cy0, cx1, cy1, dest, frame, fadeFrames, _nextFading);
            }
            written = (int)area;
        }

        if (!full && !stepNow) _nextFading.UnionWith(_fading); // not rewritten this time: still to come
        (_fading, _nextFading) = (_nextFading, _fading);
        _frame = frame;
        _window = window;
        _pool = pool;
        _generation = pool.Generation;
        _fadeFrames = fadeFrames;
        _built = true;
        LastUpdateWasFull = full;
        return written;
    }

    /// <summary>Queues the window's pages that descend from <paramref name="key"/>; returns their count.</summary>
    private long AddDescendantRect(PageTableWindow window, PageKey key)
    {
        if (key.Face != window.Face || key.Level > window.Level) return 0;
        int d = window.Level - key.Level;
        int x0 = Math.Max(key.X << d, window.OriginX), x1 = Math.Min(((key.X + 1) << d) - 1, window.OriginX + window.Width - 1);
        int y0 = Math.Max(key.Y << d, window.OriginY), y1 = Math.Min(((key.Y + 1) << d) - 1, window.OriginY + window.Height - 1);
        if (x0 > x1 || y0 > y1) return 0;
        _rects.Add((x0, y0, x1, y1, false));
        return (long)(x1 - x0 + 1) * (y1 - y0 + 1);
    }

    /// <summary>Queues the pages of <paramref name="now"/> that were not in <paramref name="before"/>; returns their count.</summary>
    private long AddExposed(PageTableWindow now, PageTableWindow before)
    {
        int wx0 = now.OriginX, wx1 = now.OriginX + now.Width - 1, wy0 = now.OriginY, wy1 = now.OriginY + now.Height - 1;
        int px0 = before.OriginX, px1 = before.OriginX + before.Width - 1, py0 = before.OriginY, py1 = before.OriginY + before.Height - 1;
        long area = 0;
        int oy0 = Math.Max(wy0, py0), oy1 = Math.Min(wy1, py1);
        if (oy0 > oy1 || Math.Max(wx0, px0) > Math.Min(wx1, px1))
            return AddRect(wx0, wy0, wx1, wy1); // no overlap: everything is new
        if (wy0 < oy0) area += AddRect(wx0, wy0, wx1, oy0 - 1);   // rows above the overlap
        if (wy1 > oy1) area += AddRect(wx0, oy1 + 1, wx1, wy1);   // rows below
        if (wx0 < px0) area += AddRect(wx0, oy0, Math.Min(wx1, px0 - 1), oy1); // columns left, within the overlap rows
        if (wx1 > px1) area += AddRect(Math.Max(wx0, px1 + 1), oy0, wx1, oy1); // columns right
        return area;

        long AddRect(int x0, int y0, int x1, int y1)
        {
            _rects.Add((x0, y0, x1, y1, true));
            return (long)(x1 - x0 + 1) * (y1 - y0 + 1);
        }
    }
}
