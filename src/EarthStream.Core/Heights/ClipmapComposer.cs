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
    public bool ComposeTile(int level, int face, int originX, int originY, Span<byte> dstRgba, bool pinnedOnly)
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
            bool inFace = px >= 0 && py >= 0 && px * payload < faceTexels && py * payload < faceTexels;
            if (inFace && ComposeBlock(level, face, (int)px, (int)py, originX, originY, i0, i1, j0, j1, dst, get, ref any))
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
        foreach (var l in _layers.Layers)
        {
            if (l.MinLevel > level) return false;
            if (l.Contains(face, cu, cv)) { layer = l.Index; break; }
        }
        if (layer < 0) return true;   // no layer here: the block stays zero (coverage 0)

        int finest = Math.Min(_layers.FinestLevel(layer, face, cu, cv), level);
        for (int a = finest; a >= _layers.Layers[layer].MinLevel; a--)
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

    private static bool Put(Span<byte> dst, int i, int j, float h, float c)
    {
        uint code = HeightCodec.Encode(h, c);
        HeightCodec.Write(dst.Slice((j * ClipmapLayout.TileSize + i) * 4, 4), code);
        return HeightCodec.CoverageCode(code) != 0;
    }
}
