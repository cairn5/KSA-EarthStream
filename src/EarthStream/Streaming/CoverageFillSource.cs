using System.Buffers;
using EarthStream.Core;
using EarthStream.Core.Packs;
using EarthStream.Core.Streaming;

namespace EarthStream.Streaming;

/// <summary>
/// The albedo source the residency streams from: a <see cref="LayerStack"/> whose pages are made opaque, where
/// possible, by filling their uncovered texels from a coarser level of a lower-priority layer.
/// </summary>
/// <remarks>
/// <para>Why: the Starbase layers exist only at L11..L18 and the regional layer only at L5..L10. An L17 page at the
/// edge of the Starbase imagery is transparent outside it, and no L17 page of the regional layer exists to show
/// through. Without a fill the shader would show the stock texture in that margin while the L10 page next to it
/// shows Landsat: a visible ring of stock colour around the patch. Filling on the IO worker keeps the shader at
/// one sample per level, with coverage alpha meaning "real data or nothing" (stock) as format.md §3 says.</para>
/// <para>Which ancestor: the finest ancestor level that some layer <em>not</em> already present at this page has
/// a page for. Ancestors from the same layers would be transparent in the same places (the regional layer's
/// water stays water at every level), so they are skipped. The ancestor is itself filled first, recursively, so
/// NOAA L18 fills from the NOAA+NAIP L17 composite, which fills from Landsat L10.</para>
/// <para>The upsample is bilinear in the stored sRGB bytes, straight alpha (the baker bleeds colour into
/// transparent texels, so this does not darken edges), and it covers the gutter too. The "over" itself is in linear
/// light (<see cref="LinearBlend"/>).</para>
/// <para>Two classes (format.md §4, research 04 §3): with a base max level B (the highest level of the layers that
/// start at the clip-stack minimum, i.e. Landsat's L10), a page finer than B fills only from ancestors finer than B.
/// Detail pages therefore keep alpha &lt; 1 wherever only the base has data (footprint feathers, outside the aerial
/// footprint, the open-sea cut), and the shader composites the base under them per texel. The shader then knows
/// which texels are 30 m data, so suppressing the stock biome detail no longer makes a band at page edges.</para>
/// </remarks>
public sealed class CoverageFillSource : IPageSource
{
    private const int MaxDepth = 8;
    private const int CacheEntries = 16; // 4 MiB of filled ancestor pages

    private readonly IPageSource _stack;
    private readonly IReadOnlyList<IPageSource> _layers;
    private readonly FillCache _cache = new(CacheEntries);

    /// <param name="stack">The composited source (normally a <see cref="LayerStack"/>).</param>
    /// <param name="layers">The individual layers inside it, any order; used to find the fill level.</param>
    /// <param name="baseMaxLevel">Base-class max level B; pages finer than B never fill from B or coarser. -1 = off.</param>
    public CoverageFillSource(IPageSource stack, IReadOnlyList<IPageSource> layers, int baseMaxLevel = -1)
    {
        _stack = stack;
        _layers = layers;
        BaseMaxLevel = baseMaxLevel;
    }

    public CoverageFillSource(LayerStack stack, int baseMaxLevel = -1) : this(stack, stack.Layers, baseMaxLevel) { }

    /// <summary>Base-class max level B (-1 = no class split: any coarser layer may fill).</summary>
    public int BaseMaxLevel { get; }

    /// <summary>Pages filled from an ancestor so far (for the stats line).</summary>
    public long FilledPages => Interlocked.Read(ref _filled);
    private long _filled;

    public bool HasPage(PageKey key) => _stack.HasPage(key);
    public bool MayHaveData(PageKey key) => _stack.MayHaveData(key);

    public PageLoadStatus Load(PageKey key, Span<byte> rgba) => LoadFilled(key, rgba, 0);

    /// <summary>Forgets the filled ancestor pages kept between loads (after a source's pages changed).</summary>
    public void ClearCache() => _cache.Clear();

