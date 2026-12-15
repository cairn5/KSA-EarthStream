using System.Runtime.InteropServices;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Core;
using EarthStream.Bake.Layers;
using EarthStream.Core.Clutter;
using KSA;
using KSA.Rendering;
using RenderCore;

namespace EarthStream.Clutter;

/// <summary>
/// The masks and the region directory on the GPU: one RG8 image per hand-baked mask, at most one RG8 image for the
/// on-demand vegetation window (<see cref="VegetationRuntime"/>), and one 16x1 RGBA32F directory, created with the same
/// SimpleVkTexture route the game's clutter curve LUTs use, uploaded into a command buffer that is submitted and waited
/// for before any clutter dispatch reads them (the one the game hands to GroundClutterPlacementData.BuildResources, or the
/// re-apply's own), and registered in the bindless library. Released through the game's retire queue.
/// <para>The hand-baked masks are uploaded once. The vegetation window is replaced as the camera moves and pages arrive:
/// <see cref="SetVegetation"/> uploads a new window image and a new directory and retires the old ones, so a frame in
/// flight never sees a half-written image; the caller then re-uploads the ecotype UBOs, whose Padding1 carries the new
/// directory handle.</para>
/// </summary>
internal sealed class ClutterGpu : IDisposable
{
    private readonly GpuTextureSystem _textures;
    private readonly List<(SimpleVkTexture Texture, int Handle)> _images = [];
    private readonly List<ClutterRegion> _static = [];
    private (SimpleVkTexture Texture, int Handle, ClutterRegion Region)? _vegetation;
    private (SimpleVkTexture Texture, int Handle)? _directory;
    private bool _disposed;

    public int DirectoryHandle => _directory?.Handle ?? -1;
    public IReadOnlyList<ClutterRegion> Regions { get; private set; } = [];
    public long Bytes { get; private set; }
    public long VegetationBytes { get; private set; }

    /// <summary>The vegetation window's region, if one is on the GPU.</summary>
    public ClutterRegion? VegetationRegion => _vegetation?.Region;

    private ClutterGpu(GpuTextureSystem textures) => _textures = textures;

    /// <summary>
    /// The directory priority of a hand-baked mask: its layer's, but a site window (Starbase's Landsat window) always
    /// above the vegetation window, so "the hand-baked mask wins inside its coverage" holds for every site mask, while
    /// the regional Gulf Landsat mask (priority 10, 350 m) stays under the canopy map.
    /// </summary>
    public static int DirectoryPriority(LoadedMask m) => m.Window ? Math.Max(m.Priority, VegetationRuntime.Priority + 1) : m.Priority;

    public static ClutterGpu Create(global::Core.Renderer renderer, GpuTextureSystem textures, IReadOnlyList<LoadedMask> masks,
        (ClutterMask Mask, float Strength)? vegetation, StagingPool stagingPool, CommandBuffer commandBuffer)
    {
        var gpu = new ClutterGpu(textures);
        try
        {
            foreach (LoadedMask m in masks)
            {
                ClutterMask mask = m.Mask;
                var (texture, handle) = gpu.Upload($"EarthStream_ClutterMask_{m.Layer}_L{mask.Level}", renderer, mask.Width, mask.Height,
                    VkFormat.R8G8UNorm, mask.Data, stagingPool, commandBuffer);
                gpu._images.Add((texture, handle));
                gpu.Bytes += mask.Data.Length;
                gpu._static.Add(new ClutterRegion(mask.Face, mask.Level, mask.X0, mask.Y0, mask.Width, mask.Height, handle, DirectoryPriority(m), m.Layer, m.Strength));
            }
            gpu.SetVegetation(renderer, vegetation, stagingPool, commandBuffer);
            return gpu;
        }
        catch
        {
            gpu.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Replaces the vegetation window (null removes it) and the directory: both new images are recorded into
    /// <paramref name="commandBuffer"/>; the old ones go to the retire queue.
    /// </summary>
    public void SetVegetation(global::Core.Renderer renderer, (ClutterMask Mask, float Strength)? vegetation, StagingPool stagingPool, CommandBuffer commandBuffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var old = _vegetation;
        (SimpleVkTexture Texture, int Handle, ClutterRegion Region)? fresh = null;
        if (vegetation is var (mask, strength))
        {
            var (texture, handle) = Upload($"EarthStream_ClutterVegetation_L{mask.Level}", renderer, mask.Width, mask.Height, VkFormat.R8G8UNorm,
                mask.Data, stagingPool, commandBuffer);
            fresh = (texture, handle, new ClutterRegion(mask.Face, mask.Level, mask.X0, mask.Y0, mask.Width, mask.Height, handle,
                VegetationRuntime.Priority, VegetationLayer.LayerName, strength, Vegetation: true));
        }
        var regions = new List<ClutterRegion>(_static);
        if (fresh is { } f)
            regions.Add(f.Region);
        // The vegetation window always keeps a slot: drop the lowest static region instead (ClutterMasks.Load already
        // leaves one free when the window is on).
        List<ClutterRegion> ordered = ClutterDirectory.Order(regions);
        if (fresh is { } g && !ordered.Contains(g.Region))
            ordered = ClutterDirectory.Order(regions.Where(r => r != regions.Where(x => !x.Vegetation).OrderBy(x => x.Priority).First()));
        float[] directory = ClutterDirectory.Build(ordered);
        byte[] bytes = MemoryMarshal.AsBytes(directory.AsSpan()).ToArray();
        (SimpleVkTexture, int) dir;
        try
        {
            dir = Upload("EarthStream_ClutterDirectory", renderer, ClutterDirectory.Width, 1, VkFormat.R32G32B32A32SFloat, bytes, stagingPool, commandBuffer);
        }
        catch
        {
            if (fresh is { } h) Retire(h.Texture, h.Handle);
            throw;
        }
        var oldDirectory = _directory;
        _directory = dir;
        _vegetation = fresh;
        Regions = ordered;
        VegetationBytes = fresh is { } v ? (long)v.Region.Width * v.Region.Height * 2 : 0;
        if (old is { } o) Retire(o.Texture, o.Handle);
        if (oldDirectory is { } od) Retire(od.Texture, od.Handle);
    }

    private (SimpleVkTexture Texture, int Handle) Upload(string name, global::Core.Renderer renderer, int width, int height, VkFormat format, byte[] data,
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
        return (texture, handle);
    }

    private void Retire(SimpleVkTexture texture, int handle)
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

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach ((SimpleVkTexture texture, int handle) in _images)
            Retire(texture, handle);
        _images.Clear();
        if (_vegetation is { } v) Retire(v.Texture, v.Handle);
        _vegetation = null;
        if (_directory is { } d) Retire(d.Texture, d.Handle);
        _directory = null;
    }
}
