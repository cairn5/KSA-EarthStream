using EarthStream.Core;
using EarthStream.Core.Residency;

namespace EarthStream.Streaming;

/// <summary>What the clip stack is centred on this frame, and what the gate for the extra face slots needs.</summary>
/// <param name="Face">Face of the main camera's nadir (the primary face).</param>
/// <param name="U">Nadir u on that face.</param>
/// <param name="V">Nadir v on that face.</param>
/// <param name="CameraDirection">Unit CCF direction of the camera (for the horizon test); zero = no horizon gate.</param>
/// <param name="HorizonAngle">Largest angle from the camera's nadir at which ground can be seen, rad.</param>
public readonly record struct ClipFrame(int Face, double U, double V, Vec3d CameraDirection = default, double HorizonAngle = Math.PI);

/// <summary>
/// The indirection tables the shader reads (research 01 §2.3 "a toroidal clip-stack", research 07 §5: hybrid
/// multi-face).
/// </summary>
/// <remarks>
/// <para><b>Slot tables</b> (layers 0..41): one 64 × 64 window per level L5..L18 for each of 3 face slots, layer
/// (level - 5) × 3 + slot, window origin in parameter slot <c>SlotClipOrigins + layer</c>. The slots are
/// face-agnostic and sticky: they hold the nadir's face (the primary) and the faces across its nearer u edge and
/// nearer v edge, which covers any cube corner. A face keeps its slot while it stays one of the three. Windows on
/// the primary face are centred on the nadir; on the other two they hug the shared edge (the nadir clamped onto
/// that face). L5 and L6 slot tables stay invalid: those levels use the whole-face tables.</para>
/// <para><b>Whole-face tables</b> (layers 42..53): L5 and L6 for all six faces, layer 42 + (level - 5) × 6 + face,
/// stored like a 64 × 64 window at origin 0. Far views therefore get coarse imagery on every face.</para>
/// <para><b>Gate.</b> The primary slot's tables are kept current down to the finest level wanted on its face. A secondary slot's table at level L
/// is updated (and valid) only when its window can be seen from the camera (its bounding cap meets the horizon
/// cap) and the frame's wanted set has a page on that face at level L or finer; otherwise it is invalid and costs
/// nothing. Away from edges, the secondary slots therefore cost nothing at all.</para>
/// <para>Pure: it owns the CPU copy of every table and one <see cref="PageTableUpdater"/> each, and reports which
/// tables changed so the GPU side copies only those.</para>
/// </remarks>
public sealed class ClipStack
{
    public const int TableSize = 64;
    public const int MinLevel = 5;
    public const int MaxLevel = 18;
    public const int LevelCount = MaxLevel - MinLevel + 1; // 14
    public const int FaceSlots = 3;
    /// <summary>Slot (windowed) tables, each with an origin in the parameter block.</summary>
    public const int SlotTableCount = LevelCount * FaceSlots; // 42
    /// <summary>Levels that have one whole-face table per face (and no slot tables).</summary>
    public const int WholeFaceMaxLevel = 6;
    public const int WholeFaceLevels = WholeFaceMaxLevel - MinLevel + 1; // 2
    public const int WholeFaceTableBase = SlotTableCount; // 42
    public const int WholeFaceTableCount = WholeFaceLevels * CubeMap.FaceCount; // 12
    /// <summary>Every table, one image layer each.</summary>
    public const int TableCount = SlotTableCount + WholeFaceTableCount; // 54
    public const int EntriesPerTable = TableSize * TableSize;
    public const int BytesPerTable = EntriesPerTable * sizeof(uint);

    private readonly uint[][] _tables = new uint[TableCount][];
    private readonly PageTableUpdater[] _updaters = new PageTableUpdater[TableCount];
    private readonly PageTableWindow[] _windows = new PageTableWindow[TableCount];
    private readonly bool[] _valid = new bool[TableCount];
    private readonly bool[] _dirty = new bool[TableCount];
    private readonly int[] _slotFace = [-1, -1, -1];
    private readonly int[] _wantedFinest = new int[CubeMap.FaceCount];

