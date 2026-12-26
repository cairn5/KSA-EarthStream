using System.Reflection;
using System.Runtime.Loader;
using EarthStream.Buildings;
using EarthStream.Clutter;
using EarthStream.Config;
using EarthStream.Gpu;
using EarthStream.Gui;
using EarthStream.Heights;
using EarthStream.OnDemand;
using EarthStream.Params;
using EarthStream.Prediction;
using EarthStream.Shader;
using HarmonyLib;
using KSA;
using StarMap.API;

namespace EarthStream;

/// <summary>
/// StarMap entry point. At immediate load it reads the [EarthStream] table of mod.toml and installs the Harmony
/// patches: the Planet.frag swap (<see cref="PlanetShaderSwap"/>), the parameter channel
/// (<see cref="ParamsChannel"/>) and the imagery streaming (<see cref="VtRuntime"/>). Every step fails soft: whatever
/// cannot install is logged and the game stays stock, and an exception inside any hook later switches EarthStream
/// off for the session (<see cref="FailSoft"/>). With <c>safeMode = true</c> only the shader swap is installed,
/// showing the debug checker, with no imagery streaming. Real terrain heights (<see cref="HeightRuntime"/>, mod.toml
/// <c>heights</c>) have their own Harmony id and their own fail-soft, and are off by default and in safe mode.
/// </summary>
[StarMapMod]
public sealed class EarthStreamMod
{
    private const string HarmonyId = "earthstream";
    private const string TestedGameVersion = "v2026.12.16.6121";

    private static Harmony? _harmony;

    [StarMapImmediateLoad]
    public void OnImmediateLoad(Mod mod)
    {
        try
        {
            // Before anything touches an EarthStream.Core type.
            InstallDependencyFallback(Path.GetFullPath(mod.DirectoryPath));
            Load(mod);
        }
        catch (Exception ex)
        {
            Log.Error($"Load failed; the game stays stock: {ex}");
            Unpatch();
        }
    }

    private static void Load(Mod mod)
    {
        string modDir = Path.GetFullPath(mod.DirectoryPath);
        string gameVersion = VersionInfo.Current.VersionString;
        Log.Info($"Loading from {modDir} (game {gameVersion}, tested on {TestedGameVersion}).");
        if (gameVersion != TestedGameVersion)
            Log.Warning($"Untested game version {gameVersion}; every hook still checks its target and falls back to stock.");

        var warnings = new List<string>();
        EarthStreamConfig parsed = EarthStreamConfig.Load(modDir, warnings, out bool localUsed);
        foreach (string w in warnings)
            Log.Warning("Config: " + w);
        if (localUsed)
            Log.Info($"Config: {Path.Combine(modDir, EarthStream.Core.ModPaths.LocalConfigFileName)} laid over mod.toml.");
        EarthStreamConfig config = OnDemandRuntime.WithUserSettings(parsed.Effective());
        if (config.SafeMode)
            Log.Info("safeMode = true: only the Planet.frag swap is installed, with the debug overlays and the anchored checker; "
                     + "no imagery streaming. Set safeMode = false in mod.toml once this launch looks right.");
        Log.Info($"Config: body {config.Body}, data {config.DataRootPath}, cache {config.CacheRootPath}, injection {config.ShaderInjection}, variant {config.Variant}, "
                 + $"debug {config.DebugMode}, streaming {config.Streaming}, safe mode {config.SafeMode}.");

        ParamsChannel.BodyId = config.Body;
        ParamsChannel.DebugMode = config.DebugMode;
        ParamsChannel.DebugOpacity = config.DebugOpacity;
        DebugWindow.Configure(config.ShowWindow, config.WindowHotkey);
        ModsMenu.Install();
        FrameProbe.Enabled = config.FrameProbe;
        FrameProbe.LogPauses = config.PredictTelemetry;
        GcPacer.Start(config.SafeMode ? 0 : config.GcPaceMs);

        // Buildings do not depend on the shader swap: they have their own Harmony id and their own fail-soft, and are
        // off in safe mode. Installing must happen now, before the game's ModLibrary.Bind (see BuildingRuntime).
        try
        {
            BuildingRuntime.Install(config);
        }
        catch (Exception ex)
        {
            Log.Error($"Buildings could not install; the game draws none: {ex}");
            BuildingRuntime.Shutdown();
        }

        try
        {
            LaunchSites.Configure(config.SiteRoots);
            CityRuntime.Install(config, modDir);
        }
        catch (Exception ex)
        {
            Log.Error($"On-demand buildings could not install; none are drawn: {ex}");
            CityRuntime.Shutdown();
        }

        // Ground EarthStream takes over from another mod (KSAStarship's pad slab): its own Harmony id, its own fail-soft.
        try
        {
            GroundOverride.Install(config);
        }
        catch (Exception ex)
        {
            Log.Error($"Ground override could not install; the other mod's ground stays: {ex}");
            GroundOverride.Shutdown();
        }

        InstallHeights(modDir, config);

        if (!config.ShaderInjection)
        {
            Log.Info("shaderInjection = false: Planet.frag stays stock and no patches are installed.");
            return;
        }

        string libraryPath = Path.Combine(modDir, PlanetFragPatch.LibraryRelativePath);
        if (!File.Exists(libraryPath))
        {
            Log.Warning($"{libraryPath} is missing; Planet.frag stays stock.");
            return;
        }

        _harmony = new Harmony(HarmonyId);
        // The channel only writes while the swap is active, so install it first: a half-installed pair is harmless.
        bool channel = ParamsChannel.Install(_harmony);
        bool swap = channel && PlanetShaderSwap.Install(_harmony, File.ReadAllText(libraryPath), config.Variant);
        if (!swap)
        {
            Log.Warning("Planet shader injection is not installed; the game stays stock.");
            Unpatch();
            return;
        }
        Log.Info("Patches installed: Planet.frag swap and parameter channel.");
        if (config.FrameProbe)
            GameWaitProbe.Install(_harmony);

        if (config.SafeMode)
        {
            Log.Info("Safe mode: imagery streaming is not installed.");
            return;
        }

        // Imagery is optional on top: if it cannot install, the overlays still work. Installing only patches the
        // frame hook; nothing is opened or allocated until the camera nears the body with the swap active.
        try
        {
            VtRuntime.Install(_harmony, config);
            Log.Info($"Imagery streaming: {VtRuntime.Status} (pyramid {config.PyramidPath}"
                     + (HeightRuntime.Installed ? $", or {config.HeightsPyramidPath} once the heights are armed)." : ")."));
        }
        catch (Exception ex)
        {
            Log.Error($"Imagery streaming could not start; the planet keeps its stock texture: {ex}");
            return;
        }

        InstallClutterMask(modDir, config);
        InstallPredictor(modDir, config);
    }

