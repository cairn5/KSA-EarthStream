using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Brutal.ShaderCApi;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Core;
using EarthStream.Config;
using EarthStream.Core.Clutter;
using EarthStream.Shader;
using HarmonyLib;
using KSA;
using KSA.Rendering;
using RenderCore;
using RenderCore.Shaders;

namespace EarthStream.Clutter;

/// <summary>
/// Thins the game's ground clutter (trees, shrubs, grass) where EarthStream imagery covers the ground, by a baked
/// vegetation mask per imagery layer (research 05, option B).
/// </summary>
/// <remarks>
/// Hooks, each resolved by reflection; if any is missing nothing installs and clutter stays stock:
/// <list type="bullet">
/// <item>H1 prefix on <c>ComputePipelineWrapper.BuildPipeline</c>, for the two placement shaders only: compiles the
/// spliced text with exactly the options the stock path would use (the caller's SNAP_TO_MESH options, or the
/// reference's own include-callback options) and builds the pipeline itself. Any failure lets the stock method run.</item>
/// <item>H2 postfix on <c>GroundClutterPlacementData.BuildResources</c>: uploads the masks and the region directory
/// (once per renderer build) into the game's own staging command buffer.</item>
/// <item>H3 postfix on <c>GroundClutterPlacementData.BuildEcotypeData</c>: writes the directory handle + 1 and the
/// ecotype's policy into the UBO's unused <c>TextureHandles.Padding1/2</c>, but only if every placement pipeline of
/// this build spliced, so render and collision generation always agree. Otherwise it writes nothing: stock.</item>
/// <item>The on-demand vegetation window (<see cref="VegetationRuntime"/>) is one more, dynamic region: each new window
/// is uploaded in <see cref="Reapply"/>'s command buffer together with a new directory, before the UBOs that carry the
/// new directory handle, and the old images are retired.</item>
/// <item>H4 postfix on <c>GroundClutterPlacementData.Dispose</c>: releases the images with the last user.</item>
/// <item>Postfix on <c>GroundClutterRenderer.BuildFrameResources</c>: remembers the renderer for the run-time toggle,
/// which re-uploads the UBOs and regenerates clutter with the game's own debug-UI sequence.</item>
/// </list>
/// Nothing is written to saves: the game's per-instance exclusion cache is never touched.
/// </remarks>
internal static class ClutterRuntime
{
    private static EarthStreamConfig? _config;
    private static string _library = "";
    private static Task<List<LoadedMask>>? _load;
    private static bool _loadGaveUp; // the mask load timed out, faulted or found nothing: later placements return at once
    private static ClutterGpu? _gpu;
    private static readonly HashSet<GroundClutterPlacementData> Users = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<string, bool> Spliced = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, ClutterPolicy> Policies = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConditionalWeakTable<GroundClutterPlacementData, string> Applied = new();
    private static WeakReference<GroundClutterRenderer>? _renderer;
    private static bool _installed;
    private static volatile bool _pendingApply;
    private static readonly object VegetationLock = new();
    private static ClutterMask? _pendingVegetation;
    private static bool _vegetationDirty;
    private static bool _vegetationWanted;

    /// <summary>The variants BuildFrameResources compiles: Generate with and without SNAP_TO_MESH, GenerateCollision.</summary>
    private static readonly string[] RequiredVariants =
        [VariantKey(ClutterPatch.GenerateId, true), VariantKey(ClutterPatch.GenerateId, false), VariantKey(ClutterPatch.CollisionId, false)];

    /// <summary>User switch (config clutterMask, window checkbox).</summary>
    public static bool Enabled { get; private set; }

    public static string Status { get; private set; } = "not installed";
    public static int AppliedEcotypes { get; private set; }
    public static IReadOnlyList<ClutterRegion> Regions => _gpu?.Regions ?? [];
    public static IReadOnlyDictionary<string, ClutterPolicy> CurrentPolicies => Policies;
    public static bool Installed => _installed;

    /// <summary>True when clutter masks are on the GPU and the vegetation window can be shown (H2 has run).</summary>
    public static bool HasGpu => _gpu != null;