    public ClipStack()
    {
        for (int t = 0; t < TableCount; t++)
        {
            _tables[t] = new uint[EntriesPerTable];
            _updaters[t] = new PageTableUpdater();
            _dirty[t] = true; // the GPU image starts undefined: every layer is uploaded once, zeros included
        }
        Array.Fill(_wantedFinest, int.MaxValue); // no wanted-set information yet: do not gate on it
    }

    /// <summary>Table index (and indirection image layer) of a level and face slot.</summary>
    public static int TableIndex(int level, int faceSlot) => (level - MinLevel) * FaceSlots + faceSlot;

    /// <summary>Table index of the whole-face table of <paramref name="face"/> at <paramref name="level"/> (L5 or L6).</summary>
    public static int WholeFaceTableIndex(int level, int face) => WholeFaceTableBase + (level - MinLevel) * CubeMap.FaceCount + face;

    /// <summary>The primary face (the nadir's at the last update), or -1 before the first one.</summary>
    public int Face { get; private set; } = -1;

    /// <summary>The frame the stack was last centred on.</summary>
    public ClipFrame LastFrame { get; private set; }

    /// <summary>Face held by a slot, or -1.</summary>
    public int SlotFace(int slot) => _slotFace[slot];

    /// <summary>The slot holding <paramref name="face"/>, or -1.</summary>
    public int SlotOf(int face)
    {
        for (int s = 0; s < FaceSlots; s++) if (_slotFace[s] == face) return s;
        return -1;
    }

    public ReadOnlySpan<uint> Table(int table) => _tables[table];
    public PageTableWindow Window(int table) => _windows[table];
    public bool IsValid(int table) => _valid[table];
    public bool IsDirty(int table) => _dirty[table];
    public void ClearDirty(int table) => _dirty[table] = false;

    /// <summary>Entries rewritten by the last update, for the stats line.</summary>
    public int LastEntriesWritten { get; private set; }

    /// <summary>Slot tables of secondary faces that the gate kept valid at the last update.</summary>
    public int LastSecondaryValid { get; private set; }

    /// <summary>Faces that entered a slot since the stack was created (each costs one full rebuild of its tables).</summary>
    public int SlotChanges { get; private set; }

    /// <summary>
    /// How many face slots may hold tables (config <c>faceSlots</c>): 1 keeps only the nadir face (the pre-M5b
    /// behaviour, the other faces fall back to the whole-face L5/L6 tables), 3 (the default) adds both edge neighbours.
    /// </summary>
    public int ActiveSlots
    {
        get => _activeSlots;
        set => _activeSlots = Math.Clamp(value, 1, FaceSlots);
    }

    private int _activeSlots = FaceSlots;

    /// <summary>
    /// Sets, per face, the finest level the frame's wanted set asks for (-1 = nothing on that face). The gate keeps a
    /// secondary slot's table at level L only if its face wants L or finer. Until this is called every level passes.
    /// </summary>
    public void SetWantedFinest(ReadOnlySpan<int> finestByFace)
    {
        for (int f = 0; f < CubeMap.FaceCount; f++) _wantedFinest[f] = f < finestByFace.Length ? finestByFace[f] : -1;
    }

    /// <summary>Centres on (face, u, v) with no horizon gate (tests, and callers without a camera).</summary>
    public void Update(PagePool pool, int face, double u, double v, long frame, int fadeFrames) =>
        Update(pool, new ClipFrame(face, u, v), frame, fadeFrames);

