using System.Collections;
using System.Reflection;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Core;
using EarthStream.Config;
using EarthStream.Core;
using EarthStream.Core.Heights;
using EarthStream.Core.Packs;
using EarthStream.Prediction;
using EarthStream.Shader;
using EarthStream.Streaming;
using HarmonyLib;
using KSA;
using KSA.Rendering.Water.Data;

namespace EarthStream.Heights;

/// <summary>What the heights are doing, for the EarthStream window and for the parts that wait on them.</summary>
public enum HeightState
{
    /// <summary>Not installed, or given up before arming: stock ground everywhere.</summary>
    Off,
    /// <summary>Hooks installed and waiting for the arming frame; still stock on both sides.</summary>
    Staged,
    /// <summary>Real ground, drawn and physical.</summary>
    Armed,
    /// <summary>Armed, but the windows no longer move after an error: the atlas keeps what it has, physics is unchanged.</summary>
    Frozen,
}

/// <summary>
/// Real terrain heights in the stock planet mesh (research 09): state, install, the arming frame and hooks G1, G3, G5
/// and G6. G2 is <see cref="HeightModifier"/>, G4 is <see cref="HeightPipelines"/>.
/// </summary>
/// <remarks>
/// <para>Own Harmony id and own fail-soft: heights neither read nor trip <see cref="FailSoft"/>, because reverting
/// the ground after arming would move it 62 m under landed craft. Before arming any failure means "never arm": the
/// entry stays in the modifier list as a decal that adds nothing and <see cref="HeightModifier.Evaluate"/> stays a
/// no-op, so GPU and CPU are both stock. After arming a failure only freezes the windows.</para>
/// <para>Arming is all-or-nothing and happens once, in the G6 prefix (main thread, job systems idle): entry inserted
/// with a slot, pinned pages loaded, atlas created and its view written, the required Decal variants spliced, no slot
/// drift. That frame sets <see cref="HeightField.Active"/> and composes the first tiles from pinned pages.</para>
/// </remarks>
internal static class HeightRuntime
{
    public const string HarmonyId = "earthstream.heights";

    private const int LevelCount = ClipmapLayout.LevelCount;
    private const int JumpLevel = HeightPageStore.PinnedMaxLevel;
    private const int OceanMaxLevel = 12;
    private const double PrewarmRadiusM = 300;
    private const double PadPrewarmRangeM = 20_000;
    private const int PrewarmEveryFrames = 30;
    /// <summary>The camera's height up to which the windows follow it: a mountain of 4 km is about 2 pixels high from there.</summary>
    private const double PlanBelowM = 2_000_000;
    private const int FloatingWatchEveryFrames = 120;
    /// <summary>Frames G6 waits for a required pipeline variant it has not seen at all before giving up.</summary>
    private const int VariantWaitFrames = 600;
    private const int LoadWaitSeconds = 30;

    private static readonly object Gate = new();
    private static readonly object WindowGate = new();
    private static EarthStreamConfig _config = new();
    private static Harmony? _harmony;
    private static AccessTools.FieldRef<CelestialTerrain, CelestialTemplate>? _templateOf;
    private static Task<Loaded>? _load;
    private static Loaded? _loaded;
    private static volatile HeightField? _field;
    private static volatile bool _armed;
    private static volatile bool _gaveUp;
    private static bool _entryAdded;
    private static bool _rendererSeen;
    private static bool _viewWritten;
    private static int _slot = -1;
    private static int _slotDrift;
    private static long _preArmEvaluates;
    private static long _evaluateErrors;
    private static int _variantWait;
    private static int _stagedWait;
    private static HeightGpu? _gpu;
    private static Celestial? _body;
    private static double _oceanLevelM;
    private static bool _hasOcean;
    private static long _frame;

    // ---- windows (guarded by WindowGate) ----
    private static ClipmapPlan? _plan;
    private static readonly (int X, int Y, bool Wanted)[] Desired = new (int, int, bool)[LevelCount];
    /// <summary>The origin whose composed tile has reached the atlas (or was found to hold no coverage).</summary>
    private static readonly (int X, int Y, bool Done)[] Applied = new (int, int, bool)[LevelCount];
    private static readonly (int X, int Y, bool Valid)[] GpuLevels = new (int, int, bool)[LevelCount];
    private static readonly List<Tile> Ready = new();
    private static readonly Stack<byte[]> FreeBuffers = new();
    /// <summary>The camera jumped: the composer makes the finest pinned level first, from memory alone.</summary>
    private static bool _jumped, _nearCape;
    // 10.8: on-demand elevation pages published after a tile was composed make it stale (all 0 while it is off).
    private static int _publishEpoch;
    private static readonly int[] StaleEpoch = new int[LevelCount];
    private static (int Level, int X, int Y) _composing = (-1, 0, 0);
    /// <summary>The pages behind the last epochs, and the last epoch that is no longer complete in it.</summary>
    private static readonly Queue<(int Epoch, PageKey Key)> Changed = new();
    private const int ChangesKept = 4096;
    private static int _forgotten = -1;
    private static bool _headerDirty;
    private static Thread? _composerThread;
    private static readonly AutoResetEvent Wake = new(false);
    private static volatile bool _stopping;
    private static volatile bool _uploadsStopped;

    private sealed record Loaded(LayerCatalog Catalog, HeightLayerSet Layers, HeightPageStore Store, HeightField Field, ClipmapComposer Composer);

    private sealed class Tile
    {
        public int Level, Face, OriginX, OriginY;
        /// <summary>10.8: the publish epoch the tile was composed at; older than its level's stale epoch = compose again.</summary>
        public int Epoch;
        public bool Covered;
        public byte[] Rgba = [];
    }