    /// <summary>The vegetation window on the GPU, if any (for the status line).</summary>
    public static ClutterRegion? VegetationRegion => _gpu?.VegetationRegion;

    private static string VariantKey(string id, bool options) => options ? id + "+options" : id;

    public static void Install(Harmony harmony, EarthStreamConfig config, string library)
    {
        _config = config;
        _library = library;
        Enabled = config.ClutterMask;
        _vegetationWanted = VegetationRuntime.Wanted(config);
        foreach ((string key, ClutterPolicy p) in config.ClutterPolicies)
            Policies[key] = p with { VegetationCap = config.VegetationCapFor(key) };

        Type placement = typeof(GroundClutterPlacementData);
        MethodInfo? buildPipeline = AccessTools.DeclaredMethod(typeof(ComputePipelineWrapper), nameof(ComputePipelineWrapper.BuildPipeline),
            [typeof(VkPipelineLayout), typeof(ShaderReference), typeof(global::Core.Renderer), typeof(VkSpecializationInfo?), typeof(CompileOptions?)]);
        MethodInfo? buildResources = AccessTools.DeclaredMethod(placement, "BuildResources", [typeof(StagingPool), typeof(CommandBuffer)]);
        MethodInfo? buildEcotypeData = AccessTools.DeclaredMethod(placement, "BuildEcotypeData", Type.EmptyTypes);
        MethodInfo? dispose = AccessTools.DeclaredMethod(placement, "Dispose", Type.EmptyTypes);
        MethodInfo? buildFrame = AccessTools.DeclaredMethod(typeof(GroundClutterRenderer), "BuildFrameResources", Type.EmptyTypes);
        bool paddingOk = AccessTools.Field(typeof(GroundClutterGpuResources.TextureHandles), "Padding1") != null
                         && AccessTools.Field(typeof(GroundClutterGpuResources.TextureHandles), "Padding2") != null;
        if (buildPipeline == null || buildResources == null || buildEcotypeData == null || dispose == null || buildFrame == null || !paddingOk
            || buildEcotypeData.ReturnType != typeof(GroundClutterGpuResources.EcotypeData))
        {
            Status = "stock (game changed: clutter hook targets not found)";
            Log.Warning($"Clutter mask not installed: {Status}. BuildPipeline {buildPipeline != null}, BuildResources {buildResources != null}, "
                        + $"BuildEcotypeData {buildEcotypeData != null}, Dispose {dispose != null}, BuildFrameResources {buildFrame != null}, padding {paddingOk}.");
            return;
        }

        // The masks are small (a few MB deflated); read them now, off the main thread, and wait for them in H2.
        string pyramid = config.PyramidPath;
        IReadOnlyDictionary<string, float> strengths = config.ClutterLayerStrength;
        // With the vegetation window on, one directory slot stays free for it.
        int maxStatic = _vegetationWanted ? ClutterDirectory.MaxRegions - 1 : ClutterDirectory.MaxRegions;
        _load = Task.Run(() =>
        {
            var warnings = new List<string>();
            List<LoadedMask> masks = ClutterMasks.Load(pyramid, warnings, strengths, maxStatic);
            foreach (string w in warnings)
                Log.Warning("Clutter mask: " + w);
            return masks;
        });

        harmony.Patch(buildPipeline, prefix: new HarmonyMethod(typeof(ClutterRuntime), nameof(BuildPipelinePrefix)));
        harmony.Patch(buildResources, postfix: new HarmonyMethod(typeof(ClutterRuntime), nameof(BuildResourcesPostfix)));
        harmony.Patch(buildEcotypeData, postfix: new HarmonyMethod(typeof(ClutterRuntime), nameof(BuildEcotypeDataPostfix)));
        harmony.Patch(dispose, postfix: new HarmonyMethod(typeof(ClutterRuntime), nameof(DisposePostfix)));
        harmony.Patch(buildFrame, postfix: new HarmonyMethod(typeof(ClutterRuntime), nameof(BuildFrameResourcesPostfix)));
        _installed = true;
        Status = Enabled ? "waiting for the clutter renderer" : "installed, off (clutterMask = false)";
        Log.Info($"Clutter mask hooks installed ({(Enabled ? "on" : "off")}); masks from {pyramid}.");
    }

