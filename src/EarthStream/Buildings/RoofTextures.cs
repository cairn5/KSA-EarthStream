using System.Diagnostics;
using Brutal;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Core;
using EarthStream.Bake.Cache;
using EarthStream.Bake.Layers;
using EarthStream.Bake.Maps;
using EarthStream.Bake.Schedule;
using EarthStream.Core;
using EarthStream.Core.Buildings;
using EarthStream.Core.Packs;
using EarthStream.OnDemand;
using KSA;
using KSA.Rendering;
using RenderCore;

namespace EarthStream.Buildings;

/// <summary>
/// The aerial photo for the roofs of on-demand buildings: one compressed texture a map tile, finer for the tiles near the
/// camera, made from photo pages the ground has already fetched.
/// </summary>
/// <remarks>
/// Main thread, except the painting. One texture is painted and copied at a time, in working memory that is kept. A tile
/// with no photo has no texture, and its roofs keep their palette colours. A tile's texture stays as long as the tile is
/// wanted, so a block drawn with it never loses it; when more or finer photo has arrived the texture is painted again and
/// replaced whole.
/// </remarks>
internal static class RoofTextures
{
    private const int NearSize = 2048, FarSize = 512, MaxNear = 12, MaxFar = 160;
    private const double NearM = 2000, FarAgainM = 2400, MinCoverage = 0.1, BetterBy = 0.08;
    private const int SliceBytes = 1 << 20;
    private static readonly TimeSpan LookAgain = TimeSpan.FromSeconds(8);

    private sealed class Tile
    {
        public bool Wanted, Near;
        public double Distance;
        public Image? Shown;
        public double Coverage;     // of what is shown
        public long NotBefore;
    }

    /// <summary>An image and its handle; made once, used again for other tiles.</summary>
    private sealed class Image(SimpleVkTexture texture, int handle, int size)
    {
        public readonly SimpleVkTexture Texture = texture;
        public readonly int Handle = handle, Size = size;
        public bool Written;
        public long FreedAt;
    }

    private sealed record Job((int X, int Y) Key, int Size, Task<double> Paint); // result: coverage, or -1 = nothing better

    private static readonly Dictionary<(int X, int Y), Tile> Tiles = [];
    private static readonly List<Image> Free = [];
    private static readonly List<Image> All = [];
    private static readonly RoofPainter Painter = new();
    private static byte[] _bytes = [];          // the job's compressed texture
    private static Job? _job;
    private static (Tile Tile, Image Image, double Coverage)? _copy;
    private static int _level, _row;            // of the copy: the next row of blocks
    private static int _at;                     // of the copy: first byte of the level
    private static BufferEx[]? _staging;
    private static MappedMemory[]? _memory;
    private static long _frame;

    public static bool On { get; set; }

    /// <summary>Every tile has been looked at once and no texture is on its way. Later looks for better photos do not count.</summary>
    public static bool Settled => !On || (_copy == null && Tiles.Values.All(t => t.NotBefore != 0));

    public static string Status => $"{Tiles.Values.Count(t => t.Shown != null)} of {Tiles.Count} tiles with photo roofs";

    /// <summary>The bindless handle of a tile's photo; -1 = it has none (yet).</summary>
    public static int Handle(int x, int y) => On && Tiles.TryGetValue((x, y), out Tile? t) && t.Shown is { } image ? image.Handle : -1;

    /// <summary>The tiles in reach, with their distances. A tile left out gives its texture back.</summary>
    public static void Want(IEnumerable<((int X, int Y) Key, double Distance)> tiles)
    {
        foreach (Tile t in Tiles.Values) t.Wanted = false;
        foreach (var (key, distance) in tiles)
        {
            if (!Tiles.TryGetValue(key, out Tile? t)) Tiles[key] = t = new Tile();
            (t.Wanted, t.Distance) = (true, distance);
        }
        foreach (var (key, t) in Tiles.Where(p => !p.Value.Wanted).ToList())
        {
            if (_copy is { } copy && copy.Tile == t) continue; // once it is done
            Release(t);
            Tiles.Remove(key);
        }
        int near = 0;
        foreach (Tile t in Tiles.Values.OrderBy(t => t.Distance))
            t.Near = t.Distance < (t.Near ? FarAgainM : NearM) && near++ < MaxNear;
    }

    private static void Release(Tile t)
    {
        if (t.Shown is not { } image) return;
        image.FreedAt = _frame;
        Free.Add(image);
        t.Shown = null;
    }

