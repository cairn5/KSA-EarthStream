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
/// on-demand vegetation window (<see cref="VegetationRuntime"/>), and one 16x25 RGBA32F directory (the biomes' plants in it too), created with the same
/// SimpleVkTexture route the game's clutter curve LUTs use, uploaded into the command buffer the game hands to
/// GroundClutterPlacementData.BuildResources (submitted and waited for before any clutter dispatch), and registered in the bindless library. Released through the game's retire queue.
/// <para>The hand-baked masks are uploaded once. The vegetation window is replaced as the camera moves and pages arrive,
/// a band per frame (<see cref="VegetationWindowGpu"/>); the handles stay, so the ecotype UBOs are not touched.</para>
/// </summary>
internal sealed class ClutterGpu : IDisposable
{
    private readonly GpuTextureSystem _textures;
    private readonly List<(SimpleVkTexture Texture, int Handle)> _images = [];
    private readonly List<ClutterRegion> _static = [];
    private VegetationWindowGpu? _window;
    private float _strength = 1f;
    private bool _removeVegetation;
    private (SimpleVkTexture Texture, int Handle)? _directory;
    private bool _disposed;

    public int DirectoryHandle => _directory?.Handle ?? -1;
    public List<ClutterRegion> Regions { get; private set; } = [];
    public long Bytes { get; private set; }
    public long VegetationBytes => _window?.Bytes ?? 0;

    /// <summary>The vegetation window's region, if one is on the GPU.</summary>
    public ClutterRegion? VegetationRegion { get; private set; }

    private ClutterGpu(GpuTextureSystem textures) => _textures = textures;

    /// <summary>
    /// The directory priority of a hand-baked mask: its layer's, but a site window (Starbase's Landsat window) always
    /// above the vegetation window, so "the hand-baked mask wins inside its coverage" holds for every site mask, while
    /// the regional Gulf Landsat mask (priority 10, 350 m) stays under the canopy map.
    /// </summary>
    public static int DirectoryPriority(LoadedMask m) => m.Window ? Math.Max(m.Priority, VegetationRuntime.Priority + 1) : m.Priority;

    public static ClutterGpu Create(global::Core.Renderer renderer, GpuTextureSystem textures, IReadOnlyList<LoadedMask> masks,
        int vegetationSize, StagingPool stagingPool, CommandBuffer commandBuffer)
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
            gpu.Regions = gpu.Ordered();
            byte[] directory = MemoryMarshal.AsBytes(ClutterDirectory.Build(gpu.Regions, ForestEcotypes.Biomes).AsSpan()).ToArray();
            gpu._directory = gpu.Upload("EarthStream_ClutterDirectory", renderer, ClutterDirectory.Width, ClutterDirectory.Height, VkFormat.R32G32B32A32SFloat, directory, stagingPool, commandBuffer);
            if (vegetationSize > 0)
                gpu._window = new VegetationWindowGpu(renderer, textures, vegetationSize, commandBuffer);
            return gpu;
        }
        catch
        {
            gpu.Dispose();
            throw;
        }
    }

    /// <summary>Starts replacing the vegetation window; <see cref="RecordFrame"/> carries it out. Not while <see cref="VegetationBusy"/>.</summary>
    public void BeginVegetation(ClutterMask mask, float strength)
    {
        _window!.Begin(mask);
        _strength = strength;
    }

    /// <summary>Takes the vegetation window off the directory at the next <see cref="RecordFrame"/>.</summary>
    public void RemoveVegetation()
    {
        _window?.Cancel();
        _removeVegetation = VegetationRegion != null;
    }

    public bool HasWindow => _window != null;
    public bool VegetationBusy => _window?.Busy == true || _removeVegetation;

    /// <summary>Records this frame's share of a window change. True in the frame the placement shaders start to see the change.</summary>
    public bool RecordFrame(CommandBuffer commandBuffer, int frameIndex)
    {
        if (_disposed || _window == null) return false;
        ClutterRegion? region = null;
        if (_window.RecordSlice(commandBuffer, frameIndex, out ClutterMask mask, out int handle))
            region = new ClutterRegion(mask.Face, mask.Level, mask.X0, mask.Y0, mask.Width, mask.Height, handle,
                ForestEcotypes.Biomes != null ? VegetationRuntime.BiomePriority : VegetationRuntime.Priority, VegetationLayer.LayerName, _strength, Vegetation: true);
        else if (!_removeVegetation)
            return false;
        _removeVegetation = false;
        VegetationRegion = region;
        Regions = Ordered();
        _window.RecordDirectory(commandBuffer, frameIndex, _directory!.Value.Texture, ClutterDirectory.Build(Regions, ForestEcotypes.Biomes));
        return true;
    }

    /// <summary>
    /// The regions in shader order. The vegetation window always keeps a slot: the lowest static region goes instead
    /// (ClutterMasks.Load already leaves one free when the window is on).
    /// </summary>
    private List<ClutterRegion> Ordered()
    {
        if (VegetationRegion is not { } window) return ClutterDirectory.Order(_static);
        return ClutterDirectory.Order(ClutterDirectory.Order(_static).Take(ClutterDirectory.MaxRegions - 1).Append(window));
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
        _window?.Dispose();
        _window = null;
        VegetationRegion = null;
        if (_directory is { } d) Retire(d.Texture, d.Handle);
        _directory = null;
    }
}