    // ---- H1: splice the placement shaders ------------------------------------------------------------------------

    private static unsafe bool BuildPipelinePrefix(VkPipelineLayout pipelineLayout, ShaderReference shaderReference, global::Core.Renderer renderer,
        VkSpecializationInfo? specializationInfo, CompileOptions? compileOptions, ref VkPipeline __result)
    {
        string? id = null;
        try
        {
            id = shaderReference?.Id;
            if (id != ClutterPatch.GenerateId && id != ClutterPatch.CollisionId)
                return true;
            string key = VariantKey(id, compileOptions.HasValue);
            Spliced[key] = false; // until proven otherwise
            if (FailSoft.Disabled || !_installed)
                return true;
            if (shaderReference!.Mod?.Id != "Core")
            {
                Log.WarnOnce("clutter-owner-" + id, $"{id} is supplied by mod '{shaderReference.Mod?.Id}', not Core; the clutter mask leaves it alone.");
                return true;
            }

            string path = Path.GetFullPath(shaderReference.ModPath);
            SpliceResult splice = ClutterPatch.Build(File.ReadAllText(path), _library);
            if (!splice.Ok)
            {
                Log.WarnOnce("clutter-anchor-" + key, $"{path} did not splice; it stays stock and the clutter mask is off:\n  " + string.Join("\n  ", splice.Errors));
                return true;
            }

            VkShaderModule module;
            CompileOptions? own = compileOptions.HasValue ? null : ShaderCompilerResolve.GetCompileOptionsWithIncludeCallback();
            try
            {
                module = ShaderModuleUtils.FromString(renderer.Device, Encoding.UTF8.GetBytes(splice.Source!), VkShaderStageFlags.ComputeBit,
                    compileOptions ?? own, NativeText.Utf8Z(path));
            }
            catch (ShaderException ex)
            {
                Log.WarnOnce("clutter-compile-" + key, $"Spliced {path} ({key}) did not compile; it stays stock and the clutter mask is off. "
                                                       + $"Run tools/ShaderCheck to reproduce:\n{ex.Message}");
                return true;
            }
            finally
            {
                own?.Dispose();
            }

            VkPipeline pipeline;
            try
            {
                pipeline = CreatePipeline(renderer, pipelineLayout, module, specializationInfo);
            }
            finally
            {
                // A pipeline does not need its module once created (the stock options path destroys its own too).
                renderer.Device.DestroyShaderModule(module, null);
            }
            if (pipeline.IsNull())
            {
                // Never hand the renderer a null pipeline: let the stock method build this one.
                Log.WarnOnce("clutter-nullpipe-" + key, $"Spliced {path} ({key}) gave a null pipeline; it stays stock and the clutter mask is off.");
                return true;
            }
            __result = pipeline;
            Spliced[key] = true;
            return false;
        }
        catch (Exception ex)
        {
            // Nothing of ours is in place for this pipeline; the stock method builds it. No handle will be written.
            if (id != null)
                Spliced[VariantKey(id, compileOptions.HasValue)] = false;
            Log.Warning($"Clutter splice of {id} failed; that pipeline is stock and the clutter mask is off: {ex}");
            return true;
        }
    }

    private static readonly byte[] EntryPoint = "main\0"u8.ToArray();

    private static unsafe VkPipeline CreatePipeline(global::Core.Renderer renderer, VkPipelineLayout layout, VkShaderModule module, VkSpecializationInfo? specialization)
    {
        fixed (byte* entry = EntryPoint)
        {
            VkSpecializationInfo spec = specialization.GetValueOrDefault();
            var stage = new VkPipelineShaderStageCreateInfo
            {
                Module = module,
                Stage = VkShaderStageFlags.ComputeBit,
                Name = entry,
                SpecializationInfo = specialization.HasValue ? &spec : null,
            };
            var info = new VkComputePipelineCreateInfo { Layout = layout, Stage = stage };
            var pipelines = new VkPipeline[1];
            renderer.Device.CreateComputePipelines(PipelineCaches.Shared, new ReadOnlySpan<VkComputePipelineCreateInfo>(in info), null, pipelines);
            return pipelines[0];
        }
    }