    public static HeightState State { get; private set; } = HeightState.Off;
    public static string Status { get; private set; } = "off";
    public static bool Installed { get; private set; }
    public static Harmony? Harmony => _harmony;

    /// <summary>True from the arming frame on. Read on physics threads, so it is a plain volatile flag.</summary>
    public static bool Armed => _armed;

    /// <summary>
    /// True once the heights can no longer change their mind: not installed, given up, or armed. The imagery root
    /// and the building sampler wait for this.
    /// </summary>
    public static bool Settled => !Installed || _gaveUp || _armed;

    public static HeightField? Field => _field;
    public static HeightPageStore? Store => _loaded?.Store;
    public static HeightGpu? Gpu => _gpu;
    public static Celestial? Body => _body;
    public static string BodyId => _config.Body;
    public static double OceanLevelM => _oceanLevelM;
    public static bool HasOcean => _hasOcean;

    public static int Slot => Volatile.Read(ref _slot);
    public static int SlotDrift => Volatile.Read(ref _slotDrift);
    public static long EvaluatesAtLoad { get; private set; }
    public static long EvaluatesAtArming { get; private set; } = -1;
    public static long EvaluateErrors => Interlocked.Read(ref _evaluateErrors);
    public static int VehiclesInsideAtArming { get; private set; } = -1;

    /// <summary>Header values the EarthStream window may change at run time.</summary>
    public static float LevelBias { get; set; } = -0.5f;
    public static bool DebugTint { get; set; }
    public static bool DebugMarkers { get; set; }

    /// <summary>The entry is in the list and the heights have not given up: Decal pipelines should be spliced.</summary>
    public static bool SpliceWanted => _entryAdded && (!_gaveUp || _armed);

    /// <summary>
    /// The pyramid root the imagery should open: the heights root (sea kept, sea-bed fill) while the heights are armed,
    /// else the plain one. Only meaningful once <see cref="Settled"/>.
    /// </summary>
    public static string ImageryRoot(EarthStreamConfig config) => _armed && Directory.Exists(config.HeightsPyramidPath) ? config.HeightsPyramidPath : config.PyramidPath;

    // ---- install ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// Installs G1-G6, all or nothing. False: nothing is patched and the game is stock (see <see cref="Status"/>).
    /// Must run at immediate load, before the game creates the system.
    /// </summary>
    public static bool Install(EarthStreamConfig config, string modDir)
    {
        _config = config;
        LevelBias = config.HeightsLevelBias;
        DebugTint = config.HeightsDebugTint;
        DebugMarkers = config.HeightsDebugMarkers;
        if (config.SafeMode || !config.Heights)
        {
            Status = config.SafeMode ? "off (safe mode)" : "off (heights = false)";
            return false;
        }

        string libraryPath = Path.Combine(modDir, HeightPatch.LibraryRelativePath);
        string root = config.HeightsPyramidPath;
        // The ground that ships with the mod is enough by itself.
        if (!File.Exists(libraryPath) || (!Directory.Exists(root) && !OnDemandHeights.HasBundle(config, modDir)))
        {
            Status = !File.Exists(libraryPath) ? $"off ({libraryPath} is missing)" : $"off (heightsPyramid {root} does not exist)";
            Log.Warning($"Heights not installed: {Status}; the ground stays stock.");
            return false;
        }

        MethodInfo? setup = AccessTools.DeclaredMethod(typeof(CelestialTerrain), nameof(CelestialTerrain.SetupModifierRenderData), Type.EmptyTypes);
        FieldInfo? template = AccessTools.DeclaredField(typeof(CelestialTerrain), "_template");
        ConstructorInfo[] ctors = AccessTools.GetDeclaredConstructors(typeof(PlanetRenderer)).Where(c => !c.IsStatic).ToArray();
        MethodInfo? build = HeightPipelines.Target();
        MethodInfo? preRender = AccessTools.DeclaredMethod(typeof(PlanetRenderer), nameof(PlanetRenderer.OnPreRender),
            [typeof(ReadOnlySpan<IViewport>), typeof(CommandBuffer), typeof(int)]);
        MethodInfo? solvers = AccessTools.DeclaredMethod(typeof(Universe), nameof(Universe.ApplyVehicleSolvers), Type.EmptyTypes);
        bool templateOk = template != null && template.FieldType == typeof(CelestialTemplate);
        if (setup == null || !templateOk || ctors.Length != 1 || build == null || preRender == null || solvers == null || !solvers.IsStatic)
        {
            Status = "off (game changed: height hook targets not found)";
            Log.Warning($"Heights not installed: {Status}. SetupModifierRenderData {setup != null}, _template {templateOk}, "
                        + $"{ctors.Length} PlanetRenderer constructor(s) (expected 1), BuildPipeline {build != null}, OnPreRender {preRender != null}, "
                        + $"ApplyVehicleSolvers {solvers != null}. The ground stays stock.");
            return false;
        }

        _templateOf = AccessTools.FieldRefAccess<CelestialTerrain, CelestialTemplate>(template!);

        // 10.8: elevation on demand joins the layer set only with onDemandHeights = true (and onDemand).
        OnDemandHeights.Configure(config, modDir);

        // Catalog and pinned pages (about 100 pages) load now, beside the game's own loading; G1 waits for the result.
        _load = Task.Run(() => Load(root));

        _harmony = new Harmony(HarmonyId);
        _harmony.Patch(setup,
            prefix: new HarmonyMethod(typeof(HeightRuntime), nameof(SetupModifierRenderDataPrefix)),
            postfix: new HarmonyMethod(typeof(HeightRuntime), nameof(SetupModifierRenderDataPostfix)));
        _harmony.Patch(ctors[0], prefix: new HarmonyMethod(typeof(HeightRuntime), nameof(RendererCtorPrefix)));
        HeightPipelines.Install(_harmony, build, File.ReadAllText(libraryPath));
        _harmony.Patch(preRender, prefix: new HarmonyMethod(typeof(HeightRuntime), nameof(OnPreRenderPrefix)));
        _harmony.Patch(solvers, prefix: new HarmonyMethod(typeof(HeightRuntime), nameof(ApplyVehicleSolversPrefix)));
        MeshHoldPatch.Install(_harmony);
        if (OnDemandHeights.Layer != null)
            SavedGroundPatches.Install(_harmony);
        if (OnDemandHeights.Layer != null && config.OnDemandHeights3dep)
            PadPosePatch.Install(_harmony);
        Installed = true;
        State = HeightState.Staged;
        Status = $"staged (waiting for {config.Body}'s terrain)";
        Log.Info($"Heights: hooks installed (Harmony id {HarmonyId}); height layers from {root}.");
        return true;
    }

