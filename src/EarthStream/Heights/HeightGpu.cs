using Brutal;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Core;
using EarthStream.Core.Heights;
using KSA;
using KSA.Rendering;
using RenderCore;

namespace EarthStream.Heights;

/// <summary>
/// The height atlas on the GPU (research 09 §1.4): one R8G8B8A8_UNORM image of 4096 x 3072, 12 tiles of 1024², kept
/// in SHADER_READ_ONLY_OPTIMAL between uploads because that is the layout the planet renderer names when it binds
/// the modifier textures (KSAsource 189915-189939) and the layout it is registered with in the bindless library.
/// </summary>
/// <remarks>
/// A new Vulkan image holds undefined texels, and the shaders take a missing header magic as "stock". So the first
/// recorded frame clears the whole image to zero before anything else; until that command buffer runs, nothing of
/// ours is armed and the entry's amplitude-0 decal path is all the stock pipelines can reach.
/// </remarks>
internal sealed class HeightGpu : IDisposable
{
    /// <summary>Most tiles copied per frame (research 09 §4.3: 8 MiB plus the header row).</summary>
    public const int TilesPerFrame = 2;

    private const VkFormat AtlasFormat = VkFormat.R8G8B8A8UNorm;
    private const long HeaderStagingOffset = (long)TilesPerFrame * ClipmapLayout.TileBytes;
    private const long SurveyOffset = HeaderStagingOffset + ClipmapLayout.HeaderRowBytes;
    private const long StagingBytes = SurveyOffset + CapeRelief.Width * CapeRelief.Width * 4;
    private bool _surveyUploaded;

    private readonly GpuTextureSystem _textures;
    private readonly SimpleVkTexture _atlas;
    private readonly BufferEx?[] _staging;
    private readonly MappedMemory[] _stagingMemory;
    private readonly StagingRelease _stagingRelease;
    private readonly VkBufferImageCopy[] _regions = new VkBufferImageCopy[TilesPerFrame + 2];
    private bool _cleared;
    private bool _disposed;

    public VkImageView View => _atlas.VkImageView;

    /// <summary>Bindless handle for Ocean.frag's globalTextures[] (research 09 §5.4).</summary>
    public int Handle { get; }

    public long TilesUploaded { get; private set; }
    public long HeadersUploaded { get; private set; }

    /// <summary>True once the clear has been recorded: from then on the image has defined, zero-or-ours content.</summary>
    public bool Cleared => _cleared;

    public HeightGpu(Renderer renderer, GpuTextureSystem textures)
    {
        _textures = textures;
        int frames = renderer.MaxFramesInFlight;
        var staging = new BufferEx?[frames];
        var stagingMemory = new MappedMemory[frames];
        int mapped = 0;
        SimpleVkTexture? atlas = null;
        int handle = -1;
        try
        {
            atlas = new SimpleVkTexture("EarthStream_HeightAtlas", renderer.Allocator, ClipmapLayout.AtlasWidth, ClipmapLayout.AtlasHeight, 1,
                AtlasFormat, 1, 1, cubeMap: false, VkImageUsageFlags.TransferDstBit | VkImageUsageFlags.SampledBit);
            for (int i = 0; i < frames; i++)
            {
                string name = $"EarthStream_HeightStaging{i}";
                BufferEx buffer = renderer.Allocator.CreateBuffer(new BufferEx.CreateInfo
                {
                    Name = name,
                    BufferSize = ByteSize.Of(StagingBytes),
                    BufferUsage = VkBufferUsageFlags.TransferSrcBit,
                    AllocRequiredProperties = VkMemoryPropertyFlags.HostVisibleBit | VkMemoryPropertyFlags.HostCoherentBit,
                });
                staging[i] = buffer;
                renderer.Device.SetDebugName(buffer.VkBuffer, name);
                stagingMemory[i] = buffer.Map();
                mapped = i + 1;
            }
            handle = textures.BindTexture(atlas.VkImageView, VkImageLayout.ShaderReadOnlyOptimal);
        }
        catch
        {
            Retire(textures, atlas, handle, new StagingRelease(staging, stagingMemory, mapped));
            throw;
        }

        _atlas = atlas;
        _staging = staging;
        _stagingMemory = stagingMemory;
        _stagingRelease = new StagingRelease(staging, stagingMemory, frames);
        Handle = handle;
    }

    /// <summary>Where tile <paramref name="index"/> (0..TilesPerFrame-1) of this frame's upload is staged.</summary>
    public Span<byte> TileStaging(int frameIndex, int index) =>
        _stagingMemory[frameIndex].AsSpan().Slice(index * ClipmapLayout.TileBytes, ClipmapLayout.TileBytes);

    public Span<byte> HeaderStaging(int frameIndex) =>
        _stagingMemory[frameIndex].AsSpan().Slice((int)HeaderStagingOffset, ClipmapLayout.HeaderRowBytes);

    /// <summary>
    /// Records this frame's copies: staged tile i goes to atlas tile <paramref name="atlasTiles"/>[i], then the header
    /// row if <paramref name="header"/>. Header and tiles share the command buffer, so every frame in flight sees a
    /// consistent pair. The first call also clears the image.
    /// </summary>
    public unsafe void Record(CommandBuffer commandBuffer, int frameIndex, ReadOnlySpan<int> atlasTiles, bool header)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        bool first = !_cleared;
        if (!first && atlasTiles.Length == 0 && !header)
            return;