    // ---- H2: upload ------------------------------------------------------------------------------------------------

    private static void BuildResourcesPostfix(GroundClutterPlacementData __instance, StagingPool stagingPool, CommandBuffer commandBuffer)
    {
        using var probe = FrameProbe.Time(FrameProbe.Section.Clutter);
        if (FailSoft.Disabled || _config == null)
            return;
        try
        {
            if (__instance.CelestialId != _config.Body)
                return;
            Users.Add(__instance);
            if (_gpu != null || _loadGaveUp)
                return;
            List<LoadedMask>? masks = null;
            string? failure = null;
            try
            {
                if (_load != null && _load.Wait(TimeSpan.FromSeconds(20)))
                    masks = _load.Result;
            }
            catch (AggregateException ex)
            {
                failure = ex.InnerException?.Message ?? ex.Message;
            }
            if ((masks == null || masks.Count == 0) && _vegetationWanted)
            {
                // No hand-baked masks (or they failed to load), but the canopy map can still thin the trees.
                if (failure != null || masks == null)
                    Log.WarnOnce("clutter-nomasks", $"Clutter mask: the hand-baked masks did not load ({failure ?? "still loading after 20 s"}); only the vegetation window applies.");
                masks = [];
            }
            else if (masks == null || masks.Count == 0)
            {
                // Wait once per run, not once per placement (each wait would hold the render thread).
                _loadGaveUp = true;
                Status = failure != null ? $"stock (mask load failed: {failure})"
                    : masks == null ? "stock (masks still loading after 20 s)" : "stock (no clutter masks in the pyramid)";
                Log.WarnOnce("clutter-nomasks", $"Clutter mask: {Status}.");
                return;
            }
            global::Core.Renderer renderer = Program.GetRenderer() ?? throw new InvalidOperationException("no renderer");
            (ClutterMask, float)? vegetation;
            lock (VegetationLock)
            {
                vegetation = _pendingVegetation is { } v ? (v, VegetationStrength) : null;
                _vegetationDirty = false;
            }
            _gpu = ClutterGpu.Create(renderer, Program.Instance.TextureSystem, masks, vegetation, stagingPool, commandBuffer);
            Log.Info($"Clutter masks uploaded: {string.Join(", ", _gpu.Regions.Select(r => $"{r.Name} L{r.Level} {r.Width}x{r.Height} (priority {r.Priority})"))}; "
                     + $"{_gpu.Bytes / 1e6:F1} MB, directory handle {_gpu.DirectoryHandle}.");
        }
        catch (Exception ex)
        {
            _gpu?.Dispose();
            _gpu = null;
            Status = "stock (mask upload failed)";
            Log.Warning($"Clutter mask upload failed; clutter stays stock: {ex}");
        }
    }

    // ---- H3: parameters --------------------------------------------------------------------------------------------

    /// <summary>True when this build may carry our handle: masks on the GPU and every placement variant spliced.</summary>
    private static bool Ready(out string why)
    {
        if (!Enabled) { why = "off"; return false; }
        if (FailSoft.Disabled) { why = "EarthStream off after an error"; return false; }
        if (!PlanetShaderSwap.IsActive) { why = "Planet.frag is stock, so no imagery is drawn"; return false; }
        if (_gpu == null || _gpu.DirectoryHandle < 0) { why = "no masks on the GPU"; return false; }
        if (_gpu.Regions.Count == 0) { why = "no mask yet (the vegetation window is still empty)"; return false; }
        foreach (string key in RequiredVariants)
        {
            if (!Spliced.TryGetValue(key, out bool ok) || !ok)
            {
                why = $"{key} pipeline is stock";
                return false;
            }
        }
        why = "";
        return true;
    }