    private static Loaded Load(string root)
    {
        LayerCatalog catalog = LayerCatalog.Open(root, m => Log.Info("Heights: " + m));
        try
        {
            List<PackLayer> height = catalog.OfKind(LayerInfo.KindHeight).ToList();
            if (height.Count == 0 && OnDemandHeights.Layers.Count == 0)
                throw new InvalidDataException($"no height layer under {root}");
            // 10.8: with no on-demand layer this is the step 1 set exactly.
            HeightLayerSet layers = OnDemandHeights.Layers is { Count: > 0 } onDemand ? HeightLayerSet.Open(height, onDemand) : HeightLayerSet.Open(height);
            var store = new HeightPageStore(layers);
            try
            {
                store.LoadPinned();
                return new Loaded(catalog, layers, store, new HeightField(layers, store), new ClipmapComposer(layers, store));
            }
            catch
            {
                store.Dispose();
                throw;
            }
        }
        catch
        {
            catalog.Dispose();
            throw;
        }
    }

    /// <summary>Unload: unpatch, stop our threads, close the packs. The atlas stays if a renderer has it bound.</summary>
    public static void Shutdown()
    {
        _stopping = true;
        Wake.Set();
        try
        {
            _harmony?.UnpatchAll(HarmonyId);
        }
        catch (Exception ex)
        {
            Log.Warning($"Heights: unpatching failed: {ex.Message}");
        }
        _harmony = null;
        PadPosePatch.Restore();
        OnDemandHeights.Shutdown();
        try
        {
            _composerThread?.Join(TimeSpan.FromSeconds(5));
            Loaded? loaded = _loaded;
            if (loaded == null && _load is { IsCompletedSuccessfully: true } task)
                loaded = task.Result;
            // Stops the prewarm thread only; the pages stay. Once armed a physics thread may still be inside
            // Evaluate, so the packs stay open until the process goes.
            loaded?.Store.Dispose();
            if (!_armed)
                loaded?.Catalog.Dispose();
            // The planet renderer's descriptor set names the atlas view until the renderer itself goes.
            if (!_viewWritten)
                _gpu?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warning($"Heights: releasing at unload failed: {ex.Message}");
        }
    }

    /// <summary>Before arming: never arm, everything stays stock. After arming this only logs: there is no way back.</summary>
    private static void GiveUp(string reason, Exception? ex = null)
    {
        lock (Gate)
        {
            if (_armed)
            {
                Log.Error($"Heights: {reason} after arming; the heights stay armed. {ex}");
                return;
            }
            if (_gaveUp)
                return;
            _gaveUp = true;
            State = HeightState.Off;
            Status = $"stock ({reason})";
        }
        if (ex != null)
            Log.Error($"Heights: {reason}; never arming this session, the ground stays stock. {ex}");
        else
            Log.Warning($"Heights: {reason}; never arming this session, the ground stays stock.");
    }

    /// <summary>After arming: the windows stop where they are. Physics keeps the real ground.</summary>
    private static void Freeze(string where, Exception ex)
    {
        if (_uploadsStopped)
            return;
        _uploadsStopped = true;
        if (_armed)
        {
            State = HeightState.Frozen;
            Status = $"frozen ({where}: {ex.GetType().Name})";
        }
        Log.Error($"Heights: {where} threw; uploads stop and the atlas keeps its content. Physics is unchanged. {ex}");
    }

    // ---- G2 support ------------------------------------------------------------------------------------------------

    /// <summary>
    /// The slot is recorded at the first ToRenderData call of the session and returned ever after, whatever index is
    /// offered: PlanetRenderer.ApplyModifierChanges recounts the indices but does not rewrite descriptor binding 13
    /// (KSAsource 190555-190576), so the atlas stays bound where it was first written.
    /// </summary>
    public static int RecordSlot(int offered)
    {
        int slot = Interlocked.CompareExchange(ref _slot, offered, -1);
        if (slot < 0)
            return offered;
        if (offered != slot)
        {
            Interlocked.Increment(ref _slotDrift);
            if (!_armed)
                GiveUp($"modifier texture slot drift before arming (recorded {slot}, offered {offered})");
            else if (offered > slot)
                Log.Error($"Heights: another textured modifier now claims slot {slot} (offered {offered}); the heights keep reading slot {slot}.");
            else
                Log.Error($"Heights: modifier texture slots shifted (recorded {slot}, offered {offered}); the heights keep slot {slot}, where the atlas is bound.");
        }
        return slot;
    }

    public static void CountPreArmEvaluate() => Interlocked.Increment(ref _preArmEvaluates);

    public static void CountEvaluateError(Exception ex)
    {
        if (Interlocked.Increment(ref _evaluateErrors) == 1)
            Log.Error($"Heights: the height function threw; that call kept the stock height. Counted from here on. {ex}");
    }