    /// <summary>
    /// Real terrain heights and the water fixes that go with them (research 09). Independent of the Planet.frag swap
    /// and of the imagery. The core hooks install all or nothing; the land-not-sea patches and the ocean mask are
    /// optional on top, and a failure in one of those leaves the heights able to arm.
    /// </summary>
    private static void InstallHeights(string modDir, EarthStreamConfig config)
    {
        try
        {
            if (!HeightRuntime.Install(config, modDir))
            {
                Log.Info($"Heights: {HeightRuntime.Status}.");
                return;
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Heights could not install; the ground stays stock: {ex}");
            HeightRuntime.Shutdown();
            return;
        }

        Harmony harmony = HeightRuntime.Harmony!;
        try
        {
            LandNotSea.Install(harmony, config);
        }
        catch (Exception ex)
        {
            Log.Error($"Heights: the land-not-sea patches could not install; the heights carry on without them: {ex}");
        }

        if (!config.HeightsOceanMask)
        {
            Log.Info("heightsOceanMask = false: the far-ocean shore mask stays stock.");
            return;
        }
        string library = Path.Combine(modDir, OceanFragPatch.LibraryRelativePath);
        if (!File.Exists(library))
        {
            Log.Warning($"{library} is missing; the far-ocean shore mask stays stock.");
            return;
        }
        try
        {
            // The handle first: a swapped shader with no handle in its UBO draws the stock mask.
            if (OceanMaskHandle.Install(harmony) && OceanShaderSwap.Install(harmony, File.ReadAllText(library)))
                Log.Info("Heights: ocean mask hooks installed (Ocean.frag swap and atlas handle).");
        }
        catch (Exception ex)
        {
            Log.Error($"Heights: the ocean mask could not install; the far-ocean shore mask stays stock: {ex}");
        }
    }

    /// <summary>
    /// Trajectory prediction and prefetch (research 07). Only with the imagery itself; if it cannot install, the
    /// imagery streams for the camera alone.
    /// </summary>
    private static void InstallPredictor(string modDir, EarthStreamConfig config)
    {
        if (!config.Predict)
        {
            Log.Info("predict = false: imagery streams for the camera only.");
            return;
        }
        try
        {
            PredictorRuntime.Install(_harmony!, config, modDir);
            Log.Info($"Predictor: {PredictorRuntime.Status} (share {config.PredictShare:P0}, lead {config.PredictLeadSeconds:F0} s, "
                     + $"max warp {config.PredictMaxWarp:F0}x, face slots {config.FaceSlots}).");
        }
        catch (Exception ex)
        {
            Log.Error($"Predictor could not install; imagery streams for the camera only: {ex}");
        }
    }

    /// <summary>
    /// Clutter thinning under imagery (research 05). Only with the imagery itself; any problem leaves clutter stock.
    /// </summary>
    private static void InstallClutterMask(string modDir, EarthStreamConfig config)
    {
        if (!config.ClutterMask)
        {
            Log.Info("clutterMask = false: stock ground clutter everywhere.");
            return;
        }
        if (!config.Streaming || config.Variant != ShaderVariant.Streaming)
        {
            Log.Info("Clutter mask not installed: it needs the imagery (streaming = true, shaderVariant = \"vt\").");
            return;
        }
        string library = Path.Combine(modDir, ClutterPatch.LibraryRelativePath);
        if (!File.Exists(library))
        {
            Log.Warning($"{library} is missing; ground clutter stays stock.");
            return;
        }
        try
        {
            ClutterRuntime.Install(_harmony!, config, File.ReadAllText(library), modDir);
        }
        catch (Exception ex)
        {
            Log.Error($"Clutter mask could not install; ground clutter stays stock: {ex}");
        }
    }

    /// <summary>
    /// StarMap's load context normally finds EarthStream.Core.dll (and EarthStream.Predict.dll, EarthStream.Bake.dll) next
    /// to EarthStream.dll; if a loader version does not, this resolves our own EarthStream.* dependencies from the mod
    /// folder and nothing else.
    /// </summary>
    private static void InstallDependencyFallback(string modDir)
    {
        AssemblyLoadContext? context = AssemblyLoadContext.GetLoadContext(typeof(EarthStreamMod).Assembly);
        if (context == null)
            return;
        context.Resolving += (ctx, name) =>
        {
            if (name.Name == null || !name.Name.StartsWith("EarthStream.", StringComparison.Ordinal))
                return null;
            string path = Path.Combine(modDir, name.Name + ".dll");
            return File.Exists(path) ? ctx.LoadFromAssemblyPath(path) : null;
        };
    }

    [StarMapAfterGui]
    public void OnAfterGui(double deltaTime)
    {
        try
        {
            using var probe = FrameProbe.Time(FrameProbe.Section.Gui);
            DebugWindow.Draw();
            ClutterRuntime.OnGuiFrame();
        }
        catch (Exception ex)
        {
            // DebugWindow catches its own failures; this only guards StarMap's loop against a bug in that guard.
            Log.WarnOnce("after-gui", $"EarthStream GUI callback failed: {ex.Message}");
        }
    }

    [StarMapUnload]
    public void OnUnload()
    {
        GcPacer.Stop();
        CityRuntime.Shutdown();
        BuildingRuntime.Shutdown();
        GroundOverride.Shutdown();
        if (HeightRuntime.Installed)
        {
            try
            {
                OceanShaderSwap.Restore();
            }
            catch (Exception ex)
            {
                Log.Warning($"Restoring Ocean.frag at unload failed: {ex.Message}");
            }
            HeightRuntime.Shutdown();
        }
        try
        {
            PredictorRuntime.Shutdown();
        }
        catch (Exception ex)
        {
            Log.Warning($"Stopping the predictor at unload failed: {ex.Message}");
        }
        try
        {
            VtRuntime.Shutdown();
        }
        catch (Exception ex)
        {
            Log.Warning($"Stopping imagery streaming at unload failed: {ex.Message}");
        }
        try
        {
            PlanetShaderSwap.Restore();
        }
        catch (Exception ex)
        {
            Log.Warning($"Restoring Planet.frag at unload failed: {ex.Message}");
        }
        Unpatch();
    }

    private static void Unpatch()
    {
        try
        {
            _harmony?.UnpatchAll(HarmonyId);
            ModsMenu.Shutdown();
        }
        catch (Exception ex)
        {
            Log.Warning($"Unpatching failed: {ex.Message}");
        }
        _harmony = null;
    }
}
