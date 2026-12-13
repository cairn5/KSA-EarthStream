using System.Reflection;
using Brutal;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using EarthStream.Core;
using EarthStream.Gpu;
using EarthStream.Shader;
using HarmonyLib;
using KSA;
using KSA.Rendering.Planet;

namespace EarthStream.Params;

/// <summary>
/// Feeds the parameter block to the spliced Planet.frag through rows 112..127 of the per-viewport UVOffsets UBO
/// (research 01, "How handles and parameters reach the shader").
/// </summary>
/// <remarks>
/// A postfix on PlanetRenderer.UpdateUvOffsets(commandBuffer, viewport, frameIndex), which the renderer calls per
/// viewport, outside any render pass, before the planet draws. The engine has just written its rows into this
/// viewport's host-coherent staging slot and recorded a copy of rows [0, 2n) plus a barrier for that range only.
/// We write our 4 KiB into the same staging slot's tail, record our own copy to the device buffer at
/// UvOffsetsDynamicOffset + 28672, and our own TRANSFER -> shader-read barrier for it. The frame-in-flight fence that
/// protects the engine's slot protects ours, since it is the same slot.
/// </remarks>
internal static class ParamsChannel
{
    private static readonly ParamsBlock Block = new();
    private static AccessTools.FieldRef<PlanetRenderer, BufferEx>? _uvOffsetsBuffer;
    private static bool _disabled;

    /// <summary>Settings the EarthStream window may change at run time.</summary>
    public static DebugMode DebugMode { get; set; }
    public static float DebugOpacity { get; set; } = 0.6f;
    public static string BodyId { get; set; } = "Earth";

    /// <summary>The main viewport's last anchor, for the EarthStream window.</summary>
    public static MainViewStatus? LastMain { get; private set; }

    public readonly record struct MainViewStatus(string Body, bool Active, int Face, double U, double V, double AltitudeM);

    public static bool Install(Harmony harmony)
    {
        MethodInfo? target = AccessTools.DeclaredMethod(typeof(PlanetRenderer), nameof(PlanetRenderer.UpdateUvOffsets),
            [typeof(CommandBuffer), typeof(IViewport), typeof(int)]);
        FieldInfo? buffer = AccessTools.DeclaredField(typeof(PlanetRenderer), "_uvOffsetsBuffer");
        if (target == null || buffer == null || buffer.FieldType != typeof(BufferEx))
        {
            Log.Warning($"Parameter channel not installed (UpdateUvOffsets {(target != null ? "found" : "missing")}, "
                        + $"_uvOffsetsBuffer {(buffer != null ? buffer.FieldType.Name : "missing")}); the spliced shader sees no parameters and stays stock-looking.");
            return false;
        }
        _uvOffsetsBuffer = AccessTools.FieldRefAccess<PlanetRenderer, BufferEx>(buffer);
        harmony.Patch(target, postfix: new HarmonyMethod(typeof(ParamsChannel), nameof(UpdateUvOffsetsPostfix)));
        return true;
    }