    /// <summary>The one dry-land test of O1-O3 (research 09 §5.5): the layer's own height at that direction.</summary>
    public static bool IsDryLand(double3 positionCcf)
    {
        HeightField? field = _field;
        if (field == null)
            return false;
        bool sampled = field.TrySample(new Vec3d(positionCcf.X, positionCcf.Y, positionCcf.Z), out float h, out float c);
        return DryLandRule.IsDryLand(sampled, c, h, _oceanLevelM);
    }

    // ---- G1: the entry ---------------------------------------------------------------------------------------------

    private static void SetupModifierRenderDataPrefix(CelestialTerrain __instance)
    {
        if (_gaveUp && !_armed)
            return;
        try
        {
            // A caller is a Parallel.ForEach over every body: filter before taking the lock.
            CelestialTemplate? template = _templateOf!(__instance);
            if (template == null || template.Id != _config.Body || template.TerrainReference == null || __instance.ModifiersRenderData != null)
                return;
            lock (Gate)
                EnsureEntry(template.TerrainReference);
        }
        catch (Exception ex)
        {
            GiveUp("adding the height entry failed", ex);
        }
    }

    private static void SetupModifierRenderDataPostfix(CelestialTerrain __instance)
    {
        // The stock method has just run UpdateApproxTerrainAltitudes: 4096 accurate samples, all no-ops for us.
        if (!_armed && _templateOf!(__instance)?.Id == _config.Body)
            EvaluatesAtLoad = Interlocked.Read(ref _preArmEvaluates);
    }

    private static void EnsureEntry(TerrainReference terrain)
    {
        List<ModifierReference> modifiers = terrain.ProceduralModifiers.Modifiers;
        if (modifiers.Any(m => m.Key == HeightModifier.EntryKey))
            return;

        int used = modifiers.Where(m => m.Enabled && (m.Requirements & ProceduralModifiersRenderData.ModifierRequirements.Texture) != 0)
            .Sum(m => m.TextureReferences.Count);
        if (used > ProceduralModifiersRenderData.NUM_TEXTURES - 1)
        {
            GiveUp($"no free modifier texture slot ({used} of {ProceduralModifiersRenderData.NUM_TEXTURES} in use)");
            return;
        }

        if (_loaded == null)
        {
            try
            {
                if (!_load!.Wait(TimeSpan.FromSeconds(LoadWaitSeconds)))
                {
                    GiveUp($"the height layers were still loading after {LoadWaitSeconds} s");
                    return;
                }
                _loaded = _load.Result;
            }
            catch (AggregateException ex)
            {
                GiveUp($"the height layers did not load: {ex.InnerException?.Message ?? ex.Message}");
                return;
            }
            _field = _loaded.Field;
            Log.Info($"Heights: {_loaded.Layers.Count} height layer(s), L{_loaded.Layers.MinLevel}..L{_loaded.Layers.MaxLevel}, "
                     + $"{_loaded.Store.PinnedPages} pinned pages loaded.");
        }

        var entry = new HeightModifier();
        entry.OnDataLoad(null!);
        modifiers.Add(entry);
        terrain.ProcessModifiers();
        _entryAdded = true;
        Status = "staged (entry added, waiting for the planet renderer)";
        Log.Info($"Heights: entry {HeightModifier.EntryKey} added to {_config.Body} ({used} modifier texture slot(s) were in use).");
    }

    // ---- G3: the atlas ---------------------------------------------------------------------------------------------

    private static void RendererCtorPrefix(global::Core.Renderer renderer, GpuTextureSystem textureSystem)
    {
        if (!_entryAdded || (_gaveUp && !_armed))
            return;
        try
        {
            int slot = Slot;
            Celestial? body = FindBody();
            ProceduralModifiersRenderData? data = body?.TerrainModifiersRenderData;
            if (slot < 0 || slot >= ProceduralModifiersRenderData.NUM_TEXTURES || data == null)
            {
                GiveUp(data == null ? $"{_config.Body} has no modifier render data at renderer creation" : $"no usable modifier texture slot ({slot})");
                return;
            }
            _gpu ??= new HeightGpu(renderer, textureSystem);
            // The constructor that follows copies this array into descriptor binding 13 (KSAsource 189915-189939).
            data.ModifierTexturesImageViews[slot] = _gpu.View;
            _viewWritten = true;
            _body = body;
            OceanReference? ocean = body!.BodyTemplate.OceanReference;
            _hasOcean = ocean != null;
            _oceanLevelM = ocean != null ? (double)ocean.Level : 0.0;
            _rendererSeen = true;
            if (!_armed)
                Status = "staged (atlas bound, waiting for the arming frame)";
        }
        catch (Exception ex)
        {
            GiveUp("creating or binding the height atlas failed", ex);
        }
    }

    private static Celestial? FindBody()
    {
        CelestialSystem? system = Universe.CurrentSystem;
        if (system == null)
            return null;
        foreach (Astronomical a in system.All.AsSpan())
        {
            if (a is Celestial c && c.Id == _config.Body)
                return c;
        }
        return null;
    }

    // ---- G5: uploads -----------------------------------------------------------------------------------------------