    private static void BuildEcotypeDataPostfix(GroundClutterPlacementData __instance, ref GroundClutterGpuResources.EcotypeData __result)
    {
        if (_config == null || __instance.CelestialId != _config.Body)
            return;
        try
        {
            string ecotype = __instance.EcotypeId;
            if (__result.TextureHandles.Padding1 != 0 || __result.TextureHandles.Padding2 != 0)
            {
                Status = "stock (the game now uses EcotypeData padding)";
                Log.WarnOnce("clutter-padding", $"EcotypeData.TextureHandles padding is non-zero for {ecotype}; the game uses it now, so the clutter mask stays off.");
                return;
            }
            if (!Ready(out string why))
            {
                Applied.Remove(__instance);
                AppliedEcotypes = CountApplied();
                if (Enabled || _gpu != null)
                    Status = $"stock ({why})";
                return;
            }
            ClutterPolicy policy = PolicyFor(ecotype);
            if (!policy.Enabled)
            {
                Applied.Remove(__instance);
                AppliedEcotypes = CountApplied();
                return;
            }
            __result.TextureHandles.Padding1 = (uint)_gpu!.DirectoryHandle + 1u;
            __result.TextureHandles.Padding2 = policy.Pack();
            Applied.AddOrUpdate(__instance, ecotype);
            AppliedEcotypes = CountApplied();
            Status = $"active on {AppliedEcotypes} ecotype(s), {_gpu.Regions.Count} mask(s)";
        }
        catch (Exception ex)
        {
            // __result keeps the stock zeros.
            Log.WarnOnce("clutter-h3", $"Clutter EcotypeData postfix failed; that ecotype stays stock: {ex}");
        }
    }

    private static int CountApplied() => Applied.Count();

    public static ClutterPolicy PolicyFor(string ecotype) =>
        Policies.TryGetValue(ecotype, out ClutterPolicy p) ? p
        : Policies.TryGetValue(EarthStreamConfig.ClutterOtherKey, out ClutterPolicy other) ? other
        : ClutterPolicy.Disabled;

    // ---- H4: release -----------------------------------------------------------------------------------------------

    private static void DisposePostfix(GroundClutterPlacementData __instance)
    {
        try
        {
            Applied.Remove(__instance);
            if (!Users.Remove(__instance) || Users.Count > 0)
                return;
            _gpu?.Dispose();
            _gpu = null;
            Spliced.Clear();
            Status = "stock (clutter renderer disposed)";
        }
        catch (Exception ex)
        {
            Log.WarnOnce("clutter-dispose", $"Releasing the clutter masks failed: {ex.Message}");
        }
    }

    private static void BuildFrameResourcesPostfix(GroundClutterRenderer __instance)
    {
        try
        {
            _renderer = new WeakReference<GroundClutterRenderer>(__instance);
            string spliced = string.Join(", ", RequiredVariants.Select(k => $"{k} {(Spliced.TryGetValue(k, out bool ok) && ok ? "spliced" : "STOCK")}"));
            Ready(out string why);
            Log.Info($"Clutter renderer built: {spliced}; mask {(AppliedEcotypes > 0 ? $"active on {AppliedEcotypes} {_config?.Body} ecotype(s)" : $"not applied ({(why.Length > 0 ? why : "no ecotype enabled")})")}.");
        }
        catch (Exception ex)
        {
            Log.WarnOnce("clutter-frame", $"Clutter renderer postfix failed: {ex.Message}");
        }
    }

    // ---- run-time toggle -------------------------------------------------------------------------------------------

    /// <summary>Switches the mask on or off; the UBOs are re-uploaded and clutter regenerated on the next GUI frame.</summary>
    public static void SetEnabled(bool on)
    {
        if (on == Enabled)
            return;
        Enabled = on;
        _pendingApply = true;
    }

    /// <summary>Changes one ecotype's policy; with <paramref name="regenerate"/> the change is applied on the next frame
    /// (a slider applies once on release, not on every drag step, since each apply regenerates every Earth cell).</summary>
    public static void SetPolicy(string ecotype, ClutterPolicy policy, bool regenerate)
    {
        Policies[ecotype] = policy;
        if (regenerate)
            _pendingApply = true;
    }

    /// <summary>The vegetation window's thinning strength: <c>clutterLayerStrength { ondemand_vegetation = x }</c>, default 1.</summary>
    private static float VegetationStrength =>
        _config?.ClutterLayerStrength.TryGetValue(Bake.Layers.VegetationLayer.LayerName, out float s) == true ? s : 1f;