    /// <remarks>
    /// Deferred: a page whose fill ancestor is <see cref="PageLoadStatus.Deferred"/> is Deferred too, so an unfilled
    /// page is never shown and kept as final. The ready event for the ancestor brings the page back
    /// (<c>ResidencyManager.NotifyReady</c> releases deferred descendants).
    /// </remarks>
    private PageLoadStatus LoadFilled(PageKey key, Span<byte> rgba, int depth)
    {
        PageLoadStatus status = _stack.Load(key, rgba);
        if (status != PageLoadStatus.Loaded || depth >= MaxDepth || IsOpaque(rgba))
            return status;

        if (FindFillAncestor(key) is not PageKey ancestor)
            return status;

        byte[] scratch = ArrayPool<byte>.Shared.Rent(PageLayout.PageBytes);
        try
        {
            long generation = _cache.Generation;
            if (!_cache.TryCopy(ancestor.Value, scratch))
            {
                // A failed or missing ancestor just leaves the page as it was: the shader shows stock there.
                PageLoadStatus fill;
                try
                {
                    fill = LoadFilled(ancestor, scratch, depth + 1);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException)
                {
                    return status;
                }
                if (fill == PageLoadStatus.Deferred)
                    return PageLoadStatus.Deferred;
                if (fill != PageLoadStatus.Loaded)
                    return status;
                _cache.Store(ancestor.Value, scratch, generation);
            }
            UpsampleUnder(rgba, key, scratch, ancestor);
            Interlocked.Increment(ref _filled);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
        return status;
    }

    /// <summary>The finest ancestor that a layer absent at <paramref name="key"/> has a page for, if any.</summary>
    internal PageKey? FindFillAncestor(PageKey key)
    {
        // Layers are few (a handful), so a bit mask is plenty; more than 64 would simply never fill from the rest.
        ulong here = 0;
        for (int i = 0; i < _layers.Count && i < 64; i++)
            if (_layers[i].HasPage(key)) here |= 1UL << i;

        // A detail page (finer than B) fills only within the detail class; the shader adds the base under it.
        int coarsest = BaseMaxLevel >= 0 && key.Level > BaseMaxLevel ? BaseMaxLevel + 1 : 0;
        for (int level = key.Level - 1; level >= coarsest; level--)
        {
            PageKey ancestor = key.AncestorAt(level);
            for (int i = 0; i < _layers.Count && i < 64; i++)
                if ((here & (1UL << i)) == 0 && _layers[i].HasPage(ancestor))
                    return ancestor;
        }
        return null;
    }

    internal static bool IsOpaque(ReadOnlySpan<byte> rgba)
    {
        for (int i = 3; i < PageLayout.PageBytes; i += 4)
            if (rgba[i] != 255) return false;
        return true;
    }

    /// <summary>
    /// Composites the matching part of <paramref name="ancestorRgba"/>, bilinearly upsampled, under every texel of
    /// <paramref name="rgba"/> that is not fully covered (straight-alpha "over", top = the page itself).
    /// </summary>
    internal static void UpsampleUnder(Span<byte> rgba, PageKey key, ReadOnlySpan<byte> ancestorRgba, PageKey ancestor)
    {
        const int size = PageLayout.PageSize;
        int d = key.Level - ancestor.Level;
        double scale = 1.0 / (1 << d);
        int mask = (1 << d) - 1;
        double offsetX = (key.X & mask) * scale, offsetY = (key.Y & mask) * scale;

        // Texel centres map the same way for every row and column, so the taps are computed once per axis.
        Span<int> col0 = stackalloc int[size];
        Span<int> row0 = stackalloc int[size];
        Span<int> colW = stackalloc int[size];
        Span<int> rowW = stackalloc int[size];
        MapAxis(offsetX, scale, col0, colW);
        MapAxis(offsetY, scale, row0, rowW);
        Span<int> under = stackalloc int[4];

        for (int r = 0; r < size; r++)
        {
            int ra = row0[r], wy = rowW[r];
            int rowA = ra * size * 4, rowB = Math.Min(ra + 1, size - 1) * size * 4;
            for (int c = 0; c < size; c++)
            {
                int o = (r * size + c) * 4;
                int aTop = rgba[o + 3];
                if (aTop == 255) continue;

                int ca = col0[c], wx = colW[c];
                int a00 = rowA + ca * 4, a01 = rowA + Math.Min(ca + 1, size - 1) * 4;
                int a10 = rowB + ca * 4, a11 = rowB + Math.Min(ca + 1, size - 1) * 4;
                for (int ch = 0; ch < 4; ch++)
                {
                    // Weights are in 1/256ths per axis: 16 bits of fraction in total.
                    int top = ancestorRgba[a00 + ch] * (256 - wx) + ancestorRgba[a01 + ch] * wx;
                    int bottom = ancestorRgba[a10 + ch] * (256 - wx) + ancestorRgba[a11 + ch] * wx;
                    under[ch] = (top * (256 - wy) + bottom * wy + 32768) >> 16;
                }
                LinearBlend.Over(rgba.Slice(o, 4), (byte)under[0], (byte)under[1], (byte)under[2], (byte)under[3]);
            }
        }
    }

    /// <summary>
    /// For each image texel along one axis of the child page, the ancestor image texel to its lower left and the
    /// bilinear weight (0..256) of the next one. Child texel centre i lies at payload fraction (i - 8 + 0.5) / 240;
    /// in the ancestor that is offset + fraction · scale, at image coordinate 8 + that · 240 (texel-centre space).
    /// </summary>
    private static void MapAxis(double offset, double scale, Span<int> index, Span<int> weight)
    {
        const int size = PageLayout.PageSize, gutter = PageLayout.Gutter, payload = PageLayout.PayloadSize;
        for (int i = 0; i < size; i++)
        {
            double fraction = (i - gutter + 0.5) / payload;
            double image = gutter + (offset + fraction * scale) * payload - 0.5;
            image = Math.Clamp(image, 0.0, size - 1.0);
            int i0 = (int)Math.Floor(image);
            if (i0 >= size - 1) { i0 = size - 1; image = i0; }
            index[i] = i0;
            weight[i] = (int)Math.Round((image - i0) * 256.0);
        }
    }

    /// <summary>A tiny thread-safe LRU of filled ancestor pages, copied in and out under a lock.</summary>
    private sealed class FillCache(int capacity)
    {
        private readonly Lock _gate = new();
        private readonly ulong[] _keys = new ulong[capacity];
        private readonly long[] _stamps = new long[capacity];
        private readonly byte[]?[] _pages = new byte[]?[capacity];
        private long _clock;

        public bool TryCopy(ulong key, Span<byte> destination)
        {
            lock (_gate)
            {
                for (int i = 0; i < _pages.Length; i++)
                {
                    if (_pages[i] is { } page && _keys[i] == key)
                    {
                        page.AsSpan(0, PageLayout.PageBytes).CopyTo(destination);
                        _stamps[i] = ++_clock;
                        return true;
                    }
                }
                return false;
            }
        }

        private long _generation;

        /// <summary>Bumped by <see cref="Clear"/>; a fill computed before a clear is not stored after it.</summary>
        public long Generation { get { lock (_gate) return _generation; } }

        public void Clear()
        {
            lock (_gate)
            {
                Array.Fill(_pages, null);
                _generation++;
            }
        }

        public void Store(ulong key, ReadOnlySpan<byte> page, long generation)
        {
            lock (_gate)
            {
                if (generation != _generation) return; // computed from pages that were flushed since
                int victim = 0;
                for (int i = 0; i < _pages.Length; i++)
                {
                    if (_pages[i] != null && _keys[i] == key) return; // another worker got there first
                    if (_pages[i] == null) { victim = i; break; }
                    if (_stamps[i] < _stamps[victim]) victim = i;
                }
                byte[] slot = _pages[victim] ??= new byte[PageLayout.PageBytes];
                page[..PageLayout.PageBytes].CopyTo(slot);
                _keys[victim] = key;
                _stamps[victim] = ++_clock;
            }
        }
    }
}