    private static void OnPreRenderPrefix(CommandBuffer commandBuffer, int frameIndex)
    {
        using var probe = FrameProbe.Time(FrameProbe.Section.Heights);
        HeightGpu? gpu = _gpu;
        if (gpu == null || _uploadsStopped)
            return;
        try
        {
            Span<int> tiles = stackalloc int[HeightGpu.TilesPerFrame];
            int count = 0;
            bool header = false;
            if (Monitor.TryEnter(WindowGate)) // else next frame, as in PlanWindows
            try
            {
                while (Ready.Count > 0 && count < HeightGpu.TilesPerFrame)
                {
                    Tile tile = Ready[0];
                    Ready.RemoveAt(0);
                    int n = tile.Level - ClipmapLayout.MinLevel;
                    if (IsWanted(tile))
                    {
                        // A tile with no coverage is not uploaded; its level just stops being valid (research 09 §4.2).
                        if (tile.Covered)
                        {
                            tile.Rgba.AsSpan(0, ClipmapLayout.TileBytes).CopyTo(gpu.TileStaging(frameIndex, count));
                            tiles[count++] = ClipmapLayout.TileForLevel(tile.Level);
                        }
                        GpuLevels[n] = (tile.OriginX, tile.OriginY, tile.Covered);
                        Applied[n] = (tile.OriginX, tile.OriginY, tile.Epoch >= StaleEpoch[n]);
                        _headerDirty = true;
                    }
                    FreeBuffers.Push(tile.Rgba);
                }
                header = _headerDirty && _armed;
                if (header)
                {
                    ClipmapLayout.WriteHeader(gpu.HeaderStaging(frameIndex), BuildHeader());
                    _headerDirty = false;
                }
            }
            finally
            {
                Monitor.Exit(WindowGate);
            }
            gpu.Record(commandBuffer, frameIndex, tiles[..count], header);
            if (count > 0)
                Wake.Set();
        }
        catch (Exception ex)
        {
            Freeze("the height upload", ex);
        }
    }

    private static bool IsWanted(Tile tile)
    {
        int n = tile.Level - ClipmapLayout.MinLevel;
        return _plan != null && tile.Face == _plan.WindowFace && Desired[n].Wanted && Desired[n].X == tile.OriginX && Desired[n].Y == tile.OriginY;
    }

    private static ClipmapHeader BuildHeader()
    {
        HeightLayerSet layers = _loaded!.Layers;
        var header = new ClipmapHeader
        {
            Armed = true,
            DebugTint = DebugTint,
            CapeSurvey = OnDemandHeights.FullSurvey,
            MinLevel = layers.MinLevel,
            MaxLevel = layers.MaxLevel,
            WindowFace = _plan?.WindowFace ?? 0,
            OceanMaxLevel = Math.Min(OceanMaxLevel, layers.MaxLevel),
            LevelBias = LevelBias,
            SagK = _config.HeightsSagK,
            SagCapM = _config.HeightsSagCapM,
            OceanD0M = _config.HeightsOceanMaskD0M,
            OceanD1M = _config.HeightsOceanMaskD1M,
        };
        for (int n = 0; n < LevelCount; n++)
            header.Levels[n] = (GpuLevels[n].X, GpuLevels[n].Y, GpuLevels[n].Valid);
        return header;
    }

    /// <summary>The EarthStream window changed a header value: send the header again.</summary>
    public static void MarkHeaderDirty()
    {
        lock (WindowGate)
            _headerDirty = true;
    }

    // ---- G6: arming, windows, prewarm ------------------------------------------------------------------------------

    private static void ApplyVehicleSolversPrefix()
    {
        using var probe = FrameProbe.Time(FrameProbe.Section.Solvers);
        if (!_armed)
        {
            if (_gaveUp)
                return;
            if (!_entryAdded || !_rendererSeen)
            {
                // A system is running and still no entry or no renderer: settle, so nothing waits on the heights for ever.
                if (Universe.CurrentSystem != null && ++_stagedWait > VariantWaitFrames)
                    GiveUp(!_entryAdded ? $"the running system never set up terrain modifiers for '{_config.Body}'" : "the planet renderer was never built");
                return;
            }
            try
            {
                TryArm();
            }
            catch (Exception ex)
            {
                GiveUp("the arming frame failed", ex);
            }
            if (!_armed)
                return;
        }
        if (_uploadsStopped)
            return;
        try
        {
            Frame();
        }
        catch (Exception ex)
        {
            Freeze("the height window plan", ex);
        }
    }

    private static void TryArm()
    {
        Loaded? loaded = _loaded;
        HeightGpu? gpu = _gpu;
        Celestial? body = _body;
        if (Universe.CurrentSystem == null || body == null)
            return;
        int slot = Slot;
        if (loaded == null || gpu == null || !_viewWritten || gpu.Handle < 0 || slot < 0 || slot >= ProceduralModifiersRenderData.NUM_TEXTURES)
        {
            GiveUp("the atlas or the pinned pages are missing at the arming frame");
            return;
        }
        if (SlotDrift != 0)
        {
            GiveUp("modifier texture slot drift before arming");
            return;
        }
        foreach (string variant in HeightPipelines.RequiredVariants())
        {
            if (HeightPipelines.Result(variant) is not { } ok)
            {
                // Not built yet (all five are built inside the PlanetRenderer constructor today, KSAsource 189548-189557,
                // 257577-257590, 259689-259703): give a later game version a moment before calling it missing.
                if (++_variantWait > VariantWaitFrames)
                    GiveUp($"the {variant} Decal pipeline was never built");
                return;
            }
            if (!ok)
            {
                GiveUp($"the {variant} Decal pipeline could not be spliced");
                return;
            }
        }

        lock (Gate)
        {
            if (_gaveUp)
                return;
            EvaluatesAtArming = Interlocked.Read(ref _preArmEvaluates);
            loaded.Field.Active = true;
            _armed = true;
            PadPosePatch.Refresh();
            State = HeightState.Armed;
            Status = "armed";
        }
        lock (WindowGate)
        {
            for (int i = 0; i < 2; i++)
                FreeBuffers.Push(new byte[ClipmapLayout.TileBytes]);
            _headerDirty = true;
        }
        _composerThread = new Thread(ComposerLoop) { IsBackground = true, Name = "EarthStream height composer", Priority = ThreadPriority.BelowNormal };
        _composerThread.Start();
        // Ground that is there already is read now, not while a craft is being put on it.
        foreach (LocationReference location in body.BodyTemplate.Locations)
        {
            var dir = new Vec3d(location.ForwardCcf.X, location.ForwardCcf.Y, location.ForwardCcf.Z);
            if (loaded.Field.FinestLevelAt(dir) > JumpLevel)
                loaded.Store.Prewarm(dir, PrewarmRadiusM);
        }

        long extra = EvaluatesAtArming - EvaluatesAtLoad;
        Log.Info($"Heights: armed. Slot {slot}, atlas handle {gpu.Handle}, splices {HeightPipelines.Summary()}, "
                 + $"{EvaluatesAtLoad} height calls at load and {extra} more before arming{(extra > 0 ? " (those callers saw stock ground)" : "")}.");
        AfterArming(body);
    }