    /// <summary>
    /// Assigns the face slots, re-centres the windows and brings the valid tables up to date with the pool. Tables
    /// whose contents changed are marked dirty until the GPU side calls <see cref="ClearDirty"/>.
    /// </summary>
    public void Update(PagePool pool, in ClipFrame at, long frame, int fadeFrames)
    {
        int written = 0, secondaryValid = 0;
        Face = at.Face;
        LastFrame = at;
        AssignSlots(at.Face, at.U, at.V);

        // Whole-face L5/L6: always current, every face.
        for (int level = MinLevel; level <= WholeFaceMaxLevel; level++)
        {
            for (int f = 0; f < CubeMap.FaceCount; f++)
            {
                int t = WholeFaceTableIndex(level, f);
                written += Refresh(t, pool, PageTableWindow.FullFace(f, level) with { Width = TableSize, Height = TableSize }, frame, fadeFrames);
            }
        }

        for (int slot = 0; slot < FaceSlots; slot++)
        {
            int face = _slotFace[slot];
            for (int level = MinLevel; level <= WholeFaceMaxLevel; level++)
                _valid[TableIndex(level, slot)] = false;
            if (face < 0)
            {
                for (int level = WholeFaceMaxLevel + 1; level <= MaxLevel; level++)
                    _valid[TableIndex(level, slot)] = false;
                continue;
            }

            bool primary = face == at.Face;
            double cu = at.U, cv = at.V;
            if (!primary) EdgeCentre(at.Face, at.U, at.V, face, out cu, out cv);
            for (int level = WholeFaceMaxLevel + 1; level <= MaxLevel; level++)
            {
                int t = TableIndex(level, slot);
                PageTableWindow window = PageTableWindow.CenteredOn(face, level, cu, cv, TableSize);
                // Finer than anything wanted on the face: the shader steps down to the next valid level by itself. From high
                // up the fine windows jump by more than their size every frame, so each would be a full rebuild for nothing.
                if (level > _wantedFinest[face] || (!primary && (!SlotAllowed(face, at) || !SecondaryWanted(face, level, window, at))))
                {
                    _valid[t] = false;
                    continue;
                }
                written += Refresh(t, pool, window, frame, fadeFrames);
                if (!primary) secondaryValid++;
            }
        }
        LastEntriesWritten = written;
        LastSecondaryValid = secondaryValid;
    }

    private int Refresh(int t, PagePool pool, PageTableWindow window, long frame, int fadeFrames)
    {
        int n = _updaters[t].Update(pool, window, _tables[t], frame, fadeFrames);
        _windows[t] = window;
        _valid[t] = true;
        _dirty[t] |= n > 0;
        return n;
    }

    /// <summary>
    /// <see cref="ActiveSlots"/>: with 2, only the neighbour across the nearer edge; with 1, none.
    /// </summary>
    private bool SlotAllowed(int face, in ClipFrame at)
    {
        if (_activeSlots >= FaceSlots) return true;
        if (_activeSlots <= 1) return false;
        double du = Math.Min(at.U, 1 - at.U), dv = Math.Min(at.V, 1 - at.V);
        CubeMap.Edge nearer = du <= dv
            ? (at.U < 0.5 ? CubeMap.Edge.U0 : CubeMap.Edge.U1)
            : (at.V < 0.5 ? CubeMap.Edge.V0 : CubeMap.Edge.V1);
        return face == CubeMap.EdgeNeighbour(at.Face, nearer);
    }

    /// <summary>The gate for a secondary slot's table (see the type's remarks).</summary>
    private bool SecondaryWanted(int face, int level, PageTableWindow window, in ClipFrame at)
    {
        if (_wantedFinest[face] < level) return false;
        if (at.CameraDirection.LengthSquared == 0) return true;
        int n = 1 << level;
        double u0 = Math.Clamp((double)window.OriginX / n, 0, 1), u1 = Math.Clamp((double)(window.OriginX + window.Width) / n, 0, 1);
        double v0 = Math.Clamp((double)window.OriginY / n, 0, 1), v1 = Math.Clamp((double)(window.OriginY + window.Height) / n, 0, 1);
        Vec3d centre = CubeMap.FaceUvToDirection(face, 0.5 * (u0 + u1), 0.5 * (v0 + v1));
        double cap = Math.Max(
            Math.Max(Vec3d.AngleBetween(centre, CubeMap.FaceUvToDirection(face, u0, v0)), Vec3d.AngleBetween(centre, CubeMap.FaceUvToDirection(face, u1, v0))),
            Math.Max(Vec3d.AngleBetween(centre, CubeMap.FaceUvToDirection(face, u0, v1)), Vec3d.AngleBetween(centre, CubeMap.FaceUvToDirection(face, u1, v1))));
        return Vec3d.AngleBetween(at.CameraDirection, centre) - cap <= at.HorizonAngle;
    }

