namespace EarthStream.Core.Residency;

/// <summary>Read access to "which pages are resident, and where", as the page-table builder needs it.</summary>
public interface IResidencyView
{
    /// <summary>True if the page is resident; gives its pool slot and the frame it was uploaded in.</summary>
    bool TryGetResident(PageKey key, out int slot, out long uploadFrame);
}

/// <summary>
/// The CPU bookkeeping for a GPU page pool of N slots (array layers): which page is in which slot, and which
/// slot to recycle next. Main-thread only.
/// <para>
/// Eviction policy, finest-first-then-LRU: the victim is the least recently used page of the finest level that
/// has an evictable page. Fine pages are cheap to lose (their ancestors stay as fallback); coarse pages are
/// what prevents holes. A page is evictable when it is not pinned, has no references, and was not used during
/// the last <see cref="HysteresisFrames"/> frames (so pages flickering in and out of the wanted set at an LOD
/// boundary do not thrash). Under pressure (<c>Allocate(..., underPressure: true)</c>) recency shrinks to "not used
/// this frame", for pages the residency manager knows are worth more.
/// </para>
/// <para>
/// Pages are kept in one LRU list per level (head = oldest), so touching is O(1) and finding a victim is
/// O(levels) in the common case. Pinned pages are in no list and can never be victims.
/// </para>
/// </summary>
public sealed class PagePool : IResidencyView
{
    private struct Slot
    {
        public PageKey Key;
        public bool Occupied;
        public bool Pinned;
        public int RefCount;
        public long LastUsedFrame;
        public long UploadFrame;
        public LinkedListNode<int>? LruNode;
    }

    private readonly Slot[] _slots;
    private readonly Stack<int> _free;
    private readonly Dictionary<ulong, int> _byKey;
    private readonly LinkedList<int>[] _lruByLevel;

    /// <summary>Frames a page stays protected from eviction after it was last used.</summary>
    public int HysteresisFrames { get; set; }

    /// <summary>
    /// Bumped by one on every change of residency (each upload and each eviction), so callers can tell whether
    /// anything changed. <see cref="TryGetChangesSince"/> lists what changed.
    /// </summary>
    public long Generation { get; private set; }

    /// <summary>How many recent changes <see cref="TryGetChangesSince"/> can report.</summary>
    public const int ChangeLogCapacity = 4096;

    // Ring buffer: the key changed by generation g sits at g % ChangeLogCapacity.
    private readonly ulong[] _changeLog = new ulong[ChangeLogCapacity];
    private int _referencedUnpinned;

    public int SlotCount => _slots.Length;
    public int ResidentCount => _byKey.Count;
    public int FreeCount => _free.Count;
    public int PinnedCount { get; private set; }

    /// <summary>Unpinned pages held by <see cref="AddRef"/>: slots that cannot be recycled until released.</summary>
    public int ReferencedUnpinnedCount => _referencedUnpinned;

    public PagePool(int slotCount, int hysteresisFrames = 0)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(slotCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(slotCount, PageTableEntry.MaxSlots);
        _slots = new Slot[slotCount];
        _free = new Stack<int>(slotCount);
        for (int i = slotCount - 1; i >= 0; i--) _free.Push(i); // hand out slot 0 first
        _byKey = new Dictionary<ulong, int>(slotCount);
        _lruByLevel = new LinkedList<int>[PageLayout.MaxLevel + 1];
        for (int l = 0; l < _lruByLevel.Length; l++) _lruByLevel[l] = new LinkedList<int>();
        HysteresisFrames = hysteresisFrames;
    }

    public bool TryGetSlot(PageKey key, out int slot) => _byKey.TryGetValue(key.Value, out slot);

    public bool IsResident(PageKey key) => _byKey.ContainsKey(key.Value);

    public bool TryGetResident(PageKey key, out int slot, out long uploadFrame)
    {
        if (_byKey.TryGetValue(key.Value, out slot))
        {
            uploadFrame = _slots[slot].UploadFrame;
            return true;
        }
        uploadFrame = 0;
        return false;
    }

    /// <summary>The page in a slot, if any.</summary>
    public PageKey? KeyInSlot(int slot) => _slots[slot].Occupied ? _slots[slot].Key : null;

    public bool IsPinned(PageKey key) => _byKey.TryGetValue(key.Value, out int s) && _slots[s].Pinned;

    public int RefCount(PageKey key) => _byKey.TryGetValue(key.Value, out int s) ? _slots[s].RefCount : 0;

    public long LastUsedFrame(PageKey key) => _byKey.TryGetValue(key.Value, out int s) ? _slots[s].LastUsedFrame : -1;

    /// <summary>Marks a resident page as used in <paramref name="frame"/>. Returns false if it is not resident.</summary>
    public bool Touch(PageKey key, long frame)
    {
        if (!_byKey.TryGetValue(key.Value, out int s)) return false;
        ref var slot = ref _slots[s];
        if (slot.LastUsedFrame == frame) return true;
        slot.LastUsedFrame = frame;
        if (slot.LruNode != null)
        {
            var list = _lruByLevel[slot.Key.Level];
            list.Remove(slot.LruNode);
            list.AddLast(slot.LruNode);
        }
        return true;
    }