        var range = new VkImageSubresourceRange
        {
            AspectMask = VkImageAspectFlags.ColorBit,
            BaseMipLevel = 0,
            LevelCount = 1,
            BaseArrayLayer = 0,
            LayerCount = 1,
        };
        const VkPipelineStageFlags readers = VkPipelineStageFlags.FragmentShaderBit | VkPipelineStageFlags.ComputeShaderBit;
        Barrier(commandBuffer, range,
            first ? VkImageLayout.Undefined : VkImageLayout.ShaderReadOnlyOptimal, VkImageLayout.TransferDstOptimal,
            first ? VkPipelineStageFlags.TopOfPipeBit : readers, first ? VkAccessFlags.None : VkAccessFlags.ShaderReadBit,
            VkPipelineStageFlags.TransferBit, VkAccessFlags.TransferWriteBit);

        if (first)
        {
            VkClearColorValue zero = default;
            commandBuffer.ClearColorImage(_atlas.VkImage, VkImageLayout.TransferDstOptimal, &zero, new ReadOnlySpan<VkImageSubresourceRange>(in range));
            _cleared = true;
        }

        int count = 0;
        for (int i = 0; i < atlasTiles.Length && i < TilesPerFrame; i++)
        {
            (int x, int y) = ClipmapLayout.TileOrigin(atlasTiles[i]);
            _regions[count++] = Region((long)i * ClipmapLayout.TileBytes, x, y, ClipmapLayout.TileSize, ClipmapLayout.TileSize);
        }
        TilesUploaded += count;
        if (header)
        {
            (int x, int y) = ClipmapLayout.TileOrigin(ClipmapLayout.HeaderTile);
            _regions[count++] = Region(HeaderStagingOffset, x, y, ClipmapLayout.TileSize, 1);
            if (!_surveyUploaded && (HeaderStaging(frameIndex)[5] & ClipmapLayout.FlagCapeSurvey) != 0)
            {
                CapeRelief.WriteSurvey(_stagingMemory[frameIndex].AsSpan()[(int)SurveyOffset..], OnDemandHeights.CapeDatum);
                _regions[count++] = Region(SurveyOffset, x, y + 1, CapeRelief.Width, CapeRelief.Width);
                _surveyUploaded = true;
                Log.Info("Heights: LC-39A 1 m bare-earth survey uploaded independently of camera windows.");
            }
            HeadersUploaded++;
        }
        if (count > 0)
            commandBuffer.CopyBufferToImage(_staging[frameIndex]!.Value.VkBuffer, _atlas.VkImage, VkImageLayout.TransferDstOptimal, _regions.AsSpan(0, count));

        Barrier(commandBuffer, range, VkImageLayout.TransferDstOptimal, VkImageLayout.ShaderReadOnlyOptimal,
            VkPipelineStageFlags.TransferBit, VkAccessFlags.TransferWriteBit, readers, VkAccessFlags.ShaderReadBit);
    }

    private static VkBufferImageCopy Region(long bufferOffset, int x, int y, int width, int height) => new()
    {
        BufferOffset = ByteSize.Of(bufferOffset),
        ImageSubresource = new VkImageSubresourceLayers
        {
            AspectMask = VkImageAspectFlags.ColorBit,
            MipLevel = 0,
            BaseArrayLayer = 0,
            LayerCount = 1,
        },
        ImageOffset = new VkOffset3D(x, y, 0),
        ImageExtent = new VkExtent3D(width, height, 1),
    };

    private void Barrier(CommandBuffer commandBuffer, VkImageSubresourceRange range, VkImageLayout from, VkImageLayout to,
        VkPipelineStageFlags srcStage, VkAccessFlags srcAccess, VkPipelineStageFlags dstStage, VkAccessFlags dstAccess)
    {
        var barrier = new VkImageMemoryBarrier
        {
            SrcAccessMask = srcAccess,
            DstAccessMask = dstAccess,
            OldLayout = from,
            NewLayout = to,
            SrcQueueFamilyIndex = -1,
            DstQueueFamilyIndex = -1,
            Image = _atlas.VkImage,
            SubresourceRange = range,
        };
        commandBuffer.PipelineBarrier(srcStage, dstStage, VkDependencyFlags.None, default, default,
            new ReadOnlySpan<VkImageMemoryBarrier>(in barrier));
    }

    /// <summary>Hands the image, its bindless handle and the staging ring to the game's retire queue.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Retire(_textures, _atlas, Handle, _stagingRelease);
    }

    private static void Retire(GpuTextureSystem textures, SimpleVkTexture? atlas, int handle, StagingRelease staging)
    {
        Exception? first = null;
        try
        {
            if (atlas != null || handle >= 0)
                RetiredResourceQueue.Retire(atlas, handle >= 0 ? textures : null, handle);
        }
        catch (Exception ex)
        {
            first = ex;
        }
        try
        {
            if (staging.HasAny)
                RetiredResourceQueue.Retire(staging);
        }
        catch (Exception ex)
        {
            first ??= ex;
        }
        if (first != null)
            throw first;
    }

    private sealed class StagingRelease(BufferEx?[] buffers, MappedMemory[] memory, int mappedCount) : IDisposable
    {
        public bool HasAny => buffers.Any(b => b != null);

        public void Dispose()
        {
            for (int i = 0; i < buffers.Length; i++)
            {
                if (buffers[i] is not { } buffer)
                    continue;
                if (i < mappedCount)
                    memory[i].Unmap();
                buffer.Dispose();
            }
        }
    }
}
