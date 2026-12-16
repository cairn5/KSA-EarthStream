using System.Buffers;
using System.Runtime.ExceptionServices;
using EarthStream.Core.Streaming;

namespace EarthStream.Core.Packs;

/// <summary>
/// Several layers of the same kind seen as one page source, highest <see cref="LayerInfo.Priority"/> first.
/// <para>
/// Alpha is coverage (format.md §3): where the top layer's page is not fully opaque, the next layer that has
/// the same page is composited underneath ("over", straight alpha), and so on until the page is opaque or the
/// layers run out. Whatever stays transparent falls back to stock in the shader.
/// </para>
/// </summary>
public sealed class LayerStack : IPageSource
{
    private readonly IPageSource[] _layers;

    /// <param name="layersHighestPriorityFirst">Layers in the order they cover each other.</param>
    public LayerStack(IEnumerable<IPageSource> layersHighestPriorityFirst)
    {
        _layers = layersHighestPriorityFirst.ToArray();
    }

    /// <summary>Orders pack layers by priority (highest first) and checks they are all the same kind.</summary>
    public static LayerStack FromPackLayers(IEnumerable<PackLayer> layers)
    {
        var ordered = layers.OrderByDescending(l => l.Info.Priority).ToArray();
        if (ordered.Select(l => l.Info.Kind).Distinct().Count() > 1)
            throw new ArgumentException("a layer stack must contain a single kind of layer (albedo, night or water)");
        return new LayerStack(ordered);
    }

    public IReadOnlyList<IPageSource> Layers => _layers;

    public bool HasPage(PageKey key)
    {
        foreach (var l in _layers) if (l.HasPage(key)) return true;
        return false;
    }

    public bool MayHaveData(PageKey key)
    {
        foreach (var l in _layers) if (l.MayHaveData(key)) return true;
        return false;
    }

    /// <summary>
    /// Loads and composites the page. A layer whose blob cannot be read or decoded is skipped, so one corrupt
    /// blob in the top layer does not hide the same page in the layers underneath. If no layer produced the page
    /// and one of them threw, that first error is rethrown so the IO worker reports it as Failed with its reason.
    /// <para>
    /// A layer that answers <see cref="PageLoadStatus.Deferred"/> before the composite is opaque makes the whole page
    /// Deferred: a composite missing a layer that is still coming must not be shown and kept as final. The layers
    /// below are still asked (so their own bakes start now, not after this one), but nothing is returned until all
    /// of them are ready. A Deferred layer below the opaque point is never reached and does not matter.
    /// </para>
    /// </summary>
    public PageLoadStatus Load(PageKey key, Span<byte> rgba)
    {
        bool any = false;
        bool failed = false;
        bool deferred = false;
        ExceptionDispatchInfo? firstError = null;
        byte[]? scratch = null;
        try
        {
            foreach (var layer in _layers)
            {
                if (!layer.HasPage(key)) continue;
                // The first layer that loads decodes straight into the output; later ones go under it.
                Span<byte> target = any ? (scratch ??= ArrayPool<byte>.Shared.Rent(PageLayout.PageBytes)) : rgba;
                PageLoadStatus status;
                try
                {
                    status = layer.Load(key, target);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    firstError ??= ExceptionDispatchInfo.Capture(ex);
                    failed = true;
                    continue;
                }
                if (status == PageLoadStatus.Failed) { failed = true; continue; }
                if (status == PageLoadStatus.Deferred) { deferred = true; continue; }
                if (status != PageLoadStatus.Loaded) continue;
                if (any) CompositeUnder(rgba, scratch);
                any = true;
                if (IsOpaque(rgba)) break;
            }
        }
        finally
        {
            if (scratch != null) ArrayPool<byte>.Shared.Return(scratch);
        }
        if (deferred) return PageLoadStatus.Deferred;
        if (any) return PageLoadStatus.Loaded;
        firstError?.Throw();
        return failed ? PageLoadStatus.Failed : PageLoadStatus.Missing;
    }

    private static bool IsOpaque(ReadOnlySpan<byte> rgba)
    {
        for (int i = 3; i < PageLayout.PageBytes; i += 4)
            if (rgba[i] != 255) return false;
        return true;
    }

    /// <summary>
    /// top = top over bottom, straight (non-premultiplied) alpha, colours blended in linear light
    /// (<see cref="LinearBlend.Over"/>): outA = aT + aB(1 - aT); outC = (cT·aT + cB·aB(1 - aT)) / outA.
    /// </summary>
    internal static void CompositeUnder(Span<byte> top, ReadOnlySpan<byte> bottom)
    {
        for (int i = 0; i < PageLayout.PageBytes; i += 4)
        {
            if (top[i + 3] == 255) continue;
            byte aB = bottom[i + 3];
            if (aB == 0) continue;
            LinearBlend.Over(top.Slice(i, 4), bottom[i], bottom[i + 1], bottom[i + 2], aB);
        }
    }
}
