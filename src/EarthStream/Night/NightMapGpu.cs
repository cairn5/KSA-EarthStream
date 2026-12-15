using Brutal;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Core;
using EarthStream.Core.Night;
using KSA;
using KSA.Rendering;
using RenderCore;

namespace EarthStream.Night;

/// <summary>
/// NASA's night map on the GPU: one grey 2048 px image a level (<see cref="NightWindow"/>), filled tile by tile in the
/// frame's own command buffer. GENERAL layout throughout, as the page pool.
/// </summary>
internal sealed class NightMapGpu : IDisposable
{
    /// <summary>Tiles copied in one frame at most: one row or column, 1 MB.</summary>
    public const int TilesPerFrame = NightWindow.TilesPerEdge;

    private const int TileBytes = NightWindow.TileSize * NightWindow.TileSize;

    private readonly GpuTextureSystem _textures;
    private readonly SimpleVkTexture _image;
    private readonly BufferEx[] _staging;
    private readonly MappedMemory[] _memory;
    private readonly VkBufferImageCopy[] _regions = new VkBufferImageCopy[TilesPerFrame];
    private int _mapped;
    private bool _ready, _disposed;

    public int Handle { get; } = -1;

    public NightMapGpu(global::Core.Renderer renderer, GpuTextureSystem textures)
    {
        _textures = textures;
        int frames = renderer.MaxFramesInFlight;
        _staging = new BufferEx[frames];
        _memory = new MappedMemory[frames];
        _image = new SimpleVkTexture("EarthStream_NightMap", renderer.Allocator, NightWindow.Size, NightWindow.Size, 1, VkFormat.R8UNorm, 1,
            NightWindow.Levels, cubeMap: false, VkImageUsageFlags.TransferDstBit | VkImageUsageFlags.SampledBit);
        try
        {
            for (int i = 0; i < frames; i++)
            {
                _staging[i] = renderer.Allocator.CreateBuffer(new BufferEx.CreateInfo
                {
                    Name = $"EarthStream_NightStaging{i}",
                    BufferSize = ByteSize.Of((long)TilesPerFrame * TileBytes),
                    BufferUsage = VkBufferUsageFlags.TransferSrcBit,
                    AllocRequiredProperties = VkMemoryPropertyFlags.HostVisibleBit | VkMemoryPropertyFlags.HostCoherentBit,
                });
                _memory[i] = _staging[i].Map();
                _mapped = i + 1;
            }
            Handle = textures.BindTexture(_image.VkImageView, VkImageLayout.General);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Copies up to <see cref="TilesPerFrame"/> tiles of one level; null texels are black. Once per frame.</summary>
    public void Record(CommandBuffer commandBuffer, int frameIndex, int level, ReadOnlySpan<(int X, int Y, byte[]? Texels)> tiles)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (tiles.Length == 0) return;
        Span<byte> staging = _memory[frameIndex].AsSpan();
        for (int i = 0; i < tiles.Length; i++)
        {
            Span<byte> to = staging.Slice(i * TileBytes, TileBytes);
            if (tiles[i].Texels is { } texels) texels.CopyTo(to);
            else to.Clear();
            var (x, y) = NightWindow.Place(tiles[i].X, tiles[i].Y);
            _regions[i] = new VkBufferImageCopy
            {
                BufferOffset = ByteSize.Of((long)i * TileBytes),
                ImageSubresource = new VkImageSubresourceLayers
                {
                    AspectMask = VkImageAspectFlags.ColorBit, MipLevel = 0, BaseArrayLayer = level - NightWindow.MinLevel, LayerCount = 1,
                },
                ImageOffset = new VkOffset3D(x * NightWindow.TileSize, y * NightWindow.TileSize, 0),
                ImageExtent = new VkExtent3D(NightWindow.TileSize, NightWindow.TileSize, 1),
            };
        }
        // Earlier frames may still be reading the image; the first time it also leaves the undefined layout.
        Barrier(commandBuffer, _ready ? VkImageLayout.General : VkImageLayout.Undefined, toCopy: true);
        _ready = true;
        commandBuffer.CopyBufferToImage(_staging[frameIndex].VkBuffer, _image.VkImage, VkImageLayout.General, _regions.AsSpan(0, tiles.Length));
        Barrier(commandBuffer, VkImageLayout.General, toCopy: false);
    }

    private void Barrier(CommandBuffer commandBuffer, VkImageLayout from, bool toCopy)
    {
        var barrier = new VkImageMemoryBarrier
        {
            SrcAccessMask = from == VkImageLayout.Undefined ? VkAccessFlags.None : VkAccessFlags.TransferWriteBit,
            DstAccessMask = toCopy ? VkAccessFlags.TransferWriteBit : VkAccessFlags.ShaderReadBit,
            OldLayout = from,
            NewLayout = VkImageLayout.General,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Image = _image.VkImage,
            SubresourceRange = new VkImageSubresourceRange
            {
                AspectMask = VkImageAspectFlags.ColorBit, BaseMipLevel = 0, LevelCount = 1, BaseArrayLayer = 0, LayerCount = NightWindow.Levels,
            },
        };
        const VkPipelineStageFlags stages = VkPipelineStageFlags.FragmentShaderBit | VkPipelineStageFlags.TransferBit;
        commandBuffer.PipelineBarrier(stages, stages, VkDependencyFlags.None, default, default, new ReadOnlySpan<VkImageMemoryBarrier>(in barrier));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RetiredResourceQueue.Retire(_image, Handle >= 0 ? _textures : null, Handle);
        if (_mapped > 0) RetiredResourceQueue.Retire(new StagingRelease(_staging, _memory, _mapped));
    }

    private sealed class StagingRelease(BufferEx[] buffers, MappedMemory[] memory, int count) : IDisposable
    {
        public void Dispose()
        {
            for (int i = 0; i < count; i++)
            {
                memory[i].Unmap();
                buffers[i].Dispose();
            }
        }
    }
}
