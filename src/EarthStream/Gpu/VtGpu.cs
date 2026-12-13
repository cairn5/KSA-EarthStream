using Brutal;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Core;
using EarthStream.Core;
using EarthStream.Core.Residency;
using EarthStream.Streaming;
using KSA;
using KSA.Rendering;
using RenderCore;

namespace EarthStream.Gpu;

/// <summary>
/// The virtual texture's GPU side: the page pool, the indirection tables, a staging ring and the per-frame copies.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Pool:</b> one R8G8B8A8_SRGB 2D array, 256² per layer, <see cref="PoolMips"/> mips, one layer per pool
/// slot. sRGB like Core's Earth_Diffuse (BC7_SRGB), so the shader gets linear albedo from both. The mips are
/// blitted on the GPU from each uploaded page; the 8-texel gutter halves per mip, so four mips keep at least one
/// gutter texel for bilinear filtering.</item>
/// <item><b>Tables:</b> one R32_UINT 2D array, 64² per layer, one layer per clip-stack table (42).</item>
/// <item>Both are created once per process in GENERAL layout (like the game's SparseCubeMap) and registered in the
/// bindless library with <c>GpuTextureSystem.BindTexture</c>. No sampler is added: the shader uses the planet's
/// own linear-repeat (aniso 8) and point samplers (research 01 hook #5).</item>
/// <item><b>Uploads:</b> recorded into the frame's command buffer from the PlanetRenderer.OnPreRender prefix, so
/// they land before any planet draw and before ground-clutter compute (research 01 hook #6). One staging buffer
/// per frame in flight; the renderer waits for that frame's fence before recording it again, so the slot is free.</item>
/// </list>
/// </remarks>
internal sealed class VtGpu : IDisposable
{
    public const int PoolMips = 4;
    private const VkFormat PoolFormat = VkFormat.R8G8B8A8SRGB;
    private const VkFormat TableFormat = VkFormat.R32UInt;

    private readonly Renderer _renderer;
    private readonly GpuTextureSystem _textures;
    private readonly SimpleVkTexture _pool;
    private readonly SimpleVkTexture _tables;
    private readonly BufferEx[] _staging;
    private readonly MappedMemory[] _stagingMemory;
    private readonly int _uploadsPerFrame;
    private readonly long _tableStagingOffset;
    private readonly VkBufferImageCopy[] _pageRegions;
    private readonly VkImageBlit[] _blitRegions;
    private readonly VkBufferImageCopy[] _tableRegions = new VkBufferImageCopy[ClipStack.TableCount];
    private bool _initialised;
    private bool _disposed;

    public int PoolHandle { get; }
    public int TableHandle { get; }
    public int SlotCount { get; }
    public long PoolBytes { get; }

    /// <summary>Pages and table layers copied so far (stats).</summary>
    public long PagesUploaded { get; private set; }
    public long TablesUploaded { get; private set; }

    public VtGpu(Renderer renderer, GpuTextureSystem textures, int slotCount, int uploadsPerFrame)
    {
        _renderer = renderer;
        _textures = textures;
        SlotCount = slotCount;
        _uploadsPerFrame = uploadsPerFrame;
        _pageRegions = new VkBufferImageCopy[uploadsPerFrame];
        _blitRegions = new VkImageBlit[uploadsPerFrame];

        const VkImageUsageFlags usage = VkImageUsageFlags.TransferSrcBit | VkImageUsageFlags.TransferDstBit | VkImageUsageFlags.SampledBit;
        _pool = new SimpleVkTexture("EarthStream_PagePool", renderer.Allocator, PageLayout.PageSize, PageLayout.PageSize, 1,
            PoolFormat, PoolMips, slotCount, cubeMap: false, usage);
        _tables = new SimpleVkTexture("EarthStream_PageTables", renderer.Allocator, ClipStack.TableSize, ClipStack.TableSize, 1,
            TableFormat, 1, ClipStack.TableCount, cubeMap: false, VkImageUsageFlags.TransferDstBit | VkImageUsageFlags.SampledBit);
        PoolBytes = (long)renderer.Device.GetImageMemoryRequirements(_pool.VkImage).Size.Bytes;

        // Pages first, then every table layer: the first frame uploads all 42 (zeros included), later frames fewer.
        _tableStagingOffset = (long)uploadsPerFrame * PageLayout.PageBytes;
        long stagingBytes = _tableStagingOffset + (long)ClipStack.TableCount * ClipStack.BytesPerTable;
        int frames = renderer.MaxFramesInFlight;
        _staging = new BufferEx[frames];
        _stagingMemory = new MappedMemory[frames];
        for (int i = 0; i < frames; i++)
        {
            string name = $"EarthStream_Staging{i}";
            _staging[i] = renderer.Allocator.CreateBuffer(new BufferEx.CreateInfo
            {
                Name = name,
                BufferSize = ByteSize.Of(stagingBytes),
                BufferUsage = VkBufferUsageFlags.TransferSrcBit,
                AllocRequiredProperties = VkMemoryPropertyFlags.HostVisibleBit | VkMemoryPropertyFlags.HostCoherentBit,
            });
            renderer.Device.SetDebugName(_staging[i].VkBuffer, name);
            _stagingMemory[i] = _staging[i].Map();
        }

        PoolHandle = textures.BindTexture(_pool.VkImageView, VkImageLayout.General);
        TableHandle = textures.BindTexture(_tables.VkImageView, VkImageLayout.General);
    }