    private static void UpdateUvOffsetsPostfix(PlanetRenderer __instance, CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
    {
        if (_disabled || !PlanetShaderSwap.IsActive)
            return;
        try
        {
            Write(__instance, commandBuffer, viewport, frameIndex);
        }
        catch (Exception ex)
        {
            // Stop for the session rather than throw every frame. The device buffer keeps the last block each slot
            // received, so an overlay may freeze in place until restart; acceptable for a logged failure.
            _disabled = true;
            Log.Error($"Parameter channel failed and is off for this session: {ex}");
        }
    }

    private static void Write(PlanetRenderer renderer, CommandBuffer commandBuffer, IViewport viewport, int frameIndex)
    {
        PlanetViewportData data = renderer.ViewportData(viewport);
        Celestial? body = data.NearbyCelestial;

        // The engine's rows for this body end at 2 * NumBiomeMaterials; never write over them.
        int numBiomes = body?.BodyTemplate.TerrainReference?.BiomeMaterials?.NumBiomeMaterials ?? 0;
        if (!ParamsLayout.FitsBesideEngineRows(numBiomes))
        {
            Log.WarnOnce($"biomes-{body?.Id}", $"'{body?.Id}' has {numBiomes} biome materials; their UV rows reach row {ParamsLayout.FirstRow}, so EarthStream sends no parameters while it is the nearby body.");
            return;
        }

        int stride = (int)data.UvOffsetsBufferStride;
        if (stride < ParamsLayout.RequiredRangeBytes)
        {
            _disabled = true;
            Log.Warning($"UVOffsets stride is {stride} bytes, below the {ParamsLayout.RequiredRangeBytes} the block needs; parameter channel off.");
            return;
        }

        bool active = body != null && body.Id == BodyId;
        ViewInputs inputs = default;
        if (active)
        {
            Camera camera = viewport.GetCamera();
            // The engine's own form for the camera in CCF (PlanetViewportData.UpdateUvOffsets); the shader adds
            // cce2Ccf * inWorldPosition to it, exactly as the stock tiling offsets do.
            double3 cameraCce = body!.GetPositionCce(camera.PositionEcl);
            double3 cameraCcf = cameraCce.Transform(body.GetCce2Ccf());
            inputs = new ViewInputs(
                new Vec3d(cameraCcf.X, cameraCcf.Y, cameraCcf.Z),
                new Vec3d(-cameraCce.X, -cameraCce.Y, -cameraCce.Z),
                body.MeanRadius);
        }
        ParamsBuilder.Fill(Block, inputs, new BlockSettings(active, DebugMode, DebugOpacity), VtRuntime.Block);

        if (viewport.IsMain())
        {
            LastMain = active
                ? new MainViewStatus(body!.Id, true, (int)Block.GetFloat(ParamsLayout.SlotAnchorDirHi, 3),
                    (double)Block.GetFloat(ParamsLayout.SlotAnchorUv, 0) + Block.GetFloat(ParamsLayout.SlotAnchorUv, 2),
                    (double)Block.GetFloat(ParamsLayout.SlotAnchorUv, 1) + Block.GetFloat(ParamsLayout.SlotAnchorUv, 3),
                    inputs.CameraCcf.Length - inputs.BodyRadius)
                : new MainViewStatus(body?.Id ?? "none", false, -1, 0, 0, 0);
        }

        // Host write into this frame's staging slot (host-coherent, no flush needed).
        ByteSize stagingOffset = data.UvOffsetsBufferStride * frameIndex + ParamsLayout.TailByteOffset;
        Span<byte> staging = data.UvOffsetsStagingMemory.Offset(stagingOffset).AsSpan();
        if (staging.Length < ParamsLayout.BlockBytes)
            throw new InvalidOperationException($"staging slot has {staging.Length} bytes left at the tail, need {ParamsLayout.BlockBytes}");
        Block.Bytes.CopyTo(staging);

        ByteSize deviceOffset = renderer.UvOffsetsDynamicOffset(viewport, frameIndex) + ParamsLayout.TailByteOffset;
        BufferEx deviceBuffer = _uvOffsetsBuffer!(renderer);
        var copy = new VkBufferCopy
        {
            SrcOffset = stagingOffset,
            DstOffset = deviceOffset,
            Size = (ByteSize)ParamsLayout.BlockBytes,
        };
        commandBuffer.CopyBuffer(data.UvOffsetsStagingBuffer.VkBuffer, deviceBuffer.VkBuffer, new ReadOnlySpan<VkBufferCopy>(in copy));

        var barrier = new VkBufferMemoryBarrier
        {
            SrcAccessMask = VkAccessFlags.TransferWriteBit,
            DstAccessMask = VkAccessFlags.UniformReadBit | VkAccessFlags.ShaderReadBit,
            Buffer = deviceBuffer.VkBuffer,
            Offset = deviceOffset,
            Size = (ByteSize)ParamsLayout.BlockBytes,
        };
        commandBuffer.PipelineBarrier(VkPipelineStageFlags.TransferBit,
            VkPipelineStageFlags.TessellationEvaluationShaderBit | VkPipelineStageFlags.FragmentShaderBit | VkPipelineStageFlags.ComputeShaderBit,
            VkDependencyFlags.None, default, new ReadOnlySpan<VkBufferMemoryBarrier>(in barrier), default);
    }
}