    /// <summary>What must follow arming at once: stale physics terrain, craft already resting on stock ground, the slab warning.</summary>
    private static void AfterArming(Celestial body)
    {
        int inside = 0;
        try
        {
            FieldInfo? updateState = AccessTools.DeclaredField(typeof(Vehicle), "_threadWorkerUpdateState");
            foreach (Vehicle vehicle in Universe.CurrentSystem!.All.OfType<Vehicle>())
            {
                // Tiles sampled before this frame hold stock heights (KSAsource 251113: Invalidate flushes them).
                ((updateState?.GetValue(vehicle) as VehicleUpdateState)?.Bubble)?.TerrainGrid.Invalidate();
                if (!TryGroundDirection(vehicle, body, out double3 ccf))
                    continue;
                if (_field!.TrySample(new Vec3d(ccf.X, ccf.Y, ccf.Z), out _, out float c) && c > 0f)
                {
                    inside++;
                    // Its cached terrain radius is stock until it moves 0.25 m sideways (KSAsource 253535-253568).
                    Log.Warning($"Heights: vehicle '{vehicle.Id}' was already inside height coverage at arming; its radar altitude reads the stock ground until it moves.");
                }
            }
            if (updateState == null)
                Log.Warning("Heights: Vehicle._threadWorkerUpdateState not found; existing physics terrain tiles were not flushed at arming.");
        }
        catch (Exception ex)
        {
            Log.Warning($"Heights: the check of existing vehicles at arming failed: {ex.Message}");
        }
        VehiclesInsideAtArming = inside;

        try
        {
            // KSAStarship main puts a concrete slab at the pad whose collider stands up to 2.4 m above the real ground.
            object? collection = AccessTools.Field(typeof(ModLibrary), "AllStaticSubObjects")?.GetValue(null);
            MethodInfo? getList = collection == null ? null : AccessTools.Method(collection.GetType(), "GetList", Type.EmptyTypes);
            if (getList?.Invoke(collection, null) is IEnumerable templates
                && templates.OfType<StaticSubObjectTemplate>().Any(t => EarthStreamConfig.DefaultHideGroundObjects.Contains(t.Id)))
                Log.Warning("Heights: KSAStarship's pad slab is present; its collider is an invisible floor above the real ground until that mod drops its own ground.");
        }
        catch (Exception ex)
        {
            Log.WarnOnce("heights-slab", $"Heights: the pad slab check failed: {ex.Message}");
        }
    }

    internal static bool TryGroundDirection(Vehicle vehicle, Celestial body, out double3 positionCcf)
    {
        positionCcf = default;
        if (vehicle.Parent is not Celestial parent || parent.Id != body.Id)
            return false;
        vehicle.GetPhysicsStates().GetStatesCcf(out positionCcf, out _, out _);
        return positionCcf.LengthSquared() > 0;
    }

    private static int _lastCapeLevel = -2;

    private static void Frame()
    {
        Celestial? body = _body;
        Loaded loaded = _loaded!;
        if (Universe.CurrentSystem == null || body == null)
            return;
        _frame++;

        Camera camera = Program.MainViewport.GetCamera();
        double3 cameraCcf = body.GetPositionCce(camera.PositionEcl).Transform(body.GetCce2Ccf());
        if (!(cameraCcf.LengthSquared() > 0))
            return;
        var cameraDir = new Vec3d(cameraCcf.X, cameraCcf.Y, cameraCcf.Z);
        int face = CubeMap.DirectionToFaceUv(cameraDir, out double u, out double v);
        // From far out no hill shows, and the windows would run after a camera that goes round the Earth. Left where they are, the
        // ground round the craft is still there when the map view is closed.
        if (_plan == null || cameraDir.Length - body.MeanRadius < PlanBelowM)
            PlanWindows(loaded, face, u, v, OnDemandHeights.CapeActive &&
                (cameraDir - PadGround.CapeDirection * body.MeanRadius).Length < 3000);

        if (_frame % PrewarmEveryFrames == 1)
        {
            Prewarm(loaded.Store, body, cameraDir);
            if ((cameraDir - PadGround.CapeDirection * body.MeanRadius).Length < 3000)
            {
                int level = GpuLevelAt(PadGround.CapeDirection);
                if (_lastCapeLevel != level)
                {
                    _lastCapeLevel = level;
                    loaded.Field.TrySample(PadGround.CapeDirection, out float height, out float coverage);
                    Log.Info($"Heights: LC-39A bare earth {height:F2} m coverage {coverage:F3}, finest GPU window {level}, "
                             + $"survey {OnDemandHeights.CapeActive}, plate {Buildings.BuildingRuntime.PlateVisible}.");
                }
            }
            else _lastCapeLevel = -2;
        }
        if (OnDemandHeights.Layer != null)
            OnDemandHeights.Frame(loaded.Field, body, cameraCcf);   // 10.8; never throws
        if (_frame % FloatingWatchEveryFrames == 2 && _hasOcean && _config.HeightsOceanContactFix)
            WatchFloating(body);
        if (DebugMarkers && camera.NearbyCelestial == body)
        {
            try
            {
                body.DebugDrawTerrainHeight(camera);
            }
            catch (Exception ex)
            {
                DebugMarkers = false;
                Log.Warning($"Heights: the terrain-height markers failed and are off: {ex.Message}");
            }
        }
    }

