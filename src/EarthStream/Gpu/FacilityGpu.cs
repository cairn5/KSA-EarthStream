using System.Security.Cryptography;
using Brutal;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Core;
using EarthStream.Core.Sites;
using KSA;
using KSA.Rendering;
using RenderCore;

namespace EarthStream.Gpu;

/// <summary>One launch site's optional two-layer plate. Published only after both complete mip chains are resident.</summary>
internal sealed class FacilityGpu(SitePlate plate) : IDisposable
{
    private const int Slice = 4 << 20;
    private readonly int Size = plate.Side, Levels = plate.Mips;
    public SitePlate Plate => plate;
    private Task<byte[]>? _read;
    private SimpleVkTexture? _image;
    private GpuTextureSystem? _textures;
    private readonly Dictionary<int, Stage> _buffers = [];
    private int _handle = -1, _offset, _layer, _level, _row;
    private bool _disabled;
    private float _fade;
    public float Fade => _fade;

    private sealed class Stage : IDisposable
    {
        public readonly BufferEx Buffer;
        public readonly MappedMemory Memory;
        public Stage(global::Core.Renderer renderer)
        {
            Buffer = renderer.Allocator.CreateBuffer(new BufferEx.CreateInfo
            {
                Name = "EarthStream_FacilityUpload", BufferSize = ByteSize.Of(Slice),
                BufferUsage = VkBufferUsageFlags.TransferSrcBit,
                AllocRequiredProperties = VkMemoryPropertyFlags.HostVisibleBit | VkMemoryPropertyFlags.HostCoherentBit,
            });
            try { Memory = Buffer.Map(); }
            catch { Buffer.Dispose(); throw; }
        }
        public void Dispose() { Memory.Unmap(); Buffer.Dispose(); }
    }

    private byte[] Read()
    {
        SitePlate now = SitePlate.Read(plate.Path);
        if (now != plate) throw new InvalidDataException("it has changed since the game started");
        using var file = File.OpenRead(plate.Path);
        file.Position = SitePlate.HeaderBytes;
        byte[] bytes = new byte[plate.PayloadBytes], digest = new byte[SitePlate.DigestBytes];
        file.ReadExactly(bytes);
        file.ReadExactly(digest);
        if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(digest))
            throw new InvalidDataException("checksum mismatch");
        return bytes;
    }

    public int Record(CommandBuffer cmd, int frame)
    {
        if (_disabled) return -1;
        if (_layer == 2)
        {
            _fade = Math.Min(1f, _fade + .04f);
            return _handle;
        }
        try
        {
            _read ??= Task.Run(Read);
            if (!_read.IsCompleted) return -1;
            byte[] bytes = _read.GetAwaiter().GetResult();
            var renderer = Program.GetRenderer()!;
            if (_image == null)
            {
                _textures = Program.Instance.TextureSystem;
                _image = new SimpleVkTexture("EarthStream_Site_" + plate.Name, renderer.Allocator, Size, Size, 1,
                    VkFormat.Bc7UNormBlock, Levels, 2, cubeMap: false,
                    VkImageUsageFlags.TransferDstBit | VkImageUsageFlags.SampledBit);
                _handle = _textures.BindTexture(_image.VkImageView, VkImageLayout.General);
            }
            if (!_buffers.TryGetValue(frame, out Stage? stage))
                _buffers[frame] = stage = new Stage(renderer);
            if (_offset == 0) Barrier(cmd, true);
            int used = 0;
            while (_layer < 2)
            {
                // Rows of 4 x 4 blocks. The last two mips are smaller than their one block.
                int width = Size >> _level, blocks = plate.Blocks(_level), stride = blocks * SitePlate.BlockBytes;
                int rows = Math.Min(blocks - _row, (Slice - used) / stride);
                if (rows == 0) break;
                int length = rows * stride;
                bytes.AsSpan(_offset, length).CopyTo(stage.Memory.AsSpan()[used..]);
                cmd.CopyBufferToImage(stage.Buffer.VkBuffer, _image.VkImage, VkImageLayout.General,
                    [new VkBufferImageCopy
                    {
                        BufferOffset = ByteSize.Of(used),
                        ImageSubresource = new VkImageSubresourceLayers { AspectMask = VkImageAspectFlags.ColorBit,
                            MipLevel = _level, BaseArrayLayer = _layer, LayerCount = 1 },
                        ImageOffset = new VkOffset3D(0, 4 * _row, 0), ImageExtent = new VkExtent3D(width, Math.Min(width, 4 * rows), 1),
                    }]);
                used += length;
                _offset += length;
                _row += rows;
                if (_row == blocks)
                {
                    _row = 0;
                    if (++_level == Levels) { _layer++; _level = 0; }
                }
            }
            if (_layer == 2)
            {
                Barrier(cmd, false);
                ReleaseStaging();
                Log.Info($"Launch site ground '{plate.Name}' ready: {plate.Size:0} m, {Size} square, {Levels} mips, handle {_handle}.");
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"Launch site ground '{plate.Name}' unavailable, keeping the streamed imagery: {ex.Message}");
            Dispose();
        }
        return -1;
    }

    private void Barrier(CommandBuffer cmd, bool start)
    {
        var barrier = new VkImageMemoryBarrier
        {
            SrcAccessMask = start ? VkAccessFlags.None : VkAccessFlags.TransferWriteBit,
            DstAccessMask = start ? VkAccessFlags.TransferWriteBit : VkAccessFlags.ShaderReadBit,
            OldLayout = start ? VkImageLayout.Undefined : VkImageLayout.General,
            NewLayout = VkImageLayout.General, SrcQueueFamilyIndex = -1, DstQueueFamilyIndex = -1,
            Image = _image!.VkImage,
            SubresourceRange = new VkImageSubresourceRange { AspectMask = VkImageAspectFlags.ColorBit,
                LevelCount = Levels, LayerCount = 2 },
        };
        const VkPipelineStageFlags stages = VkPipelineStageFlags.FragmentShaderBit | VkPipelineStageFlags.TransferBit;
        cmd.PipelineBarrier(stages, stages, VkDependencyFlags.None, default, default, new ReadOnlySpan<VkImageMemoryBarrier>(in barrier));
    }

    private void ReleaseStaging()
    {
        _read = null;
        foreach (Stage stage in _buffers.Values) RetiredResourceQueue.Retire(stage);
        _buffers.Clear();
    }

    public void Dispose()
    {
        _disabled = true;
        ReleaseStaging();
        if (_image != null) RetiredResourceQueue.Retire(_image, _handle >= 0 ? _textures : null, _handle);
        _image = null;
    }
}