    /// <summary>
    /// Gives <paramref name="key"/> a slot: a free one if there is one, otherwise the eviction victim's.
    /// <list type="bullet">
    /// <item>Normally only pages unused for <see cref="HysteresisFrames"/> frames can be victims.</item>
    /// <item><paramref name="underPressure"/>: any page not used in <paramref name="frame"/> can be a victim. For a
    /// page that is known to be worth more than whatever is merely recent but no longer wanted.</item>
    /// <item>Pinned pages may evict any unpinned page (they only arrive at start-up and must fit).</item>
    /// </list>
    /// </summary>
    /// <returns>The slot, or -1 if no slot could be freed.</returns>
    public int Allocate(PageKey key, long frame, bool pinned, out PageKey? evicted, bool underPressure = false)
    {
        evicted = null;
        if (_byKey.ContainsKey(key.Value)) throw new InvalidOperationException($"{key} is already resident");

        int s;
        if (_free.Count > 0)
        {
            s = _free.Pop();
        }
        else
        {
            long protectedFrom = pinned ? long.MaxValue : underPressure ? frame : frame - HysteresisFrames;
            s = FindVictimCore(frame, protectedFrom);
            if (s < 0) return -1;
            evicted = _slots[s].Key;
            Vacate(s);
            _free.Pop(); // Vacate pushed it; take it straight back
        }

        ref var slot = ref _slots[s];
        slot.Key = key;
        slot.Occupied = true;
        slot.Pinned = pinned;
        slot.RefCount = 0;
        slot.LastUsedFrame = frame;
        slot.UploadFrame = frame;
        slot.LruNode = pinned ? null : _lruByLevel[key.Level].AddLast(s);
        _byKey.Add(key.Value, s);
        if (pinned) PinnedCount++;
        LogChange(key.Value);
        return s;
    }

    /// <summary>The slot the next eviction would take, or -1. Does not change anything.</summary>
    public int FindVictim(long frame, bool ignoreHysteresis = false) =>
        FindVictimCore(frame, ignoreHysteresis ? long.MaxValue : frame - HysteresisFrames);

    /// <param name="protectedFrom">Pages last used at or after this frame are not victims.</param>
    private int FindVictimCore(long frame, long protectedFrom)
    {
        for (int level = _lruByLevel.Length - 1; level >= 0; level--)
        {
            for (var node = _lruByLevel[level].First; node != null; node = node.Next)
            {
                ref var slot = ref _slots[node.Value];
                if (slot.LastUsedFrame >= protectedFrom) break; // the rest of this list is newer
                // Never recycle a slot filled this frame: its upload is already queued for the GPU.
                if (slot.RefCount == 0 && slot.UploadFrame != frame) return node.Value;
            }
        }
        return -1;
    }

    /// <summary>
    /// True if the page is resident and could be evicted outright in <paramref name="frame"/>: not pinned, not
    /// referenced and not uploaded this frame. Recency is the caller's call.
    /// </summary>
    public bool CanEvict(PageKey key, long frame) =>
        _byKey.TryGetValue(key.Value, out int s) && !_slots[s].Pinned && _slots[s].RefCount == 0 && _slots[s].UploadFrame != frame;

    /// <summary>
    /// Appends the pages whose residency changed (uploaded or evicted) after <paramref name="generation"/>, oldest
    /// first; a page can appear more than once. Returns false, adding nothing, if the change log no longer reaches
    /// back that far (more than <see cref="ChangeLogCapacity"/> changes since): the caller must assume everything
    /// changed.
    /// </summary>
    public bool TryGetChangesSince(long generation, List<PageKey> output)
    {
        if (generation < 0 || generation > Generation || Generation - generation > ChangeLogCapacity) return false;
        for (long g = generation + 1; g <= Generation; g++)
            output.Add(PageKey.FromTrustedValue(_changeLog[g % ChangeLogCapacity]));
        return true;
    }

    private void LogChange(ulong key)
    {
        Generation++;
        _changeLog[Generation % ChangeLogCapacity] = key;
    }

    /// <summary>Removes a page from the pool. Pinned and referenced pages can be freed explicitly too.</summary>
    public bool Free(PageKey key)
    {
        if (!_byKey.TryGetValue(key.Value, out int s)) return false;
        Vacate(s);
        return true;
    }

    private void Vacate(int s)
    {
        ref var slot = ref _slots[s];
        if (slot.LruNode != null) _lruByLevel[slot.Key.Level].Remove(slot.LruNode);
        if (slot.Pinned) PinnedCount--;
        else if (slot.RefCount > 0) _referencedUnpinned--;
        ulong key = slot.Key.Value;
        _byKey.Remove(key);
        slot = default;
        _free.Push(s);
        LogChange(key);
    }

    /// <summary>Protects a resident page from eviction until a matching <see cref="Release"/>.</summary>
    public bool AddRef(PageKey key)
    {
        if (!_byKey.TryGetValue(key.Value, out int s)) return false;
        ref var slot = ref _slots[s];
        if (slot.RefCount++ == 0 && !slot.Pinned) _referencedUnpinned++;
        return true;
    }

    public bool Release(PageKey key)
    {
        if (!_byKey.TryGetValue(key.Value, out int s) || _slots[s].RefCount == 0) return false;
        ref var slot = ref _slots[s];
        if (--slot.RefCount == 0 && !slot.Pinned) _referencedUnpinned--;
        return true;
    }
}
