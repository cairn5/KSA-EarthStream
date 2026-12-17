using System.Security.Cryptography;
using Brutal;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Core;
using KSA;
using KSA.Rendering;
using RenderCore;

namespace EarthStream.Gpu;

/// <summary>Optional two-layer plate. Publish only after both complete mip chains are resident.</summary>
internal sealed class FacilityGpu : IDisposable
{
    private const int Size = 4096, Levels = 13, Slice = 4 << 20;
    private const int Payload = (Size * Size * 4 - 1) / 3 * 8;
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

    private static byte[] Read(string path)
    {
        using var file = File.OpenRead(path);
        using var reader = new BinaryReader(file);
        if (file.Length != Payload + 48 || !reader.ReadBytes(4).AsSpan().SequenceEqual("LC39"u8)
            || reader.ReadInt32() != 1 || reader.ReadInt32() != Size || reader.ReadInt32() != 2)
            throw new InvalidDataException("Unexpected facility header");
        byte[] bytes = reader.ReadBytes(Payload);
        if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(reader.ReadBytes(32)))
            throw new InvalidDataException("Facility checksum mismatch");
        return bytes;
    }

    public int Record(CommandBuffer cmd, int frame, string root)
    {
        if (_disabled) return -1;
        if (_layer == 2)
        {
            _fade = Math.Min(1f, _fade + .04f);
            return _handle;
        }
        try
        {
            if (_read == null)
            {
                string path = Path.Combine(root, "sitegen", "lc39a", "facility.esmat");
                if (!File.Exists(path)) { _disabled = true; return -1; }
                _read = Task.Run(() => Read(path));
            }
            if (!_read.IsCompleted) return -1;
            byte[] bytes = _read.GetAwaiter().GetResult();
            var renderer = Program.GetRenderer()!;
            if (_image == null)
            {
                _textures = Program.Instance.TextureSystem;
                _image = new SimpleVkTexture("EarthStream_LC39A", renderer.Allocator, Size, Size, 1,
                    VkFormat.R8G8B8A8UNorm, Levels, 2, cubeMap: false,
                    VkImageUsageFlags.TransferDstBit | VkImageUsageFlags.SampledBit);
                _handle = _textures.BindTexture(_image.VkImageView, VkImageLayout.General);
            }
            if (!_buffers.TryGetValue(frame, out Stage? stage))
                _buffers[frame] = stage = new Stage(renderer);
            if (_offset == 0) Barrier(cmd, true);
            int used = 0;
            while (_layer < 2)
            {
                int width = Size >> _level;
                int rows = Math.Min(width - _row, (Slice - used) / (4 * width));
                if (rows == 0) break;
                int length = rows * width * 4;
                bytes.AsSpan(_offset, length).CopyTo(stage.Memory.AsSpan()[used..]);
                cmd.CopyBufferToImage(stage.Buffer.VkBuffer, _image.VkImage, VkImageLayout.General,
                    [new VkBufferImageCopy
                    {
                        BufferOffset = ByteSize.Of(used),
                        ImageSubresource = new VkImageSubresourceLayers { AspectMask = VkImageAspectFlags.ColorBit,
                            MipLevel = _level, BaseArrayLayer = _layer, LayerCount = 1 },
                        ImageOffset = new VkOffset3D(0, _row, 0), ImageExtent = new VkExtent3D(width, rows, 1),
                    }]);
                used += length;
                _offset += length;
                _row += rows;
                if (_row == width)
                {
                    _row = 0;
                    if (++_level == Levels) { _layer++; _level = 0; }
                }
            }
            if (_layer == 2)
            {
                Barrier(cmd, false);
                ReleaseStaging();
                Log.Info($"LC-39A material ready: 4096 square, 13 mips, handle {_handle}.");
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"LC-39A material unavailable, keeping streamed imagery: {ex.Message}");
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
