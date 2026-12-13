using EarthStream.Core;
using EarthStream.Core.Residency;

namespace EarthStream.Streaming;

/// <summary>
/// The indirection tables the shader reads: one 64 × 64 window of page-table entries per level L5..L18 and face
/// slot, centred on the main camera's nadir (research 01 §2.3, "a toroidal clip-stack").
/// </summary>
/// <remarks>
/// Pure: it owns the CPU copy of every table and one <see cref="PageTableUpdater"/> each, and reports which tables
/// changed so the GPU side copies only those. Table t lives in layer t of the R32_UINT indirection image, and its
/// window origin travels in parameter slot <c>SlotClipOrigins + t</c>. v1 fills face slot 0 only (the nadir's
/// face); slots 1 and 2 are reserved for cube corners and stay invalid.
/// </remarks>
public sealed class ClipStack
{
    public const int TableSize = 64;
    public const int MinLevel = 5;
    public const int MaxLevel = 18;
    public const int LevelCount = MaxLevel - MinLevel + 1; // 14
    public const int FaceSlots = 3;
    public const int TableCount = LevelCount * FaceSlots; // 42, one image layer each
    public const int EntriesPerTable = TableSize * TableSize;
    public const int BytesPerTable = EntriesPerTable * sizeof(uint);

    private readonly uint[][] _tables = new uint[TableCount][];
    private readonly PageTableUpdater[] _updaters = new PageTableUpdater[TableCount];
    private readonly PageTableWindow[] _windows = new PageTableWindow[TableCount];
    private readonly bool[] _valid = new bool[TableCount];
    private readonly bool[] _dirty = new bool[TableCount];

    public ClipStack()
    {
        for (int t = 0; t < TableCount; t++)
        {
            _tables[t] = new uint[EntriesPerTable];
            _updaters[t] = new PageTableUpdater();
            _dirty[t] = true; // the GPU image starts undefined: every layer is uploaded once, zeros included
        }
    }

    /// <summary>Table index (and indirection image layer) of a level and face slot.</summary>
    public static int TableIndex(int level, int faceSlot) => (level - MinLevel) * FaceSlots + faceSlot;

    /// <summary>The face the windows are on (the nadir's face at the last update), or -1 before the first one.</summary>
    public int Face { get; private set; } = -1;

    public ReadOnlySpan<uint> Table(int table) => _tables[table];
    public PageTableWindow Window(int table) => _windows[table];
    public bool IsValid(int table) => _valid[table];
    public bool IsDirty(int table) => _dirty[table];
    public void ClearDirty(int table) => _dirty[table] = false;

    /// <summary>Entries rewritten by the last <see cref="Update"/>, for the stats line.</summary>
    public int LastEntriesWritten { get; private set; }

    /// <summary>
    /// Re-centres the windows on (face, u, v) and brings every table up to date with the pool. Tables whose
    /// contents changed are marked dirty until the GPU side calls <see cref="ClearDirty"/>.
    /// </summary>
    public void Update(PagePool pool, int face, double u, double v, long frame, int fadeFrames)
    {
        int written = 0;
        Face = face;
        for (int level = MinLevel; level <= MaxLevel; level++)
        {
            int t = TableIndex(level, 0);
            PageTableWindow window = PageTableWindow.CenteredOn(face, level, u, v, TableSize);
            int n = _updaters[t].Update(pool, window, _tables[t], frame, fadeFrames);
            written += n;
            _windows[t] = window;
            _valid[t] = true;
            _dirty[t] |= n > 0;
        }
        LastEntriesWritten = written;
    }

    /// <summary>Forces a full rebuild and upload of every table (after the GPU image was recreated).</summary>
    public void InvalidateAll()
    {
        for (int t = 0; t < TableCount; t++)
        {
            _updaters[t].Invalidate();
            _dirty[t] = true;
        }
    }

    /// <summary>
    /// The entry the shader would read for the page containing (u, v) at <paramref name="level"/> on the stack's
    /// face, or null if that page is outside the window. Used by tests and the debug window.
    /// </summary>
    public PageTableEntry? Lookup(int level, double u, double v)
    {
        if (level < MinLevel || level > MaxLevel || Face < 0) return null;
        int t = TableIndex(level, 0);
        if (!_valid[t]) return null;
        int n = 1 << level;
        if (u < 0 || v < 0 || u >= 1 || v >= 1) return null;
        int x = (int)Math.Floor(u * n), y = (int)Math.Floor(v * n);
        PageTableWindow w = _windows[t];
        if (!w.Contains(x, y)) return null;
        return new PageTableEntry(_tables[t][w.StorageIndex(x, y)]);
    }
}