    private static void PlanWindows(Loaded loaded, int face, double u, double v, bool nearCape)
    {
        // The composer holds it for moments, but it may be put aside with it while every core bakes: next frame, then.
        if (!Monitor.TryEnter(WindowGate)) return;
        try
        {
            ClipmapPlan plan = ClipmapWindows.Plan(loaded.Layers, face, u, v, _plan);
            bool faceChanged = _plan == null || _plan.WindowFace != plan.WindowFace;
            _plan = plan;
            bool missing = false;
            for (int n = 0; n < LevelCount; n++)
            {
                var level = plan.Levels[n];
                bool wanted = level.Anchored || plan.CameraOnWindowFace;
                // Another face's texels, or a camera off the window face: the old window must not be read. After a jump on the
                // same face it still shows the right ground where it lies, until its successor is there.
                bool drop = faceChanged || (!level.Anchored && !plan.CameraOnWindowFace);
                if (drop)
                {
                    if (GpuLevels[n].Valid)
                    {
                        GpuLevels[n].Valid = false;
                        _headerDirty = true;
                    }
                    Applied[n].Done = false;
                }
                Desired[n] = (level.OriginX, level.OriginY, wanted);
                missing |= wanted && !(Applied[n].Done && Applied[n].X == level.OriginX && Applied[n].Y == level.OriginY);
            }
            if (faceChanged)
                _headerDirty = true;

            // Never composed here: a tile takes 100 ms and more, and a camera going round the Earth in the map view jumps all the time.
            _nearCape = nearCape;
            _jumped |= plan.Jump;
            if (missing)
                Wake.Set();
        }
        finally
        {
            Monitor.Exit(WindowGate);
        }
    }

    /// <summary>
    /// The one composer thread: coarse to fine, one tile at a time, loading pages through the store's composer cache
    /// so neither the main thread nor the physics LRU ever waits on it. A tile is queued only when complete.
    /// </summary>
    private static void ComposerLoop()
    {
        ClipmapComposer composer = _loaded!.Composer;
        // What each level was last composed to (4 MB each), this thread's own: the next tile takes over all that has not changed.
        var last = new (int Face, int Epoch, ComposedTile Tile)?[LevelCount];
        while (!_stopping && !_uploadsStopped)
        {
            Tile? job = null;
            HashSet<PageKey>? changed = null;
            bool jump = false;
            lock (WindowGate)
            {
                if (_plan != null && FreeBuffers.Count > 0)
                {
                    if (_jumped)
                    {
                        // The gap under the camera first. With an on-demand layer (never pinned) a stopgap, composed again in full.
                        _jumped = false;
                        int n = JumpLevel - ClipmapLayout.MinLevel;
                        if (!_nearCape && _plan.CameraOnWindowFace && !_plan.Levels[n].Anchored && JumpLevel <= _loaded!.Layers.MaxLevel)
                        {
                            jump = true;
                            job = new Tile { Level = JumpLevel, Face = _plan.WindowFace, OriginX = Desired[n].X, OriginY = Desired[n].Y, Rgba = FreeBuffers.Pop(),
                                Epoch = _loaded!.Layers.HasDynamic ? -1 : _publishEpoch };
                            _composing = (JumpLevel, job.OriginX, job.OriginY);
                        }
                    }
                    // First the windows the camera has moved on from, then those with new pages in them.
                    for (int i = 0; i < 2 * LevelCount && job == null; i++)
                    {
                        // New pages go into the finest windows first: ground that sharpened in a coarse one must not fall back as the camera comes near.
                        // The embedded Cape survey is already resident. A pinned-only coarse
                        // stopgap would lose it while the lower-resolution windows load.
                        int n = i < LevelCount ? (_nearCape ? LevelCount - 1 - i : i) : 2 * LevelCount - 1 - i;
                        var want = Desired[n];
                        if (i < LevelCount && GpuLevels[n].Valid && GpuLevels[n].X == want.X && GpuLevels[n].Y == want.Y)
                            continue;
                        int level = ClipmapLayout.MinLevel + n;
                        if (!want.Wanted || (Applied[n].Done && Applied[n].X == want.X && Applied[n].Y == want.Y)
                            || Ready.Any(t => t.Level == level && t.OriginX == want.X && t.OriginY == want.Y && t.Face == _plan.WindowFace && t.Epoch >= StaleEpoch[n]))
                            continue;
                        job = new Tile { Level = level, Face = _plan.WindowFace, OriginX = want.X, OriginY = want.Y, Rgba = FreeBuffers.Pop(), Epoch = _publishEpoch };
                        _composing = (level, want.X, want.Y);
                        if (last[n] is { } l && l.Face == job.Face && l.Epoch > _forgotten)
                            changed = [.. Changed.Where(c => c.Epoch > l.Epoch && c.Key.Level <= level).Select(c => c.Key)];
                    }
                }
            }
            if (job == null)
            {
                Wake.WaitOne(250);
                continue;
            }
            try
            {
                int n = job.Level - ClipmapLayout.MinLevel;
                ComposedTile? old = changed == null ? null : last[n]!.Value.Tile;
                job.Covered = composer.ComposeTile(job.Level, job.Face, job.OriginX, job.OriginY, job.Rgba, pinnedOnly: jump, old, changed);
                if (!jump)
                {
                    byte[] keep = last[n]?.Tile.Rgba ?? new byte[ClipmapLayout.TileBytes];
                    job.Rgba.AsSpan(0, ClipmapLayout.TileBytes).CopyTo(keep);
                    last[n] = (job.Face, job.Epoch, new ComposedTile(job.OriginX, job.OriginY, job.Covered, keep));
                }
            }
            catch (Exception ex)
            {
                Freeze("the height composer", ex);
                return;
            }
            lock (WindowGate)
            {
                _composing = (-1, 0, 0);
                if (IsWanted(job))
                    Ready.Add(job);
                else
                    FreeBuffers.Push(job.Rgba);
            }
        }
    }

