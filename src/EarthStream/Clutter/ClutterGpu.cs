using System.Runtime.InteropServices;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Core;
using EarthStream.Core.Clutter;
using KSA;
using KSA.Rendering;
using RenderCore;

namespace EarthStream.Clutter;

/// <summary>
/// The masks and the region directory on the GPU: one RG8 image per mask and one 16x1 RGBA32F directory, created
/// with the same SimpleVkTexture route the game's clutter curve LUTs use, uploaded into the command buffer the game
/// hands to GroundClutterPlacementData.BuildResources (submitted and waited for before any clutter dispatch), and
/// registered in the bindless library. Released through the game's retire queue.
/// </summary>
internal sealed class ClutterGpu : IDisposable
{
    private readonly GpuTextureSystem _textures;
    private readonly List<(SimpleVkTexture Texture, int Handle)> _images = [];
    private bool _disposed;

    public int DirectoryHandle { get; private set; } = -1;
    public IReadOnlyList<ClutterRegion> Regions { get; private set; } = [];
    public long Bytes { get; private set; }

    private ClutterGpu(GpuTextureSystem textures) => _textures = textures;

    public static ClutterGpu Create(global::Core.Renderer renderer, GpuTextureSystem textures, IReadOnlyList<LoadedMask> masks,
        StagingPool stagingPool, CommandBuffer commandBuffer)
    {
        var gpu = new ClutterGpu(textures);
        try
        {
            var regions = new List<ClutterRegion>();
            foreach (LoadedMask m in masks)
            {
                ClutterMask mask = m.Mask;
                int handle = gpu.Upload($"EarthStream_ClutterMask_{m.Layer}_L{mask.Level}", renderer, mask.Width, mask.Height,
                    VkFormat.R8G8UNorm, mask.Data, stagingPool, commandBuffer);
                regions.Add(new ClutterRegion(mask.Face, mask.Level, mask.X0, mask.Y0, mask.Width, mask.Height, handle, m.Priority, m.Layer, m.Strength));
            }
            List<ClutterRegion> ordered = ClutterDirectory.Order(regions);
            float[] directory = ClutterDirectory.Build(ordered);
            byte[] bytes = MemoryMarshal.AsBytes(directory.AsSpan()).ToArray();
            gpu.DirectoryHandle = gpu.Upload("EarthStream_ClutterDirectory", renderer, ClutterDirectory.Width, 1,
                VkFormat.R32G32B32A32SFloat, bytes, stagingPool, commandBuffer);
            gpu.Regions = ordered;
            return gpu;
        }
        catch
        {
            gpu.Dispose();
            throw;
        }
    }

    private int Upload(string name, global::Core.Renderer renderer, int width, int height, VkFormat format, byte[] data,
        StagingPool stagingPool, CommandBuffer commandBuffer)
    {
        var texture = new SimpleVkTexture(name, renderer.Allocator, width, height, 1, format, 1);
        int handle = -1;
        try
        {
            // UploadData transitions the image to SHADER_READ_ONLY_OPTIMAL after the copy.
            texture.UploadData(stagingPool, commandBuffer, data, Array.Empty<int>());
            handle = _textures.BindTexture(texture.VkImageView, VkImageLayout.ShaderReadOnlyOptimal);
        }
        catch
        {
            RetiredResourceQueue.Retire(texture, handle >= 0 ? _textures : null, handle);
            throw;
        }
        _images.Add((texture, handle));
        Bytes += data.Length;
        return handle;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach ((SimpleVkTexture texture, int handle) in _images)
        {
            try
            {
                RetiredResourceQueue.Retire(texture, _textures, handle);
            }
            catch (Exception ex)
            {
                Log.Warning($"Releasing a clutter mask texture failed: {ex.Message}");
            }
        }
        _images.Clear();
        DirectoryHandle = -1;
    }
}
