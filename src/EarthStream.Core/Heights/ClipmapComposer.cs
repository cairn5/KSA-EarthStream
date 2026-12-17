namespace EarthStream.Core.Heights;

/// <summary>
/// Fills one 1024² atlas tile with the window of a level (design 09 §4.2). Each texel is the page texel code: copied
/// where the winning layer has the page at that level, else the finest ancestor upsampled with
/// <see cref="HeightSampling.Bilinear"/> and re-encoded. Off-face texels go through the direction and the neighbouring
/// face, as page gutters do. The result equals <see cref="HeightField"/> at texel centres wherever the window's level
/// is the finest on disk, up to the re-encoding of upsampled texels.
/// </summary>
public sealed class ClipmapComposer
{
    private readonly HeightLayerSet _layers;
    private readonly HeightPageStore _store;

    public ClipmapComposer(HeightLayerSet layers, HeightPageStore store)
    {
        _layers = layers;
        _store = store;
    }

    /// <summary>
    /// dstRgba is 1024 x 1024 x 4, row 0 = window row 0 (smallest v). Window texel (i, j) is face-grid texel
    /// (originX + i, originY + j) of <paramref name="level"/> on <paramref name="face"/>. <paramref name="pinnedOnly"/>
    /// reads pinned pages only and never does IO. False: no coverage anywhere in the window (do not upload).
    /// </summary>
    /// <param name="old">The tile as it was composed before, of this level and face: where the two overlap and no page of
    /// <paramref name="changed"/> lies, it is copied. Reading and mixing the pages is what takes the time.</param>
    /// <param name="changed">Pages published or taken back since <paramref name="old"/> was begun.</param>
    public bool ComposeTile(int level, int face, int originX, int originY, Span<byte> dstRgba, bool pinnedOnly, ComposedTile? old = null, IReadOnlyCollection<PageKey>? changed = null)
    {
        const int size = ClipmapLayout.TileSize, payload = PageLayout.PayloadSize;
        if (dstRgba.Length < ClipmapLayout.TileBytes) throw new ArgumentException($"tile must be {ClipmapLayout.TileBytes} bytes", nameof(dstRgba));
        ClipmapLayout.TileForLevel(level);
        var dst = dstRgba[..ClipmapLayout.TileBytes];
        dst.Clear();
        Func<int, PageKey, byte[]?> get = (l, k) => _store.GetForComposer(l, k, pinnedOnly);

        long faceTexels = HeightLevelMath.FaceTexels(level);
        bool any = false;
        // One page-sized block of the window at a time, so the layer and level decision is made once per block.
        long px0 = HeightLevelMath.FloorDiv(originX, payload), px1 = HeightLevelMath.FloorDiv(originX + size - 1, payload);
        long py0 = HeightLevelMath.FloorDiv(originY, payload), py1 = HeightLevelMath.FloorDiv(originY + size - 1, payload);
        for (long py = py0; py <= py1; py++)
        for (long px = px0; px <= px1; px++)
        {
            int i0 = (int)Math.Max(0, px * payload - originX), i1 = (int)Math.Min(size, (px + 1) * payload - originX);
            int j0 = (int)Math.Max(0, py * payload - originY), j1 = (int)Math.Min(size, (py + 1) * payload - originY);
            if (old != null && originX + i0 >= old.OriginX && originX + i1 <= old.OriginX + size && originY + j0 >= old.OriginY && originY + j1 <= old.OriginY + size
                && changed?.Any(k => ClipmapWindows.Touches(k, face, level, originX + i0, originY + j0, originX + i1, originY + j1)) != true)
            {
                for (int j = j0; j < j1; j++)
                    old.Rgba.AsSpan(((originY + j - old.OriginY) * size + originX + i0 - old.OriginX) * 4, (i1 - i0) * 4).CopyTo(dst[((j * size + i0) * 4)..]);
                any |= old.Covered;
                continue;
            }
            bool inFace = px >= 0 && py >= 0 && px * payload < faceTexels && py * payload < faceTexels;
            if (inFace && _layers.HasDynamic)
            {
                if (ComposeBlockComposite(level, face, (int)px, (int)py, originX, originY, i0, i1, j0, j1, dst, get, ref any)) continue;
            }
            else if (inFace && ComposeBlock(level, face, (int)px, (int)py, originX, originY, i0, i1, j0, j1, dst, get, ref any))
                continue;
            for (int j = j0; j < j1; j++)
            for (int i = i0; i < i1; i++)
            {
                double u = HeightLevelMath.TexelCentre(originX + i, level), v = HeightLevelMath.TexelCentre(originY + j, level);
                int f = face;
                if (!inFace) f = CubeMap.DirectionToFaceUv(CubeMap.FaceUvToCubePoint(face, u, v), out u, out v);
                if (HeightField.Sample(_layers, f, u, v, level, get, out float h, out float c))
                    any |= Put(dst, i, j, h, c);
            }
        }
        return any;
    }

