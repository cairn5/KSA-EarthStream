using System.Runtime.InteropServices;
using Brutal;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Core;
using EarthStream.Core.Clutter;
using KSA;
using KSA.Rendering;
using RenderCore;

namespace EarthStream.Clutter;

/// <summary>
/// The vegetation window's two images and the region directory, updated inside the frame's own command buffer with no
/// wait for the GPU and no new bindless handles (an update used to hold the main thread for 23 ms, 15 Dec).
/// </summary>
/// <remarks>
/// A new window is copied into the image the directory does not name, <see cref="Slices"/> bands over as many frames;
/// the frame of the last band also rewrites the directory, so a placement dispatch sees either the old window or the
/// complete new one. Staging is one slot per frame in flight, free again once the game has waited for that frame's fence.
/// All images live in SHADER_READ_ONLY between updates. Commands are recorded before the frame's clutter dispatches
/// (PlanetRenderer.OnPreRender prefix) on the same queue, so image barriers are all the ordering that is needed.
/// </remarks>
internal sealed class VegetationWindowGpu : IDisposable
{
    private const int Slices = 24;
    private const int DirectoryBytes = ClutterDirectory.Width * ClutterDirectory.Height * 16;

    private readonly GpuTextureSystem _textures;
    private readonly SimpleVkTexture[] _images = new SimpleVkTexture[2];
    private readonly int[] _handles = [-1, -1];
    private readonly BufferEx[] _staging;
    private readonly MappedMemory[] _memory;
    private readonly int _size;
    private readonly int _rowsPerSlice;
    private int _front;                 // the image the directory names (or named last)
    private int _nextRow;
    private ClutterMask? _incoming;
    private bool _disposed;