    /// <summary>
    /// Records this frame's work: on the first call the layout transition, then the page copies and their mip
    /// chain, then the dirty tables. Releases every uploaded page's CPU buffer. Returns false if there was nothing
    /// to do (no commands recorded).
    /// </summary>
    public bool Record(CommandBuffer commandBuffer, int frameIndex, FrameUpdate update, ClipStack clip)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_initialised)
        {
            TransitionToGeneral(commandBuffer);
            _initialised = true;
        }

        Span<byte> staging = _stagingMemory[frameIndex].AsSpan();
        int pages = StagePages(update, staging);
        int tables = StageTables(clip, staging);
        if (pages == 0 && tables == 0)
            return false;

        VkBuffer buffer = _staging[frameIndex].VkBuffer;

        // Write after read: the previous frames sampled these images; write after write: their copies.
        GlobalBarrier(commandBuffer,
            VkPipelineStageFlags.FragmentShaderBit | VkPipelineStageFlags.ComputeShaderBit | VkPipelineStageFlags.TransferBit,
            VkAccessFlags.TransferWriteBit,
            VkPipelineStageFlags.TransferBit,
            VkAccessFlags.TransferWriteBit | VkAccessFlags.TransferReadBit);

        if (pages > 0)
        {
            commandBuffer.CopyBufferToImage(buffer, _pool.VkImage, VkImageLayout.General, _pageRegions.AsSpan(0, pages));
            for (int mip = 1; mip < PoolMips; mip++)
            {
                // Mip m - 1 was just written; the blit reads it.
                GlobalBarrier(commandBuffer, VkPipelineStageFlags.TransferBit, VkAccessFlags.TransferWriteBit,
                    VkPipelineStageFlags.TransferBit, VkAccessFlags.TransferReadBit | VkAccessFlags.TransferWriteBit);
                FillBlitRegions(mip, pages);
                commandBuffer.BlitImage(_pool.VkImage, VkImageLayout.General, _pool.VkImage, VkImageLayout.General,
                    _blitRegions.AsSpan(0, pages), VkFilter.Linear);
            }
            PagesUploaded += pages;
        }
        if (tables > 0)
        {
            commandBuffer.CopyBufferToImage(buffer, _tables.VkImage, VkImageLayout.General, _tableRegions.AsSpan(0, tables));
            TablesUploaded += tables;
        }

        GlobalBarrier(commandBuffer, VkPipelineStageFlags.TransferBit, VkAccessFlags.TransferWriteBit,
            VkPipelineStageFlags.FragmentShaderBit | VkPipelineStageFlags.ComputeShaderBit, VkAccessFlags.ShaderReadBit);
        return true;
    }

    /// <summary>Copies the frame's pages into staging and fills the copy regions. Every page is released.</summary>
    private int StagePages(FrameUpdate update, Span<byte> staging)
    {
        int count = 0;
        foreach (PageUpload upload in update.Uploads)
        {
            try
            {
                ReadOnlySpan<byte> rgba = upload.Page.Rgba;
                if (count >= _uploadsPerFrame || rgba.Length < PageLayout.PageBytes || (uint)upload.Slot >= (uint)SlotCount)
                {
                    // Cannot happen with consistent settings; the slot keeps stale texels, so log it loudly once.
                    Log.WarnOnce("vt-upload-skip", $"page {upload.Key} for slot {upload.Slot} skipped (budget {_uploadsPerFrame}, pool {SlotCount}).");
                    continue;
                }
                long offset = (long)count * PageLayout.PageBytes;
                rgba[..PageLayout.PageBytes].CopyTo(staging.Slice((int)offset, PageLayout.PageBytes));
                _pageRegions[count] = new VkBufferImageCopy
                {
                    BufferOffset = ByteSize.Of(offset),
                    ImageSubresource = new VkImageSubresourceLayers
                    {
                        AspectMask = VkImageAspectFlags.ColorBit,
                        MipLevel = 0,
                        BaseArrayLayer = upload.Slot,
                        LayerCount = 1,
                    },
                    ImageOffset = new VkOffset3D(0, 0, 0),
                    ImageExtent = new VkExtent3D(PageLayout.PageSize, PageLayout.PageSize, 1),
                };
                count++;
            }
            finally
            {
                upload.Page.Release();
            }
        }
        return count;
    }

    private int StageTables(ClipStack clip, Span<byte> staging)
    {
        int count = 0;
        for (int t = 0; t < ClipStack.TableCount; t++)
        {
            if (!clip.IsDirty(t))
                continue;
            long offset = _tableStagingOffset + (long)count * ClipStack.BytesPerTable;
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(clip.Table(t))
                .CopyTo(staging.Slice((int)offset, ClipStack.BytesPerTable));
            _tableRegions[count] = new VkBufferImageCopy
            {
                BufferOffset = ByteSize.Of(offset),
                ImageSubresource = new VkImageSubresourceLayers
                {
                    AspectMask = VkImageAspectFlags.ColorBit,
                    MipLevel = 0,
                    BaseArrayLayer = t,
                    LayerCount = 1,
                },
                ImageOffset = new VkOffset3D(0, 0, 0),
                ImageExtent = new VkExtent3D(ClipStack.TableSize, ClipStack.TableSize, 1),
            };
            clip.ClearDirty(t);
            count++;
        }
        return count;
    }

    /// <summary>Mip m of each uploaded layer from mip m - 1, linear filtered (in linear light: the format is sRGB).</summary>
    private void FillBlitRegions(int mip, int pages)
    {
        int src = PageLayout.PageSize >> (mip - 1), dst = PageLayout.PageSize >> mip;
        for (int i = 0; i < pages; i++)
        {
            int layer = _pageRegions[i].ImageSubresource.BaseArrayLayer;
            var blit = new VkImageBlit
            {
                SrcSubresource = new VkImageSubresourceLayers { AspectMask = VkImageAspectFlags.ColorBit, MipLevel = mip - 1, BaseArrayLayer = layer, LayerCount = 1 },
                DstSubresource = new VkImageSubresourceLayers { AspectMask = VkImageAspectFlags.ColorBit, MipLevel = mip, BaseArrayLayer = layer, LayerCount = 1 },
            };
            blit.SrcOffsets[0] = new VkOffset3D(0, 0, 0);
            blit.SrcOffsets[1] = new VkOffset3D(src, src, 1);
            blit.DstOffsets[0] = new VkOffset3D(0, 0, 0);
            blit.DstOffsets[1] = new VkOffset3D(dst, dst, 1);
            _blitRegions[i] = blit;
        }
    }

    private void TransitionToGeneral(CommandBuffer commandBuffer)
    {
        Span<VkImageMemoryBarrier> barriers = stackalloc VkImageMemoryBarrier[2];
        barriers[0] = ToGeneral(_pool);
        barriers[1] = ToGeneral(_tables);
        commandBuffer.PipelineBarrier(VkPipelineStageFlags.TopOfPipeBit, VkPipelineStageFlags.TransferBit,
            VkDependencyFlags.None, default, default, barriers);

        static VkImageMemoryBarrier ToGeneral(SimpleVkTexture texture) => new()
        {
            SrcAccessMask = VkAccessFlags.None,
            DstAccessMask = VkAccessFlags.TransferWriteBit | VkAccessFlags.TransferReadBit,
            OldLayout = VkImageLayout.Undefined,
            NewLayout = VkImageLayout.General,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Image = texture.VkImage,
            SubresourceRange = new VkImageSubresourceRange
            {
                AspectMask = VkImageAspectFlags.ColorBit,
                BaseMipLevel = 0,
                LevelCount = texture.MipMapCount,
                BaseArrayLayer = 0,
                LayerCount = texture.ArrayLayerCount,
            },
        };
    }

    /// <summary>The images stay in GENERAL, so plain memory barriers order the copies against the shaders.</summary>
    private static void GlobalBarrier(CommandBuffer commandBuffer, VkPipelineStageFlags srcStage, VkAccessFlags srcAccess,
        VkPipelineStageFlags dstStage, VkAccessFlags dstAccess)
    {
        var barrier = new VkMemoryBarrier { SrcAccessMask = srcAccess, DstAccessMask = dstAccess };
        commandBuffer.PipelineBarrier(srcStage, dstStage, VkDependencyFlags.None,
            new ReadOnlySpan<VkMemoryBarrier>(in barrier), default, default);
    }

    /// <summary>
    /// Hands everything to the game's retire queue, which frees it once no frame in flight can still use it,
    /// and releases the bindless handles with it.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        RetiredResourceQueue.Retire(_pool, _textures, PoolHandle);
        RetiredResourceQueue.Retire(_tables, _textures, TableHandle);
        RetiredResourceQueue.Retire(new StagingRelease(_staging, _stagingMemory));
    }

    /// <summary>Unmaps and frees the staging ring when the retire queue gets to it.</summary>
    private sealed class StagingRelease(BufferEx[] buffers, MappedMemory[] memory) : IDisposable
    {
        public void Dispose()
        {
            for (int i = 0; i < buffers.Length; i++)
            {
                memory[i].Unmap();
                buffers[i].Dispose();
            }
        }
    }
}