    /// <summary>Takes a finished texture and starts the next: nearest first, tiles without one before better ones.</summary>
    /// <param name="begin">False while the camera races past.</param>
    public static void Pump(CityTiles maps, bool begin)
    {
        if (!On) return;
        if (_job is { } job)
        {
            if (!job.Paint.IsCompleted) return;
            _job = null;
            if (!Tiles.TryGetValue(job.Key, out Tile? done)) return;
            done.NotBefore = Stopwatch.GetTimestamp() + (long)(LookAgain.TotalSeconds * Stopwatch.Frequency);
            if (!job.Paint.IsCompletedSuccessfully)
            {
                if (job.Paint.Exception?.InnerException is { } ex and not (Bake.SourceUnavailableException or OperationCanceledException or ObjectDisposedException))
                    Log.WarnOnce("roof-paint", $"City: a roof photo could not be painted: {ex}");
                return;
            }
            if (job.Paint.Result < 0) return;
            if (Take(job.Size) is not { } image) return; // as many as there may be
            _copy = (done, image, job.Paint.Result);
            (_level, _row, _at) = (0, 0, 0);
            return;
        }
        if (_copy != null || Tiles.Count == 0 || !begin) return;
        long now = Stopwatch.GetTimestamp();
        var next = Tiles.Where(t => t.Value.NotBefore <= now)
            .OrderBy(t => t.Value.Shown == null ? 0 : t.Value.Near && t.Value.Shown.Size != NearSize ? 1 : 2).ThenBy(t => t.Value.NotBefore / Stopwatch.Frequency)
            .ThenBy(t => t.Value.Distance).FirstOrDefault();
        if (next.Value is not { } tile) return;
        Start(maps, next.Key, tile);
    }