    /// <summary>
    /// Fast path for an in-face block: when the winning layer is the same over the whole page (its MinLevel is not
    /// finer than the window level), copy the page or upsample its finest ancestor. False: use the per-texel path.
    /// </summary>
    private bool ComposeBlock(int level, int face, int px, int py, int originX, int originY, int i0, int i1, int j0, int j1,
        Span<byte> dst, Func<int, PageKey, byte[]?> get, ref bool any)
    {
        const int payload = PageLayout.PayloadSize, size = ClipmapLayout.TileSize;
        var pageKey = new PageKey(face, level, px, py);
        double cu = (px + 0.5) / (1 << level), cv = (py + 0.5) / (1 << level);
        int layer = -1;
        foreach (var l in _layers.All)
        {
            if (l.MinLevel > level) return false;
            if (l.Contains(face, cu, cv)) { layer = l.Index; break; }
        }
        if (layer < 0) return true;   // no layer here: the block stays zero (coverage 0)

        int finest = Math.Min(_layers.FinestLevel(layer, face, cu, cv), level);
        for (int a = finest; a >= _layers.All[layer].MinLevel; a--)
        {
            var key = pageKey.AncestorAt(a);
            var page = get(layer, key);
            if (page == null) continue;
            if (a == level)
            {
                for (int j = j0; j < j1; j++)
                {
                    int row = originY + j - py * payload + PageLayout.Gutter;
                    int col = originX + i0 - px * payload + PageLayout.Gutter;
                    var src = page.AsSpan((row * PageLayout.PageSize + col) * 4, (i1 - i0) * 4);
                    src.CopyTo(dst.Slice((j * size + i0) * 4));
                    for (int b = 3; b < src.Length; b += 4)
                        if (src[b] != 0 || (src[b - 1] & 0xC0) != 0) { any = true; break; }
                }
                return true;
            }
            for (int j = j0; j < j1; j++)
            {
                double v = HeightLevelMath.TexelCentre(originY + j, level);
                double y = HeightSampling.ImageCoord(v, a, key.Y);
                for (int i = i0; i < i1; i++)
                {
                    double u = HeightLevelMath.TexelCentre(originX + i, level);
                    HeightSampling.Bilinear(page, HeightSampling.ImageCoord(u, a, key.X), y, out float h, out float c);
                    any |= Put(dst, i, j, h, c);
                }
            }
            return true;
        }
        return true;   // nothing loadable: leave the block at coverage 0
    }

