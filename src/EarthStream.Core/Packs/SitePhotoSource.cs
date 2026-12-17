using System.Buffers;
using EarthStream.Core.Streaming;

namespace EarthStream.Core.Packs;

/// <summary>Apply sparse ground corrections after the normal page load. They never create coverage,
/// change the cache, or make an unfinished page appear ready. The owner closes the packs after IO stops.</summary>
public sealed class SitePhotoSource(IPageSource source, Action<string> warn) : IPageSource, IDisposable
{
    private readonly List<(PackLayer Layer, Func<bool> Active)> _sites = [];

    public void Add(string directory, Func<bool> active)
    {
        try
        {
            var layer = PackLayer.Open(directory);
            if (layer.Info.Kind != "albedo")
            {
                layer.Dispose();
                throw new InvalidDataException("Expected an albedo layer");
            }
            _sites.Add((layer, active));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            warn($"Ignoring site imagery {directory}: {ex.Message}");
        }
    }

    public bool HasPage(PageKey key) => source.HasPage(key);
    public bool MayHaveData(PageKey key) => source.MayHaveData(key);

    public PageLoadStatus Load(PageKey key, Span<byte> rgba)
    {
        var status = source.Load(key, rgba);
        if (status != PageLoadStatus.Loaded) return status;
        foreach (var (layer, active) in _sites)
        {
            if (key.Level < layer.Info.MinLevel || key.Level > layer.Info.MaxLevel || !active()) continue;
            bool present = layer.HasPage(key);
            while (layer.Errors.TryDequeue(out string? error)) warn(error);
            if (!present) continue;
            byte[] scratch = ArrayPool<byte>.Shared.Rent(PageLayout.PageBytes);
            try
            {
                if (layer.Load(key, scratch) == PageLoadStatus.Loaded)
                    Blend(rgba, scratch.AsSpan(0, PageLayout.PageBytes));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                warn($"Ignoring damaged site imagery {key}: {ex.Message}");
            }
            finally { ArrayPool<byte>.Shared.Return(scratch); }
        }
        return status;
    }

    public static void Blend(Span<byte> rgba, ReadOnlySpan<byte> correction)
    {
        for (int i = 0; i < correction.Length; i += 4)
        {
            int a = correction[i + 3];
            if (a == 0 || rgba[i + 3] == 0) continue;
            if (a == 255)
            {
                correction.Slice(i, 3).CopyTo(rgba[i..]);
                continue;
            }
            float w = a / 255f;
            for (int j = i; j < i + 3; j++)
                rgba[j] = LinearBlend.ToSrgb(LinearBlend.ToLinear[rgba[j]] * (1 - w) + LinearBlend.ToLinear[correction[j]] * w);
        }
    }

    public void Dispose()
    {
        foreach (var site in _sites) site.Layer.Dispose();
    }
}