    /// <summary>
    /// Keeps a face in its slot while it stays wanted; gives the primary face and its two nearest edge neighbours a
    /// slot each. A face entering a slot rebuilds its tables (the updater sees the window's face change).
    /// </summary>
    private void AssignSlots(int face, double u, double v)
    {
        int nu = CubeMap.EdgeNeighbour(face, u < 0.5 ? CubeMap.Edge.U0 : CubeMap.Edge.U1);
        int nv = CubeMap.EdgeNeighbour(face, v < 0.5 ? CubeMap.Edge.V0 : CubeMap.Edge.V1);
        Span<int> wantedFaces = [face, nu, nv];
        for (int s = 0; s < FaceSlots; s++)
            if (_slotFace[s] >= 0 && !wantedFaces.Contains(_slotFace[s])) _slotFace[s] = -1;
        foreach (int f in wantedFaces)
        {
            if (SlotOf(f) >= 0) continue;
            int free = Array.IndexOf(_slotFace, -1);
            _slotFace[free] = f;
            SlotChanges++;
        }
    }

    /// <summary>
    /// Where a window on a neighbouring face is centred: the nadir clamped onto the shared edge (or corner), carried
    /// a hair across it and expressed in the neighbour's uv.
    /// </summary>
    internal static void EdgeCentre(int face, double u, double v, int neighbour, out double nu, out double nv)
    {
        double cu = Math.Clamp(u, 0, 1), cv = Math.Clamp(v, 0, 1);
        if (neighbour == CubeMap.EdgeNeighbour(face, CubeMap.Edge.U0)) cu = -1e-9;
        else if (neighbour == CubeMap.EdgeNeighbour(face, CubeMap.Edge.U1)) cu = 1 + 1e-9;
        else if (neighbour == CubeMap.EdgeNeighbour(face, CubeMap.Edge.V0)) cv = -1e-9;
        else if (neighbour == CubeMap.EdgeNeighbour(face, CubeMap.Edge.V1)) cv = 1 + 1e-9;
        Vec3d point = CubeMap.FaceUvToCubePoint(face, cu, cv);
        if (!CubeMap.DirectionToUvOnFace(point, neighbour, out nu, out nv))
        {
            // Not adjacent (the opposite face): centre it; the gate keeps its windows invalid anyway.
            nu = nv = 0.5;
        }
        nu = Math.Clamp(nu, 0, 1 - 1e-12);
        nv = Math.Clamp(nv, 0, 1 - 1e-12);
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
    /// The entry the shader would read for the page containing (u, v) of the primary face at <paramref name="level"/>,
    /// or null if no valid table covers it. Used by tests and the debug window.
    /// </summary>
    public PageTableEntry? Lookup(int level, double u, double v) => Face < 0 ? null : Lookup(Face, level, u, v);

    /// <summary>
    /// The entry the shader draws at (u, v) of the primary face when it wants <paramref name="level"/>: the finest valid
    /// table at or above it that covers the point (EsSampleVirtualTexture's walk), or null when none does.
    /// </summary>
    public PageTableEntry? LookupDrawn(int level, double u, double v)
    {
        for (int l = Math.Min(level, MaxLevel); l >= MinLevel; l--)
            if (Lookup(l, u, v) is { } entry) return entry;
        return null;
    }

    /// <summary>
    /// The entry the shader would read for (face, level, u, v): the whole-face table at L5/L6, else the slot table of
    /// that face, or null when no valid table covers the page.
    /// </summary>
    public PageTableEntry? Lookup(int face, int level, double u, double v)
    {
        if (level < MinLevel || level > MaxLevel || (uint)face >= CubeMap.FaceCount) return null;
        if (u < 0 || v < 0 || u >= 1 || v >= 1) return null;
        int t;
        if (level <= WholeFaceMaxLevel)
            t = WholeFaceTableIndex(level, face);
        else
        {
            int slot = SlotOf(face);
            if (slot < 0) return null;
            t = TableIndex(level, slot);
        }
        if (!_valid[t]) return null;
        int n = 1 << level;
        int x = (int)Math.Floor(u * n), y = (int)Math.Floor(v * n);
        PageTableWindow w = _windows[t];
        if (w.Face != face || !w.Contains(x, y)) return null;
        return new PageTableEntry(_tables[t][w.StorageIndex(x, y)]);
    }
}