    private static void Prewarm(HeightPageStore store, Celestial body, Vec3d cameraDir)
    {
        store.Prewarm(cameraDir, PrewarmRadiusM);
        foreach (Vehicle vehicle in Universe.CurrentSystem!.All.OfType<Vehicle>())
        {
            if (vehicle.HasPhysicsBubble && TryGroundDirection(vehicle, body, out double3 p))
                store.Prewarm(new Vec3d(p.X, p.Y, p.Z), PrewarmRadiusM);
        }
        if (PredictorRuntime.LastSet?.ImpactDirection is { } impact)
            store.Prewarm(impact, PrewarmRadiusM);
        Vec3d camera = cameraDir.Normalized();
        double range = PadPrewarmRangeM / body.MeanRadius;
        foreach (LocationReference location in body.BodyTemplate.Locations)
        {
            double3 d = location.ForwardCcf;
            var dir = new Vec3d(d.X, d.Y, d.Z);
            if ((dir.Normalized() - camera).Length < range)
                store.Prewarm(dir, PrewarmRadiusM);
        }
    }

    /// <summary>
    /// O1 leaves a Floating craft its stock ocean radius even over dry real ground (research 09 §5.5), so such a
    /// craft sits at sea level inside the drawn ground until it wakes. Named here once each, since O1 cannot see names.
    /// </summary>
    private static void WatchFloating(Celestial body)
    {
        foreach (Vehicle vehicle in Universe.CurrentSystem!.All.OfType<Vehicle>())
        {
            if (vehicle.Situation == Situation.Floating && TryGroundDirection(vehicle, body, out double3 p) && IsDryLand(p))
                Log.WarnOnce("heights-floating-" + vehicle.Id,
                    $"Heights: vehicle '{vehicle.Id}' is Floating where the real ground is dry; it keeps the stock sea level until it wakes.");
        }
    }

    /// <summary>On-demand pages were published or taken back: the windows they lie in are composed again, where they lie.</summary>
    internal static void PagesChanged(IReadOnlyList<PageKey> pages)
    {
        PadPosePatch.GroundChanged(pages);
        Buildings.BuildingRuntime.GroundChanged(pages);
        lock (WindowGate)
        {
            _headerDirty = true;
            _publishEpoch++;
            foreach (PageKey key in pages)
                Changed.Enqueue((_publishEpoch, key));
            while (Changed.Count > ChangesKept)
                _forgotten = Changed.Dequeue().Epoch;
            int face = _plan?.WindowFace ?? 0;
            for (int n = 0; n < LevelCount; n++)
            {
                var (x, y, _) = Desired[n];
                if (!pages.Any(k => ClipmapWindows.Touches(k, face, ClipmapLayout.MinLevel + n, x, y, x + ClipmapLayout.TileSize, y + ClipmapLayout.TileSize)))
                    continue;
                StaleEpoch[n] = _publishEpoch;
                Applied[n].Done = false;
            }
        }
        Wake.Set();
    }

    // ---- for the EarthStream window --------------------------------------------------------------------------------

    public readonly record struct WindowInfo(int Level, int OriginX, int OriginY, bool Valid, bool Anchored, bool Wanted);

    public static int WindowFace { get { lock (WindowGate) return _plan?.WindowFace ?? -1; } }

    public static void CopyWindows(Span<WindowInfo> destination)
    {
        lock (WindowGate)
        {
            for (int n = 0; n < LevelCount && n < destination.Length; n++)
                destination[n] = new WindowInfo(ClipmapLayout.MinLevel + n, GpuLevels[n].X, GpuLevels[n].Y, GpuLevels[n].Valid,
                    _plan?.Levels[n].Anchored ?? false, Desired[n].Wanted);
        }
    }

    public static (int Ready, int Composing) ComposerQueue { get { lock (WindowGate) return (Ready.Count, _composing.Level); } }

    /// <summary>The finest valid window that can serve a point (the shader's own rule, bias aside), -1 if none.</summary>
    public static int GpuLevelAt(Vec3d dirCcf)
    {
        int face = CubeMap.DirectionToFaceUv(dirCcf, out double u, out double v);
        lock (WindowGate)
        {
            if (_plan == null || face != _plan.WindowFace)
                return -1;
            for (int n = LevelCount - 1; n >= 0; n--)
            {
                if (!GpuLevels[n].Valid)
                    continue;
                int level = ClipmapLayout.MinLevel + n;
                double x = HeightLevelMath.TexelCoord(u, level) - 0.5 - GpuLevels[n].X, y = HeightLevelMath.TexelCoord(v, level) - 0.5 - GpuLevels[n].Y;
                if (x >= 2 && y >= 2 && x < ClipmapLayout.TileSize - 3 && y < ClipmapLayout.TileSize - 3)
                    return level;
            }
            return -1;
        }
    }
}