    private static void Start(CityTiles maps, (int X, int Y) key, Tile tile)
    {
        int size = tile.Near ? NearSize : FarSize;
        // Coverage counts levels, and the two sizes want different ones: only like is compared with like.
        double have = tile.Shown?.Size == size ? tile.Coverage + BetterBy : MinCoverage;
        OnDemandCache cache = OnDemandRuntime.Cache!;
        IOnDemandLayer[] layers = [.. OnDemandRuntime.Sources.Select(s => s.Layer)];
        var photos = new CachePhotos(cache.Pages, layers);
        var colours = new PhotoColours(cache.Pages, layers);
        if (_bytes.Length == 0) _bytes = new byte[Bc1.ChainBytes(NearSize)];
        var done = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = BakeThreads.Shared.Run(async () =>
        {
            try
            {
                using var mine = colours;
                double coverage = photos.Any ? RoofPainter.Coverage(key.X, key.Y, size, photos) : 0;
                if (coverage < have)
                {
                    done.SetResult(-1);
                    return;
                }
                var buildings = await maps.BuildingsAsync(key.X, key.Y, url => cache.OpenSource(MapTiles.CacheGroup, url), CancellationToken.None);
                Painter.Paint(key.X, key.Y, size, buildings, colours.RoofCell, photos, _bytes);
                done.SetResult(coverage);
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        });
        _job = new Job(key, size, done.Task);
    }

    /// <summary>An image no frame in flight reads any more, or a new one; null when there are enough.</summary>
    private static Image? Take(int size)
    {
        global::Core.Renderer renderer = Program.GetRenderer()!;
        int old = Free.FindIndex(i => i.Size == size && _frame - i.FreedAt > renderer.MaxFramesInFlight + 1);
        if (old >= 0)
        {
            Image again = Free[old];
            Free.RemoveAt(old);
            return again;
        }
        // Two more than may be shown: a texture being replaced, and one on its way back.
        if (All.Count(i => i.Size == size) >= (size == NearSize ? MaxNear : MaxFar) + 2) return null;
        var texture = new SimpleVkTexture($"EarthStream_Roofs{All.Count}", renderer.Allocator, size, size, 1, VkFormat.Bc1RGBUNormBlock,
            Bc1.MipCount(size), 1, cubeMap: false, VkImageUsageFlags.TransferDstBit | VkImageUsageFlags.SampledBit);
        int handle;
        try
        {
            handle = Program.Instance.TextureSystem.BindTexture(texture.VkImageView, VkImageLayout.General);
        }
        catch
        {
            texture.Dispose(); // never used by a frame
            throw;
        }
        var image = new Image(texture, handle, size);
        All.Add(image);
        return image;
    }

    // ---- copying (MeshArena's frame hook, outside any render pass) ----

    public static void Record(CommandBuffer commandBuffer, int frameIndex)
    {
        _frame++;
        if (_copy is not { } copy) return;
        EnsureStaging();
        Span<byte> room = _memory![frameIndex].AsSpan();
        Barrier(commandBuffer, copy.Image, toCopy: true, fresh: _level == 0 && _row == 0);
        int used = 0, levels = Bc1.MipCount(copy.Image.Size);
        while (_level < levels)
        {
            int size = copy.Image.Size >> _level, blocks = Math.Max(1, (size + 3) / 4), rowBytes = blocks * 8;
            int rows = Math.Min(blocks - _row, (SliceBytes - used) / rowBytes);
            if (rows == 0) break;
            _bytes.AsSpan(_at + _row * rowBytes, rows * rowBytes).CopyTo(room[used..]);
            commandBuffer.CopyBufferToImage(_staging![frameIndex].VkBuffer, copy.Image.Texture.VkImage, VkImageLayout.General,
                [new VkBufferImageCopy
                {
                    BufferOffset = ByteSize.Of(used),
                    ImageSubresource = new VkImageSubresourceLayers { AspectMask = VkImageAspectFlags.ColorBit, MipLevel = _level, BaseArrayLayer = 0, LayerCount = 1 },
                    ImageOffset = new VkOffset3D(0, _row * 4, 0),
                    ImageExtent = new VkExtent3D(size, Math.Min(size - _row * 4, rows * 4), 1),
                }]);
            used += rows * rowBytes;
            _row += rows;
            if (_row < blocks) break;
            _at += blocks * rowBytes;
            _row = 0;
            _level++;
        }
        Barrier(commandBuffer, copy.Image, toCopy: false, fresh: false);
        if (_level < levels) return;
        // Instances of this frame were added before this hook; from the next frame the new texture is drawn.
        _copy = null;
        Release(copy.Tile);
        (copy.Tile.Shown, copy.Tile.Coverage) = (copy.Image, copy.Coverage);
    }

    private static void Barrier(CommandBuffer commandBuffer, Image image, bool toCopy, bool fresh)
    {
        var barrier = new VkImageMemoryBarrier
        {
            SrcAccessMask = fresh && !image.Written ? VkAccessFlags.None : VkAccessFlags.TransferWriteBit,
            DstAccessMask = toCopy ? VkAccessFlags.TransferWriteBit : VkAccessFlags.ShaderReadBit,
            OldLayout = fresh && !image.Written ? VkImageLayout.Undefined : VkImageLayout.General,
            NewLayout = VkImageLayout.General,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Image = image.Texture.VkImage,
            SubresourceRange = new VkImageSubresourceRange
            {
                AspectMask = VkImageAspectFlags.ColorBit, BaseMipLevel = 0, LevelCount = Bc1.MipCount(image.Size), BaseArrayLayer = 0, LayerCount = 1,
            },
        };
        if (toCopy) image.Written = true;
        const VkPipelineStageFlags stages = VkPipelineStageFlags.FragmentShaderBit | VkPipelineStageFlags.TransferBit;
        commandBuffer.PipelineBarrier(stages, stages, VkDependencyFlags.None, default, default, new ReadOnlySpan<VkImageMemoryBarrier>(in barrier));
    }

    private static void EnsureStaging()
    {
        if (_staging != null) return;
        global::Core.Renderer renderer = Program.GetRenderer()!;
        var buffers = new BufferEx[renderer.MaxFramesInFlight];
        var memory = new MappedMemory[buffers.Length];
        for (int i = 0; i < buffers.Length; i++)
        {
            buffers[i] = renderer.Allocator.CreateBuffer(new BufferEx.CreateInfo
            {
                Name = $"EarthStream_RoofStaging{i}",
                BufferSize = ByteSize.Of(SliceBytes),
                BufferUsage = VkBufferUsageFlags.TransferSrcBit,
                AllocRequiredProperties = VkMemoryPropertyFlags.HostVisibleBit | VkMemoryPropertyFlags.HostCoherentBit,
            });
            memory[i] = buffers[i].Map();
        }
        (_staging, _memory) = (buffers, memory);
    }

    /// <summary>The aerial layers' pages in the cache, the first layer that has one winning.</summary>
    private sealed class CachePhotos(PageCache pages, IOnDemandLayer[] all) : IRoofPhotos
    {
        private readonly IOnDemandLayer[] _layers = [.. all.Where(l => l.CacheGroup == "aerials").OrderByDescending(l => l.Priority)];

        public bool Any => _layers.Length > 0;
        public int MaxLevel => Math.Min(16, _layers.Max(l => l.MaxLevel));
        public int MinLevel => Math.Min(MaxLevel, Math.Max(13, _layers.Min(l => l.MinLevel)));

        public bool Has(PageKey key) => _layers.Any(l => pages.Contains(l.Name, key));

        public bool Read(PageKey key, byte[] rgba)
        {
            foreach (IOnDemandLayer layer in _layers)
            {
                if (pages.TryGet(layer.Name, key, layer.BakeVersion, out var page) != PageCacheStatus.Hit) continue;
                try
                {
                    PackFormat.DecodeBlob(page.Blob, page.IsConstant, rgba);
                    return true;
                }
                catch (InvalidDataException) { }
            }
            return false;
        }
    }
}
