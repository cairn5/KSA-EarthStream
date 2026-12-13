using System.Reflection;
using System.Runtime.Loader;
using EarthStream.Config;
using EarthStream.Gpu;
using EarthStream.Gui;
using EarthStream.Params;
using EarthStream.Shader;
using HarmonyLib;
using KSA;
using StarMap.API;

namespace EarthStream;

/// <summary>
/// StarMap entry point. At immediate load it reads the [EarthStream] table of mod.toml and installs the Harmony
/// patches: the Planet.frag swap (<see cref="PlanetShaderSwap"/>), the parameter channel
/// (<see cref="ParamsChannel"/>) and the imagery streaming (<see cref="VtRuntime"/>). Every step fails soft: whatever cannot install is logged and the game stays stock.
/// </summary>
[StarMapMod]
public sealed class EarthStreamMod
{
    private const string HarmonyId = "earthstream";
    private const string TestedGameVersion = "v2026.12.7.6067";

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
        string tomlPath = Path.Combine(modDir, "mod.toml");
        EarthStreamConfig config = File.Exists(tomlPath)
            ? EarthStreamConfig.Parse(File.ReadAllText(tomlPath), warnings)
            : new EarthStreamConfig();
        foreach (string w in warnings)
            Log.Warning("Config: " + w);
        Log.Info($"Config: body {config.Body}, data {config.DataRoot}, injection {config.ShaderInjection}, variant {config.Variant}, "
                 + $"debug {config.DebugMode}, streaming {config.Streaming}.");

        ParamsChannel.BodyId = config.Body;
        ParamsChannel.DebugMode = config.DebugMode;
        ParamsChannel.DebugOpacity = config.DebugOpacity;
        DebugWindow.Enabled = config.ShowWindow;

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

        // Imagery is optional on top: if it cannot install, the overlays still work.
        try
        {
            VtRuntime.Install(_harmony, config);
            Log.Info($"Imagery streaming: {VtRuntime.Status} (pyramid {config.PyramidPath}).");
        }
        catch (Exception ex)
        {
            Log.Error($"Imagery streaming could not start; the planet keeps its stock texture: {ex}");
        }
    }

    /// <summary>
    /// StarMap's load context normally finds EarthStream.Core.dll next to EarthStream.dll; if a loader version does
    /// not, this resolves our own dependencies from the mod folder and nothing else.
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
    public void OnAfterGui(double deltaTime) => DebugWindow.Draw();

    [StarMapUnload]
    public void OnUnload()
    {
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
        }
        catch (Exception ex)
        {
            Log.Warning($"Unpatching failed: {ex.Message}");
        }
        _harmony = null;
    }
}