    /// <param name="size">Edge of the window, texels.</param>
    /// <param name="commandBuffer">The clutter renderer's build commands: submitted and waited for before any dispatch.</param>
    public VegetationWindowGpu(global::Core.Renderer renderer, GpuTextureSystem textures, int size, CommandBuffer commandBuffer)
    {
        _textures = textures;
        _size = size;
        _rowsPerSlice = (size + Slices - 1) / Slices;
        int frames = renderer.MaxFramesInFlight;
        _staging = new BufferEx[frames];
        _memory = new MappedMemory[frames];
        try
        {
            for (int i = 0; i < 2; i++)
            {
                _images[i] = new SimpleVkTexture($"EarthStream_ClutterVegetation{i}", renderer.Allocator, size, size, 1, VkFormat.R8G8UNorm, 1, 1,
                    cubeMap: false, VkImageUsageFlags.TransferDstBit | VkImageUsageFlags.SampledBit);
                // Never read before its first full copy: the directory does not name it until then.
                Barrier(commandBuffer, _images[i], VkImageLayout.Undefined, VkImageLayout.ShaderReadOnlyOptimal);
                _handles[i] = textures.BindTexture(_images[i].VkImageView, VkImageLayout.ShaderReadOnlyOptimal);
            }
            for (int i = 0; i < frames; i++)
            {
                _staging[i] = renderer.Allocator.CreateBuffer(new BufferEx.CreateInfo
                {
                    Name = $"EarthStream_VegetationStaging{i}",
                    BufferSize = ByteSize.Of(DirectoryBytes + (long)_rowsPerSlice * size * ClutterMask.Channels),
                    BufferUsage = VkBufferUsageFlags.TransferSrcBit,
                    AllocRequiredProperties = VkMemoryPropertyFlags.HostVisibleBit | VkMemoryPropertyFlags.HostCoherentBit,
                });
                _memory[i] = _staging[i].Map();
                _mapped = i + 1;
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private int _mapped;

    public long Bytes => 2L * _size * _size * ClutterMask.Channels;

    /// <summary>A window is on its way: its mask is still being read, so it must not be changed or reused.</summary>
    public bool Busy => _incoming != null;

    /// <summary>Starts copying a window (main thread; not while <see cref="Busy"/>).</summary>
    public void Begin(ClutterMask mask)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (mask.Width != _size || mask.Height != _size) throw new ArgumentException($"window {mask.Width}x{mask.Height}, expected {_size}x{_size}");
        if (Busy) throw new InvalidOperationException("a window is still being copied");
        _incoming = mask;
        _nextRow = 0;
    }

    public void Cancel() => _incoming = null;

    /// <summary>Copies the next band. True (once) when the window is complete: its mask, and the handle to name in the directory.</summary>
    public bool RecordSlice(CommandBuffer commandBuffer, int frameIndex, out ClutterMask mask, out int handle)
    {
        mask = null!;
        handle = -1;
        if (_incoming is not { } incoming) return false;
        int back = 1 - _front;
        SimpleVkTexture image = _images[back];
        int rows = Math.Min(_rowsPerSlice, _size - _nextRow), stride = _size * ClutterMask.Channels;
        incoming.Data.AsSpan(_nextRow * stride, rows * stride).CopyTo(_memory[frameIndex].AsSpan()[DirectoryBytes..]);
        Barrier(commandBuffer, image, _nextRow == 0 ? VkImageLayout.Undefined : VkImageLayout.ShaderReadOnlyOptimal, VkImageLayout.TransferDstOptimal);
        Copy(commandBuffer, frameIndex, DirectoryBytes, image, _nextRow, _size, rows);
        Barrier(commandBuffer, image, VkImageLayout.TransferDstOptimal, VkImageLayout.ShaderReadOnlyOptimal);
        _nextRow += rows;
        if (_nextRow < _size) return false;
        _front = back;
        _incoming = null;
        mask = incoming;
        handle = _handles[back];
        return true;
    }

    /// <summary>Rewrites the directory image in place (at most once per frame).</summary>
    public void RecordDirectory(CommandBuffer commandBuffer, int frameIndex, SimpleVkTexture directory, float[] texels)
    {
        MemoryMarshal.AsBytes(texels.AsSpan()).CopyTo(_memory[frameIndex].AsSpan());
        Barrier(commandBuffer, directory, VkImageLayout.ShaderReadOnlyOptimal, VkImageLayout.TransferDstOptimal);
        Copy(commandBuffer, frameIndex, 0, directory, 0, ClutterDirectory.Width, ClutterDirectory.Height);
        Barrier(commandBuffer, directory, VkImageLayout.TransferDstOptimal, VkImageLayout.ShaderReadOnlyOptimal);
    }

    private void Copy(CommandBuffer commandBuffer, int frameIndex, long offset, SimpleVkTexture image, int row, int width, int rows)
    {
        var region = new VkBufferImageCopy
        {
            BufferOffset = ByteSize.Of(offset),
            ImageSubresource = new VkImageSubresourceLayers { AspectMask = VkImageAspectFlags.ColorBit, MipLevel = 0, BaseArrayLayer = 0, LayerCount = 1 },
            ImageOffset = new VkOffset3D(0, row, 0),
            ImageExtent = new VkExtent3D(width, rows, 1),
        };
        commandBuffer.CopyBufferToImage(_staging[frameIndex].VkBuffer, image.VkImage, VkImageLayout.TransferDstOptimal, new ReadOnlySpan<VkBufferImageCopy>(in region));
    }

    private static void Barrier(CommandBuffer commandBuffer, SimpleVkTexture image, VkImageLayout from, VkImageLayout to)
    {
        bool toCopy = to == VkImageLayout.TransferDstOptimal;
        var barrier = new VkImageMemoryBarrier
        {
            SrcAccessMask = toCopy || from == VkImageLayout.Undefined ? VkAccessFlags.None : VkAccessFlags.TransferWriteBit,
            DstAccessMask = toCopy ? VkAccessFlags.TransferWriteBit : VkAccessFlags.ShaderReadBit,
            OldLayout = from,
            NewLayout = to,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Image = image.VkImage,
            SubresourceRange = new VkImageSubresourceRange { AspectMask = VkImageAspectFlags.ColorBit, BaseMipLevel = 0, LevelCount = 1, BaseArrayLayer = 0, LayerCount = 1 },
        };
        // Both directions wait for earlier copies too: consecutive bands write the same image.
        VkPipelineStageFlags stages = VkPipelineStageFlags.ComputeShaderBit | VkPipelineStageFlags.FragmentShaderBit | VkPipelineStageFlags.TransferBit;
        commandBuffer.PipelineBarrier(stages, stages, VkDependencyFlags.None, default, default, new ReadOnlySpan<VkImageMemoryBarrier>(in barrier));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _incoming = null;
        for (int i = 0; i < 2; i++)
            if (_images[i] is { } image) RetiredResourceQueue.Retire(image, _handles[i] >= 0 ? _textures : null, _handles[i]);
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