    /// <summary>
    /// Section 10.8, only with an on-demand layer in the set: every layer's page (or finest loadable ancestor) over the
    /// block, composited per texel as <see cref="HeightField.SampleComposite"/> does. Where the first contributing layer
    /// has the page at this level and full coverage, its texel code is copied unchanged. False: use the per-texel path.
    /// </summary>
    private bool ComposeBlockComposite(int level, int face, int px, int py, int originX, int originY, int i0, int i1, int j0, int j1,
        Span<byte> dst, Func<int, PageKey, byte[]?> get, ref bool any)
    {
        const int payload = PageLayout.PayloadSize;
        var pageKey = new PageKey(face, level, px, py);
        double cu = (px + 0.5) / (1 << level), cv = (py + 0.5) / (1 << level);
        Span<(int A, int Index)> found = stackalloc (int, int)[8];
        var pages = new byte[]?[Math.Min(8, _layers.Count)];
        int n = 0;
        foreach (var l in _layers.All)
        {
            // A dynamic layer starting above this level contributes no samples here.
            // In particular, the L13 Cape patch must not force global L11/12 per-texel lookups.
            if (l.Dynamic != null && l.MinLevel > level) continue;
            if (l.MinLevel > level) return false;
            if (n == pages.Length) break;
            int finest = l.Dynamic is { } dyn ? dyn.FinestPublishedAncestor(pageKey, level)
                : l.Contains(face, cu, cv) ? Math.Min(_layers.FinestLevel(l.Index, face, cu, cv), level) : -1;
            for (int a = finest; a >= l.MinLevel && finest >= 0; a--)
            {
                var key = pageKey.AncestorAt(a);
                if (l.Dynamic != null && !l.Dynamic.IsPublished(key)) continue;
                var page = get(l.Index, key);
                if (page == null) continue;
                found[n] = (a, l.Index);
                pages[n++] = page;
                break;
            }
        }
        if (n == 0) return true;   // no layer here: the block stays zero (coverage 0)

        for (int j = j0; j < j1; j++)
        {
            double v = HeightLevelMath.TexelCentre(originY + j, level);
            for (int i = i0; i < i1; i++)
            {
                double u = HeightLevelMath.TexelCentre(originX + i, level);
                double accC = 0, accHC = 0;
                float h0 = 0;
                bool done = false;
                for (int s = 0; s < n; s++)
                {
                    int a = found[s].A;
                    var page = pages[s]!;
                    float h, c;
                    uint code = 0;
                    if (a == level)
                    {
                        int row = originY + j - py * payload + PageLayout.Gutter, col = originX + i - px * payload + PageLayout.Gutter;
                        code = HeightCodec.Read(page.AsSpan((row * PageLayout.PageSize + col) * 4, 4));
                        h = HeightCodec.DecodeHeight(code);
                        c = HeightCodec.DecodeCoverage(code);
                    }
                    else
                    {
                        var key = pageKey.AncestorAt(a);
                        HeightSampling.Bilinear(page, HeightSampling.ImageCoord(u, a, key.X), HeightSampling.ImageCoord(v, a, key.Y), out h, out c);
                    }
                    if (s == 0)
                    {
                        h0 = h;
                        if (c >= 1f)
                        {
                            if (a == level)
                            {
                                HeightCodec.Write(dst.Slice((j * ClipmapLayout.TileSize + i) * 4, 4), code);
                                any = true;
                            }
                            else any |= Put(dst, i, j, h, c);
                            done = true;
                            break;
                        }
                    }
                    double w = (1.0 - accC) * c;
                    accHC += w * h;
                    accC += w;
                    if (accC >= 1.0 - 1e-9) break;
                }
                if (done) continue;
                any |= accC > 0 ? Put(dst, i, j, (float)(accHC / accC), (float)Math.Min(1.0, accC)) : Put(dst, i, j, h0, 0f);
            }
        }
        return true;
    }

    private static bool Put(Span<byte> dst, int i, int j, float h, float c)
    {
        uint code = HeightCodec.Encode(h, c);
        HeightCodec.Write(dst.Slice((j * ClipmapLayout.TileSize + i) * 4, 4), code);
        return HeightCodec.CoverageCode(code) != 0;
    }
}

/// <summary>A composed tile kept to make the next one from.</summary>
public sealed record ComposedTile(int OriginX, int OriginY, bool Covered, byte[] Rgba);