    /// <summary>
    /// A new vegetation window (null = none) from <see cref="VegetationRuntime"/>: uploaded, with a new directory, and
    /// clutter regenerated at the next GUI frame (or at the clutter renderer's next build when it has none yet).
    /// </summary>
    public static void SetVegetationMask(ClutterMask? mask)
    {
        lock (VegetationLock)
        {
            _pendingVegetation = mask;
            _vegetationDirty = true;
        }
        _pendingApply = true;
    }

    /// <summary>EarthStream switched off after an error: put stock clutter back at the next GUI frame.</summary>
    public static void OnFailSoft() => _pendingApply = true;

    /// <summary>Called from StarMap's after-GUI callback (the same phase as the game's own clutter debug UI).</summary>
    public static void OnGuiFrame()
    {
        if (!_pendingApply || !_installed)
            return;
        _pendingApply = false;
        try
        {
            Reapply();
        }
        catch (Exception ex)
        {
            Log.Warning($"Re-applying the clutter mask failed: {ex}");
        }
    }

    /// <summary>The game's debug-UI sequence (KSAsource.cs:259365-259376): re-upload every ecotype UBO, then regenerate.</summary>
    private static void Reapply()
    {
        if (_renderer == null || !_renderer.TryGetTarget(out GroundClutterRenderer? gcr) || _config == null)
            return;
        global::Core.Renderer? renderer = Program.GetRenderer();
        if (renderer == null)
            return;
        var renderData = new List<ClutterEcotypeRenderData>();
        var physicalData = new List<ClutterEcotypePhysicalData>();
        foreach (var (hash, placements) in gcr.PlanetPlacementData)
        {
            if (placements.Length == 0 || placements[0].CelestialId != _config.Body)
                continue;
            if (gcr.PlanetEcotypeRenderData.TryGetValue(hash, out ClutterEcotypeRenderData[]? rd))
                renderData.AddRange(rd);
            if (gcr.PlanetPhysicalData.TryGetValue(hash, out ClutterEcotypePhysicalData[]? pd))
                physicalData.AddRange(pd);
        }
        if (renderData.Count == 0 && physicalData.Count == 0)
            return;
        using (StagingPool stagingPool = renderer.Allocator.CreateStagingPool(renderer.GraphicsAndCompute, 1))
        {
            CommandBuffer commandBuffer = stagingPool.NextCommandBuffer();
            commandBuffer.Begin();
            // A new vegetation window first: PopulateEcotypeDataBuffer runs H3, which writes the new directory's handle.
            if (_gpu != null)
            {
                ClutterMask? vegetation = null;
                bool dirty;
                lock (VegetationLock)
                {
                    dirty = _vegetationDirty;
                    vegetation = _pendingVegetation;
                    _vegetationDirty = false;
                }
                if (dirty)
                {
                    try
                    {
                        _gpu.SetVegetation(renderer, vegetation is { } v ? (v, VegetationStrength) : null, stagingPool, commandBuffer);
                    }
                    catch (Exception ex)
                    {
                        // The old window and directory stay; the UBOs below still point at them.
                        Log.WarnOnce("clutter-vegetation", $"Uploading the vegetation window failed; the previous one stays: {ex.Message}");
                    }
                }
            }
            foreach (ClutterEcotypeRenderData r in renderData)
                r.PopulateEcotypeDataBuffer(stagingPool, commandBuffer);
            foreach (ClutterEcotypePhysicalData p in physicalData)
                p.PopulateEcotypeDataBuffer(stagingPool, commandBuffer);
            commandBuffer.End();
        } // disposing submits and waits
        foreach (ClutterEcotypeRenderData r in renderData)
            r.RequestRegeneration();
        foreach (ClutterEcotypePhysicalData p in physicalData)
            p.InvalidateGeneratedClutter();
        Log.Info($"Clutter mask {(Enabled && !FailSoft.Disabled ? "re-applied" : "removed")}: {renderData.Count} render and {physicalData.Count} collision ecotype(s) regenerated; {Status}.");
    }
}
